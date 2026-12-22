"""Offline presentation contracts and real native Tk geometry checks."""

from copy import deepcopy
from pathlib import Path
from typing import Any

import pytest

from orchestrator.config import OrchestratorConfig
from orchestrator.configuration import ConfigurationFacade, LoadedConfiguration
from orchestrator.configuration_gui import (
    CAPABILITY_LABELS, ConfigurationWindow, capability_status, choice_label, memory_text,
    budget_meter, capability_budget_groups, model_choice_options, preview_text,
    residency_text, variant_reasons,
)
from orchestrator.pipelines import PipelineCatalog
from orchestrator.resolution import GPUDevice, HardwareSnapshot
from text_models import small_catalog


def variant(identifier: str, eligible: bool, peak: float | None = 4.5) -> dict[str, Any]:
    return {
        "id": identifier, "label": f"Granite 4 micro {identifier}",
        "model_ids": [identifier], "adapter": "llama.cpp", "devices": ["cuda"],
        "peak_vram_gib": peak, "eligible": eligible,
        "eligibility_reasons": [] if eligible else [f"Audit reason {i}" for i in range(20)],
    }


def test_variant_identity_and_excluded_sizes_remain_inspectable() -> None:
    q4 = variant("granite-q4_k_m", True)
    q8 = variant("granite-q8_0", False, 8)
    assert "q4_k_m" in choice_label(q4) and "llama.cpp" in choice_label(q4)
    assert choice_label(q4) != choice_label(q8)
    assert memory_text(q8["peak_vram_gib"]) == "8 GiB"
    assert memory_text(None) == "Unknown"
    assert "Audit reason 19" in variant_reasons(q8)
    assert capability_status({"choices": [q4, q8]}) == "1 available / 1 unavailable"
    assert capability_status({"choices": []}) == "Not implemented / no pipelines"


def test_model_selector_prefixes_size_and_sorts_by_name() -> None:
    zulu = variant("zulu-id", True, 6)
    zulu["label"] = "Zulu model"
    alpha = variant("alpha-id", True, 3.8)
    alpha["label"] = "Alpha model"
    ignored = variant("blocked-id", False, 1)
    options = model_choice_options({"choices": [zulu, ignored, alpha]})
    labels = list(options)
    assert labels[0] == "Automatic (recommended)"
    assert "3.8 GiB VRAM · Alpha model" in labels[1]
    assert "6 GiB VRAM · Zulu model" in labels[2]
    assert options[labels[1]] == "alpha-id"
    assert options[labels[2]] == "zulu-id"
    assert all("blocked-id" not in label for label in labels)


def test_budget_cards_identify_all_resident_and_independent_staged_loads() -> None:
    catalog = PipelineCatalog.default(small_catalog())
    # Use synthetic copies of eligible entries so this tests presentation only.
    from dataclasses import replace

    text_model = replace(catalog.get("granite-4.2-8b-q4km:cuda"),
                         label="Granite", peak_vram_gib=3.8, resident_vram_gib=3.8)
    image_model = replace(catalog.get("dreamshaper-8:cuda"),
                          label="DreamShaper", peak_vram_gib=6.0)
    facade = ConfigurationFacade(PipelineCatalog([text_model, image_model]))
    hardware = HardwareSnapshot(
        devices=(GPUDevice("cuda:0", 24, 22, "Fixture GPU"),), available_ram_gib=64,
    )
    resident = facade.preview_configuration({
        "resources": {"game_vram_reserve_gib": 0, "vram_safety_margin_fraction": 0,
                      "game_ram_reserve_gib": 0, "residency": "resident"},
        "pipelines": {"agentic": text_model.id, "image": image_model.id},
    }, hardware)
    groups = capability_budget_groups("resident", facade.describe_hardware(hardware, resident.config))
    assert len(groups) == 1
    assert groups[0]["roles"] == tuple(CAPABILITY_LABELS)
    assert groups[0]["vram_gib"] == 9.8
    assert budget_meter(groups[0]["vram_gib"], 22)["text"] == (
        "Scheduled 9.8 GiB / Remaining 12.2 GiB")

    staged = facade.preview_configuration({
        "resources": {"game_vram_reserve_gib": 0, "vram_safety_margin_fraction": 0,
                      "game_ram_reserve_gib": 0, "residency": "staged"},
        "pipelines": {"agentic": text_model.id, "image": image_model.id},
    }, hardware)
    groups = capability_budget_groups("staged", facade.describe_hardware(hardware, staged.config))
    assert len(groups) == len(CAPABILITY_LABELS)
    by_role = {group["key"]: group for group in groups}
    assert by_role["agentic"]["vram_gib"] == 3.8
    assert by_role["image"]["vram_gib"] == 6
    assert by_role["tts"]["vram_gib"] is None
    assert all(group["roles"] == (group["key"],) for group in groups)
    assert "standalone capability peaks" in residency_text("staged")
    assert "not a promise concurrent requests fit" in residency_text("staged")
    assert "evicts only inactive models" in residency_text("staged")


@pytest.mark.parametrize("scheduled,budget,value,remaining", [
    (12.5, 8, 100, "−4.5 GiB"), (2, 8, 25, "6 GiB"),
    (2, 0, 100, "−2 GiB"), (0, 0, 0, "0 GiB"),
    (None, 8, 0, "Unknown"), (2, None, 0, "Unknown"),
])
def test_budget_meter_clips_only_bar(scheduled, budget, value, remaining) -> None:
    meter = budget_meter(scheduled, budget)
    assert meter["value"] == value
    assert meter["text"] == f"Scheduled {memory_text(scheduled)} / Remaining {remaining}"
    assert meter["over_budget"] == remaining.startswith("−")


def test_unresolved_cards_keep_only_known_explicit_estimates() -> None:
    from test_resolution import config, hardware, pipeline

    facade = ConfigurationFacade(PipelineCatalog([pipeline("text", vram=3)]))
    draft = config(pipelines={"agentic": "text", "tts": "missing"},
                   resources={"residency": "staged"})
    info = facade.describe_hardware(hardware(), draft)
    assert not info["portfolio_estimate"]["resolved"]
    groups = capability_budget_groups("staged", info)
    assert groups[0]["vram_gib"] == 3
    assert all(group["vram_gib"] is None for group in groups[1:])
    assert capability_budget_groups("resident", {})[0]["vram_gib"] is None


@pytest.fixture
def native_window(monkeypatch: Any) -> Any:
    import tkinter as tk

    class Dispatch:
        def submit(self, *_: Any) -> None:
            pass

        def drain(self) -> None:
            pass

        def close(self) -> None:
            pass

    try:
        root = tk.Tk()
    except tk.TclError as exc:
        pytest.skip(f"Native Tk display unavailable: {exc}")
    monkeypatch.setattr("orchestrator.configuration_gui.WorkerDispatch", Dispatch)
    facade = ConfigurationFacade(PipelineCatalog([]))
    window = ConfigurationWindow(root, facade)
    options = facade.describe_configuration_options()
    options["capabilities"][0]["choices"] = [
        variant("granite-q4_k_m", True), variant("granite-q8_0", False, 8),
        variant("unknown-quant", False, None),
    ]
    hardware = HardwareSnapshot(
        devices=(GPUDevice("cuda:0", 12, 9, "Fixture GPU"),),
        available_ram_gib=24, free_disk_gib=64,
    )
    draft = OrchestratorConfig().to_dict()
    draft["pipelines"]["tts"] = "missing-pinned-model"
    draft["resources"]["game_ram_reserve_gib"] = 7
    loaded = LoadedConfiguration(Path("fixture.json"), OrchestratorConfig.from_dict(draft), "v1")
    window._initialized((options, loaded, hardware, None), None)
    preview = facade.preview_configuration(draft, hardware)
    window._present_preview(preview, facade.describe_hardware(hardware, draft))
    root.update()
    try:
        yield window
    finally:
        window.closed = True
        root.destroy()


def test_native_residency_switch_preserves_selectors_and_single_traces(native_window: Any) -> None:
    window = native_window
    variables = {role: variable for role, (variable, _) in window.rows.items()}
    pins = deepcopy(window.state.draft["pipelines"])
    control_count = len(window.edit_controls)
    for mode in ("staged", "resident", "staged"):
        window.residency.set(mode)
        window.root.update()
        assert window.group_mode == mode
        assert tuple(window.budget_cards) == (
            ("resident",) if mode == "resident" else tuple(CAPABILITY_LABELS))
        assert window.state.draft["pipelines"] == pins
        for role, (variable, _) in window.rows.items():
            assert variable is variables[role]
            assert len(variable.trace_info()) == 1
            menu = window.row_widgets[role]
            key = "resident" if mode == "resident" else role
            card = window.budget_cards[key]
            text, bar = window.budget_meters[key]["VRAM"]
            assert bar.winfo_rooty() < menu.winfo_rooty()
            assert str(menu).startswith(str(card))
        assert len(window.edit_controls) == control_count
        assert all(control.winfo_exists() for control, _ in window.edit_controls)
        window.content_canvas.yview_moveto(1)
        window.root.update()
        assert window.diagnostics_button.winfo_rooty() < (
            window.root.winfo_rooty() + window.root.winfo_height())


def test_native_cards_show_combined_or_standalone_exact_peaks(native_window: Any) -> None:
    from test_resolution import config, hardware, pipeline

    window = native_window
    window.facade = ConfigurationFacade(PipelineCatalog([
        pipeline("text", vram=3.8), pipeline("image", "image", vram=6),
    ]))
    window.hardware = hardware(8)
    for mode in ("resident", "staged"):
        draft = config(resources={"residency": mode},
                       pipelines={"agentic": "text", "image": "image"})
        window.state.edit(draft.to_dict())
        window._sync()
        preview = window.facade.preview_configuration(draft, window.hardware)
        info = window.facade.describe_hardware(window.hardware, draft)
        window._present_preview(preview, info)
        window.root.update()
        assert "text" in window.selected_models["agentic"].get()
        assert "explicit" in window.selected_models["image"].get()
        if mode == "resident":
            text, bar = window.budget_meters["resident"]["VRAM"]
            assert "Scheduled 9.8 GiB / Remaining −1.8 GiB" in text.get()
            assert "OVER BUDGET" in text.get()
            assert float(bar.cget("value")) == 100
        else:
            text, bar = window.budget_meters["agentic"]["VRAM"]
            assert "Scheduled 3.8 GiB / Remaining 4.2 GiB" in text.get()
            assert float(bar.cget("value")) == pytest.approx(47.5)
            assert "Scheduled 6 GiB / Remaining 2 GiB" in (
                window.budget_meters["image"]["VRAM"][0].get())
            assert "Unknown" in window.budget_meters["tts"]["VRAM"][0].get()
            assert "evicts only inactive models" in window.residency_note.get()


def test_native_six_rows_visible_and_resize(native_window: Any) -> None:
    window = native_window
    residency_menus = [control for control, _ in window.edit_controls
                       if control.winfo_class() == "TCombobox"
                       and tuple(control.cget("values")) == ("resident", "staged")]
    assert len(residency_menus) == 1
    assert tuple(window.rows) == tuple(CAPABILITY_LABELS)
    assert not window.diagnostics.winfo_manager()
    for width, height in ((1100, 800), (760, 640)):
        window.root.geometry(f"{width}x{height}")
        window.content_canvas.yview_moveto(0)
        window.root.update()
        for menu in window.row_widgets.values():
            assert menu.winfo_ismapped()
            assert menu.winfo_width() > 80
        if height == 640:
            window.content_canvas.yview_moveto(1)
            window.root.update()
        else:
            window.content_canvas.yview_moveto(1)
            window.root.update()
        assert window.diagnostics_button.winfo_rooty() < (
            window.root.winfo_rooty() + window.root.winfo_height())
    assert window.hardware_tiles["Shared system memory"].get() == "Unknown"
    assert window.hardware_tiles["Dedicated capacity"].get() == "12 GiB"
    assert window.hardware_tiles["Scheduled / remaining"].get() != "Unknown / Unknown"
    assert "System RAM available" in window.hardware_text.get()
    window._toggle_diagnostics()
    window.root.update()
    assert window.diagnostics.winfo_ismapped()


def test_native_details_all_variants_scroll_and_no_selection_mutation(native_window: Any) -> None:
    from tkinter import ttk

    window = native_window
    before = deepcopy(window.state.draft)
    labels = window.rows["agentic"][1]
    assert set(labels.values()) == {"auto", "granite-q4_k_m"}
    assert "Automatic (recommended)" in labels
    dialog = window.show_capability_details("agentic")
    window.root.update()

    def descendants(widget: Any) -> list[Any]:
        return [child for item in widget.winfo_children()
                for child in [item, *descendants(item)]]

    table = next(item for item in descendants(dialog) if isinstance(item, ttk.Treeview))
    assert len(table.get_children()) == 3
    assert table.item("1", "values")[-2:] == ("8 GiB", "Unavailable")
    assert table.item("2", "values")[-2:] == ("Unknown", "Unavailable")
    table.selection_set("1")
    window.root.update()
    assert window.state.draft == before
    dialog.geometry("640x380")
    window.root.update()
    assert table.winfo_height() < dialog.winfo_height()
    assert len([item for item in descendants(dialog) if isinstance(item, ttk.Scrollbar)]) == 3
    dialog.destroy()
    empty = window.show_capability_details("image")
    window.root.update()
    assert not next(item for item in descendants(empty)
                    if isinstance(item, ttk.Treeview)).get_children()
    empty.destroy()


def test_native_edits_preserve_missing_pins_and_unexposed_settings(native_window: Any) -> None:
    window = native_window
    window._sync()
    window.reserve.set("3")
    assert window.state.draft["pipelines"]["tts"] == "missing-pinned-model"
    assert window.state.draft["resources"]["game_ram_reserve_gib"] == 7
    assert window.state.draft["resources"]["game_vram_reserve_gib"] == 3


def test_resource_budget_facade_values_presented_without_recalculation(native_window: Any) -> None:
    window = native_window
    invalid = window.facade.preview_configuration(window.state.draft, window.hardware)
    assert not invalid.feasible
    info = window.facade.describe_hardware(window.hardware, window.state.draft)
    info["budget"]["ai_vram_gib"] = 6.25  # Deliberately not reconstructed from snapshot.
    window._present_preview(invalid, info)
    assert window.hardware_tiles["AI VRAM budget"].get() == "6.25 GiB"
    estimate = info["portfolio_estimate"]
    assert "explicit selections only" in estimate["method"]
    assert "6.25 GiB" in window.resource_text.get()
    assert "game reserves and safety" in window.resource_text.get()
    assert "game_ram_reserve_gib': 7" in window.details.get("1.0", "end")


def test_preview_text_explains_resource_infeasibility() -> None:
    catalog = PipelineCatalog([
        PipelineCatalog.default(small_catalog()).get("granite-4.2-8b-q4km:cuda"),
    ])
    draft = OrchestratorConfig().to_dict()
    draft["pipelines"] = {"agentic": "granite-4.2-8b-q4km:cuda"}
    draft["resources"].update({
        "game_vram_reserve_gib": 0,
        "vram_safety_margin_fraction": 0,
        "game_ram_reserve_gib": 0,
    })
    preview = ConfigurationFacade(catalog).preview_configuration(
        draft, HardwareSnapshot(
            devices=(GPUDevice("cuda:0", 4, 4),), available_ram_gib=32,
        ),
    )
    assert preview.feasible
    assert any("smallest normalized VRAM/RAM overrun" in warning
               for warning in preview.resolved.warnings)


def test_preview_dispatches_budget_api_and_rejects_stale_results(
    native_window: Any, monkeypatch: Any,
) -> None:
    window = native_window
    queued: list[Any] = []
    calls: list[Any] = []
    window.worker.submit = lambda work, done: queued.append((work, done))

    describe = window.facade.describe_hardware

    def hardware_info(hardware: Any, draft: Any) -> dict[str, Any]:
        calls.append((hardware, draft))
        info = describe(hardware, draft)
        info["budget"]["ai_vram_gib"] = 6.25
        return info

    monkeypatch.setattr(window.facade, "describe_hardware", hardware_info)
    window.preview()
    assert not calls
    work, done = queued.pop()
    result = work()
    assert len(calls) == 1
    window.state.edit(window.state.draft)
    done(result, None)
    assert window.hardware_tiles["AI VRAM budget"].get() == "Pending"
    window.preview()
    work, done = queued.pop()
    done(work(), None)
    assert window.hardware_tiles["AI VRAM budget"].get() == "6.25 GiB"


def test_selected_device_and_shared_total_use_facade_values(native_window: Any) -> None:
    window = native_window
    window.hardware = HardwareSnapshot(devices=(
        GPUDevice("cuda:0", 8, 4, "First GPU", shared_system_memory_gib=16),
        GPUDevice("cuda:1", 24, 20, "Selected GPU", shared_system_memory_gib=32),
    ), available_ram_gib=48)
    info = window.facade.describe_hardware(window.hardware, window.state.draft)
    assert info["selected_device_id"] == "cuda:1"
    window._hardware_summary(info)
    assert window.hardware_tiles["Dedicated capacity"].get() == "24 GiB"
    assert window.hardware_tiles["Dedicated free"].get() == "20 GiB"
    assert window.hardware_tiles["Shared system memory"].get() == "32 GiB"
    assert window.hardware_tiles["Total GPU capacity"].get() == "56 GiB"
    assert "Selected GPU (cuda:1)" in window.hardware_text.get()
    assert "Hardware-only preview" in window.hardware_text.get()

    draft = deepcopy(window.state.draft)
    draft["resources"]["device"] = "cpu"
    window._hardware_summary(window.facade.describe_hardware(window.hardware, draft))
    assert "CPU-only" in window.hardware_text.get()
    assert window.hardware_tiles["Dedicated capacity"].get() == "Unknown"
    assert window.hardware_tiles["AI VRAM budget"].get() == "0 GiB"


def test_selection_preview_updates_scheduled_and_remaining_vram(native_window: Any) -> None:
    window = native_window
    window.hardware = HardwareSnapshot(
        devices=(GPUDevice("cuda:0", 12, 9, "Fixture GPU"),),
        available_ram_gib=24,
    )
    draft = OrchestratorConfig().to_dict()
    draft["resources"].update({"game_vram_reserve_gib": 0, "vram_safety_margin_fraction": 0})
    low = PipelineCatalog.default(small_catalog()).get("granite-4.2-8b-q4km:cuda")
    high = PipelineCatalog.default(small_catalog()).get("qwen3-8b-q4km:cuda")
    catalog = PipelineCatalog([low, high])
    facade = ConfigurationFacade(catalog)
    window.facade = facade
    draft["pipelines"] = {"agentic": low.id}
    low_preview = facade.preview_configuration(draft, window.hardware)
    low_info = facade.describe_hardware(window.hardware, draft)
    window._present_preview(low_preview, low_info)
    low_values = window.hardware_tiles["Scheduled / remaining"].get()

    draft["pipelines"] = {"agentic": high.id}
    high_preview = facade.preview_configuration(draft, window.hardware)
    high_info = facade.describe_hardware(window.hardware, draft)
    window._present_preview(high_preview, high_info)
    assert low_values != window.hardware_tiles["Scheduled / remaining"].get()


def test_invalid_draft_clears_old_hardware_budget(native_window: Any) -> None:
    window = native_window
    queued: list[Any] = []
    window.worker.submit = lambda work, done: queued.append((work, done))
    window.reserve.set("not a number")
    work, done = queued.pop()
    done(work(), None)
    assert not window.state.preview.feasible
    assert window.hardware_tiles["AI VRAM budget"].get() == "Unknown"
    assert "Resource budget unavailable" in window.resource_text.get()