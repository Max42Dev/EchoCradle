"""Fixed-portfolio admission. Native requests own lanes and leases to completion."""
from __future__ import annotations

import threading
from contextlib import contextmanager, nullcontext
from typing import Any, Callable, Iterator

from .errors import OrchestratorError
from .resolution import HardwareSnapshot, ResolvedConfiguration, _budget
from .storage import ManagedStorage


class AdmissionError(OrchestratorError):
    retryable = True

    def __init__(self, capability: str, *, code: str = "INSUFFICIENT_RESOURCES",
                 resource: str = "concurrency", required_gib: float = 0,
                 available_gib: float = 0) -> None:
        self.code = code
        self.capability = capability
        self.resource = resource
        self.required_gib = required_gib
        self.available_gib = available_gib
        super().__init__(f"{code}: {capability} {resource}: "
                         f"required {required_gib:g}, available {available_gib:g} GiB")

    def to_dict(self) -> dict:
        return {**vars(self), "message": str(self), "retryable": self.retryable}


class RuntimeAdmission:
    """Retain loaded models until memory pressure requires inactive eviction.

    Concurrency is independent of residency: individual hosts serialize requests,
    and GPU generators retain the shared lane until exhausted or explicitly closed.
    Overlapping CPU work is admitted against live memory and active reservations.
    """

    def __init__(self, resolved: ResolvedConfiguration, storage: ManagedStorage,
                 hosts: dict[str, Any], snapshot: Callable[[], HardwareSnapshot],
                 load: Callable[[str], None]) -> None:
        self.resolved = resolved
        self.storage = storage
        self.hosts = hosts
        self._snapshot = snapshot
        self._load = load
        self.gpu_lock = threading.RLock()
        self._condition = threading.Condition(threading.RLock())
        self._lanes = {role: threading.RLock() for role in hosts}
        self._active: dict[str, int] = {}
        self._leases: dict[str, Any] = {}
        self._stopping = False

    def _unload(self, role: str) -> None:
        if role in self._active:
            raise AdmissionError(role, code="CONCURRENCY_NOT_SUPPORTED")
        self.hosts[role].unload()
        if self.hosts[role].loaded_model_id is not None:
            raise AdmissionError(role, code="UNLOAD_FAILED")
        lease = self._leases.pop(role, None)
        if lease is not None:
            lease.close()

    def _check_budget(self, role: str) -> None:
        if role in self._active:
            # A reentrant call owns this role's existing workspace reservation.
            return
        hardware = self._snapshot()
        device_id = self.resolved.budget.device_id
        device = next((d for d in hardware.devices if d.id == device_id), None)
        if device_id != "cpu" and device is None:
            raise AdmissionError(role, resource="device", code="DEVICE_UNAVAILABLE")
        budget = _budget(self.resolved.config, hardware, device)
        pipeline = self.resolved.selections[role]
        loaded = role in self._leases
        # Live free ALREADY excludes resident memory. Deduct only explicitly
        # measured residency, never infer residency from a full peak. Active
        # roles reserve their remaining workspace too: it may not be allocated
        # yet. If it is, charging it again is deliberately conservative.
        vram = float(pipeline.peak_vram_gib) - (
            pipeline.resident_vram_gib
            if loaded and pipeline.resident_vram_gib is not None else 0)
        ram = float(pipeline.peak_ram_gib) - (
            pipeline.resident_ram_gib if loaded and pipeline.resident_ram_gib is not None else 0)
        for other in self._active:
            if other != role:
                p = self.resolved.selections[other]
                vram += float(p.peak_vram_gib) - (
                    p.resident_vram_gib if p.resident_vram_gib is not None else 0)
                ram += float(p.peak_ram_gib) - (
                    p.resident_ram_gib if p.resident_ram_gib is not None else 0)
        for resource, required, available in (
            ("vram", vram, budget.ai_vram_gib), ("ram", ram, budget.ai_ram_gib),
        ):
            if required > available:
                raise AdmissionError(role, resource=resource, required_gib=required,
                                     available_gib=available)

    @contextmanager
    def request(self, role: str) -> Iterator[Any]:
        if role not in self.hosts or role not in self.resolved.selections:
            raise AdmissionError(role, code="UNSUPPORTED_CAPABILITY")
        pipeline = self.resolved.selections[role]
        lane = self.gpu_lock if role == "agentic" or pipeline.peak_vram_gib else nullcontext()
        with lane, self._lanes[role]:
            with self._condition:
                if self._stopping:
                    raise AdmissionError(role, code="ORCHESTRATOR_STOPPED")
                self._check_with_eviction(role)
                if role not in self._leases:
                    while True:
                        try:
                            self._load_with_lease(role)
                            break
                        except MemoryError:
                            # Estimates can miss native allocations. Each failed load
                            # is cleaned up; retries are bounded by inactive residents.
                            if not self._evict_inactive(role):
                                raise
                            self._check_with_eviction(role)
                self._active[role] = self._active.get(role, 0) + 1
            try:
                with self.storage.lease(pipeline.asset_ids, kind="job"):
                    yield self.hosts[role]
            finally:
                with self._condition:
                    self._active[role] -= 1
                    if not self._active[role]:
                        del self._active[role]
                    self._condition.notify_all()

    def _check_with_eviction(self, role: str) -> None:
        while True:
            try:
                self._check_budget(role)
                return
            except AdmissionError as error:
                if (error.code != "INSUFFICIENT_RESOURCES"
                        or not self._evict_inactive(role)):
                    raise

    def _evict_inactive(self, role: str) -> bool:
        # Insertion order gives deterministic oldest-loaded-first eviction. A fresh
        # snapshot after each unload decides whether any further eviction is needed.
        for other in tuple(self._leases):
            if other != role and other not in self._active:
                self._unload(other)
                return True
        return False

    def _load_with_lease(self, role: str) -> None:
        pipeline = self.resolved.selections[role]
        self._leases[role] = self.storage.lease(pipeline.asset_ids, kind="load")
        try:
            self._load(role)
        except BaseException:
            self._unload(role)
            raise

    def stop(self) -> None:
        with self._condition:
            self._stopping = True
            while self._active:
                self._condition.wait()
            for role in tuple(self._leases):
                self._unload(role)