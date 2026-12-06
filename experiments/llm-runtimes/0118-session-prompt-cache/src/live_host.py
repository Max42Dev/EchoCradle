"""Re-measure the implemented path: the orchestrator's TextHost, Qwen4, the L4 split.

Same workload as ``cache_bench.py`` (a ~9.5k-token conversation, one-shots in
between, a second conversation), but every call goes through
``TextHost.chat(..., conversation_id=...)`` with the flags TextHost builds, plus
functional checks of the other call shapes in both slots: streaming tool turn
with reasoning, JSON-schema one-shot, image one-shot. Reads the model store and
runtime only (no ModelStore, nothing written there). Run from ``orchestrator/``:

    ..\\.venv\\Scripts\\python.exe ..\\experiments\\llm-runtimes\\0118-session-prompt-cache\\src\\live_host.py
"""

from __future__ import annotations

import json
import os
import sys
import time
import urllib.request
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent
# This checkout's orchestrator, not whichever one the venv has installed.
sys.path[:0] = [str(HERE), str(HERE.parents[3] / "orchestrator"),
                str(HERE.parents[3] / "orchestrator" / "tests")]

from orchestrator.catalog import Catalog  # noqa: E402
from orchestrator.hosts.text import TextHost  # noqa: E402
from orchestrator.store import InstalledModel  # noqa: E402
from orchestrator.tools import ToolRegistry, ToolSpec  # noqa: E402
from cache_bench import Conversation, corpus, gpu_busy, gpu_used_mib, one_shot  # noqa: E402
from test_image_input import png  # noqa: E402

MODELS = Path(os.environ["LOCALAPPDATA"]) / "EchoCradle" / "models"
RUNTIME = MODELS / "runtime-llama.cpp-b13007-win-cuda-12.4-x64"
#: ai_vram_gib the resolver gives the agentic role on this L4 (staged residency).
BUDGET = 15.3765625
RESULTS = HERE.parent / "results"


class Weather:
    spec = ToolSpec(name="get_weather", description="Current weather of a city.",
                    parameters={"type": "object", "properties": {"city": {"type": "string"}},
                                "required": ["city"]})

    def invoke(self, arguments: dict) -> dict:
        return {"city": arguments.get("city"), "sky": "light rain", "celsius": 19}


def main() -> None:
    busy = gpu_busy()
    if busy:
        raise SystemExit(f"GPU busy, not starting: {busy}")
    model = Catalog.default().get("qwen4-35b-a3b-ud-q4kxl")
    host = TextHost(port=18119, binary_dir=RUNTIME, context=model.params["context"],
                    max_context=model.params["max_context"], provision_on_load=False,
                    main_gpu=0, placement=model.placement, vram_budget_gib=BUDGET)
    plan = model.placement.plan(BUDGET)
    gpu0 = gpu_used_mib()
    out: dict[str, Any] = {"plan": {"cpu_moe_layers": plan.cpu_moe_layers,
                                    "vram_gib": round(plan.vram_gib, 3),
                                    "ram_gib": round(plan.ram_gib, 3)}, "rows": []}
    t0 = time.perf_counter()
    host.load(InstalledModel(model, MODELS / model.id))
    out["load_s"] = round(time.perf_counter() - t0, 1)
    out["vram_loaded_gib"] = round((gpu_used_mib() - gpu0) / 1024, 3)
    import orchestrator  # noqa: PLC0415
    out["orchestrator"] = orchestrator.__file__
    print(json.dumps(out), flush=True)
    try:
        chunks = corpus()
        ilse = Conversation("Ilse", chunks, 6)
        brann = Conversation("Brann", chunks[6:], 4)

        def timed(step: str, call: Any) -> Any:
            start = time.perf_counter()
            result = call()
            row = {"step": step, "wall_s": round(time.perf_counter() - start, 3)}
            out["rows"].append(row)
            print(json.dumps(row), flush=True)
            return result

        def turn(step: str, convo: Conversation, conversation_id: str) -> None:
            timed(step, lambda: host.chat(convo.ask(), max_tokens=1, reasoning="off",
                                          conversation_id=conversation_id))
            convo.answered("I would trust the guild, but only with copies.")

        def shot(step: str, i: int) -> None:
            timed(step, lambda: host.chat(one_shot(i, chunks), max_tokens=24, reasoning="off"))

        timed("warmup", lambda: host.chat([{"role": "user", "content": "Say hello."}],
                                          max_tokens=4, reasoning="off"))
        turn("conv_cold", ilse, "npc.ilse")
        for i in range(1, 4):
            turn(f"conv_turn{i}", ilse, "npc.ilse")
        shot("oneshot1", 1)
        turn("conv_after_1shot", ilse, "npc.ilse")
        for i in range(2, 5):
            shot(f"oneshot{i}", i)
        turn("conv_after_3shots", ilse, "npc.ilse")
        turn("convB_cold", brann, "npc.brann")
        turn("conv_after_convB", ilse, "npc.ilse")
        turn("convB_again", brann, "npc.brann")

        # Functional checks: every call shape in both slots.
        registry = ToolRegistry()
        registry.register(Weather())
        messages = ilse.ask()[:-1] + [{"role": "user", "content": (
            "Before you answer: what is the weather in Lisbon right now? Use the tool.")}]
        text, calls = timed("conv_tool_turn_low", lambda: host.stream_chat_with_tools(
            messages, registry, max_tokens=200, reasoning="low", conversation_id="npc.ilse"))
        out["tool_turn"] = {"text": text[:300], "calls": [c.name for c in calls]}
        schema = {"type": "object", "properties": {"name": {"type": "string"},
                                                   "price": {"type": "integer"}},
                  "required": ["name", "price"], "additionalProperties": False}
        item = timed("oneshot_json", lambda: host.chat(
            [{"role": "user", "content": "Invent a lantern item for a shop."}],
            json_schema=schema, max_tokens=120, reasoning="off"))
        out["json"] = json.loads(item)
        seen = timed("oneshot_image", lambda: host.chat(
            [{"role": "user", "content": [{"type": "text", "text": "Describe this image in "
                                                                   "five words."},
                                          {"type": "image", "data": png(64, 48)}]}],
            max_tokens=40, reasoning="off"))
        out["image"] = seen
        turn("conv_after_checks", ilse, "npc.ilse")
        out["vram_end_gib"] = round((gpu_used_mib() - gpu0) / 1024, 3)
        with urllib.request.urlopen("http://127.0.0.1:18119/slots", timeout=10) as r:
            out["slots"] = [{"id": s.get("id"), "n_ctx": s.get("n_ctx")}
                            for s in json.loads(r.read())]
    finally:
        host.unload()
    RESULTS.mkdir(exist_ok=True)
    (RESULTS / "live_host.json").write_text(json.dumps(out, indent=2), encoding="utf-8")
    print(json.dumps({k: v for k, v in out.items() if k != "rows"}, indent=2))


if __name__ == "__main__":
    main()
