"""VRAM/RAM placement for MoE text models: costs, resolution and llama-server flags."""

from dataclasses import replace
from pathlib import Path
from unittest.mock import Mock

import pytest

from orchestrator.catalog import Catalog, ModelDescriptor
from orchestrator.config import ConfigurationError
from orchestrator.hosts.base import HostError
from orchestrator.hosts.text import TextHost
from orchestrator.pipelines import PipelineCatalog
from orchestrator.placement import HostTensor, TextPlacement
from orchestrator.resolution import (
    PLACEMENT_HEADROOM_GIB, GPUDevice, HardwareSnapshot, resolve_configuration,
)
from orchestrator.store import InstalledModel
from test_resolution import config, hardware, pipeline

#: Shaped like the Qwen4-35B-A3B estimate: 40 MoE layers, an engram table in RAM.
PROFILE = TextPlacement(
    gpu_base_vram_gib=4.5, moe_layers=40, expert_gib_per_layer=0.52, host_ram_gib=1.5,
    host_tensors=(HostTensor("per_layer_token_embd", 10.71, 1.0),),
)
FULL_VRAM = 4.5 + 40 * 0.52
FULL_RAM = 1.5 + 1.0


def hybrid(identifier: str = "moe-big", quality: float = 2, profile=PROFILE):
    full = profile.plan(profile.full_vram_gib)
    return replace(pipeline(identifier, vram=full.vram_gib, ram=full.ram_gib, quality=quality),
                   placement=profile, resident_ram_gib=full.ram_gib,
                   adapter_options={"n_gpu_layers": 99})


def l4(ram: float = 25.0) -> HardwareSnapshot:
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


def test_plan_moves_fewest_expert_layers_and_charges_them_to_ram() -> None:
    full = PROFILE.plan(100)
    assert (full.cpu_moe_layers, full.fits_vram) == (0, True)
    assert full.vram_gib == pytest.approx(FULL_VRAM)
    assert full.ram_gib == pytest.approx(FULL_RAM)  # Engram charged its working set only.

    split = PROFILE.plan(15.0)
    assert split.cpu_moe_layers == 20  # 4.5 + 20 * 0.52 = 14.9 <= 15 < 4.5 + 21 * 0.52.
    assert split.vram_gib == pytest.approx(14.9)
    assert split.ram_gib == pytest.approx(FULL_RAM + 20 * 0.52)
    assert split.fits_vram

    too_small = PROFILE.plan(4.0)
    assert (too_small.cpu_moe_layers, too_small.fits_vram) == (40, False)
    assert too_small.vram_gib == 4.5


def test_plan_is_monotone_and_respects_per_layer_sizes() -> None:
    layers = [cpu for cpu in (PROFILE.plan(budget / 4).cpu_moe_layers for budget in range(120))]
    assert layers == sorted(layers, reverse=True)
    # --n-cpu-moe moves layers from layer 0: a heavy first layer frees more VRAM.
    uneven = TextPlacement(gpu_base_vram_gib=1, moe_layers=3, expert_gib_per_layer=[2, 1, 1],
                           host_ram_gib=0.5)
    assert uneven.full_vram_gib == 5
    plan = uneven.plan(3)
    assert (plan.cpu_moe_layers, plan.vram_gib, plan.ram_gib) == (1, 3, 2.5)


def test_server_args_full_gpu_and_hybrid() -> None:
    dense_moe = TextPlacement(gpu_base_vram_gib=2, moe_layers=4, expert_gib_per_layer=1,
                              host_ram_gib=0.5)
    assert dense_moe.plan(10).server_args() == ["--fit", "off", "--load-mode", "none"]
    assert dense_moe.plan(4).server_args() == ["--fit", "off", "--n-cpu-moe", "2"]
    # Host-only tensors keep mmap (lazy row reads) even when every expert fits.
    assert PROFILE.plan(100).server_args() == [
        "--fit", "off", "--override-tensor", "per_layer_token_embd=CPU"]
    assert PROFILE.plan(15).server_args() == [
        "--fit", "off", "--n-cpu-moe", "20", "--override-tensor", "per_layer_token_embd=CPU"]


@pytest.mark.parametrize("change", [
    {"moe_layers": 0}, {"moe_layers": True}, {"expert_gib_per_layer": [1, 2]},
    {"gpu_base_vram_gib": -1}, {"host_ram_gib": float("nan")},
    {"host_tensors": [{"pattern": "a,b", "size_gib": 1, "ram_gib": 1}]},
    {"host_tensors": [{"pattern": "a=CPU", "size_gib": 1, "ram_gib": 1}]},
    {"host_tensors": [{"pattern": "a", "size_gib": 1, "ram_gib": 2}]},
    {"host_tensors": [{"pattern": "a", "size_gib": 1}]},
    {"unknown": 1},
])
def test_invalid_placement_fails_closed(change) -> None:
    data = {**PROFILE.to_dict(), **change}
    with pytest.raises(ConfigurationError):
        TextPlacement.from_dict(data)


# -- catalog and pipelines --------------------------------------------------


def _model(**placement) -> dict:
    data = Catalog.default().get("granite-4.2-8b-q4km").to_dict()
    data.update(id="moe-big", vram_gb=FULL_VRAM, ram_gb=FULL_RAM, quality=2.0)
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


def test_existing_models_keep_full_gpu_pipelines() -> None:
    catalog = Catalog.default()
    assert {m.id for m in catalog if m.placement is not None} == {"qwen4-35b-a3b-ud-q4kxl"}
    for row in PipelineCatalog.default(catalog).candidates("agentic"):
        model = catalog.get(row.model_ids[0])
        if model.placement is not None:
            continue
        assert row.placement is None and "placement" not in row.to_dict()
        assert row.peak_vram_gib == row.resident_vram_gib == model.vram_gb
        assert row.peak_ram_gib == min(model.ram_gb, 2.0) and row.resident_ram_gib is None
        assert dict(row.adapter_options) == {"n_gpu_layers": 99}


def test_placement_model_gets_one_adaptive_cuda_pipeline_with_full_gpu_costs() -> None:
    catalog = Catalog([ModelDescriptor.from_dict(_model(**PROFILE.to_dict()))])
    rows = PipelineCatalog.default(catalog).candidates("agentic")
    assert [row.id for row in rows] == ["moe-big:cuda"]
    row = rows[0]
    assert row.placement == PROFILE
    assert row.peak_vram_gib == pytest.approx(FULL_VRAM)
    assert row.peak_ram_gib == row.resident_ram_gib == pytest.approx(FULL_RAM)
    assert "adaptive" in row.workload_limits["placement"]


# -- resolution -------------------------------------------------------------


def test_l4_resolves_a_deterministic_hybrid_split() -> None:
    result = resolve_configuration(game_config(), l4(), PipelineCatalog(portfolio()))
    chosen = result.selections["agentic"]
    budget = result.budget.ai_vram_gib
    assert chosen.id == "moe-big"
    assert chosen.adapter_options["vram_budget_gib"] == pytest.approx(
        budget - PLACEMENT_HEADROOM_GIB, abs=1e-6)
    plan = PROFILE.plan(chosen.adapter_options["vram_budget_gib"])
    assert plan.cpu_moe_layers == 21 and "21/40" in chosen.workload_limits["placement"]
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


def test_large_gpu_keeps_the_whole_model_on_the_gpu() -> None:
    snapshot = HardwareSnapshot((GPUDevice("cuda:0", 48, 47.5),), 25, 60, 123)
    chosen = resolve_configuration(game_config(), snapshot,
                                   PipelineCatalog(portfolio())).selections["agentic"]
    plan = PROFILE.plan(chosen.adapter_options["vram_budget_gib"])
    assert plan.cpu_moe_layers == 0
    assert chosen.peak_vram_gib == pytest.approx(FULL_VRAM)
    assert chosen.peak_ram_gib == pytest.approx(FULL_RAM)
    assert chosen.workload_limits["placement"].startswith("experts on GPU")


@pytest.mark.parametrize("snapshot", [
    l4(ram=10.5),  # The split's experts do not fit the RAM left beside the game.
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
    assert PROFILE.plan(20 - PLACEMENT_HEADROOM_GIB).cpu_moe_layers < PROFILE.plan(
        17 - PLACEMENT_HEADROOM_GIB).cpu_moe_layers


# -- TextHost launch --------------------------------------------------------


def _launch(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, **kwargs) -> list[str]:
    host = TextHost(binary_dir=tmp_path, startup_timeout_s=0, main_gpu=0, **kwargs)
    monkeypatch.setattr(host, "_ensure_binary", Mock(return_value=tmp_path / "llama-server.exe"))
    monkeypatch.setattr(host, "_wait_for_health", Mock())
    spawn = Mock()
    monkeypatch.setattr("orchestrator.hosts.text.subprocess.Popen", spawn)
    gguf = tmp_path / "model.gguf"
    gguf.touch()
    host.load(InstalledModel(Catalog.default().get("granite-4.2-8b-q4km"), gguf))
    return spawn.call_args.args[0]


def test_text_host_launches_the_resolved_split(tmp_path, monkeypatch) -> None:
    cmd = _launch(tmp_path, monkeypatch, placement=PROFILE, vram_budget_gib=15.0)
    assert cmd[cmd.index("--n-cpu-moe") + 1] == "20"
    assert cmd[cmd.index("--override-tensor") + 1] == "per_layer_token_embd=CPU"
    assert cmd[cmd.index("--fit") + 1] == "off"
    assert "--load-mode" not in cmd and cmd[cmd.index("-ngl") + 1] == "99"
    assert cmd[cmd.index("--main-gpu") + 1] == "0"


def test_text_host_without_placement_is_unchanged(tmp_path, monkeypatch) -> None:
    cmd = _launch(tmp_path, monkeypatch)
    assert cmd[cmd.index("--load-mode") + 1] == "none"
    assert not {"--fit", "--n-cpu-moe", "--override-tensor"} & set(cmd)


@pytest.mark.parametrize("budget", [None, 4.0])
def test_text_host_refuses_a_split_without_a_fitting_budget(tmp_path, monkeypatch,
                                                            budget) -> None:
    with pytest.raises(HostError):
        _launch(tmp_path, monkeypatch, placement=PROFILE, vram_budget_gib=budget)


def test_orchestrator_hands_the_resolved_budget_to_the_text_host(tmp_path,
                                                                 monkeypatch) -> None:
    import orchestrator.orchestrator as module
    from orchestrator.store import ModelStore
    from orchestrator.storage import ManagedStorage

    text = Mock(return_value=Mock(loaded_model_id=None))
    monkeypatch.setattr(module, "TextHost", text)
    monkeypatch.setattr(module, "TtsHost", Mock())
    monkeypatch.setattr(module, "SttHost", Mock())
    source = Catalog.default()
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
        assert kwargs["placement"] == replace(PROFILE, slots=5)
        assert kwargs["slots"] == 5
        assert kwargs["vram_budget_gib"] == pytest.approx(16 - PLACEMENT_HEADROOM_GIB)
        assert kwargs["main_gpu"] == 0
    finally:
        instance.stop()
        store.close()


def test_larger_context_keeps_the_budget_and_moves_more_experts_to_ram() -> None:
    profile = TextPlacement(gpu_base_vram_gib=4.0, moe_layers=10, expert_gib_per_layer=1.0,
                            host_ram_gib=1.0, kv_gib_per_1k_tokens=0.25)
    default = profile.plan(10.0)
    grown = profile.plan(10.0, extra_context_tokens=8192)
    assert default.cpu_moe_layers == 4 and default.vram_gib == 10.0
    assert grown.cpu_moe_layers == 6 and grown.vram_gib == 10.0
    assert grown.ram_gib == default.ram_gib + 2.0
    assert TextPlacement.from_dict(profile.to_dict()) == profile


def test_split_launch_trims_the_server_working_set(monkeypatch) -> None:
    from orchestrator.hosts import text as text_module

    trimmed = []
    monkeypatch.setattr(text_module, "_trim_working_set", trimmed.append)
    host = TextHost(base_url=None, placement=PROFILE, vram_budget_gib=15.0)
    monkeypatch.setattr(host, "_ensure_binary", lambda: Path("llama-server.exe"))
    monkeypatch.setattr(host, "_wait_for_health", lambda: None)
    commands = []
    monkeypatch.setattr(text_module.subprocess, "Popen",
                        lambda cmd, **kwargs: commands.append(cmd) or Mock(pid=4242))
    model = Mock()
    model.role_file.return_value = Mock(is_file=lambda: True, __str__=lambda self: "m.gguf")
    host._start_server(model)
    assert trimmed == [4242]
    assert "--load-mode" not in commands[0]
    assert commands[0][commands[0].index("--cache-ram") + 1] == "2048"


def test_full_gpu_launch_does_not_trim(monkeypatch) -> None:
    from orchestrator.hosts import text as text_module

    trimmed = []
    monkeypatch.setattr(text_module, "_trim_working_set", trimmed.append)
    host = TextHost(base_url=None)
    monkeypatch.setattr(host, "_ensure_binary", lambda: Path("llama-server.exe"))
    monkeypatch.setattr(host, "_wait_for_health", lambda: None)
    monkeypatch.setattr(text_module.subprocess, "Popen", lambda cmd, **kwargs: Mock(pid=1))
    model = Mock()
    model.role_file.return_value = Mock(is_file=lambda: True, __str__=lambda self: "m.gguf")
    host._start_server(model)
    assert trimmed == []
