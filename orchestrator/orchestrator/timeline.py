"""What ran when, from the ``timeline`` lines every service run writes (``service_log.py``).

``python -m orchestrator.timeline [service.log]`` prints the newest (or given) log as a
timeline: when each job waited (and why), loaded its model and ran.
"""

from __future__ import annotations

import argparse
import json
import sys
from dataclasses import dataclass, field
from datetime import datetime, timedelta
from pathlib import Path
from statistics import median
from typing import Iterable

from .paths import app_dir
from .service_log import MARK


@dataclass
class Row:
    """One job or one model load; ``spans`` are (kind, start, end) in log time."""

    name: str
    state: str = "unfinished"
    spans: list[tuple[str, datetime, datetime]] = field(default_factory=list)
    waits: dict[str, float] = field(default_factory=dict)
    note: str = ""
    _open: tuple[str, datetime, str] | None = None

    def enter(self, kind: str, now: datetime, why: str = "") -> None:
        self.close(now)
        self._open = (kind, now, why)

    def close(self, now: datetime) -> None:
        if self._open is not None:
            kind, start, why = self._open
            self.spans.append((kind, start, now))
            if kind == "wait":
                self.waits[why] = self.waits.get(why, 0.0) + (now - start).total_seconds()
            self._open = None

    def seconds(self, kind: str) -> float:
        return sum((end - start).total_seconds() for k, start, end in self.spans if k == kind)


def read(lines: Iterable[str]) -> list[Row]:
    """The rows of a service log, in order of their first event."""
    rows: list[Row] = []
    jobs: dict[str, Row] = {}
    loads: dict[str, Row] = {}
    decisions: list[float] = []
    decided: Row | None = None
    failures: dict[str, int] = {}
    now: datetime | None = None
    for line in lines:
        stamp, found, data = line.partition(MARK)
        if not found:
            continue
        try:
            now = datetime.strptime(stamp[:23], "%Y-%m-%d %H:%M:%S,%f")
            event = json.loads(data)
            kind = event["event"]
        except (ValueError, KeyError, TypeError):
            continue
        if kind in ("load", "loaded", "load_failed", "unload"):
            role = event.get("role", "?")
            if kind == "load":
                loads[role] = Row(f"load {role}")
                loads[role].enter("load", now)
                rows.append(loads[role])
            elif kind == "unload":
                rows.append(Row(f"unload {role}", "done", [("unload", now, now)]))
            elif role in loads:
                row = loads.pop(role)
                row.close(now)
                row.state = "done" if kind == "loaded" else "failed"
            continue
        if kind in ("decide", "decide_failed"):  # Hundreds of short ones share one row.
            if decided is None:
                decided = Row("decisions", "done")
                rows.append(decided)
            if kind == "decide":
                took = float(event.get("ms", 0))
                decisions.append(took)
                decided.spans.append(("run", now - timedelta(milliseconds=took), now))
            else:
                decided.spans.append(("wait", now, now))
                why = f"failed: {event.get('error', '?')}"
                failures[why] = failures.get(why, 0) + 1
            continue
        identifier = event.get("job", "?")
        if kind == "queued":
            jobs[identifier] = Row(event.get("ref") or f"{event.get('role')} {identifier}")
            jobs[identifier].enter("wait", now, "queued")
            rows.append(jobs[identifier])
        row = jobs.get(identifier)
        if row is None:
            continue
        if kind == "wait":
            row.enter("wait", now, " ".join(filter(None, (event.get("reason"),
                                                          event.get("resource")))))
        elif kind == "start":
            if event.get("place"):
                row.name += f" @{event['place']}"  # Another PC runs it.
            row.enter("load", now)  # Until its model is loaded (at once if it already is).
        elif kind == "ready":
            row.enter("run", now)
        elif kind == "end":
            row.close(now)
            row.state = event.get("state", "?")
    if decided is not None:
        notes = ([f"{len(decisions)} x, median {median(decisions):.0f} ms, "
                  f"longest {max(decisions):.0f} ms"] if decisions else [])
        decided.note = ", ".join(notes + [f"{count} x {why}" for why, count in failures.items()])
    if now is not None:
        for row in rows:
            row.close(now)  # Still going when the log ended.
    return rows


def render(rows: list[Row], width: int = 60) -> str:
    """The rows as text, with a bar each: ``.`` waiting, ``~`` loading, ``#`` running."""
    spans = [span for row in rows for span in row.spans]
    if not spans:
        return "No timeline in this log."
    first = min(start for _, start, _ in spans)
    total = max((max(end for _, _, end in spans) - first).total_seconds(), 1e-3)

    def cell(moment: datetime) -> int:
        return min(width - 1, int((moment - first).total_seconds() / total * width))

    size = max(len(row.name) for row in rows)
    out = [f"{first:%Y-%m-%d %H:%M:%S}, {total:.0f} s   . waiting  ~ loading  # running  x unload",
           f"{'':{size}}  {'start':8} {'wait':>6} {'load':>6} {'run':>6}"]
    for row in rows:
        bar = [" "] * width
        for kind, start, end in row.spans:
            for index in range(cell(start), cell(end) + 1):
                bar[index] = {"wait": ".", "load": "~", "run": "#", "unload": "x"}[kind]
        notes = [f"{why} {seconds:.0f}s" for why, seconds in row.waits.items() if seconds >= 1]
        if row.note:
            notes.append(row.note)
        if row.state not in ("succeeded", "done"):
            notes.insert(0, row.state)
        out.append(f"{row.name:{size}}  {row.spans[0][1]:%H:%M:%S} {row.seconds('wait'):6.1f} "
                   f"{row.seconds('load'):6.1f} {row.seconds('run'):6.1f} |{''.join(bar)}| "
                   f"{', '.join(notes)}".rstrip())
    return "\n".join(out)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Print what the service ran when")
    parser.add_argument("log", type=Path, nargs="?", help="default: the newest service log")
    path = parser.parse_args(argv).log
    if path is None:
        logs = sorted((app_dir(create=False) / "logs").glob("service-*.log"))
        if not logs:
            print("No service log yet.", file=sys.stderr)
            return 1
        path = logs[-1]
    print(path)
    with path.open(encoding="utf-8", errors="replace") as lines:
        print(render(read(lines)))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
