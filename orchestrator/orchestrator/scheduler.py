"""Generic job scheduler: dependencies, caller priorities and admission-decided parallelism.

Every job names a role (text/agentic, tts, stt, image, image_to_3d, animation), a
priority and the jobs it depends on. The scheduler never knows which models exist;
runtime admission decides whether a job's model fits beside what already runs.

Policy (one pass of ``pump``, repeated whenever anything changes):

* A job is *ready* when all its dependencies succeeded. Ready jobs are considered
  highest priority first (interactive > blocking > background), then longest remaining
  chain first (critical path: the job's expected run time plus the longest chain of
  queued jobs that wait on it), then in submission order. Expected run times are learned
  per role from finished jobs (``default_seconds`` until a role has finished one). So
  long chains (picture, 3D model, animation) start early and short ones fill the gaps,
  which keeps the total time of a batch short. A running job is never interrupted and
  no job is ever dropped or skipped.
* One model instance runs one job at a time, or ``parallel(role)`` jobs for a role whose
  pipeline serves several at once (the slots of Dust and the text model): a ready job
  whose role is full waits (``model_busy``) without holding back other roles.
* The last slot of an interactive model is for the player: other jobs never take it, so
  one long text in the background does not make a character's answer wait.
* A job whose provisioning is unfinished waits (``provisioning``) without holding
  back others: it does not consume memory yet.
* Gaps are filled: a job that does not fit in memory (``resources``) waits, and any
  later job of the same priority that fits may start meanwhile. It holds back every
  lower-priority job (``queued_behind``), and once it has waited ``hold_after`` seconds
  also every later job of its own priority, so it can never starve. Exception: waiting
  background work never holds back the text model and other interactive ones; it may not
  evict them anyway, and a character model that does not fit would stop all writing.
* Models load ahead: once every job of a pass was considered and none lacks memory, the
  model of a job whose dependencies are all running is loaded meanwhile (``warm``), so
  its load overlaps the work before it (a mesh model beside the picture it waits for).
  Only into free memory beside every reservation, except that for a blocking job it may
  evict idle models no queued or running job needs, but never an interactive one: the
  text model takes minutes to reload, and a moment later the job may fit beside it. The
  load gives way (it is aborted) when a job of higher priority lacks memory
  or interactive models are about to be restored.
* Interactive models (LLM, TTS, STT) stay loaded during play: while one is resident,
  a *background* job must fit beside its workspace and may never evict it (a reload
  costs the player minutes, exp. 0120). Only a *blocking* job (the player waits behind
  a loading screen) may evict them, and only while no interactive job is queued or
  running.
* Restore: interactive models evicted for blocking work are reloaded once no running
  or queued blocking job would evict them again (jobs waiting for a download do not
  count), plus ``restore_delay`` seconds after the last preparation job finished
  unless interactive work is waiting, so a client that submits the next stage (e.g.
  image, then image-to-3D) right after the previous one does not cause a reload that
  is thrown out again moments later. Background work waits for the restore.
* Interactive work never waits behind a background job that is still loading its
  model: while an interactive job lacks memory or interactive models await their
  restore, each running *background* job whose model load is still running is
  preempted (``preempt``): the load aborts, nothing has been produced, and the job
  returns to the queue in its old position (``requeue``). A job whose model is loaded
  is never interrupted (killing a resident worker mid-inference would waste the work
  and its minutes-long reload).
* A caller may raise the priority of jobs that have not finished (``raise_priority``),
  e.g. when the player travels to an area whose background preparation is still running.
  Priorities are never lowered and a running job is never interrupted.
* Interactive jobs use ordinary admission: they may evict any idle model.
* Once nothing was queued or running for ``restore_delay`` seconds, ``idle`` is called,
  and again after each further ``restore_delay``: the text model takes back the VRAM it
  gave to that work, or gives memory to programs that were opened meanwhile.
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
    #: Clock value since which this ready job has lacked memory (None: not waiting).
    short_since: float | None = None


class Scheduler:
    """Thread-safe; ``pump`` runs on its own thread (``start``) or directly in tests.

    Callbacks run on the pump thread without the scheduler lock held:
    ``start(entry, ticket)`` must hand the job to an executor and return quickly;
    ``fail(entry, error)`` reports a job that can never be admitted;
    ``changed(entry)`` reports a phase or wait-reason change;
    ``warm(role, ticket)`` loads a model without a job (``Ticket`` use), then calls
    ``warm_done``: an evicted interactive model, or one ahead of its first job;
    ``ahead(role, reserve, protected)`` admits such an early load, or returns ``None``
    when the model is loaded already; ``protected`` ``None``: it may not evict at all;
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
                 ahead: Callable[[str, tuple[str, ...], tuple[str, ...] | None],
                                 Ticket | None] | None = None,
                 preempt: Callable[[Entry], bool] | None = None,
                 idle: Callable[[], None] = lambda: None,
                 interactive_roles: Iterable[str] = INTERACTIVE_ROLES,
                 restore_delay: float = 5.0,
                 parallel: Callable[[str], int] = lambda role: 1,
                 default_seconds: float = 60.0, hold_after: float = 300.0,
                 clock: Callable[[], float] = time.monotonic) -> None:
        self.roles = frozenset(roles)
        self.default_seconds, self.hold_after = default_seconds, hold_after
        #: role -> learned run time in seconds (moving average of finished jobs).
        self._seconds: dict[str, float] = {}
        self._parallel = parallel
        self.interactive = frozenset(interactive_roles) & self.roles
        self._admit, self._prepare, self._start = admit, prepare, start
        self._fail, self._changed, self._warm = fail, changed, warm
        self._ahead, self._preempt = ahead, preempt
        self._idle, self._idle_since = idle, None
        #: role -> (ticket, priority of the job it is for) of its running early load.
        self._early: dict[str, tuple[Ticket, str]] = {}
        self.restore_delay = restore_delay
        self._last_preparation_end = -float("inf")
        self._clock = clock
        self._lock = threading.Condition(threading.RLock())
        self._entries: dict[str, Entry] = {}
        self._running: dict[str, Entry] = {}
        #: role -> keys of its running jobs (or {"warm:<role>"} while it is restored).
        self._busy: dict[str, set[str]] = {}
        self._seq = 0
        self._restore: list[str] = []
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
            if entry is not None and ok and entry.started_at is not None:
                took = self._clock() - entry.started_at
                known = self._seconds.get(entry.role)
                self._seconds[entry.role] = took if known is None else (known + took) / 2
            if entry is not None and self._vacate(entry.role, key):
                if entry.priority != "interactive":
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
            self._vacate(entry.role, key)
            entry.phase, entry.wait = "queued", None
            entry.started_at, entry.preempted, entry.short_since = None, False, None
            self._entries[key] = entry
            self.requeued.append(key)
            self._wake()
            return True

    def raise_priority(self, key: str, priority: str) -> bool:
        """Raise an unfinished job's priority (never lowers); returns whether it changed."""
        if priority not in RANK:
            raise ValueError("Unknown priority")
        with self._lock:
            entry = self._entries.get(key) or self._running.get(key)
            if entry is None or RANK[priority] <= RANK[entry.priority]:
                return False
            entry.priority = priority
            self._wake()
            return True

    def warm_done(self, role: str) -> None:
        with self._lock:
            self._early.pop(role, None)
            self._vacate(role, f"warm:{role}")
            self._wake()

    def wake(self) -> None:
        with self._lock:
            self._wake()

    def snapshot(self) -> dict[str, Any]:
        with self._lock:
            return {"queued": [(e.key, e.role, e.priority, e.phase)
                               for e in self._ordered()],
                    "running": {role: sorted(keys) for role, keys in self._busy.items()},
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

    def _full(self, role: str, priority: str) -> bool:
        """(Lock held) No slot of the role is free for a job of ``priority`` (or the model
        is being restored). The last slot of an interactive model is kept for the player."""
        keys = self._busy.get(role, ())
        slots = self._parallel(role)
        if role in self.interactive and priority != "interactive":
            slots -= 1
        return f"warm:{role}" in keys or len(keys) >= max(1, slots)

    def _vacate(self, role: str, key: str) -> bool:
        """(Lock held) Drop one running key of ``role``; whether it was running."""
        keys = self._busy.get(role)
        if keys is None or key not in keys:
            return False
        keys.discard(key)
        if not keys:
            del self._busy[role]
        return True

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
                    # (e.g. the game) and the restore delay need no event.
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
        """Only blocking work evicts interactive models, and never while one is wanted."""
        return entry.priority == "blocking" and not self._interactive_demand()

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

    def _ordered(self) -> list[Entry]:
        """(Lock held) Queued jobs by priority, then critical path, then submission."""
        dependents: dict[str, list[Entry]] = {}
        for entry in self._entries.values():
            for key in entry.pending:
                dependents.setdefault(key, []).append(entry)
        chain: dict[str, float] = {}

        def remaining(entry: Entry) -> float:
            if entry.key not in chain:
                chain[entry.key] = self._seconds.get(entry.role, self.default_seconds) + max(
                    (remaining(other) for other in dependents.get(entry.key, ())), default=0.0)
            return chain[entry.key]

        return sorted(self._entries.values(),
                      key=lambda e: (-RANK[e.priority], -remaining(e), e.seq))

    def _holds(self, waiting: Entry, entry: Entry) -> bool:
        """(Lock held) Does ``waiting`` (short of memory) hold back ``entry`` (later)?"""
        if RANK[entry.priority] < RANK[waiting.priority]:
            return True
        if (waiting.priority == "background" and entry.role in self.interactive
                and entry.role not in self._restore):
            # Background work can never have the memory of an interactive model, so holding
            # back that model's jobs wins nothing. It gets its turn to shrink the model
            # between two of them.
            return False
        return (waiting.short_since is not None
                and self._clock() - waiting.short_since >= self.hold_after)

    def pump(self) -> None:
        """One scheduling pass (see module docstring for the policy)."""
        notes: list[Entry] = []
        with self._lock:
            ordered = self._ordered()
        short: list[Entry] = []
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
                holder = next((w for w in short if self._holds(w, entry)), None)
                if holder is not None:
                    self._set(entry, "waiting_resources",
                              {"reason": "queued_behind", "job": holder.key}, notes)
                    continue
                if self._full(entry.role, entry.priority):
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
                        if entry.short_since is None:
                            entry.short_since = self._clock()
                    short.append(entry)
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
                self._busy.setdefault(entry.role, set()).add(entry.key)
                entry.started_at, entry.short_since = self._clock(), None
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
                    self._vacate(entry.role, entry.key)
                self._fail(entry, error)
        for entry in notes:
            self._changed(entry)
        self._preempt_loading(interactive_short)
        self._restore_interactive()
        self._load_ahead(short)
        self._when_idle()

    def _reject(self, entry: Entry, error: BaseException) -> None:
        with self._lock:
            if self._entries.get(entry.key) is not entry:
                return
            del self._entries[entry.key]
        self._fail(entry, error)

    def _preempt_loading(self, interactive_short: bool) -> None:
        """Abort the model loads of running background jobs while interactive work
        lacks memory or interactive models await their restore."""
        if self._preempt is None:
            return
        with self._lock:
            if self._stopping or not (interactive_short or self._restore):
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
        """(Lock held) Would blocking work evict a restored model again soon?

        Running background work does not block: it cannot evict the model, and if it
        holds the memory the restore admission fails and is retried on a later pass.
        """
        if any(e.priority == "blocking" for e in self._running.values()):
            return True
        for entry in self._entries.values():
            if entry.priority == "interactive" or (
                    entry.wait is not None and entry.wait.get("reason") == "provisioning"):
                continue  # A download may take minutes: restore meanwhile.
            if self._may_evict_interactive(entry):
                return True
        return (not self._interactive_demand()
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
            self._load(role, ticket)

    def _load_ahead(self, short: list[Entry]) -> None:
        """Load the models of the jobs that come next while their dependencies run."""
        if self._ahead is None or self._warm is None:
            return
        with self._lock:
            demand = max((RANK[e.priority] for e in short), default=-1)
            restoring = bool(self._restore) and not self._restore_blocked()
            for ticket, priority in self._early.values():
                if restoring or demand > RANK[priority]:
                    ticket.preempt()
            if self._stopping or restoring or short:
                return
            coming: dict[str, Entry] = {}
            for entry in self._ordered():
                if (entry.pending and entry.pending <= self._running.keys()
                        and entry.role not in self._busy
                        and entry.role not in self.interactive):
                    coming.setdefault(entry.role, entry)
            needed = {e.role for e in (*self._entries.values(), *self._running.values())}
            evicting = {role for role, entry in coming.items()
                        if self._may_evict_interactive(entry)}
        for role, entry in coming.items():
            try:
                if not self._provisioned(role):
                    continue
                ticket = (self._ahead(role, (), tuple(sorted((needed | self.interactive) - {role})))
                          if role in evicting else
                          self._ahead(role, tuple(sorted(self.interactive)), None))
            except AdmissionError:
                continue  # No room (retried on a later pass): it loads with its first job.
            if ticket is not None:
                self._load(role, ticket, early=entry.priority)

    def _when_idle(self) -> None:
        """Call ``idle`` every ``restore_delay`` seconds while nothing is queued or running."""
        with self._lock:
            if (self._entries or self._running or self._busy or self._restore
                    or self._stopping):
                self._idle_since = None
                return
            now = self._clock()
            if (now - self._last_preparation_end < self.restore_delay
                    or (self._idle_since is not None
                        and now - self._idle_since < self.restore_delay)):
                return
            self._idle_since = now
        self._idle()

    def _load(self, role: str, ticket: Ticket, *, early: str | None = None) -> None:
        """Hand an admitted load without a job to ``warm``; the role is busy meanwhile."""
        with self._lock:
            if role in self._busy or self._stopping:
                ticket.release()
                return
            self._busy[role] = {f"warm:{role}"}
            self._restore = [r for r in self._restore if r != role]
            self._restore += [r for r in ticket.evicted
                              if r in self.interactive and r not in self._restore]
            if early is not None:
                self._early[role] = (ticket, early)
        try:
            self._warm(role, ticket)
        except BaseException:
            ticket.release()
            self.warm_done(role)
            raise
