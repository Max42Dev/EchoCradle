"""Speed of Qwen4 on the game's own calls under different llama-server setups (exp. 0124).

Starts one llama-server with TextHost's flags plus a configuration's changes, runs the
suite of ``game_prompts.py`` and writes ``results/<name>.json``. Always kills its server.

    python src/bench.py --name baseline
    python src/bench.py --name cache --bin <dir> --ncmoe 40 -- --moe-cache-mib 4096
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import re
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

import game_prompts as game

HERE = Path(__file__).resolve().parents[1]
REPO = HERE.parents[2]
sys.path.insert(0, str(REPO / "orchestrator"))
from orchestrator.hosts.text import _memory_counters, _trim_working_set  # noqa: E402
from orchestrator.text_params import TextModelParams  # noqa: E402

LOCAL = Path(os.environ["LOCALAPPDATA"]) / "EchoCradle"
MODEL = LOCAL / "models" / "qwen4-35b-a3b-ud-q4kxl"
GGUF = MODEL / "UD-Q4_K_XL" / "Qwen4-35B-A3B-UD-Q4_K_XL-00001-of-00002.gguf"
CATALOG = json.loads((REPO / "orchestrator/orchestrator/catalog.json").read_text("utf-8"))
PARAMS = TextModelParams.parse(next(
    m for m in CATALOG["models"] if m["id"] == "qwen4-35b-a3b-ud-q4kxl")["params"])
PORT = 18124
TIMEOUT_S = 180
BASE = f"http://127.0.0.1:{PORT}"
CJK = re.compile(r"[\u3040-\u30ff\u3400-\u9fff\uac00-\ud7af]")


def vram_mib() -> int:
    return int(subprocess.run(
        ["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
        capture_output=True, text=True, check=True).stdout.split()[0])


def ram_available_gib() -> float:
    class Status(ctypes.Structure):
        _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong),
                    *((n, ctypes.c_ulonglong) for n in (
                        "total", "avail", "total_page", "avail_page", "total_virtual",
                        "avail_virtual", "avail_extended"))]
    status = Status(length=ctypes.sizeof(Status))
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status))
    return status.avail / 2 ** 30


def call(messages: list[dict[str, Any]], *, slot: int, max_tokens: int, reasoning: str = "low",
         temperature: float | None = None, tools: list[dict[str, Any]] | None = None,
         schema: dict[str, Any] | None = None, **extra: Any) -> dict[str, Any]:
    """One streamed request, built as TextHost builds it."""
    allowance = PARAMS.reasoning_allowance(reasoning)
    body: dict[str, Any] = {
        "messages": messages, "max_tokens": max_tokens + allowance, "stream": True, "seed": 7,
        "id_slot": slot, "chat_template_kwargs": PARAMS.template_kwargs(reasoning),
        **PARAMS.sampling(reasoning, temperature), **extra}
    if allowance:
        body["reasoning_budget_tokens"] = allowance
    if tools:
        body.update(tools=tools, tool_choice="auto")
    if schema:
        body["response_format"] = {"type": "json_schema", "json_schema": {
            "name": "response", "schema": schema, "strict": True}}
    request = urllib.request.Request(f"{BASE}/v1/chat/completions", json.dumps(body).encode(),
                                     {"Content-Type": "application/json"})
    out: dict[str, Any] = {"text": "", "reasoning": "", "calls": {}, "timings": {},
                           "first_s": None, "text_s": None, "finish": None}
    began = time.perf_counter()
    with urllib.request.urlopen(request, timeout=TIMEOUT_S) as response:
        for raw in response:
            line = raw.decode("utf-8").strip()
            if not line.startswith("data:") or line == "data: [DONE]":
                continue
            chunk = json.loads(line[5:])
            if "error" in chunk:
                raise RuntimeError(chunk["error"])
            now = time.perf_counter() - began
            out["timings"] = chunk.get("timings") or out["timings"]
            for choice in chunk.get("choices") or []:
                out["finish"] = choice.get("finish_reason") or out["finish"]
                delta = choice.get("delta") or {}
                if any(delta.get(k) for k in ("content", "reasoning_content", "tool_calls")):
                    out["first_s"] = out["first_s"] or now
                if delta.get("content"):
                    out["text_s"] = out["text_s"] or now
                    out["text"] += delta["content"]
                out["reasoning"] += delta.get("reasoning_content") or ""
                for part in delta.get("tool_calls") or []:
                    item = out["calls"].setdefault(part.get("index", 0),
                                                   {"id": "", "name": "", "arguments": ""})
                    function = part.get("function") or {}
                    item["id"] = part.get("id") or item["id"]
                    item["name"] = function.get("name") or item["name"]
                    item["arguments"] += function.get("arguments") or ""
    out["wall_s"] = time.perf_counter() - began
    return out


def warm_file_cache() -> None:
    """Read the weights once, so every setup starts with the same files in memory."""
    with GGUF.open("rb", buffering=0) as file:
        while file.read(16 << 20):
            pass


class Suite:
    def __init__(self) -> None:
        self.rows: list[dict[str, Any]] = []

    def add(self, step: str, rounds: list[dict[str, Any]], ok: bool | None = None,
            **extra: Any) -> None:
        def total(key: str) -> float:
            return sum(r["timings"].get(key) or 0 for r in rounds)
        text = " ".join(r["text"] for r in rounds)
        before = sum(r["wall_s"] for r in rounds[:-1])
        row = {
            "step": step, "ok": ok, "wall_s": round(sum(r["wall_s"] for r in rounds), 2),
            "first_s": round(rounds[0]["first_s"] or 0, 2),
            "answer_s": round(before + (rounds[-1]["text_s"] or 0), 2),
            "prompt_n": int(total("prompt_n")), "prompt_ms": round(total("prompt_ms")),
            "gen_n": int(total("predicted_n")), "gen_ms": round(total("predicted_ms")),
            "draft_n": int(total("draft_n")), "accepted_n": int(total("draft_n_accepted")),
            "cjk": bool(CJK.search(text)), **extra, "text": text,
            "reasoning": " ".join(r["reasoning"] for r in rounds)}
        row["pp"] = round(row["prompt_n"] * 1000 / row["prompt_ms"], 1) if row["prompt_ms"] else 0
        row["tg"] = round(row["gen_n"] * 1000 / row["gen_ms"], 1) if row["gen_ms"] else 0
        self.rows.append(row)
        print(json.dumps({k: v for k, v in row.items() if k not in ("text", "reasoning")}),
              flush=True)

    def tool_turn(self, messages: list[dict[str, Any]], tools: list[dict[str, Any]], slot: int,
                  temperature: float) -> list[dict[str, Any]]:
        """The host's tool loop: up to 4 rounds with canned engine results."""
        history, rounds = list(messages), []
        for _ in range(4):
            result = call(history, slot=slot, max_tokens=256, temperature=temperature, tools=tools)
            rounds.append(result)
            calls = [result["calls"][i] for i in sorted(result["calls"])]
            if not calls:
                break
            history.append({"role": "assistant", "content": result["text"] or None,
                            "reasoning_content": result["reasoning"],
                            "tool_calls": [{"id": c["id"], "type": "function", "function": {
                                "name": c["name"], "arguments": c["arguments"]}} for c in calls]})
            history += [{"role": "tool", "tool_call_id": c["id"],
                         "content": json.dumps(game.TOOL_RESULTS.get(c["name"], {"ok": False}))}
                        for c in calls]
        return rounds

    def chat(self, step: str, utterance: str, time_text: str, memories: list[str],
             tool: str | None = None, **extra: Any) -> None:
        rounds = self.tool_turn(game.npc_messages(utterance, time_text, memories),
                                game.NPC_TOOLS, 1, 0.7)
        used = [c["name"] for r in rounds for c in r["calls"].values()]
        self.add(step, rounds, bool(rounds[-1]["text"]) and (tool is None or tool in used),
                 tools=used, **extra)

    def structured(self, step: str, concept: str) -> None:
        try:
            result = call(game.region_messages(concept), slot=0, max_tokens=1536, temperature=0.7,
                          schema=game.REGION_SCHEMA)
        except RuntimeError as error:  # Strata refuses an answer that is not valid JSON
            self.rows.append({"step": step, "ok": False, "error": str(error)})
            print(step, error, flush=True)
            return
        try:
            ok = set(json.loads(result["text"])) == set(game.REGION_SCHEMA["properties"])
        except ValueError:
            ok = False
        self.add(step, [result], ok)

    def run(self, full: bool, sweep: bool) -> None:
        self.chat("npc_first", "Who are you, and what happened to the Third Lock?",
                  "Day 1, 08:05", [])
        self.chat("npc_question", "What do you know about the Verdigris Creep?", "Day 1, 08:10",
                  ["Aldric said 'Who are you' -> polite enough for a stranger"])
        self.chat("npc_bargain", "Give me your Brass Tooth and I will bring back your lost "
                  "escapement key. Deal?", "Day 1, 08:15",
                  ["Aldric said 'Who are you' -> polite enough for a stranger",
                   "Aldric said 'the Verdigris Creep?' -> he listens before he talks"],
                  "resolve_parley")
        rounds = self.tool_turn(game.narrator_messages(
            "I scrape the green crust off the dead tide-dial and try to wind it by hand."),
            game.NARRATOR_TOOLS, 2, 0.65)
        used = [c["name"] for r in rounds for c in r["calls"].values()]
        self.add("narrator", rounds, bool(used) and bool(rounds[-1]["text"]), tools=used)
        if sweep:
            self.script_edit()
            return
        self.structured("region_json", "the drowned lock-keepers' causeway, where the ninth "
                        "paddle still turns once a day (reached heading east)")
        self.script_edit()
        self.long_prompt("long_prompt_9k", 36000)
        if not full:
            return
        self.long_prompt("long_prompt_22k", 88000)
        self.parallel()
        self.quiz()

    def script_edit(self) -> None:
        """An object agent rewrites its own Blender script with a small change."""
        result = call(game.script_messages(), slot=0, max_tokens=1800, reasoning="off",
                      temperature=0.0)
        self.add("script_edit", [result], "0.24, 0.03" in result["text"]
                 and "brass)\nbox(\"lock_plate" not in result["text"])

    def long_prompt(self, step: str, chars: int, shift: int = 0) -> None:
        """An agent's long history: one fact hidden in the project's own documents."""
        text = "\n\n".join((REPO / "docs" / n).read_text("utf-8") for n in (
            "ORCHESTRATOR_SERVICE.md", "LOCAL_3D_ASSET_PLAN.md", "PIPELINE_ELIGIBILITY.md",
            "SERVICE_USAGE.md", "ORCHESTRATOR_CONFIGURATION.md"))
        text = (text[shift:] + text[:shift])[:chars]
        middle = len(text) // 2
        text = f"{text[:middle]}\n\nThe ferry to the ninth lock is named VERDANT-47.\n\n{text[middle:]}"
        result = call([{"role": "user", "content": f"{text}\n\nWhat is the ferry to the "
                                                   "ninth lock named? Answer with the name only."}],
                      slot=3, max_tokens=24, reasoning="off", temperature=0.0,
                      cache_prompt=False)
        self.add(step, [result], "VERDANT-47" in result["text"])

    def parallel(self) -> None:
        """The player talks while the next region is written in the background."""
        background: list[Any] = []

        def author() -> None:
            background.append(call(game.region_messages("the sunken bell-foundry to the north"),
                                   slot=0, max_tokens=500, reasoning="off", ignore_eos=True))
        thread = threading.Thread(target=author)
        thread.start()
        time.sleep(4)
        self.chat("npc_during_authoring", "Can you teach me to read the bog?", "Day 1, 08:40",
                  ["Aldric said 'Deal?' -> he keeps his word so far"])
        thread.join()
        self.add("authoring_during_chat", background)

    def quiz(self) -> None:
        rounds, right, wrong = [], 0, []
        for question, answers in game.QUIZ:
            result = call([{"role": "user", "content": f"{question} Think briefly, then finish "
                                                       "with a last line 'ANSWER: <answer>'."}],
                          slot=0, max_tokens=300, reasoning="off", temperature=0.0)
            rounds.append(result)
            last = result["text"].lower().rsplit("answer:", 1)[-1]
            if any(re.search(rf"(?<![\w:]){re.escape(a)}(?![\w:])", last) for a in answers):
                right += 1
            else:
                wrong.append(question[:40])
        self.add("quiz", rounds, right >= 9, right=right, wrong=wrong)

    def stress(self, count: int) -> None:
        """Different 22k prompts, to catch the reported long-prompt crash (#33871)."""
        for index in range(count):
            self.long_prompt(f"stress_{index}", 88000, shift=9000 * (index + 1))


def command(args: argparse.Namespace) -> list[str]:
    cmd = [str(next(args.bin.rglob("llama-server.exe"))), "-m", str(GGUF), "--port", str(PORT),
           "-ngl", "99", "-c", str(args.ctx), "-np", "5", "--kv-unified", "--no-cache-idle-slots",
           "--reasoning-format", "deepseek", "--cache-ram", "2048", "--ctx-checkpoints", "2",
           "--host", "127.0.0.1", "--jinja", "--fit", "off",
           "--override-tensor", "per_layer_token_embd=CPU",
           "--mmproj", str(MODEL / "mmproj-F16.gguf"), "--mmproj-offload",
           "--image-max-tokens", "2048", "--split-mode", "none", "--main-gpu", "0"]
    if args.ncmoe:
        cmd += ["--n-cpu-moe", str(args.ncmoe)]
    return cmd + args.extra


def attach(args: argparse.Namespace) -> None:
    """The same suite on a server that is already up; it is left running."""
    suite, peak, low_ram, stop = Suite(), [0], [ram_available_gib()], threading.Event()

    def sample() -> None:
        while not stop.wait(1.0):
            peak[0] = max(peak[0], vram_mib())
            low_ram[0] = min(low_ram[0], ram_available_gib())

    threading.Thread(target=sample, daemon=True).start()
    out: dict[str, Any] = {"name": args.name, "ram_before_gib": round(low_ram[0], 2)}
    try:
        suite.run(args.full, args.sweep)
        suite.stress(args.stress)
    except Exception as error:  # noqa: BLE001 - a crash is a result
        out["error"] = f"{type(error).__name__}: {error}"
        print(out["error"], flush=True)
    stop.set()
    out |= {"vram_peak_mib": peak[0], "ram_low_gib": round(low_ram[0], 2), "rows": suite.rows}
    (HERE / "results" / f"{args.name}.json").write_text(json.dumps(out, indent=1), "utf-8")
    print(f"peak {peak[0]} MiB (all programs), RAM free low {low_ram[0]:.2f} GiB")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--name", required=True)
    parser.add_argument("--bin", type=Path,
                        default=LOCAL / "models" / "runtime-llama.cpp-b13603-win-cuda-12.4-x64")
    parser.add_argument("--ncmoe", type=int, default=33)
    parser.add_argument("--ctx", type=int, default=32768)
    parser.add_argument("--no-trim", action="store_true")
    parser.add_argument("--full", action="store_true",
                        help="also the 22k prompt, chat beside authoring, and the quiz")
    parser.add_argument("--sweep", action="store_true",
                        help="only the chats and the script edit (~2 min), for flag sweeps")
    parser.add_argument("--stress", type=int, default=0, help="extra 22k prompts at the end")
    parser.add_argument("--attach", type=int, default=0, metavar="PID",
                        help="measure the server already running on the port (Strata)")
    parser.add_argument("extra", nargs="*")
    args = parser.parse_args()
    if args.attach:
        attach(args)
        return
    idle = vram_mib()
    if idle > 1500:
        raise SystemExit(f"GPU busy: {idle} MiB in use")
    warm_file_cache()
    results = HERE / "results"
    results.mkdir(exist_ok=True)
    cmd = command(args)
    suite = Suite()
    peak, low_ram, stop = [idle], [ram_available_gib()], threading.Event()
    out: dict[str, Any] = {"name": args.name, "cmd": subprocess.list2cmdline(cmd),
                           "ram_before_gib": round(low_ram[0], 2)}

    def sample() -> None:
        while not stop.wait(1.0):
            peak[0] = max(peak[0], vram_mib())
            low_ram[0] = min(low_ram[0], ram_available_gib())

    with (results / f"{args.name}.log").open("wb") as log:
        began = time.perf_counter()
        server = subprocess.Popen(cmd, stdout=log, stderr=subprocess.STDOUT)
        threading.Thread(target=sample, daemon=True).start()
        try:
            while True:
                if server.poll() is not None:
                    raise SystemExit(f"llama-server exited with {server.returncode}")
                try:
                    with urllib.request.urlopen(f"{BASE}/health", timeout=2) as r:
                        if r.status == 200:
                            break
                except (urllib.error.URLError, OSError):
                    time.sleep(0.25)
            out["load_s"] = round(time.perf_counter() - began, 1)
            out["vram_loaded_mib"] = vram_mib() - idle
            if not args.no_trim and "--load-mode" not in args.extra:
                _trim_working_set(server.pid)
            print(f"loaded in {out['load_s']} s, {out['vram_loaded_mib']} MiB", flush=True)
            suite.run(args.full, args.sweep)
            suite.stress(args.stress)
        except Exception as error:  # noqa: BLE001 - a crash is a result
            out["error"] = f"{type(error).__name__}: {error}; exit code {server.poll()}"
            print(out["error"], flush=True)
        finally:
            counters = _memory_counters(server.pid)
            out["working_set_gib"] = round(counters[0] / 2 ** 30, 2) if counters else None
            stop.set()
            server.kill()
            server.wait()
    out["vram_peak_mib"] = peak[0] - idle
    out["ram_low_gib"] = round(low_ram[0], 2)
    out["rows"] = suite.rows
    (results / f"{args.name}.json").write_text(json.dumps(out, indent=1), "utf-8")
    print(f"peak {out['vram_peak_mib']} MiB, RAM free low {out['ram_low_gib']} GiB")


if __name__ == "__main__":
    main()
