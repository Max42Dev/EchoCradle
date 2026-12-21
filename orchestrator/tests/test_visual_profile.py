"""Unified startup replaces visual profiles, not visual worker/transport coverage.

Synthetic worker/container tests stay in test_visual_backend and service/client
visual suites. Product startup cannot bypass the complete-stack eligibility gate.
"""

import asyncio
import inspect
import io
from pathlib import Path
from types import SimpleNamespace
from uuid import uuid4

import httpx
import pytest

from orchestrator.client import ServiceClient
from orchestrator.config import OrchestratorConfig
from orchestrator.pipelines import PipelineCatalog
from orchestrator.resolution import HardwareSnapshot, ResolutionError, resolve_configuration
from orchestrator.service import ServiceConfig, create_app
from service_fakes import facade


def test_experimental_selection_bypass_removed() -> None:
    import orchestrator.service as service

    assert not hasattr(service, "_VisualFacade")
    for api in (ServiceConfig, ServiceClient, ServiceClient.start_owned):
        parameters = inspect.signature(api).parameters
        assert "profile" not in parameters
        assert "visual_config" not in parameters
        assert "config_path" in parameters


@pytest.mark.parametrize("capability", ["agentic", "tts", "stt", "image", "image_to_3d",
                                        "animation"])
def test_default_inventory_cannot_clear_unverified_stack(capability: str) -> None:
    # Operational eligibility (runnable here) is deliberately separate from the
    # distribution audit; unaudited stacks may run but never clear distribution.
    catalog = PipelineCatalog.default()
    candidates = [p for p in catalog if p.capability == capability]
    assert any(p.eligible for p in candidates)
    assert not any(p.distribution_eligible for p in candidates)
    assert all(p.audit_reasons for p in candidates)


@pytest.mark.parametrize("owned_factory", [ServiceClient, ServiceClient.start_owned])
def test_owned_client_accepts_starting_without_probe_or_installed_models(
    monkeypatch, tmp_path: Path, owned_factory,
) -> None:
    instance = str(uuid4())
    path = tmp_path / "orchestrator.json"
    captured = []
    requests = []

    def spawn(self, *args):
        captured.append(args)
        return {"protocol_version": 1, "service_instance_id": instance, "port": 12345}

    def request(self, method, route, **kwargs):
        requests.append(route)
        if route == "/v1/health/live":
            return {"state": "starting"}
        if route == "/v1/capabilities":
            return {"state": "starting", "probe": None, "kinds": {
                kind: {"state": "queued", "loaded": False, "warm": False}
                for kind in ("text", "tts", "stt", "image", "image_to_3d", "animate_3d")}}
        return {}

    monkeypatch.setattr(ServiceClient, "_spawn", spawn)
    monkeypatch.setattr(ServiceClient, "_request", request)
    with owned_factory(config_path=path) as client:
        assert captured == [(path, None)]
        assert not client.report.has_gpu
        assert client.tts.sample_rate == 0
        assert not client.stt.is_streaming
        assert requests == ["/v1/health/live", "/v1/capabilities"]


def test_spawn_passes_only_unified_policy(monkeypatch, tmp_path: Path) -> None:
    captured = []

    def popen(command, **kwargs):
        captured.append(command)
        raise OSError("fake launch")

    monkeypatch.setattr("orchestrator.client.subprocess.Popen", popen)
    monkeypatch.setattr("orchestrator.client._WindowsJob", lambda: None)
    client = object.__new__(ServiceClient)
    client._token = "test-token"
    path = tmp_path / "policy with spaces.json"
    with pytest.raises(Exception, match="STARTUP_FAILED"):
        client._spawn(path, None)
    assert captured[0][2:] == ["orchestrator.service", "--config-path", str(path.resolve())]


def test_cli_passes_unified_policy_before_serving(monkeypatch, tmp_path: Path) -> None:
    from orchestrator import service

    captured = []
    monkeypatch.setenv("ECHOCRADLE_SERVICE_TOKEN", "test-token")
    monkeypatch.setattr(service, "StoreWriterLock", lambda root: SimpleNamespace(acquire=lambda: None))

    def create(config, **kwargs):
        captured.append(config)
        raise OSError("stop before serving")

    monkeypatch.setattr(service, "create_app", create)
    monkeypatch.setattr(service.sys, "stdout", io.StringIO())
    path = tmp_path / "orchestrator.json"
    assert service.main(["--config-path", str(path)]) == 1
    assert captured[0].config_path == path


def test_resolved_disabled_visual_routes_do_not_consume_inputs(monkeypatch, tmp_path: Path) -> None:
    async def run() -> None:
        app = create_app(ServiceConfig(store_root=tmp_path, port=80), token="test-token")
        runtime = app.state.service
        instance = facade(stop=lambda: None, capabilities=lambda: {"capabilities": {
            name: {"state": "disabled"} for name in
            ("agentic", "tts", "stt", "image", "object_3d", "image_to_3d", "animation")}})

        def load():
            runtime.facade = instance
            return {"probe": {"gpus": []}, "planned": {}, "actual": {}}

        monkeypatch.setattr(runtime, "_load_profile", load)
        async with app.router.lifespan_context(app):
            await runtime.startup_task
            async with httpx.AsyncClient(transport=httpx.ASGITransport(app=app),
                                         base_url="http://127.0.0.1",
                                         headers={"Authorization": "Bearer test-token"}) as client:
                assert (await client.get("/v1/health/ready")).status_code == 200
                for kind in ("image", "image_to_3d", "animate_3d"):
                    spec = {"kind": kind, "priority": "blocking", "seed": 0}
                    spec.update({"text": "portrait"} if kind == "image" else {
                        "input_artifact_id": str(uuid4())})
                    if kind == "image_to_3d":
                        spec["subject"] = "object"
                    response = await client.post("/v1/jobs", json=spec)
                    assert response.json()["error"]["code"] == "UNSUPPORTED_KIND"
                assert not runtime.jobs and not runtime.artifacts
        assert runtime.facade is None

    asyncio.run(run())