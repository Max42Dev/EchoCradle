"""Read-only discovery and cached-only adapters for the existing visual workers.

Deployment JSON is trusted local configuration, never request input. A packaged
deployment uses ECHOCRADLE_VISUAL_CONFIG or <app home>/visual.json. Source checkouts
can reuse an existing worker deployment without copying it into application home.
"""
from __future__ import annotations

import os
import re
import threading
from concurrent.futures import CancelledError
from pathlib import Path
from typing import Any

from .paths import app_dir
from .provisioning import AssetAdapter, ProgressReporter
from . import visual
from .visual import VisualBackend, VisualError

VISUAL_STAGES = {"image": "image", "object_3d": "object_3d", "image_to_3d": "image_to_3d",
                 "animation": "animate_3d"}
# Role -> every real pipeline for that role (image_to_3d has several backends).
VISUAL_PIPELINES: dict[str, tuple[str, ...]] = {
    role: visual.VISUAL_PIPELINES[stage] for role, stage in VISUAL_STAGES.items()
}


def visual_config_path(path: str | Path | None = None) -> Path:
    """Resolve deployment metadata without creating directories or copying assets.

    Explicit descriptor path wins, then environment, then application metadata.
    Only a development checkout may discover existing automatic.local.json files;
    no experiment location or machine-specific model path is baked into players.
    """
    configured = path if path is not None else os.environ.get("ECHOCRADLE_VISUAL_CONFIG")
    if configured is not None:
        return Path(configured).expanduser().resolve()
    default = app_dir(create=False) / "visual.json"
    if default.is_file():
        return default.resolve()
    root = Path(__file__).resolve().parents[2]
    if (root / ".git").exists() and (root / "orchestrator/pyproject.toml").is_file():
        candidates = sorted((root / "experiments").glob("**/automatic.local.json"))
        for candidate in candidates:
            if all((candidate.parent / "src" / worker).is_file() for worker in (
                "triposr_worker.py", "rig_worker.py", "motion_worker.py",
            )):
                return candidate.resolve()
    return default.resolve()


def visual_backend(path: str | Path | None = None) -> VisualBackend:
    """Construct the cached backend; optional worker_source relocates its scripts.

    Existing experiment metadata needs no changes. App-home metadata can point
    worker_source at a deployed script directory, relative to the JSON location.
    Missing/invalid metadata remains an availability failure, not an installation.
    """
    backend = VisualBackend(visual_config_path(path))
    if not backend._config_error:
        source = backend._config.get("worker_source")
        if source is not None:
            if not isinstance(source, str) or not source:
                backend._config_error = "worker_source must be a nonempty directory path"
            else:
                backend.source = (backend.config_path.parent / source).resolve()
    return backend


_ABSOLUTE = re.compile(r"(?:[A-Za-z]:)?[\\/][^\s;:]*[\\/]([^\s;:\\/]+)")


def deployment_reasons(backend: VisualBackend, role: str,
                       pipeline_id: str) -> tuple[str, ...]:
    """Catalog-time key/file/snapshot check of one pipeline (no git, no inference).

    Empty means the cached deployment looks complete; pinned checkouts are still
    verified by ``VisualHost.check`` before every job. Reasons are reduced to file
    names: they land in resolved reports and API responses, not just local logs.
    """
    status = backend.pipeline_availability(VISUAL_STAGES[role], pipeline_id, pins=False)
    return tuple(_ABSOLUTE.sub(r"\1", reason) for reason in status["reasons"])


class VisualDeploymentError(VisualError):
    """Cached deployment is absent; automatic visual provisioning is not implemented."""

    code = "VISUAL_DEPLOYMENT_UNAVAILABLE"
    retryable = False


class VisualHost:
    """Admission host for one visual pipeline.

    Resident pipelines (``visual.RESIDENT_PIPELINES``) own a long-lived worker
    process: ``load`` starts it and waits until its weights are on the device,
    ``unload`` kills its tree. A worker killed by cancellation, a timeout or a crash
    makes ``loaded_model_id`` None, so admission reloads it for the next job.
    Per-job pipelines (TripoSR, animation, placeholders) only mark the selection.
    """

    def __init__(self, pipeline_id: str, stage: str, backend: VisualBackend) -> None:
        self.pipeline_id = pipeline_id
        self.stage = stage
        self.backend = backend
        self.resident = (pipeline_id in visual.RESIDENT_PIPELINES
                         and callable(getattr(backend, "open_worker", None)))
        self.loads = 0
        self._selected = False
        self._availability: dict[str, Any] = {"available": False, "reasons": [
            "Cached visual deployment has not been checked",
        ]}
        self._lock = threading.Lock()

    @property
    def worker(self) -> Any:
        return self.backend.workers.get(self.pipeline_id) if self.resident else None

    @property
    def loaded_model_id(self) -> str | None:
        if not self._selected:
            return None
        if self.resident and (self.worker is None or not self.worker.alive):
            return None
        return self.pipeline_id

    def availability(self) -> dict[str, Any]:
        """Snapshot only; checks run on the provisioning/inference worker."""
        with self._lock:
            return {**self._availability, "reasons": list(self._availability["reasons"])}

    def check(self) -> bool:
        status = self.backend.pipeline_availability(self.stage, self.pipeline_id)
        with self._lock:
            self._availability = {**status, "reasons": list(status["reasons"])}
        return status["available"] is True

    def require_cached(self) -> None:
        if not self.check():
            raise VisualDeploymentError("Cached visual deployment unavailable: "
                                        + "; ".join(self.availability()["reasons"]))

    def load(self, installed: object = None, should_stop: Any = None) -> None:
        """``should_stop`` aborts a resident worker's (minutes-long) weight load."""
        self.require_cached()
        if self.resident:
            self._selected = False
            self.backend.open_worker(self.stage, self.pipeline_id, should_stop=should_stop)
            self.loads += 1
        self._selected = True

    def unload(self) -> None:
        self._selected = False
        if self.resident:
            self.backend.close_worker(self.pipeline_id)

    def resident_status(self) -> dict[str, Any]:
        """Measured figures of the loaded worker (self-reported after load and each job)."""
        worker = self.worker
        from .visual_dust import DustWorker

        if not isinstance(worker, (visual.ResidentWorker, DustWorker)):
            worker = None
        return {"resident": self.resident, "loaded": self.loaded_model_id is not None,
                "loads": self.loads,
                "load_seconds": worker.load_seconds if worker is not None else None,
                "jobs": worker.jobs if worker is not None else 0,
                "memory": dict(worker.memory) if worker is not None else {}}

    def asset_adapter(self, asset_id: str) -> AssetAdapter:
        def ensure(cancel: threading.Event, report: ProgressReporter) -> object:
            if cancel.is_set():
                raise CancelledError()
            self.require_cached()
            if cancel.is_set():
                raise CancelledError()
            return self.backend.config_path

        return AssetAdapter(asset_id, ensure, self.check)