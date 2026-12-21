"""Single-worker priority provisioning shared by startup prefetch and demand.

``ProvisioningCoordinator(selections, assets, storage=..., startup_prefetch=False)``
accepts resolved ``capability -> PipelineDescriptor`` and an adapter inventory.
Construction validates the complete graph/eligibility before starting any I/O.
``start`` is nonblocking; ``request`` promotes demand and returns a Future;
``status`` returns immutable diagnostics. ``cancel`` cancels one capability, not
shared work. ``stop`` signals cooperative cancellation and joins the worker.

Adapters must check the cancellation event between blocking operations and report
``AssetProgress``. A runtime callback MUST stage/publish with ManagedStorage (or
verify an existing external runtime); the coordinator never adopts runtime paths.
"""

from __future__ import annotations

import heapq
import itertools
import threading
from concurrent.futures import CancelledError, Future
from dataclasses import asdict, dataclass
from typing import Callable, Iterable, Mapping

from orchestrator.catalog import Catalog, ModelDescriptor
from orchestrator.pipelines import PipelineDescriptor
from orchestrator.storage import ManagedStorage, StorageLease
from orchestrator.store import ModelStore

DEFAULT_PRIORITY = ("stt", "tts", "agentic", "image", "object_3d", "image_to_3d", "animation")


@dataclass(frozen=True)
class AssetProgress:
    state: str = "downloading"
    completed_bytes: int = 0
    total_bytes: int = 0

    def __post_init__(self) -> None:
        if self.state not in ("downloading", "installing"):
            raise ValueError("Progress state must be downloading or installing")
        if (type(self.completed_bytes) is not int or type(self.total_bytes) is not int
                or min(self.completed_bytes, self.total_bytes) < 0
                or (self.total_bytes and self.completed_bytes > self.total_bytes)):
            raise ValueError("Invalid byte progress")


ProgressReporter = Callable[[AssetProgress], None]
AssetInstaller = Callable[[threading.Event, ProgressReporter], object]


@dataclass(frozen=True)
class AssetAdapter:
    asset_id: str
    ensure: AssetInstaller
    is_ready: Callable[[], bool]
    dependencies: tuple[str, ...] = ()


@dataclass(frozen=True)
class ProvisioningError:
    code: str
    message: str
    retryable: bool
    asset_id: str


@dataclass(frozen=True)
class CapabilityStatus:
    capability: str
    state: str
    blocking_asset: str | None
    completed_bytes: int
    total_bytes: int
    ready_assets: int
    total_assets: int
    error: ProvisioningError | None = None
    cancelled: bool = False

    def to_dict(self) -> dict:
        return asdict(self)


@dataclass
class _AssetState:
    state: str = "queued"
    priority: tuple[int, int] = (2, 0)
    progress: AssetProgress = AssetProgress()
    error: ProvisioningError | None = None
    cancellation: threading.Event | None = None


def model_asset(store: ModelStore, model: ModelDescriptor, *,
                dependencies: Iterable[str] = ()) -> AssetAdapter:
    """Bridge existing ModelStore.ensure; cancellation is checked per chunk."""
    dependencies = tuple(dependencies)
    def ensure(cancel: threading.Event, report: ProgressReporter) -> object:
        if cancel.is_set():
            raise CancelledError()

        def progress(label: str, done: int, total: int) -> None:
            if cancel.is_set():
                raise CancelledError()
            report(AssetProgress("downloading", done, total))

        result = store.ensure(model, progress=progress, dependencies=dependencies)
        if cancel.is_set():
            raise CancelledError()
        report(AssetProgress("installing"))
        return result

    return AssetAdapter(model.id, ensure, lambda: store.is_installed(model), tuple(dependencies))


def asset_adapters(store: ModelStore, catalog: Catalog, asset_ids: Iterable[str], *,
                   runtime_ensure: Callable[[str, threading.Event, ProgressReporter], object]
                   | None = None,
                   runtime_ready: Callable[[str], bool] | None = None,
                   dependencies: Mapping[str, tuple[str, ...]] | None = None
                   ) -> dict[str, AssetAdapter]:
    """Build model adapters and optional runtime adapters; unknown assets fail closed.

    Runtime callbacks receive the exact asset ID, cancellation Event and progress
    reporter. Both ensure and readiness callbacks are mandatory for non-model IDs.
    """
    models = {model.id: model for model in catalog}
    dependency_map = dependencies or {}
    requested = set(asset_ids)
    pending = list(requested)
    while pending:
        for dependency in dependency_map.get(pending.pop(), ()):
            if dependency not in requested:
                requested.add(dependency)
                pending.append(dependency)
    result = {}
    for asset_id in sorted(requested):
        deps = dependency_map.get(asset_id, ())
        if asset_id in models:
            result[asset_id] = model_asset(store, models[asset_id], dependencies=deps)
        elif runtime_ensure is not None and runtime_ready is not None:
            result[asset_id] = AssetAdapter(
                asset_id,
                lambda cancel, report, key=asset_id: runtime_ensure(key, cancel, report),
                lambda key=asset_id: runtime_ready(key), tuple(deps))
        else:
            raise ValueError(f"No provisioning adapter for {asset_id}")
    return result


class ProvisioningCoordinator:
    def __init__(self, selections: Mapping[str, PipelineDescriptor],
                 assets: Mapping[str, AssetAdapter], *, storage: ManagedStorage | None = None,
                 startup_prefetch: bool = True,
                 priority: Iterable[str] = DEFAULT_PRIORITY) -> None:
        self._selections = dict(selections)
        self._assets = dict(assets)
        self._storage = storage
        self._prefetch = startup_prefetch
        order = tuple(priority)
        if len(set(order)) != len(order):
            raise ValueError("Duplicate capability priorities")
        self._rank = {key: index for index, key in enumerate(order)}
        self._roots: dict[str, tuple[str, ...]] = {}
        for capability, pipeline in self._selections.items():
            if capability != pipeline.capability or not pipeline.eligible:
                raise ValueError(f"Ineligible or misassigned pipeline: {pipeline.id}")
            if not set(pipeline.model_ids).issubset(pipeline.asset_ids):
                raise ValueError("Pipeline model IDs must be included in asset IDs")
            self._roots[capability] = self._ordered(pipeline.asset_ids)
            if set(self._roots[capability]) != set(pipeline.asset_ids):
                raise ValueError("Transitive dependencies must belong to the audited asset manifest")
        self._states = {key: _AssetState() for roots in self._roots.values() for key in roots}
        self._condition = threading.Condition(threading.RLock())
        self._queue: list[tuple[int, int, int, str]] = []
        self._sequence = itertools.count()
        self._futures: dict[str, Future] = {}
        self._active: set[str] = set()
        self._cancelled: set[str] = set()
        self._lease: StorageLease | None = None
        self._thread: threading.Thread | None = None
        self._stopping = False
        self._running_asset: str | None = None

    def _ordered(self, roots: Iterable[str]) -> tuple[str, ...]:
        ordered: list[str] = []
        visiting: set[str] = set()
        visited: set[str] = set()

        def visit(key: str) -> None:
            if key in visiting:
                raise ValueError(f"Asset dependency cycle: {key}")
            if key in visited:
                return
            if key not in self._assets or self._assets[key].asset_id != key:
                raise ValueError(f"Missing asset adapter: {key}")
            visiting.add(key)
            for dependency in self._assets[key].dependencies:
                visit(dependency)
            visiting.remove(key)
            visited.add(key)
            ordered.append(key)

        for key in roots:
            visit(key)
        return tuple(ordered)

    def start(self) -> None:
        with self._condition:
            if self._stopping:
                raise RuntimeError("Coordinator has stopped")
            if self._thread is not None:
                return
            if self._storage is not None:
                self._lease = self._storage.lease(self._states, kind="selection")
            if self._prefetch:
                for capability in sorted(self._roots, key=lambda key: (
                        self._rank.get(key, len(self._rank)), key)):
                    self._enqueue(capability, demand=False)
            self._thread = threading.Thread(target=self._run, name="asset-provisioning", daemon=True)
            self._thread.start()

    def _enqueue(self, capability: str, *, demand: bool) -> Future:
        if capability not in self._roots:
            raise KeyError(capability)
        future = self._futures.get(capability)
        retry = future is not None and future.done() and not (
            not future.cancelled() and future.exception() is None)
        if future is None or retry:
            future = Future()
            self._futures[capability] = future
            if retry:
                for key in self._roots[capability]:
                    state = self._states[key]
                    if state.state in ("failed", "cancelled"):
                        self._states[key] = _AssetState()
        self._cancelled.discard(capability)
        self._active.add(capability)
        priority = (0 if demand else 1, self._rank.get(capability, len(self._rank)))
        for key in self._roots[capability]:
            state = self._states[key]
            if state.state in ("ready", "downloading", "installing", "failed"):
                continue
            if priority < state.priority or state.state == "cancelled":
                state.priority = priority
                state.state = "queued"
                heapq.heappush(self._queue, (*priority, next(self._sequence), key))
        self._settle()
        self._condition.notify_all()
        return future

    def request(self, capability: str) -> Future:
        with self._condition:
            self.start()
            return self._enqueue(capability, demand=True)

    def cancel(self, capability: str) -> None:
        with self._condition:
            if capability not in self._roots:
                raise KeyError(capability)
            self._cancelled.add(capability)
            self._active.discard(capability)
            future = self._futures.get(capability)
            if future is not None:
                future.cancel()
            needed = {key for cap in self._active for key in self._roots[cap]}
            for key in self._roots[capability]:
                if key not in needed:
                    state = self._states[key]
                    if state.cancellation is not None:
                        state.cancellation.set()
                    if state.state == "queued":
                        state.state = "cancelled"
            self._condition.notify_all()

    def _status(self, capability: str) -> CapabilityStatus:
        roots = self._roots[capability]
        states = [self._states[key] for key in roots]
        error = next((state.error for state in states if state.error), None)
        missing = [key for key in roots if self._states[key].state != "ready"]
        cancelled = capability in self._cancelled
        running = next((key for key in missing if self._states[key].state in (
            "downloading", "installing")), None)
        state = ("cancelled" if cancelled else "failed" if error else "ready" if not missing
                 else self._states[running].state if running else "queued")
        return CapabilityStatus(capability, state, running or (missing[0] if missing else None),
                                sum(s.progress.completed_bytes for s in states),
                                sum(s.progress.total_bytes for s in states),
                                len(roots) - len(missing), len(roots), error, cancelled)

    def status(self, capability: str | None = None) -> CapabilityStatus | dict[str, CapabilityStatus]:
        with self._condition:
            if capability is not None:
                return self._status(capability)
            return {key: self._status(key) for key in self._roots}

    def _settle(self) -> None:
        for capability, future in self._futures.items():
            if future.done():
                continue
            status = self._status(capability)
            if status.state == "ready":
                future.set_result(status)
            elif status.state == "failed":
                assert status.error is not None
                future.set_exception(ProvisioningFailed(status.error))

    def _run(self) -> None:
        while True:
            with self._condition:
                while not self._queue and not self._stopping:
                    self._condition.wait()
                if self._stopping:
                    return
                tier, rank, _, key = heapq.heappop(self._queue)
                state = self._states[key]
                if state.state != "queued" or state.priority != (tier, rank):
                    continue
                dependencies = self._assets[key].dependencies
                failed = next((self._states[d].error for d in dependencies
                               if self._states[d].error), None)
                if failed:
                    state.state = "failed"
                    state.error = failed
                    self._settle()
                    continue
                if any(self._states[d].state != "ready" for d in dependencies):
                    # A promoted parent may have been queued before its dependency's
                    # latest priority entry; put it behind that dependency.
                    heapq.heappush(self._queue, (tier, rank, next(self._sequence), key))
                    continue
                state.state = "downloading"
                cancel = threading.Event()
                state.cancellation = cancel
                self._running_asset = key

            def report(progress: AssetProgress) -> None:
                if cancel.is_set():
                    raise CancelledError()
                with self._condition:
                    state.state = progress.state
                    state.progress = progress
                    self._condition.notify_all()

            error = None
            cancelled = False
            try:
                adapter = self._assets[key]
                if not adapter.is_ready():
                    adapter.ensure(cancel, report)
                if cancel.is_set():
                    raise CancelledError()
                if not adapter.is_ready():
                    raise RuntimeError("Asset adapter completed without a verified installation")
            except CancelledError:
                cancelled = True
            except Exception as exc:
                error = ProvisioningError(getattr(exc, "code", "PROVISIONING_FAILED"), str(exc),
                                          bool(getattr(exc, "retryable", True)), key)
            with self._condition:
                state.state = "cancelled" if cancelled else "failed" if error else "ready"
                state.error = error
                state.cancellation = None
                self._running_asset = None
                if cancelled and not self._stopping:
                    # Demand can arrive while a previously cancelled adapter is
                    # unwinding. Keep that new Future alive and retry the asset.
                    consumers = [cap for cap in self._active if key in self._roots[cap]]
                    if consumers:
                        state.state = "queued"
                        state.priority = (0, min(self._rank.get(cap, len(self._rank))
                                                 for cap in consumers))
                        heapq.heappush(self._queue, (*state.priority,
                                                   next(self._sequence), key))
                self._settle()
                self._condition.notify_all()

    def request_stop(self) -> None:
        """Signal cancellation without joining adapters or releasing their leases."""
        with self._condition:
            self._stopping = True
            for capability in self._roots:
                self.cancel(capability)
            self._condition.notify_all()

    def stop(self, *, timeout: float | None = None) -> None:
        self.request_stop()
        with self._condition:
            worker = self._thread
        if worker is not None and worker is not threading.current_thread():
            worker.join(timeout)
            if worker.is_alive():
                raise TimeoutError("Provisioning adapter has not acknowledged cancellation")
        with self._condition:
            if self._lease is not None:
                self._lease.close()
                self._lease = None


class ProvisioningFailed(RuntimeError):
    def __init__(self, error: ProvisioningError) -> None:
        self.error = error
        super().__init__(error.message)