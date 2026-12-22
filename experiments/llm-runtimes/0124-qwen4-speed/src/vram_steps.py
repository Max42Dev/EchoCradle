"""Chat and script speed of Qwen4 at different expert-cache sizes, one load (exp. 0124).

    ../../../.venv/Scripts/python.exe src/vram_steps.py
"""

from __future__ import annotations

import json
import time

from in_orchestrator import REPO, bench, game
from orchestrator.config import OrchestratorConfig
from orchestrator.orchestrator import ModelOrchestrator

QUESTIONS = ("What is the news around here?", "Who can repair the sluice gate?",
             "Tell me about the old lock keepers.")


def speeds(host) -> str:
    """Writing speed (tok/s) of three NPC answers and one script edit."""
    rates, tokens = [], []
    for question in QUESTIONS:
        timings = host.chat_round(game.npc_messages(question, "Day 1, 08:05", []),
                                  game.NPC_TOOLS, max_tokens=256, temperature=0.7)["timings"]
        rates.append(timings["predicted_per_second"])
        tokens.append(timings["prompt_per_second"])
    script = host.chat_round(game.script_messages(), None, max_tokens=700, temperature=0.2)
    return (f"chat writes {[round(x) for x in rates]} reads {[round(x) for x in tokens]}, "
            f"script writes {script['timings']['predicted_per_second']:.0f} tok/s")


def main() -> None:
    values = json.loads((REPO / "Unity/Assets/Data/OrchestratorGame.json").read_text("utf-8"))
    values["resources"].pop("vram_caps", None)  # The whole AI budget, to shrink from.
    orchestrator = ModelOrchestrator(config=OrchestratorConfig.from_dict(values))
    try:
        began = time.perf_counter()
        with orchestrator._admission.request("agentic") as host:
            full = host.vram_budget_gib
            print(f"loaded in {time.perf_counter() - began:.0f} s with {full:.1f} GiB, "
                  f"{bench.vram_mib()} MiB used", flush=True)
            speeds(host)  # Fills the cache with the game's experts.
            for budget in (full, 9.5, 6.8, full):
                step = time.perf_counter()
                now = host.resize_vram(budget - host.vram_budget_gib,
                                       22.5 - bench.vram_mib() / 1024)
                step = time.perf_counter() - step
                print(f"budget {now:.1f} GiB ({step:.2f} s), {bench.vram_mib()} MiB used: "
                      f"{speeds(host)}", flush=True)
    finally:
        orchestrator.stop()


if __name__ == "__main__":
    main()
