"""The model catalog: a declarative list of open-weight models we know about.

A descriptor is *data*, not code. The planner joins it with a probe report to
decide what this machine can actually run. Nothing here downloads anything.

Licence and ``shippable`` are first-class: the design doc requires the planner
to refuse non-commercial weights in a shipped build (exp. 0103/0104).
"""

from __future__ import annotations

import json
import os
import re
from dataclasses import dataclass, field
from enum import Enum
from pathlib import Path
from typing import Any
from urllib.parse import urlsplit

from .placement import TextPlacement


def validate_asset_url(url: str) -> None:
    """Accept only anonymous, unambiguous HTTPS artifact URLs."""
    if (not isinstance(url, str) or not url or "\\" in url
            or any(character.isspace() or ord(character) < 32 for character in url)):
        raise ValueError("Asset URL must be an anonymous HTTPS URL")
    parsed = urlsplit(url)
    if (parsed.scheme != "https" or not parsed.hostname or parsed.username is not None
            or parsed.password is not None or parsed.query or parsed.fragment):
        raise ValueError("Asset URL must be an anonymous HTTPS URL")
    parsed.port  # Reject malformed ports as well as malformed authorities.


def validate_asset_metadata(sha256: str | None, **sizes: int | None) -> None:
    """No coercion: exact byte counts and published SHA-256 digests only."""
    if sha256 is not None and (not isinstance(sha256, str)
                              or not re.fullmatch(r"[0-9a-f]{64}", sha256)):
        raise ValueError("sha256 must be a lowercase hexadecimal SHA-256 digest")
    for name, value in sizes.items():
        if value is not None and (type(value) is not int or value < 0):
            raise ValueError(f"{name} must be a nonnegative integer byte count")


class Modality(str, Enum):
    """What a model produces; only implemented hosts can serve requests."""

    TEXT = "text"
    TTS = "tts"
    STT = "stt"


@dataclass(frozen=True)
class ModelDescriptor:
    """Everything the orchestrator needs to know about one model.

    ``vram_gb`` is the *peak* footprint the model holds while running a request,
    not its download size (exp. 0105). ``ram_gb`` is the equivalent for CPU-only
    models. ``tier`` is the lowest machine tier that can run it comfortably.
    """

    id: str
    modality: Modality
    family: str
    tier: int
    quality: float
    license: str
    shippable: bool
    url: str
    size_gb: float
    vram_gb: float = 0.0
    ram_gb: float = 0.0
    #: Files that must exist after extraction, relative to the model directory.
    #: Empty means "the download is a single file" (see ``single_file``).
    files: tuple[str, ...] = ()
    #: True when ``url`` points at one file rather than an archive.
    single_file: bool = False
    #: Extra host-specific parameters (voice id, sample rate, ...).
    params: dict[str, Any] = field(default_factory=dict)
    notes: str = ""
    revision: str | None = None
    sha256: str | None = None
    size_bytes: int | None = None
    installed_size_bytes: int | None = None
    temporary_bytes: int | None = None
    #: Non-empty when the model's own licence is not open source / freely
    #: available. Still selectable; remove it once the named alternative is
    #: supported by the game.
    removal_flag: str = ""
    #: Text models that may split between VRAM and system RAM (MoE expert
    #: offload). None keeps the model fully on the GPU at ``vram_gb``.
    placement: TextPlacement | None = None

    def __post_init__(self) -> None:
        if self.placement is not None and (
                not isinstance(self.placement, TextPlacement) or self.modality is not Modality.TEXT):
            raise ValueError("placement is only valid for text models")
        validate_asset_url(self.url)
        validate_asset_metadata(self.sha256, size_bytes=self.size_bytes,
                                installed_size_bytes=self.installed_size_bytes,
                                temporary_bytes=self.temporary_bytes)
        if self.revision is not None and (
            not isinstance(self.revision, str)
            or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:-]*", self.revision)
            or self.revision.lower() in ("main", "master", "latest")
        ):
            raise ValueError("revision must identify a pinned artifact")

    @property
    def is_cpu_only(self) -> bool:
        """True when the model never needs VRAM (speech, per exp. 0109)."""
        return self.vram_gb <= 0.0

    def to_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "modality": self.modality.value,
            "family": self.family,
            "tier": self.tier,
            "quality": self.quality,
            "license": self.license,
            "shippable": self.shippable,
            "url": self.url,
            "size_gb": self.size_gb,
            "vram_gb": self.vram_gb,
            "ram_gb": self.ram_gb,
            "files": list(self.files),
            "single_file": self.single_file,
            "params": self.params,
            "notes": self.notes,
            **({"removal_flag": self.removal_flag} if self.removal_flag else {}),
            **({"placement": self.placement.to_dict()} if self.placement else {}),
            **{name: getattr(self, name) for name in (
                "revision", "sha256", "size_bytes", "installed_size_bytes", "temporary_bytes",
            ) if getattr(self, name) is not None},
        }

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> ModelDescriptor:
        return cls(
            id=data["id"],
            modality=Modality(data["modality"]),
            family=data["family"],
            tier=int(data["tier"]),
            quality=float(data["quality"]),
            license=data["license"],
            shippable=bool(data["shippable"]),
            url=data["url"],
            size_gb=float(data["size_gb"]),
            vram_gb=float(data.get("vram_gb", 0.0)),
            ram_gb=float(data.get("ram_gb", 0.0)),
            files=tuple(data.get("files", ())),
            single_file=bool(data.get("single_file", False)),
            params=dict(data.get("params", {})),
            notes=data.get("notes", ""),
            revision=data.get("revision"),
            sha256=data.get("sha256"),
            size_bytes=data.get("size_bytes"),
            installed_size_bytes=data.get("installed_size_bytes"),
            temporary_bytes=data.get("temporary_bytes"),
            removal_flag=str(data.get("removal_flag", "")),
            placement=(TextPlacement.from_dict(data["placement"])
                       if "placement" in data else None),
        )


class Catalog:
    """An immutable, queryable set of :class:`ModelDescriptor`."""

    def __init__(
        self,
        models: list[ModelDescriptor],
        *,
        preferred_models: dict[Modality, str] | None = None,
    ) -> None:
        self._models = {m.id: m for m in models}
        self._preferred_models = dict(preferred_models or {})

    def preferred_model_id(self, modality: Modality) -> str | None:
        """A soft preference, not an exemption from planner eligibility checks."""
        return self._preferred_models.get(modality)

    def __len__(self) -> int:
        return len(self._models)

    def __iter__(self):
        return iter(self._models.values())

    def get(self, model_id: str) -> ModelDescriptor:
        try:
            return self._models[model_id]
        except KeyError as exc:
            raise KeyError(f"unknown model id: {model_id!r}") from exc

    def by_modality(self, modality: Modality) -> list[ModelDescriptor]:
        """Return models of one modality, best quality first."""
        return sorted(
            (m for m in self._models.values() if m.modality is modality),
            key=lambda m: (-m.quality, m.tier),
        )

    def add(self, model: ModelDescriptor) -> None:
        self._models[model.id] = model

    @classmethod
    def from_json(cls, path: str | Path) -> Catalog:
        data = json.loads(Path(path).read_text(encoding="utf-8"))
        return cls(
            [ModelDescriptor.from_dict(m) for m in data["models"]],
            preferred_models={
                Modality(key): value for key, value in data.get("preferred_models", {}).items()
            },
        )

    @classmethod
    def default(cls, path: str | Path | None = None) -> Catalog:
        """Explicit path, then environment override, then the packaged defaults."""
        selected = path or os.environ.get("ECHOCRADLE_MODEL_CATALOG")
        return cls.from_json(selected or Path(__file__).with_name("catalog.json"))
