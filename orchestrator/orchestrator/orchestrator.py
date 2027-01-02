"""Fixed startup-resolved pipelines with managed provisioning and admission."""

from __future__ import annotations

import json
import os
import tempfile
import threading
import time
from contextlib import contextmanager
from functools import wraps
from pathlib import Path
from typing import Any, Callable, Iterator

from orchestrator import usage
from orchestrator.catalog import Catalog, Modality
from orchestrator.admission import AdmissionError, RuntimeAdmission, Ticket
from orchestrator.config import (ALWAYS_LOADED, ConfigurationError, OrchestratorConfig,
                                 config_path as configuration_path, load_configuration)
from orchestrator.deployment import RuntimeAssets
from orchestrator.hosts.base import HostError
from orchestrator.hosts.decision import DecisionHost
from orchestrator.hosts.speech import SpeechResult, SttHost, TtsHost
from orchestrator.hosts.text import TextHost
from orchestrator.pipelines import PipelineCatalog
from orchestrator.probe import ProbeReport, probe
from orchestrator.provisioning import ProvisioningCoordinator, ProvisioningFailed, asset_adapters
from orchestrator.resolution import (HardwareSnapshot, _budget, hardware_from_report,
                                     resolve_configuration)
from orchestrator.runtimes import RuntimeCatalog
from orchestrator.scheduler import INTERACTIVE_ROLES
from orchestrator.store import ModelStore
from orchestrator.visual import VisualCancelled
from orchestrator.visual_deployment import VISUAL_STAGES, VisualHost, visual_backend


def _admitted(role: str):
    """Keep a fixed host's lane and leases for a complete synchronous request."""
    def decorate(method):
        @wraps(method)
        def locked(self, *args, **kwargs):
            if "model_id" in kwargs:
                raise ConfigurationError("Per-call model selection is forbidden")
            with self.request(role):
                return method(self, *args, **kwargs)
        return locked
    return decorate


def _write_report(path: Path, payload: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = None
    try:
        with tempfile.NamedTemporaryFile(dir=path.parent, prefix=f".{path.name}.",
                                         suffix=".tmp", delete=False) as stream:
            temporary = Path(stream.name)
            stream.write((json.dumps(payload, indent=2, allow_nan=False) + "\n").encode())
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)


#: ``image_to_3d`` subject -> the role that makes it.
SUBJECT_ROLES = {"object": "object_3d", "living": "image_to_3d"}


class ModelOrchestrator:
    """Resolve once; background-provision assets, then admit fixed native hosts.

    Direct host callers must hold request(capability) for the full native job.
    Injected stores are caller-owned. stop waits for workers before releasing leases.
    """

    def __init__(
        self,
        config_path: str | Path | None = None,
        *,
        config: OrchestratorConfig | None = None,
        catalog: Catalog | None = None,
        store: ModelStore | None = None,
        report: ProbeReport | HardwareSnapshot | None = None,
        runtimes: RuntimeCatalog | None = None,
        pipeline_catalog: PipelineCatalog | None = None,
        hosts: dict[str, Any] | None = None,
        hardware_probe: Callable[[], HardwareSnapshot] | None = None,
        assets=None,
        runtime_ensure=None,
        runtime_ready=None,
        resolved_path: Path | None = None,
    ) -> None:
        if config is not None and not isinstance(config, OrchestratorConfig):
            raise ConfigurationError("config must be an OrchestratorConfig")
        self.config = config if config is not None else load_configuration(config_path)
        self.catalog = catalog if catalog is not None else Catalog.default()
        self.report = report if report is not None else probe()
        inventory = (pipeline_catalog if pipeline_catalog is not None
                     else PipelineCatalog.default(self.catalog))
        self.resolved = resolve_configuration(self.config, self.report, inventory)
        selections = self.resolved.selections
        if set(selections) - {"agentic", "tts", "stt", "decision", *VISUAL_STAGES}:
            raise ConfigurationError("Selected capability has no product inference adapter")
        for role, pipeline in selections.items():
            if role in VISUAL_STAGES:
                if pipeline.model_ids:
                    raise ConfigurationError(f"{role}: visual workers use deployment assets, not models")
                continue
            if len(pipeline.model_ids) != 1:
                raise ConfigurationError(f"{role}: adapter requires one primary model")
            self.catalog.get(pipeline.model_ids[0])
        device_id = self.resolved.budget.device_id
        if any(p.peak_vram_gib for p in selections.values()) and (
            not device_id.startswith("cuda:") or not device_id[5:].isdigit()
        ):
            raise ConfigurationError("Text adapter requires a cuda:<ordinal> device ID")
        if hosts is not None and set(selections) - set(hosts) - set(VISUAL_STAGES):
            raise ConfigurationError("Missing selected inference host")
        target = configuration_path(config_path)
        self.resolved_path = Path(resolved_path) if resolved_path else target.with_suffix(
            ".resolved.json")
        if self.resolved_path.resolve() == target.resolve():
            raise ConfigurationError("Resolved report must not overwrite user configuration")
        _write_report(self.resolved_path, self.resolved.to_dict())
        # Complete resolution precedes all store, host and provisioning construction.
        self._owns_store = store is None
        self.store = store if store is not None else ModelStore()
        self.storage = self.store.storage
        self.storage.floor_bytes = int(self.config.storage.min_free_gib * 1024 ** 3)
        self.storage.evict_unselected = self.config.storage.evict_unselected
        self.runtimes = runtimes if runtimes is not None else RuntimeCatalog.default()
        self._deployment = RuntimeAssets(self.store, self.runtimes)
        if hosts is None:
            hosts = {}
            if "agentic" in selections:
                pipeline = selections["agentic"]
                hosts["agentic"] = TextHost(
                    binary_dir=self._deployment.path(self.runtimes.get("strata")),
                    context=int(pipeline.workload_limits.get("context", 4096)),
                    max_context=(int(pipeline.workload_limits["max_context"])
                                 if "max_context" in pipeline.workload_limits else None),
                    main_gpu=(int(self.resolved.budget.device_id.split(":")[1])
                              if pipeline.peak_vram_gib else None),
                    placement=pipeline.placement,
                    vram_budget_gib=pipeline.adapter_options.get("vram_budget_gib"),
                )
            if "tts" in selections:
                hosts["tts"] = TtsHost()
            if "stt" in selections:
                hosts["stt"] = SttHost()
            if "decision" in selections:
                hosts["decision"] = DecisionHost(
                    binary_dir=self._deployment.path(self.runtimes.get("llama.cpp")),
                    main_gpu=int(self.resolved.budget.device_id.split(":")[1]))
        hosts = dict(hosts)
        self.visual = None
        self._visual_hosts: dict[str, VisualHost] = {}
        backends: dict[str | None, Any] = {}
        placeholder_backend: Any = None
        for role, stage in VISUAL_STAGES.items():
            if role not in selections:
                continue
            pipeline = selections[role]
            if pipeline.adapter == "visual-placeholder" or pipeline.adapter_options.get("placeholder") is True:
                if placeholder_backend is None:
                    from orchestrator.visual_placeholder import PlaceholderVisualBackend

                    placeholder_backend = PlaceholderVisualBackend()
                backend = placeholder_backend
            else:
                deployment_config = pipeline.adapter_options.get("deployment_config")
                if deployment_config is not None and (
                    not isinstance(deployment_config, str) or not deployment_config
                ):
                    raise ConfigurationError(f"{role}: deployment_config must be a nonempty path")
                if deployment_config not in backends:
                    backends[deployment_config] = visual_backend(deployment_config)
                backend = backends[deployment_config]
            if self.visual is None:
                self.visual = backend
            visual_host = VisualHost(pipeline.id, stage, backend)
            self._visual_hosts[role] = visual_host
            hosts.setdefault(role, visual_host)
        self._hosts = dict(hosts)
        self.text, self.tts, self.stt, self.decision = (
            hosts.get(k) for k in ("agentic", "tts", "stt", "decision"))
        visual_assets = {
            asset_id: self._visual_hosts[role].asset_adapter(asset_id)
            for role, pipeline in selections.items() if role in VISUAL_STAGES
            for asset_id in pipeline.asset_ids
            if asset_id.startswith(("visual:", "placeholder:"))
        }
        adapters = asset_adapters(
            self.store, self.catalog,
            {a for p in selections.values() for a in p.asset_ids} - visual_assets.keys(),
            runtime_ensure=runtime_ensure or self._deployment.ensure,
            runtime_ready=runtime_ready or self._deployment.ready,
        ) if assets is None else dict(assets)
        adapters = {**visual_assets, **adapters}
        self.provisioning = ProvisioningCoordinator(
            selections, adapters, storage=self.storage,
            startup_prefetch=self.config.provisioning.startup_prefetch,
            priority=self.config.provisioning.priority,
        )

        def snapshot() -> HardwareSnapshot:
            value = hardware_probe() if hardware_probe is not None else (
                report if report is not None else probe(samples=1))
            return value if isinstance(value, HardwareSnapshot) else hardware_from_report(value)

        # Interactive models are evicted after idle visual workers: a player waits
        # on their reload, nobody waits on a background worker's.
        self._admission = RuntimeAdmission(self.resolved, self.storage, self._hosts,
                                           snapshot, self._load, retain=INTERACTIVE_ROLES,
                                           pinned=ALWAYS_LOADED)
        self._lifecycle = threading.RLock()
        self._stopped = False
    # -- lifecycle ---------------------------------------------------------

    def start(self) -> None:
        """Nonblocking download prefetch. Loading into memory is ``preload``; never inference."""
        with self._lifecycle:
            if self._stopped:
                raise AdmissionError("startup", code="ORCHESTRATOR_STOPPED")
            self.provisioning.start()

    def stop(self) -> None:
        with self._lifecycle:
            if self._stopped:
                return
            self._stopped = True
        try:
            # Unblock dependency waiters before waiting for active native lanes.
            # Signalling alone never releases their assets or process leases.
            self.provisioning.request_stop()
            self._admission.stop()
            self.provisioning.stop()
            if self._owns_store:
                self.store.close()
        except BaseException:
            with self._lifecycle:
                self._stopped = False
            raise

    def __enter__(self) -> ModelOrchestrator:
        self.start()
        return self

    def __exit__(self, *exc: object) -> None:
        self.stop()

    # -- model management --------------------------------------------------

    def create_vad(self):
        """Obtain VAD through the same audited speech manifest and managed queue."""
        from orchestrator.vad import SileroVad
        pipeline = self.resolved.selections.get("stt")
        if pipeline is None or "silero-vad" not in pipeline.asset_ids:
            raise AdmissionError("stt", code="VAD_NOT_CONFIGURED")
        with self.request("stt"):
            installed = self.store.installed(self.catalog.get("silero-vad"))
            if installed is None:
                raise AdmissionError("stt", code="ASSET_NOT_READY")
            path = installed.path
            return SileroVad(path if path.is_file() else path / "silero_vad.onnx")

    @staticmethod
    def _role(capability: str | Modality) -> str:
        value = capability.value if isinstance(capability, Modality) else capability
        return {"text": "agentic", "animate_3d": "animation"}.get(value, value)

    def _provisioned(self, role: str) -> Any:
        with self._lifecycle:
            if self._stopped:
                raise AdmissionError(role, code="ORCHESTRATOR_STOPPED")
            if role not in self.resolved.selections:
                raise AdmissionError(role, code="UNSUPPORTED_CAPABILITY")
            return self.provisioning.request(role)

    @staticmethod
    def _dependency_error(role: str, exc: ProvisioningFailed) -> AdmissionError:
        error = AdmissionError(role, code=exc.error.code, resource="dependency")
        error.retryable = exc.error.retryable
        return error

    def prepare(self, capability: str | Modality) -> Any:
        """Non-blocking: the provisioning future a job must wait for before admission."""
        return self._provisioned(self._role(capability))

    def admit(self, capability: str | Modality, *, reserve: tuple[str, ...] = (),
              protected: tuple[str, ...] = (), keep: tuple[str, ...] = (),
              preload: bool = False) -> Ticket:
        """Non-blocking reservation for one job (see ``RuntimeAdmission.admit``);
        ``preload``: only to load the model, into free memory, evicting nothing.

        The caller must have waited for ``prepare``; a failed dependency raises here.
        """
        role = self._role(capability)
        future = self._provisioned(role)
        if not future.done():
            raise AdmissionError(role, code="ASSET_NOT_READY", resource="dependency")
        try:
            future.result()
        except ProvisioningFailed as exc:
            raise self._dependency_error(role, exc) from exc
        return self._admission.admit(role, reserve=reserve, protected=protected, keep=keep,
                                     preload=preload)

    def regrow(self) -> None:
        """Nothing runs: the text model takes back the VRAM it gave to other models."""
        self._admission.regrow()

    def loaded(self, capability: str | Modality) -> bool:
        """Whether the model of ``capability`` is resident now."""
        return self._admission.loaded(self._role(capability))

    def price(self, capability: str | Modality) -> float:
        """Seconds that having this model loaded costs (see ``RuntimeAdmission.price``)."""
        return self._admission.price(self._role(capability))

    @contextmanager
    def admitted(self, ticket: Ticket) -> Iterator[Any]:
        """Run one job under an admitted ticket: load if needed, then yield the host."""
        with self._admission.use(ticket) as host:
            yield host

    @contextmanager
    def request(self, capability: str | Modality) -> Iterator[Any]:
        """Own admission for direct host calls, including full generator lifetime."""
        role = self._role(capability)
        future = self._provisioned(role)
        try:
            future.result()
        except ProvisioningFailed as exc:
            raise self._dependency_error(role, exc) from exc
        with self._admission.request(role) as host:
            yield host

    def preload(self, capability: str | Modality, *, should_stop: Callable[[], bool] | None = None,
                mark: Callable[[str], None] | None = None) -> None:
        """Load one selected model into memory without running any inference.

        Waits for its download (provisioning), then loads it only if it fits free
        memory. Raises ``AdmissionError`` (memory, unsupported, stopped) or
        ``ProvisioningFailed`` wrapped as ``AdmissionError``; the caller skips the model.
        """
        role = self._role(capability)
        try:
            self._provisioned(role).result()
        except ProvisioningFailed as exc:
            raise self._dependency_error(role, exc) from exc
        if mark is not None:
            mark("provisioned")
        ticket = self._admission.admit(role, reserve=tuple(self._admission.retain),
                                       preload=True)
        ticket.should_stop = should_stop
        with self._admission.use(ticket):
            if mark is not None:
                mark("loaded")

    def ensure_model(self, capability: str | Modality):
        """Prepare selection only; direct inference must still hold request()."""
        role = self._role(capability)
        with self.request(role):
            if role in VISUAL_STAGES:
                return self.resolved.selections[role]
            return self.catalog.get(self.resolved.selections[role].model_ids[0])

    def _load(self, role: str, should_stop: Callable[[], bool] | None = None) -> None:
        pipeline = self.resolved.selections[role]
        if role in VISUAL_STAGES:
            host = self._hosts[role]
            if should_stop is not None and isinstance(host, VisualHost):
                host.load(should_stop=should_stop)
            else:
                host.load()
            return
        model = self.catalog.get(pipeline.model_ids[0])
        installed = self.store.installed(model)
        if installed is None:
            raise AdmissionError(role, code="ASSET_NOT_READY")
        host = self._hosts[role]
        if role == "decision":
            host.load(installed, should_stop)
            return
        host.load(installed)
        if role == "tts":
            speaker = model.params.get("speaker_id", 0)
            host.speaker_id = (speaker if type(speaker) is int
                               and 0 <= speaker < host.num_speakers else 0)

    def capabilities(self) -> dict[str, Any]:
        """Snapshot only: no probes, installs or native calls."""
        statuses = {k: v.to_dict() for k, v in self.provisioning.status().items()}
        return {"probe": self.report.to_dict(), "provisioning": statuses,
                "capabilities": {
                    role: {**statuses[role], "pipeline_id": p.id,
                           "model_id": p.model_ids[0] if p.model_ids else None,
                           # The configured agentic model sees images (it ships a
                           # vision projector); requests with images need it.
                           **({"vision": bool(p.model_ids)
                               and self.catalog.get(p.model_ids[0]).vision}
                              if role == "agentic" else {}),
                           **({"cached_only": True,
                               **self._visual_hosts[role].availability(),
                               # A resident worker is loaded while its process lives.
                               "loaded": self._visual_hosts[role].loaded_model_id is not None}
                              if role in self._visual_hosts else {})}
                    for role, p in self.resolved.selections.items()}}

    # -- cached visual workers ---------------------------------------------

    def _visual_call(self, role: str, method: str, *args: Any, ticket: Ticket | None = None,
                     **kwargs: Any) -> Path:
        should_stop = kwargs.get("should_stop")
        if should_stop is not None and should_stop():
            if ticket is not None:
                ticket.release()
            raise VisualCancelled("Visual generation cancelled")
        with (self.admitted(ticket) if ticket is not None else self.request(role)):
            if should_stop is not None and should_stop():
                raise VisualCancelled("Visual generation cancelled")
            host = self._visual_hosts[role]
            host.require_cached()
            # The resolved pipeline (not the role) picks the worker, e.g. triposg vs triposr.
            return getattr(host.backend, method)(*args, pipeline_id=host.pipeline_id, **kwargs)

    def generate_image(self, text: str, output: Path, *, seed: int,
                       negative_prompt: str = "", pose: str | None = None,
                       frame: str | None = None,
                       should_stop: Callable[[], bool] | None = None,
                       ticket: Ticket | None = None) -> Path:
        return self._visual_call("image", "generate_image", text, output, seed=seed,
                                 negative_prompt=negative_prompt, pose=pose, frame=frame,
                                 should_stop=should_stop,
                                 ticket=ticket)

    def generate_3d(self, image: Path, output: Path, *, seed: int, subject: str,
                    should_stop: Callable[[], bool] | None = None,
                    ticket: Ticket | None = None) -> Path:
        """A 3D model of the picture: ``subject`` ``"object"`` (role ``object_3d``, Dust)
        or ``"living"`` (role ``image_to_3d``: a reconstruction the animation chain rigs)."""
        return self._visual_call(SUBJECT_ROLES[subject], "generate_3d", image, output,
                                 seed=seed, should_stop=should_stop, ticket=ticket)

    def animate_3d(self, mesh: Path, output: Path, *, seed: int,
                   should_stop: Callable[[], bool] | None = None,
                   ticket: Ticket | None = None) -> Path:
        return self._visual_call("animation", "animate_3d", mesh, output, seed=seed,
                                 should_stop=should_stop, ticket=ticket)

    def residency(self) -> dict[str, Any]:
        """Snapshot of loaded/active roles and each visual worker's measured figures."""
        return {**self._admission.status(),
                "visual": {role: host.resident_status()
                           for role, host in self._visual_hosts.items()}}

    def inspection(self) -> dict[str, Any]:
        """The PC's memory, the part the models may use, and what each one holds (blocking:
        it asks the GPU and Windows). For looking at, never for admission.

        The limit is the admission budget without the models themselves: what other programs
        use, the game's reserve and the safety margin are off it, so it moves with them."""
        hardware, status = self._admission.hardware(), self._admission.status()
        loading = set(status["loading"])
        roles = [*status["loaded"], *status["loading"]]
        measured = usage.measure({role: tuple(getattr(self._hosts[role], "pids", ()))
                                  for role in roles})
        models = []
        for role in roles:
            vram, ram = self._admission.estimate(role)
            found = measured.get(role)
            if found is not None:
                ram = found.ram_gib
                vram = vram if found.vram_gib is None else found.vram_gib
            pipeline = self.resolved.selections[role]
            models.append({
                "role": role, "model": pipeline.id, "loading": role in loading,
                "vram_gib": round(vram, 2), "ram_gib": round(ram, 2),
                "measured": found is not None and found.vram_gib is not None,
                "slots": pipeline.parallel_jobs})
        budget = self.resolved.budget
        device = next((d for d in hardware.devices if d.id == budget.device_id), None)
        # The estimate of a model that only begins to load is not in use yet.
        holding = [model for model in models if model["measured"] or not model["loading"]]
        held_vram = sum(model["vram_gib"] for model in holding)
        held_ram = sum(model["ram_gib"] for model in holding)

        def size(total: float, limit: float) -> dict[str, float]:
            return {"total_gib": round(total, 2), "limit_gib": round(min(total, max(0, limit)), 2)}

        now = _budget(self.resolved.config, hardware, device)
        return {
            "gpu": device.name if device is not None else None,
            "vram": None if device is None else size(
                device.total_vram_gib, now.free_vram_gib + held_vram
                - now.unconsumed_game_vram_reserve_gib - now.safety_margin_gib),
            "ram": size(hardware.total_ram_gib or hardware.available_ram_gib + held_ram,
                        now.available_ram_gib + held_ram - now.game_ram_reserve_gib),
            "models": models}

    # -- quick decisions (System 1) ----------------------------------------

    def decide(self, situation: str, questions: dict[str, dict[str, Any]],
               deadline: float) -> dict[str, dict[str, Any]]:
        """Answer typed questions about a situation until ``deadline`` (monotonic), or raise.

        Takes no admission lane or lock: the model is always loaded and its memory is never
        given away, so a decision does not wait for loads, evictions or other jobs.
        """
        if self.decision is None:
            raise AdmissionError("decision", code="UNSUPPORTED_CAPABILITY")
        if self.decision.loaded_model_id is None:
            raise AdmissionError("decision", code="DECISION_NOT_READY", resource="model")
        return self.decision.decide(situation, questions,
                                    seconds=deadline - time.monotonic())

    # -- text --------------------------------------------------------------
    #
    # Every text call takes the same options for every model: ``reasoning``
    # ("off" | "low" | "high"; ``None`` = the model's catalog default; models
    # without reasoning ignore it; thinking gets its own allowance on top of
    # ``max_tokens``),
    # ``context_window`` (tokens the call needs; default the model's configured
    # context, at most its ``max_context``) and ``temperature`` (``None`` = the
    # model's sampling default for the reasoning mode; explicit values win).
    # ``conversation_id`` names the conversation a call continues (the host keeps
    # its prompt cache); ``None`` is a one-shot that never evicts a conversation.
    # Reasoning text is never part of the returned or streamed text.

    @_admitted("agentic")
    def chat(
        self,
        messages: list[dict[str, str]],
        *,
        json_schema: dict[str, Any] | None = None,
        max_tokens: int = 512,
        temperature: float | None = None,
        reasoning: str | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
    ) -> str:
        """One text completion. Loads the text model on first use."""
        return self.text.chat(
            messages,
            json_schema=json_schema,
            max_tokens=max_tokens,
            temperature=temperature,
            reasoning=reasoning,
            context_window=context_window,
            conversation_id=conversation_id,
        )

    def stream_chat(
        self,
        messages: list[dict[str, str]],
        *,
        max_tokens: int = 512,
        temperature: float | None = None,
        json_schema: dict[str, Any] | None = None,
        should_stop: Callable[[], bool] | None = None,
        reasoning: str | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
    ) -> Iterator[str]:
        """Stream a text completion as deltas."""
        # A generator must own the lane during iteration, not just construction.
        # Exhaust/close it on the creating thread before another lane can run.
        with self.request("agentic"):
            options = {"max_tokens": max_tokens, "temperature": temperature,
                       "reasoning": reasoning, "context_window": context_window,
                       "conversation_id": conversation_id}
            if json_schema is not None:
                options["json_schema"] = json_schema
            if should_stop is not None:
                options["should_stop"] = should_stop
            stream = self.text.stream_chat(messages, **options)
            try:
                yield from stream
            finally:
                close = getattr(stream, "close", None)
                if close is not None:
                    close()

    @_admitted("agentic")
    def chat_with_tools(
        self,
        messages: list[dict[str, str]],
        registry: Any,
        *,
        max_tokens: int = 512,
        temperature: float | None = None,
        max_rounds: int = 4,
        reasoning: str | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
    ) -> tuple[str, list[Any]]:
        """Chat, letting the model call tools from ``registry`` mid-turn.

        Returns ``(final_text, tool_calls)``.
        """
        return self.text.chat_with_tools(
            messages,
            registry,
            max_tokens=max_tokens,
            temperature=temperature,
            max_rounds=max_rounds,
            reasoning=reasoning,
            context_window=context_window,
            conversation_id=conversation_id,
        )

    @_admitted("agentic")
    def stream_chat_with_tools(
        self,
        messages: list[dict[str, str]],
        registry: Any,
        *,
        max_tokens: int = 512,
        temperature: float | None = None,
        max_rounds: int = 4,
        on_text: Any = None,
        should_stop: Any = None,
        reasoning: str | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
    ) -> tuple[str, list[Any]]:
        """Stream a chat turn, executing tool calls, reporting text as it arrives.

        ``on_text(chunk)`` receives each text delta so the caller can speak while
        the model is still writing. ``should_stop()`` is polled between deltas;
        when it returns True generation is abandoned and the text so far is
        returned — the mechanism behind barge-in.
        """
        return self.text.stream_chat_with_tools(
            messages,
            registry,
            max_tokens=max_tokens,
            temperature=temperature,
            max_rounds=max_rounds,
            on_text=on_text,
            should_stop=should_stop,
            reasoning=reasoning,
            context_window=context_window,
            conversation_id=conversation_id,
        )

    # -- speech ------------------------------------------------------------

    @_admitted("tts")
    def speak(
        self,
        text: str,
        out_path: Path | str,
        *,
        speaker_id: int | None = None,
    ) -> SpeechResult:
        """Synthesize ``text`` to a WAV file."""
        if speaker_id is not None:
            if type(speaker_id) is not int or not 0 <= speaker_id < self.tts.num_speakers:
                raise ConfigurationError("Speaker ID outside model range")
            self.tts.speaker_id = speaker_id
        return self.tts.synthesize(text, Path(out_path))

    @_admitted("tts")
    def speak_streaming(
        self,
        text: str,
        out_dir: Path | str,
        player: Any | None = None,
        *,
        speaker_id: int | None = None,
        prefix: str = "line",
        index: int = 0,
    ) -> list[SpeechResult]:
        """Speak ``text`` sentence by sentence, playing each as it is ready.

        Pass an :class:`~orchestrator.hosts.speech.AudioPlayer` to hear it; the
        WAVs are written either way.
        """
        if speaker_id is not None:
            if type(speaker_id) is not int or not 0 <= speaker_id < self.tts.num_speakers:
                raise ConfigurationError("Speaker ID outside model range")
            self.tts.speaker_id = speaker_id
        return self.tts.speak_streaming(
            text, Path(out_dir), player, prefix=prefix, index=index
        )

    def speak_stream(
        self,
        chunks: Iterator[str],
        out_dir: Path | str,
        *,
        prefix: str = "tts",
    ) -> Iterator[SpeechResult]:
        """Synthesize a text stream sentence by sentence, as it arrives."""
        from orchestrator.streaming import stream_sentences  # noqa: PLC0415

        with self.request("tts"):
            stream = self.tts.stream_sentences(stream_sentences(chunks), Path(out_dir),
                                               prefix=prefix)
            try:
                yield from stream
            finally:
                close = getattr(stream, "close", None)
                if close is not None:
                    close()

    @_admitted("stt")
    def transcribe(
        self,
        wav_path: Path | str,
        *,
        on_partial=None,
    ) -> str:
        """Transcribe a WAV file, reporting partials as they are recognised."""
        return self.stt.transcribe_stream(Path(wav_path), on_partial=on_partial)

    @_admitted("stt")
    def listen(
        self,
        recorder: Any,
        *,
        on_partial=None,
        on_ready=None,
        on_block=None,
    ) -> str:
        """Record one microphone utterance and transcribe it.

        Partials arrive while the player is still speaking when the loaded
        model is a streaming one. ``on_ready`` fires once the input device is
        actually capturing, which is the correct moment to tell the player to
        start talking. ``on_block`` receives each captured audio block, which is
        useful for saving the raw audio or showing a level meter.
        """
        return self.stt.transcribe_mic(
            recorder,
            on_partial=on_partial,
            on_ready=on_ready,
            on_block=on_block,
        )

    @_admitted("stt")
    def listen_continuous(
        self,
        recorder: Any,
        *,
        on_partial=None,
        on_block=None,
    ) -> str:
        """Transcribe one utterance from an always-open :class:`ContinuousRecorder`.

        Streaming models are fed the live block stream; offline models capture
        the whole utterance first and decode it in one pass.
        """
        return self.stt.listen(recorder, on_partial=on_partial, on_block=on_block)

__all__ = ["ModelOrchestrator", "HostError"]
