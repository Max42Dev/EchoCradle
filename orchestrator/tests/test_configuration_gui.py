"""Headless GUI presentation/state/worker tests; never create a Tk window."""

from concurrent.futures import Future
from copy import deepcopy
from dataclasses import replace
from pathlib import Path
from threading import Event, get_ident
from typing import Any

import pytest

from orchestrator.config import OrchestratorConfig, ResourceConfig
from orchestrator.configuration import CleanupProposal, ConfigurationFacade, LoadedConfiguration
from orchestrator.configuration_gui import (
    ConfigurationWindow, DraftState, WorkerDispatch, choice_label, cleanup_text, preview_text,
)
from orchestrator.pipelines import PipelineCatalog
from orchestrator.resolution import HardwareSnapshot
from orchestrator.storage import CleanupAsset, CleanupPreview


def test_draft_unsaved_and_stale_previews(tmp_path: Path) -> None:
    state = DraftState()
    state.loaded(LoadedConfiguration(tmp_path / "config.json", OrchestratorConfig(), "missing"))
    assert not state.dirty
    generation = state.generation
    preview = ConfigurationFacade(PipelineCatalog([])).preview_configuration(
        state.draft, HardwareSnapshot(available_ram_gib=32),
    )
    assert state.accept_preview(generation, preview)
    draft = state.draft.copy()
    draft["pipelines"] = {"agentic": "manual-model"}
    state.edit(draft)
    assert state.dirty and state.preview is None
    assert not state.accept_preview(generation, preview)
    assert state.accept_preview(state.generation, preview)
    state.loaded(LoadedConfiguration(tmp_path / "config.json", OrchestratorConfig(), "next"))
    assert not state.dirty


def test_gui_automatic_choice_removes_pipeline_pin() -> None:
    window = headless_window()
    window.state = DraftState()
    window.state.edit(OrchestratorConfig(pipelines={"tts": "voice-model"}).to_dict())
    window.rows = {"tts": (Value(), {"Automatic (recommended)": "auto",
                                     "Voice model": "voice-model"})}
    window.rows["tts"][0].set("Automatic (recommended)")
    window.reserve = Value()
    window.reserve.set("5")
    window.residency = Value()
    window.residency.set("resident")
    window._path_summary = lambda: None
    window.preview = lambda: None

    window._edited()

    assert window.state.draft["pipelines"] == {}


def test_auto_configure_applies_concrete_pipelines_and_reports_failure(monkeypatch: Any) -> None:
    window = headless_window()
    window.hardware = HardwareSnapshot(available_ram_gib=32)
    window.state = DraftState()
    window.state.edit({"pipelines": {"agentic": "old-model"}})
    window.capability_options = {
        "agentic": {"supported": True}, "tts": {"supported": True},
        "image": {"supported": False},
    }
    window.rows = {
        "agentic": (Value(), {"Automatic": "auto", "New model": "new-model"}),
        "tts": (Value(), {"Automatic": "auto", "Voice model": "voice-model"}),
        "image": (Value(), {"Automatic": "auto"}),
    }
    window.row_selections = {}
    window.status = Value()
    window._sync = lambda: None
    window._present_preview = lambda preview, info: None
    window.facade = ConfigurationFacade(PipelineCatalog([
        PipelineCatalog.default().get("sensevoice-small:cpu"),
    ]))
    window.facade.describe_hardware = lambda hardware, draft: {"portfolio_estimate": {}}
    window.capability_options = {"agentic": {"supported": True}, "tts": {"supported": True}}
    queue: list[tuple[Any, Any]] = []
    def submit(self: Any, work: Any, done: Any) -> None:
        queue.append((work, done))

    window.worker = type("Dispatch", (), {"submit": submit})()
    concrete = OrchestratorConfig(pipelines={"agentic": "new-model", "tts": "voice-model"})
    result = type("Preview", (), {"feasible": True, "config": concrete})()
    monkeypatch.setattr("tkinter.messagebox.askyesno", lambda *args, **kwargs: True)

    window.auto_configure()
    assert "running" in window.status.get()
    _, complete = queue.pop()
    complete(result, None)
    assert window.state.draft["pipelines"] == dict(concrete.pipelines)
    assert window.rows["agentic"][0].get() == "New model"
    assert window.rows["tts"][0].get() == "Voice model"
    assert window.rows["image"][0].get() == "Automatic"
    assert "complete" in window.status.get()
    work, complete = queue.pop()
    complete(work(), None)

    window.state.edit({"pipelines": {"agentic": "old-model"}})
    failed = type("Preview", (), {
        "feasible": False, "errors": ({"message": "No pipeline"},),
        "to_dict": lambda self: {"errors": ["No pipeline"]},
    })()
    generation = window.state.generation
    window.auto_configure()
    _, complete = queue.pop()
    complete(failed, None)
    assert "failed" in window.status.get()
    assert window.state.draft["pipelines"] == {"agentic": "old-model"}


def test_choice_cpu_and_unknown_cost_labels() -> None:
    base = {"id": "actual-q4", "label": "Backend Q4", "peak_vram_gib": 0, "devices": ["cpu"]}
    assert "CPU-only" in choice_label(base)
    assert "Backend Q4" in choice_label(base)
    assert "actual-q4" in choice_label(base)
    assert choice_label({**base, "peak_vram_gib": None}).startswith("Unknown VRAM ·")


def test_preview_uses_shared_diagnostics() -> None:
    facade = ConfigurationFacade(PipelineCatalog([]))
    hardware = HardwareSnapshot(available_ram_gib=32)
    preview = facade.preview_configuration({}, hardware)
    text = preview_text(preview)
    assert "scheduling" in text and "scheduled RAM" in text
    assert "selected pipelines" in text
    assert "Unsupported" not in text
    invalid = facade.preview_configuration({"resources": {"residency": "bad"}}, hardware)
    assert "needs attention" in preview_text(invalid)
    assert "INVALID_CONFIGURATION" not in preview_text(invalid)


def test_worker_callbacks_only_on_draining_thread() -> None:
    worker = WorkerDispatch()
    main_thread = get_ident()
    finished = Event()
    threads: list[int] = []
    results: list[tuple[Any, Exception | None]] = []

    def work() -> int:
        threads.append(get_ident())
        return 7

    # Wait on the submitted future's completion, never sleep/poll a GUI.
    original_submit = worker._pool.submit
    futures: list[Future[Any]] = []

    def submit(function: Any) -> Future[Any]:
        future = original_submit(function)
        future.add_done_callback(lambda _: finished.set())
        futures.append(future)
        return future

    worker._pool.submit = submit
    try:
        worker.submit(work, lambda value, error: results.append((value, error)))
        assert finished.wait(3)
        assert not results
        worker.drain()
        assert results == [(7, None)]
        assert threads[0] != main_thread
    finally:
        worker.close()


def test_worker_error_and_close_suppress_callbacks() -> None:
    worker = WorkerDispatch()
    completed = Event()
    result: list[Exception | None] = []

    def fail() -> None:
        raise PermissionError("denied")

    worker.submit(fail, lambda value, error: result.append(error))
    # Executor shutdown waits for queued work; it does not create a Tk interpreter.
    worker._pool.shutdown(wait=True)
    worker.drain()
    assert isinstance(result[0], PermissionError)
    worker.close()
    worker._results.put((lambda *_: completed.set(), None, None))
    worker.drain()
    assert not completed.is_set()


def test_hardware_change_invalidates_old_preview() -> None:
    facade = ConfigurationFacade(PipelineCatalog([]))
    hardware = HardwareSnapshot(available_ram_gib=32, probed_at=1)
    first = facade.preview_configuration({}, hardware)
    second = facade.preview_configuration({}, replace(hardware, probed_at=2))
    assert first.hardware_revision != second.hardware_revision


class Value:
    def __init__(self) -> None:
        self.value = ""

    def set(self, value: str) -> None:
        self.value = value

    def get(self) -> str:
        return self.value


class Control:
    def __init__(self, state: str = "normal") -> None:
        self.current_state = state

    def configure(self, *, state: str) -> None:
        self.current_state = state

    def state(self, states: list[str]) -> None:
        self.current_state = "disabled" if states == ["disabled"] else "normal"


def headless_window() -> ConfigurationWindow:
    window = object.__new__(ConfigurationWindow)
    window.cleanup_in_progress = False
    window.closed = False
    window.saving = False
    window.suppress = False
    window.row_selections = {}
    window.edit_controls = [(Control(), "normal"), (Control("readonly"), "readonly")]
    window.cleanup_button = Control()
    window._details = lambda text: None
    return window


def test_hardware_and_configuration_preview_run_off_tk_thread() -> None:
    window = headless_window()
    window.hardware = HardwareSnapshot(available_ram_gib=32)
    window.state = DraftState()
    window.state.edit(OrchestratorConfig().to_dict())
    window.status = Value()
    window.worker = WorkerDispatch()
    main_thread = get_ident()
    calls: list[tuple[str, int]] = []
    facade = ConfigurationFacade(PipelineCatalog([]))

    class Facade:
        cleanup_available = False

        def preview_configuration(self, draft: Any, hardware: Any) -> Any:
            calls.append(("preview", get_ident()))
            return facade.preview_configuration(draft, hardware)

        def describe_hardware(self, snapshot: Any, draft: Any) -> Any:
            calls.append(("hardware", get_ident()))
            assert snapshot is window.hardware
            return facade.describe_hardware(snapshot, draft)

    window.facade = Facade()
    presented: list[Any] = []
    window._present_preview = lambda preview, info: presented.append((preview, info, get_ident()))
    try:
        window.preview()
        window.worker._pool.shutdown(wait=True)
        assert not presented
        window.worker.drain()
        assert [name for name, _ in calls] == ["preview", "hardware"]
        assert all(thread != main_thread for _, thread in calls)
        assert presented[0][1]["selected_device_id"] == "cpu"
        assert presented[0][2] == main_thread
    finally:
        window.worker.close()


def test_hardware_api_failure_is_reported_not_silently_optional() -> None:
    window = headless_window()
    window.hardware = HardwareSnapshot(available_ram_gib=32)
    window.state = DraftState()
    window.state.edit(OrchestratorConfig().to_dict())
    window.status = Value()
    window.facade = ConfigurationFacade(PipelineCatalog([]))
    queued: list[Any] = []
    window.worker = type("Dispatch", (), {"submit": lambda self, work, done:
                                        queued.append((work, done))})()

    def fail(snapshot: Any, draft: Any) -> Any:
        raise RuntimeError("hardware API failed")

    window.facade.describe_hardware = fail
    window.preview()
    work, done = queued.pop()
    with pytest.raises(RuntimeError, match="hardware API failed") as caught:
        work()
    done(None, caught.value)
    assert "hardware API failed" in window.status.get()
    assert window.state.preview is None


def test_unsaved_discard_and_exit_cancel(monkeypatch: Any) -> None:
    window = headless_window()
    window.root = object()
    window.state = DraftState()
    window.state.edit({"pipelines": {"tts": "manual-model"}})
    prompts: list[str] = []

    def cancel(title: str, message: str, **_: Any) -> bool:
        prompts.append(title)
        return False

    monkeypatch.setattr("tkinter.messagebox.askyesno", cancel)
    assert not window._discard()
    assert prompts == ["Unsaved changes"]
    window.state.saved = window.state.draft.copy()
    assert window._discard()
    assert len(prompts) == 1


def test_save_blocks_pending_invalid_and_loading_while_saving() -> None:
    window = headless_window()
    window.saving = False
    window.hardware = HardwareSnapshot(available_ram_gib=32)
    window.state = DraftState()
    window.state.path = Path("test.json")
    window.status = Value()
    window.save()
    assert "blocked" in window.status.value
    window.saving = True
    window.load()
    assert "Wait" in window.status.value


def cleanup_proposal() -> CleanupProposal:
    return CleanupProposal("confirmation", "unsaved-draft", "catalog", "hardware",
                           (("agentic", "selected"),), CleanupPreview(
                               "storage-token", "resolved", 1, ("selected",),
                               (CleanupAsset("unused-model", "weights.gguf", 1234, "owned"),),
                               (("selected", "protected"), ("loaded", "protected")),
                           ))


def test_cleanup_details_include_exact_bytes_paths_and_skipped() -> None:
    text = cleanup_text(cleanup_proposal())
    assert "current draft (not saved): unsaved-draft" in text
    assert "Reclaimable: 1,234 bytes" in text
    assert "unused-model — 1,234 bytes — weights.gguf" in text
    assert "selected: protected" in text and "loaded: protected" in text
    opaque = replace(cleanup_proposal(), storage_proposal=("injected", 123))
    assert "injected" in cleanup_text(opaque)
    empty = replace(cleanup_proposal(), storage_proposal=CleanupPreview(
        "token", "draft", 1, (), (), (),
    ))
    assert "Reclaimable: 0 bytes" in cleanup_text(empty)
    assert cleanup_text(empty).count("(none)") == 2


def test_cleanup_confirmation_uses_unsaved_draft_and_off_thread_dispatch(monkeypatch: Any) -> None:
    window = headless_window()
    window.root = object()
    window.hardware = HardwareSnapshot(available_ram_gib=32)
    window.facade = ConfigurationFacade(PipelineCatalog([
        PipelineCatalog.default().get("sensevoice-small:cpu"),
    ]))
    window.state = DraftState()
    window.state.loaded(LoadedConfiguration(Path("unsaved.json"), OrchestratorConfig(), "old"))
    window.state.edit(OrchestratorConfig(
        resources=ResourceConfig(game_vram_reserve_gib=4),
    ).to_dict())
    window.state.preview = window.facade.preview_configuration(window.state.draft, window.hardware)
    window.status = Value()
    details: list[str] = []
    window._details = details.append
    queued: list[tuple[Any, Any]] = []
    window.worker = type("Dispatch", (), {"submit": lambda self, work, done:
                                        queued.append((work, done))})()
    calls: list[Any] = []
    proposal = cleanup_proposal()

    def preview(draft: Any, hardware: Any) -> CleanupProposal:
        calls.append((draft, hardware))
        return proposal

    def execute(value: Any, draft: Any, hardware: Any, *, confirmed: bool) -> dict[str, int]:
        calls.append((value, draft, hardware, confirmed))
        return {"reclaimed_bytes": 1234}

    monkeypatch.setattr(window.facade, "preview_cleanup", preview)
    monkeypatch.setattr(window.facade, "cleanup_unused_models", execute)
    monkeypatch.setattr("tkinter.messagebox.askyesno", lambda *args, **kwargs: True)
    window.cleanup()
    assert not calls  # No storage operation happens on the Tk callback thread.
    work, done = queued.pop(0)
    done(work(), None)
    assert window.state.dirty and calls[0][0] == window.state.draft
    assert "weights.gguf" in details[0]
    work, done = queued.pop(0)
    done(work(), None)
    assert calls[1] == (proposal, window.state.draft, window.hardware, True)
    assert "completed" in window.status.value


def test_cleanup_canceled_or_edited_confirmation_does_not_dispatch_delete(monkeypatch: Any) -> None:
    window = headless_window()
    window.root = object()
    window.hardware = HardwareSnapshot(available_ram_gib=32)
    window.facade = ConfigurationFacade(PipelineCatalog([
        PipelineCatalog.default().get("sensevoice-small:cpu"),
    ]))
    window.state = DraftState()
    window.state.edit(OrchestratorConfig().to_dict())
    window.state.preview = window.facade.preview_configuration(window.state.draft, window.hardware)
    window.status = Value()
    window._details = lambda text: None
    queued: list[tuple[Any, Any]] = []
    window.worker = type("Dispatch", (), {"submit": lambda self, work, done:
                                        queued.append((work, done))})()
    monkeypatch.setattr("tkinter.messagebox.askyesno", lambda *args, **kwargs: False)
    window.cleanup()
    _, proposed = queued.pop()
    proposed(cleanup_proposal(), None)
    assert not queued

    def edit_during_modal(*args: Any, **kwargs: Any) -> bool:
        window.state.edit(window.state.draft)
        return True

    monkeypatch.setattr("tkinter.messagebox.askyesno", edit_during_modal)
    window.cleanup()
    _, proposed = queued.pop()
    proposed(cleanup_proposal(), None)
    assert not queued
    assert "Draft changed" in window.status.value


def cleanup_window(monkeypatch: Any) -> tuple[ConfigurationWindow, list[Any], list[Any]]:
    window = headless_window()
    window.root = object()
    window.hardware = HardwareSnapshot(available_ram_gib=32)
    window.facade = ConfigurationFacade(PipelineCatalog([
        PipelineCatalog.default().get("sensevoice-small:cpu"),
    ]))
    window.state = DraftState()
    window.state.loaded(LoadedConfiguration(Path("config.json"), OrchestratorConfig(), "old"))
    window.state.preview = window.facade.preview_configuration(window.state.draft, window.hardware)
    window.status = Value()
    window.path_text = Value()
    window.reserve = Value()
    window.residency = Value()
    selection = Value()
    window.rows = {"tts": (selection, {"Auto": "auto", "Candidate": "unused-model"})}
    window._sync()
    details: list[str] = []
    window._details = details.append
    queued: list[Any] = []
    window.worker = type("Dispatch", (), {"submit": lambda self, work, done:
                                        queued.append((work, done))})()
    calls: list[Any] = []
    monkeypatch.setattr(window.facade, "preview_cleanup", lambda *args: cleanup_proposal())

    def execute(proposal: Any, draft: Any, hardware: Any, *, confirmed: bool) -> dict[str, int]:
        calls.append((proposal, draft, hardware, confirmed))
        return {"reclaimed_bytes": 1234}

    monkeypatch.setattr(window.facade, "cleanup_unused_models", execute)
    monkeypatch.setattr("tkinter.messagebox.askyesno", lambda *args, **kwargs: True)
    return window, queued, calls


def accept_cleanup(window: ConfigurationWindow, queued: list[Any]) -> None:
    window.cleanup()
    work, done = queued.pop(0)
    done(work(), None)
    assert window.cleanup_in_progress
    assert "Cleanup running" in window.status.get()


def test_queued_cleanup_rejects_new_candidate_and_all_edit_actions(monkeypatch: Any) -> None:
    window, queued, calls = cleanup_window(monkeypatch)
    draft = deepcopy(window.state.draft)
    hardware = window.hardware
    path = window.state.path
    accept_cleanup(window, queued)
    generation = window.state.generation
    assert all(control.current_state == "disabled" for control, _ in window.edit_controls)
    assert window.cleanup_button.current_state == "disabled"

    def unexpected(*args: Any, **kwargs: Any) -> Any:
        pytest.fail("Locked action opened a dialog")

    monkeypatch.setattr("tkinter.messagebox.askyesno", unexpected)
    monkeypatch.setattr("tkinter.filedialog.askopenfilename", unexpected)
    window.rows["tts"][0].set("Candidate")
    window.reserve.set("99")
    window.residency.set("resident")
    window._edited()
    for action in (window.load, window.auto_configure, window.save, window.refresh,
                   window.preview, window.cleanup, window.close):
        action()
    assert window.rows["tts"][0].get() == "Auto"
    assert window.reserve.get() == str(draft["resources"]["game_vram_reserve_gib"])
    assert window.residency.get() == draft["resources"]["residency"]
    assert window.state.draft == draft
    assert window.state.generation == generation
    assert window.hardware is hardware and window.state.path == path
    assert not window.closed
    assert len(queued) == 1 and not calls

    work, done = queued.pop()
    result = work()
    assert window.cleanup_in_progress  # Remains locked until the GUI drains completion.
    done(result, None)
    assert len(calls) == 1 and calls[0][1] == draft
    assert not window.cleanup_in_progress
    assert "completed" in window.status.get()
    assert all(control.current_state == idle for control, idle in window.edit_controls)


@pytest.mark.parametrize("mutation", ["generation", "draft", "hardware"])
def test_cleanup_rechecks_identity_at_backend_entry(monkeypatch: Any, mutation: str) -> None:
    window, queued, calls = cleanup_window(monkeypatch)
    accept_cleanup(window, queued)
    if mutation == "generation":
        window.state.edit(window.state.draft)
    elif mutation == "draft":
        window.state.draft["pipelines"]["tts"] = "unused-model"
    else:
        window.hardware = replace(window.hardware, probed_at=123)
    work, done = queued.pop()
    with pytest.raises(RuntimeError, match="Draft changed") as caught:
        work()
    done(None, caught.value)
    assert not calls and not window.cleanup_in_progress
    assert "Failed" in window.status.get()
    assert all(control.current_state == idle for control, idle in window.edit_controls)


def test_cleanup_backend_error_restores_controls(monkeypatch: Any) -> None:
    window, queued, _ = cleanup_window(monkeypatch)
    accept_cleanup(window, queued)

    def fail(*args: Any, **kwargs: Any) -> None:
        raise PermissionError("busy file")

    monkeypatch.setattr(window.facade, "cleanup_unused_models", fail)
    work, done = queued.pop()
    with pytest.raises(PermissionError) as caught:
        work()
    done(None, caught.value)
    assert not window.cleanup_in_progress
    assert "busy file" in window.status.get()
    assert all(control.current_state == idle for control, idle in window.edit_controls)


@pytest.mark.parametrize("callback", ["preview", "refresh", "load", "auto_configure"])
@pytest.mark.parametrize("timing", ["modal", "running", "finished"])
def test_stale_callbacks_cannot_change_cleanup_state(
    monkeypatch: Any, callback: str, timing: str,
) -> None:
    window, queued, calls = cleanup_window(monkeypatch)
    monkeypatch.setattr("tkinter.filedialog.askopenfilename", lambda **kwargs: "other.json")
    getattr(window, callback)()
    _, stale = queued.pop()
    preview = window.state.preview
    draft = deepcopy(window.state.draft)
    hardware = window.hardware
    path = window.state.path
    value = {
        "preview": preview,
        "refresh": replace(hardware, probed_at=123),
        "load": LoadedConfiguration(Path("other.json"), OrchestratorConfig(), "new"),
        "auto_configure": preview,
    }[callback]

    def deliver() -> None:
        generation = window.state.generation
        status = window.status.get()
        stale(value, None)
        stale(None, RuntimeError("stale failure"))
        assert window.state.draft == draft and window.state.path == path
        assert window.state.generation == generation
        assert window.state.preview is preview and window.hardware is hardware
        assert window.status.get() == status

    def confirm(*args: Any, **kwargs: Any) -> bool:
        assert window.cleanup_in_progress
        if timing == "modal":
            deliver()
        return True

    monkeypatch.setattr("tkinter.messagebox.askyesno", confirm)
    accept_cleanup(window, queued)
    if timing == "running":
        deliver()
    work, done = queued.pop()
    done(work(), None)
    if timing == "finished":
        deliver()
    assert len(calls) == 1


@pytest.mark.parametrize("failure", ["cancel", "dialog", "submit"])
def test_cleanup_confirmation_failure_restores_controls(monkeypatch: Any, failure: str) -> None:
    window, queued, calls = cleanup_window(monkeypatch)
    window.cleanup()
    work, done = queued.pop()

    def confirm(*args: Any, **kwargs: Any) -> bool:
        assert window.cleanup_in_progress
        if failure == "dialog":
            raise RuntimeError("dialog unavailable")
        return failure != "cancel"

    def fail_submit(*args: Any) -> None:
        raise RuntimeError("worker unavailable")

    monkeypatch.setattr("tkinter.messagebox.askyesno", confirm)
    if failure == "submit":
        window.worker.submit = fail_submit
    done(work(), None)
    assert not window.cleanup_in_progress and not queued and not calls
    assert all(control.current_state == idle for control, idle in window.edit_controls)