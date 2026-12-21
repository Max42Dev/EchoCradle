"""Strict startup policy, independent of hosts, downloads and resolved choices."""

from __future__ import annotations

import json
import math
import os
import re
from collections.abc import Mapping
from dataclasses import dataclass, field, fields
from pathlib import Path
from types import MappingProxyType
from typing import Any

from .paths import app_dir

#: ``object_3d`` makes objects (Dust), ``image_to_3d`` living subjects (characters,
#: creatures: the mesh the animation chain can rig); one ``image_to_3d`` job kind picks
#: between them with its ``subject``.
CAPABILITIES = ("agentic", "tts", "stt", "image", "object_3d", "image_to_3d", "animation")
# Download and background-load order: speech and reaction models first, then the
# reasoning LLM, then 3D/visual generation (needed only for newly entering entities).
DEFAULT_PRIORITY = ("stt", "tts", "agentic", "image", "object_3d", "image_to_3d", "animation")
#: Most jobs of one role that may run at once (a pipeline's ``parallel_jobs``).
PARALLEL_JOBS_LIMIT = 8
#: Parallel sequences (llama-server slots) of the text model: one for one-shot calls,
#: the rest each hold one conversation's prompt cache. Bounds of ``text_slots``.
DEFAULT_TEXT_SLOTS = 5
TEXT_SLOTS_RANGE = (2, 32)


class ConfigurationError(ValueError):
    """Invalid configuration; safe to surface before any provisioning."""


def finite_nonnegative(value: Any, name: str) -> float:
    """Validate costs without accepting booleans, strings, NaN or infinity."""
    try:
        valid = type(value) in (int, float) and math.isfinite(value) and value >= 0
    except OverflowError:
        valid = False
    if not valid:
        raise ConfigurationError(f"{name} must be a finite nonnegative number")
    return float(value)


def _object(value: Any, allowed: set[str], name: str) -> dict[str, Any]:
    if not isinstance(value, Mapping) or any(not isinstance(k, str) for k in value):
        raise ConfigurationError(f"{name} must be an object")
    unknown = set(value) - allowed
    if unknown:
        raise ConfigurationError(f"Unknown {name} fields: {sorted(unknown)}")
    return dict(value)


@dataclass(frozen=True)
class ResourceConfig:
    game_vram_reserve_gib: float = 5.0
    vram_safety_margin_fraction: float = 0.10
    game_ram_reserve_gib: float = 4.0
    device: str = "auto"
    residency: str = "resident"
    #: Optional VRAM ceiling (GiB) per capability, e.g. {"agentic": 12.0}. The placement
    #: planner gives that role at most this much VRAM; the rest stays free for other models
    #: or the game. Capabilities without an entry use all VRAM the budget leaves them.
    vram_caps: dict[str, float] = field(default_factory=dict)
    #: llama-server slots of the text model, chosen when the orchestrator starts. Slot 0
    #: runs one-shot calls; each other slot keeps one conversation (``conversation_id``)
    #: cached, the least recently used conversation giving up its slot to a new one.
    #: Unused slots cost no KV memory (one shared pool); a hybrid model's recurrent state
    #: costs ``placement.slot_state_vram_gib`` per slot.
    text_slots: int = DEFAULT_TEXT_SLOTS

    def __post_init__(self) -> None:
        for name in ("game_vram_reserve_gib", "vram_safety_margin_fraction",
                     "game_ram_reserve_gib"):
            object.__setattr__(self, name, finite_nonnegative(getattr(self, name), name))
        caps = _object(self.vram_caps, set(CAPABILITIES), "vram_caps")
        object.__setattr__(self, "vram_caps", {
            capability: finite_nonnegative(value, f"vram_caps.{capability}")
            for capability, value in caps.items()
        })
        low, high = TEXT_SLOTS_RANGE
        if type(self.text_slots) is not int or not low <= self.text_slots <= high:
            raise ConfigurationError(f"text_slots must be an integer in {low}..{high}")
        if self.vram_safety_margin_fraction >= 1:
            raise ConfigurationError("vram_safety_margin_fraction must be less than 1")
        if not isinstance(self.device, str) or not self.device.strip():
            raise ConfigurationError("device must be auto or a nonempty device identifier")
        if self.residency not in ("resident", "staged"):
            raise ConfigurationError("residency must be resident or staged")


@dataclass(frozen=True)
class ProvisioningConfig:
    startup_prefetch: bool = True
    #: Load each selected model into memory in ``priority`` order after startup (no inference).
    preload: bool = True
    #: Download and load order (first = earliest).
    priority: tuple[str, ...] = DEFAULT_PRIORITY

    def __post_init__(self) -> None:
        if type(self.startup_prefetch) is not bool:
            raise ConfigurationError("startup_prefetch must be a boolean")
        if type(self.preload) is not bool:
            raise ConfigurationError("preload must be a boolean")
        if (not isinstance(self.priority, (list, tuple))
                or any(not isinstance(v, str) or v not in CAPABILITIES for v in self.priority)
                or len(set(self.priority)) != len(self.priority)):
            raise ConfigurationError("priority must be a unique list of known capabilities")
        # Omitted priorities retain their canonical relative order.
        priority = tuple(self.priority)
        object.__setattr__(self, "priority", priority + tuple(
            capability for capability in CAPABILITIES if capability not in priority
        ))


@dataclass(frozen=True)
class StorageConfig:
    min_free_gib: float = 2.0
    evict_unselected: bool = True

    def __post_init__(self) -> None:
        object.__setattr__(self, "min_free_gib", finite_nonnegative(
            self.min_free_gib, "min_free_gib"
        ))
        if type(self.evict_unselected) is not bool:
            raise ConfigurationError("evict_unselected must be a boolean")


@dataclass(frozen=True)
class OrchestratorConfig:
    schema_version: int = 1
    resources: ResourceConfig = field(default_factory=ResourceConfig)
    pipelines: Mapping[str, str] = field(default_factory=dict)
    provisioning: ProvisioningConfig = field(default_factory=ProvisioningConfig)
    storage: StorageConfig = field(default_factory=StorageConfig)

    def __post_init__(self) -> None:
        if type(self.schema_version) is not int or self.schema_version != 1:
            raise ConfigurationError("Only schema_version 1 is supported")
        for name, expected in (("resources", ResourceConfig),
                               ("provisioning", ProvisioningConfig), ("storage", StorageConfig)):
            if not isinstance(getattr(self, name), expected):
                raise ConfigurationError(f"{name} must be a validated {expected.__name__}")
        choices = _object(self.pipelines, set(CAPABILITIES), "pipelines")
        for capability, choice in choices.items():
            if (not isinstance(choice, str)
                    or choice == "auto"
                    or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:-]*", choice)):
                raise ConfigurationError(f"Invalid pipeline choice for {capability}")
        object.__setattr__(self, "pipelines", MappingProxyType(choices))

    @classmethod
    def from_dict(cls, data: Mapping[str, Any]) -> OrchestratorConfig:
        values = _object(data, {f.name for f in fields(cls)}, "configuration")
        for name, kind in (("resources", ResourceConfig),
                           ("provisioning", ProvisioningConfig), ("storage", StorageConfig)):
            if name in values:
                values[name] = kind(**_object(
                    values[name], {f.name for f in fields(kind)}, name
                ))
        return cls(**values)

    def to_dict(self) -> dict[str, Any]:
        return {
            "schema_version": self.schema_version,
            "resources": {f.name: getattr(self.resources, f.name) for f in fields(ResourceConfig)},
            "pipelines": dict(self.pipelines),
            "provisioning": {
                "startup_prefetch": self.provisioning.startup_prefetch,
                "preload": self.provisioning.preload,
                "priority": list(self.provisioning.priority),
            },
            "storage": {f.name: getattr(self.storage, f.name) for f in fields(StorageConfig)},
        }


def config_path(path: str | Path | None = None) -> Path:
    """Resolve without creating directories: explicit > env > application home."""
    selected = path if path is not None else os.environ.get("ECHOCRADLE_CONFIG")
    if selected is not None:
        if not str(selected).strip():
            raise ConfigurationError("Configuration path must not be empty")
        return Path(selected).expanduser()
    return app_dir(create=False) / "orchestrator.json"


def _unique_object(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise ConfigurationError(f"Duplicate JSON field: {key}")
        result[key] = value
    return result


def load_configuration(path: str | Path | None = None) -> OrchestratorConfig:
    target = config_path(path)
    try:
        text = target.read_text(encoding="utf-8-sig")
    except FileNotFoundError:
        if path is not None or os.environ.get("ECHOCRADLE_CONFIG") is not None:
            raise
        return OrchestratorConfig()
    if not text.strip():
        return OrchestratorConfig()
    try:
        data = json.loads(text, object_pairs_hook=_unique_object,
                          parse_constant=lambda v: (_ for _ in ()).throw(
                              ConfigurationError(f"Invalid JSON constant: {v}")
                          ))
    except json.JSONDecodeError as exc:
        raise ConfigurationError(f"Malformed configuration JSON: {exc}") from exc
    return OrchestratorConfig.from_dict(data)