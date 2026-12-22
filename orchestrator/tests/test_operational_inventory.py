"""Operational choices and distribution warnings; never download or run models."""

from dataclasses import replace
import json

import pytest

from orchestrator.catalog import Catalog, Modality
from orchestrator.config import CAPABILITIES
from orchestrator.configuration import ConfigurationFacade
from orchestrator.pipelines import PipelineCatalog
from orchestrator.resolution import HardwareSnapshot, ResolutionError, resolve_configuration
from orchestrator.visual_deployment import VISUAL_PIPELINES
from test_resolution import config, hardware, pipeline


def test_all_prior_text_and_speech_models_are_operational_choices() -> None:
    inventory = Catalog.default()
    catalog = PipelineCatalog.default(inventory)
    for model in inventory:
        if model.modality not in (Modality.TEXT, Modality.TTS, Modality.STT):
            continue
        if model.id == "silero-vad":
            continue
        devices = ("cuda",) if model.modality == Modality.TEXT else ("cpu",)
        for device in devices:
            entry = catalog.get(f"{model.id}:{device}")
            assert entry.eligible and entry.eligibility_reasons == ()
            assert not entry.distribution_eligible
            assert entry.audit_warnings and entry.audit_reasons
            assert not entry.stack_complete
            # llama.cpp text preallocates its device memory; speech is CPU-only.
            assert entry.resident_vram_gib == (entry.peak_vram_gib if device == "cuda"
                                               else None)
            # A VRAM/RAM split holds its RAM share for the whole session.
            assert entry.resident_ram_gib == (entry.peak_ram_gib if model.placement else None)
    assert catalog.get("qwen2.5-3b-instruct-q4km:cuda").eligible
    assert not any(p.capability == "agentic" and "cpu" in p.devices for p in catalog)
    assert catalog.get("sensevoice-small:cpu").eligible


@pytest.mark.parametrize("pipeline_id,role,vram,ram,quality,resident", [
    # Resident workers carry measured residency (L4, 2026-11-29); per-job workers none.
    ("dreamshaper-8:cuda", "image", 3.4, 3, 1.0, (2.2, 1.8)),
    ("triposr:cuda", "image_to_3d", 6, 4, 1.0, (0, None)),
    ("triposg:cuda", "image_to_3d", 9.0, 8.5, 2.0, (4.8, 2.2)),
    ("trellis-image-large:cuda", "image_to_3d", 19, 10, 3.0, (6.3, 2.8)),
    ("unirig-retarget:cuda", "animation", 5.4, 7.0, 1.0, (2.2, 3.9)),
])
def test_visual_contract_visible_without_cached_deployment(
    tmp_path, monkeypatch, pipeline_id, role, vram, ram, quality, resident,
) -> None:
    deployment = tmp_path / "missing" / "visual.json"
    monkeypatch.setenv("ECHOCRADLE_VISUAL_CONFIG", str(deployment))
    assert pipeline_id in VISUAL_PIPELINES[role]
    entry = PipelineCatalog.default().get(pipeline_id)
    assert entry.capability == role
    assert entry.model_ids == ()
    assert entry.asset_ids == (f"visual:{role}",)
    assert entry.adapter == "visual-worker" and entry.adapter_available
    assert entry.adapter_options["deployment_config"] == str(deployment.resolve())
    assert entry.peak_vram_gib == vram and entry.peak_ram_gib == ram
    assert entry.quality == quality
    assert (entry.resident_vram_gib, entry.resident_ram_gib) == resident
    assert not entry.distribution_eligible
    # Reconstruction and animation rows are excluded when their deployment is missing, so an
    # absent backend can never outrank the placeholder box.
    assert entry.eligible is (role == "image")
    if role == "image_to_3d":
        assert any("Cached deployment incomplete" in reason
                   for reason in entry.eligibility_reasons)
    assert not entry.eligibility_evidence
    assert any("missing" in warning for warning in entry.audit_warnings)
    assert any("automatic visual provisioning is unavailable" in warning
               for warning in entry.audit_reasons)
    assert not deployment.parent.exists()


def test_missing_reconstruction_deployment_resolves_to_placeholder(tmp_path, monkeypatch):
    monkeypatch.setenv("ECHOCRADLE_VISUAL_CONFIG", str(tmp_path / "missing.json"))
    result = resolve_configuration(config(), hardware(64, 128), PipelineCatalog.default())
    assert result.selections["image_to_3d"].id == "placeholder-box:cpu"


def test_default_catalog_enables_all_roles_and_resolution_reports_selected_audits() -> None:
    catalog = PipelineCatalog.default()
    result = resolve_configuration(config(), hardware(64, 128), catalog)
    assert set(result.selections) == set(CAPABILITIES)
    for entry in result.selections.values():
        for reason in (*entry.audit_warnings, *entry.audit_reasons):
            assert f"{entry.id}: {reason}" in result.warnings
    assert len(result.warnings) == len(set(result.warnings))
    json.dumps(result.to_dict(), allow_nan=False)


@pytest.mark.parametrize("identifier", [
    "qwen2.5-3b-instruct-q4km:cuda", "sensevoice-small:cpu",
])
def test_facade_can_preview_and_save_local_choices_with_audit_warnings(
    tmp_path, identifier,
) -> None:
    catalog = PipelineCatalog.default()
    entry = catalog.get(identifier)
    catalog = PipelineCatalog(
        [entry], capabilities={role: role == entry.capability for role in CAPABILITIES},
    )
    choices = {entry.capability: identifier}
    draft = config(pipelines=choices)
    from orchestrator.resolution import GPUDevice

    snapshot = HardwareSnapshot(
        devices=(GPUDevice("cuda:0", 16, 16),) if "cuda" in entry.devices else (),
        available_ram_gib=64,
    )
    facade = ConfigurationFacade(catalog)
    preview = facade.preview_configuration(draft, snapshot)
    assert preview.feasible
    assert preview.resolved.selections[entry.capability].id == identifier
    assert preview.resolved.warnings
    path = tmp_path / "policy.json"
    facade.save_configuration(path, draft, snapshot, expected_revision="missing", preview=preview)
    assert facade.load_configuration(path).config.pipelines[entry.capability] == identifier


def test_missing_evidence_and_unknown_residency_warn_without_blocking() -> None:
    entry = replace(pipeline("local"), stack_complete=False, eligibility_evidence=(),
                    resident_vram_gib=None, resident_ram_gib=None,
                    audit_warnings=("Unreviewed local deployment",))
    assert entry.eligible and not entry.distribution_eligible
    result = resolve_configuration(config(), hardware(), PipelineCatalog([entry]))
    # Resolution adds the configured slot count (resources.text_slots) for the host.
    assert result.selections["agentic"] == replace(entry, adapter_options={"slots": 5})
    assert "local: Unreviewed local deployment" in result.warnings
    assert "local: Complete transitive stack has not been audited" in result.warnings
    assert "local: Missing exact EU/commercial/anonymous evidence: local" in result.warnings
    assert any("Unknown resident VRAM" in warning for warning in result.warnings)
    assert result.accounting.scheduled_peak_vram_gib == entry.peak_vram_gib


@pytest.mark.parametrize("changes", [
    {"adapter_available": False}, {"adapter": ""},
    {"peak_vram_gib": None}, {"peak_ram_gib": None},
    {"exclusion_reasons": ("Runtime does not support this model",)},
])
def test_distribution_approval_never_overrides_hard_operational_blockers(changes) -> None:
    entry = replace(pipeline("blocked"), **changes)
    assert not entry.eligible and not entry.distribution_eligible
    with pytest.raises(ResolutionError) as error:
        resolve_configuration(config(pipelines={"agentic": entry.id}), hardware(),
                              PipelineCatalog([entry]))
    assert error.value.code == "INELIGIBLE_PIPELINE"


def test_audit_metadata_is_immutable_serialized_and_revision_significant() -> None:
    source = ["Local use is not distribution approval"]
    entry = replace(pipeline("fixture"), audit_warnings=source)
    source.clear()
    assert entry.audit_warnings == ("Local use is not distribution approval",)
    assert entry.eligible and not entry.distribution_eligible
    assert entry.to_dict()["audit_warnings"] == list(entry.audit_warnings)
    assert entry.to_dict()["audit_reasons"] == list(entry.audit_reasons)
    cleared = replace(entry, audit_warnings=())
    assert cleared.distribution_eligible  # Synthetic evidence only, never real approval.
    assert PipelineCatalog([entry]).revision != PipelineCatalog([cleared]).revision