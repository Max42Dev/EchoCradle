"""The log file of each service run, and its ``timeline`` lines (printed by ``timeline.py``)."""

from __future__ import annotations

import json
import logging
from datetime import datetime
from pathlib import Path
from typing import Any

from .paths import logs_dir

MARK = "timeline "
#: Service logs kept in ``logs_dir()``.
KEEP_LOGS = 20


def record(log: logging.Logger, event: str, **fields: Any) -> None:
    """Log one event; empty fields are left out. Never pass prompts or file paths."""
    data = {key: value for key, value in fields.items() if value not in (None, "", [], ())}
    log.info("%s%s", MARK, json.dumps({"event": event, **data}))


def new_log_path() -> Path:
    """A log file for this service run; the oldest ones beyond ``KEEP_LOGS`` are deleted."""
    folder = logs_dir()
    for old in sorted(folder.glob("service-*.log"))[:-(KEEP_LOGS - 1)]:
        old.unlink(missing_ok=True)
    return folder / f"service-{datetime.now():%Y%m%d-%H%M%S}.log"
