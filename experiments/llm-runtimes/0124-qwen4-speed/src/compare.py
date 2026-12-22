"""One table over results/*.json: ``python src/compare.py [name ...]``."""

import json
import sys
from pathlib import Path

RESULTS = Path(__file__).resolve().parents[1] / "results"
TALK = ("npc_question", "npc_bargain", "narrator")


def main() -> None:
    paths = ([RESULTS / f"{n}.json" for n in sys.argv[1:]]
             or sorted(RESULTS.glob("*.json"), key=lambda p: p.stat().st_mtime))
    print("| Setup | Load s | VRAM peak MiB | RAM low GiB | First chat s | Prompt tok/s (chat) | "
          "Gen tok/s (chat) | Region JSON tok/s | Script edit tok/s | 9k / 22k prompt tok/s | "
          "Chat during authoring s | Quiz | Failed |")
    print("|" + " --- |" * 13)
    for path in paths:
        data = json.loads(path.read_text("utf-8"))
        rows = {r["step"]: r for r in data["rows"]}

        def rate(steps: tuple[str, ...], n: str, ms: str) -> str:
            used = [rows[s] for s in steps if s in rows]
            spent = sum(r[ms] for r in used)
            return f"{sum(r[n] for r in used) * 1000 / spent:.1f}" if spent else "-"

        def cell(step: str, key: str) -> object:
            return rows[step][key] if step in rows else "-"

        failed = [s for s, r in rows.items() if r["ok"] is False]
        failed += [f"{s}:CJK" for s, r in rows.items() if r["cjk"]]
        failed += [data["error"][:60]] if "error" in data else []
        print(f"| {data['name']} | {data.get('load_s')} | {data['vram_peak_mib']} | "
              f"{data['ram_low_gib']} | {cell('npc_first', 'answer_s')} | "
              f"{rate(TALK, 'prompt_n', 'prompt_ms')} | {rate(TALK, 'gen_n', 'gen_ms')} | "
              f"{cell('region_json', 'tg')} | {cell('script_edit', 'tg')} | "
              f"{cell('long_prompt_9k', 'pp')} / {cell('long_prompt_22k', 'pp')} | "
              f"{cell('npc_during_authoring', 'answer_s')} | {cell('quiz', 'right')} | "
              f"{', '.join(failed) or 'none'} |")


if __name__ == "__main__":
    main()
