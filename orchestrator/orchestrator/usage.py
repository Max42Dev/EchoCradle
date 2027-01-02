"""How much RAM and VRAM the processes of each model use right now (Windows).

``nvidia-smi`` gives no VRAM per process under Windows, but Windows counts it itself (the
"GPU Process Memory" performance counters, which the Task Manager shows too). RAM is the
working set: the physical memory a process holds. Both are only for looking at
(``inspection``); admission keeps deciding from the device's free memory.

A model that runs inside the service's own process (speech) cannot be measured apart.
"""

from __future__ import annotations

import ctypes
import os
import re
import sys
from collections.abc import Mapping
from dataclasses import dataclass

GIB = 1024 ** 3
_PID = re.compile(r"pid_(\d+)_")
_COUNTER = r"\GPU Process Memory(*)\Dedicated Usage"
#: No process holds more; the counter of a program without real GPU memory can be nonsense.
_PLAUSIBLE_BYTES = 1024 * GIB


@dataclass(frozen=True)
class Usage:
    #: ``None``: Windows gave no figure.
    vram_gib: float | None
    ram_gib: float


def measure(roots: Mapping[str, tuple[int, ...]]) -> dict[str, Usage]:
    """What each name's process trees hold; names without a living process are left out."""
    if sys.platform != "win32" or not any(roots.values()):
        return {}
    try:
        parents = _parents()
    except OSError:
        return {}
    dedicated = _dedicated_bytes()
    found = {}
    for name, pids in roots.items():
        tree = descendants(pids, parents)
        if tree:
            found[name] = Usage(
                None if dedicated is None else sum(dedicated.get(pid, 0) for pid in tree) / GIB,
                sum(_working_set(pid) for pid in tree) / GIB)
    return found


def descendants(roots: tuple[int, ...], parents: Mapping[int, int]) -> set[int]:
    """The living ``roots`` and every process started below them."""
    tree = {pid for pid in roots if pid in parents}
    frontier = set(tree)
    while frontier:
        frontier = {pid for pid, parent in parents.items() if parent in frontier} - tree
        tree |= frontier
    return tree


def is_running(pid: int) -> bool:
    if sys.platform != "win32":
        try:
            os.kill(pid, 0)
        except ProcessLookupError:
            return False
        except PermissionError:
            pass
        return True
    kernel = _kernel()
    handle = kernel.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not handle:
        return False
    try:
        code = ctypes.c_uint32()
        return bool(kernel.GetExitCodeProcess(handle, ctypes.byref(code))) and code.value == 259
    finally:
        kernel.CloseHandle(handle)


# -- Windows -----------------------------------------------------------------------------


class _ProcessEntry(ctypes.Structure):
    _fields_ = [("size", ctypes.c_uint32), ("usage", ctypes.c_uint32), ("pid", ctypes.c_uint32),
                ("heap", ctypes.c_size_t), ("module", ctypes.c_uint32),
                ("threads", ctypes.c_uint32), ("parent", ctypes.c_uint32),
                ("priority", ctypes.c_int32), ("flags", ctypes.c_uint32),
                ("name", ctypes.c_wchar * 260)]


class _MemoryCounters(ctypes.Structure):
    _fields_ = [("size", ctypes.c_uint32), ("faults", ctypes.c_uint32),
                *((name, ctypes.c_size_t) for name in (
                    "peak_working_set", "working_set", "peak_paged", "paged", "peak_nonpaged",
                    "nonpaged", "pagefile", "peak_pagefile"))]


class _CounterValue(ctypes.Structure):
    _fields_ = [("name", ctypes.c_wchar_p), ("status", ctypes.c_uint32),
                ("value", ctypes.c_int64)]


def _kernel() -> ctypes.WinDLL:
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    handle = ctypes.c_void_p
    kernel.OpenProcess.restype = handle
    kernel.OpenProcess.argtypes = [ctypes.c_uint32, ctypes.c_int32, ctypes.c_uint32]
    kernel.GetExitCodeProcess.argtypes = [handle, ctypes.c_void_p]
    kernel.CloseHandle.argtypes = [handle]
    kernel.CreateToolhelp32Snapshot.restype = handle
    kernel.CreateToolhelp32Snapshot.argtypes = [ctypes.c_uint32, ctypes.c_uint32]
    kernel.Process32FirstW.argtypes = kernel.Process32NextW.argtypes = [handle, ctypes.c_void_p]
    kernel.K32GetProcessMemoryInfo.argtypes = [handle, ctypes.c_void_p, ctypes.c_uint32]
    return kernel


def _parents() -> dict[int, int]:
    """Every process -> the one that started it."""
    kernel = _kernel()
    snapshot = kernel.CreateToolhelp32Snapshot(2, 0)  # TH32CS_SNAPPROCESS
    if snapshot in (None, ctypes.c_void_p(-1).value):
        raise OSError("No process list")
    try:
        entry = _ProcessEntry(size=ctypes.sizeof(_ProcessEntry))
        found, more = {}, kernel.Process32FirstW(snapshot, ctypes.byref(entry))
        while more:
            found[entry.pid] = entry.parent
            more = kernel.Process32NextW(snapshot, ctypes.byref(entry))
        found.pop(0, None)  # The idle process is its own parent.
        return found
    finally:
        kernel.CloseHandle(snapshot)


def _working_set(pid: int) -> int:
    kernel = _kernel()
    handle = kernel.OpenProcess(0x1000, False, pid)
    if not handle:
        return 0  # It ended meanwhile.
    try:
        counters = _MemoryCounters(size=ctypes.sizeof(_MemoryCounters))
        done = kernel.K32GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.size)
        return int(counters.working_set) if done else 0
    finally:
        kernel.CloseHandle(handle)


def _dedicated_bytes() -> dict[int, int] | None:
    """Process -> its dedicated GPU memory; ``None`` when Windows does not count it."""
    try:
        pdh = ctypes.WinDLL("pdh.dll", winmode=0x00000800)  # From System32 only.
    except OSError:
        return None
    handle, size = ctypes.c_void_p, ctypes.c_uint32
    pdh.PdhOpenQueryW.argtypes = [ctypes.c_wchar_p, ctypes.c_size_t, ctypes.c_void_p]
    pdh.PdhAddEnglishCounterW.argtypes = [handle, ctypes.c_wchar_p, ctypes.c_size_t,
                                          ctypes.c_void_p]
    pdh.PdhCollectQueryData.argtypes = pdh.PdhCloseQuery.argtypes = [handle]
    pdh.PdhGetFormattedCounterArrayW.argtypes = [handle, size, ctypes.c_void_p, ctypes.c_void_p,
                                                 ctypes.c_void_p]
    query, counter = handle(), handle()
    if pdh.PdhOpenQueryW(None, 0, ctypes.byref(query)):
        return None
    try:
        if (pdh.PdhAddEnglishCounterW(query, _COUNTER, 0, ctypes.byref(counter))
                or pdh.PdhCollectQueryData(query)):
            return None
        length, count = size(0), size(0)
        large = 0x400  # PDH_FMT_LARGE
        pdh.PdhGetFormattedCounterArrayW(counter, large, ctypes.byref(length),
                                         ctypes.byref(count), None)
        if not length.value:
            return None
        buffer = ctypes.create_string_buffer(length.value)
        if pdh.PdhGetFormattedCounterArrayW(counter, large, ctypes.byref(length),
                                            ctypes.byref(count), buffer):
            return None
        found: dict[int, int] = {}
        for item in ctypes.cast(buffer, ctypes.POINTER(_CounterValue * count.value)).contents:
            match = _PID.match(item.name or "")
            if match and item.status in (0, 1) and 0 < item.value < _PLAUSIBLE_BYTES:
                pid = int(match[1])
                found[pid] = found.get(pid, 0) + item.value  # One entry per GPU.
        return found
    finally:
        pdh.PdhCloseQuery(query)
