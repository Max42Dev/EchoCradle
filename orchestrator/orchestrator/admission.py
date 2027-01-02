"""Fixed-portfolio admission: memory reservations, residency and eviction of idle models.

Jobs hold a ``Ticket`` from admission to completion. ``admit`` is a non-blocking
decision (the scheduler calls it); ``use`` loads the host if needed and holds the
role's lane and storage lease while the job runs. ``request`` combines both for
direct callers and raises instead of waiting when memory does not fit.
"""
from __future__ import annotations

import logging
import math
import threading
import time
from contextlib import contextmanager
from typing import Any, Callable, Iterable, Iterator

from . import service_log
from .errors import OrchestratorError
from .placement import MIN_EXPERT_CACHE_GIB
from .resolution import HardwareSnapshot, ResolvedConfiguration, _budget
from .storage import ManagedStorage

log = logging.getLogger(__name__)


class AdmissionError(OrchestratorError):
    retryable = True

    def __init__(self, capability: str, *, code: str = "INSUFFICIENT_RESOURCES",
                 resource: str = "concurrency", required_gib: float = 0,
                 available_gib: float = 0, reserved_gib: float = 0) -> None:
        self.code = code
        self.capability = capability
        self.resource = resource
        self.required_gib = required_gib
        self.available_gib = available_gib
        #: Part of ``required_gib`` held back for other (interactive) models.
        self.reserved_gib = reserved_gib
        super().__init__(f"{code}: {capability} {resource}: "
                         f"required {required_gib:g}, available {available_gib:g} GiB")

    def to_dict(self) -> dict:
        return {**vars(self), "message": str(self), "retryable": self.retryable}


class Ticket:
    """One job's reservation of a role's workspace; released exactly once."""

    def __init__(self, admission: RuntimeAdmission, role: str,
                 protected: frozenset[str]) -> None:
        self.admission = admission
        self.role = role
        self.protected = protected
        self.evicted: tuple[str, ...] = ()
        #: Polled while this ticket's model loads; a true result aborts the load.
        self.should_stop: Callable[[], bool] | None = None
        #: Called once the model is loaded, right before the job uses it (the job's
        #: run-time clock starts here, so a cold model load never eats its deadline).
        self.on_loaded: Callable[[], None] | None = None
        #: A preload loads only into free memory and never evicts another model.
        self.preloading = False
        #: VRAM the split of a placement-aware model was planned for at this admission
        #: (``None``: not placement-aware, or already loaded).
        self.vram_budget_gib: float | None = None
        self._released = False
        #: True while this ticket's model load runs (only then may it be preempted).
        self._load_running = False
        self._preempted = False

    @property
    def released(self) -> bool:
        return self._released

    def release(self) -> None:
        self.admission._release(self)

    def preempt(self) -> bool:
        """Abort this ticket's model load (the job has produced nothing yet).

        Honoured only while the load runs and can be stopped (``should_stop`` set);
        the load then raises ``AdmissionError("PREEMPTED")`` and leaves nothing
        resident. Returns False otherwise: a job whose model is loaded is never
        interrupted.
        """
        return self.admission._preempt(self)


class RuntimeAdmission:
    """Retain loaded models until memory pressure requires inactive eviction.

    Budget (VRAM, RAM and, on Windows, allocatable memory: a program's RAM and VRAM both
    count against RAM plus swap file): live free memory (which already excludes everything
    resident) minus the game reserve and safety margin must cover the request's peak
    (minus its measured resident share when loaded), the remaining workspace of every
    active job (a full peak while that job's model is still loading), and the workspace of
    every *resident* role in ``reserve``. Unknown residency is never credited.
    All jobs of a role share its one workspace (the peak covers every parallel job).
    Eviction unloads a loaded inactive model outside ``protected`` that holds the
    short resource (order: ``_victims``) and re-measures; nothing is evicted when
    even evicting every candidate could not make the request fit. Loading runs
    outside the admission lock with the role reserved, so a long model load never
    blocks other decisions.

    ``retain``: roles evicted only after other idle models (interactive models: a
    player waits on their reload, nobody waits on a background worker's).
    ``pinned``: roles never evicted once loaded.

    Placement-aware models (an MoE LLM split between VRAM and RAM) are re-planned at
    every load: the resolver's split is the upper bound; when evicting idle models
    cannot make that fit, the load gets the VRAM that is free now (a smaller expert
    cache, slower but available).

    A loaded, idle one gives VRAM back at once: before anything is evicted for VRAM (or
    allocatable memory, which shrinking frees too), its expert cache shrinks (the host's
    ``resize_vram``). ``regrow`` returns the VRAM once nothing runs. It also gives memory
    back when other programs took it: right after its load, before its next job and while
    nothing runs, so that Windows never refuses memory to the game.
    """

    def __init__(self, resolved: ResolvedConfiguration, storage: ManagedStorage,
                 hosts: dict[str, Any], snapshot: Callable[[], HardwareSnapshot],
                 load: Callable[[str], None], *, retain: Iterable[str] = (),
                 pinned: Iterable[str] = (),
                 clock: Callable[[], float] = time.monotonic) -> None:
        self.resolved = resolved
        self.storage = storage
        self.hosts = hosts
        self._snapshot = snapshot
        self._load = load
        self._condition = threading.Condition(threading.RLock())
        self._lanes = {role: threading.RLock() for role in hosts}
        self._active: dict[str, int] = {}
        self._leases: dict[str, Any] = {}
        self._loading: set[str] = set()
        self._stopping = False
        self._listeners: list[Callable[[], None]] = []
        #: Roles unloaded by eviction, in order (diagnostics and restore decisions).
        self.evictions: list[str] = []
        self.retain = frozenset(retain)
        self.pinned = frozenset(pinned)
        self._clock = clock
        #: Measured duration of each role's last successful load (its reload cost).
        self.load_seconds: dict[str, float] = {}
        #: Completed model loads (any role): each may have displaced cached files.
        self.loads = 0
        #: When each role last finished a load or a job (least recently used first).
        self._last_used: dict[str, float] = {}
        #: VRAM budget of each placement-aware role's split for its current/next load:
        #: the resolver's split is the upper bound; a load may get less (see
        #: ``_check_with_eviction``) instead of waiting for memory that never frees.
        self._allotted: dict[str, float] = {}

    # -- observation ---------------------------------------------------------

    def subscribe(self, listener: Callable[[], None]) -> None:
        """``listener()`` runs after every release, load, unload or eviction."""
        self._listeners.append(listener)

    def _changed(self) -> None:
        self._condition.notify_all()
        for listener in tuple(self._listeners):
            try:
                listener()
            except Exception:  # noqa: BLE001 - a listener never breaks admission
                pass

    def loaded(self, role: str) -> bool:
        with self._condition:
            return (role in self._leases and role not in self._loading
                    and self.hosts[role].loaded_model_id is not None)

    def price(self, role: str) -> float:
        """Seconds that having ``role`` loaded costs: nothing if it is, else its load, plus
        loading again what must go for it (the cheapest idle models). Arithmetic on the
        estimates, without a probe: for comparing PCs, never for admission."""
        # Atomic copies instead of the lock, like ``status``: the event loop asks this.
        if (role in self._leases and role not in self._loading
                and self.hosts[role].loaded_model_id is not None):
            return 0.0
        seconds = self._reload_cost(role)
        pipeline, budget = self.resolved.selections[role], self.resolved.budget
        others = [other for other in list(self._leases) if other != role]
        for resource, limit in (("vram", budget.ai_vram_gib), ("ram", budget.ai_ram_gib)):
            cap = self._cap(role)
            # A split takes what is there, down to its smallest size.
            needed = (self._least_vram(role) if cap is not None and resource == "vram"
                      else float((pipeline.peak_vram_gib if resource == "vram"
                                  else pipeline.peak_ram_gib) or 0))
            held = {other: (self._least_vram(other) if self._cap(other) is not None
                            and resource == "vram" else self._share(other, resource))
                    for other in others}
            missing = needed + sum(held.values()) - limit
            for other in sorted(others, key=self._reload_cost):
                if missing <= 0:
                    break
                if held[other] > 0:
                    missing -= held[other]
                    seconds += self._reload_cost(other)
                    others.remove(other)
        return seconds

    def _least_vram(self, role: str) -> float:
        placement = self.resolved.selections[role].placement
        return placement.gpu_base_vram_gib + MIN_EXPERT_CACHE_GIB

    def active(self, role: str) -> bool:
        with self._condition:
            return role in self._active

    def status(self) -> dict[str, Any]:
        """Diagnostics without the admission lock (the event loop must never wait on a
        probe or an eviction); built from atomic copies, so it may be a moment stale."""
        leases, loading = list(self._leases), set(self._loading)
        return {"loaded": [role for role in leases if role not in loading
                           and self.hosts[role].loaded_model_id is not None],
                "loading": sorted(loading), "active": dict(self._active),
                "evictions": list(self.evictions), "load_seconds": dict(self.load_seconds),
                "loads": self.loads}

    def hardware(self) -> HardwareSnapshot:
        """What the PC has free right now (a probe)."""
        return self._snapshot()

    def estimate(self, role: str) -> tuple[float, float]:
        """(VRAM, RAM) a loaded ``role`` is expected to hold, in GiB."""
        return self._share(role, "vram"), self._share(role, "ram")

    def pending_ram_gib(self) -> float:
        """RAM that active jobs may still allocate (their remaining workspace)."""
        with self._condition:
            return sum(self._workspace(role)[1] for role in self._active)

    # -- internals (hold the condition) ---------------------------------------

    def parallel(self, role: str) -> int:
        """Jobs ``role`` may run at once (its pipeline's ``parallel_jobs``)."""
        pipeline = self.resolved.selections.get(role)
        return pipeline.parallel_jobs if pipeline is not None else 1

    def _unload(self, role: str, *, force: bool = False) -> None:
        if role in self._active and not force:
            raise AdmissionError(role, code="CONCURRENCY_NOT_SUPPORTED")
        self.hosts[role].unload()
        if self.hosts[role].loaded_model_id is not None:
            raise AdmissionError(role, code="UNLOAD_FAILED")
        lease = self._leases.pop(role, None)
        if lease is not None:
            lease.close()

    def _forget_dead(self, role: str) -> None:
        """A host whose process died (cancel kill, crash) is no longer resident."""
        if (role in self._leases and role not in self._loading
                and self.hosts[role].loaded_model_id is None):
            self._leases.pop(role).close()
            try:
                self.hosts[role].unload()  # Release what the dead process left behind.
            except Exception:  # noqa: BLE001 - the process is already gone
                pass

    def _cap(self, role: str) -> float | None:
        """The resolver's VRAM budget for a placement-aware role (else ``None``)."""
        pipeline = self.resolved.selections[role]
        if pipeline.placement is None:
            return None
        cap = pipeline.adapter_options.get("vram_budget_gib")
        return float(cap) if cap is not None else None

    def _workspace(self, role: str) -> tuple[float, float]:
        pipeline = self.resolved.selections[role]
        loaded = role in self._leases and role not in self._loading
        cap = self._cap(role)
        if cap is not None:
            # Peak equals resident for a split: nothing left to allocate once loaded.
            plan = pipeline.placement.plan(self._allotted.get(role, cap))
            return (0.0, 0.0) if loaded else (plan.vram_gib, plan.ram_gib)
        vram = float(pipeline.peak_vram_gib) - (
            pipeline.resident_vram_gib if loaded and pipeline.resident_vram_gib is not None
            else 0)
        ram = float(pipeline.peak_ram_gib) - (
            pipeline.resident_ram_gib if loaded and pipeline.resident_ram_gib is not None
            else 0)
        return max(0.0, vram), max(0.0, ram)

    def _check_budget(self, role: str, reserve: Iterable[str] = ()) -> None:
        if role in self._active:
            # Another job of the role (or a reentrant call) already reserved the
            # workspace that all its jobs share.
            return
        hardware = self._snapshot()
        device_id = self.resolved.budget.device_id
        device = next((d for d in hardware.devices if d.id == device_id), None)
        if device_id != "cpu" and device is None:
            raise AdmissionError(role, resource="device", code="DEVICE_UNAVAILABLE")
        budget = _budget(self.resolved.config, hardware, device)
        # Live free ALREADY excludes resident memory. Deduct only explicitly
        # measured residency, never infer residency from a full peak. Active
        # roles reserve their remaining workspace too: it may not be allocated
        # yet. If it is, charging it again is deliberately conservative.
        vram, ram = own = self._workspace(role)
        for other in self._active:
            extra = self._workspace(other)
            vram, ram = vram + extra[0], ram + extra[1]
        reserved_vram = reserved_ram = 0.0
        for other in set(reserve):
            # Only resident roles hold a reservation: their next job must start at once.
            if (other == role or other not in self._leases or other in self._loading
                    or other not in self.resolved.selections):
                continue
            if other not in self._active:  # An active job's workspace is counted above.
                extra = self._workspace(other)
                reserved_vram, reserved_ram = reserved_vram + extra[0], reserved_ram + extra[1]
        checks = [
            ("vram", own[0], vram + reserved_vram, reserved_vram, budget.ai_vram_gib),
            ("ram", own[1], ram + reserved_ram, reserved_ram, budget.ai_ram_gib)]
        if hardware.available_commit_gib is not None:
            reserved = reserved_vram + reserved_ram
            checks.append(("commit", sum(own), vram + ram + reserved, reserved,
                           # Below the reserve it is negative: that much is missing too.
                           hardware.available_commit_gib - self.COMMIT_RESERVE_GIB))
        for resource, needed, required, reserved, available in checks:
            # A role that allocates none of a resource cannot overcommit it (CPU-only
            # TTS waited a minute for VRAM while the LLM loaded, exp. 0120).
            if needed > 0 and required > available:
                raise AdmissionError(role, resource=resource, required_gib=round(required, 3),
                                     available_gib=round(available, 3),
                                     reserved_gib=round(reserved, 3))

    def _share(self, other: str, resource: str) -> float:
        """Optimistic estimate of what unloading ``other`` frees (peak if unmeasured)."""
        if resource == "commit":
            return self._share(other, "vram") + self._share(other, "ram")
        pipeline = self.resolved.selections[other]
        if resource == "vram" and pipeline.placement is not None:
            return float(self.hosts[other].vram_budget_gib)  # Its size now, maybe shrunk.
        resident = (pipeline.resident_vram_gib if resource == "vram"
                    else pipeline.resident_ram_gib)
        peak = pipeline.peak_vram_gib if resource == "vram" else pipeline.peak_ram_gib
        return float(resident if resident is not None else peak or 0)

    def _bound(self, other: str, resource: str) -> float:
        """Most an idle ``other`` may hold: its resident estimate or its peak.

        Workers keep caches beyond their resident estimate (DreamShaper + TripoSG
        idle together held 7.5 GiB VRAM against 7.0 estimated), so judging
        feasibility by resident estimates alone can refuse an eviction that would
        succeed. Admission re-measures after every unload, so an upper bound here
        never over-evicts: it only stops the first unload from being ruled out.
        """
        if resource == "commit":
            return self._bound(other, "vram") + self._bound(other, "ram")
        pipeline = self.resolved.selections[other]
        if resource == "vram" and pipeline.placement is not None:
            return self._share(other, resource)
        peak = pipeline.peak_vram_gib if resource == "vram" else pipeline.peak_ram_gib
        return max(self._share(other, resource), float(peak or 0))

    def _reload_cost(self, other: str) -> float:
        """Seconds to load ``other`` again: measured, else ~1 s per resident GiB."""
        if other in self.load_seconds:
            return self.load_seconds[other]
        if self._cap(other) is not None:
            plan = self.resolved.selections[other].placement.plan(self._cap(other))
            return plan.vram_gib + plan.ram_gib
        return self._share(other, "vram") + self._share(other, "ram")

    def _victims(self, role: str, protected: frozenset[str],
                 keep: frozenset[str] = frozenset(), resource: str | None = None,
                 shortfall: float = 0.0) -> list[str]:
        """Idle models to unload for ``role``, best first (deterministic).

        Only models holding the short ``resource`` qualify: unloading a CPU-only
        model never frees VRAM (``None``: any idle model). Tiers: other idle models,
        then ``retain`` roles and ``keep`` roles (queued work needs them); the second
        tier is touched only when the first one together cannot cover
        ``shortfall``. Among those, a model that covers the shortfall alone goes first
        (one reload instead of several), then the cheapest to reload, then the least
        recently used, then load order. A fresh snapshot after each unload decides
        whether more must go. While another model works, a job waits for it instead
        of evicting a ``retain`` role: a 3D job threw out the LLM (70-200 s to load again)
        only to run beside a picture that was ready 6 s later.
        """
        order = {other: index for index, other in enumerate(self._leases)}
        waits = any(other != role for other in self._active)
        candidates = [other for other in self._leases
                      if other != role and other not in self._active
                      and other not in protected and other not in self._loading
                      and other not in self.pinned
                      and not (waits and other in self.retain)
                      and (resource is None or self._share(other, resource) > 0)]

        def tier(other: str) -> int:
            return int(other in self.retain or other in keep)

        pool = candidates
        if resource is not None:
            idle = [other for other in candidates if tier(other) == 0]
            if idle and sum(self._bound(o, resource) for o in idle) >= shortfall:
                pool = idle
        return sorted(pool, key=lambda other: (
            resource is not None and self._bound(other, resource) < shortfall,
            tier(other), self._reload_cost(other),
            self._last_used.get(other, -float("inf")), order[other]))

    def _frees(self, victims: list[str], resource: str) -> float:
        """Upper bound of what evicting ``victims`` frees, for the hopelessness check."""
        return sum(self._bound(other, resource) for other in victims)

    def _check_with_eviction(self, role: str, reserve: Iterable[str],
                             protected: frozenset[str],
                             keep: frozenset[str] = frozenset(),
                             preload: bool = False) -> list[str]:
        evicted: list[str] = []
        cap = self._cap(role)
        given = float("inf")  # What the split could still give at the last request.
        unloaded = role not in self._leases and role not in self._active
        if cap is not None and unloaded:
            self._allotted[role] = cap  # Each load starts from the full split.
        while True:
            try:
                self._check_budget(role, reserve)
                if cap is not None and unloaded:
                    self._leave_spare(role)
                return evicted
            except AdmissionError as error:
                if error.code != "INSUFFICIENT_RESOURCES":
                    raise
                shortfall = error.required_gib - error.available_gib
                elastic, spare = self._elastic(role) if error.resource != "ram" else (None, 0.0)
                # It gives memory in pieces and may round down: ask again (a reload takes
                # minutes) until a request changes nothing; then evictions must free the rest.
                if spare > given - self.MIN_SHRINK_GIB:
                    elastic, spare = None, 0.0
                if elastic is not None and spare >= shortfall:
                    given = spare
                    self._resize(elastic, -min(spare, max(
                        self.REGROW_STEP_GIB, shortfall + self.SHRINK_HEADROOM_GIB)))
                    continue
                victims = self._victims(role, protected, keep, error.resource,
                                        shortfall - spare)
                if not victims or shortfall > (self._frees(victims, error.resource)
                                               + (0.0 if elastic in victims else spare)):
                    if (cap is not None and unloaded and error.resource != "ram"
                            and not preload):
                        self._shrink(role, reserve, shortfall)
                        return evicted
                    raise  # Hopeless now: never evict a model for nothing.
                self._evict(victims[0])
                evicted.append(victims[0])

    #: VRAM a shrunken split leaves free for the live budget's drift.
    SHRINK_HEADROOM_GIB = 0.25
    #: A request that frees less than this changed nothing.
    MIN_SHRINK_GIB = 0.1
    #: Allocatable memory (RAM + swap file) kept for Windows, the game and drift. A start
    #: that runs into the limit crashes (Blender did beside Qwen4, exp. 0124).
    COMMIT_RESERVE_GIB = 2.0
    #: What an elastic model leaves of it for programs that start later. At 2 GiB, opening an
    #: editor crashed the game while it loaded (2026-12-31).
    SPARE_COMMIT_GIB = 4.0
    #: The same for its load, which cannot give anything back for over a minute while the game
    #: starts too (3 GiB taken by another program then left 0.1 GiB of 4).
    LOAD_SPARE_COMMIT_GIB = 6.0
    #: Least VRAM worth resizing for (the engine moves its cache in 0.5 GiB pieces).
    REGROW_STEP_GIB = 0.5

    def _shrink(self, role: str, reserve: Iterable[str], shortfall: float) -> None:
        """Re-plan an unloaded split for the VRAM free now (a smaller expert cache).

        Raises the original shortage when no smaller split fits VRAM and RAM."""
        pipeline = self.resolved.selections[role]
        full = self._allotted[role]
        current = pipeline.placement.plan(full).vram_gib
        allotted = math.floor(max(0.0, current - shortfall - self.SHRINK_HEADROOM_GIB) * 1e6) / 1e6
        if pipeline.placement.plan(allotted).fits_vram:
            self._allotted[role] = allotted
            try:
                self._check_budget(role, reserve)
                return
            except AdmissionError:
                pass
        self._allotted[role] = full
        self._check_budget(role, reserve)  # Raises the shortage with the full split.

    def _elastic(self, role: str) -> tuple[str | None, float]:
        """The loaded, idle model that can shrink for ``role`` now, and by how many GiB."""
        for other in self._leases:
            if (other != role and other not in self._active and other not in self._loading
                    and self._cap(other) is not None
                    and hasattr(self.hosts[other], "resize_vram")):
                placement = self.resolved.selections[other].placement
                floor = placement.gpu_base_vram_gib + MIN_EXPERT_CACHE_GIB
                return other, max(0.0, self.hosts[other].vram_budget_gib - floor)
        return None, 0.0

    def _resize(self, role: str, gib: float) -> None:
        """Grow (or, negative, shrink) a loaded model's VRAM by about ``gib``."""
        device_id = self.resolved.budget.device_id
        device = next(d for d in self._snapshot().devices if d.id == device_id)
        try:
            now = self.hosts[role].resize_vram(gib, device.free_vram_gib)
        except Exception as error:  # noqa: BLE001 - it keeps its size; eviction still works
            log.warning("%s kept its VRAM: %s", role, error)
        else:
            log.info("%s now uses %.2f GiB VRAM (asked for %+.2f)", role, now, gib)

    def _leave_spare(self, role: str) -> None:
        """Load a split a little smaller when its full size would use up what Windows can
        allocate: a load takes over a minute, and the game often starts meanwhile."""
        free = self._snapshot().available_commit_gib
        if free is None:
            return
        placement = self.resolved.selections[role].placement
        plan = placement.plan(self._allotted[role])
        missing = self.LOAD_SPARE_COMMIT_GIB - (free - plan.vram_gib - plan.ram_gib)
        smaller = max(plan.vram_gib - missing,
                      placement.gpu_base_vram_gib + MIN_EXPERT_CACHE_GIB)
        if smaller < plan.vram_gib:
            self._allotted[role] = smaller

    def _relieve(self, role: str) -> None:
        """Shrink the loaded, elastic ``role`` when Windows has little left to allocate."""
        if (role not in self._leases or role in self._loading or self._cap(role) is None
                or not hasattr(self.hosts[role], "resize_vram")):
            return
        free = self._snapshot().available_commit_gib
        placement = self.resolved.selections[role].placement
        spare = (self.hosts[role].vram_budget_gib - placement.gpu_base_vram_gib
                 - MIN_EXPERT_CACHE_GIB)
        if free is not None and spare >= self.REGROW_STEP_GIB:
            missing = self.SPARE_COMMIT_GIB - free
            if missing >= self.REGROW_STEP_GIB:
                self._resize(role, -min(missing, spare))

    def regrow(self) -> None:
        """While nothing runs, give a shrunken model the VRAM that is free now, or take
        some when other programs need the memory."""
        with self._condition:
            role, _ = self._elastic("")
            if role is None or self._active or self._loading or self._stopping:
                return
            self._relieve(role)
            missing = self._allotted.get(role, 0.0) - self.hosts[role].vram_budget_gib
            if missing < self.REGROW_STEP_GIB:
                return
            hardware = self._snapshot()
            device = next(d for d in hardware.devices if d.id == self.resolved.budget.device_id)
            free = (_budget(self.resolved.config, hardware, device).ai_vram_gib
                    - self.SHRINK_HEADROOM_GIB)
            if hardware.available_commit_gib is not None:
                free = min(free, hardware.available_commit_gib - self.SPARE_COMMIT_GIB)
            if min(missing, free) >= self.REGROW_STEP_GIB:
                self._resize(role, min(missing, free))

    def _evict(self, other: str) -> None:
        self._unload(other)
        service_log.record(log, "unload", role=other)
        self.evictions.append(other)
        self._changed()

    def _evict_inactive(self, role: str, protected: frozenset[str] = frozenset()) -> str | None:
        victims = self._victims(role, protected)  # Unknown resource: any idle model.
        if not victims:
            return None
        self._evict(victims[0])
        return victims[0]

    def _release(self, ticket: Ticket) -> None:
        with self._condition:
            if ticket._released:
                return
            ticket._released = True
            role = ticket.role
            self._active[role] -= 1
            if not self._active[role]:
                del self._active[role]
            self._last_used[role] = self._clock()
            self._changed()

    def _preempt(self, ticket: Ticket) -> bool:
        with self._condition:
            if ticket._released or not ticket._load_running or ticket.should_stop is None:
                return False
            ticket._preempted = True
            return True

    def _ensure_loaded(self, ticket: Ticket) -> None:
        role = ticket.role
        pipeline = self.resolved.selections[role]
        while True:
            with self._condition:
                self._forget_dead(role)
                if role in self._leases:
                    return
                self._leases[role] = self.storage.lease(pipeline.asset_ids, kind="load")
                self._loading.add(role)
                if self._cap(role) is not None and hasattr(self.hosts[role], "vram_budget_gib"):
                    # The host derives the same split from this budget at launch.
                    self.hosts[role].vram_budget_gib = self._allotted.get(role, self._cap(role))
                ticket._load_running = True
                began = self._clock()
                service_log.record(log, "load", role=role)
            try:
                stop = ticket.should_stop
                if stop is not None:
                    self._load(role, lambda: ticket._preempted or stop())
                else:
                    self._load(role)
            except MemoryError:
                # Estimates can miss native allocations. Each failed load is cleaned
                # up; retries are bounded by inactive residents.
                with self._condition:
                    self._loading.discard(role)
                    ticket._load_running = False
                    service_log.record(log, "load_failed", role=role)
                    self._unload(role, force=True)
                    if ticket.preloading:
                        self._changed()
                        raise AdmissionError(role, code="INSUFFICIENT_RESOURCES")
                    victim = self._evict_inactive(role, ticket.protected)
                    if victim is None:
                        self._changed()
                        raise
                    ticket.evicted = (*ticket.evicted, victim)
                continue
            except BaseException as exc:
                with self._condition:
                    self._loading.discard(role)
                    ticket._load_running = False
                    service_log.record(log, "load_failed", role=role)
                    self._unload(role, force=True)
                    self._changed()
                    preempted = ticket._preempted
                if preempted and isinstance(exc, Exception):
                    raise AdmissionError(role, code="PREEMPTED", resource="load") from exc
                raise
            with self._condition:
                self._loading.discard(role)
                ticket._load_running = False
                # A preemption that lost the race against the end of the load is void.
                ticket._preempted = False
                now = self._clock()
                self.load_seconds[role] = round(now - began, 3)
                self.loads += 1
                service_log.record(log, "loaded", role=role)
                self._relieve(role)  # Programs started during the long load.
                self._last_used[role] = now
                self._changed()
            return

    # -- public ------------------------------------------------------------------

    def admit(self, role: str, *, reserve: Iterable[str] = (),
              protected: Iterable[str] = (), keep: Iterable[str] = (),
              exclusive: bool = True, preload: bool = False) -> Ticket:
        """Reserve ``role`` for one job now, evicting idle models if needed; never waits.

        ``reserve``: roles whose workspace must stay free while they are resident.
        ``protected``: roles never evicted for this job. ``keep``: roles evicted only
        after unneeded ones (queued work needs them). ``exclusive`` refuses a role that
        already runs as many jobs as its pipeline's ``parallel_jobs`` (default 1: one
        model instance never runs two jobs at once). Jobs after the first of a parallel
        role share its workspace reservation (the pipeline's peak covers every slot).
        Raises ``AdmissionError``.
        """
        if role not in self.hosts or role not in self.resolved.selections:
            raise AdmissionError(role, code="UNSUPPORTED_CAPABILITY")
        protection = frozenset(protected)
        with self._condition:
            if self._stopping:
                raise AdmissionError(role, code="ORCHESTRATOR_STOPPED")
            if exclusive and self._active.get(role, 0) >= self.parallel(role):
                raise AdmissionError(role, code="MODEL_BUSY", resource="instance")
            self._forget_dead(role)
            if role not in self._active:  # It cannot resize during a request.
                self._relieve(role)
            evicted = self._check_with_eviction(
                role, tuple(reserve), frozenset(self.hosts) if preload else protection,
                frozenset(keep), preload)
            self._active[role] = self._active.get(role, 0) + 1
            ticket = Ticket(self, role, protection)
            ticket.preloading = preload
            if self._cap(role) is not None and role not in self._leases:
                ticket.vram_budget_gib = self._allotted.get(role, self._cap(role))
            ticket.evicted = tuple(evicted)
            return ticket

    @contextmanager
    def use(self, ticket: Ticket) -> Iterator[Any]:
        """Run one admitted job: load if needed, hold the lane and the job lease.

        A parallel role (``parallel_jobs`` > 1) holds its lane only while loading, so
        its admitted jobs run side by side on the one loaded host."""
        if ticket.admission is not self or ticket.released:
            raise AdmissionError(ticket.role, code="INVALID_TICKET")
        role = ticket.role
        try:
            if self.parallel(role) > 1:
                with self._lanes[role]:
                    self._ensure_loaded(ticket)
                if ticket.on_loaded is not None:
                    ticket.on_loaded()
                with self.storage.lease(self.resolved.selections[role].asset_ids, kind="job"):
                    yield self.hosts[role]
                return
            with self._lanes[role]:
                self._ensure_loaded(ticket)
                if ticket.on_loaded is not None:
                    ticket.on_loaded()
                with self.storage.lease(self.resolved.selections[role].asset_ids, kind="job"):
                    yield self.hosts[role]
        finally:
            ticket.release()

    @contextmanager
    def request(self, role: str) -> Iterator[Any]:
        """Direct callers: same-role calls queue on the lane; memory misses raise."""
        if role not in self.hosts or role not in self.resolved.selections:
            raise AdmissionError(role, code="UNSUPPORTED_CAPABILITY")
        with self._lanes[role]:
            ticket = self.admit(role, exclusive=False)
            with self.use(ticket) as host:
                yield host

    def stop(self) -> None:
        with self._condition:
            self._stopping = True
            while self._active:
                self._condition.wait()
            for role in tuple(self._leases):
                self._unload(role)
            self._changed()
