r"""Re-run of the 0116 scenario with the 0119 eviction/restore/preemption/warming policy.

Same service, config and driver as 0116 (Qwen4 + DreamShaper + TripoSG, staged),
minus 0116's text-feature steps a2-a6: a1 text, b image, c image->3D submitted
right after b (restore debounce), d streamed text right after c (cold reload vs
page-cache warming during c), e background 3D + interactive text 5 s after the mesh
starts (preemption of the mesh worker's load), f settle, g final text.

Input: results/orchestrator.qwen4.json, a copy of the committed
Unity/Assets/Data/OrchestratorGame.json (written on first run; the service writes
its resolved report and logs next to it, never into the game's Data folder).
Output: results/run-<stamp>/ with run.json (steps, windows, service events),
samples.jsonl (VRAM, available RAM, working sets, residency incl. page-cache
passes, ~1 s), service.log, outputs and visual worker logs.

Run from orchestrator/ with PYTHONPATH pointing at it (the script's own folder is
sys.path[0], so otherwise the venv's editable install, i.e. another checkout, runs):
  $env:PYTHONPATH = (Get-Location).Path
  <venv>/Scripts/python.exe ../experiments/llm-runtimes/0119-eviction-and-reload/src/run_service.py
"""
from __future__ import annotations

import argparse
import asyncio
import csv
import ctypes
import io
import json
import os
import subprocess
import threading
import time
import traceback
from pathlib import Path
from typing import Any, Callable

HERE = Path(__file__).resolve().parents[1]
ROOT = HERE.parents[2]
RESULTS = HERE / "results"
CONFIG = RESULTS / "orchestrator.qwen4.json"
RUN = RESULTS / f"run-{time.strftime('%Y%m%d-%H%M%S')}"
RUN.mkdir(parents=True, exist_ok=True)
if not CONFIG.exists():
    CONFIG.write_text((ROOT / "Unity/Assets/Data/OrchestratorGame.json").read_text(
        encoding="utf-8"), encoding="utf-8")
# Trusted launcher environment, inherited by the owned service.
os.environ["ECHOCRADLE_SERVICE_LOG"] = str(RUN / "service.log")
os.environ["ECHOCRADLE_VISUAL_DEBUG_DIR"] = str(RUN / "visual-debug")

import httpx  # noqa: E402

import orchestrator.client  # noqa: E402
from orchestrator.client import ServiceClient, ServiceClientError  # noqa: E402
from orchestrator.client_types import BatchJob  # noqa: E402

# The owned service runs the package this client was imported from. A script's
# sys.path starts at its own folder, so the venv's editable install (the main
# checkout) wins unless PYTHONPATH names this checkout's orchestrator/ folder.
if not Path(orchestrator.client.__file__).resolve().is_relative_to(ROOT):
    raise SystemExit(f"orchestrator imported from {orchestrator.client.__file__}, not {ROOT}: "
                     f"set PYTHONPATH={ROOT / 'orchestrator'}")

T0 = time.monotonic()


def now() -> float:
    return round(time.monotonic() - T0, 3)


def log(message: str) -> None:
    line = f"[{now():8.1f}] {message}"
    print(line, flush=True)
    with (RUN / "driver.log").open("a", encoding="utf-8") as out:
        out.write(line + "\n")


class _Mem(ctypes.Structure):
    _fields_ = [("dwLength", ctypes.c_ulong), ("dwMemoryLoad", ctypes.c_ulong),
                ("ullTotalPhys", ctypes.c_ulonglong), ("ullAvailPhys", ctypes.c_ulonglong),
                ("ullTotalPageFile", ctypes.c_ulonglong), ("ullAvailPageFile", ctypes.c_ulonglong),
                ("ullTotalVirtual", ctypes.c_ulonglong), ("ullAvailVirtual", ctypes.c_ulonglong),
                ("ullAvailExtendedVirtual", ctypes.c_ulonglong)]


def memory() -> tuple[float, float]:
    """(available physical RAM GiB, available commit GiB)."""
    m = _Mem()
    m.dwLength = ctypes.sizeof(m)
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(m))
    return m.ullAvailPhys / 2 ** 30, m.ullAvailPageFile / 2 ** 30


def gpu() -> tuple[float, int]:
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used,utilization.gpu",
                          "--format=csv,noheader,nounits"], capture_output=True, text=True,
                         timeout=10).stdout.strip().splitlines()[0]
    used, util = (part.strip() for part in out.split(","))
    return int(used) / 1024, int(util)


def processes() -> list[tuple[str, int, float]]:
    """(image, pid, working set GiB) for llama-server and python processes."""
    out = subprocess.run(["tasklist", "/FO", "CSV", "/NH"], capture_output=True, text=True,
                         timeout=10).stdout
    rows = []
    for row in csv.reader(io.StringIO(out)):
        if len(row) >= 5 and row[0].lower() in ("llama-server.exe", "python.exe", "blender.exe"):
            kib = int(row[4].replace(",", "").replace(".", "").split()[0])
            rows.append((row[0].lower(), int(row[1]), kib / 2 ** 20))
    return rows


def command_line(pid: int) -> str:
    out = subprocess.run(["powershell", "-NoProfile", "-Command",
                          f"(Get-CimInstance Win32_Process -Filter 'ProcessId={pid}').CommandLine"],
                         capture_output=True, text=True, timeout=30).stdout
    return out.strip()


BASELINE_PIDS = {pid for _, pid, _ in processes()}


def fetching(provisioning: dict[str, Any]) -> bool:
    """True once any capability reports transferred bytes. ``downloading`` alone is
    the coordinator's generic running state: an installed asset passes through it
    with 0/0 bytes while ``ensure`` only verifies (preflight.py proved all ready)."""
    return any(isinstance(s, dict) and (s.get("completed_bytes") or s.get("total_bytes"))
               for s in provisioning.values())


def disk_free_gib() -> float:
    import shutil
    return shutil.disk_usage(Path.home().anchor).free / 2 ** 30


class Sampler(threading.Thread):
    """~1 Hz: VRAM used, available RAM, process working sets, service residency."""

    def __init__(self, client: ServiceClient) -> None:
        super().__init__(name="sampler", daemon=True)
        self.client = client
        self.stop_event = threading.Event()
        self.samples: list[dict[str, Any]] = []
        self.cmdlines: dict[int, str] = {}
        self.out = (RUN / "samples.jsonl").open("a", encoding="utf-8")
        self.http = httpx.Client(base_url=client._url, timeout=5, trust_env=False,
                                 headers={"Authorization": f"Bearer {client._token}"})
        self.last_residency: Any = None
        self.last_brief: Any = None

    def run(self) -> None:
        tick = 0
        while not self.stop_event.is_set():
            began = time.monotonic()
            sample: dict[str, Any] = {"t": now()}
            try:
                sample["vram_used_gib"], sample["gpu_util"] = gpu()
                sample["ram_avail_gib"], sample["commit_avail_gib"] = memory()
                procs = [p for p in processes() if p[1] not in BASELINE_PIDS]
                sample["procs"] = [[name, pid, round(ws, 3)] for name, pid, ws in procs]
                for name, pid, _ in procs:
                    if name == "llama-server.exe" and pid not in self.cmdlines:
                        self.cmdlines[pid] = "?"
                        threading.Thread(target=self._cmdline, args=(pid,), daemon=True).start()
                if tick % 2 == 0:
                    caps = self.http.get("/v1/capabilities").json()
                    residency = caps.get("residency")
                    if residency is not None:
                        keys = ("loaded", "loading", "active", "evictions", "load_seconds")
                        slim = {k: residency.get(k) for k in keys}
                        slim["visual"] = residency.get("visual")
                        slim["page_cache"] = residency.get("page_cache")
                        sample["residency"] = slim
                        brief = {k: slim[k] for k in keys}
                        cache = slim["page_cache"] or {}
                        brief["warm"] = {"active": cache.get("active"),
                                         "passes": len(cache.get("passes") or [])}
                        if brief != self.last_brief:
                            log(f"residency {json.dumps(brief)}")
                            self.last_brief = brief
                        self.last_residency = slim
            except Exception as exc:  # noqa: BLE001 - keep sampling
                sample["error"] = f"{type(exc).__name__}: {exc}"
            self.samples.append(sample)
            self.out.write(json.dumps(sample) + "\n")
            self.out.flush()
            tick += 1
            self.stop_event.wait(max(0.0, 1.0 - (time.monotonic() - began)))
        self.http.close()
        self.out.close()

    def _cmdline(self, pid: int) -> None:
        try:
            self.cmdlines[pid] = command_line(pid)
            log(f"llama-server pid {pid}: {self.cmdlines[pid]}")
        except Exception as exc:  # noqa: BLE001
            self.cmdlines[pid] = f"error: {exc}"

    def window(self, start: float, end: float) -> dict[str, Any]:
        rows = [s for s in self.samples if start - 1 <= s["t"] <= end + 1 and "vram_used_gib" in s]
        if not rows:
            return {}
        llama = [sum(p[2] for p in s.get("procs", []) if p[0] == "llama-server.exe")
                 for s in rows]
        return {"vram_peak_gib": round(max(s["vram_used_gib"] for s in rows), 3),
                "vram_start_gib": round(rows[0]["vram_used_gib"], 3),
                "vram_end_gib": round(rows[-1]["vram_used_gib"], 3),
                "ram_avail_min_gib": round(min(s["ram_avail_gib"] for s in rows), 3),
                "ram_avail_start_gib": round(rows[0]["ram_avail_gib"], 3),
                "ram_avail_end_gib": round(rows[-1]["ram_avail_gib"], 3),
                "commit_avail_min_gib": round(min(s["commit_avail_gib"] for s in rows), 3),
                "llama_ws_peak_gib": round(max(llama), 3),
                "samples": len(rows)}


SERVICE_EVENTS = ("Restoring", "Preempting", "Requeued", "Page cache warming",
                  "startup preload", "startup agentic", "startup image")


def service_events() -> list[str]:
    """Policy decisions from the service log (restore, preemption, warming passes)."""
    path = RUN / "service.log"
    if not path.exists():
        return []
    return [line.rstrip() for line in path.read_text(encoding="utf-8", errors="replace")
            .splitlines() if any(token in line for token in SERVICE_EVENTS)]


SUM =[{"role": "user", "content": "What is 17 + 21? Answer with just the number."}]
IMAGE_PROMPT = ("a stylized wooden treasure chest with iron bands, game prop, "
                "centered, plain white background")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--skip-to", default="", help="debug: run only steps from this name")
    args = parser.parse_args()
    steps: list[dict[str, Any]] = []
    state: dict[str, Any] = {}
    run: dict[str, Any] = {"config": json.loads(CONFIG.read_text(encoding="utf-8")),
                           "steps": steps, "run_dir": str(RUN)}
    sampler: Sampler | None = None
    client: ServiceClient | None = None
    vram0, _ = gpu()
    ram0, commit0 = memory()
    run["idle"] = {"vram_used_gib": vram0, "ram_avail_gib": ram0, "commit_avail_gib": commit0,
                   "disk_free_gib": disk_free_gib()}
    log(f"idle VRAM used {vram0:.2f} GiB, RAM available {ram0:.2f} GiB")

    def step(name: str, fn: Callable[[], Any]) -> Any:
        if args.skip_to and not state.get("skipping_done"):
            if name != args.skip_to:
                return None
            state["skipping_done"] = True
        entry: dict[str, Any] = {"name": name, "t_start": now()}
        steps.append(entry)
        log(f"--> {name}")
        began = time.monotonic()
        try:
            entry["result"] = fn()
            entry["ok"] = True
        except ServiceClientError as exc:
            entry["ok"] = False
            entry["error"] = {"code": exc.code, "status": exc.status, "phase": exc.phase,
                              "retryable": exc.retryable, "job_id": exc.job_id,
                              "partial": repr(exc.partial_result)[:500]}
        except Exception as exc:  # noqa: BLE001 - record and continue
            entry["ok"] = False
            entry["error"] = {"type": type(exc).__name__, "message": str(exc)[:2000],
                              "traceback": traceback.format_exc()[-4000:]}
        entry["wall_s"] = round(time.monotonic() - began, 3)
        entry["t_end"] = now()
        log(f"<-- {name} ok={entry['ok']} {entry['wall_s']:.1f}s "
            f"{json.dumps(entry.get('result', entry.get('error')), default=str)[:600]}")
        (RUN / "run.json").write_text(json.dumps(run, indent=1, default=str), encoding="utf-8")
        return entry.get("result")

    try:
        # ---- startup ------------------------------------------------------------------
        def start() -> dict[str, Any]:
            nonlocal client, sampler
            client = ServiceClient.start_owned(config_path=CONFIG)
            sampler = Sampler(client)
            sampler.start()
            caps = client._request("GET", "/v1/capabilities", identity=True)
            provisioning = caps.get("provisioning", {})
            (RUN / "capabilities.start.json").write_text(json.dumps(caps, indent=1),
                                                          encoding="utf-8")
            if fetching(provisioning):
                raise RuntimeError(f"provisioning is fetching bytes: {provisioning}")
            return {"state": caps.get("state"), "provisioning": provisioning}

        step("startup", start)
        if client is None:
            raise RuntimeError("service did not start")

        def preload() -> dict[str, Any]:
            deadline = time.monotonic() + 900
            while time.monotonic() < deadline:
                caps = client._request("GET", "/v1/capabilities", identity=True)
                timeline = caps["startup"]["timeline"]
                if fetching(caps.get("provisioning", {})):
                    raise RuntimeError(f"provisioning is fetching bytes: {caps['provisioning']}")
                if any(e["event"] == "preload_done" for e in timeline):
                    (RUN / "capabilities.preloaded.json").write_text(
                        json.dumps(caps, indent=1), encoding="utf-8")
                    return {"timeline": timeline, "preload": caps["startup"]["preload"],
                            "residency": caps.get("residency")}
                time.sleep(1)
            raise TimeoutError("preload did not finish within 900 s")

        step("preload", preload)

        # ---- 2a text -------------------------------------------------------------------
        def text(messages: list[dict[str, str]], **options: Any) -> dict[str, Any]:
            began = time.monotonic()
            result = client.chat(messages, **options)
            return {"state": result.state, "text": result.text,
                    "seconds": round(time.monotonic() - began, 2)}

        step("a1_text_off", lambda: text(SUM, max_tokens=64, timeout=600))

        # ---- 2b image ------------------------------------------------------------------
        def image() -> dict[str, Any]:
            result = asyncio.run(client.generate_image(IMAGE_PROMPT, seed=1234))
            state["image"] = result
            (RUN / "chest.png").write_bytes(result.payload)
            return {"bytes": result.byte_length, "sha256": result.sha256}

        step("b_image", image)

        # ---- 2c image -> 3D ------------------------------------------------------------
        def mesh() -> dict[str, Any]:
            result = asyncio.run(client.generate_3d(state["image"], seed=1234))
            (RUN / "chest.glb").write_bytes(result.payload)
            return {"bytes": result.byte_length, "sha256": result.sha256}

        if "image" in state:
            step("c_image_to_3d", mesh)

        # ---- 2d text after visuals -----------------------------------------------------
        def ttft(label: str) -> Callable[[], dict[str, Any]]:
            def run_it() -> dict[str, Any]:
                began = time.monotonic()
                first: list[float] = []

                def on_text(delta: str) -> None:
                    if not first:
                        first.append(time.monotonic() - began)

                result = client.stream_chat(
                    [{"role": "user", "content": "In one sentence, describe a treasure chest "
                      "found in a dungeon."}], on_text=on_text, max_tokens=128, timeout=600)
                return {"state": result.state, "text": result.text,
                        "ttft_s": round(first[0], 2) if first else None,
                        "total_s": round(time.monotonic() - began, 2), "label": label}
            return run_it

        step("d_text_after_visuals", ttft("after visuals"))

        # ---- 2e interactive text while a background 3D job runs ------------------------
        def contention() -> dict[str, Any]:
            if "image" not in state:
                raise RuntimeError("no image from step b")
            http = sampler.http
            began = time.monotonic()
            trace: list[dict[str, Any]] = []

            def note(tag: str, progress: Any) -> None:
                for job in progress.jobs:
                    entry = {"t": round(time.monotonic() - began, 2), "tag": tag,
                             "state": job.state, "phase": job.phase,
                             "wait": json.loads(json.dumps(job.wait, default=dict))
                             if job.wait else None}
                    last = next((e for e in reversed(trace) if e["tag"] == tag), None)
                    if last is None or {k: last[k] for k in ("state", "phase", "wait")} != {
                            k: entry[k] for k in ("state", "phase", "wait")}:
                        trace.append(entry)
                        log(f"2e {tag}: {entry}")

            background = client.submit_batch([BatchJob(
                "mesh", "image_to_3d", "background", {"seed": 4321, "deadline_ms": 600_000},
                input=state["image"].payload)])
            mesh_job = background.jobs[0].job_id
            note("mesh", background)
            text_batch = None
            text_submitted = None
            while time.monotonic() - began < 900:
                progress = client.poll_batch(background.batch_id)
                note("mesh", progress)
                if text_batch is None and (progress.jobs[0].state == "running"
                                           or progress.state != "active"):
                    # Let the mesh job get into its GPU phase, then ask for text.
                    time.sleep(5)
                    text_submitted = time.monotonic() - began
                    text_batch = client.submit_batch([BatchJob(
                        "talk", "text", "interactive",
                        {"messages": [{"role": "user", "content": "Quick: name one dungeon "
                                       "monster in two words."}],
                         "max_tokens": 32, "deadline_ms": 600_000})])
                    note("talk", text_batch)
                if text_batch is not None:
                    tprog = client.poll_batch(text_batch.batch_id)
                    note("talk", tprog)
                    if tprog.state != "active" and progress.state != "active":
                        break
                time.sleep(0.5)
            text_job = text_batch.jobs[0].job_id if text_batch else None
            talk = http.get(f"/v1/jobs/{text_job}").json() if text_job else None
            mesh_snapshot = http.get(f"/v1/jobs/{mesh_job}").json()
            talk_end = next((e["t"] for e in trace if e["tag"] == "talk"
                             and e["state"] in ("succeeded", "failed", "cancelled")), None)
            talk_run = next((e["t"] for e in trace if e["tag"] == "talk"
                             and e["state"] == "running"), None)
            mesh_run = next((e["t"] for e in trace if e["tag"] == "mesh"
                             and e["state"] == "running"), None)
            mesh_end = next((e["t"] for e in trace if e["tag"] == "mesh"
                             and e["state"] in ("succeeded", "failed", "cancelled")), None)
            return {"trace": trace, "text_submitted_s": text_submitted,
                    "text_started_s": talk_run, "text_finished_s": talk_end,
                    "text_wait_s": (round(talk_run - text_submitted, 2)
                                    if talk_run is not None and text_submitted else None),
                    "mesh_started_s": mesh_run, "mesh_finished_s": mesh_end,
                    "text_state": talk.get("state") if talk else None,
                    "text_result": (talk.get("result") or {}).get("text") if talk else None,
                    "text_error": talk.get("error") if talk else None,
                    "mesh_state": mesh_snapshot.get("state"),
                    "mesh_result": mesh_snapshot.get("result"),
                    "mesh_error": mesh_snapshot.get("error")}

        step("e_text_during_background_3d", contention)

        def settle() -> dict[str, Any]:
            time.sleep(30)  # Watch the scheduler restore interactive models.
            return {"residency": sampler.last_residency}

        step("f_settle_30s", settle)
        step("g_text_final", ttft("final"))
    finally:
        if client is not None:
            def shutdown() -> dict[str, Any]:
                client.close()
                return {"closed": True}
            step("shutdown", shutdown)
        time.sleep(3)
        if sampler is not None:
            sampler.stop_event.set()
            sampler.join(timeout=10)
            for entry in steps:
                if "t_end" in entry:
                    entry["window"] = sampler.window(entry["t_start"], entry["t_end"])
            rows = [s for s in sampler.samples if "vram_used_gib" in s]
            if rows:
                run["peaks"] = {"vram_used_peak_gib": max(s["vram_used_gib"] for s in rows),
                                "ram_avail_min_gib": min(s["ram_avail_gib"] for s in rows),
                                "commit_avail_min_gib": min(s["commit_avail_gib"] for s in rows)}
            run["llama_cmdlines"] = {str(k): v for k, v in sampler.cmdlines.items()}
        left = [p for p in processes() if p[1] not in BASELINE_PIDS]
        run["leftover_processes"] = left
        run["final_vram_used_gib"], _ = gpu()
        run["final_disk_free_gib"] = disk_free_gib()
        run["service_events"] = service_events()
        if sampler is not None and sampler.last_residency:
            run["page_cache"] = sampler.last_residency.get("page_cache")
            run["load_seconds"] = sampler.last_residency.get("load_seconds")
        (RUN / "run.json").write_text(json.dumps(run, indent=1, default=str), encoding="utf-8")
        log(f"leftover processes: {left}; VRAM used {run['final_vram_used_gib']:.2f} GiB")


if __name__ == "__main__":
    main()
