"""Standalone native Tk presentation of ConfigurationFacade (no inference startup)."""

from __future__ import annotations

import argparse
from collections.abc import Callable
from concurrent.futures import ThreadPoolExecutor
from copy import deepcopy
from dataclasses import asdict, is_dataclass
import json
from pathlib import Path
import pprint
from queue import Empty, Queue
from typing import Any

from .config import ConfigurationError
from .configuration import (
    CleanupProposal, ConfigurationFacade, ConfigurationPreview, LoadedConfiguration,
)
from .resolution import HardwareSnapshot


def cleanup_text(proposal: CleanupProposal) -> str:
    """Show the exact immutable storage proposal before destructive confirmation."""
    detail = proposal.storage_proposal
    header = (f"Protecting current draft (not saved): {proposal.draft_revision}\n"
              f"Selections: {proposal.selections}\n\n")
    if hasattr(detail, "to_dict"):
        detail = detail.to_dict()
    elif is_dataclass(detail) and not isinstance(detail, type):
        detail = asdict(detail)
    if not isinstance(detail, dict) or "candidates" not in detail:
        return header + pprint.pformat(detail)  # Injected backends may use opaque proposals.
    lines = [f"Reclaimable: {detail['reclaimable_bytes']:,} bytes", "Candidates:"]
    for asset in detail["candidates"]:
        lines.append(f"  {asset['asset_id']} — {asset['actual_bytes']:,} bytes — {asset['path']}")
    if not detail["candidates"]:
        lines.append("  (none)")
    lines.append("Skipped / protected:")
    lines.extend(f"  {asset_id}: {reason}" for asset_id, reason in detail["skipped"])
    if not detail["skipped"]:
        lines.append("  (none)")
    return header + "\n".join(lines)


CAPABILITY_LABELS = {
    "agentic": "Agentic / Text",
    "tts": "Text to speech (TTS)",
    "stt": "Speech recognition (STT)",
    "decision": "Quick decisions (System 1)",
    "image": "Image generation",
    "image_to_3d": "Image to 3D",
    "animation": "Animation",
}


def memory_text(value: float | None) -> str:
    if value is None:
        return "Unknown"
    return ("−" if value < 0 else "") + f"{abs(value):.2f}".rstrip("0").rstrip(".") + " GiB"


def execution_label(choice: dict[str, Any]) -> str:
    backend = choice.get("adapter") or "Backend unknown"
    devices = " / ".join("CPU-only" if d == "cpu" else d.upper()
                         for d in choice.get("devices", ()))
    return f"{backend} · {devices}" if devices else backend


def choice_label(choice: dict[str, Any]) -> str:
    # IDs retain exact model/quantization identity even when catalog labels collide.
    label = choice.get("label") or choice["id"]
    identity = label if label == choice["id"] else f"{label} [{choice['id']}]"
    return f"{memory_text(choice.get('peak_vram_gib'))} VRAM · {identity} · " \
        f"{execution_label(choice)}"


def model_choice_options(capability: dict[str, Any]) -> dict[str, str]:
    """Build an Automatic-first selector with models alphabetized by display name."""
    choices = sorted(
        (choice for choice in capability.get("choices", []) if choice["eligible"]),
        key=lambda choice: (str(choice.get("label") or choice["id"]).casefold(),
                            choice["id"].casefold()),
    )
    return {"Automatic (recommended)": "auto",
            **{choice_label(choice): choice["id"] for choice in choices}}


def capability_status(capability: dict[str, Any]) -> str:
    choices = capability.get("choices", [])
    if not choices:
        return "Not implemented / no pipelines"
    available = sum(bool(choice["eligible"]) for choice in choices)
    return f"{available} available / {len(choices) - available} unavailable"


def variant_reasons(choice: dict[str, Any]) -> str:
    reasons = choice.get("eligibility_reasons", [])
    identity = ", ".join(choice.get("model_ids", [])) or choice["id"]
    return (f"Pipeline: {choice['id']}\nModel: {identity}\n\n"
            + ("\n".join(f"• {reason}" for reason in reasons)
               if reasons else "Available — eligible for selection."))


def preview_text(preview: ConfigurationPreview) -> str:
    if not preview.feasible:
        message = " ".join(
            str(error.get("message", "Review configuration settings."))
            for error in preview.errors
        )[:220]
        blockers = []
        for error in preview.errors:
            reasons = error.get("reasons", {})
            for candidate, reason in reasons.get("candidates", {}).items():
                if "exceeds AI budget" in reason:
                    blockers.append(f"{candidate}: {reason}")
                if len(blockers) == 2:
                    break
            if blockers:
                break
        detail = (" Main blocker: " + " | ".join(blockers)) if blockers else ""
        return f"Configuration needs attention. {message}{detail} See Diagnostics for details."
    assert preview.resolved is not None
    result = preview.resolved
    accounting = result.accounting
    mode = result.effective_residency.capitalize()
    return (f"{mode} scheduling · {len(result.selections)} selected pipelines · "
            f"scheduled RAM {memory_text(accounting.scheduled_peak_ram_gib)}. "
            + ("Staged: independent on-demand peaks; no coexistence guarantee. "
               if result.effective_residency == "staged" else "")
            + (f"{len(result.warnings)} warnings — see Diagnostics."
               if result.warnings else "Estimates, not live allocations."))


def residency_text(residency: str) -> str:
    if residency == "resident":
        return "Resident · all selected capability peaks are scheduled together."
    return ("Staged · standalone capability peaks, not a promise concurrent requests fit. "
            "Admission dynamically checks active requests and evicts only inactive models "
            "under pressure.")


def budget_meter(scheduled: float | None, budget: float | None) -> dict[str, Any]:
    """Clip only the drawing, never the displayed scheduled/remaining estimates."""
    remaining = budget - scheduled if budget is not None and scheduled is not None else None
    fraction = (min(1.0, max(0.0, scheduled / budget)) if budget and scheduled is not None
                else 1.0 if scheduled is not None and scheduled > 0 and budget == 0 else 0.0)
    return {
        "text": f"Scheduled {memory_text(scheduled)} / Remaining {memory_text(remaining)}",
        "value": 100 * fraction,
        "over_budget": remaining is not None and remaining < 0,
    }


def capability_budget_groups(residency: str, info: dict[str, Any]) -> list[dict[str, Any]]:
    """Present authoritative accounting, including explicitly unresolved selections."""
    estimate = info.get("portfolio_estimate", {})
    accounting = estimate.get("accounting", {})
    if residency == "resident":
        return [{"key": "resident", "roles": tuple(CAPABILITY_LABELS),
                 "title": "Resident · all selected capabilities",
                 "vram_gib": accounting.get("scheduled_peak_vram_gib"),
                 "ram_gib": accounting.get("scheduled_peak_ram_gib")}]
    peaks = accounting.get("on_demand_peaks_gib", {})
    return [{"key": role, "roles": (role,), "title": label,
             "vram_gib": peaks.get(role, {}).get("vram_gib"),
             "ram_gib": peaks.get(role, {}).get("ram_gib")}
            for role, label in CAPABILITY_LABELS.items()]


class WorkerDispatch:
    """Workers never call Tk, including after(). Drain only on the GUI thread."""

    def __init__(self) -> None:
        self._pool = ThreadPoolExecutor(max_workers=2, thread_name_prefix="config")
        self._results: Queue[tuple[Callable[[Any, Exception | None], None], Any,
                                   Exception | None]] = Queue()
        self.closed = False

    def submit(self, work: Callable[[], Any],
               complete: Callable[[Any, Exception | None], None]) -> None:
        def run() -> None:
            try:
                value, error = work(), None
            except Exception as exc:
                value, error = None, exc
            self._results.put((complete, value, error))

        if not self.closed:
            self._pool.submit(run)

    def drain(self) -> None:
        while not self.closed:
            try:
                complete, value, error = self._results.get_nowait()
            except Empty:
                return
            complete(value, error)

    def close(self) -> None:
        self.closed = True
        self._pool.shutdown(wait=False, cancel_futures=True)


class DraftState:
    """Headless editing state, not a second validator or planner."""

    def __init__(self) -> None:
        self.draft: dict[str, Any] = {}
        self.saved: dict[str, Any] = {}
        self.generation = 0
        self.preview: ConfigurationPreview | None = None
        self.path: Path | None = None
        self.file_revision = "missing"

    @property
    def dirty(self) -> bool:
        return self.draft != self.saved

    def edit(self, draft: dict[str, Any]) -> None:
        self.draft = deepcopy(draft)
        self.generation += 1
        self.preview = None

    def loaded(self, loaded: LoadedConfiguration) -> None:
        self.path, self.file_revision = loaded.path, loaded.revision
        self.edit(loaded.config.to_dict())
        self.saved = deepcopy(self.draft)

    def accept_preview(self, generation: int, preview: ConfigurationPreview) -> bool:
        if generation != self.generation:
            return False
        self.preview = preview
        return True


class ConfigurationWindow:
    def __init__(self, root: Any, facade: ConfigurationFacade, path: str | None = None) -> None:
        import tkinter as tk
        from tkinter import ttk

        self.root, self.facade = root, facade
        self.state = DraftState()
        self.worker = WorkerDispatch()
        self.hardware: HardwareSnapshot | None = None
        self.options: dict[str, Any] = {}
        self.rows: dict[str, tuple[Any, dict[str, str]]] = {}
        self.row_selections: dict[str, str] = {}
        self.suppress = False
        self.closed = False
        self.saving = False
        self.cleanup_in_progress = False
        self.edit_controls: list[tuple[Any, str]] = []
        root.title("EchoCradle configuration")
        root.geometry("1100x800")
        root.minsize(760, 640)
        style = ttk.Style(root)
        if "vista" in style.theme_names():
            style.theme_use("vista")
        style.configure("Title.TLabel", font=("Segoe UI", 20, "bold"))
        style.configure("Tile.TLabel", font=("Segoe UI", 17, "bold"))
        style.configure("Section.TLabelframe.Label", font=("Segoe UI", 10, "bold"))
        viewport = ttk.Frame(root)
        viewport.pack(fill="both", expand=True)
        self.content_canvas = tk.Canvas(viewport, highlightthickness=0)
        page_scroll = ttk.Scrollbar(viewport, command=self.content_canvas.yview)
        self.content_canvas.configure(yscrollcommand=page_scroll.set)
        page_scroll.pack(side="right", fill="y")
        self.content_canvas.pack(side="left", fill="both", expand=True)
        frame = ttk.Frame(self.content_canvas, padding=16)
        content = self.content_canvas.create_window((0, 0), window=frame, anchor="nw")
        frame.bind("<Configure>", lambda _: self.content_canvas.configure(
            scrollregion=self.content_canvas.bbox("all")))
        self.content_canvas.bind("<Configure>", lambda event: self.content_canvas.itemconfigure(
            content, width=event.width))
        def wheel(event: Any) -> None:
            if event.widget.winfo_toplevel() is root:
                self.content_canvas.yview_scroll(-int(event.delta / 120), "units")
        root.bind("<MouseWheel>", wheel, add="+")
        ttk.Label(frame, text="EchoCradle · Local AI", style="Title.TLabel").pack(anchor="w")
        ttk.Label(frame, text="Choose model variants and reserve resources for your game. "
              "Automatic choices are resolved to concrete models by Auto configure. "
              "Changes apply on next startup.").pack(anchor="w", pady=(2, 8))
        self.path_text = tk.StringVar(value="Loading configuration…")
        ttk.Label(frame, textvariable=self.path_text).pack(anchor="w")
        hardware_card = ttk.LabelFrame(frame, text="Hardware & AI capacity",
                                       style="Section.TLabelframe", padding=10)
        hardware_card.pack(fill="x", pady=(10, 6))
        self.hardware_tiles = {}
        for index, label in enumerate((
            "Dedicated capacity", "Dedicated free", "Shared system memory",
            "Total GPU capacity", "AI VRAM budget", "Scheduled / remaining",
        )):
            tile = ttk.Frame(hardware_card)
            row, column = 0, index
            tile.grid(row=row, column=column, sticky="ew", padx=(0, 12))
            hardware_card.columnconfigure(column, weight=1, uniform="tiles")
            ttk.Label(tile, text=label).pack(anchor="w")
            value = tk.StringVar(value="Unknown")
            value_label = ttk.Label(tile, textvariable=value, style="Tile.TLabel")
            value_label.pack(anchor="w")
            tile.value_label = value_label
            self.hardware_tiles[label] = value
        self.hardware_text = tk.StringVar(value="Probing hardware…")
        hardware_label = ttk.Label(hardware_card, textvariable=self.hardware_text, wraplength=1000)
        hardware_label.grid(row=1, column=0, columnspan=6, sticky="ew", pady=(6, 0))
        hardware_card.bind("<Configure>", lambda event: hardware_label.configure(
            wraplength=max(200, event.width - 24)))
        for index, label in enumerate(self.hardware_tiles):
            card = hardware_card.grid_slaves(row=0, column=index)[0]
            card.value_label.configure(wraplength=150)
        self.settings = ttk.LabelFrame(frame, text="Resource controls",
                                       style="Section.TLabelframe", padding=8)
        self.settings.pack(fill="x", pady=4)
        controls = ttk.Frame(self.settings)
        controls.pack(fill="x")
        self.reserve = tk.StringVar()
        self.residency = tk.StringVar()
        ttk.Label(controls, text="Game VRAM reserve (GiB)").pack(side="left")
        reserve_entry = ttk.Entry(controls, textvariable=self.reserve, width=8)
        reserve_entry.pack(side="left", padx=6)
        self.edit_controls.append((reserve_entry, "normal"))
        ttk.Label(controls, text="Residency").pack(side="left")
        residency_menu = ttk.Combobox(
            controls, textvariable=self.residency, state="readonly", width=12,
            values=("resident", "staged"),
        )
        residency_menu.pack(side="left", padx=6)
        self.edit_controls.append((residency_menu, "readonly"))
        refresh_button = ttk.Button(controls, text="Refresh hardware", command=self.refresh)
        refresh_button.pack(side="right")
        self.edit_controls.append((refresh_button, "normal"))
        self.resource_text = tk.StringVar(value="Waiting for authoritative resource budget…")
        resource_label = ttk.Label(self.settings, textvariable=self.resource_text, wraplength=1000)
        resource_label.pack(fill="x", pady=(6, 0))
        self.settings.bind("<Configure>", lambda event: resource_label.configure(
            wraplength=max(200, event.width - 20)))
        self.capabilities = ttk.LabelFrame(frame, text="Capabilities & model variants",
                                           style="Section.TLabelframe", padding=8)
        self.capabilities.pack(fill="x", pady=6)
        self.row_widgets: dict[str, Any] = {}
        self.capability_options: dict[str, Any] = {}
        self.group_mode: str | None = None
        self.budget_cards: dict[str, Any] = {}
        self.budget_meters: dict[str, dict[str, tuple[Any, Any]]] = {}
        self.selected_models: dict[str, Any] = {}
        self.residency_note = tk.StringVar()
        note = ttk.Label(self.capabilities, textvariable=self.residency_note, wraplength=1000)
        note.pack(fill="x", pady=(0, 6))
        self.capabilities.bind("<Configure>", lambda event: note.configure(
            wraplength=max(200, event.width - 20)))
        self.group_container = ttk.Frame(self.capabilities)
        self.group_container.pack(fill="x")
        self.summary_text = tk.StringVar(value="Preparing configuration preview…")
        summary = ttk.Label(frame, textvariable=self.summary_text, wraplength=1000)
        summary.pack(anchor="w", pady=(4, 0))
        frame.bind("<Configure>", lambda event: summary.configure(
            wraplength=max(200, event.width - 20)), add="+")
        buttons = ttk.Frame(frame)
        buttons.pack(fill="x", pady=6)
        for label, action in (("Load configuration", self.load),
                              ("Auto configure", self.auto_configure),
                              ("Save configuration", self.save)):
            button = ttk.Button(buttons, text=label, command=action)
            button.pack(side="left", padx=3)
            self.edit_controls.append((button, "normal"))
        self.cleanup_button = ttk.Button(buttons, text="Delete unused models", command=self.cleanup)
        self.cleanup_button.pack(side="left", padx=3)
        self.cleanup_button.state(["disabled"])
        self.status = tk.StringVar(value="Saved changes apply on next startup, not to a live game.")
        ttk.Label(frame, textvariable=self.status, wraplength=1000).pack(anchor="w")
        self.diagnostics_button = ttk.Button(frame, text="Show Diagnostics",
                              command=self._toggle_diagnostics)
        self.diagnostics_button.pack(anchor="w", pady=(6, 0))
        self.diagnostics = ttk.Frame(frame)
        self.details = tk.Text(self.diagnostics, height=5, wrap="word", state="disabled")
        scrollbar = ttk.Scrollbar(self.diagnostics, command=self.details.yview)
        self.details.configure(yscrollcommand=scrollbar.set)
        scrollbar.pack(side="right", fill="y")
        self.details.pack(fill="both", expand=True)
        self.reserve.trace_add("write", self._edited)
        self.residency.trace_add("write", self._edited)
        root.protocol("WM_DELETE_WINDOW", self.close)
        self._poll()

        def initialize() -> Any:
            options = facade.describe_configuration_options()
            hardware = facade.probe_configuration_hardware()
            try:
                loaded, load_error = facade.load_configuration(path), None
            except Exception as exc:
                loaded, load_error = None, exc
            return options, loaded, hardware, load_error

        self.worker.submit(initialize, self._initialized)

    def _poll(self) -> None:
        if not self.closed:
            self.worker.drain()
            self.root.after(40, self._poll)

    def _error(self, error: Exception | None) -> bool:
        if error is None:
            return False
        message = " ".join(str(error).split())
        self.status.set(f"Failed: {message[:180]}" + ("… See Diagnostics."
                                                    if len(message) > 180 else ""))
        self._details(f"{type(error).__name__}: {error}")
        return True

    def _initialized(self, value: Any, error: Exception | None) -> None:
        if self.closed or self.cleanup_in_progress:
            return
        if self._error(error):
            return
        self.options, loaded, self.hardware, load_error = value
        if loaded is not None:
            self.state.loaded(loaded)
            # Automatic is absence of a pin. Normalize old explicit-auto values so
            # the editor consistently presents one automatic choice.
            pipelines = self.state.draft["pipelines"]
            normalized = {role: choice for role, choice in pipelines.items()
                          if choice != "auto"}
            if normalized != pipelines:
                draft = deepcopy(self.state.draft)
                draft["pipelines"] = normalized
                self.state.edit(draft)
        else:
            # Keep the utility usable after a malformed/missing explicit file;
            # do not silently make that file an overwrite target.
            self.state.edit(self.options["defaults"])
        self._build_rows()
        self._sync()
        self.preview()
        if load_error is not None:
            self.status.set(f"Load failed: {load_error}. Use Load configuration to select a file.")

    def _build_rows(self) -> None:
        import tkinter as tk
        from tkinter import ttk

        # Tk cannot reparent controls. Keep variables and their single traces
        # while rebuilding containers when residency changes.
        old_controls = set(self.row_widgets.values())
        self.edit_controls = [(control, state) for control, state in self.edit_controls
                              if control not in old_controls]
        for child in self.group_container.winfo_children():
            child.destroy()
        self.row_widgets.clear()
        self.budget_cards.clear()
        self.budget_meters.clear()
        self.selected_models.clear()
        mode = self.state.draft.get("resources", {}).get("residency", "resident")
        self.group_mode = mode
        self.residency_note.set(residency_text(mode))
        catalog = {item["id"]: item for item in self.options["capabilities"]}
        parents = {}
        for group in capability_budget_groups(mode, {}):
            card = ttk.LabelFrame(self.group_container, text=group["title"], padding=8)
            card.pack(fill="x", pady=4)
            key = group["key"]
            self.budget_cards[key] = card
            self.budget_meters[key] = {}
            for resource in ("VRAM", "RAM"):
                meter_row = ttk.Frame(card)
                meter_row.pack(fill="x", pady=(0, 3))
                text = tk.StringVar(value=f"{resource} · Waiting for preview…")
                ttk.Label(meter_row, textvariable=text).pack(anchor="w")
                bar = ttk.Progressbar(meter_row, maximum=100, mode="determinate")
                bar.pack(fill="x")
                self.budget_meters[key][resource] = text, bar
            rows = ttk.Frame(card)
            rows.pack(fill="x")
            rows.columnconfigure(1, weight=1)
            for role in group["roles"]:
                parents[role] = rows
        for index, (role, label) in enumerate(CAPABILITY_LABELS.items()):
            row = index * 2 if mode == "resident" else 0
            parent = parents[role]
            capability = catalog.get(role, {"id": role, "choices": [], "supported": False})
            self.capability_options[role] = capability
            mapping = model_choice_options(capability)
            existing = self.rows.get(role)
            variable = existing[0] if existing else tk.StringVar()
            ttk.Label(parent, text=label, width=25).grid(
                row=row, column=0, sticky="w", pady=5)
            menu = ttk.Combobox(parent, textvariable=variable, state="readonly",
                                values=tuple(mapping), width=24)
            menu.grid(row=row, column=1, sticky="ew", padx=8, pady=5)
            self.edit_controls.append((menu, "readonly"))
            ttk.Label(parent, text=capability_status(capability), width=32).grid(
                row=row, column=2, sticky="w")
            ttk.Button(parent, text="Details…", width=9,
                       command=lambda key=role: self.show_capability_details(key)).grid(
                           row=row, column=3, padx=(6, 0))
            self.rows[role] = variable, mapping
            self.row_widgets[role] = menu
            selected = tk.StringVar(value="Selection pending preview")
            selected_label = ttk.Label(parent, textvariable=selected, wraplength=900)
            selected_label.grid(row=row + 1, column=0, columnspan=4, sticky="ew")
            parent.bind("<Configure>", lambda event, widget=selected_label: widget.configure(
                wraplength=max(200, event.width - 12)), add="+")
            self.selected_models[role] = selected
            if not existing:
                variable.trace_add("write", self._edited)

    def _present_groups(self, preview: ConfigurationPreview, info: dict[str, Any]) -> None:
        mode = (preview.config.resources.residency if preview.config else
                self.state.draft.get("resources", {}).get("residency", "resident"))
        if mode != self.group_mode:
            self._build_rows()
        budget = info.get("budget", {})
        for group in capability_budget_groups(mode, info):
            for resource in ("VRAM", "RAM"):
                name = resource.lower()
                meter = budget_meter(group[f"{name}_gib"], budget.get(f"ai_{name}_gib"))
                text, bar = self.budget_meters[group["key"]][resource]
                text.set(f"{resource} · {meter['text']}"
                         + (" · OVER BUDGET" if meter["over_budget"] else ""))
                bar.configure(value=meter["value"])
        result = preview.resolved
        estimates = info.get("portfolio_estimate", {}).get("pipelines", {})
        for role, text in self.selected_models.items():
            if result and role in result.selections:
                pipeline = result.selections[role]
                source = "explicit" if role in result.config.pipelines else "automatic"
                text.set(f"{pipeline.label or pipeline.id} [{pipeline.id}] · {source}")
            elif role in estimates:
                text.set(f"{estimates[role]} · explicit estimate only; unresolved portfolio")
            else:
                text.set("No selection / no estimate available")

    def show_capability_details(self, role: str) -> Any:
        """Read-only inventory: inspecting an excluded variant never selects it."""
        import tkinter as tk
        from tkinter import ttk

        capability = self.capability_options[role]
        dialog = tk.Toplevel(self.root)
        dialog.title(f"{CAPABILITY_LABELS[role]} — catalog variants")
        dialog.transient(self.root)
        dialog.geometry("920x520")
        dialog.minsize(640, 380)
        dialog.columnconfigure(0, weight=1)
        dialog.rowconfigure(1, weight=3)
        dialog.rowconfigure(3, weight=2)
        ttk.Label(dialog, text=capability_status(capability), padding=12).grid(
            row=0, column=0, sticky="w")
        table_frame = ttk.Frame(dialog, padding=(12, 0))
        table_frame.grid(row=1, column=0, sticky="nsew")
        table_frame.columnconfigure(0, weight=1)
        table_frame.rowconfigure(0, weight=1)
        table = ttk.Treeview(table_frame, columns=("model", "execution", "vram", "availability"),
                             show="headings", selectmode="browse", height=8)
        for key, title, width in (("model", "Model / variant", 340),
                                  ("execution", "Execution", 180),
                                  ("vram", "Peak VRAM", 100),
                                  ("availability", "Availability", 110)):
            table.heading(key, text=title)
            table.column(key, width=width, minwidth=80)
        table.grid(row=0, column=0, sticky="nsew")
        vertical = ttk.Scrollbar(table_frame, command=table.yview)
        horizontal = ttk.Scrollbar(table_frame, orient="horizontal", command=table.xview)
        vertical.grid(row=0, column=1, sticky="ns")
        horizontal.grid(row=1, column=0, sticky="ew")
        table.configure(yscrollcommand=vertical.set, xscrollcommand=horizontal.set)
        choices = capability["choices"]
        for index, choice in enumerate(choices):
            table.insert("", "end", iid=str(index), values=(
                f"{choice.get('label') or choice['id']} [{choice['id']}]",
                execution_label(choice), memory_text(choice.get("peak_vram_gib")),
                "Available" if choice["eligible"] else "Unavailable"))
        ttk.Label(dialog, text="Selection details & exclusion reasons", padding=(12, 8)).grid(
            row=2, column=0, sticky="w")
        reason_frame = ttk.Frame(dialog, padding=(12, 0, 12, 8))
        reason_frame.grid(row=3, column=0, sticky="nsew")
        reasons = tk.Text(reason_frame, height=6, wrap="word", state="disabled")
        scroll = ttk.Scrollbar(reason_frame, command=reasons.yview)
        reasons.configure(yscrollcommand=scroll.set)
        scroll.pack(side="right", fill="y")
        reasons.pack(fill="both", expand=True)

        def selected(*_: Any) -> None:
            selection = table.selection()
            text = (variant_reasons(choices[int(selection[0])]) if selection
                    else "Not implemented / no pipelines. No resource estimates available.")
            reasons.configure(state="normal")
            reasons.delete("1.0", "end")
            reasons.insert("1.0", text)
            reasons.configure(state="disabled")

        table.bind("<<TreeviewSelect>>", selected)
        if choices:
            table.selection_set("0")
        selected()
        ttk.Button(dialog, text="Close", command=dialog.destroy).grid(
            row=4, column=0, sticky="e", padx=12, pady=8)
        dialog.bind("<Escape>", lambda _: dialog.destroy())
        return dialog

    def _toggle_diagnostics(self) -> None:
        if self.diagnostics.winfo_manager():
            self.diagnostics.pack_forget()
            self.diagnostics_button.configure(text="Show Diagnostics")
        else:
            self.diagnostics.pack(fill="both", expand=True, pady=6)
            self.diagnostics_button.configure(text="Hide Diagnostics")

    def _sync(self) -> None:
        self.suppress = True
        try:
            resources = self.state.draft["resources"]
            self.reserve.set(str(resources["game_vram_reserve_gib"]))
            self.residency.set(resources["residency"])
            for role, (variable, mapping) in self.rows.items():
                choice = self.state.draft["pipelines"].get(role, "auto")
                label = next((label for label, value in mapping.items() if value == choice), None)
                if label is None:
                    label = next((name for name, value in mapping.items() if value == "auto"), "")
                variable.set(label)
                self.row_selections[role] = label
        finally:
            self.suppress = False
        self._path_summary()

    def _path_summary(self) -> None:
        self.path_text.set(f"{self.state.path or '(not loaded)'}"
                           f"{' — unsaved changes' if self.state.dirty else ' — saved'}")

    def _hardware_summary(self, info: dict[str, Any],
                          preview: ConfigurationPreview | None = None) -> None:
        """Present the facade's device choice, never choose a second GPU in Tk."""
        assert self.hardware is not None
        selected = info.get("selected_device_id")
        device = next((d for d in info.get("devices", []) if d["id"] == selected), {})
        for label, key in (("Dedicated capacity", "dedicated_capacity_gib"),
                           ("Dedicated free", "dedicated_free_gib"),
                           ("Shared system memory", "shared_system_memory_gib"),
                           ("Total GPU capacity", "total_gpu_memory_capacity_gib")):
            self.hardware_tiles[label].set(memory_text(device.get(key)))
        budget = info.get("budget", {})
        self.hardware_tiles["AI VRAM budget"].set(memory_text(budget.get("ai_vram_gib")))
        estimate = info.get("portfolio_estimate", {})
        scheduled = estimate.get("scheduled_peak_vram_gib")
        remaining = estimate.get("remaining_vram_gib")
        scheduled_text = memory_text(scheduled)
        self.hardware_tiles["Scheduled / remaining"].set(
            f"{scheduled_text} / {memory_text(remaining)}"
        )
        identity = ("CPU-only" if selected == "cpu" else
                    f"{device.get('name') or selected} ({selected})" if device else
                    "Hardware budget unavailable")
        explanation = info.get("selection_explanation", info.get("error", ""))
        shared_reason = device.get("shared_system_memory_unknown_reason")
        self.hardware_text.set(
            f"{identity} · "
            f"System RAM available: {memory_text(self.hardware.available_ram_gib)} · "
            f"Disk free: {memory_text(self.hardware.free_disk_gib)}\n{explanation}"
            + (f" Shared capacity unknown: {shared_reason}." if shared_reason else "")
        )
        if budget:
            self.resource_text.set(
                f"AI budget: {memory_text(budget['ai_vram_gib'])} VRAM / "
                f"{memory_text(budget['ai_ram_gib'])} RAM · after game reserves and safety. "
                "Shared memory adds no AI VRAM. Breakdown in Diagnostics.")
        else:
            self.resource_text.set(f"Resource budget unavailable: {info.get('error', '')}")

    def _edited(self, *_: Any) -> None:
        if self.suppress or not self.state.draft:
            return
        if self.cleanup_in_progress:
            self._sync()  # Reject programmatic variable writes as well as user edits.
            return
        draft = deepcopy(self.state.draft)
        for role, (variable, mapping) in self.rows.items():
            displayed = variable.get()
            if displayed == self.row_selections.get(role):
                continue
            if displayed not in mapping:
                continue
            choice = mapping[displayed]
            if choice == "auto":
                draft["pipelines"].pop(role, None)
            elif choice != draft["pipelines"].get(role):
                draft["pipelines"][role] = choice
        self.row_selections.update({role: variable.get()
                                    for role, (variable, _) in self.rows.items()})
        try:
            reserve = json.loads(self.reserve.get())
        except (ValueError, TypeError):
            reserve = self.reserve.get()  # Shared validator reports invalid input.
        draft["resources"]["game_vram_reserve_gib"] = reserve
        draft["resources"]["residency"] = self.residency.get()
        self.state.edit(draft)
        self._path_summary()
        self.preview()

    def _details(self, text: str) -> None:
        self.details.configure(state="normal")
        self.details.delete("1.0", "end")
        self.details.insert("1.0", text)
        self.details.configure(state="disabled")

    def preview(self) -> None:
        if self.closed or self.cleanup_in_progress:
            return
        self.cleanup_button.state(["disabled"])
        if self.hardware is None:
            return
        generation, draft, hardware = self.state.generation, deepcopy(self.state.draft), self.hardware
        self.status.set("Preview pending…")
        if hasattr(self, "budget_meters"):
            if self.group_mode != draft["resources"]["residency"]:
                self._build_rows()
            for meters in self.budget_meters.values():
                for resource, (text, bar) in meters.items():
                    text.set(f"{resource} · Recalculating…")
                    bar.configure(value=0)
            for text in self.selected_models.values():
                text.set("Selection pending preview")
            self.summary_text.set("Recalculating current draft…")
            self.resource_text.set("Recalculating resource reserves and safety margin…")
            for tile in self.hardware_tiles.values():
                tile.set("Pending")

        def complete(value: Any, error: Exception | None) -> None:
            if self.closed or self.cleanup_in_progress or generation != self.state.generation:
                return
            if self._error(error):
                return
            preview, hardware_info = value
            if self.state.accept_preview(generation, preview):
                self._present_preview(preview, hardware_info)
                self.status.set("Preview ready; estimates, not live allocations. "
                                "Saved changes apply on next startup.")
                if preview.feasible and self.facade.cleanup_available:
                    self.cleanup_button.state(["!disabled"])

        def work() -> Any:
            preview = self.facade.preview_configuration(draft, hardware)
            try:
                hardware_info = self.facade.describe_hardware(hardware, draft)
            except ConfigurationError as exc:
                # Invalid draft/device is actionable, not an absent optional API.
                hardware_info = {"error": str(exc)}
            return preview, hardware_info

        self.worker.submit(work, complete)

    def _present_preview(self, preview: ConfigurationPreview, hardware_info: dict[str, Any]) -> None:
        self._hardware_summary(hardware_info, preview)
        self.summary_text.set(preview_text(preview))
        self._present_groups(preview, hardware_info)
        self._details(pprint.pformat(preview.to_dict(), sort_dicts=False)
                      + "\n\nHardware and authoritative budget:\n"
                      + pprint.pformat(hardware_info, sort_dicts=False)
                      + "\n\nPer-capability peak estimates:\n"
                      + pprint.pformat(hardware_info.get("portfolio_estimate", {}), sort_dicts=False)
                      + "\n\nHardware assumptions:\n"
                      + "\n".join(self.hardware.assumptions if self.hardware else ()))

    def _discard(self) -> bool:
        from tkinter import messagebox

        return not self.state.dirty or messagebox.askyesno(
            "Unsaved changes", "Discard unsaved configuration changes?", parent=self.root,
        )

    def load(self) -> None:
        from tkinter import filedialog

        if self.cleanup_in_progress:
            return
        if self.saving:
            self.status.set("Wait for the configuration save to finish before loading.")
            return
        if not self._discard() or self.cleanup_in_progress or self.closed:
            return
        path = filedialog.askopenfilename(parent=self.root, filetypes=[("JSON", "*.json")])
        if not path or self.cleanup_in_progress or self.closed:
            return
        generation = self.state.generation

        def complete(value: Any, error: Exception | None) -> None:
            if (self.closed or self.cleanup_in_progress or self.saving
                    or generation != self.state.generation or self._error(error)):
                return
            self.state.loaded(value)
            self._sync()
            self.preview()

        self.worker.submit(lambda: self.facade.load_configuration(path), complete)

    def refresh(self) -> None:
        if self.closed or self.cleanup_in_progress:
            return
        generation = self.state.generation

        def complete(value: Any, error: Exception | None) -> None:
            if (self.closed or self.cleanup_in_progress
                    or generation != self.state.generation or self._error(error)):
                return
            self.hardware = value
            self.state.edit(self.state.draft)  # Invalidate every old preview/action.
            self.preview()

        self.worker.submit(self.facade.probe_configuration_hardware, complete)

    def auto_configure(self) -> None:
        if self.closed or self.cleanup_in_progress or self.hardware is None or not self.state.draft:
            return
        generation, draft, hardware = self.state.generation, deepcopy(self.state.draft), self.hardware
        self.status.set("Auto configure running: resolving concrete models for every supported capability…")

        def complete(value: Any, error: Exception | None) -> None:
            if (self.closed or self.cleanup_in_progress
                    or generation != self.state.generation or self._error(error)):
                return
            if not value.feasible:
                message = preview_text(value)
                self.status.set(f"Auto configure failed: {message}")
                self._details(pprint.pformat(value.to_dict(), sort_dicts=False))
                return
            # Only display/return success when every implemented capability has a
            # concrete ID; unsupported roles correctly remain absent.
            expected = {
                role for role, capability in self.capability_options.items()
                if capability.get("supported")
            }
            actual = set(value.config.pipelines)
            if actual != expected:
                self.status.set(
                    "Auto configure failed: resolved capability set did not match the catalog."
                )
                return
            self.state.edit(value.config.to_dict())
            applied_generation = self.state.generation
            for role, (variable, mapping) in self.rows.items():
                selected = value.config.pipelines.get(role)
                if selected is None:
                    selected_label = next(
                        label for label, choice in mapping.items() if choice == "auto"
                    )
                else:
                    selected_label = next(
                        label for label, choice in mapping.items() if choice == selected
                    )
                variable.set(selected_label)
                self.row_selections[role] = selected_label
            self._sync()
            self.status.set(
                f"Auto configure complete: selected concrete pipelines for "
                f"{len(value.config.pipelines)} supported capabilities."
            )
            # The returned preview is already the authoritative result for exactly
            # these concrete selections; present it now instead of racing a second
            # background preview over the completion message.
            self.worker.submit(
                lambda: self.facade.describe_hardware(hardware, value.config),
                lambda info, failure: self._auto_configured(
                    value, info, failure, applied_generation,
                ),
            )

        self.worker.submit(lambda: self.facade.auto_configure(draft, hardware), complete)

    def _auto_configured(self, preview: ConfigurationPreview, info: Any,
                 error: Exception | None, generation: int) -> None:
        if (self.closed or self.cleanup_in_progress
            or generation != self.state.generation or self._error(error)):
            return
        self.state.accept_preview(self.state.generation, preview)
        self._present_preview(preview, info)

    def save(self) -> None:
        if (self.cleanup_in_progress or self.saving
            or self.hardware is None or self.state.path is None):
            return
        preview = self.state.preview
        if preview is None or not preview.feasible:
            self.status.set("Save blocked: wait for a feasible current preview.")
            return
        draft, hardware = deepcopy(self.state.draft), self.hardware
        path, revision = self.state.path, self.state.file_revision
        self.saving = True

        def complete(value: Any, error: Exception | None) -> None:
            self.saving = False
            if self.closed:
                return
            if self._error(error):
                return
            # Edits made while writing remain dirty, but the file baseline advances.
            self.state.saved = value.config.to_dict()
            self.state.file_revision = value.revision
            self._path_summary()
            self.status.set("Saved. Applies on next startup; no live configuration changed.")

        self.worker.submit(lambda: self.facade.save_configuration(
            path, draft, hardware, expected_revision=revision, preview=preview,
        ), complete)

    def _cleanup_controls(self, active: bool) -> None:
        self.cleanup_in_progress = active
        for control, idle_state in self.edit_controls:
            control.configure(state="disabled" if active else idle_state)
        preview = self.state.preview
        enabled = (not active and preview is not None and preview.feasible
                   and self.facade.cleanup_available)
        self.cleanup_button.state(["!disabled" if enabled else "disabled"])

    def cleanup(self) -> None:
        from tkinter import messagebox

        if (self.closed or self.cleanup_in_progress or self.saving or self.hardware is None
                or self.state.preview is None or not self.state.preview.feasible):
            return
        generation, draft, hardware = self.state.generation, deepcopy(self.state.draft), self.hardware

        def proposed(proposal: Any, error: Exception | None) -> None:
            if (self.closed or self.cleanup_in_progress or self.saving
                    or generation != self.state.generation or self.hardware is not hardware
                    or self._error(error)):
                return
            text = cleanup_text(proposal)
            self._details(text)
            # Tk modal dialogs pump events too. Freeze before opening confirmation and
            # invalidate all previously queued preview/load/auto/hardware completions.
            self.state.generation += 1
            cleanup_generation = self.state.generation
            self._cleanup_controls(True)

            def current() -> bool:
                return (not self.closed and self.cleanup_in_progress
                        and self.state.generation == cleanup_generation
                        and self.hardware is hardware and self.state.draft == draft)

            def finished(result: Any, failure: Exception | None) -> None:
                if self.closed:
                    return
                self._cleanup_controls(False)
                if not self._error(failure):
                    self._details(pprint.pformat(result))
                    self.status.set("Cleanup completed; inspect per-asset outcomes above.")

            def execute() -> Any:
                # Check at execution, not merely when the work was enqueued.
                if not current():
                    raise RuntimeError("Draft changed; preview cleanup again.")
                return self.facade.cleanup_unused_models(proposal, draft, hardware, confirmed=True)

            try:
                if not messagebox.askyesno("Delete unused models", text + "\n\nDelete these assets?",
                                          parent=self.root):
                    self._cleanup_controls(False)
                    self.status.set("Cleanup canceled; no assets deleted.")
                    return
                if not current():
                    self._cleanup_controls(False)
                    self.status.set("Draft changed; preview cleanup again.")
                    return
                self.status.set("Cleanup running; configuration changes and exit are locked.")
                self.worker.submit(execute, finished)
            except Exception as exc:
                self._cleanup_controls(False)
                self._error(exc)

        self.worker.submit(lambda: self.facade.preview_cleanup(draft, hardware), proposed)

    def close(self) -> None:
        if self.cleanup_in_progress:
            self.status.set("Cleanup running; wait for completion before closing.")
            return
        if self.saving:
            self.status.set("Wait for the configuration save to finish before closing.")
            return
        if self._discard() and not self.cleanup_in_progress:
            self.closed = True
            self.worker.close()
            self.root.destroy()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", help="Existing startup configuration path")
    args = parser.parse_args()
    import tkinter as tk

    root = tk.Tk()
    ConfigurationWindow(root, ConfigurationFacade(), args.config)
    root.mainloop()


if __name__ == "__main__":
    main()