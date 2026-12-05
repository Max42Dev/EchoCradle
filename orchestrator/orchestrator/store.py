"""The model store: one constant directory, lazy downloads, integrity checks.

Every experiment and the game resolve to the **same** directory (see
:mod:`orchestrator.paths`), so a model is downloaded once and reused. The store
only evicts manifest-owned, unprotected assets through managed storage.

Downloads use temporary files and atomic publication, not resumable transfers.
Published exact byte counts and SHA-256 digests are enforced when supplied;
the catalog's rounded size_gb estimates are not integrity metadata.

Hashing tens of GB on every readiness check is too slow, so a successful hashed
download (or adoption) writes a *verification record* beside the storage
metadata: sha256, size and mtime per file. ``is_installed`` trusts the record
while every file still has that size and mtime, and re-hashes otherwise.
Recorded files get an mtime safely in the past, so a later rewrite of the same
size cannot reproduce it within one filesystem clock tick.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import os
import tarfile
import time
import urllib.request
import uuid
from dataclasses import dataclass
from pathlib import Path, PurePosixPath
from typing import Callable, Iterable

from orchestrator.catalog import (
    Catalog, FileRole, ModelDescriptor, validate_asset_metadata, validate_asset_url,
)
from orchestrator.errors import ModelDownloadError
from orchestrator.paths import model_store_dir
from orchestrator.storage import (
    InstallEstimate, ManagedStorage, StorageError, _linked, _safe_tree,
)

ProgressFn = Callable[[str, int, int], None]

#: Files modified this recently are never recorded as verified: a rewrite within
#: the same filesystem clock tick could keep the recorded size and mtime.
_SETTLE_NS = 2_000_000_000


def _sha256(path: Path, progress: Callable[[int], None] | None = None) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        while chunk := handle.read(1 << 20):
            digest.update(chunk)
            if progress:
                progress(len(chunk))
    return digest.hexdigest()


def _settle(path: Path) -> None:
    """Move a just-verified file's mtime into the past (before it is published)."""
    limit = time.time_ns() - _SETTLE_NS
    info = path.stat()
    if info.st_mtime_ns > limit:
        os.utime(path, ns=(info.st_atime_ns, limit))


@dataclass(frozen=True)
class InstalledModel:
    """A model that is present on disk and ready to load.

    ``path`` is the file of a single-file model, otherwise the model directory.
    """

    descriptor: ModelDescriptor
    path: Path

    def file(self, name: str) -> Path:
        """Resolve a file inside the model directory."""
        return self.path / name

    def role_file(self, role: FileRole | str) -> Path | None:
        """The installed file with ``role``; a single-file model is its own ``model``."""
        role = FileRole(role)
        if self.descriptor.downloads:
            download = self.descriptor.download(role)
            return self.path / download.path if download is not None else None
        if self.descriptor.single_file and role is FileRole.MODEL:
            return self.path
        return None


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
        """True when the model's files are present and verified (cheaply when recorded)."""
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
        if model.downloads:
            if not target.is_dir():
                return False
            return self._verified(model, [(target / item.path, item.sha256, item.size_bytes)
                                          for item in model.downloads])
        if model.single_file:
            candidate = self._single_file_candidate(model)
            if candidate is None or candidate.stat().st_size <= 0:
                return False
            return self._verified(model, [(candidate, model.sha256, model.size_bytes)])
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

    def adopt(self, model: ModelDescriptor, source_dir: Path, *,
              progress: ProgressFn | None = None,
              dependencies: tuple[str, ...] = ()) -> InstalledModel:
        """Move a multi-file model downloaded out-of-band into the store.

        Files are matched by the basename of each download's ``path`` inside
        ``source_dir``, which must be on the store's volume: files are renamed,
        never copied. Every size and SHA-256 is checked before anything moves, and
        a failure after moving puts the files back. ``progress`` reports hashing.
        """
        if not model.downloads:
            raise ModelDownloadError(f"{model.id}: only multi-file models can be adopted")
        source_dir = Path(source_dir)
        target = self.path_for(model)
        if target.exists() or target.is_symlink():
            raise ModelDownloadError(f"{model.id}: already present in the store")
        names = [PurePosixPath(item.path).name for item in model.downloads]
        if len({name.lower() for name in names}) != len(names):
            raise ModelDownloadError(f"{model.id}: file names are ambiguous for adoption")
        volume = self.root.stat().st_dev
        sources = []
        for item, name in zip(model.downloads, names):
            source = source_dir / name
            if not source.is_file() or _linked(source):
                raise ModelDownloadError(f"{model.id}: missing {source}")
            info = source.stat()
            if info.st_dev != volume:
                raise ModelDownloadError(f"{model.id}: {source} is not on the store's volume")
            if info.st_size != item.size_bytes:
                raise ModelDownloadError(f"{model.id}: size mismatch for {name}")
            sources.append((item, source, info))
        total = model.download_bytes or 0
        hashed = 0

        def advance(count: int) -> None:
            nonlocal hashed
            hashed += count
            if progress:
                progress(model.id, hashed, total)

        for item, source, _ in sources:
            if _sha256(source, advance) != item.sha256:
                raise ModelDownloadError(f"{model.id}: SHA-256 mismatch for {source.name}")
        with self.storage.installation(model.id, InstallEstimate(0),
                                       dependencies=dependencies) as install:
            staged = install.staging / "payload"
            moved: list[tuple[Path, Path]] = []
            try:
                for item, source, info in sources:
                    destination = staged / item.path
                    destination.parent.mkdir(parents=True, exist_ok=True)
                    source.replace(destination)
                    moved.append((destination, source))
                    after = destination.stat()
                    if (after.st_size, after.st_mtime_ns) != (info.st_size, info.st_mtime_ns):
                        raise ModelDownloadError(
                            f"{model.id}: {source.name} changed during adoption")
                    _settle(destination)
                if (model.installed_size_bytes is not None
                        and _safe_tree(staged) != model.installed_size_bytes):
                    raise ModelDownloadError(f"{model.id}: installed size mismatch")
                install.publish(staged, model.id)
            except BaseException:
                for destination, source in reversed(moved):
                    if destination.exists() and not source.exists():
                        destination.replace(source)
                raise
        self._record_published(model)
        result = self.installed(model)
        if result is None:
            raise ModelDownloadError(f"{model.id}: adopted files failed verification")
        return result

    # -- internals ---------------------------------------------------------

    def _download(self, model: ModelDescriptor, *, progress: ProgressFn | None,
                  dependencies: tuple[str, ...] = ()) -> None:
        self.path_for(model)  # Validate the destination before any I/O.
        if not math.isfinite(model.size_gb) or model.size_gb < 0:
            raise ModelDownloadError(f"{model.id}: invalid download estimate")
        size = (model.download_bytes if model.download_bytes is not None
                else math.ceil(model.size_gb * 1024 ** 3))
        archive_layout = not model.single_file and not model.downloads
        # Rounded sizes remain estimates when no measured byte count is supplied.
        extracted = (model.installed_size_bytes if model.installed_size_bytes is not None
                     else size * 4)
        estimate = InstallEstimate(size, extracted_bytes=extracted if archive_layout else 0,
                                   temporary_bytes=model.temporary_bytes or 0)
        expected = {}
        if model.sha256 is not None:
            expected["expected_sha256"] = model.sha256
        if model.size_bytes is not None:
            expected["expected_size_bytes"] = model.size_bytes
        with self.storage.installation(model.id, estimate, dependencies=dependencies) as install:
            staged = install.staging / "payload"
            if model.downloads:
                self._fetch_downloads(model, staged, progress)
            elif model.single_file:
                self._fetch_file(model.url, staged, model.id, progress, **expected)
                if model.sha256 is not None:
                    _settle(staged)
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
        self._record_published(model)

    def _fetch_downloads(self, model: ModelDescriptor, staged: Path,
                         progress: ProgressFn | None) -> None:
        """Fetch every pinned file into ``staged``; progress spans all files."""
        total = model.download_bytes or 0
        completed = 0

        def overall(label: str, done: int, _total: int) -> None:
            if progress:
                progress(label, completed + done, total)

        for item in model.downloads:
            destination = staged / item.path
            destination.parent.mkdir(parents=True, exist_ok=True)
            self._fetch_file(item.url, destination, model.id, overall,
                             expected_sha256=item.sha256, expected_size_bytes=item.size_bytes)
            _settle(destination)
            completed += item.size_bytes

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

    # -- verification records ----------------------------------------------

    def _record_path(self, model: ModelDescriptor) -> Path:
        self.path_for(model)  # The id is a safe direct-child name.
        return self.storage.metadata / "verified" / f"{model.id}.json"

    def _record_key(self, path: Path) -> str:
        return path.relative_to(self.storage.root).as_posix()

    def _verified(self, model: ModelDescriptor,
                  expected: list[tuple[Path, str | None, int | None]]) -> bool:
        """Sizes always; hashes only when no fresh verification record covers them."""
        for path, _, size in expected:
            if not path.is_file() or _linked(path) or (
                    size is not None and path.stat().st_size != size):
                return False
        hashed = [(path, digest) for path, digest, _ in expected if digest is not None]
        if not hashed:
            return True
        try:
            record = json.loads(self._record_path(model).read_text(encoding="utf-8"))
            entries = record["files"] if record.get("model_id") == model.id else {}
        except (OSError, ValueError, KeyError, TypeError, AttributeError):
            entries = {}
        if isinstance(entries, dict) and all(
                self._fresh(entries.get(self._record_key(path)), path, digest)
                for path, digest in hashed):
            return True
        if any(_sha256(path) != digest for path, digest in hashed):
            return False
        limit = time.time_ns() - _SETTLE_NS
        if all(path.stat().st_mtime_ns <= limit for path, _ in hashed):
            self._write_record(model, hashed)
        return True

    @staticmethod
    def _fresh(entry: object, path: Path, digest: str) -> bool:
        if not isinstance(entry, dict):
            return False
        info = path.stat()
        return (entry.get("sha256") == digest and entry.get("size_bytes") == info.st_size
                and entry.get("mtime_ns") == info.st_mtime_ns)

    def _write_record(self, model: ModelDescriptor, files: Iterable[tuple[Path, str]]) -> None:
        """Best effort: a missing record only costs one re-hash."""
        entries = {}
        for path, digest in files:
            info = path.stat()
            entries[self._record_key(path)] = dict(sha256=digest, size_bytes=info.st_size,
                                                   mtime_ns=info.st_mtime_ns)
        target = self._record_path(model)
        temporary = target.with_name(f"{target.name}.{uuid.uuid4().hex}.tmp")
        try:
            target.parent.mkdir(exist_ok=True)
            temporary.write_text(json.dumps(dict(schema_version=1, model_id=model.id,
                                                 files=entries), sort_keys=True),
                                 encoding="utf-8")
            temporary.replace(target)
        except OSError:
            pass
        finally:
            temporary.unlink(missing_ok=True)

    def _record_published(self, model: ModelDescriptor) -> None:
        """Record files whose hashes were just checked while streaming or adopting."""
        target = self.path_for(model)
        if model.downloads:
            self._write_record(model, [(target / item.path, item.sha256)
                                       for item in model.downloads])
        elif model.single_file and model.sha256 is not None and target.is_file():
            self._write_record(model, [(target, model.sha256)])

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
        self._record_path(model).unlink(missing_ok=True)


def main(argv: list[str] | None = None) -> int:
    """``python -m orchestrator.store adopt MODEL_ID SOURCE_DIR``."""
    parser = argparse.ArgumentParser(prog="python -m orchestrator.store",
                                     description="Manage the shared model store.")
    commands = parser.add_subparsers(dest="command", required=True)
    adopt = commands.add_parser(
        "adopt", help="verify and move files downloaded out-of-band into the store")
    adopt.add_argument("model_id", help="catalog id of a multi-file model")
    adopt.add_argument("source_dir", type=Path, help="directory holding the files (same volume)")
    adopt.add_argument("--catalog", type=Path, help="catalog JSON (default: packaged catalog)")
    args = parser.parse_args(argv)
    model = Catalog.default(args.catalog).get(args.model_id)
    reported = 0

    def report(label: str, done: int, total: int) -> None:
        nonlocal reported
        if done - reported >= 1 << 30 or done == total:
            reported = done
            print(f"{label}: verified {done / 2 ** 30:.1f} of {total / 2 ** 30:.1f} GiB",
                  flush=True)

    with ModelStore() as store:
        installed = store.adopt(model, args.source_dir, progress=report)
    print(f"{model.id}: installed at {installed.path}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
