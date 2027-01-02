"""Loads without a job: into free memory only, no inference, no eviction, none at the start."""
from __future__ import annotations

from dataclasses import replace
from types import SimpleNamespace

import pytest

from orchestrator.admission import AdmissionError, RuntimeAdmission
from orchestrator.storage import ManagedStorage
from test_resolution import config, hardware, pipeline


class Host:
    def __init__(self, role: str) -> None:
        self.role = role
        self.loaded_model_id: str | None = None
        self.loads = self.unloads = self.inferences = 0

    def load(self) -> None:
        self.loads += 1
        self.loaded_model_id = self.role

    def unload(self) -> None:
        self.unloads += 1
        self.loaded_model_id = None


def build(tmp_path, peaks: dict[str, float], total: float):
    hosts = {role: Host(role) for role in peaks}
    selections = {role: replace(pipeline(f"{role}-fixture", role, vram=peak),
                                resident_vram_gib=peak)
                  for role, peak in peaks.items()}
    resolved = SimpleNamespace(selections=selections, config=config(),
                               budget=SimpleNamespace(device_id="cuda:0"))

    def snapshot():
        used = sum(peaks[h.role] for h in hosts.values() if h.loaded_model_id)
        return hardware(total - used)

    admission = RuntimeAdmission(resolved, ManagedStorage(tmp_path, min_free_gib=0), hosts,
                                 snapshot, lambda role: hosts[role].load())
    return admission, hosts


def preload(admission: RuntimeAdmission, role: str) -> None:
    ticket = admission.admit(role, preload=True)
    with admission.use(ticket):
        pass


def test_preload_loads_the_model_and_runs_no_inference(tmp_path):
    admission, hosts = build(tmp_path, {"stt": 1, "tts": 1}, total=16)
    preload(admission, "stt")
    assert hosts["stt"].loads == 1
    assert hosts["stt"].loaded_model_id == "stt"
    assert hosts["tts"].loads == 0
    assert hosts["stt"].inferences == 0


def test_preload_never_evicts_a_loaded_model(tmp_path):
    admission, hosts = build(tmp_path, {"agentic": 10, "image": 10}, total=16)
    preload(admission, "agentic")
    with pytest.raises(AdmissionError):
        preload(admission, "image")
    assert hosts["agentic"].loaded_model_id == "agentic"
    assert hosts["agentic"].unloads == 0
    assert admission.evictions == []
    assert hosts["image"].loads == 0


def test_demand_still_evicts_when_a_preload_was_skipped(tmp_path):
    admission, hosts = build(tmp_path, {"agentic": 10, "image": 10}, total=16)
    preload(admission, "agentic")
    with pytest.raises(AdmissionError):
        preload(admission, "image")
    ticket = admission.admit("image")  # Interactive demand may evict an idle model.
    with admission.use(ticket):
        pass
    assert hosts["image"].loaded_model_id == "image"
    assert hosts["agentic"].loaded_model_id is None


def test_a_ready_service_loads_nothing_until_a_model_is_needed():
    import asyncio

    from test_service_contract import dispose, runtime

    service = runtime()
    touched: list[str] = []
    service.facade.preload = lambda role, **_: touched.append(f"load {role}")
    service.facade.admit = lambda role, **_: touched.append(f"admit {role}")
    service._load_profile = lambda: {}
    service.state = "starting"

    async def start():
        service.loop = asyncio.get_running_loop()
        await service.load_profile()
        await asyncio.sleep(0.5)  # Several passes of the scheduler.
        service.scheduler.stop()

    try:
        asyncio.run(start())
        assert service.state == "ready"
        assert touched == []
    finally:
        dispose(service)
