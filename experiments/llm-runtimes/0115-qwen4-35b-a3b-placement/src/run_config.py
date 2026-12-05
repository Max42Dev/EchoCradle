"""Launch one llama-server configuration, measure memory/speed, run checks, kill it.

Windows only (ctypes for process memory). Stdlib only. The server is always
killed on exit, including on errors and Ctrl+C.

Examples (cwd = this experiment folder):
    python src/run_config.py --name base_n40_c16k --ncmoe 40 --ctx 16384
    python src/run_config.py --name split_n19 --ncmoe 19 --bench --checks
    python src/run_config.py --name vision --ncmoe 19 --mmproj --vision
    python src/run_config.py --name granite --model granite --ctx 8192 --granite
"""

from __future__ import annotations

import argparse
import base64
import ctypes
import ctypes.wintypes as wt
import json
import os
import struct
import subprocess
import threading
import time
import urllib.error
import urllib.request
import zlib
from pathlib import Path
from typing import Any

HERE = Path(__file__).resolve().parent.parent
RESULTS = HERE / "results"
MODELS = Path(os.environ["LOCALAPPDATA"]) / "EchoCradle" / "models"
BIN = MODELS / "runtime-llama.cpp-b13007-win-cuda-12.4-x64" / "llama-server.exe"
QWEN = MODELS / "qwen4-35b-a3b-ud-q4kxl" / "UD-Q4_K_XL" / \
    "Qwen4-35B-A3B-UD-Q4_K_XL-00001-of-00002.gguf"
MMPROJ = MODELS / "qwen4-35b-a3b-ud-q4kxl" / "mmproj-F16.gguf"
GRANITE = MODELS / "granite-4.2-8b-q4km"
PORT = 18115
MIB = 1024 ** 2
GIB = 1024 ** 3

OFF_WITH_ENABLE_THINKING_FALSE = True

SAMPLING_OFF = {"temperature": 0.7, "top_p": 0.8, "top_k": 20, "min_p": 0,
                "presence_penalty": 1.5}
SAMPLING_ON = {"temperature": 1.0, "top_p": 0.95, "top_k": 20, "min_p": 0,
               "presence_penalty": 0}


# ---------------------------------------------------------------- memory probes
class _PMC(ctypes.Structure):
    _fields_ = [("cb", wt.DWORD), ("PageFaultCount", wt.DWORD),
                ("PeakWorkingSetSize", ctypes.c_size_t), ("WorkingSetSize", ctypes.c_size_t),
                ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
                ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                ("PagefileUsage", ctypes.c_size_t), ("PeakPagefileUsage", ctypes.c_size_t),
                ("PrivateUsage", ctypes.c_size_t)]


class _MSE(ctypes.Structure):
    _fields_ = [("dwLength", wt.DWORD), ("dwMemoryLoad", wt.DWORD),
                ("ullTotalPhys", ctypes.c_ulonglong), ("ullAvailPhys", ctypes.c_ulonglong),
                ("ullTotalPageFile", ctypes.c_ulonglong), ("ullAvailPageFile", ctypes.c_ulonglong),
                ("ullTotalVirtual", ctypes.c_ulonglong), ("ullAvailVirtual", ctypes.c_ulonglong),
                ("ullAvailExtendedVirtual", ctypes.c_ulonglong)]


_k32 = ctypes.WinDLL("kernel32", use_last_error=True)
_psapi = ctypes.WinDLL("psapi", use_last_error=True)
_k32.OpenProcess.restype = wt.HANDLE


def proc_mem(pid: int) -> dict[str, float]:
    h = _k32.OpenProcess(0x1000 | 0x0010, False, pid)  # QUERY_LIMITED | VM_READ
    if not h:
        return {}
    try:
        pmc = _PMC()
        pmc.cb = ctypes.sizeof(pmc)
        if not _psapi.GetProcessMemoryInfo(h, ctypes.byref(pmc), pmc.cb):
            return {}
        return {"private_gib": pmc.PrivateUsage / GIB, "ws_gib": pmc.WorkingSetSize / GIB,
                "peak_ws_gib": pmc.PeakWorkingSetSize / GIB,
                "peak_private_gib": pmc.PeakPagefileUsage / GIB}
    finally:
        _k32.CloseHandle(h)


def trim_working_set(pid: int) -> bool:
    """EmptyWorkingSet on another process: clean mapped pages go to standby (available)."""
    h = _k32.OpenProcess(0x0100 | 0x0400, False, pid)  # SET_QUOTA | QUERY_INFORMATION
    if not h:
        return False
    try:
        return bool(_psapi.EmptyWorkingSet(h))
    finally:
        _k32.CloseHandle(h)


def avail_ram_gib() -> float:
    m = _MSE()
    m.dwLength = ctypes.sizeof(m)
    _k32.GlobalMemoryStatusEx(ctypes.byref(m))
    return m.ullAvailPhys / GIB


def gpu_used_mib() -> int:
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used", "--format=csv,noheader,nounits"],
                         capture_output=True, text=True, check=True).stdout
    return int(out.strip().splitlines()[0])


def snapshot(pid: int, gpu0: int, avail0: float) -> dict[str, float]:
    s = proc_mem(pid)
    s["gpu_used_mib"] = gpu_used_mib()
    s["gpu_delta_gib"] = (s["gpu_used_mib"] - gpu0) / 1024
    s["avail_ram_gib"] = avail_ram_gib()
    s["avail_drop_gib"] = avail0 - s["avail_ram_gib"]
    return {k: round(v, 3) for k, v in s.items()}


# ---------------------------------------------------------------- HTTP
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


def chat(messages: list[dict], effort: str | None = "off", *, granite: bool = False,
         **extra: Any) -> dict[str, Any]:
    body: dict[str, Any] = {"messages": messages}
    if granite:
        body["chat_template_kwargs"] = {"enable_thinking": False}
        body.update(SAMPLING_OFF)
    elif effort is not None:
        kwargs = {"reasoning_effort": effort}
        if effort == "off" and OFF_WITH_ENABLE_THINKING_FALSE:
            # llama-server injects enable_thinking=true; the Qwen4 template rejects
            # it together with reasoning_effort=off (see README).
            kwargs["enable_thinking"] = False
        body["chat_template_kwargs"] = kwargs
        body.update(SAMPLING_OFF if effort == "off" else SAMPLING_ON)
    body.update(extra)
    return post("/v1/chat/completions", body)


def brief(resp: dict[str, Any], keep: int = 600) -> dict[str, Any]:
    if "choices" not in resp:
        return resp
    msg = resp["choices"][0]["message"]
    t = resp.get("timings", {})
    return {
        "finish_reason": resp["choices"][0].get("finish_reason"),
        "content": (msg.get("content") or "")[:keep],
        "reasoning_content": (msg.get("reasoning_content") or "")[:keep],
        "reasoning_chars": len(msg.get("reasoning_content") or ""),
        "tool_calls": msg.get("tool_calls"),
        "usage": resp.get("usage"),
        "prompt_n": t.get("prompt_n"), "prompt_tps": round(t.get("prompt_per_second", 0), 1),
        "gen_n": t.get("predicted_n"), "gen_tps": round(t.get("predicted_per_second", 0), 2),
        "draft_n": t.get("draft_n"), "draft_accepted_n": t.get("draft_n_accepted"),
        "wall_s": resp.get("_wall_s"),
    }


# ---------------------------------------------------------------- server
class Server:
    def __init__(self, args: list[str], log: Path) -> None:
        self.cmd = [str(BIN), *args]
        self.log = log
        self.proc: subprocess.Popen | None = None
        self.peak: dict[str, float] = {}
        self._stop = threading.Event()

    def __enter__(self) -> Server:
        self.gpu0 = gpu_used_mib()
        self.avail0 = avail_ram_gib()
        self._fh = self.log.open("w", encoding="utf-8", errors="replace")
        self._fh.write("CMD: " + subprocess.list2cmdline(self.cmd) + "\n")
        self._fh.flush()
        self.t0 = time.perf_counter()
        self.proc = subprocess.Popen(self.cmd, cwd=str(BIN.parent), stdout=self._fh,
                                     stderr=subprocess.STDOUT)
        threading.Thread(target=self._sample, daemon=True).start()
        return self

    def _sample(self) -> None:
        """Peak private bytes / GPU / available-RAM drop while the process lives."""
        while not self._stop.is_set() and self.proc and self.proc.poll() is None:
            try:
                s = snapshot(self.proc.pid, self.gpu0, self.avail0)
            except Exception:  # noqa: BLE001 - sampling must never kill the run
                s = {}
            for k in ("private_gib", "ws_gib", "gpu_delta_gib", "avail_drop_gib"):
                if k in s:
                    self.peak[k] = max(self.peak.get(k, 0.0), s[k])
            time.sleep(0.5)

    def wait_healthy(self, timeout: float = 1200) -> float:
        deadline = time.time() + timeout
        while time.time() < deadline:
            if self.proc.poll() is not None:
                raise RuntimeError(f"llama-server exited with {self.proc.returncode}")
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{PORT}/health", timeout=2) as r:
                    if r.status == 200:
                        return round(time.perf_counter() - self.t0, 1)
            except (urllib.error.URLError, OSError):
                pass
            time.sleep(0.5)
        raise RuntimeError("timeout waiting for health")

    def snap(self) -> dict[str, float]:
        return snapshot(self.proc.pid, self.gpu0, self.avail0)

    def __exit__(self, *exc: Any) -> None:
        self._stop.set()
        if self.proc and self.proc.poll() is None:
            self.proc.kill()
            self.proc.wait(timeout=60)
        self._fh.close()


# ---------------------------------------------------------------- workloads
def long_prompt(target_tokens: int = 2000) -> str:
    # ~1.3 tokens per word for this mixed text; trimmed by the measured prompt_n.
    para = ("The cartographers of the Echo Cradle kept their maps in cedar chests, and every "
            "winter they argued about the river that changed course after the third flood. "
            "Merchants paid in salt, copper rings and stories; the guild recorded each one. ")
    n = max(1, int(target_tokens / 45))
    return (para * n) + "\nSummarise the text above in one sentence."


def bench(results: dict[str, Any], granite: bool = False) -> None:
    out: dict[str, Any] = {}
    msgs = [{"role": "user", "content": "Say hello."}]
    chat(msgs, granite=granite, max_tokens=8)  # warm-up
    pp = []
    for i in range(2):
        r = chat([{"role": "user", "content": f"[{i}] " + long_prompt()}], granite=granite,
                 max_tokens=1, cache_prompt=False)
        pp.append(brief(r, 80))
    out["prompt_processing"] = pp
    gen = []
    for i in range(2):
        r = chat([{"role": "user", "content": f"Write a long story about a lighthouse keeper "
                                              f"and a fox, part {i + 1}."}],
                 granite=granite, max_tokens=256, ignore_eos=True, cache_prompt=False)
        gen.append(brief(r, 200))
    out["generation"] = gen
    results["bench"] = out


WEATHER_TOOL = {"type": "function", "function": {
    "name": "get_weather", "description": "Current weather for a city.",
    "parameters": {"type": "object", "properties": {
        "city": {"type": "string", "description": "City name"}}, "required": ["city"]}}}


def tool_round_trip(effort: str | None, granite: bool = False) -> dict[str, Any]:
    msgs: list[dict[str, Any]] = [
        {"role": "system", "content": "You are a helpful assistant. Use tools when useful."},
        {"role": "user", "content": "What is the weather in Lisbon right now?"}]
    r1 = chat(msgs, effort, granite=granite, tools=[WEATHER_TOOL], max_tokens=2048)
    step1 = brief(r1)
    if "choices" not in r1 or not step1["tool_calls"]:
        return {"pass": False, "step1": step1}
    m = r1["choices"][0]["message"]
    call = m["tool_calls"][0]
    assistant = {"role": "assistant", "content": m.get("content") or "",
                 "tool_calls": m["tool_calls"]}
    if m.get("reasoning_content"):
        assistant["reasoning_content"] = m["reasoning_content"]
    msgs += [assistant, {"role": "tool", "tool_call_id": call.get("id", ""),
                         "content": json.dumps({"city": "Lisbon", "temp_c": 19,
                                                "condition": "light rain"})}]
    r2 = chat(msgs, effort, granite=granite, tools=[WEATHER_TOOL], max_tokens=2048)
    step2 = brief(r2)
    args = json.loads(call["function"]["arguments"])
    ok = (call["function"]["name"] == "get_weather" and "lisbon" in str(args).lower()
          and "19" in (step2.get("content") or "") and not step2.get("tool_calls"))
    return {"pass": ok, "step1": step1, "step2": step2}


SCHEMA = {"type": "object", "properties": {
    "name": {"type": "string"}, "class": {"type": "string", "enum": ["warrior", "mage", "rogue"]},
    "level": {"type": "integer", "minimum": 1, "maximum": 20},
    "items": {"type": "array", "items": {"type": "string"}, "maxItems": 3}},
    "required": ["name", "class", "level", "items"], "additionalProperties": False}


def json_schema_check(effort: str, max_tokens: int = 2048) -> dict[str, Any]:
    r = chat([{"role": "user", "content": "Invent a fantasy RPG companion character."}], effort,
             max_tokens=max_tokens,
             response_format={"type": "json_schema",
                              "json_schema": {"name": "companion", "schema": SCHEMA,
                                              "strict": True}})
    b = brief(r, 1200)
    try:
        obj = json.loads(r["choices"][0]["message"]["content"])
        valid = (set(obj) == set(SCHEMA["required"]) and obj["class"] in
                 ("warrior", "mage", "rogue") and isinstance(obj["level"], int)
                 and 1 <= obj["level"] <= 20 and isinstance(obj["items"], list)
                 and len(obj["items"]) <= 3)
    except Exception as e:  # noqa: BLE001
        obj, valid = repr(e), False
    return {"valid": valid, "parsed": obj, **b}


def reasoning_check() -> dict[str, Any]:
    q = [{"role": "user", "content": "A merchant has 17 apples, sells 5, buys 3 times as many as "
                                     "he has left, then gives away 10. How many apples now? "
                                     "Answer with the number."}]
    out = {}
    for effort in ("off", "low", "high"):
        out[effort] = brief(chat(q, effort, max_tokens=4096), 400)
    return out


def checks(results: dict[str, Any]) -> None:
    results["reasoning"] = reasoning_check()
    results["tools"] = {e: tool_round_trip(e) for e in ("off", "high")}
    results["json_schema"] = {e: json_schema_check(e) for e in ("off", "high")}


def make_png(path: Path) -> bytes:
    """64x64 red square on white with a black 'X' (stdlib PNG encoder)."""
    w = h = 96
    rows = []
    for y in range(h):
        row = bytearray([0])
        for x in range(w):
            inside = 16 <= x < 80 and 16 <= y < 80
            on_x = inside and (abs(x - y) < 3 or abs(x + y - 95) < 3)
            px = (0, 0, 0) if on_x else ((220, 20, 20) if inside else (255, 255, 255))
            row += bytes(px)
        rows.append(bytes(row))
    raw = b"".join(rows)

    def chunk(tag: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + tag + data + \
            struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)
    png = (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
           + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))
    path.write_bytes(png)
    return png


def vision(results: dict[str, Any]) -> None:
    png = make_png(RESULTS / "test_red_square.png")
    uri = "data:image/png;base64," + base64.b64encode(png).decode()
    msgs = [{"role": "user", "content": [
        {"type": "text", "text": "What shape and colour is in the middle of this image, and what "
                                 "symbol is drawn on it? Answer in one short sentence."},
        {"type": "image_url", "image_url": {"url": uri}}]}]
    out = {}
    for effort in ("off", "high"):
        out[effort] = brief(chat(msgs, effort, max_tokens=2048), 600)
    results["vision"] = out


def granite_checks(results: dict[str, Any]) -> None:
    results["plain"] = brief(chat([{"role": "user", "content": "Name three RPG character classes "
                                                               "in one line."}],
                                  granite=True, max_tokens=128))
    results["tool"] = tool_round_trip(None, granite=True)


def probe_reasoning_controls(results: dict[str, Any]) -> None:
    """Which request shapes turn thinking off / on with this template + server."""
    q = [{"role": "user", "content": "What is 17 * 23? Answer with the number."}]
    variants = {
        "kwargs_effort_off": {"chat_template_kwargs": {"reasoning_effort": "off"}},
        "kwargs_effort_off+enable_false": {"chat_template_kwargs": {
            "reasoning_effort": "off", "enable_thinking": False}},
        "kwargs_enable_false": {"chat_template_kwargs": {"enable_thinking": False}},
        "toplevel_reasoning_effort_off": {"reasoning_effort": "off"},
        "kwargs_effort_low": {"chat_template_kwargs": {"reasoning_effort": "low"}},
        "kwargs_effort_high": {"chat_template_kwargs": {"reasoning_effort": "high"}},
        "none": {},
    }
    out = {}
    for name, extra in variants.items():
        body = {"messages": q, "max_tokens": 3000, **SAMPLING_OFF, **extra}
        out[name] = brief(post("/v1/chat/completions", body), 200)
    results["reasoning_controls"] = out


def mtp_bench(results: dict[str, Any]) -> None:
    gen = []
    for i in range(2):
        r = chat([{"role": "user", "content": f"Write a long story about a lighthouse keeper "
                                              f"and a fox, part {i + 1}."}],
                 max_tokens=256, cache_prompt=False)
        gen.append(brief(r, 200))
    results["mtp_generation"] = gen


# ---------------------------------------------------------------- main
def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--name", required=True)
    ap.add_argument("--model", default="qwen", choices=["qwen", "granite"])
    ap.add_argument("--ncmoe", type=int, default=None)
    ap.add_argument("--ctx", type=int, default=16384)
    ap.add_argument("--mmproj", action="store_true")
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--checks", action="store_true")
    ap.add_argument("--vision", action="store_true")
    ap.add_argument("--granite", action="store_true")
    ap.add_argument("--trim", action="store_true", help="EmptyWorkingSet after load/bench")
    ap.add_argument("--json2", action="store_true", help="json schema low/high, 12k budget")
    ap.add_argument("--probe", action="store_true")
    ap.add_argument("--mtp", action="store_true", help="run generation bench without ignore_eos")
    ap.add_argument("--hold", type=float, default=0, help="seconds to idle after load")
    ap.add_argument("extra", nargs="*", help="extra llama-server args after --")
    a = ap.parse_args()

    RESULTS.mkdir(exist_ok=True)
    model = QWEN if a.model == "qwen" else GRANITE
    args = ["-m", str(model), "--port", str(PORT), "-ngl", "99", "-c", str(a.ctx), "-np", "1",
            "--reasoning-format", "deepseek", "--host", "127.0.0.1", "--jinja", "--fit", "off", "-lv", "4"]
    if a.model == "qwen":
        if a.ncmoe:
            args += ["--n-cpu-moe", str(a.ncmoe)]
        args += ["--override-tensor", "per_layer_token_embd=CPU"]
    else:
        args += ["--load-mode", "none"]
    if a.mmproj:
        args += ["--mmproj", str(MMPROJ)]
    args += a.extra
    results: dict[str, Any] = {"name": a.name, "cmd": subprocess.list2cmdline([str(BIN), *args])}
    out_path = RESULTS / f"{a.name}.json"
    try:
        with Server(args, RESULTS / f"{a.name}.log") as srv:
            results["gpu_baseline_mib"] = srv.gpu0
            results["avail_ram_before_gib"] = round(srv.avail0, 3)
            results["load_s"] = srv.wait_healthy()
            time.sleep(3)
            results["after_load"] = srv.snap()
            results["peak_during_load"] = dict(srv.peak)
            if a.trim:
                results["trim_after_load_ok"] = trim_working_set(srv.proc.pid)
                time.sleep(3)
                results["after_load_trim"] = srv.snap()
            if a.hold:
                time.sleep(a.hold)
                results["after_hold"] = srv.snap()
            r = chat([{"role": "user", "content": "In one sentence: what is a lighthouse?"}],
                     None if a.granite else "off", granite=a.granite, max_tokens=64)
            results["first_chat"] = brief(r, 300)
            results["after_first_chat"] = srv.snap()
            if a.bench:
                bench(results, granite=a.granite)
                results["after_bench"] = srv.snap()
            if a.trim and a.bench:
                trim_working_set(srv.proc.pid)
                time.sleep(3)
                results["after_bench_trim"] = srv.snap()
            if a.checks:
                checks(results)
            if a.json2:
                results["json_schema_big"] = {e: json_schema_check(e, 12288)
                                              for e in ("low", "high")}
            if a.vision:
                vision(results)
            if a.granite:
                granite_checks(results)
            if a.probe:
                probe_reasoning_controls(results)
            if a.mtp:
                mtp_bench(results)
            results["final"] = srv.snap()
            results["peak_overall"] = dict(srv.peak)
    except Exception as e:  # noqa: BLE001 - always record what happened
        results["error"] = repr(e)
    finally:
        out_path.write_text(json.dumps(results, indent=1), encoding="utf-8")
        print(json.dumps(results, indent=1)[:6000])


if __name__ == "__main__":
    main()
