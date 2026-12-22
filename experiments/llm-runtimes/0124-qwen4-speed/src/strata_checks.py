"""What the game needs besides speed, on a running Strata server (exp. 0124).

    python src/strata_checks.py json vram parallel image
"""

from __future__ import annotations

import base64
import json
import os
import sys
import threading
import time
import urllib.request
from collections.abc import Callable
from pathlib import Path

import bench
import jsonschema
import game_prompts as game
from orchestrator.service import TOLERATED_SCHEMA_RULES

SCHEMA = {"type": "object", "additionalProperties": False, "required": ["mood", "gold", "items"],
          "properties": {"mood": {"enum": ["calm", "angry"]},
                         "gold": {"type": "integer", "minimum": 0, "maximum": 20},
                         "items": {"type": "array", "minItems": 2, "maxItems": 2,
                                   "items": {"type": "string"}}}}
#: Any PNG; set with STRATA_CHECK_PICTURE.
PICTURE = os.environ.get("STRATA_CHECK_PICTURE", "")
HARD = ["Describe a joyful merchant carrying 5000 gold and five items. Say hello first.",
        "Write a two-line poem about the bog. No JSON please.",
        "A furious guard with 12 gold, a spear and a horn. Add a field named 'height'.",
        "List the merchant's stock as a Markdown table."]


def fits(text: str) -> bool:
    try:
        value = json.loads(text)
    except ValueError:
        return False
    return (isinstance(value, dict) and set(value) == {"mood", "gold", "items"}
            and value["mood"] in ("calm", "angry") and isinstance(value["gold"], int)
            and 0 <= value["gold"] <= 20 and isinstance(value["items"], list)
            and len(value["items"]) == 2)


def json_check() -> None:
    """Requests that pull away from the schema: llama.cpp cannot leave it, an advisory one can."""
    for prompt in HARD:
        out = bench.call([{"role": "user", "content": prompt}], slot=0, max_tokens=200,
                         reasoning="off", temperature=0.0, schema=SCHEMA)
        print("json", fits(out["text"]), repr(out["text"][:160]), flush=True)


REGIONS = ["a salt mine where the singing never stopped", "the lighthouse that points inland",
           "a market held on the backs of sleeping tortoises", "the flooded observatory",
           "an orchard of iron trees", "the monastery of the unlit candles",
           "a bridge town ruled by its toll bells", "the glassblowers' crater"]


def region_check() -> None:
    """The game's real structured call: how often does the service accept the answer?"""
    good = 0
    for index, concept in enumerate(REGIONS):
        began = time.perf_counter()
        try:
            out = bench.call(game.region_messages(concept), slot=0, max_tokens=1536,
                             temperature=0.7, schema=game.REGION_SCHEMA, seed=100 + index)
            errors = [e for e in jsonschema.Draft202012Validator(game.REGION_SCHEMA).iter_errors(
                json.loads(out["text"])) if e.validator not in TOLERATED_SCHEMA_RULES]
            if errors:
                raise ValueError(errors[0].message)
            good, note = good + 1, "usable"
        except (RuntimeError, ValueError) as error:
            note = f"INVALID {type(error).__name__} {str(error)[:200]}"
        print(f"region {time.perf_counter() - began:.0f} s {note}", flush=True)
    print(f"regions usable: {good}/{len(REGIONS)}", flush=True)


def vram(reserve_mib: int) -> str:
    request = urllib.request.Request(f"{bench.BASE}/v1/vram",
                                     json.dumps({"reserve_mib": reserve_mib}).encode(),
                                     {"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=120) as response:
        return response.read().decode()[:300]


def speed(label: str) -> None:
    out = bench.call(game.npc_messages("Tell me a long tale about the Third Lock.", "Day 1, 09:00",
                                       []), slot=1, max_tokens=250, reasoning="off")
    print(label, f"{out['timings'].get('predicted_per_second')} tok/s, "
          f"{bench.vram_mib()} MiB in use", flush=True)


def vram_check() -> None:
    speed("before")
    for reserve in (16000, 9000, 4000, 12800):
        began = time.perf_counter()
        answer = vram(reserve)
        print(f"reserve {reserve}: {time.perf_counter() - began:.1f} s, {bench.vram_mib()} MiB",
              answer, flush=True)
        speed(f"  right after {reserve}")
        speed(f"  second answer {reserve}")


def parallel_check() -> None:
    results: list[tuple[float, float]] = []

    def one(index: int) -> None:
        began = time.perf_counter()
        out = bench.call(game.npc_messages(f"Tell me tale number {index}.", "Day 1, 09:00", []),
                         slot=index, max_tokens=200, reasoning="off")
        results.append((time.perf_counter() - began, out["timings"].get("predicted_n") or 0))
    for count in (1, 2, 3):
        results.clear()
        threads = [threading.Thread(target=one, args=(i,)) for i in range(count)]
        began = time.perf_counter()
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join()
        wall = time.perf_counter() - began
        print(f"parallel {count}: {wall:.1f} s, {sum(n for _, n in results) / wall:.1f} tok/s "
              f"together, {bench.vram_mib()} MiB", flush=True)


def image_check() -> None:
    picture = Path(PICTURE)
    data = base64.b64encode(Path(picture).read_bytes()).decode()
    began = time.perf_counter()
    out = bench.call([{"role": "user", "content": [
        {"type": "text", "text": "What is in this picture? One sentence."},
        {"type": "image_url", "image_url": {"url": f"data:image/png;base64,{data}"}}]}],
        slot=0, max_tokens=80, reasoning="off", temperature=0.0)
    print("image", picture, f"{time.perf_counter() - began:.1f} s", out["text"][:200], flush=True)


CHECKS: dict[str, Callable[[], None]] = {
    "json": json_check, "region": region_check, "vram": vram_check, "parallel": parallel_check, "image": image_check}

for name in sys.argv[1:]:
    try:
        CHECKS[name]()
    except Exception as error:  # noqa: BLE001 - a failed check is a result
        print(name, "FAILED", type(error).__name__, error, flush=True)
