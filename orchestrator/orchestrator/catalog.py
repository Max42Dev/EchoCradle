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
from pathlib import Path, PurePosixPath
from typing import Any
from urllib.parse import urlsplit

from .placement import TextPlacement

#: Git refs that float; a pinned artifact never resolves through one of these.
FLOATING_REVISIONS = ("main", "master", "latest")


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


def validate_pinned_url(url: str, revision: str | None) -> None:
    """An anonymous HTTPS URL whose Hugging Face ``/resolve/<ref>/`` is the pinned revision."""
    validate_asset_url(url)
    parsed = urlsplit(url)
    host = parsed.hostname or ""
    if host != "huggingface.co" and not host.endswith(".huggingface.co"):
        return
    parts = parsed.path.split("/")
    if "resolve" not in parts:
        return
    index = parts.index("resolve")
    ref = parts[index + 1] if index + 1 < len(parts) else ""
    if not ref or ref.lower() in FLOATING_REVISIONS or (revision is not None and ref != revision):
        raise ValueError("Hugging Face asset URLs must resolve the pinned revision")


def validate_relative_path(path: str) -> None:
    """A normalised relative POSIX path that stays inside the model directory."""
    if (not isinstance(path, str) or not path or "\\" in path or ":" in path
            or path.startswith("/") or any(ord(character) < 32 for character in path)):
        raise ValueError("Model file path must be a relative POSIX path")
    parts = path.split("/")
    if any(part in ("", ".", "..") for part in parts) or str(PurePosixPath(path)) != path:
        raise ValueError("Model file path must be a normalised relative path")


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


class FileRole(str, Enum):
    """What one file of a multi-file model is for."""

    #: The file a host loads (llama.cpp ``-m``; for split GGUFs the first split).
    MODEL = "model"
    #: Vision projector (llama.cpp ``--mmproj``).
    MMPROJ = "mmproj"
    #: Supporting file found by the host next to the model (e.g. later GGUF splits).
    PART = "part"


@dataclass(frozen=True)
class ModelFile:
    """One pinned download of a multi-file model, installed at ``path`` in its directory."""

    role: FileRole
    path: str
    url: str
    sha256: str
    size_bytes: int

    def __post_init__(self) -> None:
        object.__setattr__(self, "role", FileRole(self.role))
        validate_relative_path(self.path)
        validate_asset_url(self.url)
        if self.sha256 is None or self.size_bytes is None:
            raise ValueError("Every model file needs a published sha256 and size_bytes")
        validate_asset_metadata(self.sha256, size_bytes=self.size_bytes)

    def to_dict(self) -> dict[str, Any]:
        return {"role": self.role.value, "path": self.path, "url": self.url,
                "sha256": self.sha256, "size_bytes": self.size_bytes}

    @classmethod
    def from_dict(cls, data: dict[str, Any]) -> ModelFile:
        return cls(role=FileRole(data["role"]), path=data["path"], url=data["url"],
                   sha256=data["sha256"], size_bytes=data["size_bytes"])


@dataclass(frozen=True)
class ModelDescriptor:
    """Everything the orchestrator needs to know about one model.

    ``vram_gb`` is the *peak* footprint the model holds while running a request,
    not its download size (exp. 0105). ``ram_gb`` is the equivalent for CPU-only
    models. ``tier`` is the lowest machine tier that can run it comfortably.

    Exactly one download layout:

    * single file: ``url`` + ``single_file=True`` (``sha256``/``size_bytes`` pin it);
    * archive: ``url`` + ``files`` that must exist after extraction;
    * multi-file: ``downloads``, each file pinned on its own and installed at its
      ``path`` inside the model directory; one file has the ``model`` role.
    """

    id: str
    modality: Modality
    family: str
    tier: int
    quality: float
    license: str
    shippable: bool
    size_gb: float
    #: The single file or archive. ``None`` for multi-file models (see ``downloads``).
    url: str | None = None
    vram_gb: float = 0.0
    ram_gb: float = 0.0
    #: Files that must exist after extraction, relative to the model directory.
    #: Empty means "the download is a single file" (see ``single_file``).
    files: tuple[str, ...] = ()
    #: True when ``url`` points at one file rather than an archive.
    single_file: bool = False
    #: The pinned files of a multi-file model; empty for single-file/archive models.
    downloads: tuple[ModelFile, ...] = ()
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
        validate_asset_metadata(self.sha256, size_bytes=self.size_bytes,
                                installed_size_bytes=self.installed_size_bytes,
                                temporary_bytes=self.temporary_bytes)
        if self.revision is not None and (
            not isinstance(self.revision, str)
            or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:-]*", self.revision)
            or self.revision.lower() in FLOATING_REVISIONS
        ):
            raise ValueError("revision must identify a pinned artifact")
        object.__setattr__(self, "files", tuple(self.files))
        object.__setattr__(self, "downloads", tuple(self.downloads))
        if not self.downloads:
            if self.url is None:
                raise ValueError("A model needs a url or a list of downloads")
            if "vision" in self.params or (self.placement is not None
                                           and self.placement.vision_vram_gib > 0):
                raise ValueError("Only models with an mmproj file declare vision")
            validate_pinned_url(self.url, self.revision)
            return
        if (self.url is not None or self.single_file or self.files
                or self.sha256 is not None or self.size_bytes is not None):
            raise ValueError("Multi-file models pin url/sha256/size_bytes per download, "
                             "not on the descriptor")
        if self.revision is None:
            raise ValueError("Multi-file models need a pinned revision")
        if any(not isinstance(item, ModelFile) for item in self.downloads):
            raise ValueError("downloads must be ModelFile entries")
        for item in self.downloads:
            validate_pinned_url(item.url, self.revision)
        if len({item.path.lower() for item in self.downloads}) != len(self.downloads):
            raise ValueError("Multi-file model paths must be unique")
        roles = [item.role for item in self.downloads]
        if roles.count(FileRole.MODEL) != 1 or roles.count(FileRole.MMPROJ) > 1:
            raise ValueError("Multi-file models need exactly one model file and "
                             "at most one mmproj file")
        # A model sees images iff it ships a projector; then its image token
        # parameters and (for placement models) the projector's VRAM are declared.
        vision = FileRole.MMPROJ in roles
        if vision and self.modality is not Modality.TEXT:
            raise ValueError("Only text models may have an mmproj file")
        if vision != ("vision" in self.params):
            raise ValueError("Text models declare params.vision exactly when they have "
                             "an mmproj file")
        if self.placement is not None and vision != (self.placement.vision_vram_gib > 0):
            raise ValueError("Placement models declare vision_vram_gib exactly when they "
                             "have an mmproj file")

    @property
    def vision(self) -> bool:
        """True when the model can see images (it ships a vision projector)."""
        return self.download(FileRole.MMPROJ) is not None

    @property
    def source_url(self) -> str:
        """The URL identifying the weights: the file, the archive or the ``model`` file."""
        if self.url is not None:
            return self.url
        primary = self.download(FileRole.MODEL)
        assert primary is not None  # Validated: exactly one model file.
        return primary.url

    @property
    def download_bytes(self) -> int | None:
        """Exact bytes to download, when published; ``None`` means estimate from size_gb."""
        if self.downloads:
            return sum(item.size_bytes for item in self.downloads)
        return self.size_bytes

    def download(self, role: FileRole | str) -> ModelFile | None:
        """The multi-file download with ``role`` (the first for ``part``), if any."""
        role = FileRole(role)
        return next((item for item in self.downloads if item.role is role), None)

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
            **({"downloads": [item.to_dict() for item in self.downloads]} if self.downloads
               else {"url": self.url}),
            "size_gb": self.size_gb,
            "vram_gb": self.vram_gb,
            "ram_gb": self.ram_gb,
            **({} if self.downloads else {"files": list(self.files),
                                          "single_file": self.single_file}),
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
            url=data.get("url"),
            downloads=tuple(ModelFile.from_dict(item) for item in data.get("downloads", ())),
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
