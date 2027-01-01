"""Offline full-stack fixtures exercise the real eligibility gate and optimizer."""

from dataclasses import replace
import json
import sys
from types import SimpleNamespace

import pytest

from orchestrator.config import ConfigurationError, OrchestratorConfig
from orchestrator.pipelines import (
    EligibilityEvidence, PipelineCatalog, PipelineDescriptor, SharedResource,
)
from orchestrator.probe import GpuInfo, ProbeReport
from orchestrator.resolution import (
    GPUDevice, HardwareSnapshot, ResolutionError, hardware_from_report, resolve_configuration,
)


def pipeline(identifier: str, role: str = "agentic", vram: float = 1,
             ram: float = 1, quality: float = 1, *,
             shared: tuple[SharedResource, ...] = (),
             resident_ram: float | None = None) -> PipelineDescriptor:
    """Synthetic evidence, deliberately not a claim about any real product stack."""
    assets = (identifier,) + tuple(r.asset_id for r in shared)
    evidence = tuple(EligibilityEvidence(
        asset, "fixture-0123456789", "MIT", "https://example.invalid/fixture/LICENSE",
        "https://example.invalid/fixture/artifact", "2026-10-25", True, True,
        "Synthetic offline test fixture; not production evidence",
    ) for asset in assets)
    return PipelineDescriptor(
        identifier, role, (identifier,), assets, vram, vram, ram, quality,
        devices=("cuda",) if vram else ("cpu",), eligibility_evidence=evidence,
        adapter="fixture", stack_complete=True, shared_resources=shared,
        resident_ram_gib=resident_ram,
    )


def hardware(vram: float = 10, ram: float = 32) -> HardwareSnapshot:
    return HardwareSnapshot((GPUDevice("cuda:0", vram, vram),), ram, 1, 123)


def config(**kwargs) -> OrchestratorConfig:
    return OrchestratorConfig.from_dict({"resources": {
        "game_vram_reserve_gib": 0, "game_ram_reserve_gib": 0,
        "vram_safety_margin_fraction": 0, **kwargs.pop("resources", {}),
    }, **kwargs})


def test_default_budget_and_finite_serializable_diagnostics() -> None:
    result = resolve_configuration(OrchestratorConfig(), hardware(20), PipelineCatalog([
        pipeline("text", vram=7), pipeline("tts", "tts", 0, 0.8),
        pipeline("stt", "stt", 0, 1.4),
    ]))
    assert result.budget.ai_vram_gib == 13
    assert result.budget.safety_margin_gib == 2
    assert result.budget.ai_ram_gib == 28
    assert set(result.selections) == {"agentic", "tts", "stt"}
    assert result.config.pipelines == {}
    assert "Unsupported" in result.reasons["image"][0]
    assert result.accounting.resident_peak_ram_gib == 3.2
    json.dumps(result.to_dict(), allow_nan=False)


def test_joint_selection_is_not_agentic_greedy() -> None:
    catalog = PipelineCatalog([
        pipeline("text-low", vram=2, quality=0),
        pipeline("text-mid", vram=3, quality=0.5),
        pipeline("text-high", vram=7, quality=1),
        pipeline("voice-low", "tts", 2, quality=0),
        pipeline("voice-high", "tts", 4, quality=1),
    ])
    result = resolve_configuration(config(), hardware(7), catalog)
    assert {k: p.id for k, p in result.selections.items()} == {
        "agentic": "text-mid", "tts": "voice-high",
    }
    assert result.accounting.normalized_quality == 0.75


def test_resident_default_and_explicit_staged_quality() -> None:
    catalog = PipelineCatalog([
        pipeline("text-small", vram=2, quality=0), pipeline("text-big", vram=6, quality=1),
        pipeline("voice-small", "tts", 2, quality=0),
        pipeline("voice-big", "tts", 6, quality=1),
    ])
    result = resolve_configuration(config(), hardware(4), catalog)
    assert result.effective_residency == "resident"
    assert result.accounting.resident_peak_vram_gib == 4
    explicit = resolve_configuration(config(resources={"residency": "staged"}),
                                     hardware(6), catalog)
    assert all(p.quality == 1 for p in explicit.selections.values())
    assert explicit.accounting.scheduled_peak_vram_gib == 6


def test_staged_keeps_exact_pins_without_fixed_groups() -> None:
    catalog = PipelineCatalog([
        pipeline("text", vram=6), pipeline("voice", "tts", 4),
        pipeline("text-smaller", vram=1, quality=0),
    ])
    result = resolve_configuration(
        config(pipelines={"agentic": "text"}, resources={"residency": "staged"}),
        hardware(8), catalog,
    )
    assert result.effective_residency == "staged"
    assert result.selections["agentic"].id == "text"
    assert result.accounting.summed_peak_vram_gib == 10
    assert result.accounting.scheduled_peak_vram_gib == 6
    assert result.accounting.on_demand_peaks_gib == {"agentic": (6, 1), "tts": (4, 1)}
    assert "concurrency_groups" not in result.accounting.to_dict()
    resident_overrun = resolve_configuration(
        config(pipelines={"agentic": "text"}, resources={"residency": "resident"}),
        hardware(8), catalog,
    )
    assert resident_overrun.effective_residency == "resident"
    assert any("smallest normalized VRAM/RAM overrun" in warning
               for warning in resident_overrun.warnings)


def test_individually_impossible_task_does_not_disable_itself() -> None:
    result = resolve_configuration(config(), hardware(3), PipelineCatalog([pipeline("text", vram=4)]))
    assert result.selections["agentic"].id == "text"
    assert result.accounting.scheduled_peak_vram_gib == 4
    assert any("smallest normalized VRAM/RAM overrun" in warning for warning in result.warnings)


def test_pins_unknown_wrong_role_and_ineligible() -> None:
    catalog = PipelineCatalog([pipeline("text"), pipeline("voice", "tts", 0)])
    for choices, code in [
        ({"agentic": "missing"}, "UNKNOWN_PIPELINE"),
        ({"agentic": "voice"}, "WRONG_CAPABILITY"),
    ]:
        with pytest.raises(ResolutionError) as error:
            resolve_configuration(config(pipelines=choices), hardware(), catalog)
        assert error.value.code == code
    blocked = replace(pipeline("blocked"), exclusion_reasons=("Unsupported runtime",))
    with pytest.raises(ResolutionError) as error:
        resolve_configuration(config(pipelines={"agentic": "blocked"}), hardware(),
                              PipelineCatalog([blocked]))
    assert error.value.code == "INELIGIBLE_PIPELINE"
    result = resolve_configuration(config(pipelines={"agentic": "text"}), hardware(), catalog)
    assert set(result.selections) == {"agentic", "tts"}


def test_absent_supported_auto_explicit_unsupported_auto_errors() -> None:
    catalog = PipelineCatalog([pipeline("text")])
    assert set(resolve_configuration(config(), hardware(), catalog).selections) == {"agentic"}
    with pytest.raises(ConfigurationError):
        config(pipelines={"image": "auto"})
    with pytest.raises(ResolutionError) as error:
        resolve_configuration(config(pipelines={"image": "invented"}), hardware(), catalog)
    assert error.value.code == "UNSUPPORTED_CAPABILITY"
    with pytest.raises(ResolutionError) as error:
        resolve_configuration(config(), hardware(), PipelineCatalog([], capabilities={"tts": True}))
    assert error.value.code == "NO_ELIGIBLE_PIPELINE"


def test_hard_eligibility_cannot_be_bypassed_and_unknown_peak_is_not_zero() -> None:
    valid = pipeline("valid")
    blocked = replace(pipeline("blocked", quality=10), adapter_available=False)
    unknown = replace(pipeline("unknown", quality=20), peak_ram_gib=None)
    result = resolve_configuration(config(), hardware(), PipelineCatalog([blocked, unknown, valid]))
    assert result.selections["agentic"].id == "valid"
    assert "blocked" in result.excluded_candidates
    assert "Unknown resource cost" in result.excluded_candidates["unknown"]
    assert not replace(valid, adapter_available=False).eligible
    unaudited = replace(valid, eligibility_evidence=(replace(
        valid.eligibility_evidence[0], anonymous_download=False
    ),))
    assert unaudited.eligible
    assert not unaudited.distribution_eligible


def test_multiple_gpus_never_pool_and_best_single_device_selected() -> None:
    snapshot = HardwareSnapshot((GPUDevice("a", 6, 6), GPUDevice("b", 8, 8)), 32)
    result = resolve_configuration(config(), snapshot, PipelineCatalog([
        pipeline("small", vram=6, quality=0), pipeline("large", vram=8, quality=1),
    ]))
    assert result.budget.device_id == "b"
    assert result.selections["agentic"].id == "large"
    too_large = resolve_configuration(
        config(), snapshot, PipelineCatalog([pipeline("too-large", vram=9)]),
    )
    assert too_large.selections["agentic"].id == "too-large"
    with pytest.raises(ResolutionError) as error:
        resolve_configuration(config(resources={"device": "missing"}), snapshot,
                              PipelineCatalog([pipeline("small")]))
    assert error.value.code == "UNKNOWN_DEVICE"
    pinned = resolve_configuration(config(resources={"device": "a"}), snapshot,
                                   PipelineCatalog([pipeline("small")]))
    assert pinned.budget.device_id == "a"


def test_cpu_variants_are_explicit_and_ram_feasible() -> None:
    catalog = PipelineCatalog([pipeline("gpu", vram=4), pipeline("cpu", vram=0, ram=6)])
    result = resolve_configuration(config(), HardwareSnapshot(available_ram_gib=8), catalog)
    assert result.selections["agentic"].id == "cpu"
    assert result.budget.device_id == "cpu"
    too_large_ram = resolve_configuration(config(), HardwareSnapshot(available_ram_gib=5), catalog)
    assert too_large_ram.selections["agentic"].id == "cpu"
    with pytest.raises(ResolutionError):
        resolve_configuration(config(), HardwareSnapshot(available_ram_gib=100),
                              PipelineCatalog([pipeline("gpu", vram=4)]))


def test_both_vram_and_ram_enforced_and_disk_does_not_downgrade() -> None:
    catalog = PipelineCatalog([pipeline("best", vram=1, ram=20, quality=1),
                               pipeline("small", vram=1, ram=2, quality=0)])
    result = resolve_configuration(config(), hardware(100, 10), catalog)
    assert result.selections["agentic"].id == "small"
    result = resolve_configuration(config(), replace(hardware(100, 30), free_disk_gib=0), catalog)
    assert result.selections["agentic"].id == "best"


def test_game_running_attribution_only_subtracts_unconsumed_reserve() -> None:
    snapshot = HardwareSnapshot((GPUDevice("gpu", 20, 16, game_vram_used_gib=4),), 32)
    result = resolve_configuration(OrchestratorConfig(), snapshot,
                                   PipelineCatalog([pipeline("text")]))
    assert result.budget.unconsumed_game_vram_reserve_gib == 1
    assert result.budget.ai_vram_gib == 13
    unknown = replace(snapshot, devices=(replace(snapshot.devices[0], game_vram_used_gib=None),))
    conservative = resolve_configuration(OrchestratorConfig(), unknown,
                                         PipelineCatalog([pipeline("text")]))
    assert conservative.budget.ai_vram_gib == 9


def test_shared_assets_only_dedupe_explicit_shared_memory() -> None:
    shared = (SharedResource("shared-runtime", 2, 1),)
    catalog = PipelineCatalog([pipeline("a", vram=4, ram=3, shared=shared),
                               pipeline("b", "tts", 4, 3, shared=shared)])
    result = resolve_configuration(config(), hardware(6), catalog)
    assert result.effective_residency == "resident"
    assert result.accounting.summed_peak_vram_gib == 8
    assert result.accounting.resident_peak_vram_gib == 6
    assert result.accounting.resident_peak_ram_gib == 5
    assert result.accounting.shared_asset_ids == ("shared-runtime",)
    without_sharing = PipelineCatalog([replace(p, shared_resources=()) for p in catalog])
    result = resolve_configuration(config(), hardware(6), without_sharing)
    assert result.effective_residency == "resident"
    assert result.accounting.scheduled_peak_vram_gib == 8
    assert any("overrun" in warning for warning in result.warnings)


def test_staged_independent_peaks_never_bundle_speech() -> None:
    catalog = PipelineCatalog([pipeline("text", vram=4, ram=4),
                               pipeline("image", "image", 4, 4),
                               pipeline("voice", "tts", 0, 1),
                               pipeline("recognizer", "stt", 0, 1)])
    settings = config(resources={"residency": "staged"})
    result = resolve_configuration(settings, hardware(6, 8), catalog)
    assert result.effective_residency == "staged"
    assert result.accounting.on_demand_peaks_gib == {
        "agentic": (4, 4), "tts": (0, 1), "stt": (0, 1), "image": (4, 4),
    }
    assert result.accounting.scheduled_peak_ram_gib == 4
    low_ram = resolve_configuration(settings, hardware(6, 4), catalog)
    assert low_ram.accounting.on_demand_peaks_gib == result.accounting.on_demand_peaks_gib
    assert result.accounting.to_dict()["on_demand_peaks_gib"]["agentic"] == {
        "vram_gib": 4, "ram_gib": 4,
    }


def test_deterministic_ties_lower_resources_then_id_and_revision_order_independent() -> None:
    entries = [pipeline("z", vram=2), pipeline("b", vram=1), pipeline("a", vram=1)]
    first, second = PipelineCatalog(entries), PipelineCatalog(reversed(entries))
    assert first.revision == second.revision
    assert resolve_configuration(config(), hardware(), first).selections["agentic"].id == "a"
    assert resolve_configuration(config(), hardware(), first).to_dict() == (
        resolve_configuration(config(), hardware(), second).to_dict()
    )


def test_shared_resource_conflicts_rejected() -> None:
    with pytest.raises(ConfigurationError):
        PipelineCatalog([pipeline("a", shared=(SharedResource("x", 1),)),
                         pipeline("b", "tts", shared=(SharedResource("x", 0.5),))])


@pytest.mark.parametrize("resident", [None, 0, 2, 6])
def test_resident_ram_is_optional_serializable_and_does_not_reduce_startup_peak(resident) -> None:
    entry = pipeline("cpu", vram=0, ram=6, resident_ram=resident)
    assert entry.eligible
    assert entry.to_dict()["resident_ram_gib"] == resident
    result = resolve_configuration(config(), hardware(ram=6), PipelineCatalog([entry]))
    assert result.accounting.scheduled_peak_ram_gib == 6
    assert result.to_dict()["selections"]["agentic"]["resident_ram_gib"] == resident
    assert any("Unknown resident RAM" in warning for warning in result.warnings) == (
        resident is None
    )
    over_budget = resolve_configuration(config(), hardware(ram=5), PipelineCatalog([entry]))
    assert over_budget.selections["agentic"].id == "cpu"


@pytest.mark.parametrize("resident", [-1, True, float("nan"), float("inf"), 6.1])
def test_invalid_resident_ram_fails_closed(resident) -> None:
    with pytest.raises(ConfigurationError):
        pipeline("cpu", vram=0, ram=6, resident_ram=resident)


def test_probe_adapter_ignores_total_ram_and_old_pooled_budget() -> None:
    report = ProbeReport(gpus=[GpuInfo("one", 10, 1), GpuInfo("two", 12, 2)],
                         ram_gb=1000, min_free_vram_gb=19, free_disk_gb=4,
                         reserve_gb=100, fragmentation_slack=0.9)
    snapshot = hardware_from_report(report, available_ram_gib=8)
    assert snapshot.available_ram_gib == 8
    assert [d.free_vram_gib for d in snapshot.devices] == [9, 10]
    result = resolve_configuration(config(), snapshot, PipelineCatalog([pipeline("x", vram=10)]))
    assert result.budget.device_id == "cuda:1"
    report.gpus = [GpuInfo("one", 10, 1)]
    report.min_free_vram_gb = 7
    assert hardware_from_report(report, available_ram_gib=8).devices[0].free_vram_gib == 7


@pytest.mark.parametrize("factory", [
    lambda: GPUDevice("x", 2, 3), lambda: GPUDevice("x", float("nan"), 1),
    lambda: GPUDevice("x", None, 1), lambda: GPUDevice("x", 2, None),
    lambda: GPUDevice("x", 2, 1, game_vram_used_gib=2),
    lambda: HardwareSnapshot(available_ram_gib=True),
    lambda: HardwareSnapshot((GPUDevice("x", 2, 1), GPUDevice("x", 2, 1)), 10),
])
def test_invalid_hardware_fails_closed(factory) -> None:
    with pytest.raises(ConfigurationError):
        factory()


def test_all_supported_capabilities_are_resolved_when_unpinned() -> None:
    result = resolve_configuration(config(), hardware(), PipelineCatalog([pipeline("a")]))
    assert set(result.selections) == {"agentic"}


@pytest.mark.skipif(sys.platform != "win32", reason="Windows swap file")
def test_a_managed_swap_file_grows_to_an_eighth_of_the_drive(monkeypatch):
    import winreg
    from orchestrator import resolution

    gib = 1024 ** 3
    files, disk = ["?:\\pagefile.sys"], [160, 6]
    monkeypatch.setattr(winreg, "QueryValueEx", lambda key, name: (files, 7))
    monkeypatch.setattr(resolution.shutil, "disk_usage",
                        lambda path: SimpleNamespace(total=disk[0] * gib, free=disk[1] * gib))
    assert resolution._swap_growth_gib(12) == 6  # Only 6 GiB of disk are free.
    assert resolution._swap_growth_gib(17) == 3
    assert resolution._swap_growth_gib(20) == 0
    files[0] = "C:\\pagefile.sys 1024 4096"  # Set by hand: it keeps its size.
    assert resolution._swap_growth_gib(12) == 0


def test_a_pc_without_enough_memory_for_a_role_leaves_it_out() -> None:
    """Another PC may do that work (multiplayer); full memory now is no reason."""
    catalog = PipelineCatalog([pipeline("text", vram=12), pipeline("picture", "image", vram=4),
                               pipeline("voice", "tts", 0, 0.8)])
    small = replace(hardware(8), total_ram_gib=32)
    result = resolve_configuration(config(), small, catalog)
    assert set(result.selections) == {"image", "tts"}
    assert result.reasons["agentic"] == ("Not possible on this PC",)
    busy = HardwareSnapshot((GPUDevice("cuda:0", 24, 2),), 32, 1, 123)
    assert set(resolve_configuration(config(), busy, catalog).selections) == {
        "agentic", "image", "tts"}
    without_gpu = HardwareSnapshot((), 32, 1, 123)
    assert set(resolve_configuration(config(), without_gpu, catalog).selections) == {"tts"}
