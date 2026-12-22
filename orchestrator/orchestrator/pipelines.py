"""Operational pipeline inventory with separate, fail-closed distribution audits.

Constructing a catalog performs no network requests or inference imports. The
model catalog is an inventory, NOT a licensing/deployment audit. Incomplete
audits warn local users without pretending to approve product distribution.
"""

from __future__ import annotations

import hashlib
import json
from collections.abc import Iterable, Mapping
from dataclasses import dataclass, field
from pathlib import Path
from types import MappingProxyType
from typing import Any
from urllib.parse import urlsplit

from .catalog import Catalog, ModelDescriptor
from .config import CAPABILITIES, PARALLEL_JOBS_LIMIT, ConfigurationError, finite_nonnegative
from .placement import TextPlacement
from .runtimes import RuntimeCatalog


def _deployment_fingerprint(model: ModelDescriptor) -> str:
    """Bind findings to download/layout/adapter inputs, never just a model ID."""
    data = model.to_dict()
    deployment = {key: data[key] for key in (
        "id", "url", "single_file", "files", "downloads", "params") if key in data}
    return hashlib.sha256(json.dumps(
        deployment, sort_keys=True, separators=(",", ":"), allow_nan=False,
    ).encode()).hexdigest()


def _load_evidence() -> dict[str, Any]:
    """Read the offline audit only. Missing packaged evidence fails closed."""
    try:
        data = json.loads(Path(__file__).with_name("pipeline_evidence.json").read_text(
            encoding="utf-8",
        ))
        if (not isinstance(data, dict) or data.get("schema_version") != 1
                or not isinstance(data.get("models"), dict)
                or not isinstance(data.get("checked_at"), str)):
            return {}
        for record in data["models"].values():
            if (not isinstance(record, dict)
                    or any(not isinstance(record.get(key), str) for key in (
                        "descriptor_sha256", "revision", "license_expression", "license_source",
                        "download_source", "notes",
                    ))
                    or any(type(record.get(key)) is not bool for key in (
                        "eu_commercial", "anonymous_download",
                    ))
                    or not isinstance(record.get("blockers"), list)
                    or any(not isinstance(reason, str) or not reason
                           for reason in record["blockers"])):
                return {}
        return data
    except (OSError, ValueError):
        return {}


@dataclass(frozen=True)
class EligibilityEvidence:
    """Evidence for ONE exact component, not a blanket approval flag.

    Sources must identify reviewed license text and anonymous artifact access;
    the caller/auditor owns the veracity of these records. No URL is fetched here.
    Fixture evidence can therefore exercise the same gate entirely offline.
    """

    asset_id: str
    revision: str
    license_expression: str
    license_source: str
    download_source: str
    checked_at: str
    eu_commercial: bool = False
    anonymous_download: bool = False
    notes: str = ""

    def __post_init__(self) -> None:
        for name in ("asset_id", "revision", "license_expression", "license_source",
                     "download_source", "checked_at", "notes"):
            if not isinstance(getattr(self, name), str):
                raise ConfigurationError(f"Evidence {name} must be a string")
        if type(self.eu_commercial) is not bool or type(self.anonymous_download) is not bool:
            raise ConfigurationError("Evidence approval fields must be booleans")

    @property
    def verified(self) -> bool:
        def source(value: str) -> bool:
            parsed = urlsplit(value)
            return (parsed.scheme == "https" and bool(parsed.hostname)
                    and not parsed.username and not parsed.password
                    and not parsed.query and not parsed.fragment)
        return bool(
            self.asset_id and self.revision and self.revision.lower() not in ("main", "latest")
            and self.license_expression and self.checked_at
            and source(self.license_source) and source(self.download_source)
            and self.eu_commercial and self.anonymous_download
        )

    def to_dict(self) -> dict[str, Any]:
        return dict(vars(self))


@dataclass(frozen=True)
class SharedResource:
    """Verified resident allocation included in each parent's peak, dedupable by ID.

    Shared files alone do NOT imply shared memory. Declare only an allocation the
    adapter actually shares; workspaces remain in the parent's unshared peak.
    """

    asset_id: str
    vram_gib: float = 0.0
    ram_gib: float = 0.0

    def __post_init__(self) -> None:
        if not isinstance(self.asset_id, str) or not self.asset_id:
            raise ConfigurationError("Shared resource needs an asset ID")
        for name in ("vram_gib", "ram_gib"):
            object.__setattr__(self, name, finite_nonnegative(getattr(self, name), name))


@dataclass(frozen=True)
class PipelineDescriptor:
    id: str
    capability: str
    model_ids: tuple[str, ...]
    asset_ids: tuple[str, ...]
    peak_vram_gib: float | None
    resident_vram_gib: float | None
    peak_ram_gib: float | None
    quality: float
    devices: tuple[str, ...] = ("cuda",)
    eligibility_evidence: tuple[EligibilityEvidence, ...] = ()
    adapter: str = ""
    adapter_available: bool = True
    stack_complete: bool = False
    exclusion_reasons: tuple[str, ...] = ()
    shared_resources: tuple[SharedResource, ...] = ()
    workload_limits: Mapping[str, Any] = field(default_factory=dict)
    adapter_options: Mapping[str, Any] = field(default_factory=dict)
    label: str = ""
    # Unknown is not zero: admission cannot infer resident RAM from a full peak.
    resident_ram_gib: float | None = None
    audit_warnings: tuple[str, ...] = ()
    #: VRAM/RAM split profile. Catalog rows carry full-GPU costs; resolution
    #: re-costs the selected row for its device budget (``vram_budget_gib``).
    placement: TextPlacement | None = None

    def __post_init__(self) -> None:
        if (not isinstance(self.id, str) or not self.id or self.id == "auto"
                or self.capability not in CAPABILITIES):
            raise ConfigurationError("Pipeline requires an ID and a known capability")
        if not isinstance(self.adapter, str) or not isinstance(self.label, str):
            raise ConfigurationError("Adapter and label must be strings")
        for name in ("model_ids", "asset_ids", "devices", "exclusion_reasons", "audit_warnings"):
            value = getattr(self, name)
            if (not isinstance(value, (tuple, list))
                    or any(not isinstance(v, str) or not v for v in value)
                    or len(set(value)) != len(value)):
                raise ConfigurationError(f"{name} must contain unique nonempty strings")
            object.__setattr__(self, name, tuple(value))
        if not self.devices or set(self.devices) - {"cpu", "cuda"}:
            raise ConfigurationError("Supported devices are cpu and cuda")
        for name in ("peak_vram_gib", "resident_vram_gib", "peak_ram_gib",
                 "resident_ram_gib", "quality"):
            value = getattr(self, name)
            if value is not None or name == "quality":
                object.__setattr__(self, name, finite_nonnegative(value, name))
        if (self.peak_vram_gib is not None and self.resident_vram_gib is not None
                and self.resident_vram_gib > self.peak_vram_gib):
            raise ConfigurationError("Resident VRAM exceeds peak VRAM")
        if (self.peak_ram_gib is not None and self.resident_ram_gib is not None
                and self.resident_ram_gib > self.peak_ram_gib):
            raise ConfigurationError("Resident RAM exceeds peak RAM")
        if "cpu" in self.devices and self.peak_vram_gib != 0:
            raise ConfigurationError("CPU variants must explicitly declare zero VRAM")
        if self.placement is not None and (not isinstance(self.placement, TextPlacement)
                                           or self.devices != ("cuda",)):
            raise ConfigurationError("Placement profiles apply to cuda text pipelines only")
        for name in ("adapter_available", "stack_complete"):
            if type(getattr(self, name)) is not bool:
                raise ConfigurationError(f"{name} must be a boolean")
        for name, kind in (("eligibility_evidence", EligibilityEvidence),
                           ("shared_resources", SharedResource)):
            value = getattr(self, name)
            if not isinstance(value, (list, tuple)) or any(not isinstance(v, kind) for v in value):
                raise ConfigurationError(f"Invalid {name}")
            object.__setattr__(self, name, tuple(value))
        if len({e.asset_id for e in self.eligibility_evidence}) != len(self.eligibility_evidence):
            raise ConfigurationError("Duplicate eligibility evidence")
        if len({r.asset_id for r in self.shared_resources}) != len(self.shared_resources):
            raise ConfigurationError("Duplicate shared allocation")
        if any(r.asset_id not in self.asset_ids for r in self.shared_resources):
            raise ConfigurationError("Shared allocations must belong to the asset manifest")
        for cost, attribute in ((self.peak_vram_gib, "vram_gib"), (self.peak_ram_gib, "ram_gib")):
            if cost is not None and sum(getattr(r, attribute) for r in self.shared_resources) > cost:
                raise ConfigurationError("Shared allocations exceed parent peak")
        for name in ("workload_limits", "adapter_options"):
            value = getattr(self, name)
            if not isinstance(value, Mapping):
                raise ConfigurationError(f"{name} must be an object")
            # Scalar metadata avoids mutable nested state and unserializable diagnostics.
            for key, item in value.items():
                if (not isinstance(key, str) or not key or type(item) not in (str, int, float, bool)
                        or (type(item) in (int, float) and
                            finite_nonnegative(item, key) < 0)):
                    raise ConfigurationError(f"Invalid {name} entry: {key}")
            object.__setattr__(self, name, MappingProxyType(dict(value)))
        parallel = self.workload_limits.get("parallel_jobs", 1)
        if type(parallel) is not int or not 1 <= parallel <= PARALLEL_JOBS_LIMIT:
            raise ConfigurationError(f"parallel_jobs must be an integer in 1..{PARALLEL_JOBS_LIMIT}")

    @property
    def parallel_jobs(self) -> int:
        """Jobs one loaded instance runs at once (``workload_limits.parallel_jobs``,
        default 1): admission and the scheduler start that many jobs of the role."""
        return int(self.workload_limits.get("parallel_jobs", 1))

    @property
    def memory_per_job(self) -> bool:
        """Every job running at once needs the whole peak for itself (per-job processes);
        otherwise one peak covers all ``parallel_jobs`` of the loaded instance."""
        return bool(self.workload_limits.get("memory_per_job", False))

    @property
    def eligibility_reasons(self) -> tuple[str, ...]:
        """Hard operational blockers only; unknown residency is not a zero cost."""
        reasons = list(self.exclusion_reasons)
        if not self.adapter or not self.adapter_available:
            reasons.append("Adapter is unavailable")
        if self.peak_vram_gib is None or self.peak_ram_gib is None:
            reasons.append("Unknown resource cost")
        return tuple(reasons)

    @property
    def audit_reasons(self) -> tuple[str, ...]:
        """Distribution findings never double as operational exclusions."""
        reasons = list(self.audit_warnings)
        if not self.stack_complete:
            reasons.append("Complete transitive stack has not been audited")
        evidence = {e.asset_id: e for e in self.eligibility_evidence}
        if not self.asset_ids:
            reasons.append("No audited runtime/asset manifest")
        for asset_id in self.asset_ids:
            if asset_id not in evidence or not evidence[asset_id].verified:
                reasons.append(f"Missing exact EU/commercial/anonymous evidence: {asset_id}")
        return tuple(reasons)

    @property
    def eligible(self) -> bool:
        return not self.eligibility_reasons

    @property
    def distribution_eligible(self) -> bool:
        return self.eligible and not self.audit_reasons

    def to_dict(self) -> dict[str, Any]:
        return {
            "id": self.id, "label": self.label or self.id, "capability": self.capability,
            "model_ids": list(self.model_ids), "asset_ids": list(self.asset_ids),
            "peak_vram_gib": self.peak_vram_gib, "resident_vram_gib": self.resident_vram_gib,
            "peak_ram_gib": self.peak_ram_gib, "resident_ram_gib": self.resident_ram_gib,
            "quality": self.quality,
            "devices": list(self.devices), "adapter": self.adapter,
            "adapter_available": self.adapter_available, "stack_complete": self.stack_complete,
            "eligible": self.eligible, "eligibility_reasons": list(self.eligibility_reasons),
            "distribution_eligible": self.distribution_eligible,
            "audit_warnings": list(self.audit_warnings), "audit_reasons": list(self.audit_reasons),
            "eligibility_evidence": [e.to_dict() for e in self.eligibility_evidence],
            "shared_resources": [dict(vars(r)) for r in self.shared_resources],
            "workload_limits": dict(self.workload_limits),
            "adapter_options": dict(self.adapter_options),
            **({"placement": self.placement.to_dict()} if self.placement else {}),
        }


class PipelineCatalog:
    """Immutable inventory. Candidates include excluded rows for GUI diagnostics."""

    def __init__(self, pipelines: Iterable[PipelineDescriptor], *,
                 capabilities: Mapping[str, bool] | None = None) -> None:
        entries = tuple(pipelines)
        if any(not isinstance(p, PipelineDescriptor) for p in entries):
            raise ConfigurationError("Catalog entries must be pipeline descriptors")
        self._pipelines = MappingProxyType({p.id: p for p in entries})
        if len(self._pipelines) != len(entries):
            raise ConfigurationError("Duplicate pipeline IDs")
        supported = {key: any(p.capability == key for p in entries) for key in CAPABILITIES}
        if capabilities is not None:
            if (set(capabilities) - set(CAPABILITIES)
                    or any(type(v) is not bool for v in capabilities.values())):
                raise ConfigurationError("Invalid capability support map")
            supported.update(capabilities)
        if any(not supported[p.capability] for p in entries):
            raise ConfigurationError("Unsupported capabilities cannot contain implemented pipelines")
        self.capabilities = MappingProxyType(supported)
        shared: dict[str, SharedResource] = {}
        for pipeline in entries:
            for resource in pipeline.shared_resources:
                if resource.asset_id in shared and shared[resource.asset_id] != resource:
                    raise ConfigurationError("Conflicting shared allocation estimates")
                shared[resource.asset_id] = resource
        self.revision = hashlib.sha256(json.dumps({
            "capabilities": supported,
            "pipelines": [p.to_dict() for p in sorted(entries, key=lambda p: p.id)],
        }, sort_keys=True, allow_nan=False).encode()).hexdigest()

    def __iter__(self):
        return iter(self._pipelines.values())

    def get(self, pipeline_id: str) -> PipelineDescriptor:
        return self._pipelines[pipeline_id]

    def candidates(self, capability: str) -> tuple[PipelineDescriptor, ...]:
        if capability not in self.capabilities:
            raise ConfigurationError(f"Unknown capability: {capability}")
        return tuple(sorted((p for p in self if p.capability == capability), key=lambda p: p.id))

    @classmethod
    def default(cls, catalog: Catalog | None = None) -> PipelineCatalog:
        """Restore working adapters while retaining all distribution findings.

        No shippable flag or provisional estimate constitutes audit approval.
        Visual cache readiness is checked by provisioning, not catalog discovery.
        """
        audit = _load_evidence()
        runtime = RuntimeCatalog.default().get("llama.cpp")
        entries = []
        for model in catalog if catalog is not None else Catalog.default():
            modality = model.modality.value
            if modality not in ("text", "tts", "stt") or model.id == "silero-vad":
                continue
            capability = "agentic" if modality == "text" else modality
            text = modality == "text"
            runtime_id = (f"runtime:{runtime.id}:{runtime.version}:{runtime.variant}"
                          if text else "runtime:sherpa-onnx")
            assets = (model.id, runtime_id)
            if modality == "stt":
                assets += ("silero-vad",)
            record = audit.get("models", {}).get(model.id)
            evidence = ()
            warnings = [
                "Resource profiles are provisional; full-pipeline resident/peak costs unmeasured",
            ]
            if (not isinstance(record, dict)
                    or record.get("descriptor_sha256") != _deployment_fingerprint(model)):
                warnings.append("No matching exact deployment audit evidence for this descriptor")
            else:
                evidence = (EligibilityEvidence(
                    asset_id=model.id, revision=record["revision"],
                    license_expression=record["license_expression"],
                    license_source=record["license_source"],
                    download_source=record["download_source"], checked_at=audit["checked_at"],
                    eu_commercial=record["eu_commercial"],
                    anonymous_download=record["anonymous_download"], notes=record["notes"],
                ),)
                warnings.extend(record["blockers"])
                if text and model.source_url != record["download_source"]:
                    warnings.append(
                        "Provisioner still uses floating /resolve/main/ URL, not audited revision"
                    )
            if text:
                warnings.append(
                    "Native binary closure/notice delivery not fully audited: llama.cpp, "
                    "LLVM OpenMP, CUDA cudart/cuBLAS and bundled UI dependencies"
                )
            else:
                warnings.extend((
                    "Speech extra is unpinned and not automatically provisioned: "
                    "sherpa-onnx/core, ONNX Runtime, NumPy, sounddevice/PortAudio, CFFI",
                    "Published sherpa Windows build enables TTS and statically links "
                    "GPL-3.0-or-later eSpeak via piper-phonemize; corresponding-source "
                    "and distribution boundary obligations unresolved (also affects STT)",
                ))
            if model.removal_flag:
                warnings.insert(0, f"Flagged for removal (not open source): {model.removal_flag}")
            for device in (("cuda",) if text else ("cpu",)):
                cuda_ram = min(model.ram_gb, 2.0) if text and device == "cuda" else model.ram_gb
                # llama.cpp allocates weights, KV cache and compute buffers when the
                # server starts; a request allocates no further device memory (L4,
                # 2026-11-29, granite-4.2-8b q4km ctx 4096: 6.3 GiB resident, +2 MiB
                # during a 200-token chat). Resident therefore equals the peak.
                cuda_resident = model.vram_gb if text and device == "cuda" else None
                resident_ram = None
                limits: dict[str, Any] = {}
                if model.placement is not None:
                    # One adaptive pipeline, not :cuda/:hybrid twins: equal quality
                    # would make the resolver prefer the lower-VRAM twin even on a
                    # GPU that holds everything. Full-GPU costs here; resolution
                    # re-costs it for the device budget. Host buffers are also
                    # allocated at startup, so resident RAM equals the peak.
                    full = model.placement.plan(model.placement.full_vram_gib)
                    cuda_resident = full.vram_gib
                    cuda_ram = resident_ram = full.ram_gib
                    limits["placement"] = "adaptive: MoE experts offload to RAM when VRAM is short"
                entries.append(PipelineDescriptor(
                    id=f"{model.id}:{device}", capability=capability,
                    model_ids=(model.id,), asset_ids=assets,
                    peak_vram_gib=(cuda_resident if model.placement is not None
                                   else model.vram_gb if device == "cuda" else 0.0),
                    resident_vram_gib=cuda_resident, peak_ram_gib=cuda_ram,
                    resident_ram_gib=resident_ram, placement=model.placement,
                    quality=model.quality, devices=(device,),
                    adapter="llama.cpp" if text else "sherpa-onnx",
                    stack_complete=False, audit_warnings=tuple(dict.fromkeys(warnings)),
                    eligibility_evidence=evidence,
                    workload_limits={
                        "resource_profile": "provisional, unmeasured",
                        # context = default per-call window and n_ctx at load;
                        # max_context = largest window a call may grow n_ctx to (a
                        # placement step may lower it to what memory allows).
                        **({"context": model.params.get("context", 4096),
                            "max_context": model.params.get(
                                "max_context", model.params.get("context", 4096))}
                           if text else {}),
                        **limits,
                    },
                    adapter_options={"n_gpu_layers": 0 if device == "cpu" else 99} if text else {},
                    label=f"{model.family} / {model.id} ({device})",
                ))
        # Discover trusted local metadata only. Never construct a host or claim that
        # these cached-only stacks can be automatically installed. image_to_3d/animation rows
        # get key/file/snapshot checks (no git) so an incomplete backend is excluded
        # and can never outrank the placeholder; pins are re-verified per job.
        from .visual import (ANIMATION_PROFILE, DREAMSHAPER, DREAMSHAPER_PROFILE, DUST,
                             DUST_PROFILE, RECONSTRUCTIONS)
        from .visual_deployment import (VISUAL_PIPELINES, deployment_reasons, visual_backend,
                                        visual_config_path)
        from .visual_placeholder import PLACEHOLDER_PIPELINES

        deployment = visual_config_path()
        deployed = visual_backend(deployment)  # Reads JSON only; one per catalog.
        legacy = {"image_to_3d": (6.0, 4.0)}
        for capability in ("image", "object_3d", "image_to_3d", "animation"):
            for pipeline_id in VISUAL_PIPELINES[capability]:
                spec = RECONSTRUCTIONS.get(pipeline_id)
                warnings = [
                    "Visual full-stack distribution audit is incomplete; no approval is recorded",
                    "Cached-only visual workers; automatic visual provisioning is unavailable",
                ]
                resident_vram, resident_ram = 0.0, None
                limits: dict[str, Any] = {}
                if pipeline_id == DUST:
                    peak_vram, peak_ram = DUST_PROFILE["peak_vram_gib"], DUST_PROFILE["peak_ram_gib"]
                    resident_vram = DUST_PROFILE["resident_vram_gib"]
                    resident_ram = DUST_PROFILE["resident_ram_gib"]
                    quality, profile = 1.0, "measured at load (2026-12-21)"
                    limits["parallel_jobs"] = DUST_PROFILE["parallel_jobs"]
                    warnings.insert(1, "Dust weights are CC BY-NC 4.0 (non-commercial); "
                                       "local free-game use only")
                    label = f"{pipeline_id} (Dust 4B sand3d programs, built in Blender)"
                elif pipeline_id == DREAMSHAPER:
                    peak_vram = DREAMSHAPER_PROFILE["peak_vram_gib"]
                    peak_ram = DREAMSHAPER_PROFILE["peak_ram_gib"]
                    resident_vram = DREAMSHAPER_PROFILE["resident_vram_gib"]
                    resident_ram = DREAMSHAPER_PROFILE["resident_ram_gib"]
                    quality, profile = 1.0, "measured resident worker + headroom (0113)"
                    label = f"{pipeline_id} (resident visual worker)"
                elif capability == "animation":
                    peak_vram = ANIMATION_PROFILE["peak_vram_gib"]
                    peak_ram = ANIMATION_PROFILE["peak_ram_gib"]
                    quality, profile = 1.0, "VRAM measured per job (2026-12-21); RAM provisional"
                    limits.update(parallel_jobs=ANIMATION_PROFILE["parallel_jobs"],
                                  memory_per_job=True)
                    label = f"{pipeline_id} (rig, motion and retarget workers)"
                elif spec is None:
                    peak_vram, peak_ram = legacy[capability]
                    quality, profile = 1.0, "provisional, unmeasured"
                    warnings.insert(1, "Resource profiles are provisional; "
                                       "full-pipeline peak costs unmeasured")
                    label = f"{pipeline_id} (cached visual worker)"
                else:
                    peak_vram, peak_ram = spec.peak_vram_gib, spec.peak_ram_gib
                    resident_vram, resident_ram = spec.resident_vram_gib, spec.resident_ram_gib
                    quality = spec.quality
                    profile = "measured resident worker + headroom (0113)"
                    if spec.parallel_jobs > 1:
                        limits["parallel_jobs"] = spec.parallel_jobs
                    warnings.insert(1, "Non-commercial or unaudited licence terms may apply; "
                                       "local free-game use only")
                    label = f"{pipeline_id} ({spec.label})"
                if not deployment.is_file():
                    warnings.append("Cached visual deployment configuration is missing")
                exclusions: tuple[str, ...] = ()
                if capability in ("object_3d", "image_to_3d", "animation"):
                    exclusions = tuple(f"Cached deployment incomplete: {reason}"
                                       for reason in deployment_reasons(
                                           deployed, capability, pipeline_id))
                entries.append(PipelineDescriptor(
                    id=pipeline_id, capability=capability,
                    model_ids=(), asset_ids=(f"visual:{capability}",),
                    peak_vram_gib=peak_vram, resident_vram_gib=resident_vram,
                    peak_ram_gib=peak_ram, resident_ram_gib=resident_ram,
                    quality=quality, adapter="visual-worker", audit_warnings=tuple(warnings),
                    exclusion_reasons=exclusions,
                    workload_limits={"resource_profile": profile, **limits},
                    adapter_options={"deployment_config": str(deployment)},
                    label=label,
                ))
            entries.append(PipelineDescriptor(
                id=PLACEHOLDER_PIPELINES[capability], capability=capability,
                model_ids=(), asset_ids=(f"placeholder:{capability}",),
                peak_vram_gib=0.0, resident_vram_gib=0.0,
                peak_ram_gib=0.05, resident_ram_gib=0.0,
                quality=0.25, devices=("cpu",), adapter="visual-placeholder",
                audit_warnings=(
                    "Deterministic CPU placeholder asset generator (colored labeled boxes)",
                ),
                workload_limits={"resource_profile": "placeholder-cpu"},
                adapter_options={"placeholder": True},
                label=f"{PLACEHOLDER_PIPELINES[capability]} (labeled box placeholder)",
            ))
        return cls(entries, capabilities=dict.fromkeys(CAPABILITIES, True))