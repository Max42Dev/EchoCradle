"""Eviction victim selection and load preemption in RuntimeAdmission (fake hosts).

Free VRAM/RAM are the totals minus what loaded fake hosts keep resident, exactly
what a live probe reports. Shapes follow exp. 0116 (L4): Qwen4 15.45 GiB VRAM,
CPU-only STT/TTS, DreamShaper and TripoSG workers.
"""
from __future__ import annotations

import threading
from dataclasses import replace
from types import SimpleNamespace

import pytest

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
        return HardwareSnapshot((GPUDevice("cuda:0", self.vram, self.vram - used_v),),
                                self.ram - used_r, 1, 123)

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


def test_keep_roles_are_evicted_last(rig):
    r = rig({"agentic": (6, 6, 0, 0), "image": (6, 6, 0, 0), "image_to_3d": (6, 6, 0, 0)},
            vram=14, retain=("agentic",))
    r.run("image")
    r.run("agentic")
    ticket = r.admission.admit("image_to_3d", keep=("image",))
    assert ticket.evicted == ("agentic",)
    ticket.release()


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
    r = placed_rig(rig, cap=15.0, vram=14.0)  # The full split needs 14.9 GiB.
    ticket = r.admission.admit("agentic")
    try:
        assert ticket.vram_budget_gib is not None and ticket.vram_budget_gib < 15.0
        r.admission._ensure_loaded(ticket)
    finally:
        ticket.release()
    host = r.hosts["agentic"]
    assert host.launched_with == ticket.vram_budget_gib
    assert host.vram <= 14.0
    assert PROFILE.plan(host.launched_with).cpu_moe_layers > PROFILE.plan(15.0).cpu_moe_layers


def test_idle_models_are_evicted_before_the_split_shrinks(rig):
    r = placed_rig(rig, cap=15.0, vram=17, others={"image": (3.4, 3.4, 0, 0)})  # 13.6 left beside it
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


def test_per_job_memory_is_charged_for_every_running_job(rig):
    r = rig({"animation": (4, 0, 2, 0), "image_to_3d": (9, 5, 0, 0)}, vram=15, ram=32)
    for name, limits in (("animation", {"parallel_jobs": 3, "memory_per_job": True}),
                         ("image_to_3d", {"parallel_jobs": 2})):
        selections = r.admission.resolved.selections
        selections[name] = replace(selections[name], workload_limits=limits)
    mesh = [r.admission.admit("image_to_3d") for _ in range(2)]  # Both share one 9 GiB peak.
    first = r.admission.admit("animation")
    with pytest.raises(AdmissionError) as error:
        r.admission.admit("animation")  # 9 + 4 + 4 > 15
    assert (error.value.code, error.value.required_gib) == ("INSUFFICIENT_RESOURCES", 17)
    for ticket in mesh:
        ticket.release()
    rest = [r.admission.admit("animation") for _ in range(2)]  # 3 x 4 GiB fit.
    assert r.admission.pending_ram_gib() == 6
    with pytest.raises(AdmissionError, match="MODEL_BUSY"):
        r.admission.admit("animation")
    for ticket in (first, *rest):
        ticket.release()


def test_background_work_leaves_the_ram_a_loaded_split_has_not_touched_yet(rig):
    from test_placement import PROFILE
    r = placed_rig(rig, cap=15.0, vram=40, ram=100, others={"image": (1, 1, 10, 0)})
    r.run("agentic")
    host, booked = r.hosts["agentic"], PROFILE.plan(15.0).ram_gib
    r.ram = 12.0 + host.ram  # 12 GiB free now; the split still grows by what it booked and has not touched.
    host.ram_used_gib = lambda: booked - 1.0
    r.admission.admit("image", reserve=("agentic",)).release()
    host.ram_used_gib = lambda: booked - 3.0
    with pytest.raises(AdmissionError) as error:
        r.admission.admit("image", reserve=("agentic",), protected=("agentic",))
    assert error.value.resource == "ram" and error.value.reserved_gib == pytest.approx(3.0)
    r.admission.admit("image", protected=("agentic",)).release()  # Nothing reserved.
