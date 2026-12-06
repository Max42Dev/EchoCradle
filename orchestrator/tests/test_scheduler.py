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
from orchestrator.scheduler import Scheduler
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
                 resident: dict[str, float] | None = None, idle_seconds: float = 60) -> None:
        resident = resident or {}
        selections = {
            role: replace(pipeline(f"{role}-fixture", role, vram=peak),
                          resident_vram_gib=resident.get(role, 0.0))
            for role, peak in peaks.items()}
        self.hosts = {role: Host(role, resident.get(role, 0.0)) for role in peaks}
        self.total = total
        resolved = SimpleNamespace(selections=selections, config=config(),
                                   budget=SimpleNamespace(device_id="cuda:0"))
        self.storage = ManagedStorage(tmp_path, min_free_gib=0)
        self.admission = RuntimeAdmission(
            resolved, self.storage, self.hosts, self.snapshot,
            lambda role: self.hosts[role].load())
        self.clock = [1000.0]
        self.running: dict[str, object] = {}
        self.failed: dict[str, BaseException] = {}
        self.warmed: list[str] = []
        #: Roles whose job "start" leaves the model load running (preemptible).
        self.slow_loads: set[str] = set()
        self.preempted: list[str] = []
        self.scheduler = Scheduler(
            roles=peaks, admit=lambda role, reserve, protected, keep: self.admission.admit(
                role, reserve=reserve, protected=protected, keep=keep),
            prepare=self.prepare, start=self.start, fail=self.fail, warm=self.warm,
            preempt=self.preempt, idle_seconds=idle_seconds, clock=lambda: self.clock[0])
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
        if entry.role not in self.slow_loads:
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


def test_blocked_job_holds_back_later_jobs_so_it_cannot_starve(rig):
    r = rig({"image": 2, "image_to_3d": 12, "tts": 1}, total=13)
    r.submit("mesh-1", "image_to_3d")
    r.submit("mesh-2-input", "image")       # fits beside mesh-1
    r.submit("other-mesh", "image_to_3d")    # same model: busy
    r.submit("speech", "tts")                # would fit, but nothing passes a memory wait
    assert r.started() == ["mesh-1"]
    assert r.phase("mesh-2-input")[1]["reason"] == "resources"
    assert r.phase("other-mesh") == ("waiting_resources",
                                     {"reason": "queued_behind", "job": "mesh-2-input"})
    assert r.phase("speech") == ("waiting_resources",
                                 {"reason": "queued_behind", "job": "mesh-2-input"})
    r.finish("mesh-1")
    assert r.started() == ["mesh-1", "mesh-2-input"]
    assert r.phase("other-mesh")[1]["reason"] == "resources"
    assert r.phase("speech") == ("waiting_resources",
                                 {"reason": "queued_behind", "job": "other-mesh"})
    r.finish("mesh-2-input")
    assert r.started() == ["mesh-1", "mesh-2-input", "other-mesh", "speech"]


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


def test_background_evicts_interactive_models_only_after_idle_period(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6},
            idle_seconds=60)
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("mesh", "image_to_3d", "background")
    assert r.started() == ["chat"]
    r.clock[0] += 59
    r.scheduler.pump()
    assert r.started() == ["chat"]
    r.clock[0] += 2
    r.scheduler.pump()
    # Never dropped: once the player is idle the background job runs.
    assert r.started() == ["chat", "mesh"]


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
    r.scheduler.submit("mesh", "image_to_3d", "blocking")  # needs an idle model gone
    r.scheduler.submit("next-image", "image", "blocking", ("mesh",))
    r.scheduler.pump()
    # The image worker is older, but queued work needs it: the idle TTS goes first.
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


def test_interactive_hold_keeps_background_from_evicting_the_llm(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6},
            idle_seconds=60)
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    # The player is in a conversation: the game holds the interactive session.
    r.scheduler.hold_interactive(90)
    r.submit("mesh", "image_to_3d", "background")
    r.clock[0] += 80
    r.scheduler.pump()
    assert r.started() == ["chat"] and r.hosts["agentic"].unloads == 0
    # Renewed while the conversation lasts; never evicted meanwhile.
    r.scheduler.hold_interactive(90)
    r.clock[0] += 80
    r.scheduler.pump()
    assert r.started() == ["chat"]
    # Released: the idle period counts from the last renewal (80 s ago), so work proceeds.
    r.scheduler.hold_interactive(0)
    assert r.scheduler.interactive_hold_remaining == 0
    r.scheduler.pump()
    assert r.started() == ["chat", "mesh"]


def test_interactive_hold_expires_by_itself_and_does_not_stall_blocking_work(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6},
            idle_seconds=60)
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.scheduler.hold_interactive(30)
    r.submit("loading-screen", "image_to_3d", "blocking")
    # Blocking work (a loading screen) is not held back by a conversation hold.
    assert r.started() == ["chat", "loading-screen"]
    r.finish("loading-screen")
    r.scheduler.pump()  # the LLM is restored once preparation is done
    assert r.hosts["agentic"].loaded_model_id == "agentic"
    r.submit("mesh", "image_to_3d", "background")
    r.clock[0] += 29
    r.scheduler.pump()
    assert "mesh" not in r.started()
    r.clock[0] += 62  # hold expired (crashed client) and the idle period passed
    r.scheduler.pump()
    assert r.started()[-1] == "mesh"
    with pytest.raises(ValueError):
        r.scheduler.hold_interactive(-1)


def test_raising_priority_lets_waiting_preparation_proceed_but_never_lowers(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6},
            idle_seconds=60)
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


def test_restore_is_immediate_while_the_player_is_engaged(rig):
    r = rig({"agentic": 6, "image": 11}, total=16, resident={"agentic": 6, "image": 2})
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("image", "image", "blocking")
    r.scheduler.hold_interactive(90)  # a conversation started meanwhile
    r.finish("image")
    assert r.warmed == ["agentic"]


def test_queued_work_that_would_evict_again_blocks_the_restore(rig):
    r = rig({"agentic": 6, "image": 11, "image_to_3d": 12}, total=16,
            resident={"agentic": 6, "image": 2, "image_to_3d": 5}, idle_seconds=60)
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.clock[0] += 61
    r.submit("image", "image", "background")  # the player is idle: may evict the LLM
    r.scheduler.submit("mesh", "image_to_3d", "background", ("image",))
    r.scheduler.pump()
    r.finish("image")
    r.clock[0] += 10
    r.scheduler.pump()
    assert r.started() == ["chat", "image", "mesh"] and r.warmed == []
    r.finish("mesh")
    r.clock[0] += r.scheduler.restore_delay
    r.scheduler.pump()
    assert r.warmed == ["agentic"]


def test_background_job_within_its_idle_period_does_not_block_the_restore(rig):
    r = rig({"agentic": 6, "image": 11, "image_to_3d": 12}, total=16,
            resident={"agentic": 6, "image": 2}, idle_seconds=60)
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("image", "image", "blocking")
    r.scheduler.submit("mesh", "image_to_3d", "background")
    r.finish("image")
    r.clock[0] += r.scheduler.restore_delay
    r.scheduler.pump()
    # The background mesh may not evict the LLM for another ~55 s: restore now.
    assert r.warmed == ["agentic"] and "mesh" not in r.started()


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
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6},
            idle_seconds=60)
    r.slow_loads = {"image_to_3d"}
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.clock[0] += 61
    r.submit("mesh", "image_to_3d", "background")
    assert r.admission.evictions == ["agentic"]
    r.submit("chat-2", "agentic", "interactive")
    assert r.preempted == ["mesh"]
    r.scheduler.pump()
    assert r.preempted == ["mesh"]  # asked once
    assert r.aborted("mesh") is True
    assert r.started() == ["chat", "mesh", "chat-2"]
    assert r.phase("mesh")[0] == "waiting_resources"
    r.slow_loads = set()
    r.finish("chat-2")
    assert r.started() == ["chat", "mesh", "chat-2"]  # the idle period restarts
    r.clock[0] += 61
    r.scheduler.pump()
    assert r.started() == ["chat", "mesh", "chat-2", "mesh"]
    assert r.scheduler.snapshot()["requeued"] == ["mesh"]


def test_blocking_and_loaded_jobs_are_never_preempted(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6})
    r.slow_loads = {"image_to_3d"}
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.submit("mesh", "image_to_3d", "blocking")
    r.submit("chat-2", "agentic", "interactive")
    assert r.preempted == [] and r.phase("chat-2")[1]["reason"] == "resources"


def test_hold_preempts_a_loading_background_job_so_the_llm_returns(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6},
            idle_seconds=60)
    r.slow_loads = {"image_to_3d"}
    r.submit("chat", "agentic", "interactive")
    r.finish("chat")
    r.clock[0] += 61
    r.submit("mesh", "image_to_3d", "background")
    r.scheduler.hold_interactive(90)  # the player walks up to an NPC
    r.scheduler.pump()
    assert r.preempted == ["mesh"]
    r.aborted("mesh")
    assert r.warmed == ["agentic"] and r.hosts["agentic"].loaded_model_id == "agentic"
    assert r.phase("mesh")[0] == "waiting_resources"


def test_a_preempted_job_cancelled_meanwhile_is_not_requeued(rig):
    r = rig({"agentic": 6, "image_to_3d": 12}, total=16, resident={"agentic": 6},
            idle_seconds=60)
    r.slow_loads = {"image_to_3d"}
    r.submit("mesh", "image_to_3d", "background")
    r.submit("chat", "agentic", "interactive")
    assert r.preempted == ["mesh"]
    r.scheduler.cancel("mesh")
    assert r.aborted("mesh") is False
    r.scheduler.finish("mesh", False)
    r.scheduler.pump()
    assert r.started() == ["mesh", "chat"]
