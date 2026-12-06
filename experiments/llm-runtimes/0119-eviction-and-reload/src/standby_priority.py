"""Which standby priority do pages read by the page-cache warmer land in? (Windows, admin)

Reads 1 GiB slices of an existing file with different open/priority variants and
prints how the standby list's per-priority page counts change after each read
(NtQuerySystemInformation SystemMemoryListInformation). Pages at a low priority are
repurposed before every normal-priority (5) standby page, whatever their age.

Usage: standby_priority.py <file> [slice GiB]   (reads only; slices from the end)
"""
from __future__ import annotations

import ctypes
import os
import sys
import time
from ctypes import wintypes
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[4] / "orchestrator"))
from orchestrator.page_cache import _lower_priority  # noqa: E402

GIB = 1 << 30
PAGE = 4096


class MemoryLists(ctypes.Structure):
    _fields_ = [("zero", ctypes.c_size_t), ("free", ctypes.c_size_t),
                ("modified", ctypes.c_size_t), ("modified_no_write", ctypes.c_size_t),
                ("bad", ctypes.c_size_t), ("standby", ctypes.c_size_t * 8),
                ("repurposed", ctypes.c_size_t * 8), ("modified_pagefile", ctypes.c_size_t)]


def enable_privilege(name: str) -> None:
    advapi = ctypes.windll.advapi32
    token = wintypes.HANDLE()
    advapi.OpenProcessToken(ctypes.windll.kernel32.GetCurrentProcess(), 0x28,
                            ctypes.byref(token))

    class Privileges(ctypes.Structure):
        _fields_ = [("count", wintypes.DWORD), ("luid", ctypes.c_int64),
                    ("attributes", wintypes.DWORD)]

    privileges = Privileges(1, 0, 2)  # SE_PRIVILEGE_ENABLED
    advapi.LookupPrivilegeValueW(None, name, ctypes.byref(ctypes.c_int64.from_buffer(
        privileges, Privileges.luid.offset)))
    advapi.AdjustTokenPrivileges(token, False, ctypes.byref(privileges), 0, None, None)


def lists() -> MemoryLists:
    info = MemoryLists()
    status = ctypes.windll.ntdll.NtQuerySystemInformation(
        80, ctypes.byref(info), ctypes.sizeof(info), None)  # SystemMemoryListInformation
    if status != 0:
        raise OSError(f"NtQuerySystemInformation: 0x{status & 0xFFFFFFFF:08x}")
    return info


def read(path: Path, start: int, size: int, *, sequential: bool, low_io: bool) -> float:
    flags = os.O_RDONLY | os.O_BINARY | (os.O_SEQUENTIAL if sequential else 0)
    fd = os.open(path, flags)
    began = time.monotonic()
    if low_io:
        _lower_priority(fd)
    buffer = bytearray(8 << 20)
    with os.fdopen(fd, "rb", buffering=0) as stream:
        stream.seek(start)
        left = size
        while left > 0:
            got = stream.readinto(memoryview(buffer)[:min(len(buffer), left)])
            if not got:
                break
            left -= got
    return time.monotonic() - began


def main() -> None:
    path = Path(sys.argv[1])
    size = int(float(sys.argv[2] if len(sys.argv) > 2 else 1) * GIB)
    enable_privilege("SeProfileSingleProcessPrivilege")
    end = path.stat().st_size
    variants = [("plain", False, False), ("sequential", True, False),
                ("low-io", False, True), ("sequential+low-io (warmer)", True, True)]
    for index, (name, sequential, low_io) in enumerate(variants):
        start = end - (index + 1) * size
        before = lists()
        seconds = read(path, start, size, sequential=sequential, low_io=low_io)
        time.sleep(2)
        after = lists()
        delta = [round((after.standby[p] - before.standby[p]) * PAGE / GIB, 2) for p in range(8)]
        print(f"{name:28s} {size / GIB:.1f} GiB in {seconds:5.1f} s; standby delta GiB "
              f"by priority 0..7: {delta}", flush=True)
    final = lists()
    print("standby GiB by priority:",
          [round(final.standby[p] * PAGE / GIB, 2) for p in range(8)],
          f"free {final.free * PAGE / GIB:.2f} zero {final.zero * PAGE / GIB:.2f}")


if __name__ == "__main__":
    main()
