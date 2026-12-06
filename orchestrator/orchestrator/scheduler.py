"""Generic job scheduler: dependencies, caller priorities and admission-decided parallelism.

Every job names a role (text/agentic, tts, stt, image, image_to_3d, animation), a
priority and the jobs it depends on. The scheduler never knows which models exist;
runtime admission decides whether a job's model fits beside what already runs.

Policy (one pass of ``pump``, repeated whenever anything changes):

* A job is *ready* when all its dependencies succeeded. Ready jobs are considered
  highest priority first (interactive > blocking > background), then in submission
  order. A running job is never interrupted and no job is ever dropped or skipped.
* One model instance runs one job at a time: a ready job whose role is busy waits
  (``model_busy``) without holding back other roles.
* A job whose provisioning is unfinished waits (``provisioning``) without holding
  back others: it does not consume memory yet.
* A job that does not fit in memory (``resources``) holds back every job after it
  in the order (``queued_behind``), so smaller later jobs can never starve it.
* Interactive models (LLM, TTS, STT) are reserved: while one is resident, a
  non-interactive job must fit beside its workspace and may not evict it. Exception,
  so preparation can always progress: when no interactive job is queued or running,
  a *blocking* job ignores the reservation at once and a *background* job after
  ``idle_seconds`` without interactive work (counted from the end of the last
  interactive job, submission or hold renewal). While the game holds an *interactive
  session* (``hold_interactive``, e.g. the player is in a conversation and may answer
  at any moment), the idle timer does not run out: background work never evicts the
  interactive models then. The hold expires by itself, so a crashed client cannot pin
  the models forever.
* Restore: interactive models evicted for preparation are reloaded once no queued or
  running non-interactive job would evict them again (a running one, a blocking one,
  or a background one past its idle period; jobs waiting for a download do not
  count). Without interactive demand or a hold the restore also waits
  ``restore_delay`` seconds after the last preparation job finished, so a client that
  submits the next stage (e.g. image, then image-to-3D) right after the previous one
  does not cause a reload that is thrown out again moments later.
* Interactive work never waits behind a background job that is still loading its
  model: while an interactive job lacks memory, or a hold is active with interactive
  models evicted, each running *background* job whose model load is still running is
  preempted (``preempt``): the load aborts, nothing has been produced, and the job
  returns to the queue in its old position (``requeue``). A job whose model is loaded
  is never interrupted (killing a resident worker mid-inference would waste the work
  and its minutes-long reload).
* A caller may raise the priority of jobs that have not finished (``raise_priority``),
  e.g. when the player travels to an area whose background preparation is still running.
  Priorities are never lowered and a running job is never interrupted.
* Interactive jobs use ordinary admission: they may evict any idle model.
* Evictions prefer models that no queued job needs (``keep``), and never happen
  when even evicting every candidate could not make the job fit. While another job
  runs (memory will come back), a non-interactive job does not evict a model that
  queued work still needs: it waits instead of forcing a reload. With nothing
  running it may, so this can never deadlock.

Failure and cancellation propagate: ``finish(key, ok=False)`` and ``cancel(key)``
return every transitive dependent, which the owner marks cancelled.
"""
from __future__ import annotations

import threading
import time
from collections.abc import Callable, Iterable
from dataclasses import dataclass, field
from typing import Any

from .admission import AdmissionError, Ticket

PRIORITIES = ("interactive", "blocking", "background")
RANK = {"interactive": 2, "blocking": 1, "background": 0}
INTERACTIVE_ROLES = frozenset({"agentic", "tts", "stt"})
PHASES = ("queued", "waiting_dependency", "waiting_resources", "running")


@dataclass(eq=False)
class Entry:
    key: str
    role: str
    priority: str
    seq: int
    pending: set[str] = field(default_factory=set)
    phase: str = "queued"
    wait: dict[str, Any] | None = None
    queued_at: float = 0.0
    started_at: float | None = None
    cancelled: bool = False
    #: A preemption of this running job's model load was accepted.
    preempted: bool = False

    @property
    def order(self) -> tuple[int, int]:
        return -RANK[self.priority], self.seq


class Scheduler:
    """Thread-safe; ``pump`` runs on its own thread (``start``) or directly in tests.

    Callbacks run on the pump thread without the scheduler lock held:
    ``start(entry, ticket)`` must hand the job to an executor and return quickly;
    ``fail(entry, error)`` reports a job that can never be admitted;
    ``changed(entry)`` reports a phase or wait-reason change;
    ``warm(role, ticket)`` reloads an evicted interactive model (``Ticket`` use);
    ``preempt(entry)`` asks a running job's model load to abort and returns whether it
    was accepted; the owner then calls ``requeue(key)`` instead of ``finish``.
    """

    def __init__(self, *, roles: Iterable[str],
                 admit: Callable[[str, tuple[str, ...], tuple[str, ...], tuple[str, ...]],
                                 Ticket],
                 prepare: Callable[[str], Any],
                 start: Callable[[Entry, Ticket], None],
                 fail: Callable[[Entry, BaseException], None],
                 changed: Callable[[Entry], None] = lambda entry: None,
                 warm: Callable[[str, Ticket], None] | None = None,
                 preempt: Callable[[Entry], bool] | None = None,
                 interactive_roles: Iterable[str] = INTERACTIVE_ROLES,
                 idle_seconds: float = 120.0,
                 restore_delay: float = 5.0,
                 clock: Callable[[], float] = time.monotonic) -> None:
        self.roles = frozenset(roles)
        self.interactive = frozenset(interactive_roles) & self.roles
        self._admit, self._prepare, self._start = admit, prepare, start
        self._fail, self._changed, self._warm = fail, changed, warm
        self._preempt = preempt
        self.idle_seconds = idle_seconds
        self.restore_delay = restore_delay
        self._last_preparation_end = -float("inf")
        self._clock = clock
        self._lock = threading.Condition(threading.RLock())
        self._entries: dict[str, Entry] = {}
        self._running: dict[str, Entry] = {}
        self._busy: dict[str, str] = {}  # role -> key of its running job (or "warm:<role>")
        self._seq = 0
        self._restore: list[str] = []
        self._last_interactive = clock() - idle_seconds
        self._hold_until = -float("inf")
        self._waiting_futures: set[int] = set()
        self._dirty = True
        self._stopping = False
        self._thread: threading.Thread | None = None
        #: (key, role, priority) in start order, for diagnostics and tests.
        self.started: list[tuple[str, str, str]] = []
        #: Keys of jobs whose model load was preempted and that were requeued.
        self.requeued: list[str] = []

    # -- owner API (any thread) -------------------------------------------------

    def submit(self, key: str, role: str, priority: str,
               depends_on: Iterable[str] = ()) -> Entry:
        """``depends_on`` lists only dependencies that have not succeeded yet."""
        if role not in self.roles or priority not in RANK:
            raise ValueError("Unknown role or priority")
        with self._lock:
            if key in self._entries or key in self._running:
                raise ValueError("Duplicate job key")
            pending = set(depends_on)
            unknown = pending - set(self._entries) - set(self._running)
            if unknown:
                raise ValueError("Dependencies must be pending jobs")
            self._seq += 1
            entry = Entry(key, role, priority, self._seq, pending, queued_at=self._clock())
            entry.phase = "waiting_dependency" if pending else "queued"
            self._entries[key] = entry
            if priority == "interactive":
                self._last_interactive = self._clock()
            self._wake()
            return entry

    def cancel(self, key: str) -> list[str]:
        """Withdraw a queued job (a running one finishes on its own); returns dependents."""
        with self._lock:
            entry = self._entries.pop(key, None) or self._running.get(key)
            if entry is None:
                return []
            entry.cancelled = True
            dependents = self._drop_dependents(key)
            self._wake()
            return dependents

    def finish(self, key: str, ok: bool) -> list[str]:
        """A started job returned; on failure every transitive dependent is withdrawn."""
        with self._lock:
            entry = self._running.pop(key, None)
            if entry is not None and self._busy.get(entry.role) == key:
                del self._busy[entry.role]
                if entry.priority == "interactive":
                    self._last_interactive = self._clock()
                else:
                    self._last_preparation_end = self._clock()
            dependents: list[str] = []
            if ok and (entry is None or not entry.cancelled):
                for other in self._entries.values():
                    if key in other.pending:
                        other.pending.discard(key)
            else:
                dependents = self._drop_dependents(key)
            self._wake()
            return dependents

    def requeue(self, key: str) -> bool:
        """A preempted job produced nothing: queue it again in its old position.

        Returns False (the owner then calls ``finish``) when it was cancelled meanwhile.
        """
        with self._lock:
            entry = self._running.get(key)
            if entry is None or entry.cancelled:
                return False
            del self._running[key]
            if self._busy.get(entry.role) == key:
                del self._busy[entry.role]
            entry.phase, entry.wait = "queued", None
            entry.started_at, entry.preempted = None, False
            self._entries[key] = entry
            self.requeued.append(key)
            self._wake()
            return True

    def hold_interactive(self, seconds: float) -> None:
        """Keep interactive models reserved against background work for ``seconds`` from
        now (an interactive session such as a conversation); 0 releases the hold."""
        if not seconds >= 0:
            raise ValueError("Hold must be a non-negative number of seconds")
        with self._lock:
            now = self._clock()
            self._hold_until = now + seconds if seconds > 0 else -float("inf")
            if seconds > 0:
                # Holding (or renewing) is interactive activity: the idle period restarts.
                self._last_interactive = max(self._last_interactive, now)
            self._wake()

    @property
    def interactive_hold_remaining(self) -> float:
        with self._lock:
            return max(0.0, self._hold_until - self._clock())

    def raise_priority(self, key: str, priority: str) -> bool:
        """Raise an unfinished job's priority (never lowers); returns whether it changed."""
        if priority not in RANK:
            raise ValueError("Unknown priority")
        with self._lock:
            entry = self._entries.get(key) or self._running.get(key)
            if entry is None or RANK[priority] <= RANK[entry.priority]:
                return False
            entry.priority = priority
            if priority == "interactive":
                self._last_interactive = self._clock()
            self._wake()
            return True

    def warm_done(self, role: str) -> None:
        with self._lock:
            if self._busy.get(role) == f"warm:{role}":
                del self._busy[role]
            self._wake()

    def wake(self) -> None:
        with self._lock:
            self._wake()

    def snapshot(self) -> dict[str, Any]:
        with self._lock:
            return {"queued": [(e.key, e.role, e.priority, e.phase)
                               for e in sorted(self._entries.values(), key=lambda e: e.order)],
                    "running": {role: key for role, key in self._busy.items()},
                    "restore": list(self._restore), "requeued": list(self.requeued)}

    def start(self) -> None:
        with self._lock:
            if self._thread is None:
                self._thread = threading.Thread(target=self._loop, name="job-scheduler",
                                                daemon=True)
                self._thread.start()

    def stop(self, *, wait: bool = True) -> None:
        """No job starts after this returns; ``wait`` joins the pump thread."""
        with self._lock:
            self._stopping = True
            self._wake()
            thread = self._thread
        if wait and thread is not None and thread is not threading.current_thread():
            thread.join(10)

    # -- internals ---------------------------------------------------------------

    def _wake(self) -> None:
        self._dirty = True
        self._lock.notify_all()

    def _drop_dependents(self, key: str) -> list[str]:
        dropped: list[str] = []
        frontier = [key]
        while frontier:
            current = frontier.pop()
            for other in list(self._entries.values()):
                if current in other.pending:
                    del self._entries[other.key]
                    other.cancelled = True
                    dropped.append(other.key)
                    frontier.append(other.key)
        return dropped

    def _loop(self) -> None:
        while True:
            with self._lock:
                if self._stopping:
                    return
                if not self._dirty:
                    # Periodic re-evaluation: memory freed outside the orchestrator
                    # (e.g. the game) and idle timers need no event.
                    self._lock.wait(1.0)
                if self._stopping:
                    return
                self._dirty = False
            try:
                self.pump()
            except Exception:  # noqa: BLE001 - keep scheduling; jobs fail individually
                time.sleep(0.1)

    def _set(self, entry: Entry, phase: str, wait: dict[str, Any] | None,
             notes: list[Entry]) -> None:
        if entry.phase != phase or entry.wait != wait:
            entry.phase, entry.wait = phase, wait
            notes.append(entry)

    def _interactive_demand(self) -> bool:
        """Interactive work running or ready to run (waiting on a dependency does not
        count: its dependency may be exactly the job that needs the memory)."""
        return any(e.priority == "interactive" and not e.pending
                   for e in (*self._entries.values(), *self._running.values()))

    def _may_evict_interactive(self, entry: Entry) -> bool:
        if entry.priority == "interactive" or self._interactive_demand():
            return False
        if entry.priority == "blocking":
            return True
        now = self._clock()
        return now >= self._hold_until and now - self._last_interactive >= self.idle_seconds

    def _policy(self, entry: Entry) -> tuple[tuple[str, ...], tuple[str, ...]]:
        """(reserve, protected) for one admission attempt of ``entry``."""
        if entry.priority == "interactive" or self._may_evict_interactive(entry):
            return (), ()
        reserve = tuple(sorted(self.interactive - {entry.role}))
        return reserve, tuple(sorted(self.interactive))

    def _keep(self, entry: Entry) -> tuple[str, ...]:
        """Roles other queued jobs will need: evicted only after everything else."""
        return tuple(sorted({other.role for other in self._entries.values()
                             if other is not entry} - {entry.role}))

    def _provisioned(self, role: str) -> bool:
        future = self._prepare(role)
        if future.done():
            return True
        if id(future) not in self._waiting_futures:
            self._waiting_futures.add(id(future))
            future.add_done_callback(lambda _: self.wake())
        return False

    def pump(self) -> None:
        """One scheduling pass (see module docstring for the policy)."""
        notes: list[Entry] = []
        with self._lock:
            ordered = sorted(self._entries.values(), key=lambda e: e.order)
        blocked: Entry | None = None
        interactive_short = False
        for entry in ordered:
            with self._lock:
                if self._stopping:
                    break
                if self._entries.get(entry.key) is not entry:
                    continue
                if entry.pending:
                    self._set(entry, "waiting_dependency",
                              {"reason": "dependency", "jobs": sorted(entry.pending)}, notes)
                    continue
                if blocked is not None:
                    self._set(entry, "waiting_resources",
                              {"reason": "queued_behind", "job": blocked.key}, notes)
                    continue
                if entry.role in self._busy:
                    self._set(entry, "waiting_resources", {"reason": "model_busy"}, notes)
                    continue
                if (self._restore and entry.priority != "interactive"
                        and not self._may_evict_interactive(entry)):
                    # Evicted interactive models come back first: work that may not
                    # evict them must not take their memory while they are away.
                    self._set(entry, "waiting_resources",
                              {"reason": "restore", "roles": sorted(self._restore)}, notes)
                    continue
                reserve, protected = self._policy(entry)
                keep = self._keep(entry)
                if entry.priority != "interactive" and self._running:
                    protected = tuple(sorted({*protected, *keep}))
            try:
                if not self._provisioned(entry.role):
                    with self._lock:
                        self._set(entry, "waiting_resources", {"reason": "provisioning"}, notes)
                    continue
                ticket = self._admit(entry.role, reserve, protected, keep)
            except AdmissionError as error:
                if error.code == "INSUFFICIENT_RESOURCES":
                    with self._lock:
                        self._set(entry, "waiting_resources", {
                            "reason": "resources", "resource": error.resource,
                            "required_gib": error.required_gib,
                            "available_gib": error.available_gib,
                            "reserved_gib": error.reserved_gib}, notes)
                    blocked = entry
                    interactive_short = interactive_short or entry.priority == "interactive"
                    continue
                if error.code in ("MODEL_BUSY", "ASSET_NOT_READY"):
                    with self._lock:
                        self._set(entry, "waiting_resources", {
                            "reason": "model_busy" if error.code == "MODEL_BUSY"
                            else "provisioning"}, notes)
                    continue
                self._reject(entry, error)
                continue
            except Exception as error:  # noqa: BLE001 - a broken dependency fails the job
                self._reject(entry, error)
                continue
            with self._lock:
                if self._entries.get(entry.key) is not entry or self._stopping:
                    ticket.release()  # Cancelled (or stopping) while admission ran.
                    continue
                del self._entries[entry.key]
                self._running[entry.key] = entry
                self._busy[entry.role] = entry.key
                entry.started_at = self._clock()
                self._restore = [r for r in self._restore if r != entry.role]
                for role in ticket.evicted:
                    if role in self.interactive and role not in self._restore:
                        self._restore.append(role)
                self._set(entry, "running", None, notes)
                self.started.append((entry.key, entry.role, entry.priority))
            try:
                self._start(entry, ticket)
            except Exception as error:  # noqa: BLE001 - the job fails, scheduling goes on
                ticket.release()
                with self._lock:
                    self._running.pop(entry.key, None)
                    if self._busy.get(entry.role) == entry.key:
                        del self._busy[entry.role]
                self._fail(entry, error)
        for entry in notes:
            self._changed(entry)
        self._preempt_loading(interactive_short)
        self._restore_interactive()

    def _reject(self, entry: Entry, error: BaseException) -> None:
        with self._lock:
            if self._entries.get(entry.key) is not entry:
                return
            del self._entries[entry.key]
        self._fail(entry, error)

    def _engaged(self) -> bool:
        """The player is (or may at any moment be) waiting on interactive models."""
        return self._interactive_demand() or self._clock() < self._hold_until

    def _preempt_loading(self, interactive_short: bool) -> None:
        """Abort the model loads of running background jobs while interactive work
        lacks memory, or while a hold is active and interactive models await restore."""
        if self._preempt is None:
            return
        with self._lock:
            if self._stopping or not (interactive_short or (
                    self._restore and self._clock() < self._hold_until)):
                return
            targets = [e for e in self._running.values()
                       if e.priority == "background" and e.role not in self.interactive
                       and not e.preempted and not e.cancelled]
        for entry in targets:
            try:
                accepted = self._preempt(entry)
            except Exception:  # noqa: BLE001 - a failed preemption leaves the job running
                accepted = False
            if accepted:
                with self._lock:
                    entry.preempted = True

    def _restore_blocked(self) -> bool:
        """(Lock held) Would preparation work evict a restored model again soon?"""
        if any(e.priority != "interactive" for e in self._running.values()):
            return True
        for entry in self._entries.values():
            if entry.priority == "interactive" or (
                    entry.wait is not None and entry.wait.get("reason") == "provisioning"):
                continue  # A download may take minutes: restore meanwhile.
            if self._may_evict_interactive(entry):
                return True
        return (not self._engaged()
                and self._clock() - self._last_preparation_end < self.restore_delay)

    def _restore_interactive(self) -> None:
        """Reload interactive models evicted for preparation once that work is done."""
        if self._warm is None:
            return
        with self._lock:
            if self._stopping or not self._restore or self._restore_blocked():
                return
            candidates = [role for role in self._restore if role not in self._busy]
        for role in candidates:
            try:
                if not self._provisioned(role):
                    continue
                ticket = self._admit(role, (), (), ())
            except AdmissionError:
                continue  # Retried on a later pass; restoring never blocks a job.
            with self._lock:
                if role in self._busy:
                    ticket.release()
                    continue
                self._busy[role] = f"warm:{role}"
                self._restore = [r for r in self._restore if r != role]
            try:
                self._warm(role, ticket)
            except BaseException:
                ticket.release()
                self.warm_done(role)
                raise
