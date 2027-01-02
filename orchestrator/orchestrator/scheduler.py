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

* Other PCs help (``places``, see ``peers.py``): a job may run on this PC or on a peer that
  offers its role. It goes where it is expected to finish first: the price of the model
  there, plus the job's run time on that PC times the jobs that already run or wait there.
  The price of a loaded model is zero; otherwise it is its load time and, if another model
  must go for it, also the time to load that one again. So a job rather waits for a busy PC
  that has its model than makes one unload, and the PCs specialise by themselves. A
  conversation goes back to the PC that had it, which still knows its text. Without peers
  nothing changes.
* Callers may announce their tasks before the jobs exist (``announce``): which model a task
  needs and which tasks come first, for example "the picture of a person, after the text
  that describes it". Jobs name their task. Announced work counts for the critical path and
  for the models worth keeping, and a model that announced writing needs soon is not
  evicted: with little memory all texts come first and the text model goes once; with more
  memory or another PC the 3D work runs beside the writing.

Failure and cancellation propagate: ``finish(key, ok=False)`` and ``cancel(key)``
return every transitive dependent, which the owner marks cancelled.
"""
from __future__ import annotations

import threading
import time
from collections.abc import Callable, Iterable
from dataclasses import dataclass, field
from typing import Any, Protocol

from .admission import AdmissionError, Ticket

PRIORITIES = ("interactive", "blocking", "background")
RANK = {"interactive": 2, "blocking": 1, "background": 0}
INTERACTIVE_ROLES = frozenset({"agentic", "tts", "stt"})
PHASES = ("queued", "waiting_dependency", "waiting_resources", "running")
#: Sending a job to another PC and its result back.
AWAY_SECONDS = 1.0
#: What waiting for a busy PC must save at least.
WAIT_SECONDS = 2.0
#: Conversations whose last PC is remembered.
GROUPS_LIMIT = 256


class Place(Protocol):
    """Another PC that runs jobs for this one (thread-safe, answers from memory)."""

    name: str

    def offers(self, role: str) -> bool: ...
    def slots(self, role: str) -> int: ...

    def price(self, role: str) -> float:
        """Seconds that having the model costs there (see the module docstring)."""
        ...


@dataclass(eq=False)
class Task:
    """Announced work: ``jobs`` more jobs of ``role`` are expected, after other tasks."""

    key: str
    role: str
    priority: str
    after: frozenset[str] = frozenset()
    jobs: int = 1


@dataclass(eq=False)
class Away:
    """The ticket of a job that runs on another PC: no memory is reserved here."""

    role: str
    place: Any
    evicted: tuple[str, ...] = ()

    def preempt(self) -> bool:
        return False

    def release(self) -> None:
        pass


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
    #: Jobs of one group (a conversation) prefer the PC that ran the last one.
    group: str | None = None
    #: Never offered to another PC (it came from one, or belongs to this player).
    local_only: bool = False
    #: The announced task it belongs to.
    task: str | None = None
    #: Clock value when its model was loaded: its run time counts from here.
    ready_at: float | None = None
    #: The PC that runs it (None: this one), and those where it failed already.
    place: str | None = None
    avoid: set[str] = field(default_factory=set)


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
                 places: Callable[[], Iterable[Place]] = lambda: (),
                 here: Callable[[str], bool] = lambda role: True,
                 price: Callable[[str], float] = lambda role: 0.0,
                 default_seconds: float = 60.0, hold_after: float = 300.0,
                 clock: Callable[[], float] = time.monotonic) -> None:
        self.roles = frozenset(roles)
        self.default_seconds, self.hold_after = default_seconds, hold_after
        #: (PC or None for this one, role) -> learned run time (average of finished jobs).
        self._seconds: dict[tuple[str | None, str], float] = {}
        #: The other PCs; whether this PC has a model for a role; what having it costs here.
        self._places, self._here, self._price = places, here, price
        self._tasks: dict[str, Task] = {}
        #: PC -> its running jobs (key -> role).
        self._away: dict[str, dict[str, str]] = {}
        #: group -> the PC that ran its last job.
        self._groups: dict[str, str | None] = {}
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
               depends_on: Iterable[str] = (), *, group: str | None = None,
               local_only: bool = False, task: str | None = None) -> Entry:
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
            entry = Entry(key, role, priority, self._seq, pending, queued_at=self._clock(),
                          group=group, local_only=local_only, task=task)
            if task in self._tasks:
                self._tasks[task].jobs = max(0, self._tasks[task].jobs - 1)
            entry.phase = "waiting_dependency" if pending else "queued"
            self._entries[key] = entry
            self._wake()
            return entry

    def announce(self, tasks: Iterable[Task], done: Iterable[str] = ()) -> None:
        """Add or correct announced tasks; ``done`` ones are finished (or given up)."""
        with self._lock:
            for task in tasks:
                if task.role not in self.roles or task.priority not in RANK:
                    raise ValueError("Unknown role or priority")
                self._tasks[task.key] = task
            for key in done:
                self._tasks.pop(key, None)
            self._wake()

    def ready(self, key: str) -> None:
        """The model of a started job is loaded."""
        with self._lock:
            entry = self._running.get(key)
            if entry is not None:
                entry.ready_at = self._clock()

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
                took = self._clock() - (entry.ready_at or entry.started_at)
                known = self._seconds.get((entry.place, entry.role))
                self._seconds[entry.place, entry.role] = (
                    took if known is None else (known + took) / 2)
            if entry is not None and self._leave(entry):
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

    def requeue(self, key: str, *, avoid: str | None = None) -> bool:
        """A job produced nothing (its load was preempted, or its PC left): queue it again
        in its old position. ``avoid``: the PC where it failed does not get it again.

        Returns False (the owner then calls ``finish``) when it was cancelled meanwhile.
        """
        with self._lock:
            entry = self._running.get(key)
            if entry is None or entry.cancelled:
                return False
            del self._running[key]
            self._leave(entry)
            if avoid is not None:
                entry.avoid.add(avoid)
            entry.place = None
            entry.phase, entry.wait = "queued", None
            entry.started_at = entry.ready_at = entry.short_since = None
            entry.preempted = False
            self._entries[key] = entry
            self.requeued.append(key)
            self._wake()
            return True

    def elsewhere(self, key: str) -> bool:
        """Could a job that runs on another PC also run here or on a third one?"""
        with self._lock:
            entry = self._running.get(key)
            return entry is not None and not entry.cancelled and (
                self._here(entry.role)
                or any(place.name != entry.place for place in self._offering(entry)))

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
                    "away": {name: dict(jobs) for name, jobs in self._away.items()},
                    "restore": list(self._restore), "requeued": list(self.requeued)}

    def outlook(self) -> list[tuple[str, str | None]]:
        """The queued jobs, next one first, each with the PC that would run it as things are
        now (``None``: this one). Only ``pump`` decides, when a job can start."""
        with self._lock:
            ordered = self._ordered()
        prices = ({role: self._price(role) for role in {entry.role for entry in ordered}
                   if self._here(role)} if any(self._places()) else {})
        waiting: dict[str | None, list[str]] = {}
        expected = []
        with self._lock:
            for entry in ordered:
                place: Place | None = None
                offering = self._offering(entry)
                if offering:
                    options = [*([None] if self._here(entry.role) else []), *offering]
                    place = self._soonest(entry, options, prices.get(entry.role, 0.0),
                                          waiting)[0]
                name = None if place is None else place.name
                waiting.setdefault(name, []).append(entry.role)
                expected.append((entry.key, name))
        return expected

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

    def _leave(self, entry: Entry) -> bool:
        """(Lock held) A started job ended; whether it ran on this PC."""
        if entry.place is None:
            return self._vacate(entry.role, entry.key)
        jobs = self._away.get(entry.place, {})
        jobs.pop(entry.key, None)
        if not jobs:
            self._away.pop(entry.place, None)
        return False

    def _running_here(self) -> list[Entry]:
        """(Lock held)"""
        return [e for e in self._running.values() if e.place is None]

    def _offering(self, entry: Entry) -> list[Place]:
        """The other PCs that can do this job, now or once they have a free slot."""
        if entry.local_only:
            return []
        return [p for p in self._places() if p.name not in entry.avoid and p.offers(entry.role)]

    def _has_slot(self, place: Place, entry: Entry) -> bool:
        """(Lock held) Like ``_full``, the last slot of an interactive model is the player's."""
        slots = place.slots(entry.role)
        if slots > 1 and entry.role in self.interactive and entry.priority != "interactive":
            slots -= 1
        taken = sum(role == entry.role for role in self._away.get(place.name, {}).values())
        return taken < slots

    def _expected(self, role: str, place: str | None = None) -> float:
        """(Lock held) Run time of a job of ``role`` on one PC; unknown there: on any."""
        known = self._seconds.get((place, role))
        if known is None:
            known = next((s for (_, r), s in self._seconds.items() if r == role),
                         self.default_seconds)
        return known

    def _soonest(self, entry: Entry, options: list[Place | None], price: float,
                 waiting: dict[str | None, list[str]]) -> list[Place | None]:
        """(Lock held) Where to run a job (``None``: this PC, where its model costs
        ``price``), best first. ``waiting``: PC -> roles of the jobs that wait for it."""
        now = self._clock()

        def finish(place: Place | None) -> float:
            name = None if place is None else place.name
            running = [e for e in self._running.values() if e.place == name]
            coming = waiting.get(name, [])
            here_soon = entry.role in coming or any(e.role == entry.role for e in running)
            cost = price if place is None else place.price(entry.role)
            return ((0.0 if here_soon else cost) + self._expected(entry.role, name)
                    + (0.0 if place is None else AWAY_SECONDS)
                    + (0.0 if self._free(place, entry) else WAIT_SECONDS)
                    + sum(self._expected(role, name) for role in coming)
                    # One that takes longer than usual is not about to end either.
                    + sum(max(0.25 * self._expected(e.role, name), self._expected(e.role, name)
                              - (now - (e.ready_at or e.started_at or now))) for e in running))

        def rank(place: Place | None) -> tuple[Any, ...]:
            free = self._free(place, entry)  # The player never waits while a PC is free.
            return (entry.priority == "interactive" and not free, finish(place), not free)

        ranked = sorted(options, key=rank)  # Stable: this PC first when nothing speaks for another.
        if entry.group in self._groups:
            last = self._groups[entry.group]  # Its text cache is gone with the model.
            ranked.sort(key=lambda p: (last != (None if p is None else p.name)
                                       or (price if p is None else p.price(entry.role)) > 0
                                       or not self._free(p, entry)))
        return ranked

    def _free(self, place: Place | None, entry: Entry) -> bool:
        """(Lock held) Could the job start on that PC now, as far as its slots go?"""
        return (not self._full(entry.role, entry.priority) if place is None
                else self._has_slot(place, entry))

    def _writing_comes(self, entry: Entry) -> bool:
        """(Lock held) Will announced work need an interactive model soon, whatever becomes
        of ``entry``? Then evicting that model now would only mean to load it again."""
        return any(task.role in self.interactive and RANK[task.priority] >= RANK[entry.priority]
                   and not task.after & self._tasks.keys()
                   and not any(place.offers(task.role) and not place.price(task.role)
                               for place in self._places())
                   for task in self._tasks.values())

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
                   for e in (*self._entries.values(), *self._running_here()))

    def _may_evict_interactive(self, entry: Entry) -> bool:
        """Only blocking work evicts interactive models, and never while one is wanted."""
        return (entry.priority == "blocking" and not self._interactive_demand()
                and not self._writing_comes(entry))

    def _policy(self, entry: Entry) -> tuple[tuple[str, ...], tuple[str, ...]]:
        """(reserve, protected) for one admission attempt of ``entry``."""
        if entry.priority == "interactive" or self._may_evict_interactive(entry):
            return (), ()
        reserve = tuple(sorted(self.interactive - {entry.role}))
        return reserve, tuple(sorted(self.interactive))

    def _keep(self, entry: Entry) -> tuple[str, ...]:
        """Roles other queued jobs will need: evicted only after everything else."""
        return tuple(sorted(({other.role for other in self._entries.values()
                              if other is not entry}
                             | {task.role for task in self._tasks.values()}) - {entry.role}))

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
        following: dict[str, list[Task]] = {}
        for task in self._tasks.values():
            for key in task.after:
                following.setdefault(key, []).append(task)
        chain: dict[str, float] = {}

        def announced(task: Task) -> float:
            """The jobs of a task that are still to come, and the longest chain after it."""
            key = "task:" + task.key
            if key not in chain:
                chain[key] = 0.0  # A circle among tasks ends here.
                chain[key] = task.jobs * self._expected(task.role) + max(
                    (announced(other) for other in following.get(task.key, ())), default=0.0)
            return chain[key]

        def remaining(entry: Entry) -> float:
            if entry.key not in chain:
                task = self._tasks.get(entry.task or "")
                chain[entry.key] = self._expected(entry.role) + max(
                    (remaining(other) for other in dependents.get(entry.key, ())),
                    default=0.0)
                if task is not None:
                    chain[entry.key] = max(chain[entry.key],
                                           self._expected(entry.role) + announced(task))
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
        # Asked without the lock: it may wait for an eviction.
        prices = ({role: self._price(role) for role in {entry.role for entry in ordered}
                   if self._here(role)} if any(self._places()) else {})
        #: PC -> roles of the jobs that wait for it in this pass.
        waiting: dict[str | None, list[str]] = {}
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
                offering = self._offering(entry)
                # Why it cannot run on this PC now (None: it may try).
                holder = next((w for w in short if self._holds(w, entry)), None)
                blocked: dict[str, Any] | None = None
                if offering and not self._here(entry.role):
                    blocked = {"reason": "model_busy"}
                elif holder is not None:
                    blocked = {"reason": "queued_behind", "job": holder.key}
                elif self._full(entry.role, entry.priority) and not offering:
                    blocked = {"reason": "model_busy"}
                elif (self._restore and entry.priority != "interactive"
                        and not self._may_evict_interactive(entry)):
                    # Evicted interactive models come back first: work that may not
                    # evict them must not take their memory while they are away.
                    blocked = {"reason": "restore", "roles": sorted(self._restore)}
                options = [*([None] if blocked is None else []), *offering]
                if offering:
                    options = self._soonest(entry, options, prices.get(entry.role, 0.0), waiting)
                    best = options[0]
                    if not self._free(best, entry):
                        # Waiting for that PC is faster than any other way.
                        name = None if best is None else best.name
                        waiting.setdefault(name, []).append(entry.role)
                        self._set(entry, "waiting_resources", {"reason": "model_busy"}, notes)
                        continue
                    options = [place for place in options if self._free(place, entry)]
                if not options:
                    self._set(entry, "waiting_resources", blocked, notes)
                    continue
                reserve, protected = self._policy(entry)
                keep = self._keep(entry)
                if entry.priority != "interactive" and self._running_here():
                    protected = tuple(sorted({*protected, *keep}))
            # Another PC always takes the job, so what comes after the first one is not
            # needed; this PC may lack the memory, then the next best PC gets it.
            other = next((p for p in options if p is not None), None)
            if options[0] is not None:
                self._begin(entry, Away(entry.role, other), notes)
                continue
            try:
                if not self._provisioned(entry.role):
                    if other is not None:
                        self._begin(entry, Away(entry.role, other), notes)
                        continue
                    with self._lock:
                        self._set(entry, "waiting_resources", {"reason": "provisioning"}, notes)
                    continue
                ticket = self._admit(entry.role, reserve, protected, keep)
            except AdmissionError as error:
                if other is not None and error.code in (
                        "INSUFFICIENT_RESOURCES", "MODEL_BUSY", "ASSET_NOT_READY"):
                    self._begin(entry, Away(entry.role, other), notes)
                    continue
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
            self._begin(entry, ticket, notes)
        for entry in notes:
            self._changed(entry)
        self._preempt_loading(interactive_short)
        self._restore_interactive()
        self._load_ahead(short)
        self._when_idle()

    def _begin(self, entry: Entry, ticket: Ticket | Away, notes: list[Entry]) -> None:
        """Start an admitted job on this PC, or (``Away``) on another one."""
        with self._lock:
            if self._entries.get(entry.key) is not entry or self._stopping:
                ticket.release()  # Cancelled (or stopping) while admission ran.
                return
            del self._entries[entry.key]
            self._running[entry.key] = entry
            if isinstance(ticket, Away):
                entry.place = ticket.place.name
                self._away.setdefault(entry.place, {})[entry.key] = entry.role
            else:
                entry.place = None
                self._busy.setdefault(entry.role, set()).add(entry.key)
                self._restore = [r for r in self._restore if r != entry.role]
                for role in ticket.evicted:
                    if role in self.interactive and role not in self._restore:
                        self._restore.append(role)
            if entry.group is not None:
                self._groups.pop(entry.group, None)
                self._groups[entry.group] = entry.place
                if len(self._groups) > GROUPS_LIMIT:
                    del self._groups[next(iter(self._groups))]
            entry.started_at, entry.short_since = self._clock(), None
            self._set(entry, "running", None, notes)
            self.started.append((entry.key, entry.role, entry.priority))
        try:
            self._start(entry, ticket)
        except Exception as error:  # noqa: BLE001 - the job fails, scheduling goes on
            ticket.release()
            with self._lock:
                self._running.pop(entry.key, None)
                self._leave(entry)
            self._fail(entry, error)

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
            targets = [e for e in self._running_here()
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
        if any(e.priority == "blocking" for e in self._running_here()):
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
                        and entry.role not in self.interactive
                        and not any(place.price(entry.role) == 0
                                    for place in self._offering(entry))):
                    coming.setdefault(entry.role, entry)
            needed = {e.role for e in (*self._entries.values(), *self._running.values())}
            needed |= {task.role for task in self._tasks.values()}
            evicting = {role for role, entry in coming.items()
                        if self._may_evict_interactive(entry) and not self._offering(entry)}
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
