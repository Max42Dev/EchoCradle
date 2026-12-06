"""Before starting the service: are all selected assets already installed?

The service queues downloads for anything missing at startup; this run must not
download, so every adapter's ``is_ready`` must be true first. Nothing is fetched
or loaded here (``ModelOrchestrator`` is constructed, never started).
Run from orchestrator/: ../.venv/Scripts/python.exe <this file>
"""
from __future__ import annotations

import json
import time
from pathlib import Path

from orchestrator.orchestrator import ModelOrchestrator

RESULTS = Path(__file__).resolve().parents[1] / "results"
config = RESULTS / "orchestrator.qwen4.json"
mo = ModelOrchestrator(config, resolved_path=RESULTS / "preflight.resolved.json")
try:
    adapters = mo.provisioning._assets
    report = {}
    for asset_id, adapter in sorted(adapters.items()):
        began = time.monotonic()
        try:
            ready = bool(adapter.is_ready())
        except Exception as exc:  # noqa: BLE001 - report, do not install
            ready = f"error: {type(exc).__name__}: {exc}"
        report[asset_id] = {"ready": ready, "check_s": round(time.monotonic() - began, 2)}
        print(f"{asset_id:50s} {report[asset_id]}")
    (RESULTS / "preflight.json").write_text(json.dumps(report, indent=1), encoding="utf-8")
finally:
    mo.stop()
