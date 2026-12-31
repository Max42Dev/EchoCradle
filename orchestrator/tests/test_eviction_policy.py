"""Eviction victim selection and load preemption in RuntimeAdmission (fake hosts).

Free VRAM/RAM are the totals minus what loaded fake hosts keep resident, exactly
what a live probe reports. Shapes follow exp. 0116 (L4): Qwen4 15.45 GiB VRAM,
CPU-only STT/TTS, DreamShaper and TripoSG workers.
"""
from __future__ import annotations

import json
import logging
import math
import threading
from dataclasses import replace
from types import SimpleNamespace

import pytest

from orchestrator import service_log
from orchestrator.admission import AdmissionError, RuntimeAdmission
from orchestrator.storage import ManagedStorage
from test_resolution import config, pipeline

from orchestrator.resolution import GPUDevice, HardwareSnapshot


class Host:
    def __init__(self, role: str, vram: float, ram: float) -> None:
        self.role, self.vram, self.ram = role, vram, ram
        self.loaded_model_id: str | None = None

    def load(self) -> None:
        self.loaded_model_id = self.role

    def unload(self) -> None:
        self.loaded_model_id = None


class Rig:
    """``models``: role -> (peak VRAM, resident VRAM, peak RAM, resident RAM)."""

    def __init__(self, tmp_path, models: dict[str, tuple[float, float, float, float]], *,
                 vram: float = 16, ram: float = 32, retain=()) -> None:
        selections = {
            role: replace(pipeline(f"{role}-fixture", role, vram=peak_v, ram=peak_r),
                          resident_vram_gib=res_v, resident_ram_gib=res_r)
            for role, (peak_v, res_v, peak_r, res_r) in models.items()}
        self.hosts = {role: Host(role, m[1], m[3]) for role, m in models.items()}
        self.vram, self.ram = vram, ram
        self.commit: float | None = None  # RAM + swap file: no limit.
        self.clock = [100.0]
        resolved = SimpleNamespace(selections=selections, config=config(),
                                   budget=SimpleNamespace(device_id="cuda:0"))
        self.storage = ManagedStorage(tmp_path, min_free_gib=0)
        self.load_hook = None
        self.admission = RuntimeAdmission(resolved, self.storage, self.hosts, self.snapshot,
                                          self.load, retain=retain,
                                          clock=lambda: self.clock[0])

    def load(self, role, should_stop=None) -> None:
        if self.load_hook is not None:
            self.load_hook(role, should_stop)
        self.hosts[role].load()

    def snapshot(self) -> HardwareSnapshot:
        used_v = sum(h.vram for h in self.hosts.values() if h.loaded_model_id)
        used_r = sum(h.ram for h in self.hosts.values() if h.loaded_model_id)
        return HardwareSnapshot(
            (GPUDevice("cuda:0", self.vram, self.vram - used_v),), self.ram - used_r, 1, 123,
            available_commit_gib=(None if self.commit is None
                                  else self.commit - used_v - used_r))

    def run(self, role: str, seconds: float = 1.0) -> list[str]:
        """Admit, load (taking ``seconds``) and finish one job; returns its evictions."""
        ticket = self.admission.admit(role)
        hook = self.load_hook
        self.load_hook = lambda *_: self.clock.__setitem__(0, self.clock[0] + seconds)
        self.admission._ensure_loaded(ticket)
        self.load_hook = hook
        ticket.release()
        self.clock[0] += 1
        return list(ticket.evicted)


@pytest.fixture
def rig(tmp_path):
    made: list[Rig] = []

    def create(*args, **kwargs) -> Rig:
        made.append(Rig(tmp_path / f"store-{len(made)}", *args, **kwargs))
        return made[-1]

    yield create
    for r in made:
        r.admission.stop()
        r.storage.close()


L4 = {"stt": (0, 0, 1.2, 1.2), "tts": (0, 0, 0.8, 0.8), "agentic": (15.45, 15.45, 11.7, 11.7),
      "image": (3.4, 2.2, 3.0, 2.4), "image_to_3d": (12.0, 4.8, 8.5, 6.0)}


def test_vram_shortage_never_evicts_cpu_only_models(rig):
    # Exp. 0116 b: the image job evicted STT, TTS, then Qwen4. Only Qwen4 holds VRAM.
    r = rig(L4, vram=15.88, ram=26)
    for role in ("stt", "tts", "agentic"):
        r.run(role)
    assert r.run("image") == ["agentic"]
    assert r.hosts["stt"].loaded_model_id and r.hosts["tts"].loaded_model_id


def test_ram_shortage_evicts_only_models_that_hold_ram(rig):
    r = rig({"agentic": (6, 6, 0, 0), "tts": (0, 0, 3, 3), "image": (0, 0, 4, 4)},
            vram=16, ram=6)
    r.run("agentic")
    r.run("tts")
    assert r.run("image") == ["tts"]  # The GPU-only LLM frees no RAM.
    assert r.hosts["agentic"].loaded_model_id == "agentic"


def test_one_sufficient_victim_beats_several_partial_ones(rig):
    r = rig({"image": (3, 3, 0, 0), "animation": (3, 3, 0, 0), "agentic": (8, 8, 0, 0),
             "image_to_3d": (8, 8, 0, 0)}, vram=16)
    r.run("image")
    r.run("animation")
    r.run("agentic")
    # 2 GiB free, 6 short: the older small workers would both go and still not suffice.
    assert r.run("image_to_3d") == ["agentic"]


def test_cheapest_reload_then_least_recently_used(rig):
    r = rig({"image": (4, 4, 0, 0), "animation": (4, 4, 0, 0), "image_to_3d": (10, 10, 0, 0)},
            vram=14)
    r.run("image", seconds=70)       # measured: 70 s load
    r.run("animation", seconds=20)
    assert r.run("image_to_3d") == ["animation"]  # cheaper to load again
    assert r.admission.status()["load_seconds"] == {"image": 70, "animation": 20,
                                                    "image_to_3d": 1}
    even = rig({"image": (4, 4, 0, 0), "animation": (4, 4, 0, 0),
                "image_to_3d": (10, 10, 0, 0)}, vram=14)
    even.run("animation", seconds=5)
    even.run("image", seconds=5)
    even.run("animation", seconds=0)  # used again later: image is least recently used
    assert even.run("image_to_3d") == ["image"]


def test_retained_interactive_models_go_after_idle_workers(rig):
    # The mesh worker reloads in ~100 s nobody waits for; the LLM in ~15 s a player waits for.
    r = rig({"agentic": (8, 8, 0, 0), "image_to_3d": (5, 5, 0, 0), "image": (4, 4, 0, 0)},
            vram=16, retain=("agentic",))
    r.run("agentic", seconds=15)
    r.run("image_to_3d", seconds=100)
    assert r.run("image") == ["image_to_3d"]
    # But a retained model goes when the workers alone cannot make room.
    tight = rig({"agentic": (8, 8, 0, 0), "image_to_3d": (2, 2, 0, 0), "image": (9, 9, 0, 0)},
                vram=16, retain=("agentic",))
    tight.run("agentic")
    tight.run("image_to_3d")
    assert tight.run("image") == ["agentic"]  # the worker alone (2 GiB) never sufficed
    assert tight.hosts["image_to_3d"].loaded_model_id == "image_to_3d"


def test_of_the_needed_models_the_quickest_to_reload_goes(rig):
    r = rig({"agentic": (6, 6, 0, 0), "image": (6, 6, 0, 0), "image_to_3d": (6, 6, 0, 0)},
            vram=14, retain=("agentic",))
    r.run("image", seconds=20)
    r.run("agentic", seconds=70)
    ticket = r.admission.admit("image_to_3d", keep=("image",))
    ticket.release()
    assert ticket.evicted == ("image",)


def test_a_job_waits_for_running_work_instead_of_evicting_the_llm(rig):
    # A mesh threw the LLM out to run beside a picture that was ready 6 s later.
    r = rig({"agentic": (6, 6, 0, 0), "image": (6, 6, 0, 0), "image_to_3d": (6, 6, 0, 0)},
            vram=14, retain=("agentic",))
    r.run("agentic")
    picture = r.admission.admit("image")
    try:
        with r.admission.use(picture), pytest.raises(AdmissionError):
            r.admission.admit("image_to_3d")
    finally:
        picture.release()
    assert r.run("image_to_3d") == ["image"]


def test_hopeless_requests_evict_nothing(rig):
    r = rig({"stt": (0, 0, 1, 1), "agentic": (4, 4, 0, 0), "image_to_3d": (20, 5, 0, 0)},
            vram=16)
    r.run("stt")
    r.run("agentic")
    with pytest.raises(AdmissionError):
        r.admission.admit("image_to_3d")
    assert r.admission.evictions == []


def test_workers_holding_more_than_estimated_are_still_evicted_for_the_llm(rig):
    # Exp. 0119 run 1: idle DreamShaper + TripoSG held 7.5 GiB VRAM against 7.0
    # estimated resident; judged by estimates, Qwen4's 7.6 GiB shortfall looked
    # hopeless and the interactive text waited forever. Peaks bound what they hold.
    r = rig(L4, vram=15.88, ram=26, retain=("agentic",))
    r.hosts["image"].vram, r.hosts["image_to_3d"].vram = 2.6, 5.4
    r.run("image")
    r.run("image_to_3d")
    assert r.run("agentic") == ["image_to_3d", "image"]
    assert r.hosts["agentic"].loaded_model_id == "agentic"


def test_preempting_a_load_aborts_it_and_frees_the_role(rig):
    r = rig({"image_to_3d": (12, 5, 0, 0)})
    started, release = threading.Event(), threading.Event()

    def slow_load(role, should_stop):
        started.set()
        while not should_stop():
            if release.wait(0.01):
                return
        raise RuntimeError("load aborted")

    r.load_hook = slow_load
    ticket = r.admission.admit("image_to_3d")
    ticket.should_stop = lambda: False
    assert ticket.preempt() is False  # not loading yet
    errors: list[BaseException] = []

    def use() -> None:
        try:
            with r.admission.use(ticket):
                pass
        except BaseException as exc:  # noqa: BLE001
            errors.append(exc)

    thread = threading.Thread(target=use)
    thread.start()
    assert started.wait(5)
    assert ticket.preempt() is True
    thread.join(5)
    assert isinstance(errors[0], AdmissionError) and errors[0].code == "PREEMPTED"
    assert ticket.released and not r.admission.active("image_to_3d")
    assert r.hosts["image_to_3d"].loaded_model_id is None
    assert r.admission.status()["loaded"] == []


def test_a_loaded_model_cannot_be_preempted(rig):
    r = rig({"image_to_3d": (12, 5, 0, 0)})
    ticket = r.admission.admit("image_to_3d")
    ticket.should_stop = lambda: False
    with r.admission.use(ticket):
        assert ticket.preempt() is False
    # Without a stop hook a load cannot be aborted, so it is never claimed preempted.
    other = r.admission.admit("image_to_3d")
    seen: list[bool] = []
    r.hosts["image_to_3d"].unload()
    r.admission._leases.pop("image_to_3d").close()
    r.load_hook = lambda role, stop: seen.append(other.preempt())
    with r.admission.use(other):
        pass
    assert seen == [False]


# -- placement-aware models are re-planned at every load ----------------------


class PlacedHost(Host):
    """A split LLM: its VRAM follows the budget it was launched with."""

    def __init__(self, cap: float) -> None:
        super().__init__("agentic", 0, 0)
        self.vram_budget_gib = cap
        self.launched_with: float | None = None

    def load(self) -> None:
        from test_placement import PROFILE
        plan = PROFILE.plan(self.vram_budget_gib)
        self.vram, self.ram, self.launched_with = plan.vram_gib, plan.ram_gib, self.vram_budget_gib
        super().load()


def placed_rig(rig, cap: float, *, vram: float, ram: float = 64, others=None):
    from test_placement import PROFILE
    r = rig({"agentic": (1, 1, 0, 0), **(others or {})}, vram=vram, ram=ram)
    full = PROFILE.plan(cap)
    selection = replace(r.admission.resolved.selections["agentic"], placement=PROFILE,
                        peak_vram_gib=full.vram_gib, resident_vram_gib=full.vram_gib,
                        peak_ram_gib=full.ram_gib, resident_ram_gib=full.ram_gib,
                        adapter_options={"vram_budget_gib": cap})
    r.admission.resolved.selections["agentic"] = selection
    r.hosts["agentic"] = r.admission.hosts["agentic"] = PlacedHost(cap)
    return r


def test_split_loads_with_less_vram_instead_of_waiting_forever(rig):
    # Exp. 0120: the split was planned for 15.242 GiB, the live budget stayed at 15.235.
    from test_placement import PROFILE
    r = placed_rig(rig, cap=15.0, vram=14.0)  # The full split needs 15 GiB.
    ticket = r.admission.admit("agentic")
    try:
        assert ticket.vram_budget_gib is not None and ticket.vram_budget_gib < 15.0
        r.admission._ensure_loaded(ticket)
    finally:
        ticket.release()
    host = r.hosts["agentic"]
    assert host.launched_with == ticket.vram_budget_gib
    assert host.vram <= 14.0
    assert PROFILE.plan(host.launched_with).expert_cache_gib < PROFILE.plan(15.0).expert_cache_gib


def test_idle_models_are_evicted_before_the_split_shrinks(rig):
    # 13.6 GiB are left beside the picture model.
    r = placed_rig(rig, cap=15.0, vram=17, others={"image": (3.4, 3.4, 0, 0)})
    r.run("image")
    assert r.run("agentic") == ["image"]
    assert r.hosts["agentic"].launched_with == 15.0  # The full split, not a smaller one.


def test_split_that_fits_no_ram_still_waits(rig):
    r = placed_rig(rig, cap=15.0, vram=8, ram=4)
    with pytest.raises(AdmissionError) as error:
        r.admission.admit("agentic")
    assert error.value.code == "INSUFFICIENT_RESOURCES"
    assert r.admission._allotted["agentic"] == 15.0  # Not left shrunk after a refusal.


def test_cpu_only_role_is_not_held_back_by_a_loading_gpu_model(rig):
    # Exp. 0120: TTS waited for "14.755 GiB VRAM" while the LLM was loading.
    r = rig({"agentic": (14, 14, 2, 2), "tts": (0, 0, 0.8, 0.8)}, vram=15, ram=32)
    llm = r.admission.admit("agentic")
    try:
        r.hosts["agentic"].vram = 14  # Half-loaded weights already show as used.
        r.hosts["agentic"].loaded_model_id = "agentic"
        speech = r.admission.admit("tts")
        speech.release()
    finally:
        llm.release()


def elastic_rig(rig, *, vram: float, others):
    """An LLM loaded with 15 GiB (10.5 of them expert cache) that can resize live."""
    r = placed_rig(rig, cap=15.0, vram=vram, others=others)
    r.admission.retain = frozenset({"agentic"})
    host = r.hosts["agentic"]
    host.resizes = []

    def resize_vram(gib: float, free_gib: float) -> float:
        assert free_gib == r.snapshot().devices[0].free_vram_gib
        host.vram = max(5.0, min(15.0, host.vram + gib))
        host.resizes.append(round(host.vram, 2))
        host.vram_budget_gib = host.vram
        return host.vram

    host.resize_vram = resize_vram
    r.run("agentic")
    return r


def test_the_llm_gives_vram_back_before_anything_is_evicted_and_regrows(rig):
    r = elastic_rig(rig, vram=20, others={"image": (3, 2, 0, 0), "object_3d": (5, 5, 0, 0)})
    assert r.run("image") == [] and r.hosts["agentic"].resizes == []  # 5 GiB were free.
    assert r.run("object_3d") == []
    assert r.hosts["agentic"].resizes == [12.75]  # 3 free, 5 needed, 0.25 headroom.
    r.admission.regrow()  # Everything stays loaded: only the headroom is free.
    assert r.hosts["agentic"].resizes == [12.75]
    r.admission._unload("object_3d")
    r.admission.regrow()
    assert r.hosts["agentic"].vram == 15.0


def test_the_llm_keeps_its_vram_while_it_answers(rig):
    r = elastic_rig(rig, vram=17, others={"image": (3, 2, 0, 0)})
    chat = r.admission.admit("agentic")
    try:
        with pytest.raises(AdmissionError):
            r.admission.admit("image")
        r.admission.regrow()
        assert r.hosts["agentic"].resizes == []
    finally:
        chat.release()


def test_shrinking_and_evicting_work_together_or_not_at_all(rig):
    others = {"image": (3, 2, 0, 0), "image_to_3d": (13, 9, 0, 0)}
    r = elastic_rig(rig, vram=18.5, others=others)
    r.run("image")
    # 1.5 GiB free + 2 from the idle picture model + 10 from the cache.
    assert r.run("image_to_3d") == ["image"] and r.hosts["agentic"].vram < 6
    assert r.hosts["agentic"].loaded_model_id == "agentic"

    r = elastic_rig(rig, vram=18.5, others={"image_to_3d": (13.8, 9, 0, 0)})
    with pytest.raises(AdmissionError):  # The LLM is protected and cannot give enough.
        r.admission.admit("image_to_3d", protected=("agentic",))
    assert r.hosts["agentic"].resizes == [] and r.admission.evictions == []


def test_the_llm_is_asked_again_when_it_rounds_down(rig):
    r = elastic_rig(rig, vram=17, others={"object_3d": (5, 5, 0, 0)})
    host = r.hosts["agentic"]

    def in_pieces(gib: float, free_gib: float) -> float:
        host.vram += math.ceil(gib / 0.5) * 0.5  # Gives back less than asked for.
        host.resizes.append(host.vram)
        host.vram_budget_gib = host.vram
        return host.vram

    host.resize_vram = in_pieces
    assert r.run("object_3d") == []
    assert host.vram == 12.0  # 2 free, 5 needed.


def test_a_host_that_cannot_resize_is_evicted_instead(rig):
    r = elastic_rig(rig, vram=17, others={"object_3d": (5, 5, 0, 0)})

    def refuse(gib: float, free_gib: float) -> float:
        raise RuntimeError("busy")

    r.hosts["agentic"].resize_vram = refuse
    assert r.run("object_3d") == ["agentic"]


def test_a_shrunken_llm_is_not_evicted_for_vram_it_no_longer_holds(rig):
    r = elastic_rig(rig, vram=20, others={"object_3d": (10, 10, 0, 0),
                                          "image_to_3d": (14, 9, 0, 0)})
    r.run("object_3d")
    assert r.hosts["agentic"].vram == 9.75
    with pytest.raises(AdmissionError):  # 0.25 free + 9.75: never 14.
        r.admission.admit("image_to_3d", protected=("object_3d",))
    assert r.admission.evictions == []


def test_ram_and_vram_together_must_fit_what_windows_can_allocate(rig):
    # Exp. 0124: Blender crashed at start; RAM and VRAM were free, the swap file was full.
    r = elastic_rig(rig, vram=30, others={"image": (3, 3, 2, 2), "object_3d": (5, 5, 2, 2)})
    llm = r.hosts["agentic"]
    r.commit = llm.vram + llm.ram + 2 + 6  # 6 GiB beside the reserve of 2.
    assert r.run("image") == [] and llm.resizes == []
    assert r.run("object_3d") == [] and llm.resizes == [8.75]  # 1 left, 7 needed.
    r.admission.regrow()  # VRAM is free, allocatable memory is not: 4 GiB stay for others.
    assert llm.resizes == [8.75, 7.0]
    r.admission.regrow()
    assert llm.resizes == [8.75, 7.0]


def test_the_llm_loads_smaller_when_its_full_size_would_leave_nothing_to_others(rig):
    from test_placement import PROFILE
    r = placed_rig(rig, cap=15.0, vram=20)
    r.commit = 15 + PROFILE.plan(15).ram_gib + 2.5  # Fits, but only 2.5 GiB would be left.
    r.run("agentic")
    assert r.hosts["agentic"].launched_with == pytest.approx(11.5)
    assert r.snapshot().available_commit_gib == pytest.approx(6.0)


def test_the_llm_makes_room_when_other_programs_take_the_memory(rig):
    # 2026-12-31: an editor opened while the game loaded; Windows refused memory to the game.
    r = elastic_rig(rig, vram=30, others={"image": (3, 3, 2, 2)})
    llm = r.hosts["agentic"]
    r.commit = llm.vram + llm.ram + 10
    r.admission.regrow()
    assert llm.resizes == []
    r.commit -= 8  # Opened while nothing runs.
    r.admission.regrow()
    assert llm.resizes == [13.0]
    r.commit -= 3  # Opened just before the next answer.
    answer = r.admission.admit("agentic")
    assert llm.resizes == [13.0, 10.0]
    r.commit -= 2  # It cannot resize while it answers.
    r.admission.regrow()
    assert llm.resizes == [13.0, 10.0]
    answer.release()
    r.commit += 13  # All closed again.
    r.admission.regrow()
    assert llm.vram == 15.0


def test_a_voice_job_waits_for_running_work_instead_of_evicting_the_llm(rig):
    r = elastic_rig(rig, vram=30, others={"image": (3, 3, 2, 2), "tts": (0, 0, 0.8, 0.8)})
    r.admission.retain = frozenset({"agentic", "tts"})
    llm = r.hosts["agentic"]
    r.commit = 5 + llm.ram + 2 + 5.5  # 0.5 GiB left beside the shrunken LLM and the picture.
    picture = r.admission.admit("image")
    try:
        assert llm.resizes == [5.5]  # As small as it gets.
        with pytest.raises(AdmissionError):
            r.admission.admit("tts")
    finally:
        picture.release()
    assert r.run("tts") == []  # The picture is done: there is room.
    assert llm.loaded_model_id is not None


def test_loads_and_evictions_are_recorded_for_the_timeline(rig, caplog):
    r = rig({"image": (3, 3, 0, 0), "image_to_3d": (9, 9, 0, 0)}, vram=10, ram=32)
    with caplog.at_level(logging.INFO, logger="orchestrator.admission"):
        r.run("image")
        r.run("image_to_3d")
    events = [json.loads(record.getMessage().removeprefix(service_log.MARK))
              for record in caplog.records if record.getMessage().startswith(service_log.MARK)]
    assert [(event["event"], event["role"]) for event in events] == [
        ("load", "image"), ("loaded", "image"), ("unload", "image"),
        ("load", "image_to_3d"), ("loaded", "image_to_3d")]
