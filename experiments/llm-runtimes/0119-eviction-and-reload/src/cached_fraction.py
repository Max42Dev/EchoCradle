"""Estimate which share of each file is in the OS page cache, by sampling read latency.

Reads one 4 KiB page at evenly spread offsets (deterministic) and counts reads that
return in under 0.3 ms as cached (a miss costs a disk round trip, several ms on the
model volume). Reads touch ~1 MiB per file, so the probe barely disturbs the cache.

Usage: cached_fraction.py <file> [<file> ...] [--samples N]
"""
from __future__ import annotations

import argparse
import os
import time
from pathlib import Path


def cached_fraction(path: Path, samples: int) -> tuple[float, float]:
    size = path.stat().st_size
    hits, worst = 0, 0.0
    fd = os.open(path, os.O_RDONLY | getattr(os, "O_BINARY", 0))
    try:
        for index in range(samples):
            offset = (size * (2 * index + 1) // (2 * samples)) & ~4095
            os.lseek(fd, offset, os.SEEK_SET)
            began = time.perf_counter()
            os.read(fd, 4096)
            seconds = time.perf_counter() - began
            worst = max(worst, seconds)
            hits += seconds < 0.0003
    finally:
        os.close(fd)
    return hits / samples, worst


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("files", nargs="+", type=Path)
    parser.add_argument("--samples", type=int, default=256)
    args = parser.parse_args()
    for path in args.files:
        share, worst = cached_fraction(path, args.samples)
        print(f"{time.strftime('%H:%M:%S')} {path.name}: {share:.0%} cached "
              f"({args.samples} samples, slowest {worst * 1000:.1f} ms)", flush=True)


if __name__ == "__main__":
    main()
