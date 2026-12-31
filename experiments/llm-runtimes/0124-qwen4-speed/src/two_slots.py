"""One chat alone, then a chat beside a long background text, on the running orchestrator.

Attaches to the standalone service (it must run the two-slot code and nothing else may use
it). About a minute once Qwen4 is loaded. Compare "alone" with the one-slot numbers in the
README (section 3).

    ../../../.venv/Scripts/python.exe src/two_slots.py [port]
"""

from __future__ import annotations

import sys
import threading
import time
from pathlib import Path

REPO = Path(__file__).resolve().parents[4]
sys.path[:0] = [str(REPO / "orchestrator"), str(Path(__file__).parent)]
import bench  # noqa: E402
import game_prompts as game  # noqa: E402
from orchestrator.client import ServiceClient  # noqa: E402
from orchestrator.service_token import read_token  # noqa: E402


def main() -> None:
    port = int(sys.argv[1]) if len(sys.argv) > 1 else 5010
    client = ServiceClient.attach(f"http://127.0.0.1:{port}", token=read_token(port))

    def ask(name: str, messages: list, tokens: int, priority: str) -> None:
        began = time.perf_counter()
        out = client.chat_round(messages, game.NPC_TOOLS, max_tokens=tokens, reasoning="off",
                                temperature=0.7, priority=priority)
        timings = out.timings or {}
        print(f"{name}: {time.perf_counter() - began:.1f} s, read {timings.get('prompt_n')} at "
              f"{timings.get('prompt_per_second')}, wrote {timings.get('predicted_n')} at "
              f"{timings.get('predicted_per_second')} tok/s, {bench.vram_mib()} MiB VRAM, "
              f"{bench.ram_available_gib():.1f} GiB RAM free", flush=True)

    def npc(text: str) -> list:
        return game.npc_messages(f"{text} Tell me the whole long story.", "Day 1, 08:05", [])

    try:
        ask("load + first chat", npc("Who are you?"), 60, "interactive")
        for text in ("What is the Third Lock?", "Seen my brother?", "Teach me the bog."):
            ask("alone", npc(text), 250, "interactive")
        ask("script alone", game.script_messages(), 500, "interactive")
        region = threading.Thread(target=ask, args=(
            "background region", game.region_messages("the sunken bell-foundry to the north"),
            1000, "background"))
        region.start()
        time.sleep(3)
        for text in ("Who built the locks?", "What do you fear?"):
            ask("beside it", npc(text), 150, "interactive")
        region.join()
        ask("alone again", npc("Where is the ferry?"), 250, "interactive")
    finally:
        client.close()


if __name__ == "__main__":
    main()
