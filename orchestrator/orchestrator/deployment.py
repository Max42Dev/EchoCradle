"""Native dependency adapters for the managed queue; no inference host ownership."""
from __future__ import annotations

import importlib.util
import tarfile
import threading
import zipfile
from concurrent.futures import CancelledError
from pathlib import Path

from .errors import OrchestratorError
from .provisioning import AssetProgress, ProgressReporter
from .runtimes import RuntimeCatalog, RuntimeDescriptor
from .storage import InstallEstimate, StorageError, _safe_tree
from .store import ModelStore


class DependencyNotReady(OrchestratorError):
    code = "DEPENDENCY_NOT_READY"
    retryable = False


class RuntimeAssets:
    """Publish binaries only after every pinned archive completes.

    Native Python packages are application dependencies, not pip-installed during
    inference. Queue readiness verifies them and fails explicitly when absent.
    """

    def __init__(self, store: ModelStore, runtimes: RuntimeCatalog) -> None:
        self.store = store
        self.storage = store.storage
        self.runtimes = runtimes

    @staticmethod
    def identity(runtime: RuntimeDescriptor) -> str:
        return f"runtime:{runtime.id}:{runtime.version}:{runtime.variant}"

    def path(self, runtime: RuntimeDescriptor) -> Path:
        cached = runtime.cache_dir(self.store.root)
        if self._usable(runtime, cached):
            return cached
        return self.storage.root / f"runtime-{runtime.id}-{runtime.version}-{runtime.variant}"

    def _usable(self, runtime: RuntimeDescriptor, target: Path) -> bool:
        """Inspect extracted files, not removed archives; never adopt prior caches.

        The descriptor's exact id/build/variant determines the only prior cache
        path accepted. Archive digests cannot attest to extracted native files.
        """
        try:
            if not target.is_dir():
                return False
            self.storage._check_ancestors(target)
            size = _safe_tree(target)
            if runtime.installed_size_bytes is not None and size != runtime.installed_size_bytes:
                return False
            return any(p.is_file() and p.stat().st_size > 0
                       for p in target.rglob(runtime.executable))
        except (OSError, StorageError):
            return False

    def _runtime(self, asset_id: str) -> RuntimeDescriptor:
        parts = asset_id.split(":")
        if len(parts) != 4 or parts[0] != "runtime":
            raise DependencyNotReady(f"No exact runtime deployment for {asset_id}")
        runtime = self.runtimes.get(parts[1])
        if self.identity(runtime) != asset_id:
            raise DependencyNotReady(f"Runtime revision does not match {asset_id}")
        return runtime

    def ready(self, asset_id: str) -> bool:
        if asset_id == "runtime:sherpa-onnx":
            return importlib.util.find_spec("sherpa_onnx") is not None
        runtime = self._runtime(asset_id)
        cached = runtime.cache_dir(self.store.root)
        if self._usable(runtime, cached):
            return True
        target = self.storage.root / f"runtime-{runtime.id}-{runtime.version}-{runtime.variant}"
        record = self.storage.snapshot()["assets"].get(asset_id)
        return bool(record and record["path"] == target.name and self._usable(runtime, target))

    def ensure(self, asset_id: str, cancel: threading.Event,
               report: ProgressReporter) -> object:
        if cancel.is_set():
            raise CancelledError()
        if asset_id == "runtime:sherpa-onnx":
            if not self.ready(asset_id):
                raise DependencyNotReady("Application speech runtime is not installed")
            return None
        runtime = self._runtime(asset_id)
        if self.ready(asset_id):
            return self.path(runtime)
        # Measured sizes take precedence; absent metadata retains conservative estimates.
        sizes = runtime.archive_size_bytes
        total_download = sum(sizes) if sizes and all(s is not None for s in sizes) else None
        estimate = InstallEstimate(
            total_download if total_download is not None else 512 * 1024 ** 2,
            extracted_bytes=(runtime.installed_size_bytes
                             if runtime.installed_size_bytes is not None else 2 * 1024 ** 3),
            temporary_bytes=runtime.temporary_bytes or 0,
        )
        with self.storage.installation(asset_id, estimate, kind="runtime") as install:
            payload = install.staging / "payload"
            payload.mkdir()

            completed = 0

            def progress(label: str, done: int, total: int) -> None:
                if cancel.is_set():
                    raise CancelledError()
                report(AssetProgress("downloading", completed + done,
                                     total_download if total_download is not None else 0))

            for index, url in enumerate(runtime.archives):
                tarred = url.endswith(".tar.gz")
                archive = install.staging / f"archive-{index}{'.tar.gz' if tarred else '.zip'}"
                expected = {}
                if runtime.archive_sha256 and runtime.archive_sha256[index] is not None:
                    expected["expected_sha256"] = runtime.archive_sha256[index]
                if sizes and sizes[index] is not None:
                    expected["expected_size_bytes"] = sizes[index]
                self.store._fetch_file(url, archive, asset_id, progress, **expected)
                completed += archive.stat().st_size
                report(AssetProgress("installing"))
                if tarred:
                    with tarfile.open(archive) as packed:
                        for member in packed:
                            if cancel.is_set():
                                raise CancelledError()
                            # The filter refuses links and paths that leave the target.
                            packed.extract(member, payload, filter="data")
                    archive.unlink()
                    continue
                with zipfile.ZipFile(archive) as zipped:
                    for info in zipped.infolist():
                        if cancel.is_set():
                            raise CancelledError()
                        relative = Path(info.filename)
                        if (relative.is_absolute() or ".." in relative.parts
                                or ":" in info.filename or "\\" in info.filename
                                or (info.external_attr >> 16) & 0o170000 == 0o120000):
                            raise DependencyNotReady("Unsafe runtime archive member")
                        zipped.extract(info, payload)
                archive.unlink()
            if not any(p.is_file() and p.stat().st_size > 0
                       for p in payload.rglob(runtime.executable)):
                raise DependencyNotReady("Runtime executable missing after installation")
            if cancel.is_set():
                raise CancelledError()
            if (runtime.installed_size_bytes is not None
                    and _safe_tree(payload) != runtime.installed_size_bytes):
                raise DependencyNotReady("Runtime installed size mismatch")
            name = f"runtime-{runtime.id}-{runtime.version}-{runtime.variant}"
            return install.publish(payload, name)