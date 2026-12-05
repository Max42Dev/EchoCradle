r"""Live L4 check of image input and the per-model reasoning default through TextHost.

Loads Qwen4-35B-A3B exactly as the orchestrator does (catalog placement + vision
projector, the resolved 15.884 GiB VRAM budget) and runs, for reasoning omitted
(model default ``low``), ``off`` and ``high``:

* ``npc``      -- a short NPC dialogue line;
* ``describe`` -- describe the generated test scene (PNG image part);
* ``tool``     -- a tool round whose fake render tool returns a PNG;
* ``json``     -- a JSON-schema NPC card.

Records wall time, completion/reasoning tokens (from llama-server's responses),
answers, simple correctness checks and VRAM (nvidia-smi, sampled at 2 Hz). The
model store is used read-only; the server is always stopped on exit.

Run from orchestrator/ (the repo-root folder shadows the package):
  PYTHONPATH=. ../.venv/Scripts/python.exe \
      ../experiments/llm-runtimes/0117-qwen4-image-input/src/live_check.py
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import threading
import time
from pathlib import Path
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parent))
from test_images import render, scene  # noqa: E402

from orchestrator.catalog import Catalog  # noqa: E402
from orchestrator.hosts.text import TextHost  # noqa: E402
from orchestrator.runtimes import RuntimeCatalog  # noqa: E402
from orchestrator.store import InstalledModel  # noqa: E402

HERE = Path(__file__).resolve().parent.parent
RESULTS = HERE / "results"
MODELS = Path(os.environ["LOCALAPPDATA"]) / "EchoCradle" / "models"
BIN_DIR = MODELS / "runtime-llama.cpp-b13007-win-cuda-12.4-x64"
MODEL_ID = "qwen4-35b-a3b-ud-q4kxl"
#: The L4's resolved text budget with the visual stack reserved (exp. 0116).
VRAM_BUDGET_GIB = 15.884
MODES: tuple[str | None, ...] = (None, "off", "high")

NPC = [{"role": "system", "content": "You are Mara, a gruff blacksmith in the village of "
                                     "Echo Cradle. Answer in one short spoken sentence."},
       {"role": "user", "content": "Good morning! Do you have a sword for a new adventurer?"}]
DESCRIBE_TEXT = ("Describe this image in two sentences: name every shape with its colour, "
                 "and quote any text exactly.")
TOOL_TEXT = ("Render a preview of the prop 'crate_27' with the render_preview tool, then tell "
             "me in one sentence what object the render shows, its colour and the caption.")
CARD_SCHEMA = {
    "type": "object",
    "properties": {
        "name": {"type": "string"},
        "mood": {"type": "string", "enum": ["friendly", "neutral", "hostile"]},
        "greeting": {"type": "string"},
        "wares": {"type": "array", "items": {"type": "string"}, "maxItems": 4},
    },
    "required": ["name", "mood", "greeting", "wares"],
    "additionalProperties": False,
}
CARD = [{"role": "system", "content": "You write NPC cards for a fantasy RPG as JSON."},
        {"role": "user", "content": "Create the card for Mara, the gruff village blacksmith."}]


def vram_gib() -> float:
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,"
                          "nounits"], capture_output=True, text=True, check=True).stdout
    return int(out.strip().splitlines()[0]) / 1024


class Sampler(threading.Thread):
    def __init__(self) -> None:
        super().__init__(daemon=True)
        self.stop_event = threading.Event()
        self.peak = 0.0

    def run(self) -> None:
        while not self.stop_event.is_set():
            self.peak = max(self.peak, vram_gib())
            self.stop_event.wait(0.5)

    def take_peak(self) -> float:
        peak, self.peak = self.peak, 0.0
        return round(peak, 3)


class RenderTool:
    """A fake render tool: returns the RENDER 27 green-cube PNG as an image part."""

    def __init__(self, png: bytes) -> None:
        self.png = png
        self.calls: list[dict[str, Any]] = []

    def specs(self) -> list[dict[str, Any]]:
        return [{"type": "function", "function": {
            "name": "render_preview",
            "description": "Render a preview image of a prop and return it.",
            "parameters": {"type": "object", "properties": {
                "prop": {"type": "string", "description": "Prop identifier"}},
                "required": ["prop"], "additionalProperties": False}}}]

    def invoke(self, name: str, arguments: dict[str, Any]) -> Any:
        self.calls.append({"name": name, "arguments": arguments})
        return {"ok": True, "prop": arguments.get("prop"),
                "images": [{"type": "image", "data": self.png}]}


class Recorder:
    """Wraps TextHost._post to keep llama-server's usage of each completion."""

    def __init__(self, host: TextHost) -> None:
        self.responses: list[dict[str, Any]] = []
        original = host._post

        def post(path: str, payload: dict[str, Any], *args: Any, **kwargs: Any) -> Any:
            response = original(path, payload, *args, **kwargs)
            if path.endswith("/chat/completions"):
                message = response["choices"][0]["message"]
                self.responses.append({
                    "max_tokens": payload.get("max_tokens"),
                    "reasoning_budget_tokens": payload.get("reasoning_budget_tokens"),
                    "template": payload.get("chat_template_kwargs"),
                    "finish": response["choices"][0].get("finish_reason"),
                    "usage": response.get("usage"),
                    "reasoning_chars": len(message.get("reasoning_content") or ""),
                    "timings": {k: response.get("timings", {}).get(k) for k in
                                ("prompt_n", "prompt_ms", "predicted_n", "predicted_ms")},
                })
            return response

        host._post = post  # type: ignore[method-assign]

    def take(self) -> list[dict[str, Any]]:
        taken, self.responses = self.responses, []
        return taken


def check(case: str, answer: str) -> bool:
    text = answer.lower()
    if case == "describe":
        return all(word in text for word in ("red", "blue", "yellow")) and "echo cradle" in text
    if case == "tool":
        return ("green" in text and "render 27" in text
                and any(word in text for word in ("cube", "box", "crate", "block")))
    if case == "json":
        try:
            card = json.loads(answer)
        except ValueError:
            return False
        return set(card) == set(CARD_SCHEMA["properties"]) and bool(card["greeting"])
    return bool(answer.strip())


def run_case(host: TextHost, case: str, mode: str | None, images: dict[str, bytes]) -> Any:
    if case == "npc":
        return host.chat(NPC, max_tokens=96, reasoning=mode), None
    if case == "describe":
        messages = [{"role": "user", "content": [
            {"type": "text", "text": DESCRIBE_TEXT},
            {"type": "image", "data": images["scene"]}]}]
        return host.chat(messages, max_tokens=200, reasoning=mode), None
    if case == "tool":
        tool = RenderTool(images["render"])
        answer, calls = host.chat_with_tools([{"role": "user", "content": TOOL_TEXT}], tool,
                                             max_tokens=200, reasoning=mode)
        return answer, [{"name": c.name, "arguments": c.arguments} for c in calls]
    return host.chat(CARD, json_schema=CARD_SCHEMA, max_tokens=300, reasoning=mode), None


def main() -> None:
    RESULTS.mkdir(exist_ok=True)
    descriptor = Catalog.default().get(MODEL_ID)
    images = {"scene": scene(), "render": render()}
    (RESULTS / "live_scene.png").write_bytes(images["scene"])
    (RESULTS / "live_render.png").write_bytes(images["render"])
    host = TextHost(port=18118, runtime=RuntimeCatalog.default().get("llama.cpp"),
                    binary_dir=BIN_DIR, n_gpu_layers=99,
                    context=int(descriptor.params["context"]), provision_on_load=False,
                    main_gpu=0, placement=descriptor.placement, vram_budget_gib=VRAM_BUDGET_GIB)
    recorder = Recorder(host)
    report: dict[str, Any] = {"model": MODEL_ID, "vram_budget_gib": VRAM_BUDGET_GIB,
                              "vram_before_gib": round(vram_gib(), 3), "runs": []}
    sampler = Sampler()
    sampler.start()
    try:
        start = time.perf_counter()
        host.load(InstalledModel(descriptor, MODELS / MODEL_ID))
        report["load_s"] = round(time.perf_counter() - start, 1)
        report["server_args"] = list(host._process.args) if host._process else None
        report["vram_loaded_gib"] = round(vram_gib(), 3)
        report["vision"] = host.vision
        print(json.dumps({k: report[k] for k in ("load_s", "vram_loaded_gib", "vision")}),
              flush=True)
        # Warm-up (excluded): first image encode and first completion.
        run_case(host, "describe", "off", images)
        recorder.take()
        sampler.take_peak()
        for mode in MODES:
            for case in ("npc", "describe", "tool", "json"):
                began = time.perf_counter()
                try:
                    answer, calls = run_case(host, case, mode, images)
                    error = None
                except Exception as exc:  # noqa: BLE001 - record and continue
                    answer, calls, error = "", None, f"{type(exc).__name__}: {exc}"
                row = {"mode": mode or "default", "case": case,
                       "wall_s": round(time.perf_counter() - began, 2),
                       "ok": error is None and check(case, answer), "error": error,
                       "answer": answer[:600], "calls": calls,
                       "completions": recorder.take(), "vram_peak_gib": sampler.take_peak()}
                report["runs"].append(row)
                print(json.dumps({k: row[k] for k in ("mode", "case", "wall_s", "ok",
                                                      "vram_peak_gib")}
                                 | {"answer": answer[:160]}), flush=True)
        report["vram_end_gib"] = round(vram_gib(), 3)
    finally:
        host.unload()
        sampler.stop_event.set()
        (RESULTS / "live.json").write_text(json.dumps(report, indent=1), encoding="utf-8")


if __name__ == "__main__":
    main()
