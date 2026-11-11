"""Owned cache storage, short cross-process transactions and installation reservations.

Metadata lives beside the cache, in ``.<cache-name>.storage``. Existing cache
contents are readable but NEVER adopted: only ``Installation.publish`` creates
ownership. Callers must keep a selection/job/load lease for its entire lifetime.
No coordination lock is held while downloading or installing.
"""

from __future__ import annotations

import contextlib
import hashlib
import json
import math
import os
import shutil
import stat
import threading
import time
import uuid
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Callable, Iterable, Iterator

from orchestrator.errors import OrchestratorError

GIB = 1024 ** 3


class StorageError(OrchestratorError):
    code = "STORAGE_ERROR"
    retryable = False


class StorageBusyError(StorageError):
    code = "ASSET_BUSY"
    retryable = True


class InsufficientDiskSpace(StorageError):
    code = "INSUFFICIENT_DISK_SPACE"
    retryable = True

    def __init__(self, required: int, free: int, reclaimable: int,
                 capability: str | None = None) -> None:
        self.required_bytes = required
        self.free_bytes = free
        self.reclaimable_bytes = reclaimable
        self.capability = capability
        super().__init__(f"{self.code}: need {required} bytes; free {free}; "
                         f"reclaimable {reclaimable}; capability {capability}")

    def to_dict(self) -> dict:
        return dict(code=self.code, required_bytes=self.required_bytes,
                    free_bytes=self.free_bytes, reclaimable_bytes=self.reclaimable_bytes,
                    capability=self.capability, retryable=self.retryable)


def _bytes(value: int) -> int:
    if type(value) is not int or value < 0:
        raise ValueError("Byte counts must be nonnegative integers")
    return value


@dataclass(frozen=True)
class InstallEstimate:
    """Peak additional disk use; existing resumable data is already on disk.

    download_bytes includes the archive; retained_archive_bytes is an ADDITIONAL
    copy, if an adapter keeps one alongside the working download.
    """

    download_bytes: int
    extracted_bytes: int = 0
    temporary_bytes: int = 0
    retained_archive_bytes: int = 0
    resumable_bytes: int = 0

    def __post_init__(self) -> None:
        for value in asdict(self).values():
            _bytes(value)
        if self.resumable_bytes > self.download_bytes:
            raise ValueError("Resumable bytes exceed download size")

    @property
    def additional_bytes(self) -> int:
        return (self.download_bytes - self.resumable_bytes + self.extracted_bytes
                + self.temporary_bytes + self.retained_archive_bytes)


@dataclass(frozen=True)
class CleanupAsset:
    asset_id: str
    path: str
    actual_bytes: int
    ownership: str


@dataclass(frozen=True)
class CleanupPreview:
    token: str
    draft_id: str
    store_revision: int
    protected_ids: tuple[str, ...]
    candidates: tuple[CleanupAsset, ...]
    skipped: tuple[tuple[str, str], ...]

    @property
    def reclaimable_bytes(self) -> int:
        return sum(asset.actual_bytes for asset in self.candidates)

    def to_dict(self) -> dict:
        return {**asdict(self), "reclaimable_bytes": self.reclaimable_bytes}


@dataclass(frozen=True)
class CleanupOutcome:
    asset_id: str
    status: str
    reclaimed_bytes: int = 0
    error: str | None = None


@dataclass(frozen=True)
class CleanupResult:
    outcomes: tuple[CleanupOutcome, ...]

    @property
    def reclaimed_bytes(self) -> int:
        return sum(item.reclaimed_bytes for item in self.outcomes)

    def to_dict(self) -> dict:
        return {**asdict(self), "reclaimed_bytes": self.reclaimed_bytes}


def _lock(handle, blocking: bool = True) -> None:
    if os.name == "nt":
        import msvcrt
        handle.seek(0)
        # LK_LOCK only retries a bounded number of times. Explicit retries keep
        # lock contention distinct from I/O errors, without holding other locks.
        while True:
            try:
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
                return
            except OSError:
                if not blocking:
                    raise
                time.sleep(0.01)
    else:
        import fcntl
        fcntl.flock(handle.fileno(), fcntl.LOCK_EX | (0 if blocking else fcntl.LOCK_NB))


def _unlock(handle) -> None:
    if os.name == "nt":
        import msvcrt
        handle.seek(0)
        msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
    else:
        import fcntl
        fcntl.flock(handle.fileno(), fcntl.LOCK_UN)


def _linked(path: Path) -> bool:
    info = path.lstat()
    return stat.S_ISLNK(info.st_mode) or bool(
        getattr(info, "st_file_attributes", 0) & 0x400  # Windows reparse point/junction
    )


def _safe_tree(path: Path) -> int:
    """Fail closed on every reparse point, including nested directory junctions."""
    if _linked(path):
        raise StorageError(f"Refusing linked/reparse path: {path}")
    if path.is_dir():
        return sum(_safe_tree(child) for child in path.iterdir())
    if not path.is_file():
        raise StorageError(f"Not a regular cache file: {path}")
    # Count logical bytes; do not claim hard-linked files reclaim physical space.
    if path.stat().st_nlink > 1:
        raise StorageError(f"Refusing hard-linked file: {path}")
    return path.stat().st_size


def _remove_tree(path: Path) -> None:
    _safe_tree(path)
    if path.is_dir():
        shutil.rmtree(path)
    else:
        path.unlink()


def _identity(path: Path) -> list[int]:
    info = path.lstat()
    return [info.st_dev, info.st_ino, info.st_ctime_ns]


class ManagedStorage:
    """One-volume owned cache. All manifest mutations use brief OS file locks."""

    def __init__(self, root: Path, *, min_free_gib: float = 2.0,
                 evict_unselected: bool = True,
                 free_bytes: Callable[[Path], int] | None = None) -> None:
        if not math.isfinite(min_free_gib) or min_free_gib < 0:
            raise ValueError("min_free_gib must be finite and nonnegative")
        self.root = Path(os.path.abspath(root))
        self.root.mkdir(parents=True, exist_ok=True)
        self._check_ancestors(self.root)
        self.metadata = self.root.parent / f".{self.root.name}.storage"
        self.metadata.mkdir(exist_ok=True)
        self._check_ancestors(self.metadata)
        self.floor_bytes = math.ceil(min_free_gib * GIB)
        self.evict_unselected = evict_unselected
        self._free = free_bytes or (lambda path: shutil.disk_usage(path).free)
        self._mutex = threading.RLock()
        self._owner = uuid.uuid4().hex
        self._owner_path = self.metadata / f"owner-{self._owner}"
        self._owner_handle = self._open_lock(self._owner_path)
        _lock(self._owner_handle)
        self._closed = False

    @staticmethod
    def _check_ancestors(path: Path) -> None:
        for ancestor in (path, *path.parents):
            if _linked(ancestor):
                raise StorageError(f"Refusing linked/reparse ancestor: {ancestor}")

    @staticmethod
    def _open_lock(path: Path):
        if path.exists() and _linked(path):
            raise StorageError("Linked coordination file")
        handle = path.open("a+b")
        if path.stat().st_size == 0:
            handle.write(b"0")
            handle.flush()
        return handle

    def close(self) -> None:
        with self._mutex:
            if not self._closed:
                _unlock(self._owner_handle)
                self._owner_handle.close()
                self._closed = True

    def __enter__(self) -> ManagedStorage:
        return self

    def __exit__(self, *args) -> None:
        self.close()

    def _alive(self, owner: str) -> bool:
        if owner == self._owner:
            return not self._closed
        path = self.metadata / f"owner-{owner}"
        if not path.exists():
            return False
        with self._open_lock(path) as handle:
            try:
                _lock(handle, False)
            except OSError:
                return True
            _unlock(handle)
        return False

    @contextlib.contextmanager
    def _transaction(self) -> Iterator[dict]:
        with self._mutex:
            if self._closed:
                raise StorageError("Storage is closed")
            self._check_ancestors(self.root)
            self._check_ancestors(self.metadata)
            with self._open_lock(self.metadata / "coordination.lock") as handle:
                _lock(handle)
                try:
                    manifest = self.metadata / "manifest.json"
                    if manifest.exists():
                        if _linked(manifest):
                            raise StorageError("Linked manifest")
                        data = json.loads(manifest.read_text(encoding="utf-8"))
                        if data.get("schema_version") != 1:
                            raise StorageError("Unsupported storage manifest")
                    else:
                        data = dict(schema_version=1, revision=0, assets={}, leases={},
                                    installations={}, proposals={})
                    before = json.dumps(data, sort_keys=True)
                    for key in ("leases", "installations"):
                        for token, record in list(data[key].items()):
                            if not self._alive(record["owner"]):
                                if key == "installations":
                                    staging = self._stage_path(token)
                                    if staging.exists():
                                        try:
                                            _remove_tree(staging)
                                        except (OSError, StorageError):
                                            # Retain the tracked abandoned staging for retry.
                                            continue
                                del data[key][token]
                    try:
                        yield data
                    finally:
                        # Filesystem deletions cannot roll back on exceptions.
                        if json.dumps(data, sort_keys=True) != before:
                            data["revision"] += 1
                            temporary = self.metadata / f"manifest-{uuid.uuid4().hex}.tmp"
                            try:
                                with temporary.open("x", encoding="utf-8") as output:
                                    json.dump(data, output, sort_keys=True, allow_nan=False)
                                    output.flush()
                                    os.fsync(output.fileno())
                                temporary.replace(manifest)
                            finally:
                                temporary.unlink(missing_ok=True)
                finally:
                    _unlock(handle)

    def _path(self, relative: str) -> Path:
        path = Path(relative)
        if (path.is_absolute() or path.name != relative or relative in ("", ".", "..")
                or any(char in relative for char in ("/", "\\", ":"))):
            raise StorageError("Asset destination must be a direct cache child")
        target = self.root / relative
        self._check_ancestors(target.parent)
        if target.exists() or target.is_symlink():
            _safe_tree(target)
        return target

    def _stage_path(self, token: str) -> Path:
        if len(token) != 32 or any(c not in "0123456789abcdef" for c in token):
            raise StorageError("Invalid staging identity")
        return self.root / f".staging-{token}"

    @staticmethod
    def _closure(data: dict, roots: Iterable[str]) -> set[str]:
        result: set[str] = set()
        pending = list(roots)
        while pending:
            asset = pending.pop()
            if asset not in result:
                result.add(asset)
                pending.extend(data["assets"].get(asset, {}).get("dependencies", ()))
        return result

    def _protected(self, data: dict, roots: Iterable[str] = ()) -> set[str]:
        required = set(roots)
        required.update(key for key, item in data["assets"].items() if item["pinned"])
        for record in (*data["leases"].values(), *data["installations"].values()):
            # Include abandoned installations until their staging has been removed.
            required.update(record["asset_ids"])
        return self._closure(data, required)

    def lease(self, asset_ids: Iterable[str], *, kind: str = "job") -> StorageLease:
        token = uuid.uuid4().hex
        with self._transaction() as data:
            data["leases"][token] = dict(owner=self._owner, asset_ids=list(asset_ids), kind=kind)
        return StorageLease(self, token)

    def _release(self, token: str) -> None:
        with self._transaction() as data:
            data["leases"].pop(token, None)

    def touch(self, asset_id: str) -> None:
        with self._transaction() as data:
            if asset_id in data["assets"]:
                data["assets"][asset_id]["last_used"] = time.time_ns()

    def pin(self, asset_id: str, pinned: bool = True) -> None:
        with self._transaction() as data:
            data["assets"][asset_id]["pinned"] = bool(pinned)

    def snapshot(self) -> dict:
        with self._transaction() as data:
            return json.loads(json.dumps(data))

    def _candidates(self, data: dict, roots: Iterable[str],
                    kinds: tuple[str, ...]) -> tuple[list[CleanupAsset], list[tuple[str, str]]]:
        protected = self._protected(data, roots)
        candidates = []
        skipped = []
        for asset_id, record in data["assets"].items():
            reason = "protected" if asset_id in protected else None
            if record["kind"] not in kinds:
                reason = "asset kind excluded"
            try:
                target = self._path(record["path"])
                if target.exists() and _identity(target) != record["file_identity"]:
                    raise StorageError("Owned filesystem identity changed")
                actual = _safe_tree(target) if target.exists() else 0
            except (StorageError, OSError) as exc:
                reason = str(exc)
                actual = 0
            if reason:
                skipped.append((asset_id, reason))
            else:
                candidates.append(CleanupAsset(asset_id, record["path"], actual,
                                               record["ownership"]))
        candidates.sort(key=lambda item: (data["assets"][item.asset_id]["last_used"],
                                          item.asset_id))
        return candidates, skipped

    def preview_cleanup(self, protected_ids: Iterable[str], *, draft_id: str,
                        kinds: tuple[str, ...] = ("model",)) -> CleanupPreview:
        if not draft_id:
            raise ValueError("A resolved draft identity is required")
        with self._transaction() as data:
            roots = tuple(sorted(set(protected_ids)))
            candidates, skipped = self._candidates(data, roots, kinds)
            proposal = CleanupPreview(uuid.uuid4().hex, draft_id, data["revision"], roots,
                                      tuple(candidates), tuple(skipped))
            # Digest binds every immutable field; never trust a deserialized proposal.
            digest = hashlib.sha256(json.dumps(proposal.to_dict(), sort_keys=True).encode()).hexdigest()
            data["proposals"][proposal.token] = digest
            # Bound unused previews without retaining obsolete configurations forever.
            while len(data["proposals"]) > 128:
                del data["proposals"][next(iter(data["proposals"]))]
            return proposal

    def _delete(self, data: dict, asset: CleanupAsset) -> CleanupOutcome:
        record = data["assets"].get(asset.asset_id)
        if record is None or record["ownership"] != asset.ownership:
            return CleanupOutcome(asset.asset_id, "skipped", error="ownership changed")
        before = 0
        target = None
        try:
            target = self._path(record["path"])
            if target.exists():
                if _identity(target) != record["file_identity"]:
                    raise StorageError("Owned filesystem identity changed")
                before = _safe_tree(target)
                _remove_tree(target)
            del data["assets"][asset.asset_id]
            return CleanupOutcome(asset.asset_id, "deleted", before)
        except (OSError, StorageError) as exc:
            remaining = before
            if target is not None:
                try:
                    remaining = _safe_tree(target) if target.exists() else 0
                except (OSError, StorageError):
                    pass
            record["actual_bytes"] = remaining
            if target is not None and target.exists() and before > 0:
                record["file_identity"] = _identity(target)
            return CleanupOutcome(asset.asset_id, "failed", max(0, before - remaining), str(exc))

    def execute_cleanup(self, proposal: CleanupPreview, *, draft_id: str) -> CleanupResult:
        with self._transaction() as data:
            digest = hashlib.sha256(json.dumps(proposal.to_dict(), sort_keys=True).encode()).hexdigest()
            if (proposal.draft_id != draft_id
                    or data["proposals"].get(proposal.token) != digest):
                raise StorageError("Cleanup preview expired, altered, or draft identity changed")
            protected = self._protected(data, proposal.protected_ids)
            outcomes = []
            for asset in proposal.candidates:
                if asset.asset_id in protected:
                    outcomes.append(CleanupOutcome(asset.asset_id, "skipped", error="protected"))
                else:
                    outcomes.append(self._delete(data, asset))
            del data["proposals"][proposal.token]
            return CleanupResult(tuple(outcomes))

    def _capacity(self, data: dict, additional: int, capability: str | None,
                  protected_ids: Iterable[str] = (), *, exclude: str | None = None) -> None:
        reservations = sum(item["reserved_bytes"] for token, item in
                           data["installations"].items() if token != exclude)
        required = additional + reservations + self.floor_bytes
        free = self._free(self.root)
        candidates, _ = self._candidates(data, protected_ids, ("model", "runtime", "auxiliary"))
        reclaimable = sum(asset.actual_bytes for asset in candidates)
        if free >= required:
            return
        if self.evict_unselected:
            for asset in candidates:
                self._delete(data, asset)
                free = self._free(self.root)  # Failed deletions and external writes matter.
                if free >= required:
                    return
        raise InsufficientDiskSpace(required, free, reclaimable, capability)

    def installation(self, asset_id: str, estimate: InstallEstimate, *,
                     dependencies: Iterable[str] = (), kind: str = "model",
                     capability: str | None = None) -> Installation:
        if not asset_id or kind not in ("model", "runtime", "auxiliary"):
            raise ValueError("Invalid asset ID or kind")
        dependencies = tuple(dependencies)
        token = uuid.uuid4().hex
        # Commit evictions even when capacity is insufficient: raising inside a
        # transaction must not roll back ownership records of already-deleted files.
        error = None
        with self._transaction() as data:
            if any(asset_id in item["asset_ids"] for item in data["installations"].values()):
                raise StorageBusyError(f"Asset already installing: {asset_id}")
            if asset_id in data["assets"]:
                raise StorageError("Owned asset already registered; remove it before reinstalling")
            try:
                self._capacity(data, estimate.additional_bytes, capability,
                               (asset_id, *dependencies))
            except InsufficientDiskSpace as exc:
                error = exc
            if error is None:
                data["installations"][token] = dict(
                    owner=self._owner, asset_ids=[asset_id, *dependencies],
                    reserved_bytes=estimate.additional_bytes, capability=capability)
                self._stage_path(token).mkdir()
        if error:
            raise error
        return Installation(self, token, asset_id, dependencies, kind, capability)


@dataclass
class StorageLease:
    storage: ManagedStorage
    token: str

    def close(self) -> None:
        self.storage._release(self.token)

    def __enter__(self) -> StorageLease:
        return self

    def __exit__(self, *args) -> None:
        self.close()


class Installation:
    def __init__(self, storage: ManagedStorage, token: str, asset_id: str,
                 dependencies: tuple[str, ...], kind: str, capability: str | None) -> None:
        self.storage = storage
        self.token = token
        self.asset_id = asset_id
        self.dependencies = dependencies
        self.kind = kind
        self.capability = capability
        self.staging = storage._stage_path(token)

    def __enter__(self) -> Installation:
        return self

    def publish(self, staged: Path, relative_path: str | None = None) -> Path:
        """Publish only a payload created inside this tracked installation."""
        staged = Path(os.path.abspath(staged))
        if not staged.is_relative_to(self.staging) or staged == self.staging:
            raise StorageError("Payload is outside this installation staging")
        self.storage._check_ancestors(staged.parent)
        actual = _safe_tree(staged)
        error = None
        result = None
        with self.storage._transaction() as data:
            record = data["installations"].get(self.token)
            if record is None or record["owner"] != self.storage._owner:
                raise StorageError("Installation reservation lost")
            try:
                # Payload already occupies disk. Recheck floor + OTHER reservations.
                self.storage._capacity(data, 0, self.capability,
                                       (self.asset_id, *self.dependencies), exclude=self.token)
            except InsufficientDiskSpace as exc:
                error = exc
            if error is None:
                target = self.storage._path(relative_path or self.asset_id)
                if target.exists():
                    raise StorageError("Refusing to replace/adopt an existing cache path")
                if any(r["path"] == target.name for r in data["assets"].values()):
                    raise StorageError("Destination already owned by another asset")
                staged.replace(target)
                data["assets"][self.asset_id] = dict(
                    path=target.name, ownership=uuid.uuid4().hex, actual_bytes=actual,
                    file_identity=_identity(target),
                    last_used=time.time_ns(), status="complete", dependencies=list(self.dependencies),
                    pinned=False, kind=self.kind)
                del data["installations"][self.token]
                result = target
        if error:
            raise error
        assert result is not None
        return result

    def __exit__(self, *args) -> None:
        with self.storage._transaction() as data:
            if self.staging.exists():
                _remove_tree(self.staging)
            data["installations"].pop(self.token, None)