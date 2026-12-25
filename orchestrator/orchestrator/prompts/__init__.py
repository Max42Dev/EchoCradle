"""Texts the service itself sends to models; each JSON file is one set of texts."""
from __future__ import annotations

import json
import re
from pathlib import Path
from typing import Any


def load(name: str) -> dict[str, Any]:
    return json.loads(Path(__file__).with_name(f"{name}.json").read_text(encoding="utf-8"))


def fill(text: str, **values: str) -> str:
    """Replace each ``{name}``; an unknown name raises ``KeyError``. Values are inserted as is."""
    return re.sub(r"\{(\w+)\}", lambda match: values[match.group(1)], text)
