"""Resident visual worker lifecycle with a real process tree and a CPU-only fake module.

No models: the fake module counts loads in a marker file and returns RNG draws, so
the tests observe load-once, per-job seeding, kill-on-cancel/timeout, restart through
admission, and eviction of an idle resident worker under memory pressure.
"""
from __future__ import annotations

import json
import os
import sys
import threading
import time
from dataclasses import replace
from pathlib import Path
from types import SimpleNamespace

import pytest

from orchestrator import visual
from orchestrator.admission import RuntimeAdmission
from orchestrator.storage import ManagedStorage
from orchestrator.visual import ResidentWorker, VisualCancelled, VisualError
from orchestrator.visual_deployment import VisualHost
from test_resolution import config, hardware, pipeline

FAKE_MODULE = '''
import argparse, os, random, time
from pathlib import Path

def load_args(argv):
    parser = argparse.ArgumentParser()
    parser.add_argument("--marker", type=Path, required=True)
    return parser.parse_args(argv)

def job_args(argv):
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--sleep", type=float, default=0)
    parser.add_argument("--fail", action="store_true")
    return parser.parse_args(argv)

def load(args):
    with args.marker.open("a") as stream:
        stream.write("load\\n")
    print("library noise on stdout", flush=True)
    return {"pid": os.getpid()}

def run(state, args):
    print("more noise", flush=True)
    if args.fail:
        raise RuntimeError("private path C:/secret must not cross the pipe")
    time.sleep(args.sleep)
    import numpy as np
    args.output.write_text(f"{state['pid']} {random.random()!r} {np.random.rand()!r} "
                           f"{os.environ['TMP']}")
    return {"value": 1.5, "timings": {"step": 0.25}, "path": "C:/secret"}
'''


def alive(pid: int) -> bool:
    if os.name != "nt":
        try:
            os.kill(pid, 0)
        except OSError:
            return False
        return True
    import ctypes
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenProcess.restype = wintypes.HANDLE
    handle = kernel32.OpenProcess(0x1000, False, pid)  # QUERY_LIMITED_INFORMATION
    if not handle:
        return False
    try:
        code = wintypes.DWORD()
        kernel32.GetExitCodeProcess(handle, ctypes.byref(code))
        return code.value == 259  # STILL_ACTIVE
    finally:
        kernel32.CloseHandle(handle)


@pytest.fixture
def module(tmp_path):
    path = tmp_path / "fake_worker.py"
    path.write_text(FAKE_MODULE, encoding="utf-8")
    return path


def start(tmp_path: Path, module: Path, name: str = "worker") -> ResidentWorker:
    scratch = tmp_path / f"{name}-scratch"
    scratch.mkdir()
    env = dict(os.environ, ECHOCRADLE_VISUAL_PYTHON=sys.executable,
               PYTHONPATH=str(visual.WORKERS), PYTHONHASHSEED="0")
    worker = ResidentWorker(
        [sys.executable, str(visual.WORKERS / "resident.py"), str(module),
         "--marker", str(tmp_path / f"{name}.loads")],
        cwd=scratch, env=env, scratch=scratch, log=tmp_path / f"{name}.stderr.log")
    worker.start(timeout=60)
    return worker


def job(worker: ResidentWorker, tmp_path: Path, seed: int, *extra: str,
        timeout: float = 30, should_stop=None) -> list[str]:
    folder = tmp_path / f"job-{time.monotonic_ns()}"
    folder.mkdir()
    output = folder / "out.txt"
    reply = worker.call(["--output", str(output), *extra], seed=seed, tmp=folder,
                        timeout=timeout, should_stop=should_stop)
    assert reply["ok"] is True and reply["healthy"] is True
    return output.read_text().split(" ")


def test_loads_once_serves_many_jobs_and_reseeds_every_job(tmp_path, module):
    worker = start(tmp_path, module)
    try:
        assert worker.load_seconds is not None and worker.load_seconds >= 0
        first = job(worker, tmp_path, 7)
        second = job(worker, tmp_path, 8)
        again = job(worker, tmp_path, 7)
        assert (tmp_path / "worker.loads").read_text() == "load\n"
        assert first[0] == second[0] == again[0]  # One process for every job.
        # The same seed gives the same Python and NumPy draws as a fresh process would.
        assert first[1:3] == again[1:3] and first[1:3] != second[1:3]
        # Each job gets its own temporary directory.
        assert first[3] != again[3] and Path(first[3]).name.startswith("job-")
        assert worker.jobs == 3
        assert "library noise" in (tmp_path / "worker.stderr.log").read_text()
    finally:
        worker.kill()
    assert not worker.alive and not alive(int(first[0]))
    assert not (tmp_path / "worker-scratch").exists()


def test_reply_carries_numbers_only_and_job_errors_by_type(tmp_path, module):
    worker = start(tmp_path, module)
    try:
        folder = tmp_path / "numbers"
        folder.mkdir()
        reply = worker.call(["--output", str(folder / "o.txt")], seed=1, tmp=folder,
                            timeout=30)
        assert reply["report"] == {"value": 1.5, "timings": {"step": 0.25}}
        with pytest.raises(VisualError) as caught:
            worker.call(["--output", str(folder / "o.txt"), "--fail"], seed=1, tmp=folder,
                        timeout=30)
        assert "RuntimeError" in str(caught.value) and "secret" not in str(caught.value)
        # An orderly job error leaves a healthy worker serving the next job.
        assert worker.alive
        job(worker, tmp_path, 2)
    finally:
        worker.kill()


def test_cancel_kills_the_tree_and_never_waits_for_the_job(tmp_path, module):
    worker = start(tmp_path, module)
    pid = int(job(worker, tmp_path, 1)[0])
    flag = threading.Event()
    threading.Timer(0.3, flag.set).start()
    began = time.monotonic()
    with pytest.raises(VisualCancelled):
        job(worker, tmp_path, 1, "--sleep", "30", should_stop=flag.is_set)
    assert time.monotonic() - began < 10
    assert not worker.alive and not alive(pid)
    with pytest.raises(VisualError, match="not running"):
        job(worker, tmp_path, 1)


def test_cancelling_one_job_does_not_fail_the_others_using_the_worker(tmp_path, module):
    worker = start(tmp_path, module)
    try:
        pid = job(worker, tmp_path, 1)[0]
        flag = threading.Event()
        threading.Timer(0.3, flag.set).start()
        with worker.using(), worker.using():  # The cancelled job and one between two steps.
            with pytest.raises(VisualCancelled):
                job(worker, tmp_path, 1, "--sleep", "1", should_stop=flag.is_set)
            assert job(worker, tmp_path, 1)[0] == pid  # Same process: nothing was killed.
        flag.clear()
        threading.Timer(0.3, flag.set).start()
        with worker.using(), pytest.raises(VisualCancelled):  # Alone: stops at once.
            job(worker, tmp_path, 1, "--sleep", "30", should_stop=flag.is_set)
        assert not worker.alive
    finally:
        worker.kill()


def test_timeout_kills_the_tree(tmp_path, module):
    worker = start(tmp_path, module)
    pid = int(job(worker, tmp_path, 1)[0])
    with pytest.raises(TimeoutError):
        job(worker, tmp_path, 1, "--sleep", "30", timeout=0.5)
    assert not worker.alive and not alive(pid)


def test_load_failure_is_reported_and_cleaned_up(tmp_path):
    broken = tmp_path / "broken.py"
    broken.write_text("def load_args(argv):\n    raise SystemExit(4)\n", encoding="utf-8")
    with pytest.raises(VisualError, match="exited"):
        start(tmp_path, broken)


class Backend:
    """Just enough of VisualBackend for hosts: real resident workers of the fake module."""

    def __init__(self, tmp_path: Path, module: Path) -> None:
        self.tmp_path, self.module = tmp_path, module
        self.workers: dict[str, ResidentWorker] = {}
        self.config_path = tmp_path / "visual.json"

    def pipeline_availability(self, stage, pipeline_id, pins=True):
        return {"available": True, "reasons": []}

    def open_worker(self, stage, pipeline_id, should_stop=None):
        self.close_worker(pipeline_id)
        name = pipeline_id.split(":")[0]
        scratch = self.tmp_path / f"{name}-scratch"
        if scratch.exists():
            import shutil
            shutil.rmtree(scratch)
        self.workers[pipeline_id] = start(self.tmp_path, self.module, name)
        return self.workers[pipeline_id]

    def close_worker(self, pipeline_id):
        worker = self.workers.pop(pipeline_id, None)
        if worker is not None:
            worker.kill()


@pytest.fixture
def resident_rig(tmp_path, module):
    backend = Backend(tmp_path, module)
    hosts = {"image": VisualHost(visual.DREAMSHAPER, "image", backend),
             "image_to_3d": VisualHost("triposg:cuda", "image_to_3d", backend)}
    selections = {
        "image": replace(pipeline("visual:image", "image", vram=4), id=visual.DREAMSHAPER,
                         model_ids=(), resident_vram_gib=2),
        "image_to_3d": replace(pipeline("visual:image_to_3d", "image_to_3d", vram=12),
                               id="triposg:cuda", model_ids=(), resident_vram_gib=5),
    }
    total = [20.0]

    def snapshot():
        used = sum(selections[role].resident_vram_gib for role, host in hosts.items()
                   if host.loaded_model_id)
        return hardware(total[0] - used)

    storage = ManagedStorage(tmp_path / "store", min_free_gib=0)
    admission = RuntimeAdmission(
        SimpleNamespace(selections=selections, config=config(),
                        budget=SimpleNamespace(device_id="cuda:0")),
        storage, hosts, snapshot, lambda role: hosts[role].load())
    yield SimpleNamespace(admission=admission, hosts=hosts, backend=backend, total=total,
                          tmp=tmp_path)
    admission.stop()
    storage.close()


def run_job(rig, role: str, seed: int, *extra: str, should_stop=None) -> list[str]:
    ticket = rig.admission.admit(role)
    with rig.admission.use(ticket) as host:
        return job(host.worker, rig.tmp, seed, *extra, should_stop=should_stop)


def loads(rig, name: str) -> int:
    path = rig.tmp / f"{name}.loads"
    return path.read_text().count("load") if path.exists() else 0


def test_host_stays_loaded_between_jobs_and_restarts_after_a_kill(resident_rig):
    rig = resident_rig
    first = run_job(rig, "image", 3)
    second = run_job(rig, "image", 3)
    assert loads(rig, "dreamshaper-8") == 1
    assert first[0] == second[0] and first[1:3] == second[1:3]
    assert rig.hosts["image"].loaded_model_id == visual.DREAMSHAPER
    with pytest.raises(VisualCancelled):  # Before it reached the worker: nothing to kill.
        run_job(rig, "image", 3, "--sleep", "30", should_stop=lambda: True)
    assert rig.hosts["image"].loaded_model_id == visual.DREAMSHAPER
    checks = iter([False])
    with pytest.raises(VisualCancelled):
        run_job(rig, "image", 3, "--sleep", "30", should_stop=lambda: next(checks, True))
    # The killed worker no longer counts as resident; the next job reloads it.
    assert rig.hosts["image"].loaded_model_id is None
    assert not alive(int(first[0]))
    third = run_job(rig, "image", 3)
    assert loads(rig, "dreamshaper-8") == 2
    assert third[0] != first[0] and third[1:3] == first[1:3]  # Same seed, same draws.
    assert rig.hosts["image"].loads == 2


def test_idle_resident_worker_is_evicted_under_pressure_and_its_memory_freed(resident_rig):
    rig = resident_rig
    image = run_job(rig, "image", 1)
    rig.total[0] = 13.0  # 13 - 2 resident = 11 < 12 GiB mesh peak: the idle image worker goes
    mesh = run_job(rig, "image_to_3d", 1)
    assert rig.admission.evictions == ["image"]
    assert rig.hosts["image"].loaded_model_id is None and not alive(int(image[0]))
    assert rig.hosts["image_to_3d"].loaded_model_id == "triposg:cuda" and alive(int(mesh[0]))
    assert json.dumps(rig.admission.status())  # Serializable diagnostics.


def test_cancelling_during_a_model_load_aborts_the_load(tmp_path):
    slow = tmp_path / "slow.py"
    slow.write_text(FAKE_MODULE.replace('    return {"pid": os.getpid()}',
                                        '    time.sleep(60)\n    return {"pid": os.getpid()}'),
                    encoding="utf-8")
    scratch = tmp_path / "slow-scratch"
    scratch.mkdir()
    env = dict(os.environ, ECHOCRADLE_VISUAL_PYTHON=sys.executable,
               PYTHONPATH=str(visual.WORKERS))
    worker = ResidentWorker([sys.executable, str(visual.WORKERS / "resident.py"), str(slow),
                             "--marker", str(tmp_path / "slow.loads")],
                            cwd=scratch, env=env, scratch=scratch)
    flag = threading.Event()
    threading.Timer(0.5, flag.set).start()
    began = time.monotonic()
    with pytest.raises(VisualCancelled):
        worker.start(timeout=120, should_stop=flag.is_set)
    assert time.monotonic() - began < 15 and not worker.alive
