"""Scheduler policy over the real RuntimeAdmission with fake hosts and a memory model.

Free VRAM is the device total minus what loaded fake hosts keep resident, exactly
what a live probe would report. Jobs "run" from start until the test finishes them.
"""
from __future__ import annotations

from concurrent.futures import Future
from dataclasses import replace
from types import SimpleNamespace

import pytest

from orchestrator.admission import RuntimeAdmission
from orchestrator.scheduler import INTERACTIVE_ROLES, Scheduler, Task
from orchestrator.storage import ManagedStorage
from test_resolution import config, hardware, pipeline


class Host:
    def __init__(self, role: str, resident: float) -> None:
        self.role, self.resident = role, resident
        self.loaded_model_id: str | None = None
        self.loads = self.unloads = 0

    def load(self) -> None:
        self.loads += 1
        self.loaded_model_id = self.role

    def unload(self) -> None:
        self.unloads += 1
        self.loaded_model_id = None


class Rig:
    """Admission + scheduler; ``finish(key)`` completes a running job."""

    def __init__(self, tmp_path, peaks: dict[str, float], *, total: float = 16,
                 resident: dict[str, float] | None = None,
                 parallel: dict[str, int] | None = None, places: tuple = (),
                 missing: tuple[str, ...] = ()) -> None:
        resident = resident or {}
        parallel = parallel or {}
        selections = {
            role: replace(pipeline(f"{role}-fixture", role, vram=peak),
                          resident_vram_gib=resident.get(role, 0.0),
                          workload_limits={"parallel_jobs": parallel.get(role, 1)})
            for role, peak in peaks.items()}
        self.hosts = {role: Host(role, resident.get(role, 0.0)) for role in peaks}
        self.total = total
        resolved = SimpleNamespace(selections=selections, config=config(),
                                   budget=SimpleNamespace(device_id="cuda:0"))
        self.storage = ManagedStorage(tmp_path, min_free_gib=0)
        self.admission = RuntimeAdmission(
            resolved, self.storage, self.hosts, self.snapshot,
            lambda role: self.hosts[role].load(), retain=INTERACTIVE_ROLES)
        self.clock = [1000.0]
        #: What having a model that is not loaded costs.
        self.price: dict[str, float] = {}
        self.running: dict[str, object] = {}
        self.failed: dict[str, BaseException] = {}
        self.warmed: list[str] = []
        self.idled: list[float] = []
        #: Roles whose job "start" leaves the model load running (preemptible).
        self.slow_loads: set[str] = set()
        #: Early or restoring loads still running, by role (roles in ``slow_loads``).
        self.loading: dict[str, object] = {}
        self.preempted: list[str] = []
        self.scheduler = Scheduler(
            roles=peaks, admit=lambda role, reserve, protected, keep: self.admission.admit(
                role, reserve=reserve, protected=protected, keep=keep),
            prepare=self.prepare, start=self.start, fail=self.fail, warm=self.warm,
            ahead=lambda role, reserve, protected: (
                None if self.admission.loaded(role) else self.admission.admit(
                    role, reserve=reserve, protected=protected or (),
                    preload=protected is None)),
            preempt=self.preempt, parallel=self.admission.parallel,
            idle=lambda: self.idled.append(self.clock[0]),
            places=lambda: places, here=lambda role: role not in missing,
            price=lambda role: 0.0 if self.admission.loaded(role) else self.price.get(role, 30.0),
            clock=lambda: self.clock[0])
        self.provisioning: dict[str, Future] = {}

    def snapshot(self):
        used = sum(h.resident for h in self.hosts.values() if h.loaded_model_id)
        return hardware(self.total - used)

    def prepare(self, role: str) -> Future:
        if role not in self.provisioning:
            future: Future = Future()
            future.set_result(None)
            self.provisioning[role] = future
        return self.provisioning[role]

    def start(self, entry, ticket) -> None:
        if entry.role not in self.slow_loads and entry.place is None:
            self.admission._ensure_loaded(ticket)
        self.running[entry.key] = ticket

    def preempt(self, entry) -> bool:
        if entry.role not in self.slow_loads:
            return False  # loaded: a running job is never interrupted
        self.preempted.append(entry.key)
        return True

    def aborted(self, key) -> bool:
        """The preempted load aborted: release its ticket and requeue the job."""
        self.running.pop(key).release()
        requeued = self.scheduler.requeue(key)
        self.scheduler.pump()
        return requeued

    def fail(self, entry, error) -> None:
        self.failed[entry.key] = error

    def warm(self, role, ticket) -> None:
        if role in self.slow_loads:
            ticket.should_stop, ticket._load_running = (lambda: False), True
            self.loading[role] = ticket
            return
        self.admission._ensure_loaded(ticket)
        self.warmed.append(role)
        ticket.release()
        self.scheduler.warm_done(role)

    def submit(self, key, role, priority="blocking", deps=()):
        self.scheduler.submit(key, role, priority, deps)
        self.scheduler.pump()

    def finish(self, key, ok=True):
        self.running.pop(key).release()
        dependents = self.scheduler.finish(key, ok)
        self.scheduler.pump()
        return dependents

    def started(self):
        return [key for key, _, _ in self.scheduler.started]

    def phase(self, key):
        entry = self.scheduler._entries.get(key) or self.scheduler._running.get(key)
        return entry.phase, entry.wait


@pytest.fixture
def rig(tmp_path):
    rigs = []

    def create(*args, **kwargs):
        made = Rig(tmp_path / f"store-{len(rigs)}", *args, **kwargs)
        rigs.append(made)
        return made

    yield create
    for made in rigs:
        for ticket in list(made.running.values()):
            ticket.release()
        made.admission.stop()
        made.storage.close()


def test_highest_priority_first_then_submission_order(rig):
    r = rig({"image": 1})
    r.scheduler.submit("background", "image", "background")
    r.scheduler.submit("blocking-1", "image", "blocking")
    r.scheduler.submit("blocking-2", "image", "blocking")
    r.scheduler.submit("interactive", "image", "interactive")
    r.scheduler.pump()
    # One model instance runs one job at a time; the rest wait for it.
    assert r.started() == ["interactive"]
    assert r.phase("blocking-1") == ("waiting_resources", {"reason": "model_busy"})
    for key in ("interactive", "blocking-1", "blocking-2"):
        r.finish(key)
    assert r.started() == ["interactive", "blocking-1", "blocking-2", "background"]


def test_dependencies_gate_readiness_and_input_job_order(rig):
    r = rig({"image": 2, "image_to_3d": 4})
    r.submit("image-a", "image")
    r.submit("mesh-a", "image_to_3d", deps=("image-a",))
    r.submit("image-b", "image")
    r.submit("mesh-b", "image_to_3d", deps=("image-b",))
    assert r.started() == ["image-a"]
    assert r.phase("mesh-a") == ("waiting_dependency",
                                 {"reason": "dependency", "jobs": ["image-a"]})
    assert r.phase("image-b") == ("waiting_resources", {"reason": "model_busy"})
    r.finish("image-a")
    # mesh-a (earlier) and image-b both ready; both fit, so they run side by side.
    assert r.started() == ["image-a", "mesh-a", "image-b"]
    r.finish("image-b")
    assert r.phase("mesh-b") == ("waiting_resources", {"reason": "model_busy"})
    r.finish("mesh-a")
    assert r.started()[-1] == "mesh-b"


def test_stages_overlap_when_they_fit_and_wait_when_they_do_not(rig):
    r = rig({"image": 4, "image_to_3d": 10}, total=12)
    r.submit("mesh", "image_to_3d")
    r.submit("image", "image")
    assert r.started() == ["mesh"]
    phase, wait = r.phase("image")
    assert phase == "waiting_resources" and wait["reason"] == "resources"
    assert wait["resource"] == "vram" and wait["required_gib"] == 14
    r.finish("mesh")
    assert r.started() == ["mesh", "image"]
    big = rig({"image": 4, "image_to_3d": 10}, total=20)
    big.submit("mesh", "image_to_3d")
    big.submit("image", "image")
    assert big.started() == ["mesh", "image"]


def test_running_job_is_never_preempted_and_interactive_waits_its_turn(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16)
    r.submit("mesh", "image_to_3d", "background")
    r.submit("chat", "agentic", "interactive")
    assert r.started() == ["mesh"]
    assert r.phase("chat")[1]["reason"] == "resources"
    mesh_ticket = r.running["mesh"]
    r.scheduler.pump()
    assert not mesh_ticket.released and "mesh" in r.running
    r.finish("mesh")
    assert r.started() == ["mesh", "chat"]


def test_a_job_short_of_memory_lets_later_jobs_that_fit_fill_the_gap(rig):
    r = rig({"image": 2, "image_to_3d": 12, "tts": 1}, total=13)
    r.submit("mesh-1", "image_to_3d")
    r.submit("mesh-2-input", "image")       # 12 + 2 > 13: short of memory
    r.submit("other-mesh", "image_to_3d")    # same model: busy
    r.submit("speech", "tts")                # 12 + 1 fits: fills the gap
    assert r.started() == ["mesh-1", "speech"]
    assert r.phase("mesh-2-input")[1]["reason"] == "resources"
    assert r.phase("other-mesh") == ("waiting_resources", {"reason": "model_busy"})


def test_a_job_short_of_memory_holds_back_lower_priorities(rig):
    r = rig({"image": 2, "image_to_3d": 12, "tts": 1}, total=13)
    r.submit("mesh", "image_to_3d")
    r.scheduler.submit("picture", "image", "blocking")     # 12 + 2 > 13: short
    r.scheduler.submit("speech", "tts", "background")      # would fit, but ranks lower
    r.scheduler.pump()
    assert r.started() == ["mesh"]
    assert r.phase("picture")[1]["reason"] == "resources"
    assert r.phase("speech") == ("waiting_resources",
                                 {"reason": "queued_behind", "job": "picture"})
    r.finish("mesh")
    assert r.started() == ["mesh", "picture", "speech"]


def test_a_long_waiting_job_holds_back_its_own_priority_so_it_cannot_starve(rig):
    r = rig({"image": 2, "image_to_3d": 12, "tts": 1}, total=13)
    r.submit("mesh-1", "image_to_3d")
    r.submit("picture", "image")
    assert r.started() == ["mesh-1"]
    r.clock[0] += r.scheduler.hold_after
    r.submit("speech", "tts")                # would fit, but the picture waited too long
    assert r.phase("speech") == ("waiting_resources",
                                 {"reason": "queued_behind", "job": "picture"})
    r.finish("mesh-1")
    assert r.started() == ["mesh-1", "picture", "speech"]


def test_waiting_background_work_never_holds_back_background_text(rig):
    r = rig({"agentic": 8, "image_to_3d": 12, "image": 2}, total=13)
    r.submit("write-1", "agentic", "background")
    r.submit("character", "image_to_3d", "background")
    assert r.phase("character")[1]["reason"] == "resources"
    r.clock[0] += r.scheduler.hold_after
    r.finish("write-1")
    r.submit("write-2", "agentic", "background")
    assert r.started() == ["write-1", "write-2"]
    r.submit("picture", "image", "background")  # Other work still waits behind it.
    assert r.phase("picture")[1]["reason"] == "queued_behind"


def test_longest_remaining_chain_runs_first(rig):
    r = rig({"image": 1, "image_to_3d": 1, "animation": 1}, total=20)
    # Learn run times: pictures 5 s, meshes 100 s, animations 300 s.
    for role, seconds in (("image", 5), ("image_to_3d", 100), ("animation", 300)):
        r.submit(f"learn-{role}", role)
        r.clock[0] += seconds
        r.finish(f"learn-{role}")
    r.scheduler.submit("block", "image", "interactive")  # holds the picture model
    r.scheduler.pump()
    r.submit("object-picture", "image")
    r.submit("object-mesh", "image_to_3d", deps=("object-picture",))
    r.submit("living-picture", "image")
    r.submit("living-mesh", "image_to_3d", deps=("living-picture",))
    r.submit("living-motion", "animation", deps=("living-mesh",))
    assert [k for k, _, _, _ in r.scheduler.snapshot()["queued"]] == [
        "living-picture", "living-mesh", "living-motion", "object-picture", "object-mesh"]
    r.finish("block")
    assert r.started()[-1] == "living-picture"
    r.finish("living-picture")
    # The living mesh (100 + 300 s chain) starts before the object's picture (5 + 100 s).
    assert r.started()[-2:] == ["living-mesh", "object-picture"]


def test_interactive_models_are_reserved_against_background_work(rig):
    # LLM resident 6 GiB of a 7 GiB peak: 1 GiB workspace stays reserved for chat.
    r = rig({"agentic": 7, "image": 9}, total=16, resident={"agentic": 6, "image": 2})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("image", "image", "background")
    # 16 - 6 resident = 10 free; image 9 + reserved chat workspace 1 = 10: fits.
    assert r.started() == ["chat", "image"]
    assert r.hosts["agentic"].loaded_model_id == "agentic"
    r.finish("image")
    tight = rig({"agentic": 7, "image": 10}, total=16, resident={"agentic": 6})
    tight.submit("chat", "agentic", "interactive")
    tight.finish("chat")
    tight.submit("image", "image", "background")
    assert tight.started() == ["chat"]
    wait = tight.phase("image")[1]
    assert wait["reason"] == "resources" and wait["reserved_gib"] == 1
    assert tight.hosts["agentic"].unloads == 0


def test_blocking_work_evicts_idle_llm_and_restores_it_afterwards(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("mesh-1", "image_to_3d", "blocking")
    r.submit("mesh-2", "image_to_3d", "blocking")
    # 12 GiB never fits beside the 6 GiB LLM: with no interactive work queued or
    # running, blocking preparation may evict it rather than wait forever.
    assert r.started() == ["chat", "mesh-1"]
    assert r.admission.evictions == ["agentic"]
    assert r.scheduler.snapshot()["restore"] == ["agentic"]
    r.finish("mesh-1")
    assert r.warmed == []  # mesh-2 still pending: no reload in between.
    r.finish("mesh-2")
    assert r.warmed == []  # a short debounce: the client may submit the next stage
    r.clock[0] += r.scheduler.restore_delay
    r.scheduler.pump()
    assert r.warmed == ["agentic"] and r.hosts["agentic"].loaded_model_id == "agentic"


def test_blocking_work_waits_while_interactive_work_runs_then_proceeds(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.submit("chat-1", "agentic", "interactive")
    r.submit("mesh", "image_to_3d", "blocking")
    assert r.started() == ["chat-1"]
    assert r.phase("mesh")[1]["reason"] == "resources"
    assert r.hosts["agentic"].unloads == 0
    r.finish("chat-1")
    assert r.started() == ["chat-1", "mesh"]
    # A chat arriving now waits for the running mesh (no preemption), then reloads.
    r.submit("chat-2", "agentic", "interactive")
    assert r.phase("chat-2")[1]["reason"] == "resources"
    r.finish("mesh")
    assert r.started() == ["chat-1", "mesh", "chat-2"]
    assert r.hosts["agentic"].loads == 2


def test_background_work_never_evicts_interactive_models(rig):
    # Exp. 0120: every LLM reload after a 3D job cost 88-114 s plus a cold first
    # prompt, so NPC chats timed out. During play the LLM stays loaded.
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("mesh", "image_to_3d", "background")
    r.clock[0] += 3600
    r.scheduler.pump()
    assert r.started() == ["chat"] and r.hosts["agentic"].unloads == 0
    # Never dropped: it waits for memory (or for the player to wait for it).
    assert r.phase("mesh") == ("waiting_resources", {
        "reason": "resources", "resource": "vram", "required_gib": 12.0,
        "available_gib": r.phase("mesh")[1]["available_gib"],
        "reserved_gib": r.phase("mesh")[1]["reserved_gib"]})


def test_background_work_runs_beside_the_llm_when_it_fits(rig):
    r = rig({"agentic": 6, "image": 4}, total=16, resident={"agentic": 6})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("image", "image", "background")
    assert r.started() == ["chat", "image"] and r.hosts["agentic"].unloads == 0

def test_failure_and_cancel_propagate_to_transitive_dependents(rig):
    r = rig({"image": 1, "image_to_3d": 1, "animation": 1})
    r.submit("image", "image")
    r.submit("mesh", "image_to_3d", deps=("image",))
    r.submit("rig", "animation", deps=("mesh",))
    r.submit("other", "image_to_3d")
    assert sorted(r.finish("image", ok=False)) == ["mesh", "rig"]
    assert "mesh" not in r.scheduler._entries and "rig" not in r.scheduler._entries
    assert r.started() == ["image", "other"]
    r.submit("image-2", "image")
    r.submit("mesh-2", "image_to_3d", deps=("image-2",))
    assert r.scheduler.cancel("image-2") == ["mesh-2"]
    r.finish("image-2", ok=False)
    assert "mesh-2" not in r.started()


def test_cancelled_queued_job_never_starts_and_provisioning_does_not_block(rig):
    r = rig({"image": 1, "tts": 1})
    pending: Future = Future()
    r.provisioning["image"] = pending
    r.submit("image", "image")
    r.submit("speech", "tts")
    assert r.phase("image") == ("waiting_resources", {"reason": "provisioning"})
    assert r.started() == ["speech"]
    assert r.scheduler.cancel("image") == []
    pending.set_result(None)
    r.scheduler.pump()
    assert r.started() == ["speech"]


def test_unadmittable_job_fails_without_blocking_others(rig):
    r = rig({"image": 1, "tts": 1})
    failing: Future = Future()
    failing.set_exception(RuntimeError("install failed"))
    r.provisioning["image"] = failing
    r.scheduler._admit = lambda role, reserve, protected, keep: (
        (_ for _ in ()).throw(RuntimeError("broken dependency")) if role == "image"
        else r.admission.admit(role, reserve=reserve, protected=protected))
    r.submit("image", "image")
    r.submit("speech", "tts")
    assert "image" in r.failed and r.started() == ["speech"]


def test_nothing_is_evicted_when_the_job_could_not_fit_anyway(rig):
    r = rig({"image": 3, "image_to_3d": 30}, total=16, resident={"image": 2})
    r.submit("image", "image")
    r.finish("image")
    r.submit("huge", "image_to_3d")
    assert r.phase("huge")[1]["reason"] == "resources"
    assert r.admission.evictions == [] and r.hosts["image"].loaded_model_id == "image"


def test_eviction_spares_models_that_queued_jobs_still_need(rig):
    r = rig({"image": 3, "tts": 3, "image_to_3d": 12}, total=15,
            resident={"image": 2, "tts": 2})
    r.submit("first-image", "image")
    r.finish("first-image")
    r.submit("speech", "tts")
    r.finish("speech")
    r.admission.load_seconds.update(image=20, tts=2)
    r.scheduler.submit("mesh", "image_to_3d", "blocking")  # needs an idle model gone
    r.scheduler.submit("next-image", "image", "blocking", ("mesh",))
    r.scheduler.pump()
    # The image worker is older, but queued work needs it and it loads slowly: TTS goes.
    assert r.admission.evictions == ["tts"]
    assert r.hosts["image"].loaded_model_id == "image"


def test_interactive_model_that_is_not_resident_holds_no_reservation(rig):
    r = rig({"agentic": 7, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.submit("mesh", "image_to_3d", "background")
    # No chat has loaded the LLM: nothing resident to protect, nothing reserved.
    assert r.started() == ["mesh"]


def test_interactive_job_waiting_on_a_dependency_does_not_block_that_dependency(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("mesh", "image_to_3d", "blocking")
    r.finish("mesh")
    r.submit("chat", "agentic", "interactive")  # LLM reloaded (restore) and used
    r.finish("chat")
    r.scheduler.submit("mesh-2", "image_to_3d", "blocking")
    r.scheduler.submit("describe", "agentic", "interactive", ("mesh-2",))
    r.scheduler.pump()
    # The interactive job needs mesh-2's result: mesh-2 may evict the idle LLM.
    assert "mesh-2" in r.started()


def test_preparation_waits_rather_than_evicting_a_model_queued_work_needs(rig):
    # A short picture job must not throw out the idle 3D worker the next mesh needs
    # while something else (here an interactive chat) runs: it waits for that instead.
    r = rig({"agentic": 7, "image": 4, "image_to_3d": 12}, total=15.5,
            resident={"agentic": 6, "image": 2, "image_to_3d": 5})
    r.submit("first-image", "image")
    r.finish("first-image")
    r.submit("first-mesh", "image_to_3d")
    r.finish("first-mesh")
    r.submit("chat", "agentic", "interactive")        # loads beside both workers
    r.scheduler.submit("image", "image", "blocking")
    r.scheduler.submit("mesh", "image_to_3d", "blocking", ("image",))
    r.scheduler.pump()
    assert "image" not in r.started() and "image_to_3d" not in r.admission.evictions
    r.finish("chat")
    # Once the chat is done the picture fits beside all three resident models.
    assert "image" in r.started() and "image_to_3d" not in r.admission.evictions


def test_raising_priority_lets_waiting_preparation_proceed_but_never_lowers(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("mesh", "image_to_3d", "background")
    assert r.started() == ["chat"]  # background must not evict the idle LLM yet
    assert r.scheduler.raise_priority("mesh", "background") is False
    assert r.scheduler.raise_priority("mesh", "blocking") is True
    r.scheduler.pump()
    # The player now waits for it (travel): blocking work may evict the idle LLM.
    assert r.started() == ["chat", "mesh"]
    assert r.scheduler.raise_priority("mesh", "background") is False
    assert r.scheduler._running["mesh"].priority == "blocking"
    assert r.scheduler.raise_priority("unknown", "blocking") is False
    with pytest.raises(ValueError):
        r.scheduler.raise_priority("mesh", "urgent")


def test_restore_waits_out_a_short_debounce_between_dependent_stages(rig):
    # Exp. 0116 b->c: the client submits the 3D stage right after the image stage
    # finished; the LLM was reloaded in between (17 s) only to be evicted again.
    r = rig({"agentic": 6, "image": 11, "image_to_3d": 12}, total=16,
            resident={"agentic": 6, "image": 2, "image_to_3d": 5})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("image", "image", "blocking")
    assert r.admission.evictions == ["agentic"]
    r.finish("image")
    r.clock[0] += 1
    r.scheduler.pump()
    assert r.warmed == []
    r.submit("mesh", "image_to_3d", "blocking")
    assert r.started()[-1] == "mesh" and r.warmed == []
    r.finish("mesh")
    r.clock[0] += r.scheduler.restore_delay - 0.5
    r.scheduler.pump()
    assert r.warmed == []
    r.clock[0] += 0.5
    r.scheduler.pump()
    assert r.warmed == ["agentic"] and r.hosts["agentic"].loads == 2


def test_queued_work_that_would_evict_again_blocks_the_restore(rig):
    r = rig({"agentic": 6, "image": 11, "image_to_3d": 12}, total=16,
            resident={"agentic": 6, "image": 2, "image_to_3d": 5})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("image", "image", "blocking")  # a loading screen: may evict the LLM
    r.scheduler.submit("mesh", "image_to_3d", "blocking", ("image",))
    r.scheduler.pump()
    r.finish("image")
    r.clock[0] += 10
    r.scheduler.pump()
    assert r.started() == ["chat", "image", "mesh"] and r.warmed == []
    r.finish("mesh")
    r.clock[0] += r.scheduler.restore_delay
    r.scheduler.pump()
    assert r.warmed == ["agentic"]

def test_queued_background_work_does_not_block_the_restore(rig):
    r = rig({"agentic": 6, "image": 11, "image_to_3d": 12}, total=16,
            resident={"agentic": 6, "image": 2})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("image", "image", "blocking")
    r.scheduler.submit("mesh", "image_to_3d", "background")
    r.finish("image")
    r.clock[0] += r.scheduler.restore_delay
    r.scheduler.pump()
    # The background mesh may never evict the LLM: restore now, the mesh waits.
    assert r.warmed == ["agentic"] and "mesh" not in r.started()
    r.clock[0] += 3600
    r.scheduler.pump()
    assert "mesh" not in r.started() and r.hosts["agentic"].unloads == 1

def test_jobs_waiting_for_a_download_do_not_block_the_restore(rig):
    r = rig({"agentic": 6, "image": 11, "image_to_3d": 12}, total=16,
            resident={"agentic": 6, "image": 2})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("image", "image", "blocking")
    r.provisioning["image_to_3d"] = Future()
    r.submit("mesh", "image_to_3d", "blocking")
    assert r.phase("mesh") == ("waiting_resources", {"reason": "provisioning"})
    r.finish("image")
    r.clock[0] += r.scheduler.restore_delay
    r.scheduler.pump()
    assert r.warmed == ["agentic"]


def test_interactive_job_preempts_a_background_job_still_loading(rig):
    # Exp. 0116 e: text submitted 5 s after a background mesh started waited 189 s
    # for the mesh worker's load and job. Its load is aborted and the job requeued.
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.slow_loads = {"image_to_3d"}
    r.submit("mesh", "image_to_3d", "background")  # the LLM is not loaded yet
    r.submit("chat", "agentic", "interactive")
    assert r.preempted == ["mesh"]
    r.scheduler.pump()
    assert r.preempted == ["mesh"]  # asked once
    assert r.aborted("mesh") is True
    assert r.started() == ["mesh", "chat"]
    assert r.phase("mesh")[0] == "waiting_resources"
    r.slow_loads = set()
    r.finish("chat")
    r.clock[0] += 3600
    r.scheduler.pump()
    assert r.started() == ["mesh", "chat"]  # never beside the LLM, never evicting it
    assert r.scheduler.raise_priority("mesh", "blocking")  # the player travels there
    r.scheduler.pump()
    assert r.started() == ["mesh", "chat", "mesh"]
    assert r.scheduler.snapshot()["requeued"] == ["mesh"]

def test_blocking_and_loaded_jobs_are_never_preempted(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.slow_loads = {"image_to_3d"}
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("mesh", "image_to_3d", "blocking")
    r.submit("chat-2", "agentic", "interactive")
    assert r.preempted == [] and r.phase("chat-2")[1]["reason"] == "resources"


def test_a_preempted_job_cancelled_meanwhile_is_not_requeued(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.slow_loads = {"image_to_3d"}
    r.submit("mesh", "image_to_3d", "background")
    r.submit("chat", "agentic", "interactive")
    assert r.preempted == ["mesh"]
    r.scheduler.cancel("mesh")
    assert r.aborted("mesh") is False
    r.scheduler.finish("mesh", False)
    r.scheduler.pump()
    assert r.started() == ["mesh", "chat"]


def test_the_next_model_loads_while_the_work_before_it_runs(rig):
    r = rig({"image": 3, "image_to_3d": 9, "animation": 4}, total=15)
    r.submit("picture", "image")
    r.submit("mesh", "image_to_3d", deps=("picture",))
    r.submit("moves", "animation", deps=("mesh",))
    assert r.warmed == ["image_to_3d"]  # Not animation: its dependency does not run yet.
    r.finish("picture")
    assert r.started() == ["picture", "mesh"] and r.hosts["image_to_3d"].loads == 1


def test_a_model_never_loads_ahead_by_eviction_or_beside_too_little_memory(rig):
    r = rig({"agentic": 5, "image": 3, "image_to_3d": 9}, total=15, resident={"agentic": 5})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("picture", "image", "background")
    r.submit("mesh", "image_to_3d", "background", deps=("picture",))
    assert r.warmed == [] and r.admission.evictions == []


def test_blocking_work_loads_ahead_in_place_of_an_idle_model_nobody_needs(rig):
    r = rig({"object_3d": 5, "image": 3, "image_to_3d": 9}, total=15,
            resident={"object_3d": 5, "image": 3})
    r.submit("chest", "object_3d")
    r.finish("chest")
    r.submit("picture", "image")
    r.submit("mesh", "image_to_3d", deps=("picture",))
    assert r.admission.evictions == ["object_3d"] and r.warmed == ["image_to_3d"]
    r.finish("picture")
    assert r.started()[-1] == "mesh" and r.hosts["image_to_3d"].loads == 1


def test_loading_ahead_never_evicts_the_llm(rig):
    # Exp. 0124: 3D loading ahead threw out a text model that takes five minutes to reload.
    r = rig({"agentic": 5, "image": 3, "object_3d": 9}, total=15,
            resident={"agentic": 5, "image": 3})
    r.submit("campaign", "agentic")
    r.finish("campaign")
    r.submit("picture", "image")
    r.submit("chest", "object_3d", deps=("picture",))
    assert r.warmed == [] and r.admission.evictions == []
    r.finish("picture")  # Now the idle picture model makes the room.
    assert r.started()[-1] == "chest" and r.admission.evictions == ["image"]


def test_loading_ahead_never_evicts_a_model_queued_work_needs(rig):
    r = rig({"agentic": 5, "image": 3, "image_to_3d": 9}, total=15, resident={"agentic": 5})
    r.submit("campaign", "agentic")
    r.finish("campaign")
    r.submit("picture", "image")
    r.submit("story", "agentic", "background", deps=("picture",))
    r.submit("mesh", "image_to_3d", deps=("picture",))
    assert r.warmed == [] and r.admission.evictions == []


def test_an_early_load_gives_way_only_to_higher_priority(rig):
    r = rig({"image": 3, "image_to_3d": 9, "object_3d": 5, "agentic": 6}, total=15)
    r.slow_loads.add("image_to_3d")
    r.submit("picture", "image", "background")
    r.submit("mesh", "image_to_3d", "background", deps=("picture",))
    early = r.loading["image_to_3d"]
    r.submit("chest", "object_3d", "background")  # Same priority: waits for the load.
    assert r.phase("chest")[1]["reason"] == "resources" and not early._preempted
    r.submit("chat", "agentic", "interactive")
    assert early._preempted
    early.release()
    r.scheduler.warm_done("image_to_3d")
    r.scheduler.pump()
    assert "chat" in r.started()


def test_idle_is_reported_once_after_the_last_work(rig):
    r = rig({"image": 3})
    r.submit("picture", "image")
    r.finish("picture")
    r.scheduler.pump()
    assert r.idled == []  # The next stage may follow at once.
    r.clock[0] += 5
    r.scheduler.pump()
    r.scheduler.pump()
    assert r.idled == [1005.0]
    r.submit("picture-2", "image")
    r.finish("picture-2")
    r.clock[0] += 5
    r.scheduler.pump()
    assert len(r.idled) == 2


# -- text slots -----------------------------------------------------------------

def test_background_text_leaves_the_last_slot_to_the_player(rig):
    r = rig({"agentic": 6}, resident={"agentic": 6}, parallel={"agentic": 2})
    r.submit("region", "agentic", "background")
    r.submit("quest", "agentic", "blocking")
    assert r.started() == ["region"]
    assert r.phase("quest") == ("waiting_resources", {"reason": "model_busy"})
    r.submit("answer", "agentic", "interactive")
    assert r.started() == ["region", "answer"]  # Beside the long text, not after it.
    r.submit("answer-2", "agentic", "interactive")
    assert r.phase("answer-2") == ("waiting_resources", {"reason": "model_busy"})
    r.finish("region")
    assert r.started()[-1] == "answer-2"  # Before the older preparation text.
    r.finish("answer")
    assert r.phase("quest")[1] == {"reason": "model_busy"}
    r.finish("answer-2")
    assert r.started()[-1] == "quest"
    assert r.hosts["agentic"].loads == 1


def test_two_players_get_both_text_slots(rig):
    r = rig({"agentic": 6}, resident={"agentic": 6}, parallel={"agentic": 2})
    r.submit("one", "agentic", "interactive")
    r.submit("two", "agentic", "interactive")
    assert r.started() == ["one", "two"]


# -- other PCs (places) ------------------------------------------------------------


class Helper:
    """Another PC; ``roles``: role -> jobs at once. Its models are loaded by default."""

    def __init__(self, name="helper", loaded=True, **roles) -> None:
        self.name, self.roles, self.is_loaded = name, roles, loaded

    def offers(self, role):
        return role in self.roles

    def slots(self, role):
        return self.roles.get(role, 0)

    def price(self, role):
        return 0.0 if self.is_loaded else 30.0


def places_of(r, *keys):
    return [r.scheduler._running[key].place for key in keys]


def test_jobs_spread_over_the_pcs(rig):
    r = rig({"image": 1}, places=(Helper(image=1),))
    for key in ("a", "b", "c"):
        r.submit(key, "image")
    # The helper has its model in memory already; then this PC; then both are busy.
    assert places_of(r, "a", "b") == ["helper", None]
    assert r.phase("c") == ("waiting_resources", {"reason": "model_busy"})
    r.finish("a")
    assert places_of(r, "c") == ["helper"]


def test_a_job_goes_where_it_ends_first(rig):
    r = rig({"image": 1}, places=(Helper(image=4),))
    r.submit("here", "image")
    r.submit("away", "image")
    places = dict(zip(("here", "away"), places_of(r, "here", "away")))
    there = next(key for key, place in places.items() if place == "helper")
    local = next(key for key, place in places.items() if place is None)
    r.clock[0] += 10
    r.finish(local)
    r.clock[0] += 90
    r.finish(there)  # Took 100 s there and 10 s here.
    r.submit("next", "image")
    assert places_of(r, "next") == [None]


def test_memory_short_here_sends_the_job_away(rig):
    r = rig({"agentic": 10, "image": 10}, resident={"agentic": 10},
            places=(Helper(image=1, loaded=False),))
    r.submit("chat", "agentic", "interactive")
    r.submit("picture", "image")
    assert places_of(r, "chat", "picture") == [None, "helper"]
    assert r.hosts["agentic"].unloads == 0


def test_a_job_waits_for_a_busy_pc_rather_than_unload_a_model(rig):
    r = rig({"agentic": 10, "image": 10}, resident={"agentic": 10}, places=(Helper(image=1),))
    r.price["image"] = 90.0  # Load the picture model, and later the text model again.
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("one", "image")
    r.submit("two", "image")  # 60 s of waiting are cheaper.
    assert places_of(r, "one") == ["helper"]
    assert r.phase("two") == ("waiting_resources", {"reason": "model_busy"})
    assert r.hosts["agentic"].unloads == 0
    r.submit("three", "image")  # Two jobs wait there already: now it is worth it.
    assert places_of(r, "three") == [None] and r.hosts["agentic"].unloads == 1


def test_little_memory_writes_everything_first(rig):
    """The whole job list is known: the text model goes once, after the last text."""
    r = rig({"agentic": 10, "image": 10}, resident={"agentic": 10})
    r.scheduler.announce([Task("people", "agentic", "blocking"),
                          Task("build", "agentic", "blocking", jobs=3),
                          Task("faces", "image", "blocking", frozenset({"people"}), 2)])
    r.scheduler.submit("text-1", "agentic", "blocking", task="people")
    r.scheduler.pump()
    r.finish("text-1")
    r.scheduler.announce([], ["people"])
    r.scheduler.submit("face-1", "image", "blocking", task="faces")
    r.scheduler.pump()
    assert r.phase("face-1")[0] == "waiting_resources"  # Between two texts of the builder.
    for number in range(3):
        r.scheduler.submit(f"build-{number}", "agentic", "blocking", task="build")
        r.scheduler.pump()
        r.finish(f"build-{number}")
    assert r.hosts["agentic"].unloads == 0
    r.scheduler.announce([], ["build"])
    r.scheduler.pump()
    assert places_of(r, "face-1") == [None] and r.hosts["agentic"].unloads == 1


@pytest.mark.parametrize("total,places", [(32, ()), (16, (Helper(image=1),))])
def test_more_memory_or_pcs_work_beside_the_writing(rig, total, places):
    r = rig({"agentic": 10, "image": 10}, resident={"agentic": 10}, total=total, places=places)
    r.scheduler.announce([Task("build", "agentic", "blocking", jobs=3)])
    r.scheduler.submit("build-1", "agentic", "blocking", task="build")
    r.submit("face", "image")
    assert places_of(r, "build-1", "face") == [None, places[0].name if places else None]


def test_announced_work_counts_for_the_longest_chain(rig):
    r = rig({"image": 1, "animation": 1})
    r.submit("running", "image")
    r.scheduler.announce([Task("person", "image", "blocking"),
                          Task("moves", "animation", "blocking", frozenset({"person"}))])
    r.scheduler.submit("stone", "image", "blocking")
    r.scheduler.submit("person", "image", "blocking", task="person")
    r.finish("running")
    assert places_of(r, "person") == [None]


def test_the_last_text_slot_of_a_helper_is_the_players(rig):
    r = rig({"agentic": 10}, places=(Helper(agentic=2),))
    r.submit("write-1", "agentic")
    r.submit("write-2", "agentic")
    r.submit("write-3", "agentic")
    assert sorted(places_of(r, "write-1", "write-2"), key=str) == [None, "helper"]
    assert r.phase("write-3")[0] == "waiting_resources"
    r.submit("talk", "agentic", "interactive")
    assert places_of(r, "talk") == ["helper"]


def test_a_conversation_returns_to_its_pc(rig):
    r = rig({"agentic": 10}, places=(Helper(agentic=2),))
    r.submit("other", "agentic", "interactive")
    first = places_of(r, "other")[0]
    r.scheduler.submit("talk-1", "agentic", "interactive", group="npc.smith")
    r.scheduler.pump()
    place = places_of(r, "talk-1")[0]
    r.finish("talk-1")
    r.finish("other")
    for number in range(2, 4):
        r.scheduler.submit(f"talk-{number}", "agentic", "interactive", group="npc.smith")
        r.scheduler.pump()
        assert places_of(r, f"talk-{number}") == [place]
        r.finish(f"talk-{number}")
    assert first == "helper"


def test_a_failed_pc_does_not_get_the_job_again(rig):
    r = rig({"image": 1}, places=(Helper(image=1),))
    r.submit("picture", "image")
    assert places_of(r, "picture") == ["helper"]
    assert r.scheduler.elsewhere("picture")
    r.running.pop("picture").release()
    assert r.scheduler.requeue("picture", avoid="helper")
    r.scheduler.pump()
    assert places_of(r, "picture") == [None]


def test_work_only_a_helper_can_do_waits_for_it(rig):
    r = rig({"image": 1}, places=(Helper(image=1),), missing=("image",))
    r.submit("a", "image")
    r.submit("b", "image")
    assert places_of(r, "a") == ["helper"]
    assert not r.scheduler.elsewhere("a")
    assert r.phase("b") == ("waiting_resources", {"reason": "model_busy"})
    r.finish("a")
    assert places_of(r, "b") == ["helper"]


def test_local_jobs_stay(rig):
    r = rig({"image": 1}, places=(Helper(image=4),))
    r.scheduler.submit("mine", "image", "blocking", local_only=True)
    r.scheduler.pump()
    assert places_of(r, "mine") == [None]


def test_the_price_of_a_model_counts_what_must_go_for_it(rig):
    r = rig({"agentic": 10, "image": 10, "image_to_3d": 4}, resident={"agentic": 10})
    budget = r.admission.resolved.budget
    budget.ai_vram_gib, budget.ai_ram_gib = 16, 64
    r.admission.load_seconds.update(agentic=90, image=20, image_to_3d=30)
    assert r.admission.price("image") == 20
    r.submit("chat", "agentic", "interactive")
    r.admission.load_seconds["agentic"] = 90
    assert r.admission.price("agentic") == 0
    assert r.admission.price("image") == 20 + 90
    assert r.admission.price("image_to_3d") == 30  # Fits beside it.
