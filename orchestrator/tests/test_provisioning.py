"""Deterministic offline provisioning, including real background-thread coordination."""

from __future__ import annotations

import threading
from concurrent.futures import CancelledError
from dataclasses import replace
from pathlib import Path

import pytest

from orchestrator.catalog import Catalog, ModelDescriptor, Modality
from orchestrator.pipelines import EligibilityEvidence, PipelineDescriptor
from orchestrator.provisioning import (
    AssetAdapter, AssetProgress, ProvisioningCoordinator, ProvisioningFailed, asset_adapters,
)
from orchestrator.storage import ManagedStorage
from orchestrator.store import ModelStore


def pipeline(capability: str, *assets: str) -> PipelineDescriptor:
    return PipelineDescriptor(
        id=f"{capability}-fixture", capability=capability, model_ids=(), asset_ids=assets,
        peak_vram_gib=0, resident_vram_gib=0, peak_ram_gib=1, quality=1, devices=("cpu",),
        adapter="fixture", stack_complete=True,
        eligibility_evidence=tuple(EligibilityEvidence(
            asset_id=key, revision="fixture-sha", license_expression="MIT",
            license_source="https://example.invalid/LICENSE",
            download_source="https://example.invalid/artifact", checked_at="2026-10-25",
            eu_commercial=True, anonymous_download=True) for key in assets))


class Fixtures:
    def __init__(self) -> None:
        self.ready: set[str] = set()
        self.calls: list[str] = []

    def adapter(self, key: str, dependencies: tuple[str, ...] = (),
                action=None) -> AssetAdapter:
        def ensure(cancel, report) -> None:
            self.calls.append(key)
            if action is not None:
                action(cancel, report)
            report(AssetProgress("downloading", 10, 10))
            report(AssetProgress("installing", 10, 10))
            self.ready.add(key)
        return AssetAdapter(key, ensure, lambda: key in self.ready, dependencies)


def test_demand_only_start_does_not_download_and_deduplicates() -> None:
    fixtures = Fixtures()
    coordinator = ProvisioningCoordinator(
        {"agentic": pipeline("agentic", "model")}, {"model": fixtures.adapter("model")},
        startup_prefetch=False)
    try:
        coordinator.start()
        assert fixtures.calls == []
        assert coordinator.status("agentic").state == "queued"
        future = coordinator.request("agentic")
        assert coordinator.request("agentic") is future
        assert future.result(5).state == "ready"
        assert fixtures.calls == ["model"]
    finally:
        coordinator.stop()


def test_priorities_dependencies_shared_dedup_and_demand_promotion() -> None:
    fixtures = Fixtures()
    entered, release = threading.Event(), threading.Event()

    def block(cancel, report) -> None:
        entered.set()
        assert release.wait(5)

    inventory = {
        "agent": fixtures.adapter("agent", action=block),
        "tts": fixtures.adapter("tts"),
        "shared": fixtures.adapter("shared"),
        "image": fixtures.adapter("image", ("shared",)),
        "mesh": fixtures.adapter("mesh", ("shared",)),
    }
    coordinator = ProvisioningCoordinator({
        "image_to_3d": pipeline("image_to_3d", "mesh", "shared"),
        "image": pipeline("image", "image", "shared"),
        "tts": pipeline("tts", "tts"),
        "agentic": pipeline("agentic", "agent"),
    }, inventory, priority=("agentic", "tts", "image", "image_to_3d"))
    try:
        coordinator.start()
        assert entered.wait(5)
        requested = coordinator.request("image_to_3d")
        release.set()
        assert requested.result(5).state == "ready"
        assert coordinator.request("image").result(5).state == "ready"
        assert coordinator.request("tts").result(5).state == "ready"
        assert fixtures.calls[:3] == ["agent", "shared", "mesh"]
        assert fixtures.calls.count("shared") == 1
    finally:
        release.set()
        coordinator.stop()


def test_progress_is_immutable_and_per_capability() -> None:
    fixtures = Fixtures()
    entered, release = threading.Event(), threading.Event()

    def progress(cancel, report) -> None:
        report(AssetProgress("installing", 5, 20))
        entered.set()
        assert release.wait(5)

    coordinator = ProvisioningCoordinator({"tts": pipeline("tts", "voice")},
                                          {"voice": fixtures.adapter("voice", action=progress)})
    try:
        future = coordinator.request("tts")
        assert entered.wait(5)
        snapshot = coordinator.status("tts")
        assert snapshot.to_dict()["state"] == "installing"
        assert (snapshot.completed_bytes, snapshot.total_bytes) == (5, 20)
        assert snapshot.blocking_asset == "voice"
        release.set()
        assert future.result(5).state == "ready"
        assert snapshot.state == "installing"
    finally:
        release.set()
        coordinator.stop()


def test_failure_propagates_to_dependents_and_explicit_demand_retries() -> None:
    fixtures = Fixtures()
    failures = [True]

    def fail_once(cancel, report) -> None:
        if failures.pop() if failures else False:
            raise OSError("fixture failure")

    coordinator = ProvisioningCoordinator({"stt": pipeline("stt", "model", "runtime")}, {
        "runtime": fixtures.adapter("runtime", action=fail_once),
        "model": fixtures.adapter("model", ("runtime",)),
    }, startup_prefetch=False)
    try:
        with pytest.raises(ProvisioningFailed) as caught:
            coordinator.request("stt").result(5)
        assert caught.value.error.asset_id == "runtime"
        assert coordinator.status("stt").error.retryable
        assert "model" not in fixtures.calls
        assert coordinator.request("stt").result(5).state == "ready"
        assert fixtures.calls == ["runtime", "runtime", "model"]
    finally:
        coordinator.stop()


def test_cancel_one_capability_does_not_cancel_shared_install() -> None:
    fixtures = Fixtures()
    entered, release = threading.Event(), threading.Event()

    def block(cancel, report) -> None:
        entered.set()
        assert release.wait(5)
        assert not cancel.is_set()

    coordinator = ProvisioningCoordinator({
        "tts": pipeline("tts", "shared"), "stt": pipeline("stt", "shared"),
    }, {"shared": fixtures.adapter("shared", action=block)}, startup_prefetch=False)
    try:
        first = coordinator.request("tts")
        assert entered.wait(5)
        second = coordinator.request("stt")
        coordinator.cancel("tts")
        assert first.cancelled()
        release.set()
        assert second.result(5).state == "ready"
        assert coordinator.status("tts").cancelled
        assert fixtures.calls == ["shared"]
    finally:
        release.set()
        coordinator.stop()


def test_stop_cooperatively_cancels_and_releases_selection_lease(tmp_path: Path) -> None:
    entered = threading.Event()

    def ensure(cancel, report) -> None:
        entered.set()
        assert cancel.wait(5)
        raise CancelledError()

    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        coordinator = ProvisioningCoordinator({"tts": pipeline("tts", "a")},
            {"a": AssetAdapter("a", ensure, lambda: False)}, storage=storage,
            startup_prefetch=False)
        future = coordinator.request("tts")
        assert entered.wait(5)
        assert storage.snapshot()["leases"]
        coordinator.stop(timeout=5)
        assert future.cancelled()
        assert not storage.snapshot()["leases"]
        assert not coordinator._thread.is_alive()
        with pytest.raises(RuntimeError, match="stopped"):
            coordinator.request("tts")


def test_cached_assets_verified_without_ensure() -> None:
    fixtures = Fixtures()
    fixtures.ready.add("cached")
    coordinator = ProvisioningCoordinator({"tts": pipeline("tts", "cached")},
                                          {"cached": fixtures.adapter("cached")})
    try:
        assert coordinator.request("tts").result(5).state == "ready"
        assert not fixtures.calls
    finally:
        coordinator.stop()


def test_new_demand_while_cancelled_adapter_unwinds_is_not_lost() -> None:
    entered, cancelled, release = threading.Event(), threading.Event(), threading.Event()
    ready = []
    calls = []

    def ensure(cancel, report) -> None:
        calls.append(1)
        if len(calls) == 1:
            entered.set()
            assert cancel.wait(5)
            cancelled.set()
            assert release.wait(5)
            raise CancelledError()
        ready.append(True)

    coordinator = ProvisioningCoordinator({"tts": pipeline("tts", "a")},
        {"a": AssetAdapter("a", ensure, lambda: bool(ready))}, startup_prefetch=False)
    try:
        first = coordinator.request("tts")
        assert entered.wait(5)
        coordinator.cancel("tts")
        assert cancelled.wait(5)
        second = coordinator.request("tts")
        release.set()
        assert first.cancelled()
        assert second.result(5).state == "ready"
        assert len(calls) == 2
    finally:
        release.set()
        coordinator.stop()


def test_adapter_cannot_claim_ready_without_installation() -> None:
    coordinator = ProvisioningCoordinator({"tts": pipeline("tts", "missing")},
        {"missing": AssetAdapter("missing", lambda cancel, report: None, lambda: False)})
    try:
        with pytest.raises(ProvisioningFailed, match="verified installation"):
            coordinator.request("tts").result(5)
    finally:
        coordinator.stop()


def test_validation_happens_before_any_worker_or_callback() -> None:
    fixtures = Fixtures()
    good = pipeline("tts", "a")
    with pytest.raises(ValueError, match="Ineligible"):
        ProvisioningCoordinator({"tts": replace(good, adapter_available=False)},
                                {"a": fixtures.adapter("a")})
    with pytest.raises(ValueError, match="Missing"):
        ProvisioningCoordinator({"tts": good}, {})
    with pytest.raises(ValueError, match="cycle"):
        ProvisioningCoordinator({"tts": good}, {
            "a": fixtures.adapter("a", ("b",)), "b": fixtures.adapter("b", ("a",)),
        })
    with pytest.raises(ValueError, match="audited"):
        ProvisioningCoordinator({"tts": good}, {
            "a": fixtures.adapter("a", ("hidden",)), "hidden": fixtures.adapter("hidden"),
        })
    assert not fixtures.calls


def test_model_and_runtime_callback_adapters_offline(tmp_path: Path, monkeypatch) -> None:
    model = ModelDescriptor(id="tiny", modality=Modality.TEXT, family="fixture", tier=0,
        quality=1, license="MIT", shippable=True, url="https://example.invalid/tiny",
        size_gb=0.000001, single_file=True)
    with ManagedStorage(tmp_path, min_free_gib=0) as storage:
        store = ModelStore(tmp_path, storage=storage)
        monkeypatch.setattr(store, "_fetch_file", lambda url, dest, label, progress:
                            dest.write_bytes(b"weights"))
        runtime = set()

        def ensure(key, cancel, report) -> None:
            report(AssetProgress("installing"))
            runtime.add(key)

        with pytest.raises(ValueError, match="No provisioning adapter"):
            asset_adapters(store, Catalog([model]), ("runtime:test",))
        inventory = asset_adapters(store, Catalog([model]), ("tiny", "runtime:test"),
            runtime_ensure=ensure, runtime_ready=lambda key: key in runtime,
            dependencies={"tiny": ("runtime:test",)})
        selected = replace(pipeline("agentic", "tiny", "runtime:test"), model_ids=("tiny",))
        coordinator = ProvisioningCoordinator({"agentic": selected}, inventory, storage=storage)
        try:
            assert coordinator.request("agentic").result(5).state == "ready"
            assert runtime == {"runtime:test"}
            assert store.path_for(model).read_bytes() == b"weights"
        finally:
            coordinator.stop()