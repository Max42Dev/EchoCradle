"""Read-only discovery and cached-only adapters for the existing visual workers.

Deployment JSON is trusted local configuration, never request input. A packaged
deployment uses ECHOCRADLE_VISUAL_CONFIG or <app home>/visual.json. Source checkouts
can reuse an existing worker deployment without copying it into application home.
"""
from __future__ import annotations

import os
import threading
from concurrent.futures import CancelledError
from pathlib import Path
from typing import Any

from .paths import app_dir
from .provisioning import AssetAdapter, ProgressReporter
from .visual import VisualBackend, VisualError

VISUAL_STAGES = {"image": "image", "image_to_3d": "image_to_3d", "animation": "animate_3d"}
VISUAL_PIPELINES = {
    "image": "dreamshaper-8:cuda",
    "image_to_3d": "triposr:cuda",
    "animation": "unirig-retarget:cuda",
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
                "image_worker.py", "triposr_worker.py", "rig_worker.py", "motion_worker.py",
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


class VisualDeploymentError(VisualError):
    """Cached deployment is absent; automatic visual provisioning is not implemented."""

    code = "VISUAL_DEPLOYMENT_UNAVAILABLE"
    retryable = False


class VisualHost:
    """Virtual admission host: workers own native residency, never this process."""

    def __init__(self, pipeline_id: str, stage: str, backend: VisualBackend) -> None:
        self.pipeline_id = pipeline_id
        self.stage = stage
        self.backend = backend
        self._selected = False
        self._availability: dict[str, Any] = {"available": False, "reasons": [
            "Cached visual deployment has not been checked",
        ]}
        self._lock = threading.Lock()

    @property
    def loaded_model_id(self) -> str | None:
        return self.pipeline_id if self._selected else None

    def availability(self) -> dict[str, Any]:
        """Snapshot only; checks run on the provisioning/inference worker."""
        with self._lock:
            return {**self._availability, "reasons": list(self._availability["reasons"])}

    def check(self) -> bool:
        status = self.backend.availability()[self.stage]
        with self._lock:
            self._availability = {**status, "reasons": list(status["reasons"])}
        return status["available"] is True

    def require_cached(self) -> None:
        if not self.check():
            raise VisualDeploymentError("Cached visual deployment unavailable: "
                                        + "; ".join(self.availability()["reasons"]))

    def load(self, installed: object = None) -> None:
        self.require_cached()
        self._selected = True

    def unload(self) -> None:
        self._selected = False

    def asset_adapter(self, asset_id: str) -> AssetAdapter:
        def ensure(cancel: threading.Event, report: ProgressReporter) -> object:
            if cancel.is_set():
                raise CancelledError()
            self.require_cached()
            if cancel.is_set():
                raise CancelledError()
            return self.backend.config_path

        return AssetAdapter(asset_id, ensure, self.check)