"""Offline implementation of the new startup snapshot contract for boundary tests."""

from types import SimpleNamespace
from contextlib import nullcontext

from orchestrator.config import OrchestratorConfig


def facade(**overrides: object) -> SimpleNamespace:
    states = {name: {"state": "ready", "loaded": False, "warm": False}
              for name in ("agentic", "tts", "stt", "image", "image_to_3d", "animation")}
    return SimpleNamespace(
        **{ "config": OrchestratorConfig(),
            "resolved": SimpleNamespace(to_dict=lambda: {"selections": {}}),
            "capabilities": lambda: {"capabilities": states, "provisioning": {}},
            "ensure_model": lambda modality: None,
            "request": lambda capability: nullcontext(),
            **overrides},
    )