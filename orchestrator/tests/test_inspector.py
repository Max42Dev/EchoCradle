"""The inspector's picture, built without a window."""

import json
import os
import subprocess
import sys
from pathlib import Path
from typing import Any

import pytest

from orchestrator import inspector, usage
from orchestrator.inspector import NoOrchestrator, build, hint, look, model_name, title
from orchestrator.service_token import inspectable, write_inspect_token

KINDS = {"agentic": "text", "tts": "tts", "image": "image", "object_3d": "image_to_3d",
         "animation": "animate_3d"}


def job(name: str, role: str, state: str, place: str | None = None, **more: Any) -> dict[str, Any]:
    return {"id": name, "kind": KINDS[role], "role": role, "priority": "blocking", "state": state,
            "stopping": False, "from_friend": False, "loading": False, "place": place,
            "seconds": 3.2, "wait": None, "ref": name, "task": None, "conversation": None,
            "spoken": None, **more}


def model(role: str, name: str, vram: float, ram: float, **more: Any) -> dict[str, Any]:
    return {"role": role, "model": name, "loading": False, "vram_gib": vram, "ram_gib": ram,
            "measured": True, "slots": 1, **more}


def view(*jobs: dict[str, Any]) -> dict[str, Any]:
    return {
        "state": "ready", "running": {"agentic": 1}, "jobs": list(jobs),
        "machine": {"gpu": "NVIDIA L4", "vram": {"total_gib": 22.5, "limit_gib": 15.8},
                    "ram": {"total_gib": 30.8, "limit_gib": 25.1}, "models": [
                        model("agentic", "qwen4-35b:cuda", 12.4, 13.9, slots=2),
                        model("tts", "kokoro-en:cpu", 0.0, 0.35, measured=False)]},
        "places": [{"name": "Anna", "kind": "friend", "reachable": True,
                    "running": {"object_3d": 3}, "machine": {
                        "gpu": "RTX 4080", "vram": {"total_gib": 16.0, "limit_gib": 10.4},
                        "ram": {"total_gib": 32.0, "limit_gib": 24.0},
                        "models": [model("object_3d", "dust-4b:cuda", 5.2, 1.4, slots=5)]}}]}


def spot(picture: inspector.Picture, key: str) -> tuple[float, float, float, float]:
    return next(entry[:4] for entry in picture.spots if entry[4] == key)


def test_running_jobs_are_at_the_bottom_and_the_next_one_above_them() -> None:
    picture = build(view(job("next", "image", "queued"), job("last", "image", "queued"),
                         job("old", "agentic", "running"), job("new", "tts", "running")),
                    height=900)
    tops = {name: spot(picture, f"job|{name}")[1] for name in ("last", "next", "old", "new")}
    assert tops["last"] < tops["next"] < tops["old"] < tops["new"]
    assert spot(picture, "job|new")[3] == pytest.approx(picture.height - inspector.MARGIN)


def test_memory_is_drawn_to_scale_from_the_bottom() -> None:
    picture = build(view())
    qwen = spot(picture, "model||agentic")
    dust = spot(picture, "model|Anna|object_3d")
    assert (qwen[3] - qwen[1]) / (dust[3] - dust[1]) == pytest.approx(12.4 / 5.2)
    boxes = [s.points for s in picture.shapes if s.fill == inspector.TOTAL]
    assert [round((y1 - y0) / inspector.GIB, 1) for _, y0, _, y1 in boxes] == [
        22.5, 30.8, 16.0, 32.0]


def test_each_job_has_a_line_to_its_model_or_its_pc() -> None:
    picture = build(view(job("chest", "object_3d", "running", "Anna"),
                         job("walk", "animation", "queued", "Anna"),
                         job("hello", "tts", "running")))
    ends = [shape.points[-2:] for shape in picture.shapes if shape.kind == "curve"]
    assert len(ends) == 3
    dust = spot(picture, "model|Anna|object_3d")
    assert any(x == dust[0] and dust[1] <= y <= dust[3] for x, y in ends)
    assert any("not loaded: animations" == shape.text for shape in picture.shapes)


def test_a_model_names_its_jobs_and_those_of_its_own_pc() -> None:
    shown = view(job("old-chest-mesh", "object_3d", "running", "Anna"),
                 job("barrel-mesh", "object_3d", "queued", "Anna"))
    lines = hint(shown, build(shown), "model|Anna|object_3d")
    assert "Running now: 3 of 5" in lines
    assert "  Object: old chest, 3 s" in lines and "  2 of that PC's own" in lines
    assert "  Object: barrel" in lines


def test_what_does_not_belong_to_the_spot_under_the_mouse_is_faded() -> None:
    shown = view(job("talk", "agentic", "running"), job("chest", "object_3d", "running", "Anna"))
    plain, focused = build(shown), build(shown, focus="model||agentic")

    def outline(picture: inspector.Picture, key: str) -> str:
        box = spot(picture, key)
        return next(s.outline for s in picture.shapes if s.kind == "box" and s.points[:2] == box[:2])

    assert outline(focused, "job|talk") == outline(plain, "job|talk")
    assert outline(focused, "job|chest") != outline(plain, "job|chest")
    build(shown, focus="job|gone")  # It ended since the last answer.


def test_a_long_queue_shows_the_next_jobs_and_counts_the_others() -> None:
    picture = build(view(*(job(f"j{i}", "image", "queued") for i in range(100))), height=700)
    shown = [entry for entry in picture.spots if entry[4].startswith("job|")]
    assert 3 < len(shown) < 20 and shown[0][4] == "job|j0"
    assert any(s.text == f"and {100 - len(shown)} more behind them" for s in picture.shapes)
    assert min(entry[1] for entry in shown) > inspector.MARGIN + 30


def test_a_pc_without_figures_is_still_there() -> None:
    shown = view(job("walk", "animation", "queued", "Anna"))
    shown["machine"] = None
    shown["state"] = "starting"
    shown["places"][0].update(machine=None, reachable=False, running={})
    words = [shape.text for shape in build(shown).shapes]
    assert "starting" in words and "connected friend, does not answer" in words


def test_names() -> None:
    assert model_name("qwen4-35b-a3b-ud-q4kxl:cuda") == "Qwen4"
    assert title(job("old-tavern-picture", "image", "queued")) == "Picture: old tavern"
    assert title(job("", "agentic", "running", ref=None, priority="interactive",
                     conversation="npc:mira")) == "Talk: npc mira"
    assert title(job("", "tts", "running", ref=None, spoken="Welcome!")) == "Speak: Welcome!"
    assert title(job("", "agentic", "queued", ref=None, task="1234/people")) == "Write: people"


def test_services_are_found_by_their_files(tmp_path: Path, monkeypatch: Any) -> None:
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    with pytest.raises(NoOrchestrator, match="No orchestrator is running"):
        look(None)
    ended = subprocess.Popen([sys.executable, "-c", ""])
    ended.wait()
    dead = tmp_path / "inspect-5.json"
    dead.write_text(json.dumps({"port": 5, "pid": ended.pid, "token": "x"}))
    del ended  # Its handle would keep the process known to Windows.
    assert inspectable() == []
    write_inspect_token(6, "secret")
    assert [(one.port, one.token) for one in inspectable()] == [(6, "secret")]
    assert not dead.exists()


def test_a_tree_has_all_descendants() -> None:
    assert usage.descendants((1, 9), {1: 0, 2: 1, 3: 2, 4: 0}) == {1, 2, 3}


@pytest.mark.skipif(sys.platform != "win32", reason="Windows figures")
def test_this_process_is_measured() -> None:
    found = usage.measure({"me": (os.getpid(),), "nobody": ()})
    assert set(found) == {"me"} and 0.001 < found["me"].ram_gib < 50
