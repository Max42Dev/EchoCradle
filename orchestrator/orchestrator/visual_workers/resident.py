"""Resident visual worker: load a worker module once, then serve jobs over a pipe.

Started by the orchestrator through ``launch.py --resident`` inside a kill-on-close
job object (``sitecustomize`` still blocks non-loopback network)::

    python resident.py <worker module .py> <load arguments...>

The module provides ``load_args(argv)``, ``job_args(argv)``, ``load(args) -> state``
and ``run(state, args) -> report``. Requests arrive as one JSON object per stdin line::

    {"op": "run", "id": 1, "seed": 7, "argv": ["--input", ...], "tmp": "<job scratch>"}
    {"op": "exit"}

Replies are single lines on the ORIGINAL stdout, prefixed with ``PREFIX``; fd 1 is
redirected to stderr first, so prints from libraries can never corrupt the channel.
Before every job the Python, NumPy and torch RNGs are reset to the job seed, so a job
gives the same result as in a fresh process. After every job caches are released and
CUDA is probed; an unhealthy worker replies and exits, and the orchestrator restarts it
for the next job. Errors cross the pipe as exception type names only (no paths/prompts).
"""
from __future__ import annotations

import gc
import importlib.util
import json
import math
import os
import random
import sys
import tempfile
import time
import traceback
from pathlib import Path
from typing import Any

PREFIX = "@@echocradle-resident@@ "


def _memory() -> dict[str, int]:
    """Own resident footprint: CUDA caching-allocator totals plus Windows working set."""
    result: dict[str, int] = {}
    torch = sys.modules.get("torch")
    if torch is not None:
        try:
            if torch.cuda.is_available() and torch.cuda.is_initialized():
                result["cuda_allocated"] = int(torch.cuda.memory_allocated())
                result["cuda_reserved"] = int(torch.cuda.memory_reserved())
                result["cuda_peak_reserved"] = int(torch.cuda.max_memory_reserved())
        except Exception:  # noqa: BLE001 - diagnostics only
            pass
    if os.name == "nt":
        import ctypes
        from ctypes import wintypes

        class Counters(ctypes.Structure):
            _fields_ = [("cb", wintypes.DWORD), ("faults", wintypes.DWORD),
                        *((name, ctypes.c_size_t) for name in (
                            "peak_working_set", "working_set", "peak_paged", "paged",
                            "peak_nonpaged", "nonpaged", "pagefile", "peak_pagefile",
                            "private"))]

        counters = Counters()
        counters.cb = ctypes.sizeof(counters)
        kernel32 = ctypes.WinDLL("kernel32")
        kernel32.GetCurrentProcess.restype = wintypes.HANDLE
        kernel32.K32GetProcessMemoryInfo.argtypes = [wintypes.HANDLE, ctypes.c_void_p,
                                                      wintypes.DWORD]
        kernel32.K32GetProcessMemoryInfo.restype = wintypes.BOOL
        if kernel32.K32GetProcessMemoryInfo(kernel32.GetCurrentProcess(),
                                            ctypes.byref(counters), counters.cb):
            result.update(working_set=int(counters.working_set),
                          peak_working_set=int(counters.peak_working_set),
                          private=int(counters.private))
    return result


def _seed(seed: int) -> None:
    random.seed(seed)
    try:
        import numpy as np
    except ImportError:
        pass
    else:
        np.random.seed(seed)
    torch = sys.modules.get("torch")
    if torch is not None:
        torch.manual_seed(seed)
        if torch.cuda.is_available():
            torch.cuda.manual_seed_all(seed)


def _release() -> None:
    gc.collect()
    torch = sys.modules.get("torch")
    if torch is not None and torch.cuda.is_available() and torch.cuda.is_initialized():
        torch.cuda.empty_cache()


def _healthy() -> bool:
    """A CUDA error poisons the context; never serve another job after one."""
    torch = sys.modules.get("torch")
    if torch is None or not torch.cuda.is_available() or not torch.cuda.is_initialized():
        return True
    try:
        probe = torch.zeros(1, device="cuda")
        probe.add_(1)
        torch.cuda.synchronize()
        return float(probe.item()) == 1.0
    except Exception:  # noqa: BLE001 - any failure means unhealthy
        return False


def _numbers(report: Any) -> dict[str, Any]:
    """Only finite numbers (and one level of timings) leave the worker."""
    if not isinstance(report, dict):
        return {}
    result: dict[str, Any] = {}
    for key, value in report.items():
        if not isinstance(key, str) or len(key) > 64:
            continue
        if isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value):
            result[key] = value
        elif key == "timings" and isinstance(value, dict):
            result[key] = {k: v for k, v in value.items()
                           if isinstance(k, str) and len(k) <= 64
                           and isinstance(v, (int, float)) and not isinstance(v, bool)
                           and math.isfinite(v)}
    return result


def _module(path: Path) -> Any:
    sys.path.insert(0, str(path.parent))
    spec = importlib.util.spec_from_file_location(path.stem, path)
    if spec is None or spec.loader is None:
        raise RuntimeError("Cannot load worker module")
    module = importlib.util.module_from_spec(spec)
    sys.modules[path.stem] = module
    spec.loader.exec_module(module)
    return module


def _request(line: bytes) -> dict[str, Any]:
    request = json.loads(line.decode("utf-8"))
    if not isinstance(request, dict) or request.get("op") not in ("run", "exit"):
        raise ValueError("Invalid resident request")
    if request["op"] == "run":
        if (set(request) != {"op", "id", "seed", "argv", "tmp"}
                or type(request["id"]) is not int or type(request["seed"]) is not int
                or not 0 <= request["seed"] < 2 ** 32
                or not isinstance(request["argv"], list)
                or any(not isinstance(item, str) for item in request["argv"])
                or not isinstance(request["tmp"], str) or not Path(request["tmp"]).is_dir()):
            raise ValueError("Invalid resident request")
    return request


def main() -> int:
    channel = os.fdopen(os.dup(1), "w", encoding="utf-8", newline="\n", buffering=1)
    os.dup2(2, 1)
    sys.stdout = sys.stderr

    def send(message: dict[str, Any]) -> None:
        channel.write(PREFIX + json.dumps(message, allow_nan=False) + "\n")
        channel.flush()

    module = _module(Path(sys.argv[1]).resolve())
    started = time.monotonic()
    _seed(0)
    state = module.load(module.load_args(sys.argv[2:]))
    _release()
    send({"event": "ready", "seconds": round(time.monotonic() - started, 3),
          "memory": _memory()})
    environment = {key: os.environ.get(key) for key in ("TMP", "TEMP", "TMPDIR")}
    for line in iter(sys.stdin.buffer.readline, b""):
        request = _request(line)
        if request["op"] == "exit":
            break
        began = time.monotonic()
        report: Any = None
        error = None
        os.environ.update(TMP=request["tmp"], TEMP=request["tmp"], TMPDIR=request["tmp"])
        tempfile.tempdir = request["tmp"]
        try:
            _seed(request["seed"])
            report = module.run(state, module.job_args(request["argv"]))
        except BaseException as exc:  # noqa: BLE001 - reported by type, traced to stderr
            error = type(exc).__name__
            traceback.print_exc(file=sys.stderr)
        finally:
            tempfile.tempdir = None
            for key, value in environment.items():
                if value is None:
                    os.environ.pop(key, None)
                else:
                    os.environ[key] = value
            report_numbers = _numbers(report)
            report = None
            _release()
        healthy = _healthy()
        send({"event": "done", "id": request["id"], "ok": error is None, "error": error,
              "seconds": round(time.monotonic() - began, 3), "healthy": healthy,
              "report": report_numbers, "memory": _memory()})
        sys.stderr.flush()
        if not healthy:
            return 3
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
