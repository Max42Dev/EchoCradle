"""Stdlib-only process gate: the parent assigns its kill-on-close job before 'go'.

``launch.py <command...>`` runs one per-job worker with stdin closed.
``launch.py --resident <command...>`` runs a resident worker that keeps reading its
job requests from this process's stdin pipe (nothing but 'go' is ever buffered here:
the parent sends its first request only after the worker reported ready).
"""
from __future__ import annotations

import subprocess
import sys


def main() -> int:
    if sys.stdin.buffer.readline() != b"go\n":
        return 1
    if sys.argv[1:2] == ["--resident"]:
        return subprocess.call(sys.argv[2:], stdin=sys.stdin.fileno())
    return subprocess.call(sys.argv[1:], stdin=subprocess.DEVNULL)


if __name__ == "__main__":
    raise SystemExit(main())
