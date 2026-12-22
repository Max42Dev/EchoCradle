"""Background preload: loads into free memory only, never runs inference, never evicts."""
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


def test_service_preload_follows_priority_skips_what_does_not_fit_and_logs_timeline():
    import asyncio
    import time

    from orchestrator.service import _Runtime

    calls: list[str] = []

    class Facade:
        config = SimpleNamespace(provisioning=SimpleNamespace(
            priority=("stt", "tts", "agentic", "image")))
        resolved = SimpleNamespace(selections=dict.fromkeys(("agentic", "stt", "tts", "image")))

        def preload(self, capability, *, should_stop=None, mark=None):
            calls.append(capability)
            mark("provisioned")
            if capability == "tts":
                raise AdmissionError("tts", code="INSUFFICIENT_RESOURCES")
            mark("loaded")

    runtime = _Runtime.__new__(_Runtime)  # Only the preload state; no server or store.
    runtime.facade = Facade()
    runtime.state = "ready"
    runtime._t0 = time.monotonic()
    runtime.timeline = []
    runtime.preloads = {}
    runtime.jobs = {}
    asyncio.run(runtime.preload_all())

    assert calls == ["stt", "tts", "agentic", "image"]
    assert runtime.preloads["stt"]["state"] == "loaded"
    assert runtime.preloads["tts"]["state"] == "skipped"
    assert runtime.preloads["tts"]["reason"] == "INSUFFICIENT_RESOURCES"
    events = [entry["event"] for entry in runtime.timeline]
    assert events[0] == "preload_started" and events[-1] == "preload_done"
    assert "stt.loaded" in events and "tts.skipped" in events


def test_preload_of_other_models_waits_until_no_job_needs_the_machine(monkeypatch):
    import asyncio
    import time

    import orchestrator.service as service

    monkeypatch.setattr(service, "IDLE_SECONDS", 0.2)
    calls: list[str] = []

    class Facade:
        config = SimpleNamespace(provisioning=SimpleNamespace(priority=("stt", "image")))
        resolved = SimpleNamespace(selections=dict.fromkeys(("stt", "image")))

        def preload(self, capability, *, should_stop=None, mark=None):
            calls.append(capability)

    runtime = service._Runtime.__new__(service._Runtime)
    runtime.facade, runtime.state = Facade(), "ready"
    runtime._t0, runtime.timeline, runtime.preloads = time.monotonic(), [], {}
    job = SimpleNamespace(state="running", completed=None)  # E.g. its model still loads.
    runtime.jobs = {"chat": job}

    async def scenario():
        preload = asyncio.create_task(runtime.preload_all())
        await asyncio.sleep(0.7)
        assert calls == ["stt"]  # Interactive models never wait.
        job.state, job.completed = "succeeded", time.monotonic()
        await asyncio.wait_for(preload, 5)

    asyncio.run(scenario())
    assert calls == ["stt", "image"]
