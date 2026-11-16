"""The model store: one constant directory, lazy downloads, integrity checks.

Every experiment and the game resolve to the **same** directory (see
:mod:`orchestrator.paths`), so a model is downloaded once and reused. The store
only evicts manifest-owned, unprotected assets through managed storage.

Downloads use temporary files and atomic publication, not resumable transfers.
Published exact byte counts and SHA-256 digests are enforced when supplied;
the catalog's rounded size_gb estimates are not integrity metadata.
"""

from __future__ import annotations

import math
import hashlib
import tarfile
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Callable

from orchestrator.catalog import ModelDescriptor, validate_asset_metadata, validate_asset_url
from orchestrator.errors import ModelDownloadError
from orchestrator.paths import model_store_dir
from orchestrator.storage import InstallEstimate, ManagedStorage, StorageError, _safe_tree

ProgressFn = Callable[[str, int, int], None]


@dataclass(frozen=True)
class InstalledModel:
    """A model that is present on disk and ready to load."""

    descriptor: ModelDescriptor
    path: Path

    def file(self, name: str) -> Path:
        """Resolve a file inside the model directory."""
        return self.path / name


class ModelStore:
    """Manages the shared on-disk model directory."""

    def __init__(self, root: Path | None = None, *,
                 storage: ManagedStorage | None = None) -> None:
        self.root = Path(root) if root else model_store_dir()
        self.root.mkdir(parents=True, exist_ok=True)
        self.storage = storage or ManagedStorage(self.root)
        if self.storage.root != self.root.absolute():
            raise ValueError("ModelStore and ManagedStorage roots differ")

    def close(self) -> None:
        """Release this store's process handle after all jobs/loads have stopped."""
        self.storage.close()

    def __enter__(self) -> ModelStore:
        return self

    def __exit__(self, *args) -> None:
        self.close()

    def path_for(self, model: ModelDescriptor) -> Path:
        return self.storage._path(model.id)

    def _single_file_candidate(self, model: ModelDescriptor) -> Path | None:
        target = self.path_for(model)
        if target.is_file():
            return target
        if target.is_dir():
            filename = Path(model.url).name
            if filename:
                nested = target / filename
                if nested.is_file():
                    return nested
        return None

    def is_installed(self, model: ModelDescriptor) -> bool:
        """True when the model's required files are all present."""
        target = self.path_for(model)
        actual_size = 0
        if target.exists():
            actual_size = _safe_tree(target)
            if (model.installed_size_bytes is not None
                    and actual_size != model.installed_size_bytes):
                return False
        for name in model.files:
            if Path(name).is_absolute() or ".." in Path(name).parts:
                raise ModelDownloadError(f"{model.id}: unsafe required file path")
        if model.single_file:
            candidate = self._single_file_candidate(model)
            if candidate is None or candidate.stat().st_size <= 0:
                return False
            if model.size_bytes is not None and candidate.stat().st_size != model.size_bytes:
                return False
            if model.sha256 is not None:
                with candidate.open("rb") as handle:
                    if hashlib.file_digest(handle, "sha256").hexdigest() != model.sha256:
                        return False
            return True
        if not target.is_dir():
            return False
        return bool(model.files) and all(
            (target / f).is_dir() or ((target / f).is_file() and (target / f).stat().st_size > 0)
            for f in model.files
        )

    def installed(self, model: ModelDescriptor) -> InstalledModel | None:
        if not self.is_installed(model):
            return None
        self.storage.touch(model.id)
        resolved = self._single_file_candidate(model) if model.single_file else self.path_for(model)
        return InstalledModel(model, resolved or self.path_for(model))

    def ensure(
        self,
        model: ModelDescriptor,
        *,
        progress: ProgressFn | None = None,
        dependencies: tuple[str, ...] = (),
    ) -> InstalledModel:
        """Return the installed model, downloading it first if necessary."""
        existing = self.installed(model)
        if existing is not None:
            return existing
        self._download(model, progress=progress, dependencies=dependencies)
        result = self.installed(model)
        if result is None:
            raise ModelDownloadError(
                f"{model.id}: download finished but required files are missing"
            )
        return result

    # -- internals ---------------------------------------------------------

    def _download(self, model: ModelDescriptor, *, progress: ProgressFn | None,
                  dependencies: tuple[str, ...] = ()) -> None:
        self.path_for(model)  # Validate the destination before any I/O.
        if not math.isfinite(model.size_gb) or model.size_gb < 0:
            raise ModelDownloadError(f"{model.id}: invalid download estimate")
        size = (model.size_bytes if model.size_bytes is not None
            else math.ceil(model.size_gb * 1024 ** 3))
        # Rounded sizes remain estimates when no measured byte count is supplied.
        extracted = (model.installed_size_bytes if model.installed_size_bytes is not None
                     else size * 4)
        estimate = InstallEstimate(size, extracted_bytes=0 if model.single_file else extracted,
                                   temporary_bytes=model.temporary_bytes or 0)
        expected = {}
        if model.sha256 is not None:
            expected["expected_sha256"] = model.sha256
        if model.size_bytes is not None:
            expected["expected_size_bytes"] = model.size_bytes
        with self.storage.installation(model.id, estimate, dependencies=dependencies) as install:
            staged = install.staging / "payload"
            if model.single_file:
                self._fetch_file(model.url, staged, model.id, progress, **expected)
            else:
                archive = install.staging / "archive"
                self._fetch_file(model.url, archive, model.id, progress, **expected)
                self._extract(archive, staged)
                if not model.files or not all(
                    (staged / f).is_dir()
                    or ((staged / f).is_file() and (staged / f).stat().st_size > 0)
                    for f in model.files
                ):
                    raise ModelDownloadError(f"{model.id}: required files are missing or empty")
                archive.unlink()
            actual_size = _safe_tree(staged)
            if actual_size <= 0:
                raise ModelDownloadError(f"{model.id}: empty payload")
            if (model.installed_size_bytes is not None
                    and actual_size != model.installed_size_bytes):
                raise ModelDownloadError(f"{model.id}: installed size mismatch")
            install.publish(staged, model.id)

    def _fetch_file(
        self,
        url: str,
        dest: Path,
        label: str,
        progress: ProgressFn | None,
        *,
        expected_sha256: str | None = None,
        expected_size_bytes: int | None = None,
    ) -> None:
        try:
            validate_asset_url(url)
            validate_asset_metadata(expected_sha256, expected_size_bytes=expected_size_bytes)
        except ValueError as exc:
            raise ModelDownloadError(f"{label}: invalid download metadata: {exc}") from exc
        part = dest.with_suffix(dest.suffix + ".part")
        try:
            with urllib.request.urlopen(url, timeout=60) as response:
                length = response.headers.get("Content-Length")
                content_length = int(length) if length is not None else None
                if content_length is not None and (content_length < 0 or (
                    expected_size_bytes is not None and content_length != expected_size_bytes
                )):
                    raise ModelDownloadError(f"{label}: download size mismatch")
                total = expected_size_bytes if expected_size_bytes is not None else (
                    content_length or 0)
                done = 0
                digest = hashlib.sha256()
                with part.open("wb") as handle:
                    while True:
                        chunk = response.read(1 << 20)
                        if not chunk:
                            break
                        handle.write(chunk)
                        digest.update(chunk)
                        done += len(chunk)
                        if expected_size_bytes is not None and done > expected_size_bytes:
                            raise ModelDownloadError(f"{label}: download size mismatch")
                        if progress:
                            progress(label, done, total)
                if done == 0 or (content_length is not None and done != content_length):
                    raise ModelDownloadError(f"{label}: empty or incomplete download")
                if expected_size_bytes is not None and done != expected_size_bytes:
                    raise ModelDownloadError(f"{label}: download size mismatch")
                if expected_sha256 is not None and digest.hexdigest() != expected_sha256:
                    raise ModelDownloadError(f"{label}: SHA-256 mismatch")
            part.replace(dest)
        except (OSError, ValueError, urllib.error.URLError) as exc:
            raise ModelDownloadError(f"{label}: download failed: {exc}") from exc
        finally:
            part.unlink(missing_ok=True)

    def _extract(self, archive: Path, target: Path) -> None:
        """Extract a ``.tar.bz2``/``.tar.gz`` archive, flattening one top dir."""
        target.mkdir(parents=True, exist_ok=True)
        try:
            with tarfile.open(archive, "r:*") as tar:
                members = tar.getmembers()
                # Archives usually wrap everything in a single top-level folder.
                roots = {m.name.split("/", 1)[0] for m in members if m.name}
                strip = roots.pop() if len(roots) == 1 else None
                for member in members:
                    if member.issym() or member.islnk() or not (member.isfile() or member.isdir()):
                        raise ModelDownloadError("Archive links and special files are forbidden")
                    name = member.name
                    if strip and name.startswith(strip):
                        name = name[len(strip) :].lstrip("/")
                    if not name:
                        continue
                    member.name = name
                    tar.extract(member, target, filter="data")
        except (tarfile.TarError, OSError) as exc:
            raise ModelDownloadError(f"extract failed: {exc}") from exc

    def disk_usage_gb(self) -> float:
        """Total bytes held by the store, in GB."""
        total = _safe_tree(self.root)
        return total / (1024**3)

    def remove(self, model: ModelDescriptor) -> None:
        """Explicit removal still requires tracked ownership and lease checks."""
        snapshot = self.storage.snapshot()
        if model.id not in snapshot["assets"]:
            raise StorageError("Refusing to remove an unowned model")
        protected = set(snapshot["assets"]) - {model.id}
        proposal = self.storage.preview_cleanup(protected, draft_id=f"remove:{model.id}")
        result = self.storage.execute_cleanup(proposal, draft_id=f"remove:{model.id}")
        if not any(item.asset_id == model.id for item in result.outcomes):
            raise StorageError("Model is protected or unsafe to remove")
        for outcome in result.outcomes:
            if outcome.status != "deleted":
                raise StorageError(outcome.error or "Model removal failed")
