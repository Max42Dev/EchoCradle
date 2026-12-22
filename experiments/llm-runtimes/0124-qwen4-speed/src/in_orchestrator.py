"""Qwen4 through the real orchestrator with the game's settings (exp. 0124).

Loads Qwen4, runs the game's calls, then alternates with pictures the way the game does.

    ../../../.venv/Scripts/python.exe src/in_orchestrator.py [seconds between samples]
"""

from __future__ import annotations

import json
import logging
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parents[1]
REPO = HERE.parents[2]
sys.path[:0] = [str(REPO / "orchestrator"), str(Path(__file__).parent)]
import bench  # noqa: E402
import game_prompts as game  # noqa: E402
from orchestrator.config import OrchestratorConfig  # noqa: E402
from orchestrator.orchestrator import ModelOrchestrator  # noqa: E402

logging.basicConfig(level=logging.WARNING)


def step(name: str, work) -> object:
    began = time.perf_counter()
    try:
        result = work()
        note = str(result)[:160].replace("\n", " ")
    except Exception as error:  # noqa: BLE001 - a failure is a result
        result, note = None, f"FAILED {type(error).__name__}: {str(error)[:400]}"
    print(f"{name}: {time.perf_counter() - began:.1f} s | {bench.vram_mib()} MiB VRAM, "
          f"{bench.ram_available_gib():.1f} GiB RAM free | {note}", flush=True)
    return result


def npc(host, text: str, conversation: str) -> str:
    out = host.chat_round(game.npc_messages(text, "Day 1, 08:05", []), game.NPC_TOOLS,
                          max_tokens=256, temperature=0.7, conversation_id=conversation)
    timings = out["timings"] or {}
    return (f"read {timings.get('prompt_n')} (+{timings.get('cache_n')} kept) at "
            f"{timings.get('prompt_per_second')}, wrote {timings.get('predicted_n')} at "
            f"{timings.get('predicted_per_second')} tok/s: {out['text'][:60]}")


def main() -> None:
    config = OrchestratorConfig.from_dict(json.loads(
        (REPO / "Unity/Assets/Data/OrchestratorGame.json").read_text("utf-8")))
    orchestrator = ModelOrchestrator(config=config)
    chosen = orchestrator.resolved.selections["agentic"]
    print(chosen.adapter, chosen.adapter_options, chosen.workload_limits, chosen.peak_vram_gib,
          chosen.peak_ram_gib, sorted(orchestrator.resolved.selections), flush=True)
    admission = orchestrator._admission

    def text(work):
        with admission.request("agentic") as host:
            return work(host)
    try:
        step("load + first chat", lambda: text(lambda h: npc(h, "Who are you?", "mara")))
        step("same person again", lambda: text(lambda h: npc(h, "And the Third Lock?", "mara")))
        step("other person", lambda: text(lambda h: npc(h, "Seen my brother?", "tobin")))
        step("back to the first", lambda: text(lambda h: npc(h, "Teach me the bog.", "mara")))
        out = HERE / "results"
        picture = out / "chest.png"
        for number in (1, 2):
            step(f"picture {number}", lambda: orchestrator.generate_image(
                "a wooden treasure chest with brass bands, plain grey background", picture,
                seed=number))
            step("  loaded", lambda: orchestrator.residency()["loaded"])
            step("  chat", lambda: text(lambda h: npc(h, "Seen my brother?", "tobin")))
        step("object", lambda: orchestrator.generate_3d(
            picture, out / "chest.glb", seed=1, subject="object"))
        step("  loaded", lambda: orchestrator.residency()["loaded"])
        step("  chat", lambda: text(lambda h: npc(h, "Who are you?", "mara")))
    finally:
        orchestrator.stop()
        time.sleep(2)
        print("stopped:", bench.vram_mib(), "MiB VRAM", flush=True)


if __name__ == "__main__":
    main()
