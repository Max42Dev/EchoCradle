"""Real GPU run of the orchestrator's job graphs: 4 image->mesh pairs + 1 interactive chat.

Starts the owned service with a copy of the game's OrchestratorGame.json (so the
resolved report lands in the evidence folder, not in Unity/Assets/Data), submits
one batch of four prop prompts (DreamShaper -> image_to_3d, blocking priority),
and submits an interactive chat once the first mesh job is running. Samples GPU
memory, available RAM and process working sets every second.

    ../.venv/Scripts/python.exe src/orchestration_run.py   (cwd: this experiment)

Evidence: results/orchestration-<UTC>/ (summary.json, events.jsonl, resources.csv,
outputs/*.png|*.glb, service.log, visual-debug/ manifests and resident logs).
"""
from __future__ import annotations

import csv
import ctypes
import json
import os
import shutil
import subprocess
import sys
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "orchestrator"))

from orchestrator import BatchJob  # noqa: E402
from orchestrator.client import ServiceClient  # noqa: E402

SUFFIX = "single object, centered, plain white background, three-quarter view, game asset"
NEGATIVE = ("text, watermark, logo, multiple objects, cropped, cut off, people, scenery, "
            "landscape, busy background")
#: The chat is sent when this job starts running (the second mesh: TripoSG warm).
CHAT_AFTER = os.environ.get("ORCHESTRATION_CHAT_AFTER", "lantern-mesh")
PROPS = [("chest", "wooden treasure chest with iron bands", 1101),
         ("lantern", "brass oil lantern with glass panes", 1102),
         ("potion", "round glass potion bottle with a cork, red liquid", 1103),
         ("barrel", "oak barrel with metal hoops", 1104)]


class Memory(ctypes.Structure):
    _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong),
                *((name, ctypes.c_ulonglong) for name in (
                    "total", "available", "total_page", "available_page", "total_virtual",
                    "available_virtual", "available_extended"))]


def available_ram_mib() -> float:
    memory = Memory()
    memory.length = ctypes.sizeof(memory)
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(memory))
    return memory.available / 2 ** 20


def gpu_used_mib() -> int:
    out = subprocess.run(["nvidia-smi", "--query-gpu=memory.used",
                          "--format=csv,noheader,nounits"], capture_output=True, text=True)
    return int(out.stdout.split()[0])


def working_sets() -> dict[str, float]:
    """Summed working set (MiB) of python.exe and llama-server.exe processes."""
    out = subprocess.run(["tasklist", "/fo", "csv", "/nh"], capture_output=True, text=True)
    totals = {"python": 0.0, "llama": 0.0}
    for row in csv.reader(out.stdout.splitlines()):
        if len(row) < 5:
            continue
        name = row[0].lower()
        kib = float(row[4].replace(",", "").replace(".", "").replace(" K", "").strip() or 0)
        if name == "python.exe":
            totals["python"] += kib / 1024
        elif name.startswith("llama-server"):
            totals["llama"] += kib / 1024
    return totals


def main() -> int:
    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    out = Path(__file__).resolve().parents[1] / "results" / f"orchestration-{stamp}"
    (out / "outputs").mkdir(parents=True)
    config = out / "OrchestratorGame.json"
    shutil.copy(ROOT / "Unity/Assets/Data/OrchestratorGame.json", config)
    os.environ["ECHOCRADLE_SERVICE_LOG"] = str(out / "service.log")
    os.environ["ECHOCRADLE_VISUAL_DEBUG_DIR"] = str(out / "visual-debug")
    origin = time.monotonic()
    stop = threading.Event()
    samples: list[dict] = []

    def sample() -> None:
        while not stop.is_set():
            entry = {"t": round(time.monotonic() - origin, 1),
                     "gpu_used_mib": gpu_used_mib(),
                     "ram_available_mib": round(available_ram_mib()),
                     **{f"{k}_ws_mib": round(v) for k, v in working_sets().items()}}
            samples.append(entry)
            stop.wait(1.0)

    sampler = threading.Thread(target=sample, daemon=True)
    sampler.start()
    events = (out / "events.jsonl").open("w", encoding="utf-8")
    client = ServiceClient.start_owned(config_path=config)
    chat: dict = {}
    try:
        capabilities = client.capabilities()
        while capabilities["state"] == "starting":  # Resolution/provisioning checks.
            time.sleep(0.5)
            capabilities = client.capabilities()
        (out / "capabilities-start.json").write_text(json.dumps(capabilities, indent=2))
        jobs = []
        for ref, subject, seed in PROPS:
            jobs.append(BatchJob(f"{ref}-image", "image", "blocking", {
                "text": f"{subject}, {SUFFIX}", "negative_prompt": NEGATIVE, "seed": seed,
                "deadline_ms": 900_000}))
            jobs.append(BatchJob(f"{ref}-mesh", "image_to_3d", "blocking", {
                "seed": seed, "deadline_ms": 1_800_000}, input_job=f"{ref}-image"))
        chat_started = threading.Event()

        def run_chat() -> None:
            began = time.monotonic()
            chat["submitted_t"] = round(began - origin, 1)
            try:
                result = client.chat([
                    {"role": "system", "content": "You are a terse innkeeper NPC."},
                    {"role": "user", "content": "What do you sell? One sentence."}],
                    max_tokens=80, timeout=120, priority="interactive")
            except Exception as error:  # noqa: BLE001 - recorded as evidence
                chat.update(error=getattr(error, "code", type(error).__name__),
                            job_id=getattr(error, "job_id", None),
                            client_seconds=round(time.monotonic() - began, 2))
                return
            chat.update(text=result.text, job_id=result.job_id,
                        client_seconds=round(time.monotonic() - began, 2))

        chat_thread = threading.Thread(target=run_chat)

        def progress(state) -> None:
            now = round(time.monotonic() - origin, 1)
            events.write(json.dumps({"t": now, "state": state.state, "done": state.done,
                                     "total": state.total, "jobs": [
                                         {"ref": j.ref, "state": j.state, "phase": j.phase,
                                          "wait": j.wait and dict(j.wait)}
                                         for j in state.jobs]}, default=list) + "\n")
            events.flush()
            mesh_running = any(j.ref == CHAT_AFTER and j.state == "running"
                               for j in state.jobs)
            if mesh_running and not chat_started.is_set():
                chat_started.set()
                chat_thread.start()

        def result(ref: str, value) -> None:
            suffix = ".png" if value.media_type == "image/png" else ".glb"
            (out / "outputs" / f"{ref}{suffix}").write_bytes(value.payload)

        began = time.monotonic()
        outcome = client.run_batch(jobs, on_progress=progress, on_result=result,
                                   timeout=7200, poll_interval=0.5)
        total = time.monotonic() - began
        if chat_thread.is_alive() or chat_started.is_set():
            chat_thread.join(900)
        snapshots = {}
        for entry in outcome.progress.jobs:
            snapshots[entry.ref] = client._snapshot(entry.job_id)
        if chat.get("job_id"):
            snapshots["chat"] = client._snapshot(chat["job_id"])
        (out / "job-snapshots.json").write_text(json.dumps(snapshots, indent=2, default=str))
        (out / "chat.json").write_text(json.dumps(chat, indent=2))
        capabilities = client.capabilities()
        (out / "capabilities-end.json").write_text(json.dumps(capabilities, indent=2))
    finally:
        client.close()
        stop.set()
        sampler.join(5)
        events.close()
        with (out / "resources.csv").open("w", newline="", encoding="utf-8") as stream:
            if samples:
                writer = csv.DictWriter(stream, fieldnames=list(samples[0]))
                writer.writeheader()
                writer.writerows(samples)

    def seconds(value):
        return None if value is None else value / 1000

    per_job = {}
    for ref, snapshot in snapshots.items():
        timing = snapshot["timing"]
        queued, started, finished = (seconds(timing[k]) for k in (
            "queued_ms", "started_ms", "finished_ms"))
        per_job[ref] = {
            "state": snapshot["state"],
            "error": (snapshot.get("error") or {}).get("code"),
            "waited_s": round((started if started is not None else finished) - queued, 1),
            "ran_s": round(finished - started, 1) if started is not None else None,
            "started_s": started, "finished_s": finished}
    images = [per_job[f"{ref}-image"] for ref, _, _ in PROPS]
    meshes = [per_job[f"{ref}-mesh"] for ref, _, _ in PROPS]
    overlaps = [(i["started_s"] < m["finished_s"] and m["started_s"] < i["finished_s"])
                for i in images for m in meshes
                if i["started_s"] is not None and m["started_s"] is not None]
    residency = capabilities.get("residency") or {}
    summary = {
        "evidence": str(out), "config": "copy of Unity/Assets/Data/OrchestratorGame.json",
        "resolved": json.loads((out / "OrchestratorGame.resolved.json").read_text())[
            "selections"]["image_to_3d"]["id"],
        "batch_state": outcome.progress.state, "total_seconds": round(total, 1),
        "per_asset_seconds": round(total / len(PROPS), 1), "jobs": per_job,
        "image_mesh_overlap": any(overlaps),
        "chat": {**chat, **per_job.get("chat", {})},
        "visual_worker_loads": {role: status.get("loads") for role, status in
                                residency.get("visual", {}).items()},
        "visual_worker_load_seconds": {role: status.get("load_seconds") for role, status in
                                       residency.get("visual", {}).items()},
        "evictions": residency.get("evictions"),
        "peak_gpu_used_mib": max(s["gpu_used_mib"] for s in samples),
        "min_ram_available_mib": min(s["ram_available_mib"] for s in samples),
        "errors": {ref: error.code for ref, error in outcome.errors.items()},
        "previous_game_numbers": {"image_s": "35-79", "mesh_s": "170-260",
                                  "per_asset_s": 251},
    }
    (out / "summary.json").write_text(json.dumps(summary, indent=2))
    print(json.dumps(summary, indent=2))
    return 0 if outcome.progress.state == "succeeded" else 1


if __name__ == "__main__":
    raise SystemExit(main())
