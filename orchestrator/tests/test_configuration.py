"""Configuration and catalog contracts; no inference, network or model assets."""

from dataclasses import FrozenInstanceError
import json

import pytest

from orchestrator.config import (
    CAPABILITIES, ConfigurationError, OrchestratorConfig, ProvisioningConfig,
    ResourceConfig, StorageConfig, config_path, load_configuration,
)
from orchestrator.pipelines import EligibilityEvidence, PipelineCatalog, PipelineDescriptor


def test_defaults_roundtrip_and_deep_immutability() -> None:
    config = OrchestratorConfig.from_dict({})
    assert config.resources.game_vram_reserve_gib == 5
    assert config.resources.vram_safety_margin_fraction == 0.1
    assert config.resources.game_ram_reserve_gib == 4
    assert config.resources.residency == "resident"
    assert config.storage.min_free_gib == 2
    assert config.storage.evict_unselected
    assert config.provisioning.startup_prefetch
    assert config.provisioning.preload
    assert config.provisioning.priority == (
        "stt", "tts", "agentic", "image", "object_3d", "image_to_3d", "animation"
    )
    assert config.pipelines == {}
    assert OrchestratorConfig.from_dict(config.to_dict()) == config
    with pytest.raises(FrozenInstanceError):
        config.schema_version = 2
    with pytest.raises(TypeError):
        config.pipelines["tts"] = "granite-tts"
    source = {"tts": "granite-tts"}
    copied = OrchestratorConfig(pipelines=source)
    source["tts"] = "another-tts"
    assert copied.pipelines["tts"] == "granite-tts"


@pytest.mark.parametrize("data", [
    None, [], "{}", {"surprise": True}, {"schema_version": True}, {"schema_version": 2},
    {"schema_version": 1.0}, {"resources": None}, {"resources": {"reserve": 3}},
    {"resources": {"game_vram_reserve_gib": -1}},
    {"resources": {"game_vram_reserve_gib": True}},
    {"resources": {"game_vram_reserve_gib": "5"}},
    {"resources": {"game_vram_reserve_gib": 10 ** 1000}},
    {"resources": {"vram_safety_margin_fraction": 1}},
    {"resources": {"residency": "sometimes"}}, {"resources": {"residency": "auto"}},
    {"resources": {"device": 0}},
    {"resources": {"device": " "}}, {"pipelines": {"text": "auto"}},
    {"pipelines": {"agentic": "auto"}},
    {"pipelines": {"tts": None}}, {"pipelines": {"tts": "../model"}},
    {"pipelines": {"tts": "auto"}},
    {"pipelines": {"tts": True}}, {"provisioning": {"startup_prefetch": 1}},
    {"provisioning": {"priority": "tts"}},
    {"provisioning": {"priority": ["tts", "tts"]}},
    {"provisioning": {"priority": ["unknown"]}},
    {"storage": {"min_free_gib": -1}}, {"storage": {"evict_unselected": "yes"}},
])
def test_strict_validation(data) -> None:
    with pytest.raises(ConfigurationError):
        OrchestratorConfig.from_dict(data)


@pytest.mark.parametrize("value", [float("nan"), float("inf"), -float("inf")])
@pytest.mark.parametrize("section,name", [
    ("resources", "game_vram_reserve_gib"),
    ("resources", "game_ram_reserve_gib"),
    ("resources", "vram_safety_margin_fraction"), ("storage", "min_free_gib"),
])
def test_nonfinite_values(section, name, value) -> None:
    with pytest.raises(ConfigurationError):
        OrchestratorConfig.from_dict({section: {name: value}})


def test_priority_partial_append_and_nested_constructor_validation() -> None:
    assert ProvisioningConfig(priority=("stt",)).priority == (
        "stt", "agentic", "tts", "image", "object_3d", "image_to_3d", "animation"
    )
    with pytest.raises(ConfigurationError):
        OrchestratorConfig(resources={})
    with pytest.raises(ConfigurationError):
        ResourceConfig(game_ram_reserve_gib=False)
    with pytest.raises(ConfigurationError):
        StorageConfig(evict_unselected=1)


def test_path_precedence_and_missing_semantics(tmp_path, monkeypatch) -> None:
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path / "home"))
    monkeypatch.delenv("ECHOCRADLE_CONFIG", raising=False)
    assert config_path() == tmp_path / "home" / "orchestrator.json"
    assert load_configuration() == OrchestratorConfig()
    assert not (tmp_path / "home").exists()
    missing = tmp_path / "typo.json"
    with pytest.raises(FileNotFoundError):
        load_configuration(missing)
    monkeypatch.setenv("ECHOCRADLE_CONFIG", str(missing))
    with pytest.raises(FileNotFoundError):
        load_configuration()
    explicit = tmp_path / "explicit.json"
    explicit.write_text('{"pipelines":{"tts":"granite-tts"}}')
    assert config_path(explicit) == explicit
    assert load_configuration(explicit).pipelines == {"tts": "granite-tts"}
    assert config_path() == missing


@pytest.mark.parametrize("content", ["", "  \n\t ", "{}", "\ufeff{}"])
def test_empty_files_are_defaults(tmp_path, content) -> None:
    target = tmp_path / "configuration.json"
    target.write_text(content, encoding="utf-8")
    assert load_configuration(target) == OrchestratorConfig()


@pytest.mark.parametrize("content", [
    "{", "[]", "null", '{"schema_version":1,"schema_version":1}',
    '{"resources":{"device":"auto","device":"auto"}}',
    '{"storage":{"min_free_gib":NaN}}', '{"storage":{"min_free_gib":Infinity}}',
    '{"storage":{"min_free_gib":1e999}}',
])
def test_bad_json_fails_before_resolution(tmp_path, content) -> None:
    target = tmp_path / "configuration.json"
    target.write_text(content)
    with pytest.raises(ConfigurationError):
        load_configuration(target)


def test_catalog_inventory_restores_operations_without_distribution_approval() -> None:
    catalog = PipelineCatalog.default()
    assert catalog.capabilities == dict.fromkeys(CAPABILITIES, True)
    assert catalog.candidates("agentic")
    assert catalog.candidates("image")
    # Visual worker rows depend on this machine's deployment (TRELLIS is never set up).
    assert all(p.eligible for p in catalog if p.adapter != "visual-worker")
    assert not any(p.distribution_eligible for p in catalog)
    gpu = catalog.get("granite-4.2-8b-q4km:cuda")
    assert gpu.devices == ("cuda",)
    assert gpu.peak_vram_gib > 0
    assert gpu.adapter_options["n_gpu_layers"] == 99
    assert not any(p.capability == "agentic" and "cpu" in p.devices for p in catalog)
    assert "silero-vad" in catalog.get("whisper-base-en:cpu").asset_ids
    assert gpu.eligibility_reasons == ()
    assert any("evidence" in reason for reason in gpu.audit_reasons)
    assert catalog.revision == PipelineCatalog.default().revision
    json.dumps([p.to_dict() for p in catalog], allow_nan=False)


def test_evidence_requires_source_and_exact_revision() -> None:
    evidence = EligibilityEvidence(
        "fixture", "main", "MIT", "https://example.invalid/LICENSE",
        "https://example.invalid/model", "2026-10-25", True, True,
    )
    assert not evidence.verified
    assert not EligibilityEvidence(
        "fixture", "0123", "MIT", "", "", "2026-10-25", True, True,
    ).verified


@pytest.mark.parametrize("overrides", [
    {"peak_vram_gib": -1}, {"peak_ram_gib": float("nan")}, {"quality": True},
    {"resident_vram_gib": 2}, {"devices": ("cpu",)}, {"devices": ("magic",)},
    {"stack_complete": "yes"}, {"workload_limits": {"context": float("inf")}},
    {"workload_limits": {"context": {"nested": 1}}}, {"asset_ids": ("x", "x")},
    {"audit_warnings": "not a tuple"}, {"audit_warnings": ("same", "same")},
    {"audit_warnings": ("",)},
])
def test_invalid_pipeline_estimates_are_rejected(overrides) -> None:
    values = dict(id="x", capability="agentic", model_ids=("x",), asset_ids=("x",),
                  peak_vram_gib=1, resident_vram_gib=1, peak_ram_gib=1, quality=1)
    with pytest.raises(ConfigurationError):
        PipelineDescriptor(**(values | overrides))