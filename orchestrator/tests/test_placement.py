"""VRAM/RAM placement of the MoE text model: costs, resolution and what Strata is told."""

import json
import subprocess
from dataclasses import replace
from pathlib import Path
from unittest.mock import Mock

import pytest

from orchestrator.catalog import Catalog, Modality, ModelDescriptor
from orchestrator.config import TEXT_SLOTS, ConfigurationError
from orchestrator.hosts.base import HostError
from orchestrator.hosts.text import TextHost
from orchestrator.pipelines import PipelineCatalog
from orchestrator.placement import MIN_EXPERT_CACHE_GIB, TextPlacement
from orchestrator.resolution import (
    PLACEMENT_HEADROOM_GIB, GPUDevice, HardwareSnapshot, resolve_configuration,
)
from orchestrator.store import InstalledModel
from test_resolution import config, hardware, pipeline
from text_models import SMALL, small_catalog

#: Shaped like Qwen4-35B-A3B: 20 GiB of experts, all of them in RAM.
PROFILE = TextPlacement(gpu_base_vram_gib=4.5, expert_gib=20.0, experts=10240,
                        host_ram_gib=2.5)
FULL_VRAM = 24.5
RAM = 22.5


def hybrid(identifier: str = "moe-big", quality: float = 2, profile=PROFILE):
    full = profile.plan(profile.full_vram_gib)
    return replace(pipeline(identifier, vram=full.vram_gib, ram=full.ram_gib, quality=quality),
                   placement=profile, resident_ram_gib=full.ram_gib)


def l4(ram: float = 28.0) -> HardwareSnapshot:
    """The development L4: 22.5 GiB total, 21.6 GiB free at probe time."""
    return HardwareSnapshot((GPUDevice("cuda:0", 22.494140625, 21.6259765625, name="NVIDIA L4"),),
                            ram, 60, 123)


def game_config(residency: str = "staged"):
    return config(resources={"game_vram_reserve_gib": 4.0, "vram_safety_margin_fraction": 0.1,
                             "residency": residency})


def portfolio():
    return [hybrid(), pipeline("dense-8b", vram=7.5, ram=2.0, quality=1),
            pipeline("voice", "tts", 0, 0.8), pipeline("ears", "stt", 0, 1.2)]


# -- the pure split ---------------------------------------------------------


def test_plan_caches_experts_in_the_vram_above_the_base() -> None:
    full = PROFILE.plan(100)
    assert (full.vram_gib, full.ram_gib, full.fits_vram) == (FULL_VRAM, RAM, True)
    assert PROFILE.cached_experts(full) == 10240

    part = PROFILE.plan(9.5)
    assert (part.vram_gib, part.expert_cache_gib, part.fits_vram) == (9.5, 5.0, True)
    assert part.ram_gib == RAM  # Every expert stays in RAM, cached or not.
    assert PROFILE.cached_experts(part) == 2560

    assert PROFILE.plan(4.5 + MIN_EXPERT_CACHE_GIB).fits_vram
    assert not PROFILE.plan(4.9).fits_vram


@pytest.mark.parametrize("change", [
    {"experts": 0}, {"experts": True}, {"expert_gib": [1, 2]},
    {"gpu_base_vram_gib": -1}, {"host_ram_gib": float("nan")},
    {"unknown": 1},
])
def test_invalid_placement_fails_closed(change) -> None:
    data = {**PROFILE.to_dict(), **change}
    with pytest.raises(ConfigurationError):
        TextPlacement.from_dict(data)


# -- catalog and pipelines --------------------------------------------------


def _model(**placement) -> dict:
    data = SMALL["granite-4.2-8b-q4km"].to_dict()
    data.update(id="moe-big", vram_gb=FULL_VRAM, ram_gb=RAM, quality=2.0)
    if placement:
        data["placement"] = placement
    return data


def test_catalog_round_trips_placement_and_rejects_it_off_text() -> None:
    model = ModelDescriptor.from_dict(_model(**PROFILE.to_dict()))
    assert model.placement == PROFILE
    assert ModelDescriptor.from_dict(model.to_dict()) == model
    speech = Catalog.default().get("kokoro-en-v0_19")
    with pytest.raises(ValueError):
        replace(speech, placement=PROFILE)


def test_the_shipped_text_model_has_a_placement() -> None:
    models = [m for m in Catalog.default() if m.modality is Modality.TEXT]
    assert [m.id for m in models] == ["qwen4-35b-a3b-ud-q4kxl"]
    assert models[0].vram_gb == pytest.approx(models[0].placement.full_vram_gib, abs=0.05)


def test_placement_model_gets_one_adaptive_cuda_pipeline_costed_with_every_expert_cached() -> None:
    catalog = Catalog([ModelDescriptor.from_dict(_model(**PROFILE.to_dict()))])
    rows = PipelineCatalog.default(catalog).candidates("agentic")
    assert [row.id for row in rows] == ["moe-big:cuda"]
    row = rows[0]
    assert row.placement == PROFILE
    assert row.peak_vram_gib == pytest.approx(FULL_VRAM)
    assert row.peak_ram_gib == row.resident_ram_gib == pytest.approx(RAM)
    assert "adaptive" in row.workload_limits["placement"]


# -- resolution -------------------------------------------------------------


def test_l4_resolves_a_deterministic_expert_cache() -> None:
    result = resolve_configuration(game_config(), l4(), PipelineCatalog(portfolio()))
    chosen = result.selections["agentic"]
    budget = result.budget.ai_vram_gib
    assert chosen.id == "moe-big"
    assert chosen.adapter_options["vram_budget_gib"] == pytest.approx(
        budget - PLACEMENT_HEADROOM_GIB, abs=1e-6)
    plan = PROFILE.plan(chosen.adapter_options["vram_budget_gib"])
    assert f"{plan.expert_cache_gib:.1f} GiB" in chosen.workload_limits["placement"]
    assert chosen.peak_vram_gib == chosen.resident_vram_gib == pytest.approx(plan.vram_gib)
    assert chosen.peak_vram_gib <= budget - PLACEMENT_HEADROOM_GIB
    assert chosen.peak_ram_gib == chosen.resident_ram_gib == pytest.approx(plan.ram_gib)
    assert result.accounting.scheduled_peak_vram_gib == pytest.approx(plan.vram_gib)
    again = resolve_configuration(game_config(), l4(), PipelineCatalog(portfolio()[::-1]))
    assert again.to_dict()["selections"] == result.to_dict()["selections"]


def test_split_leaves_headroom_for_a_drifting_budget() -> None:
    """The live budget drifts by MiBs after resolution: the split must still load
    after an eviction (exp. 0120 waited an hour for 7 MiB)."""
    result = resolve_configuration(game_config(), l4(), PipelineCatalog(portfolio()))
    chosen = result.selections["agentic"]
    drifted = result.budget.ai_vram_gib - PLACEMENT_HEADROOM_GIB
    assert PLACEMENT_HEADROOM_GIB >= 0.25
    assert chosen.peak_vram_gib <= drifted


def test_large_gpu_caches_every_expert() -> None:
    snapshot = HardwareSnapshot((GPUDevice("cuda:0", 48, 47.5),), 28, 60, 123)
    chosen = resolve_configuration(game_config(), snapshot,
                                   PipelineCatalog(portfolio())).selections["agentic"]
    assert chosen.peak_vram_gib == pytest.approx(FULL_VRAM)
    assert chosen.peak_ram_gib == pytest.approx(RAM)


@pytest.mark.parametrize("snapshot", [
    l4(ram=20),  # The experts do not fit the RAM left beside the game.
    HardwareSnapshot((GPUDevice("cuda:0", 6, 6),), 64, 60, 123),  # Base exceeds VRAM.
], ids=["ram-short", "vram-short"])
def test_split_that_fits_neither_way_is_not_selected(snapshot) -> None:
    entries = [hybrid(), pipeline("dense-small", vram=1, ram=1, quality=1),
               pipeline("voice", "tts", 0, 0.8), pipeline("ears", "stt", 0, 1.2)]
    result = resolve_configuration(game_config(), snapshot, PipelineCatalog(entries))
    assert result.selections["agentic"].id == "dense-small"
    reason = result.excluded_candidates["cuda:0/moe-big"][0]
    assert "exceeds AI budget" in reason


def test_resident_split_gets_only_the_vram_others_leave() -> None:
    entries = [hybrid(), pipeline("gpu-voice", "tts", 3, 0.5)]
    resident = resolve_configuration(config(), hardware(20, 64), PipelineCatalog(entries))
    chosen = resident.selections["agentic"]
    assert chosen.adapter_options["vram_budget_gib"] == pytest.approx(17 - PLACEMENT_HEADROOM_GIB)
    assert resident.accounting.resident_peak_vram_gib <= 20
    staged = resolve_configuration(config(resources={"residency": "staged"}), hardware(20, 64),
                                   PipelineCatalog(entries)).selections["agentic"]
    assert staged.adapter_options["vram_budget_gib"] == pytest.approx(20 - PLACEMENT_HEADROOM_GIB)


# -- TextHost launch --------------------------------------------------------


@pytest.fixture
def launch(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    """Load Qwen4 with a recorded fake process; returns (host, spawn, config reader)."""
    runtime, files = tmp_path / "runtime", tmp_path / "model"
    for path in ("engine/strata.exe", "control/serve/server.py"):
        (runtime / path).parent.mkdir(parents=True, exist_ok=True)
        (runtime / path).touch()
    (files / "strata-pack").mkdir(parents=True)
    (files / "strata-pack/native_experts.txt").touch()  # Already prepared.
    monkeypatch.setattr(InstalledModel, "role_file",
                        lambda self, role: files / f"{role.value}.gguf")
    for role in ("model", "part", "mmproj"):
        (files / f"{role}.gguf").touch()
    spawn = Mock()
    monkeypatch.setattr("orchestrator.hosts.text.subprocess.Popen", spawn)

    def run(**options):
        host = TextHost(binary_dir=runtime, context=32768, max_context=65536, **options)
        monkeypatch.setattr(host, "_wait_for_health", Mock())
        host.load(InstalledModel(Catalog.default().get("qwen4-35b-a3b-ud-q4kxl"), files))
        return host

    run.spawn, run.files = spawn, files
    run.config = lambda: json.loads((files / "strata-pack/server.json").read_text("utf-8"))
    return run


def _flag(config: dict, name: str) -> str:
    return config["args"][config["args"].index(name) + 1]


def test_strata_gets_the_resolved_expert_cache(launch) -> None:
    host = launch(placement=PROFILE, vram_budget_gib=9.5, main_gpu=1)
    config = launch.config()
    assert (_flag(config, "--expert-cache"), _flag(config, "--max-context")) == ("2560", "32768")
    assert config["gpu"] == 1 and config["vision"]["gpu"] is False
    assert config["parallel"] == TEXT_SLOTS == 2
    assert _flag(config, "--ple-gguf").endswith("part.gguf")
    command = launch.spawn.call_args.args[0]
    assert command[command.index("--host") + 1] == "127.0.0.1" and "--offline" in command
    host.ensure_context(40000)  # The same budget holds a larger window and a smaller cache.
    assert _flag(launch.config(), "--max-context") == "65536"
    assert launch.spawn.call_count == 2


@pytest.mark.parametrize("budget", [None, 4.0])
def test_a_budget_that_does_not_fit_starts_nothing(launch, budget) -> None:
    with pytest.raises(HostError):
        launch(placement=PROFILE, vram_budget_gib=budget)
    launch.spawn.assert_not_called()


@pytest.mark.parametrize("role", ["model", "part", "mmproj"])
def test_a_missing_model_file_fails_the_load(launch, role) -> None:
    (launch.files / f"{role}.gguf").unlink()
    with pytest.raises(HostError, match="not found"):
        launch(placement=PROFILE, vram_budget_gib=9.5)
    launch.spawn.assert_not_called()


def test_a_failed_preparation_reports_its_output(launch, monkeypatch) -> None:
    (launch.files / "strata-pack/native_experts.txt").unlink()
    monkeypatch.setattr("orchestrator.hosts.text.subprocess.run", Mock(
        return_value=Mock(returncode=1, stdout="", stderr="disk full")))
    with pytest.raises(HostError, match="disk full"):
        launch(placement=PROFILE, vram_budget_gib=9.5)


def test_server_log_is_opt_in(launch, tmp_path, monkeypatch) -> None:
    launch(placement=PROFILE, vram_budget_gib=9.5)
    assert launch.spawn.call_args.kwargs["stdout"] is subprocess.DEVNULL
    monkeypatch.setenv("ECHOCRADLE_TEXT_DEBUG_DIR", str(tmp_path / "debug"))
    launch(placement=PROFILE, vram_budget_gib=9.5)
    assert launch.spawn.call_args.kwargs["stdout"].closed  # The parent's handle is released.
    assert (tmp_path / "debug/strata-server.log").is_file()


def test_orchestrator_hands_the_resolved_budget_to_the_text_host(tmp_path,
                                                                 monkeypatch) -> None:
    import orchestrator.orchestrator as module
    from orchestrator.store import ModelStore
    from orchestrator.storage import ManagedStorage

    text = Mock(return_value=Mock(loaded_model_id=None))
    monkeypatch.setattr(module, "TextHost", text)
    monkeypatch.setattr(module, "TtsHost", Mock())
    monkeypatch.setattr(module, "SttHost", Mock())
    source = small_catalog()
    entries = [hybrid(), pipeline("voice", "tts", 0), pipeline("ears", "stt", 0)]
    models = [replace(source.get(template), id=identifier) for identifier, template in (
        ("moe-big", "granite-4.2-8b-q4km"), ("voice", "kokoro-en-v0_19"),
        ("ears", "sensevoice-small"))]
    store = ModelStore(tmp_path / "cache", storage=ManagedStorage(tmp_path / "cache",
                                                                  min_free_gib=0))
    instance = module.ModelOrchestrator(
        config=config(storage={"min_free_gib": 0}), catalog=Catalog(models), store=store,
        report=hardware(16, 64), pipeline_catalog=PipelineCatalog(entries),
        resolved_path=tmp_path / "resolved.json",
    )
    try:
        kwargs = text.call_args.kwargs
        assert kwargs["placement"] == PROFILE
        assert kwargs["vram_budget_gib"] == pytest.approx(16 - PLACEMENT_HEADROOM_GIB)
        assert kwargs["main_gpu"] == 0
    finally:
        instance.stop()
        store.close()


def test_larger_context_keeps_the_budget_and_shrinks_the_cache() -> None:
    profile = replace(PROFILE, kv_gib_per_1k_tokens=0.25)
    default, grown = profile.plan(10.0), profile.plan(10.0, extra_context_tokens=8192)
    assert default.vram_gib == grown.vram_gib == 10.0
    assert grown.expert_cache_gib == default.expert_cache_gib - 2.0
    assert TextPlacement.from_dict(profile.to_dict()) == profile
