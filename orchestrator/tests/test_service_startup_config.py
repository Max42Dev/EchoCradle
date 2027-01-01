"""Startup configuration boundary; no downloads or inference hosts."""

import asyncio
import sys
import threading
from contextlib import contextmanager
from pathlib import Path
from types import ModuleType, SimpleNamespace

import pytest

from orchestrator.config import OrchestratorConfig
from orchestrator.resolution import ResolutionError
from orchestrator.service import ServiceConfig, _Runtime
from orchestrator.service_protocol import JobSpec
from service_fakes import FakeTicket, facade


def test_selection_flags_removed_and_sources_exclusive(tmp_path: Path) -> None:
    for name in ("profile", "text_model", "tts_model", "stt_model", "shippable_only",
                 "visual_config"):
        with pytest.raises(TypeError):
            ServiceConfig(**{name: "removed"})
    with pytest.raises(ValueError):
        ServiceConfig(config_path=tmp_path / "config.json",
                      orchestrator_config=OrchestratorConfig())


@pytest.mark.parametrize("embedded", [False, True])
def test_start_resolves_off_loop_without_ensuring(monkeypatch, tmp_path, embedded) -> None:
    async def run() -> None:
        loop_thread = threading.get_ident()
        calls = []
        policy = OrchestratorConfig()
        path = None if embedded else tmp_path / "orchestrator.json"
        instance = facade(
            report=SimpleNamespace(to_dict=lambda: {"gpus": []}),
            resolved=SimpleNamespace(
                selections={"agentic": SimpleNamespace(id="fixed-text", parallel_jobs=1)},
                to_dict=lambda: {"effective_residency": "staged"}),
            start=lambda: calls.append("start"), stop=lambda: calls.append("stop"),
            ensure_model=lambda *a, **k: pytest.fail("Startup must not ensure models"),
            capabilities=lambda: {"capabilities": {"agentic": {
                "state": "downloading", "loaded": False, "warm": False,
                "completed_bytes": 1, "total_bytes": 10}}, "provisioning": {}},
        )

        def construct(config_path=None, *, config=None, catalog=None, store=None, runtimes=None):
            assert threading.get_ident() != loop_thread
            assert config_path == path
            assert config is (policy if embedded else None)
            calls.append("construct")
            return instance

        module = ModuleType("orchestrator.orchestrator")
        module.ModelOrchestrator = construct
        monkeypatch.setitem(sys.modules, "orchestrator.orchestrator", module)
        runtime = _Runtime(ServiceConfig(
            config_path=path, orchestrator_config=policy if embedded else None,
            store_root=tmp_path), None, None)
        await runtime.start()
        try:
            await asyncio.wait_for(runtime.startup_task, 2)
            assert runtime.state == "ready", runtime.startup_error
            status = runtime.capabilities()
            assert status["kinds"]["text"]["state"] == "downloading"
            assert status["kinds"]["text"]["loaded"] is False
            assert status["config"] == policy.to_dict()
            assert status["resolved"]["effective_residency"] == "staged"
            job = runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "hello"}))
            assert runtime.job_snapshot(job)["selected_model"] == {"pipeline_id": "fixed-text"}
            assert calls == ["construct", "start"]
        finally:
            await runtime.stop()
        assert calls[-1] == "stop"

    asyncio.run(run())


def test_model_load_off_loop_and_cancel_does_not_publish() -> None:
    async def run() -> None:
        runtime = _Runtime(ServiceConfig(), None, None)
        runtime.loop = asyncio.get_running_loop()
        runtime.state = "ready"
        entered = asyncio.Event()
        release = threading.Event()
        loop_thread = threading.get_ident()
        calls = []

        @contextmanager
        def admitted(ticket):
            # Loading a model under the job's ticket blocks a role executor, never the loop.
            assert threading.get_ident() != loop_thread
            assert ticket.role == "agentic"
            calls.append(ticket.role)
            runtime.loop.call_soon_threadsafe(entered.set)
            try:
                assert release.wait(3)
                yield
            finally:
                ticket.release()

        runtime.facade = facade(
            admitted=admitted, text=SimpleNamespace(loaded_model_id="fixed"),
            stop=lambda: None)
        runtime._infer = lambda job: pytest.fail("Cancelled job must not infer")
        runtime.start_scheduler()
        job = runtime.submit(JobSpec.parse({"kind": "text", "priority": "interactive", "text": "hello"}))
        try:
            await asyncio.wait_for(entered.wait(), 1)
            assert runtime.capabilities()["state"] == "ready"
            runtime.cancel_job(job)
            assert job.host_pending and job.state == "cancelled"
            release.set()
            await runtime.idle(1)
            assert calls == ["agentic"]
            assert not job.host_pending and job.result is None
        finally:
            release.set()
            await runtime.stop()

    asyncio.run(run())


def test_resource_error_preserves_structured_reasons_not_native_prose() -> None:
    error = ResolutionError("private prose", code="INSUFFICIENT_MEMORY",
                            reasons={"agentic": ["peak exceeds budget"]})
    body = _Runtime.service_error(error).body()["error"]
    assert body["code"] == "INSUFFICIENT_MEMORY"
    assert body["details"]["reasons"] == error.reasons
    assert "private" not in str(body)
    native = _Runtime.service_error(RuntimeError("secret path")).body()
    assert "secret" not in str(native)


def test_provisioning_failure_is_structured_and_sanitized() -> None:
    from orchestrator.provisioning import ProvisioningError, ProvisioningFailed
    from orchestrator.storage import InsufficientDiskSpace

    failure = ProvisioningFailed(ProvisioningError(
        "PROVISIONING_FAILED", "private token/path", True, "runtime:test"))
    body = _Runtime.service_error(failure).body()["error"]
    assert body["code"] == "PROVISIONING_FAILED"
    assert body["retryable"] is True
    assert body["details"] == {"asset_id": "runtime:test"}
    assert "private" not in str(body)
    disk = _Runtime.service_error(InsufficientDiskSpace(100, 20, 10, "tts")).body()["error"]
    assert disk["details"] == {"required_bytes": 100, "free_bytes": 20,
                                "reclaimable_bytes": 10, "capability": "tts"}
    invalid = _Runtime.service_error(ResolutionError("private"), startup=True).body()["error"]
    assert invalid["retryable"] is False


def test_status_is_snapshot_only_and_redacts_provisioning_prose() -> None:
    runtime = _Runtime(ServiceConfig(), None, None)
    runtime.state = "ready"
    snapshot = {"capabilities": {"agentic": {
        "state": "failed", "loaded": False, "warm": False,
        "error": {"code": "ASSET_BUSY", "message": "private path", "retryable": True}}},
        "provisioning": {"agentic": {"state": "failed", "error": {
            "code": "ASSET_BUSY", "message": "private URL", "retryable": True}}}}
    runtime.facade = facade(capabilities=lambda: snapshot)
    try:
        status = runtime.capabilities()
        assert status["state"] == "ready"
        assert status["kinds"]["text"]["state"] == "failed"
        assert status["kinds"]["text"]["error"]["retryable"] is True
        assert "private" not in str(status)
        assert snapshot["capabilities"]["agentic"]["error"]["message"] == "private path"
    finally:
        for executor in runtime.executors.values():
            executor.shutdown(wait=True)


@pytest.mark.parametrize("kind", ["text", "tts", "stt"])
def test_native_inference_retains_its_admission_ticket(kind: str) -> None:
    async def run() -> None:
        events = []
        runtime = _Runtime(ServiceConfig(), None, None)
        runtime.loop = asyncio.get_running_loop()

        @contextmanager
        def admitted(ticket):
            events.append(("enter", ticket.role))
            try:
                yield
            finally:
                events.append(("exit", ticket.role))

        host = SimpleNamespace(loaded_model_id="fixed", sample_rate=16000,
                               speaker_id=0, num_speakers=1, is_streaming=True)
        runtime.facade = facade(admitted=admitted, **{kind: host})

        def infer(job):
            assert len(events) == 1
            events.append(("infer", kind))
            return "result"

        runtime._infer = infer
        job = SimpleNamespace(spec=SimpleNamespace(kind=kind), should_stop=lambda: False)
        capability = "agentic" if kind == "text" else kind
        ticket = FakeTicket(capability)
        try:
            assert await asyncio.to_thread(runtime.infer, job, ticket) == "result"
            assert events == [("enter", capability), ("infer", kind), ("exit", capability)]
            assert ticket.released
        finally:
            for executor in runtime.executors.values():
                executor.shutdown(wait=True)

    asyncio.run(run())


@pytest.mark.parametrize("fail", [False, True])
def test_service_closes_injected_store_after_facade_or_constructor_failure(
    monkeypatch, tmp_path: Path, fail: bool,
) -> None:
    async def run() -> None:
        events = []
        store = SimpleNamespace(close=lambda: events.append("store-close"))
        monkeypatch.setattr("orchestrator.service.ModelStore", lambda root: store)
        instance = facade(
            start=lambda: events.append("start"), stop=lambda: events.append("stop"),
            report=SimpleNamespace(to_dict=lambda: {"gpus": []}),
            resolved=SimpleNamespace(selections={}, to_dict=lambda: {}))

        def construct(*args, **kwargs):
            assert kwargs["store"] is store
            if fail:
                raise ResolutionError("private", code="NO_ELIGIBLE_PIPELINE")
            return instance

        monkeypatch.setattr("orchestrator.orchestrator.ModelOrchestrator", construct)
        runtime = _Runtime(ServiceConfig(store_root=tmp_path), None, None)
        await runtime.start()
        await runtime.startup_task
        await runtime.stop()
        assert events == (["store-close"] if fail else ["start", "stop", "store-close"])
        assert runtime.model_store is None
        assert runtime.store_lock._file is None

    asyncio.run(run())