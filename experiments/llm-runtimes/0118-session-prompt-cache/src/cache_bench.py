"""Does a one-shot request evict a long conversation's prompt cache? (exp. 0118)

Launches llama-server b13007 with Qwen4-35B-A3B exactly as TextHost does (plus
the variant flags of one configuration), grows a conversation to ~9k tokens,
then interleaves unrelated one-shot requests and measures what the next
conversation turn costs: wall time to the first token (``max_tokens`` 1, so
wall = queue + cache restore + prompt processing + one token), the tokens the
server re-processed (``timings.prompt_n``) and the reused prefix (``cache_n``).

Windows, stdlib only. The server is always killed on exit, including on errors.

    python src/cache_bench.py --name a_today
    python src/cache_bench.py --name b_nocache --oneshot-nocache
    python src/cache_bench.py --name c_two_slots --np 2 --ctx 65536 --route
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import re
import subprocess
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent.parent
REPO = HERE.parents[2]
RESULTS = HERE / "results"
MODELS = Path(os.environ["LOCALAPPDATA"]) / "EchoCradle" / "models"
BIN = MODELS / "runtime-llama.cpp-b13007-win-cuda-12.4-x64" / "llama-server.exe"
QWEN_DIR = MODELS / "qwen4-35b-a3b-ud-q4kxl"
QWEN = QWEN_DIR / "UD-Q4_K_XL" / "Qwen4-35B-A3B-UD-Q4_K_XL-00001-of-00002.gguf"
MMPROJ = QWEN_DIR / "mmproj-F16.gguf"
PORT = 18118
#: Reasoning off, Qwen4 sampling set "off" (catalog), deterministic enough.
OFF = {"chat_template_kwargs": {"reasoning_effort": "off", "enable_thinking": False},
       "temperature": 0.7, "top_p": 0.8, "top_k": 20, "min_p": 0, "presence_penalty": 1.5,
       "seed": 7}


def gpu_used_mib() -> int:
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used",
                          "--format=csv,noheader,nounits"],
                         capture_output=True, text=True, check=True).stdout
    return int(out.strip().splitlines()[0])


def gpu_busy() -> str | None:
    """Another llama-server, or more than the desktop's ~0.5 GiB in use (WDDM lists no
    per-process VRAM, so sibling workers show up only in memory.used)."""
    tasks = subprocess.run(["tasklist"], capture_output=True, text=True).stdout
    if "llama-server" in tasks:
        return "a llama-server is running"
    used = gpu_used_mib()
    return f"{used} MiB VRAM in use" if used > 1500 else None


def server_args(args: argparse.Namespace) -> list[str]:
    """TextHost._start_server's command line for Qwen4 on the L4, plus variants."""
    cmd = ["-m", str(QWEN), "--port", str(PORT), "-ngl", "99", "-c", str(args.ctx),
           "-np", str(args.np), "--reasoning-format", "deepseek",
           "--cache-ram", str(args.cache_ram), "--ctx-checkpoints", str(args.checkpoints),
           "--host", "127.0.0.1", "--jinja",
           "--fit", "off", "--n-cpu-moe", str(args.ncmoe),
           "--override-tensor", "per_layer_token_embd=CPU"]
    if not args.no_mmproj:
        cmd += ["--mmproj", str(MMPROJ), "--mmproj-offload", "--image-max-tokens", "2048"]
    if args.cms is not None:
        cmd += ["--checkpoint-min-step", str(args.cms)]
    return cmd + args.extra


def trim_working_set(pid: int) -> bool:
    """As TextHost does after a split load: mapped weight pages go to standby."""
    k32 = ctypes.WinDLL("kernel32", use_last_error=True)
    k32.OpenProcess.restype = ctypes.c_void_p
    handle = k32.OpenProcess(0x0100 | 0x0400, False, pid)
    if not handle:
        return False
    try:
        unlimited = ctypes.c_size_t(-1).value
        k32.SetProcessWorkingSetSize.argtypes = (ctypes.c_void_p, ctypes.c_size_t,
                                                 ctypes.c_size_t)
        return bool(k32.SetProcessWorkingSetSize(ctypes.c_void_p(handle), unlimited,
                                                 unlimited))
    finally:
        k32.CloseHandle(ctypes.c_void_p(handle))


def post(path: str, body: dict[str, Any], timeout: float = 900) -> dict[str, Any]:
    req = urllib.request.Request(f"http://127.0.0.1:{PORT}{path}",
                                 data=json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json"})
    t0 = time.perf_counter()
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            data = json.loads(r.read())
    except urllib.error.HTTPError as e:
        data = {"http_error": e.code, "body": e.read().decode(errors="replace")[:2000]}
    data["_wall_s"] = round(time.perf_counter() - t0, 3)
    return data


def get(path: str) -> Any:
    with urllib.request.urlopen(f"http://127.0.0.1:{PORT}{path}", timeout=10) as r:
        return json.loads(r.read())


# ---------------------------------------------------------------- workload
def corpus() -> list[str]:
    """Deterministic varied text: the repo's docs, paragraph chunks of ~5.5k chars."""
    text = "\n\n".join((REPO / "docs" / name).read_text(encoding="utf-8") for name in (
        "ORCHESTRATOR_SERVICE.md", "LOCAL_3D_ASSET_PLAN.md", "PIPELINE_ELIGIBILITY.md",
        "SERVICE_USAGE.md", "ORCHESTRATOR_CONFIGURATION.md"))
    chunks, current = [], ""
    for para in text.split("\n\n"):
        current += para + "\n\n"
        if len(current) > 5500:
            chunks.append(current)
            current = ""
    return chunks


class Conversation:
    """An NPC conversation: long briefing turns, then short dialogue turns."""

    def __init__(self, name: str, chunks: list[str], briefing_turns: int) -> None:
        self.name = name
        self.messages: list[dict[str, Any]] = [{"role": "system", "content": (
            f"You are {name}, the archivist of the Echo Cradle. You answer the player in "
            "character, briefly, using the documents they show you.")}]
        for i, chunk in enumerate(chunks[:briefing_turns]):
            self.messages.append({"role": "user", "content": f"Document {i + 1}:\n{chunk}\n"
                                                             "What matters most here?"})
            self.messages.append({"role": "assistant", "content": (
                f"Document {i + 1} is mostly about how the service keeps its promises: "
                "bounded inputs, explicit errors, and nothing left running.")})
        self.turn = 0

    def ask(self) -> list[dict[str, Any]]:
        self.turn += 1
        self.messages.append({"role": "user", "content": (
            f"(turn {self.turn}) Tell me again, in one sentence, what you think of "
            "document {n}, and whether I should trust the guild with it.".format(
                n=self.turn % 5 + 1))})
        return list(self.messages)

    def answered(self, text: str) -> None:
        # The reply as the game stores it (not the raw generated tokens).
        self.messages.append({"role": "assistant",
                              "content": text or "The archivist nods slowly."})


def one_shot(i: int, chunks: list[str]) -> list[dict[str, Any]]:
    """An unrelated ~1.5k-token task (item text / quest JSON style)."""
    return [{"role": "system", "content": "You write item descriptions for an RPG as JSON."},
            {"role": "user", "content": (f"Task {i}. Use this reference text only for tone:\n"
                                         f"{chunks[-1 - i][:5000]}\n"
                                         "Describe a rusty lantern in two sentences.")}]


def measure(label: str, messages: list[dict[str, Any]], *, max_tokens: int = 1,
            **extra: Any) -> dict[str, Any]:
    body = {"messages": messages, "max_tokens": max_tokens, **OFF, **extra}
    r = post("/v1/chat/completions", body)
    t = r.get("timings", {})
    row = {"step": label, "wall_s": r["_wall_s"], "prompt_n": t.get("prompt_n"),
           "cache_n": t.get("cache_n"), "prompt_ms": round(t.get("prompt_ms", 0)),
           "prompt_tokens": (r.get("usage") or {}).get("prompt_tokens"),
           "slot": extra.get("id_slot")}
    if "http_error" in r:
        row["error"] = r
    text = ""
    if "choices" in r:
        text = r["choices"][0]["message"].get("content") or ""
    row["_text"] = text
    print(json.dumps({k: v for k, v in row.items() if k != "_text"}), flush=True)
    return row


# ---------------------------------------------------------------- run
def run(args: argparse.Namespace) -> dict[str, Any]:
    chunks = corpus()
    conv = Conversation("Ilse", chunks, args.briefing)
    other = Conversation("Brann", chunks[args.briefing:], args.briefing_b)
    conv_extra: dict[str, Any] = {"id_slot": 0} if args.route else {}
    shot_extra: dict[str, Any] = {"id_slot": 1} if args.route else {}
    if args.oneshot_nocache:
        shot_extra["cache_prompt"] = False
    rows: list[dict[str, Any]] = []

    def turn(label: str, c: Conversation, **extra: Any) -> None:
        row = measure(label, c.ask(), **{**conv_extra, **extra})
        c.answered("I would trust the guild, but only with copies.")
        rows.append(row)

    def shot(label: str, i: int) -> None:
        rows.append(measure(label, one_shot(i, chunks), max_tokens=args.shot_tokens,
                            **shot_extra))

    turn("conv_cold", conv)              # ~9k-token prefill
    turn("conv_turn1", conv)             # normal turn: only new tokens?
    turn("conv_turn2", conv)
    turn("conv_turn3", conv)
    shot("oneshot1", 1)
    turn("conv_after_1shot", conv)       # KEY: after one one-shot
    turn("conv_turn5", conv)
    shot("oneshot2", 2)
    shot("oneshot3", 3)
    shot("oneshot4", 4)
    turn("conv_after_3shots", conv)      # KEY: after three one-shots
    if args.second_conversation:
        b_extra = {"id_slot": 0} if args.route else {}
        turn("convB_cold", other, **b_extra)   # a second NPC replaces the first
        turn("conv_after_convB", conv)         # KEY: restore conversation A
        turn("convB_again", other, **b_extra)
    return {"rows": rows}


def main() -> None:
    p = argparse.ArgumentParser()
    p.add_argument("--name", required=True)
    p.add_argument("--np", type=int, default=1)
    p.add_argument("--ctx", type=int, default=32768)
    p.add_argument("--ncmoe", type=int, default=20)
    p.add_argument("--cache-ram", type=int, default=1024)
    p.add_argument("--checkpoints", type=int, default=8)
    p.add_argument("--cms", type=int, default=None, help="--checkpoint-min-step")
    p.add_argument("--no-mmproj", action="store_true")
    p.add_argument("--route", action="store_true", help="id_slot 0 conversation, 1 one-shots")
    p.add_argument("--oneshot-nocache", action="store_true")
    p.add_argument("--briefing", type=int, default=6)
    p.add_argument("--briefing-b", type=int, default=4)
    p.add_argument("--shot-tokens", type=int, default=24)
    p.add_argument("--second-conversation", action="store_true")
    p.add_argument("extra", nargs="*", help="extra llama-server flags after --")
    args = p.parse_args()

    RESULTS.mkdir(exist_ok=True)
    busy = gpu_busy()
    if busy:
        raise SystemExit(f"GPU busy, not starting: {busy}")
    log = RESULTS / f"{args.name}.log"
    gpu0 = gpu_used_mib()
    cmd = [str(BIN), *server_args(args)]
    result: dict[str, Any] = {"name": args.name, "cmd": subprocess.list2cmdline(cmd),
                              "gpu_idle_mib": gpu0}
    with log.open("w", encoding="utf-8", errors="replace") as fh:
        proc = subprocess.Popen(cmd, cwd=str(BIN.parent), stdout=fh, stderr=subprocess.STDOUT)
        peak = [0]
        stop = threading.Event()

        def sample() -> None:
            while not stop.is_set() and proc.poll() is None:
                try:
                    peak[0] = max(peak[0], gpu_used_mib())
                except Exception:  # noqa: BLE001
                    pass
                time.sleep(0.5)

        threading.Thread(target=sample, daemon=True).start()
        try:
            t0 = time.perf_counter()
            while True:
                if proc.poll() is not None:
                    raise RuntimeError(f"llama-server exited with {proc.returncode}")
                try:
                    with urllib.request.urlopen(f"http://127.0.0.1:{PORT}/health",
                                                timeout=2) as r:
                        if r.status == 200:
                            break
                except (urllib.error.URLError, OSError):
                    pass
                if time.perf_counter() - t0 > 900:
                    raise RuntimeError("timeout waiting for health")
                time.sleep(0.5)
            result["load_s"] = round(time.perf_counter() - t0, 1)
            result["trimmed"] = trim_working_set(proc.pid)
            result["vram_loaded_gib"] = round((gpu_used_mib() - gpu0) / 1024, 3)
            result["slots"] = [{"id": s.get("id"), "n_ctx": s.get("n_ctx")} for s in get("/slots")]
            print(json.dumps({k: result[k] for k in ("load_s", "vram_loaded_gib", "slots")}))
            measure("warmup", [{"role": "user", "content": "Say hello."}], max_tokens=4,
                    **({"id_slot": 1} if args.route else {}))
            result.update(run(args))
            result["vram_end_gib"] = round((gpu_used_mib() - gpu0) / 1024, 3)
        finally:
            stop.set()
            if proc.poll() is None:
                proc.kill()
                proc.wait(timeout=60)
    result["vram_peak_gib"] = round((peak[0] - gpu0) / 1024, 3)
    text = log.read_text(encoding="utf-8", errors="replace")
    result["log"] = {pattern: len(re.findall(pattern, text)) for pattern in (
        "forcing full prompt re-processing", "restored context checkpoint",
        "created context checkpoint", "erased invalidated context checkpoint",
        "prompt cache update", "found better prompt", "saving prompt", "cache_prompt")}
    for row in result.get("rows", []):
        row.pop("_text", None)
    out = RESULTS / f"{args.name}.json"
    out.write_text(json.dumps(result, indent=2), encoding="utf-8")
    print(json.dumps({k: v for k, v in result.items() if k != "rows"}, indent=2))


if __name__ == "__main__":
    main()
