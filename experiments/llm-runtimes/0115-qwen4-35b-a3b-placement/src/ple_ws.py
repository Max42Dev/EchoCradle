"""Resident working set by backing file vs tokens processed (N=18, orchestrator flags).

Feeds the repo's own docs/ideas markdown (varied text, ~120k tokens) as prompts
and records how many pages of each GGUF split and of private memory are resident.
Split 2 holds only per_layer_token_embd, so its resident pages ARE the n-gram
table's page-cache working set.

    python src/ple_ws.py [--ncmoe 18] [--name ple_ws_n18] [-- extra llama-server args]
"""

from __future__ import annotations

import argparse
import json
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_config as rc  # noqa: E402
from ws_breakdown import breakdown  # noqa: E402

REPO = Path(__file__).resolve().parents[4]


def corpus_chunks(chars: int = 12000) -> list[str]:
    text = "\n\n".join(p.read_text(encoding="utf-8", errors="replace")
                       for d in ("docs", "ideas") for p in sorted((REPO / d).rglob("*.md")))
    return [text[i:i + chars] for i in range(0, len(text), chars)]


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--ncmoe", type=int, default=18)
    ap.add_argument("--name", default="ple_ws_n18")
    ap.add_argument("extra", nargs="*")
    a = ap.parse_args()
    args = ["-m", str(rc.QWEN), "--port", str(rc.PORT), "-ngl", "99", "-c", "16384", "-np", "1",
            "--reasoning-format", "deepseek", "--host", "127.0.0.1", "--jinja", "--fit", "off",
            "--n-cpu-moe", str(a.ncmoe), "--override-tensor", "per_layer_token_embd=CPU",
            *a.extra]
    res: dict = {"cmd": " ".join(args), "samples": []}
    try:
        with rc.Server(args, rc.RESULTS / f"{a.name}.log") as srv:
            res["load_s"] = srv.wait_healthy()
            time.sleep(2)
            res["after_load"] = {**breakdown(srv.proc.pid), **srv.snap()}
            rc.trim_working_set(srv.proc.pid)
            time.sleep(2)
            res["after_trim"] = {**breakdown(srv.proc.pid), **srv.snap()}
            tokens = 0
            for i, chunk in enumerate(corpus_chunks()):
                r = rc.chat([{"role": "user", "content": chunk + "\n\nSummarise in one line."}],
                            "off", max_tokens=1, cache_prompt=False)
                tokens += r.get("usage", {}).get("prompt_tokens", 0)
                if i % 4 == 3:
                    s = {"tokens": tokens, "pp_tps": round(r.get("timings", {}).get(
                        "prompt_per_second", 0), 1), **breakdown(srv.proc.pid), **srv.snap()}
                    res["samples"].append(s)
                    print(json.dumps(s), flush=True)
    except Exception as e:  # noqa: BLE001
        res["error"] = repr(e)
    finally:
        (rc.RESULTS / f"{a.name}.json").write_text(json.dumps(res, indent=1), encoding="utf-8")
        print(json.dumps({k: v for k, v in res.items() if k != "samples"}, indent=1))


if __name__ == "__main__":
    main()
