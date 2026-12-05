"""Break a process working set down by backing: each mapped file, private, image.

Windows only, stdlib ctypes. QueryWorkingSet lists every resident page of the
process; VirtualQueryEx + GetMappedFileNameW say what backs each region. This
separates the memory-mapped GGUF splits (reclaimable file cache) from private
host memory, which Get-Process cannot do.

Usage: python ws_breakdown.py <pid>
"""

from __future__ import annotations

import bisect
import ctypes
import ctypes.wintypes as wt
import sys
from collections import defaultdict

_k32 = ctypes.WinDLL("kernel32", use_last_error=True)
_psapi = ctypes.WinDLL("psapi", use_last_error=True)
_k32.OpenProcess.restype = wt.HANDLE
_k32.VirtualQueryEx.argtypes = [wt.HANDLE, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_size_t]
_k32.VirtualQueryEx.restype = ctypes.c_size_t
_psapi.GetMappedFileNameW.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.LPWSTR, wt.DWORD]
_psapi.QueryWorkingSet.argtypes = [wt.HANDLE, ctypes.c_void_p, wt.DWORD]

PAGE = 4096
GIB = 1024 ** 3
MEM_COMMIT, MEM_PRIVATE, MEM_MAPPED, MEM_IMAGE = 0x1000, 0x20000, 0x40000, 0x1000000


class _MBI(ctypes.Structure):
    _fields_ = [("BaseAddress", ctypes.c_void_p), ("AllocationBase", ctypes.c_void_p),
                ("AllocationProtect", wt.DWORD), ("PartitionId", wt.WORD),
                ("RegionSize", ctypes.c_size_t), ("State", wt.DWORD), ("Protect", wt.DWORD),
                ("Type", wt.DWORD)]


def _regions(h: int) -> list[tuple[int, int, str]]:
    """(start, end, label) for committed regions, labels = file name / private / image."""
    out = []
    addr = 0
    mbi = _MBI()
    name = ctypes.create_unicode_buffer(1024)
    while _k32.VirtualQueryEx(h, ctypes.c_void_p(addr), ctypes.byref(mbi), ctypes.sizeof(mbi)):
        base = mbi.BaseAddress or 0
        size = mbi.RegionSize
        if mbi.State == MEM_COMMIT:
            if mbi.Type == MEM_MAPPED:
                n = _psapi.GetMappedFileNameW(h, ctypes.c_void_p(base), name, 1024)
                label = "file:" + (name.value.rsplit("\\", 1)[-1] if n else "<anonymous>")
            elif mbi.Type == MEM_IMAGE:
                label = "image"
            else:
                label = "private"
            out.append((base, base + size, label))
        addr = base + size
        if addr >= 0x7FFFFFFFFFFF:
            break
    return out


def _ws_pages(h: int) -> list[int]:
    n = 1 << 20
    while True:
        buf = (ctypes.c_size_t * (n + 1))()
        if _psapi.QueryWorkingSet(h, buf, ctypes.sizeof(buf)):
            count = buf[0]
            return [buf[i + 1] >> 12 for i in range(count)]
        if ctypes.get_last_error() != 24:  # ERROR_BAD_LENGTH
            raise ctypes.WinError(ctypes.get_last_error())
        n = max(int(buf[0] * 1.2) + 4096, n * 2)


def breakdown(pid: int) -> dict[str, float]:
    h = _k32.OpenProcess(0x0400 | 0x0010, False, pid)  # QUERY_INFORMATION | VM_READ
    if not h:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        regions = _regions(h)
        pages = _ws_pages(h)
    finally:
        _k32.CloseHandle(h)
    starts = [r[0] for r in regions]
    counts: dict[str, int] = defaultdict(int)
    for vpn in pages:
        addr = vpn * PAGE
        i = bisect.bisect_right(starts, addr) - 1
        label = regions[i][2] if i >= 0 and addr < regions[i][1] else "other"
        counts[label] += 1
    # Merge small labels so the output stays readable.
    out: dict[str, float] = defaultdict(float)
    for label, c in counts.items():
        gib = c * PAGE / GIB
        key = label if (label.startswith("file:") and ".gguf" in label) or label in (
            "private", "image") else "other"
        out[key] += gib
    out["total_ws"] = len(pages) * PAGE / GIB
    return {k: round(v, 3) for k, v in sorted(out.items())}


if __name__ == "__main__":
    print(breakdown(int(sys.argv[1])))
