"""Offline facade contract; synthetic evidence is not production eligibility."""

from dataclasses import replace
import builtins
import json
import os
from pathlib import Path
import subprocess
import sys

import pytest

from orchestrator.config import ConfigurationError, OrchestratorConfig
from orchestrator.configuration import (
    ConfigurationConflict, ConfigurationFacade, _configuration_lock, file_revision,
)
from orchestrator.pipelines import EligibilityEvidence, PipelineCatalog, PipelineDescriptor
from orchestrator.resolution import GPUDevice, HardwareSnapshot


def pipeline(identifier: str = "small", role: str = "agentic", cost: float = 1,
             quality: float = 1) -> PipelineDescriptor:
    return PipelineDescriptor(
        identifier, role, (identifier,), (identifier,), cost, cost, 1, quality,
        devices=("cpu",) if cost == 0 else ("cuda",), adapter="fixture", stack_complete=True,
        eligibility_evidence=(EligibilityEvidence(
            identifier, "fixture-123", "MIT", "https://example.invalid/LICENSE",
            "https://example.invalid/model", "2026-10-25", True, True,
            "Synthetic offline evidence only",
        ),),
    )


@pytest.fixture
def hardware() -> HardwareSnapshot:
    return HardwareSnapshot((GPUDevice("cuda:0", 10, 10),), 32, 2, 123)


@pytest.fixture
def facade(hardware: HardwareSnapshot) -> ConfigurationFacade:
    return ConfigurationFacade(PipelineCatalog([
        pipeline(), pipeline("large", cost=3, quality=2), pipeline("voice", "tts", 0),
    ]), hardware_probe=lambda: hardware)


def test_options_mirror_operational_catalog_and_separate_distribution_audit() -> None:
    facade = ConfigurationFacade()
    options = facade.describe_configuration_options()
    rows = {row["id"]: row for row in options["capabilities"]}
    assert options["defaults"]["resources"]["game_vram_reserve_gib"] == 5
    assert rows["image"]["supported"]
    assert rows["image"]["reasons"] == []
    assert rows["agentic"]["choices"]
    # Visual worker rows depend on this machine's deployment (TRELLIS is never set up).
    visual = {p.id for p in PipelineCatalog.default() if p.adapter == "visual-worker"}
    assert all(p["eligible"] for row in rows.values() for p in row["choices"]
               if p["id"] not in visual)
    assert all(not p["distribution_eligible"] and p["audit_reasons"]
               for row in rows.values() for p in row["choices"])
    assert all(row["special_choices"] == ["auto"] for row in rows.values())
    assert {p["id"] for row in rows.values() for p in row["choices"]} == {
        p.id for p in facade.catalog
    }


def test_hardware_preview_schedules_all_choices_even_when_over_budget() -> None:
    catalog = PipelineCatalog([
        pipeline("agentic-small", cost=2), pipeline("tts-small", "tts", 1),
    ])
    facade = ConfigurationFacade(catalog)
    hardware = HardwareSnapshot(
        devices=(GPUDevice("cuda:0", 4, 3),), available_ram_gib=32,
    )
    draft = OrchestratorConfig().to_dict()
    draft["resources"].update({
        "game_vram_reserve_gib": 2,
        "vram_safety_margin_fraction": 0,
        "game_ram_reserve_gib": 0,
    })
    draft["pipelines"] = {"agentic": "agentic-small"}
    preview = facade.preview_configuration(draft, hardware)
    info = facade.describe_hardware(hardware, draft)
    estimate = info["portfolio_estimate"]
    assert preview.feasible
    assert estimate["resolved"] is True
    assert estimate["scheduled_peak_vram_gib"] == 3
    assert estimate["remaining_vram_gib"] == -2
    assert estimate["pipelines"] == {"agentic": "agentic-small", "tts": "tts-small"}
    assert any("smallest normalized VRAM/RAM overrun" in warning
               for warning in preview.resolved.warnings)


def test_auto_configure_uses_best_effort_when_no_candidate_fits(
    facade: ConfigurationFacade,
) -> None:
    impossible = HardwareSnapshot(
        devices=(GPUDevice("cuda:0", 4, 2),), available_ram_gib=32,
    )
    draft = OrchestratorConfig().to_dict()
    draft["resources"].update({
        "game_vram_reserve_gib": 2,
        "vram_safety_margin_fraction": 0,
        "game_ram_reserve_gib": 0,
    })
    result = facade.auto_configure(draft, impossible)
    assert result.feasible and result.resolved is not None
    assert any("smallest normalized VRAM/RAM overrun" in warning
               for warning in result.resolved.warnings)
    assert any("VRAM peak" in reason or "RAM peak" in reason
               for reasons in result.resolved.excluded_candidates.values()
               for reason in reasons)


def test_load_default_missing_explicit_missing_and_empty(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.delenv("ECHOCRADLE_CONFIG", raising=False)
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    facade = ConfigurationFacade(PipelineCatalog([]))
    loaded = facade.load_configuration()
    assert loaded.revision == "missing"
    assert loaded.config.pipelines == {}
    with pytest.raises(FileNotFoundError):
        facade.load_configuration(tmp_path / "typo.json")
    path = tmp_path / "blank.json"
    for content in ("", "  ", "{}"):
        path.write_text(content)
        assert facade.load_configuration(path).config == OrchestratorConfig()


def test_auto_replaces_pins_with_concrete_selections_and_preserves_settings(
    facade: ConfigurationFacade, hardware: HardwareSnapshot,
) -> None:
    draft = OrchestratorConfig.from_dict({
        "pipelines": {"agentic": "small"},
        "storage": {"min_free_gib": 7}, "provisioning": {"startup_prefetch": False},
    })
    preview = facade.auto_configure(draft, hardware)
    assert preview.feasible and preview.config is not None
    assert dict(preview.config.pipelines) == {"agentic": "small", "tts": "voice"}
    assert preview.config.storage == draft.storage
    assert preview.config.provisioning == draft.provisioning
    assert preview.config.resources == draft.resources
    assert draft.pipelines["agentic"] == "small"


@pytest.mark.parametrize("choices, code", [
    ({"agentic": "unknown"}, "UNKNOWN_PIPELINE"),
    ({"agentic": "voice"}, "WRONG_CAPABILITY"),
    ({"image": "experimental-image"}, "UNSUPPORTED_CAPABILITY"),
])
def test_invalid_drafts_remain_editable(facade: ConfigurationFacade, hardware: HardwareSnapshot,
                                      choices: dict[str, str], code: str) -> None:
    preview = facade.preview_configuration({"pipelines": choices}, hardware)
    assert not preview.feasible
    assert preview.errors[0]["code"] == code
    assert preview.config is not None
    assert dict(preview.config.pipelines) == choices


def test_invalid_resource_is_structured(facade: ConfigurationFacade,
                                       hardware: HardwareSnapshot) -> None:
    preview = facade.preview_configuration({"resources": {"game_vram_reserve_gib": "bad"}},
                                           hardware)
    assert not preview.feasible
    assert preview.errors[0]["code"] == "INVALID_CONFIGURATION"


def test_save_roundtrip_exact_pins_and_auto(facade: ConfigurationFacade,
                                          hardware: HardwareSnapshot, tmp_path: Path) -> None:
    path = tmp_path / "config.json"
    draft = OrchestratorConfig.from_dict({"pipelines": {"agentic": "small"}})
    preview = facade.preview_configuration(draft, hardware)
    saved = facade.save_configuration(path, draft, hardware, expected_revision="missing",
                                      preview=preview)
    assert saved == facade.load_configuration(path)
    assert json.loads(path.read_text())["pipelines"] == {"agentic": "small"}
    assert set(tmp_path.iterdir()) == {path, path.with_name("config.json.write.lock")}
    automatic = facade.auto_configure(draft, hardware)
    assert automatic.feasible and automatic.config is not None
    assert set(automatic.config.pipelines) == {"agentic", "tts"}
    facade.save_configuration(path, automatic.config, hardware, expected_revision=saved.revision,
                              preview=automatic)
    assert json.loads(path.read_text())["pipelines"]["agentic"] == "small"
    assert not path.with_name("orchestrator.resolved.json").exists()


def test_external_conflict_and_stale_input(facade: ConfigurationFacade,
                                         hardware: HardwareSnapshot, tmp_path: Path) -> None:
    path = tmp_path / "config.json"
    path.write_text("{}")
    loaded = facade.load_configuration(path)
    preview = facade.preview_configuration(loaded.config, hardware)
    path.write_text('{"pipelines":{"tts":"voice"}}')
    external = path.read_bytes()
    with pytest.raises(ConfigurationConflict, match="externally"):
        facade.save_configuration(path, loaded.config, hardware,
                                  expected_revision=loaded.revision, preview=preview)
    assert path.read_bytes() == external
    for changed, snapshot in [
        (replace(loaded.config, pipelines={"tts": "voice"}), hardware),
        (loaded.config, replace(hardware, probed_at=999)),
    ]:
        with pytest.raises(ConfigurationConflict, match="preview again"):
            facade.save_configuration(path, changed, snapshot,
                                      expected_revision=file_revision(path), preview=preview)


def test_replace_failure_keeps_file_and_removes_temp(facade: ConfigurationFacade,
                                                  hardware: HardwareSnapshot, tmp_path: Path,
                                                  monkeypatch: pytest.MonkeyPatch) -> None:
    path = tmp_path / "config.json"
    path.write_text("{}")
    loaded = facade.load_configuration(path)
    preview = facade.preview_configuration(loaded.config, hardware)

    def fail(*_: object) -> None:
        raise PermissionError("locked")

    monkeypatch.setattr("orchestrator.configuration.os.replace", fail)
    with pytest.raises(PermissionError):
        facade.save_configuration(path, loaded.config, hardware,
                                  expected_revision=loaded.revision, preview=preview)
    assert path.read_text() == "{}"
    assert set(tmp_path.iterdir()) == {path, path.with_name("config.json.write.lock")}


def test_staged_save_and_individual_overrun_fallback(hardware: HardwareSnapshot,
                                                    tmp_path: Path) -> None:
    facade = ConfigurationFacade(PipelineCatalog([
        pipeline("text", cost=3), pipeline("voice", "tts", 3),
    ]))
    draft = {"resources": {"residency": "staged"}}
    preview = facade.preview_configuration(draft, hardware)
    assert preview.feasible and preview.resolved is not None
    assert preview.resolved.effective_residency == "staged"
    facade.save_configuration(tmp_path / "staged.json", draft, hardware,
                              expected_revision="missing", preview=preview)
    impossible = replace(hardware, devices=(GPUDevice("cuda:0", 2, 2),))
    invalid = facade.preview_configuration({}, impossible)
    assert invalid.feasible and invalid.resolved is not None
    assert any("smallest normalized VRAM/RAM overrun" in warning
               for warning in invalid.resolved.warnings)
    facade.save_configuration(tmp_path / "overrun.json", {}, impossible,
                              expected_revision="missing", preview=invalid)
    assert (tmp_path / "overrun.json").exists()


class FakeCleanup:
    def __init__(self) -> None:
        self.calls: list[object] = []

    def preview_cleanup(self, resolved: object) -> tuple[str, int]:
        self.calls.append(resolved)
        return ("immutable-shared-store-proposal", 123)

    def cleanup_unused_models(self, proposal: object, resolved: object) -> dict[str, int]:
        self.calls.append((proposal, resolved))
        return {"reclaimed_bytes": 123}


def test_cleanup_explicit_seam_confirmation_stale_replay(
    facade: ConfigurationFacade, hardware: HardwareSnapshot,
) -> None:
    backend = FakeCleanup()
    facade = ConfigurationFacade(facade.catalog, cleanup_backend=backend)
    proposal = facade.preview_cleanup({"pipelines": {"agentic": "small"}}, hardware)
    assert dict(proposal.selections)["agentic"] == "small"
    with pytest.raises(ConfigurationError, match="confirmation"):
        facade.cleanup_unused_models(proposal, {}, hardware, confirmed=False)
    with pytest.raises(ConfigurationConflict, match="inputs changed"):
        facade.cleanup_unused_models(proposal, {}, hardware, confirmed=True)
    proposal = facade.preview_cleanup({}, hardware)
    assert dict(proposal.selections)["agentic"] == "large"
    assert facade.cleanup_unused_models(proposal, {}, hardware, confirmed=True) == {
        "reclaimed_bytes": 123,
    }
    with pytest.raises(ConfigurationConflict, match="consumed"):
        facade.cleanup_unused_models(proposal, {}, hardware, confirmed=True)


def test_config_operations_do_not_construct_hosts_or_store(
    facade: ConfigurationFacade, hardware: HardwareSnapshot, tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    original_import = builtins.__import__
    home = tmp_path / "untouched-home"
    monkeypatch.setenv("ECHOCRADLE_HOME", str(home))

    def guarded_import(name: str, *args: object, **kwargs: object) -> object:
        if name.startswith(("orchestrator.hosts", "orchestrator.store",
                            "orchestrator.provisioning")) or name == "orchestrator.orchestrator":
            raise AssertionError("Inference/store import during configuration")
        if name in ("storage", "paths") and kwargs.get("level", args[3] if len(args) > 3 else 0):
            raise AssertionError("Lazy storage import during configuration")
        return original_import(name, *args, **kwargs)

    monkeypatch.setattr(builtins, "__import__", guarded_import)
    assert facade.cleanup_available
    facade.describe_configuration_options()
    assert facade.probe_configuration_hardware() == hardware
    preview = facade.auto_configure({}, hardware)
    facade.save_configuration(tmp_path / "policy.json", preview.config, hardware,
                              expected_revision="missing", preview=preview)
    facade.load_configuration(tmp_path / "policy.json")
    assert not home.exists()


def test_real_cleanup_protects_unsaved_asset_dependency_closure(
    facade: ConfigurationFacade, hardware: HardwareSnapshot, tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    from orchestrator.storage import InstallEstimate, ManagedStorage

    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    root = tmp_path / "models"
    with ManagedStorage(root, min_free_gib=0) as storage:
        for key, dependencies in [("dependency", ()), ("small", ("dependency",)),
                                  ("large", ()), ("voice", ()), ("unused", ())]:
            with storage.installation(key, InstallEstimate(7), dependencies=dependencies) as job:
                payload = job.staging / "payload"
                payload.write_bytes(b"fixture")
                job.publish(payload)
        # The saved config uses large; the unsaved draft protects small instead.
        path = tmp_path / "config.json"
        path.write_text('{"pipelines":{"agentic":"large"}}')
        saved = path.read_bytes()
        draft = {"pipelines": {"agentic": "small"}}
        proposal = facade.preview_cleanup(draft, hardware)
        preview = proposal.storage_proposal
        assert set(preview.protected_ids) == {"small", "voice"}
        assert {item.asset_id for item in preview.candidates} == {"large", "unused"}
        assert preview.reclaimable_bytes == 14
        assert dict(preview.skipped)["dependency"] == "protected"
        # A selection acquired after preview must still be respected at execution.
        with storage.lease(("large",), kind="selection"):
            result = facade.cleanup_unused_models(proposal, draft, hardware, confirmed=True)
        assert result.reclaimed_bytes == 7
        assert {item.asset_id: item.status for item in result.outcomes} == {
            "large": "skipped", "unused": "deleted",
        }
        assert set(storage.snapshot()["assets"]) == {"small", "dependency", "voice", "large"}
        assert path.read_bytes() == saved
        # Each adapter call closes its owner handle, while manifest tokens survive.
        for owner in storage.metadata.glob("owner-*"):
            if owner != storage._owner_path:
                assert not storage._alive(owner.name.removeprefix("owner-"))


@pytest.mark.parametrize("changed", ["draft", "hardware", "catalog"])
def test_real_cleanup_rejects_stale_inputs(
    facade: ConfigurationFacade, hardware: HardwareSnapshot, tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch, changed: str,
) -> None:
    from orchestrator.storage import InstallEstimate, ManagedStorage

    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    with ManagedStorage(tmp_path / "models", min_free_gib=0) as storage:
        with storage.installation("unused", InstallEstimate(7)) as job:
            payload = job.staging / "payload"
            payload.write_bytes(b"fixture")
            target = job.publish(payload)
        draft = {"pipelines": {"agentic": "small"}}
        proposal = facade.preview_cleanup(draft, hardware)
        if changed == "draft":
            draft = {"pipelines": {"agentic": "large"}}
        elif changed == "hardware":
            hardware = replace(hardware, probed_at=999)
        else:
            facade.catalog = PipelineCatalog([pipeline(), pipeline("voice", "tts", 0)])
        with pytest.raises(ConfigurationConflict, match="inputs changed"):
            facade.cleanup_unused_models(proposal, draft, hardware, confirmed=True)
        assert target.read_bytes() == b"fixture"


def test_configuration_lock_crash_release_and_contention(
    facade: ConfigurationFacade, hardware: HardwareSnapshot, tmp_path: Path,
) -> None:
    path = tmp_path / "config.json"
    lock = path.with_name("config.json.write.lock")
    environment = {**os.environ, "PYTHONPATH": str(Path(__file__).resolve().parents[1])}
    code = ("import os, sys; from pathlib import Path; "
            "from orchestrator.configuration import _configuration_lock; "
            "lock = _configuration_lock(Path(sys.argv[1])); lock.__enter__(); os._exit(23)")
    crashed = subprocess.run([sys.executable, "-c", code, str(lock)], env=environment,
                             capture_output=True, timeout=10)
    assert crashed.returncode == 23, crashed.stderr.decode()
    assert lock.exists()
    preview = facade.preview_configuration({}, hardware)
    with _configuration_lock(lock):
        blocked = subprocess.run([sys.executable, "-c", code, str(lock)], env=environment,
                                 capture_output=True, timeout=10)
        assert blocked.returncode != 23
        assert b"Another configuration writer is active" in blocked.stderr
        assert not path.exists()
    saved = facade.save_configuration(path, {}, hardware, expected_revision="missing",
                                      preview=preview)
    assert facade.load_configuration(path) == saved
    assert lock.exists()  # Never unlink a coordination inode, even on success.