"""Cached visual startup/admission regressions; no native imports or downloads."""
from dataclasses import replace
import threading
from types import SimpleNamespace
from unittest.mock import Mock

import pytest

from orchestrator.admission import AdmissionError
from orchestrator.catalog import Catalog
from orchestrator.orchestrator import ModelOrchestrator
from orchestrator.pipelines import PipelineCatalog
from orchestrator.provisioning import AssetAdapter
from orchestrator.service import ServiceConfig, _Runtime
from orchestrator.storage import ManagedStorage
from orchestrator.store import InstalledModel, ModelStore
from orchestrator.visual import VisualCancelled
from orchestrator.visual_deployment import (
    VISUAL_PIPELINES, VISUAL_STAGES, VisualDeploymentError, VisualHost,
    visual_backend, visual_config_path,
)
from test_resolution import config, hardware, pipeline


def visual_pipeline(role: str, pipeline_id: str | None = None):
    entry = pipeline(f"visual:{role}", role, vram=6, ram=4)
    return replace(entry, id=pipeline_id or VISUAL_PIPELINES[role][0], model_ids=(),
                   resident_vram_gib=0, resident_ram_gib=0)


@pytest.fixture
def visual_factory(tmp_path, monkeypatch):
    instances, stores = [], []

    def create(*, roles=tuple(VISUAL_STAGES), available=True, text=False,
               snapshot=None, assets=None, backend=None, pipelines=None):
        backend = backend or Mock(config_path=tmp_path / "visual.json")
        backend.pipeline_availability.return_value = {
            "available": available, "reasons": [] if available else ["Missing cache"]}
        monkeypatch.setattr("orchestrator.orchestrator.visual_backend", lambda path: backend)
        entries = [visual_pipeline(role, (pipelines or {}).get(role)) for role in roles]
        catalog = Catalog([])
        hosts = None
        if text:
            entry = pipeline("text-fixture", vram=2)
            entries.append(entry)
            descriptor = replace(Catalog.default().get("granite-4.2-8b-q4km"),
                                 id="text-fixture")
            catalog = Catalog([descriptor])
            host = Mock(loaded_model_id=None, base_url=None, _process=None)
            host.load.side_effect = lambda m: setattr(host, "loaded_model_id", m.descriptor.id)
            host.unload.side_effect = lambda: setattr(host, "loaded_model_id", None)
            hosts = {"agentic": host}
        directory = tmp_path / f"cache-{len(stores)}"
        store = ModelStore(directory, storage=ManagedStorage(directory, min_free_gib=0))
        stores.append(store)
        store.ensure = Mock(side_effect=AssertionError("No model download permitted"))
        store.is_installed = Mock(return_value=True)
        store.installed = Mock(side_effect=lambda m: InstalledModel(m, directory / m.id))
        settings = config(storage={"min_free_gib": 0},
                          provisioning={"startup_prefetch": False})
        instance = ModelOrchestrator(
            config=settings, catalog=catalog, pipeline_catalog=PipelineCatalog(entries),
            store=store, hosts=hosts, report=hardware(32), assets=assets,
            hardware_probe=snapshot, resolved_path=tmp_path / f"resolved-{len(instances)}.json",
        )
        instances.append(instance)
        return instance, backend

    yield create
    for instance in instances:
        instance.stop()
    for store in stores:
        store.close()


def test_visual_path_environment_and_explicit_precedence(tmp_path, monkeypatch):
    monkeypatch.setenv("ECHOCRADLE_VISUAL_CONFIG", str(tmp_path / "environment.json"))
    assert visual_config_path() == tmp_path / "environment.json"
    assert visual_config_path(tmp_path / "explicit.json") == tmp_path / "explicit.json"
    assert not list(tmp_path.iterdir())


def test_app_home_metadata_precedes_source_discovery(tmp_path, monkeypatch):
    monkeypatch.delenv("ECHOCRADLE_VISUAL_CONFIG", raising=False)
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    target = tmp_path / "visual.json"
    target.write_text("{}", encoding="utf-8")
    assert visual_config_path() == target


def test_metadata_can_relocate_worker_source(tmp_path):
    target = tmp_path / "visual.json"
    target.write_text('{"worker_source":"workers"}', encoding="utf-8")
    assert visual_backend(target).source == tmp_path / "workers"


def test_missing_deployment_is_unavailable_and_never_created(tmp_path):
    target = tmp_path / "missing/visual.json"
    backend = visual_backend(target)
    assert all(not state["available"] for state in backend.availability().values())
    assert not target.parent.exists()


def test_virtual_host_tracks_selection_not_native_residency(tmp_path):
    backend = Mock(config_path=tmp_path / "visual.json")
    backend.pipeline_availability.return_value = {"available": True, "reasons": []}
    host = VisualHost("dreamshaper-8:cuda", "image", backend)
    assert host.loaded_model_id is None
    host.load()
    assert host.loaded_model_id == "dreamshaper-8:cuda"
    host.unload()
    assert host.loaded_model_id is None
    backend.generate_image.assert_not_called()


def test_cached_adapter_never_fakes_installation(tmp_path):
    host = VisualHost("dreamshaper-8:cuda", "image", visual_backend(tmp_path / "absent.json"))
    adapter = host.asset_adapter("visual:image")
    assert not adapter.is_ready()
    with pytest.raises(VisualDeploymentError, match="Cached visual deployment unavailable"):
        adapter.ensure(threading.Event(), Mock())
    assert not adapter.is_ready()


@pytest.mark.parametrize("role,method,extra", [
    ("image", "generate_image", {}), ("object_3d", "generate_3d", {"subject": "object"}),
    ("image_to_3d", "generate_3d", {"subject": "living"}), ("animation", "animate_3d", {}),
])
def test_all_visual_calls_own_admission_and_job_leases(visual_factory, tmp_path, role, method,
                                                       extra):
    mo, backend = visual_factory()
    output = tmp_path / "output"

    def infer(*args, **kwargs):
        assert mo._admission._active == {role: 1}
        assert mo._hosts[role].loaded_model_id == VISUAL_PIPELINES[role][0]
        assert kwargs["pipeline_id"] == VISUAL_PIPELINES[role][0]
        assert any(item["kind"] == "job"
               for item in mo.storage.snapshot()["leases"].values())
        assert kwargs["seed"] == 123
        return output

    getattr(backend, method).side_effect = infer
    assert getattr(mo, method)("input", output, seed=123, **extra) == output
    assert not mo._admission._active
    assert mo.capabilities()["capabilities"][role]["model_id"] is None
    mo.store.ensure.assert_not_called()


@pytest.mark.parametrize("pipeline_id", ["triposr:cuda", "triposg:cuda"])
def test_image_to_3d_dispatches_the_resolved_pipeline(visual_factory, tmp_path, pipeline_id):
    mo, backend = visual_factory(roles=("image_to_3d",),
                                 pipelines={"image_to_3d": pipeline_id})
    mo.generate_3d(tmp_path / "input.png", tmp_path / "mesh.glb", seed=5, subject="living")
    backend.pipeline_availability.assert_called_with("image_to_3d", pipeline_id)
    _, kwargs = backend.generate_3d.call_args
    assert kwargs == {"seed": 5, "should_stop": None, "pipeline_id": pipeline_id}


def test_visual_keeps_idle_text_loaded_when_both_fit(visual_factory, tmp_path):
    # Text (2 GiB) and the image stage (6 GiB) fit the 32 GiB fixture together:
    # the former unconditional "release text before visual" is gone.
    mo, backend = visual_factory(roles=("image",), text=True)
    mo.ensure_model("agentic")
    backend.generate_image.side_effect = lambda *a, **k: tmp_path / "output.png"
    mo.generate_image("prompt", tmp_path / "output.png", seed=1)
    assert mo.text.loaded_model_id == "text-fixture"
    mo.ensure_model("agentic")
    assert mo.text.load.call_count == 1 and mo.text.unload.call_count == 0


def test_visual_evicts_idle_text_only_under_memory_pressure(visual_factory, tmp_path):
    now = [hardware(32)]
    mo, backend = visual_factory(roles=("image",), text=True, snapshot=lambda: now[0])
    mo.ensure_model("agentic")
    # Live free memory with the text model resident no longer fits the image peak.
    now[0] = hardware(5)

    def infer(*args, **kwargs):
        assert mo.text.loaded_model_id is None
        assert "agentic" not in mo._admission._leases
        return tmp_path / "output.png"

    def unload():
        mo.text.loaded_model_id = None
        now[0] = hardware(32)

    mo.text.unload.side_effect = unload
    backend.generate_image.side_effect = infer
    mo.generate_image("prompt", tmp_path / "output.png", seed=1)
    assert mo._admission.evictions == ["agentic"]
    mo.ensure_model("agentic")
    assert mo.text.load.call_count == 2


def test_missing_cache_fails_dependency_queue_without_inference(visual_factory, tmp_path):
    mo, backend = visual_factory(available=False)
    with pytest.raises(AdmissionError) as error:
        mo.generate_image("prompt", tmp_path / "output", seed=1)
    assert error.value.code == "VISUAL_DEPLOYMENT_UNAVAILABLE"
    assert error.value.retryable is False
    state = mo.capabilities()["capabilities"]["image"]
    assert state["state"] == "failed" and state["available"] is False
    backend.generate_image.assert_not_called()


def test_visual_runtime_budget_is_rechecked(visual_factory, tmp_path):
    mo, backend = visual_factory(snapshot=lambda: hardware(1))
    with pytest.raises(AdmissionError) as error:
        mo.generate_image("prompt", tmp_path / "output", seed=1)
    assert error.value.resource == "vram"
    backend.generate_image.assert_not_called()


def test_cancellation_before_request_skips_dependency_checks(visual_factory, tmp_path):
    mo, backend = visual_factory()
    with pytest.raises(VisualCancelled):
        mo.generate_image("prompt", tmp_path / "output", seed=1, should_stop=lambda: True)
    backend.pipeline_availability.assert_not_called()


def test_worker_exception_releases_admission(visual_factory, tmp_path):
    mo, backend = visual_factory()
    backend.generate_image.side_effect = RuntimeError("worker failed")
    with pytest.raises(RuntimeError, match="worker failed"):
        mo.generate_image("prompt", tmp_path / "output", seed=1)
    assert not mo._admission._active


@pytest.mark.parametrize("vram,overlap", [(32, True), (8, False)])
def test_visual_stages_overlap_only_when_memory_fits(visual_factory, tmp_path, vram, overlap):
    mo, backend = visual_factory(snapshot=lambda: hardware(vram))
    entered, release = threading.Event(), threading.Event()
    outcome: list = []

    def image(*args, **kwargs):
        entered.set()
        assert release.wait(5)
        return tmp_path / "image.png"

    backend.generate_image.side_effect = image
    first = threading.Thread(target=lambda: mo.generate_image("x", tmp_path / "i", seed=1))
    first.start()
    try:
        assert entered.wait(3)
        try:
            mo.generate_3d(tmp_path / "input.png", tmp_path / "mesh.glb", seed=1,
                           subject="living")
            outcome.append("ran")
        except AdmissionError as error:
            outcome.append(error.code)
    finally:
        release.set()
        first.join(5)
    assert not first.is_alive()
    # Different stages run side by side when both peaks fit; otherwise a direct
    # caller is refused (the service scheduler would keep the job waiting instead).
    assert outcome == (["ran"] if overlap else ["INSUFFICIENT_RESOURCES"])
    assert backend.generate_3d.call_count == (1 if overlap else 0)
    assert not mo._admission._active


def test_active_text_is_never_evicted_for_visual(visual_factory, tmp_path):
    mo, backend = visual_factory(text=True, snapshot=lambda: hardware(5))
    with mo.request("agentic"):
        with pytest.raises(AdmissionError) as error:
            mo.generate_image("prompt", tmp_path / "output", seed=1)
        assert error.value.code == "INSUFFICIENT_RESOURCES"
        assert mo.text.loaded_model_id == "text-fixture"
        mo.text.unload.assert_not_called()
    backend.generate_image.assert_not_called()


def test_injected_assets_merge_with_default_visual_dependencies(visual_factory, tmp_path):
    ready = AssetAdapter("text-fixture", Mock(), lambda: True)
    mo, backend = visual_factory(text=True, assets={"text-fixture": ready})
    mo.generate_image("prompt", tmp_path / "output", seed=1)
    backend.generate_image.assert_called_once()


def test_service_visual_snapshot_never_probes_backend(visual_factory):
    mo, backend = visual_factory()
    runtime = _Runtime(ServiceConfig(), None, None)
    runtime.facade = mo
    runtime.state = "ready"
    try:
        states = runtime.visual_availability()
        assert set(states) == {"image", "object_3d", "image_to_3d", "animate_3d"}
        assert all(state["cached_only"] and not state["warm"] for state in states.values())
        backend.pipeline_availability.assert_not_called()
    finally:
        for executor in runtime.executors.values():
            executor.shutdown()


def test_facade_reports_whether_each_visual_host_is_loaded(visual_factory):
    mo, _ = visual_factory()
    roles = [role for role in mo.capabilities()["capabilities"] if role in mo._visual_hosts]
    assert roles and not any(mo.capabilities()["capabilities"][role]["loaded"] for role in roles)
    host = mo._visual_hosts[roles[0]]
    host._selected = True
    if host.resident:
        host.backend.workers = {host.pipeline_id: SimpleNamespace(alive=True)}
    assert mo.capabilities()["capabilities"][roles[0]]["loaded"] is True


def test_disabled_visual_has_no_backend_or_host(visual_factory, tmp_path):
    mo, backend = visual_factory(roles=())
    assert mo.visual is None
    with pytest.raises(AdmissionError) as error:
        mo.generate_image("prompt", tmp_path / "output", seed=1)
    assert error.value.code == "UNSUPPORTED_CAPABILITY"
    backend.pipeline_availability.assert_not_called()