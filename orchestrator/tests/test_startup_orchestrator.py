"""Fixed-portfolio integration with synthetic evidence; never real downloads."""
from dataclasses import replace
import json
import threading
from unittest.mock import Mock

import pytest

from orchestrator.admission import AdmissionError
from orchestrator.catalog import Catalog
from orchestrator.config import ConfigurationError
from orchestrator.orchestrator import ModelOrchestrator
from orchestrator.pipelines import PipelineCatalog
from orchestrator.provisioning import AssetAdapter
from orchestrator.resolution import HardwareSnapshot, ResolutionError
from orchestrator.store import InstalledModel, ModelStore
from orchestrator.storage import ManagedStorage
from test_resolution import config, hardware, pipeline
from text_models import small_catalog


@pytest.fixture
def factory(tmp_path):
    instances = []
    stores = []

    def create(*, pipelines=None, snapshot=None, settings=None, assets=None,
               hardware_probe=None, hosts=None, **kwargs):
        entries = pipelines if pipelines is not None else [
            pipeline("text-fixture", vram=0),
            pipeline("voice-fixture", "tts", 0),
            pipeline("ears-fixture", "stt", 0),
        ]
        source = small_catalog()
        templates = {"agentic": "granite-4.2-8b-q4km", "tts": "kokoro-en-v0_19",
                     "stt": "sensevoice-small"}
        models = [replace(source.get(templates[p.capability]), id=p.model_ids[0],
                          params=dict(source.get(templates[p.capability]).params)) for p in entries]
        if any("silero-vad" in p.asset_ids for p in entries):
            models.append(source.get("silero-vad"))
        directory = tmp_path / f"cache-{len(stores)}"
        storage = ManagedStorage(directory, min_free_gib=0)
        store = ModelStore(directory, storage=storage)
        stores.append(store)
        store.is_installed = Mock(return_value=True)
        store.installed = Mock(side_effect=lambda m: InstalledModel(m, directory / m.id))
        store.ensure = Mock(side_effect=AssertionError("No download is allowed"))
        if hosts is None:
            hosts = {}
            for p in entries:
                host = Mock(loaded_model_id=None, speaker_id=0, num_speakers=11)
                host.load.side_effect = lambda m, h=host: setattr(h, "loaded_model_id", m.descriptor.id)
                host.unload.side_effect = lambda h=host: setattr(h, "loaded_model_id", None)
                hosts[p.capability] = host
        instance = ModelOrchestrator(
            config=settings or config(storage={"min_free_gib": 0}), catalog=Catalog(models),
            store=store, report=snapshot or hardware(), pipeline_catalog=PipelineCatalog(entries),
            hosts=hosts, assets=assets, hardware_probe=hardware_probe,
            resolved_path=tmp_path / f"resolved-{len(instances)}.json", **kwargs,
        )
        instances.append(instance)
        return instance

    yield create
    for instance in instances:
        instance.stop()
    for store in stores:
        store.close()


@pytest.fixture
def mo(factory):
    return factory()


def test_unresolvable_catalog_fails_before_store_hosts_or_report_write(monkeypatch, tmp_path):
    import orchestrator.orchestrator as module

    store = Mock(side_effect=AssertionError("store constructed before resolution"))
    host = Mock(side_effect=AssertionError("host constructed before resolution"))
    monkeypatch.setattr(module, "ModelStore", store)
    monkeypatch.setattr(module, "TextHost", host)
    target = tmp_path / "resolved.json"
    with pytest.raises(ResolutionError):
        ModelOrchestrator(
            report=hardware(), resolved_path=target,
            pipeline_catalog=PipelineCatalog([
                replace(pipeline("blocked"), adapter_available=False),
            ]),
        )
    assert not target.exists()
    store.assert_not_called()
    host.assert_not_called()


def test_start_background_prefetch_never_loads_hosts(factory):
    entered, release = threading.Event(), threading.Event()

    def ensure(cancel, report):
        entered.set()
        assert release.wait(3)

    ready = set()
    def install(cancel, report):
        ensure(cancel, report)
        ready.add("text-fixture")

    mo = factory(pipelines=[pipeline("text-fixture", vram=0)], assets={
        "text-fixture": AssetAdapter("text-fixture", install,
                                      lambda: "text-fixture" in ready)})
    try:
        mo.start()
        assert entered.wait(2)
        assert mo.capabilities()["provisioning"]["agentic"]["state"] == "downloading"
        mo.text.load.assert_not_called()
        assert mo.storage.snapshot()["leases"]
    finally:
        release.set()


def test_report_is_separate_atomic_serializable_and_config_unmodified(factory, tmp_path):
    path = tmp_path / "user.json"
    path.write_text('{"schema_version":1}', encoding="utf-8")
    mo = factory(config_path=path)
    assert path.read_text() == '{"schema_version":1}'
    payload = json.loads(mo.resolved_path.read_text())
    assert payload["selections"]["agentic"]["id"] == "text-fixture"
    assert not list(tmp_path.glob("*.tmp"))


def test_resource_pressure_is_structured_without_reselection(factory):
    now = [hardware(ram=32)]
    mo = factory(hardware_probe=lambda: now[0])
    now[0] = hardware(ram=0.1)
    with pytest.raises(AdmissionError) as error:
        mo.chat([])
    assert error.value.resource == "ram"
    assert error.value.required_gib == 1
    assert error.value.available_gib == 0.1
    assert mo.resolved.selections["agentic"].id == "text-fixture"
    mo.text.load.assert_not_called()


def test_loaded_own_cost_not_double_subtracted(factory):
    now = [hardware(8)]
    mo = factory(pipelines=[pipeline("text-fixture", vram=6)], hardware_probe=lambda: now[0])
    mo.ensure_model("agentic")
    now[0] = replace(hardware(8), devices=(replace(hardware(8).devices[0], free_vram_gib=2),))
    mo.chat([])
    mo.text.load.assert_called_once()


@pytest.mark.parametrize("resident,free,required,admitted", [
    (None, 5, 6, False), (None, 6, 6, True),
    (0, 5, 6, False), (2, 4, 4, True), (6, 0, 0, True),
])
def test_loaded_gpu_unknown_residency_reserves_full_peak(
    factory, resident, free, required, admitted,
):
    now = [hardware(8)]
    entry = replace(pipeline("text-fixture", vram=6), resident_vram_gib=resident)
    mo = factory(pipelines=[entry], hardware_probe=lambda: now[0])
    mo.ensure_model("agentic")
    now[0] = hardware(free)
    if admitted:
        with mo.request("agentic"):
            assert mo._admission._active == {"agentic": 1}
    else:
        with pytest.raises(AdmissionError) as error:
            with mo.request("agentic"):
                pytest.fail("Unknown residency must not grant resident VRAM credit")
        assert error.value.resource == "vram"
        assert error.value.required_gib == required
        assert error.value.available_gib == free
    assert mo.resolved.selections["agentic"].resident_vram_gib == resident
    assert (mo.resolved.selections["agentic"].resident_vram_gib is None) == (resident is None)
    mo.text.load.assert_called_once()


@pytest.mark.parametrize("second_loaded", [False, True])
def test_active_gpu_unknown_residency_reserves_full_workspace(factory, second_loaded):
    now = [hardware(12)]
    entries = [replace(pipeline("text-fixture", vram=6), resident_vram_gib=None),
               replace(pipeline("voice-fixture", "tts", 6), resident_vram_gib=None)]
    mo = factory(pipelines=entries, snapshot=now[0], hardware_probe=lambda: now[0])
    mo.ensure_model("agentic")
    if second_loaded:
        mo.ensure_model("tts")
    with mo.request("agentic"):
        now[0] = hardware(11)
        with pytest.raises(AdmissionError) as error:
            with mo.request("tts"):
                pytest.fail("Active unknown residency must reserve the full peak")
        assert error.value.resource == "vram"
        assert error.value.required_gib == 12
        now[0] = hardware(12)
        with mo.request("tts"):
            now[0] = hardware(0)
            with mo.request("tts"):
                assert mo._admission._active == {"agentic": 1, "tts": 2}


@pytest.mark.parametrize("resident,free,required,admitted", [
    (None, 0, 6, False),
    (None, 5, 6, False),
    (None, 6, 6, True),
    (0, 0, 6, False),
    (2, 3, 4, False),
    (2, 4, 4, True),
    (6, 0, 0, True),
])
def test_loaded_cpu_still_needs_workspace_ram(factory, resident, free, required, admitted):
    now = [hardware(ram=8)]
    mo = factory(pipelines=[pipeline("voice-fixture", "tts", 0, ram=6,
                                     resident_ram=resident)], hardware_probe=lambda: now[0])
    mo.ensure_model("tts")
    now[0] = hardware(ram=free)
    if admitted:
        with mo.request("tts"):
            assert mo._admission._active == {"tts": 1}
    else:
        with pytest.raises(AdmissionError) as error:
            with mo.request("tts"):
                pytest.fail("Unsafe workspace was admitted")
        assert error.value.resource == "ram"
        assert error.value.required_gib == required
        assert error.value.available_gib == free
    mo.tts.load.assert_called_once()
    assert not mo._admission._active


@pytest.mark.parametrize("resident,free,second_loaded,required,admitted", [
    (None, 8, True, 12, False),
    (None, 8, False, 12, False),
    (None, 12, True, 12, True),
    (2, 8, True, 8, True),
    (2, 6, True, 8, False),
    (2, 8, False, 10, False),
    (2, 10, False, 10, True),
])
def test_overlapping_cpu_workspaces_use_observed_free_and_active_reservations(
    factory, resident, free, second_loaded, required, admitted,
):
    now = [hardware(ram=32)]
    entries = [pipeline("voice-fixture", "tts", 0, ram=6, resident_ram=resident),
               pipeline("ears-fixture", "stt", 0, ram=6, resident_ram=resident)]
    mo = factory(pipelines=entries, hardware_probe=lambda: now[0])
    mo.ensure_model("tts")
    if second_loaded:
        mo.ensure_model("stt")
    # Keep the live snapshot fixed: active workspaces may not be allocated yet.
    # Admission must reserve them, not assume a future probe will notice them.
    now[0] = hardware(ram=free)
    entered, release = threading.Event(), threading.Event()
    errors = []

    def worker():
        try:
            with mo.request("tts"):
                entered.set()
                assert release.wait(5)
        except BaseException as error:
            errors.append(error)

    thread = threading.Thread(target=worker)
    thread.start()
    try:
        assert entered.wait(2)
        if admitted:
            with mo.request("stt"):
                assert mo._admission._active == {"tts": 1, "stt": 1}
        else:
            with pytest.raises(AdmissionError) as error:
                with mo.request("stt"):
                    pytest.fail("Overlapping workspaces exceeded observed available RAM")
            assert error.value.resource == "ram"
            assert error.value.required_gib == required
            assert error.value.available_gib == free
            assert mo._admission._active == {"tts": 1}
            if not second_loaded:
                mo.stt.load.assert_not_called()
    finally:
        release.set()
        thread.join(5)
    assert not thread.is_alive()
    assert not errors
    assert not mo._admission._active


def test_nested_same_role_reuses_workspace_reservation(factory):
    now = [hardware(ram=12)]
    mo = factory(pipelines=[pipeline("voice-fixture", "tts", 0, ram=6),
                            pipeline("ears-fixture", "stt", 0, ram=6)],
                 hardware_probe=lambda: now[0])
    with mo.request("tts"):
        now[0] = hardware(ram=0)
        with mo.request("tts"):
            assert mo._admission._active == {"tts": 2}
            now[0] = hardware(ram=12)
            with mo.request("stt"):
                assert mo._admission._active == {"tts": 2, "stt": 1}
        assert mo._admission._active == {"tts": 1}
    mo.tts.load.assert_called_once()
    assert not mo._admission._active


def test_gpu_workspace_reserves_peak_minus_resident_for_active_roles(factory):
    now = [hardware(12)]
    entries = [replace(pipeline("text-fixture", vram=6), resident_vram_gib=2),
               replace(pipeline("voice-fixture", "tts", 6), resident_vram_gib=2)]
    mo = factory(pipelines=entries, snapshot=now[0], hardware_probe=lambda: now[0])
    mo.ensure_model("agentic")
    mo.ensure_model("tts")
    now[0] = hardware(8)
    with mo.request("agentic"):
        now[0] = hardware(6)
        with pytest.raises(AdmissionError) as error:
            with mo.request("tts"):
                pytest.fail("Active GPU workspace was not reserved")
        assert error.value.resource == "vram"
        assert error.value.required_gib == 8
        assert error.value.available_gib == 6
        now[0] = hardware(8)
        with mo.request("tts"):
            assert mo._admission._active == {"agentic": 1, "tts": 1}


def test_staged_ram_conflicts_unload_and_reload_fixed_hosts(factory):
    entries = [pipeline("text-fixture", vram=0, ram=5),
               pipeline("voice-fixture", "tts", 0, ram=5)]
    mo = None

    def snapshot():
        loaded = sum(host.loaded_model_id is not None for host in mo._hosts.values())
        return hardware(ram=6 - 5 * loaded)

    mo = factory(pipelines=entries, snapshot=hardware(ram=6), hardware_probe=snapshot,
                 settings=config(resources={"residency": "staged"}))
    assert mo.resolved.effective_residency == "staged"
    mo.ensure_model("agentic")
    mo.ensure_model("tts")
    assert mo.text.loaded_model_id is None
    mo.ensure_model("agentic")
    assert mo.tts.loaded_model_id is None
    assert mo.text.load.call_count == 2


def test_active_text_memory_pressure_is_not_a_fixed_concurrency_rule(factory):
    mo = factory(pipelines=[pipeline("text-fixture", vram=0, ram=5),
                            pipeline("voice-fixture", "tts", 0, ram=5)],
                 snapshot=hardware(ram=6),
                 settings=config(resources={"residency": "staged"}))
    with mo.request("agentic"):
        with pytest.raises(AdmissionError) as error:
            mo.ensure_model("tts")
        assert error.value.code == "INSUFFICIENT_RESOURCES"
        assert error.value.resource == "ram"
        mo.text.unload.assert_not_called()
        mo.tts.load.assert_not_called()


def test_staged_retains_inactive_models_and_allows_overlap_when_live_budget_fits(factory):
    now = [hardware(ram=6)]
    mo = factory(pipelines=[pipeline("text-fixture", vram=0, ram=5),
                            pipeline("voice-fixture", "tts", 0, ram=5)],
                 snapshot=now[0], hardware_probe=lambda: now[0],
                 settings=config(resources={"residency": "staged"}))
    # The startup snapshot cannot support both, but no fixed grouping prevents
    # their retention or overlap once live memory becomes available.
    now[0] = hardware(ram=20)
    mo.ensure_model("agentic")
    mo.ensure_model("tts")
    with mo.request("agentic"), mo.request("tts"):
        assert mo._admission._active == {"agentic": 1, "tts": 1}
    mo.text.load.assert_called_once()
    mo.tts.load.assert_called_once()
    mo.text.unload.assert_not_called()
    mo.tts.unload.assert_not_called()


@pytest.mark.parametrize("resource", ["ram", "vram"])
def test_eviction_rechecks_after_each_unload_and_stops_when_request_fits(factory, resource):
    def snapshot():
        if mo.text.loaded_model_id is None:
            return hardware(20, 20)
        return hardware(0, 20) if resource == "vram" else hardware(20, 0)

    mo = factory(pipelines=[pipeline("text-fixture", vram=2),
                            pipeline("voice-fixture", "tts", 0),
                            pipeline("ears-fixture", "stt", 1 if resource == "vram" else 0)],
                 settings=config(resources={"residency": "staged"}))
    mo.ensure_model("agentic")
    mo.ensure_model("tts")
    mo._admission._snapshot = snapshot
    mo.ensure_model("stt")
    mo.text.unload.assert_called_once()
    mo.tts.unload.assert_not_called()
    assert mo.text.loaded_model_id is None
    assert mo.stt.loaded_model_id == "ears-fixture"


def test_native_memory_load_failure_cleans_up_evicts_and_retries(factory):
    mo = factory(settings=config(resources={"residency": "staged"}))
    mo.ensure_model("agentic")
    attempts = []

    def load(model):
        attempts.append(model.descriptor.id)
        mo.tts.loaded_model_id = model.descriptor.id
        if len(attempts) == 1:
            raise MemoryError("synthetic allocation failure")

    mo.tts.load.side_effect = load
    mo.ensure_model("tts")
    assert attempts == ["voice-fixture", "voice-fixture"]
    mo.tts.unload.assert_called_once()
    mo.text.unload.assert_called_once()
    assert set(mo._admission._leases) == {"tts"}
    assert not mo._admission._active


def test_native_memory_failure_never_evicts_an_active_request(factory):
    mo = factory(settings=config(resources={"residency": "staged"}))
    mo.tts.load.side_effect = MemoryError("synthetic allocation failure")
    with mo.request("agentic"):
        with pytest.raises(MemoryError):
            mo.ensure_model("tts")
        mo.text.unload.assert_not_called()
        assert set(mo._admission._leases) == {"agentic"}
        assert mo._admission._active == {"agentic": 1}
    mo.tts.load.assert_called_once()


def test_non_memory_load_failure_does_not_evict_or_retry(factory):
    mo = factory()
    mo.ensure_model("agentic")
    mo.tts.load.side_effect = ValueError("synthetic invalid model")
    with pytest.raises(ValueError, match="invalid model"):
        mo.ensure_model("tts")
    mo.tts.load.assert_called_once()
    mo.text.unload.assert_not_called()
    assert set(mo._admission._leases) == {"agentic"}


def test_device_unavailable_does_not_evict_resident_models(factory):
    now = [hardware()]
    mo = factory(pipelines=[pipeline("text-fixture", vram=2)],
                 hardware_probe=lambda: now[0])
    mo.ensure_model("agentic")
    now[0] = HardwareSnapshot(available_ram_gib=32)
    with pytest.raises(AdmissionError) as error:
        mo.ensure_model("agentic")
    assert error.value.code == "DEVICE_UNAVAILABLE"
    mo.text.unload.assert_not_called()


def test_stream_close_releases_lane_job_lease_and_closes_native_stream(mo):
    closed = []
    def native(messages, **kwargs):
        try:
            yield "first"
            yield "second"
        finally:
            closed.append(True)

    mo.text.stream_chat.side_effect = native
    stream = mo.stream_chat([])
    assert next(stream) == "first"
    assert mo._admission._active == {"agentic": 1}
    assert any(v["kind"] == "job" for v in mo.storage.snapshot()["leases"].values())
    stream.close()
    assert not mo._admission._active
    assert closed == [True]
    assert not any(v["kind"] == "job" for v in mo.storage.snapshot()["leases"].values())


def test_stop_waits_for_native_request_and_keeps_leases(mo):
    entered, release, finished = threading.Event(), threading.Event(), threading.Event()
    def worker():
        with mo.request("agentic"):
            entered.set()
            release.wait(3)
    thread = threading.Thread(target=worker)
    thread.start()
    assert entered.wait(2)
    stopper = threading.Thread(target=lambda: (mo.stop(), finished.set()))
    stopper.start()
    try:
        assert not finished.wait(0.05)
        assert mo.storage.snapshot()["leases"]
    finally:
        release.set()
        thread.join(3)
        stopper.join(3)
    assert finished.is_set()
    assert not mo.storage.snapshot()["leases"]


@pytest.mark.parametrize("key", ["shippable_only", "visual_config", "text_base_url"])
def test_removed_constructor_escape_hatches_rejected(key):
    with pytest.raises(TypeError):
        ModelOrchestrator(**{key: False})


def test_runtime_dependency_queue_finishes_before_native_load(factory):
    from orchestrator.pipelines import EligibilityEvidence

    runtime_id = "runtime:fixture:v1:cpu"
    entry = pipeline("text-fixture", vram=0)
    evidence = EligibilityEvidence(
        runtime_id, "fixture-v1", "MIT", "https://example.invalid/LICENSE",
        "https://example.invalid/runtime", "2026-10-25", True, True,
    )
    entry = replace(entry, asset_ids=entry.asset_ids + (runtime_id,),
                    eligibility_evidence=entry.eligibility_evidence + (evidence,))
    ready = set()
    seen = []

    def ensure(key, cancel, report):
        seen.append(key)
        ready.add(key)

    mo = factory(pipelines=[entry], runtime_ensure=ensure,
                 runtime_ready=lambda key: key in ready)
    mo.ensure_model("agentic")
    assert seen == [runtime_id]
    mo.text.load.assert_called_once()


def test_dependency_failure_surfaces_structured_error_without_native_load(factory):
    def fail(cancel, report):
        raise RuntimeError("fixture dependency failed")

    mo = factory(pipelines=[pipeline("text-fixture", vram=0)], assets={
        "text-fixture": AssetAdapter("text-fixture", fail, lambda: False)})
    with pytest.raises(AdmissionError) as error:
        mo.chat([])
    assert error.value.code == "PROVISIONING_FAILED"
    assert error.value.resource == "dependency"
    mo.text.load.assert_not_called()


@pytest.mark.parametrize("residency", ["resident", "staged"])
def test_admission_owned_until_generator_close(factory, residency):
    mo = factory(settings=config(resources={"residency": residency}))
    mo.text.stream_chat.return_value = iter(["first", "second"])
    stream = mo.stream_chat([])
    try:
        next(stream)
        assert mo._admission._active == {"agentic": 1}
        # The lane belongs to the generator: another thread cannot enter the role.
        entered = []
        worker = threading.Thread(target=lambda: entered.append(
            mo._admission._lanes["agentic"].acquire(timeout=0.2)))
        worker.start()
        worker.join(2)
        assert entered == [False]
    finally:
        stream.close()
    assert not mo._admission._active


def test_failed_memory_retry_releases_failed_load_lease(factory):
    mo = factory(settings=config(resources={"residency": "staged"}))
    mo.ensure_model("agentic")
    mo.tts.load.side_effect = MemoryError("synthetic allocation failure")
    with pytest.raises(MemoryError):
        mo.ensure_model("tts")
    assert mo.tts.load.call_count == 2
    assert mo.tts.unload.call_count == 2
    assert not mo._admission._leases
    assert not mo._admission._active
    assert not any(lease["kind"] in ("load", "job")
                   for lease in mo.storage.snapshot()["leases"].values())


def test_stop_retains_selection_lease_until_provisioning_worker_exits(factory):
    entered, release, stopped = threading.Event(), threading.Event(), threading.Event()
    def install(cancel, report):
        entered.set()
        release.wait(3)

    mo = factory(pipelines=[pipeline("text-fixture", vram=0)], assets={
        "text-fixture": AssetAdapter("text-fixture", install, lambda: False)})
    mo.start()
    assert entered.wait(2)
    thread = threading.Thread(target=lambda: (mo.stop(), stopped.set()))
    thread.start()
    try:
        assert not stopped.wait(0.05)
        assert any(v["kind"] == "selection"
                   for v in mo.storage.snapshot()["leases"].values())
    finally:
        release.set()
        thread.join(3)
    assert stopped.is_set()
    assert not mo.storage.snapshot()["leases"]


def test_conversation_model_override_rejected_without_mutating_history(mo):
    from orchestrator.conversation import Conversation

    conversation = Conversation(mo, "fixture")
    with pytest.raises(ConfigurationError):
        conversation.say("hello", model_id="other")
    assert conversation.history == []


def test_vad_uses_queue_audited_manifest_not_its_own_download(factory, monkeypatch):
    from orchestrator.pipelines import EligibilityEvidence

    entry = pipeline("ears-fixture", "stt", 0)
    evidence = EligibilityEvidence(
        "silero-vad", "fixture-v1", "MIT", "https://example.invalid/LICENSE",
        "https://example.invalid/vad", "2026-10-25", True, True,
    )
    entry = replace(entry, asset_ids=entry.asset_ids + ("silero-vad",),
                    eligibility_evidence=entry.eligibility_evidence + (evidence,))
    constructor = Mock()
    monkeypatch.setattr("orchestrator.vad.SileroVad", constructor)
    mo = factory(pipelines=[entry])
    assert mo.create_vad() is constructor.return_value
    assert mo.provisioning.status("stt").state == "ready"
    assert mo.provisioning.status("stt").total_assets == 2
    mo.store.ensure.assert_not_called()
    assert any("silero-vad" in lease["asset_ids"]
               for lease in mo.storage.snapshot()["leases"].values())


def test_prefetch_disabled_start_has_no_asset_work(factory):
    called = Mock()
    mo = factory(pipelines=[pipeline("text-fixture", vram=0)],
                 settings=config(provisioning={"startup_prefetch": False}), assets={
                     "text-fixture": AssetAdapter("text-fixture", called, lambda: False)})
    mo.start()
    assert mo.provisioning.status("agentic").state == "queued"
    called.assert_not_called()


def test_ram_pressure_can_evict_idle_compatible_host(factory):
    now = [hardware(ram=10)]
    mo = factory(hardware_probe=lambda: now[0])
    mo.ensure_model("tts")
    now[0] = hardware(ram=0.1)
    def unload():
        mo.tts.loaded_model_id = None
        now[0] = hardware(ram=10)
    mo.tts.unload.side_effect = unload
    mo.ensure_model("agentic")
    assert mo.tts.loaded_model_id is None
    assert mo.text.loaded_model_id == "text-fixture"


def test_speech_can_overlap_text_when_group_allows(mo):
    with mo.request("agentic"):
        with mo.request("tts"):
            with mo.request("stt"):
                assert set(mo._admission._active) == {"agentic", "tts", "stt"}


def test_runtime_publication_is_managed_and_atomic_across_all_archives(tmp_path):
    import zipfile
    from orchestrator.deployment import RuntimeAssets
    from orchestrator.runtimes import RuntimeCatalog, RuntimeDescriptor

    runtime = RuntimeDescriptor("llama.cpp", "fixture-v1", "cpu", "server.exe", (
        "https://example.invalid/server.zip", "https://example.invalid/deps.zip"))
    store = ModelStore(tmp_path / "cache")
    deployment = RuntimeAssets(store, RuntimeCatalog([runtime]))
    key = deployment.identity(runtime)
    def fetch(url, dest, label, progress):
        if "deps" in url:
            raise RuntimeError("dependency failure")
        with zipfile.ZipFile(dest, "w") as archive:
            archive.writestr("server.exe", b"fixture")
    store._fetch_file = Mock(side_effect=fetch)
    try:
        with pytest.raises(RuntimeError, match="dependency failure"):
            deployment.ensure(key, threading.Event(), lambda p: None)
        assert not deployment.ready(key)
        assert not deployment.path(runtime).exists()
        assert not store.storage.snapshot()["installations"]
        assert not list(store.root.glob(".staging-*"))
    finally:
        store.close()

def test_inspection_shows_what_the_models_hold_and_may_use(factory, monkeypatch):
    """The limit is the free memory plus what the models hold, less reserve and margin; a
    model that only begins to load holds nothing yet."""
    from orchestrator import orchestrator as module
    from orchestrator.usage import Usage

    made = factory(pipelines=[pipeline("text-fixture", vram=4), pipeline("ears-fixture", "stt", 0)])
    made._hosts["agentic"].pids, made._hosts["stt"].pids = (7,), ()
    for host in made._hosts.values():
        host.loaded_model_id = "loaded"
    status = {"loaded": ["agentic"], "loading": ["stt"]}
    monkeypatch.setattr(made._admission, "status", lambda: status)
    monkeypatch.setattr(module.usage, "measure", lambda roots: (
        {"agentic": Usage(3.0, 2.0)} if roots["agentic"] == (7,) else {}))
    seen = made.inspection()
    text, ears = seen["models"]
    assert (text["vram_gib"], text["ram_gib"], text["measured"]) == (3.0, 2.0, True)
    assert (ears["loading"], ears["measured"]) == (True, False)
    hardware = made._admission.hardware()
    device, budget = hardware.devices[0], made.resolved.budget
    assert seen["vram"]["limit_gib"] == pytest.approx(min(
        device.total_vram_gib, device.free_vram_gib + 3.0 - budget.safety_margin_gib
        - budget.unconsumed_game_vram_reserve_gib), abs=0.02)
    assert seen["ram"]["limit_gib"] <= seen["ram"]["total_gib"]
