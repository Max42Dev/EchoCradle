"""Configuration-only application API: no hosts, provisioning or store writer lock.

Shared storage is opened only for explicit cleanup operations, never configuration
reads, previews or saves. Configuration writes use a short-lived file coordination
lock, never the inference store lock. Non-cooperating external editors are checked
immediately before replace; no portable filesystem offers compare-and-swap against
an arbitrary editor writing in that final check/replace interval.
"""

from __future__ import annotations

from collections.abc import Callable, Mapping
from contextlib import contextmanager
from dataclasses import dataclass, replace
import hashlib
import json
import os
from pathlib import Path
import tempfile
from typing import Any, Iterator, Protocol
import uuid

from .config import (
    ConfigurationError, OrchestratorConfig, config_path, load_configuration,
)
from .pipelines import PipelineCatalog
from .resolution import (
    HardwareSnapshot, ResolvedConfiguration, ResolutionError, hardware_from_report,
    resolve_configuration, _accounting, _budget, _device_candidates, _place,
)


def _token(value: Any) -> str:
    return hashlib.sha256(json.dumps(
        value, sort_keys=True, allow_nan=False, separators=(",", ":"),
    ).encode()).hexdigest()


def file_revision(path: str | Path) -> str:
    """Content identity, including a distinct absent-file identity."""
    try:
        return "sha256:" + hashlib.sha256(Path(path).read_bytes()).hexdigest()
    except FileNotFoundError:
        return "missing"


class ConfigurationConflict(ConfigurationError):
    """Reload/repreview required; nothing has been overwritten."""


@dataclass(frozen=True)
class LoadedConfiguration:
    path: Path
    config: OrchestratorConfig
    revision: str


@dataclass(frozen=True)
class ConfigurationPreview:
    config: OrchestratorConfig | None
    resolved: ResolvedConfiguration | None
    catalog_revision: str
    hardware_revision: str
    draft_revision: str
    errors: tuple[Mapping[str, Any], ...] = ()

    @property
    def feasible(self) -> bool:
        return self.resolved is not None and not self.errors

    def to_dict(self) -> dict[str, Any]:
        return {
            "feasible": self.feasible, "errors": [dict(e) for e in self.errors],
            "catalog_revision": self.catalog_revision,
            "hardware_revision": self.hardware_revision,
            "draft_revision": self.draft_revision,
            "resolved": self.resolved.to_dict() if self.resolved else None,
            "remaining_vram_gib": (
                self.resolved.budget.ai_vram_gib
                - self.resolved.accounting.scheduled_peak_vram_gib
                if self.resolved else None
            ),
        }


class CleanupBackend(Protocol):
    """Injection seam; the backend owns ALL storage safety/accounting.

    preview_cleanup must return an immutable proposal (including paths, actual
    bytes, protected/skipped assets and store revision). cleanup_unused_models
    must lock shared storage and recheck ownership, dependencies, leases, live
    selections and pins before deleting. It must never provision.
    The facade deliberately treats both results as opaque rather than guessing
    the independently developed storage module's types.
    """

    def preview_cleanup(self, resolved: ResolvedConfiguration) -> Any: ...

    def cleanup_unused_models(self, proposal: Any,
                              resolved: ResolvedConfiguration) -> Any: ...


class _ManagedCleanupBackend:
    """Short-lived storage handles; proposal integrity persists in the manifest."""

    def __init__(self) -> None:
        self._root: Path | None = None

    def _storage(self, resolved: ResolvedConfiguration) -> Any:
        from .paths import model_store_dir
        from .storage import ManagedStorage

        if self._root is None:
            self._root = model_store_dir()
        return ManagedStorage(
            self._root, min_free_gib=resolved.config.storage.min_free_gib,
            evict_unselected=resolved.config.storage.evict_unselected,
        )

    def preview_cleanup(self, resolved: ResolvedConfiguration) -> Any:
        protected = {asset_id for pipeline in resolved.selections.values()
                     for asset_id in pipeline.asset_ids}
        with self._storage(resolved) as storage:
            # ManagedStorage expands dependencies, pins and live leases transitively.
            return storage.preview_cleanup(protected, draft_id=_token(resolved.to_dict()))

    def cleanup_unused_models(self, proposal: Any, resolved: ResolvedConfiguration) -> Any:
        with self._storage(resolved) as storage:
            return storage.execute_cleanup(proposal, draft_id=_token(resolved.to_dict()))


@contextmanager
def _configuration_lock(path: Path) -> Iterator[None]:
    # Keep a stable inode: unlinking a coordination file permits split locks.
    # Advisory locks are released by the OS even if a writer crashes.
    with path.open("a+b") as handle:
        if os.name == "nt":
            import msvcrt

            handle.seek(0)
            try:
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            except OSError as exc:
                raise ConfigurationConflict("Another configuration writer is active") from exc
        else:
            import fcntl

            try:
                fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as exc:
                raise ConfigurationConflict("Another configuration writer is active") from exc
        try:
            yield
        finally:
            if os.name == "nt":
                handle.seek(0)
                msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                fcntl.flock(handle.fileno(), fcntl.LOCK_UN)


@dataclass(frozen=True)
class CleanupProposal:
    identity: str
    draft_revision: str
    catalog_revision: str
    hardware_revision: str
    selections: tuple[tuple[str, str], ...]
    storage_proposal: Any


def _probe() -> HardwareSnapshot:
    # Import only when explicitly requested, not when opening/reading a config.
    from .probe import probe

    return hardware_from_report(probe())


class ConfigurationFacade:
    """Small synchronous API; desktop callers dispatch these methods off-thread."""

    def __init__(self, catalog: PipelineCatalog | None = None, *,
                 hardware_probe: Callable[[], HardwareSnapshot] | None = None,
                 cleanup_backend: CleanupBackend | None = None) -> None:
        self.catalog = catalog if catalog is not None else PipelineCatalog.default()
        self._probe = hardware_probe or _probe
        self._cleanup_backend = (cleanup_backend if cleanup_backend is not None
                     else _ManagedCleanupBackend())
        self._proposals: dict[str, CleanupProposal] = {}

    @property
    def cleanup_available(self) -> bool:
        return True

    def describe_configuration_options(self) -> dict[str, Any]:
        capabilities = []
        for role, supported in self.catalog.capabilities.items():
            choices = [p.to_dict() for p in self.catalog.candidates(role)]
            reasons = (() if any(p["eligible"] for p in choices) else (
                "Unsupported capability" if not supported else "No eligible pipeline",
            ))
            capabilities.append({
                "id": role, "supported": supported, "choices": choices,
                "reasons": list(reasons), "special_choices": ["auto"],
            })
        return {"schema_version": 1, "defaults": OrchestratorConfig().to_dict(),
                "catalog_revision": self.catalog.revision, "capabilities": capabilities,
                "cleanup_available": self.cleanup_available}

    def probe_configuration_hardware(self) -> HardwareSnapshot:
        result = self._probe()
        if not isinstance(result, HardwareSnapshot):
            raise ConfigurationError("Probe must return a HardwareSnapshot")
        return result

    def describe_hardware(self, snapshot: HardwareSnapshot,
                          draft: OrchestratorConfig | Mapping[str, Any]) -> dict[str, Any]:
        """Presentation and authoritative budgets, even without eligible pipelines.

        A feasible portfolio uses the resolver's actual device. Otherwise automatic
        hardware preview picks maximum AI dedicated VRAM (device ID breaks ties).
        That fallback is explicitly not a resolved or runnable portfolio.
        """
        if not isinstance(snapshot, HardwareSnapshot):
            raise ConfigurationError("Expected a HardwareSnapshot")
        config = draft if isinstance(draft, OrchestratorConfig) else (
            OrchestratorConfig.from_dict(draft)
        )
        candidates = _device_candidates(config, snapshot)  # Reject unknown explicit devices.
        error = None
        try:
            resolved = resolve_configuration(config, snapshot, self.catalog)
            budget = resolved.budget
            selection = "resolved_portfolio"
            estimate_accounting = resolved.accounting
            portfolio_estimate = {
                "resolved": True,
                "method": "all selected pipelines",
                "pipelines": {role: pipeline.id
                              for role, pipeline in resolved.selections.items()},
                "accounting": estimate_accounting.to_dict(),
                "scheduled_peak_vram_gib": estimate_accounting.scheduled_peak_vram_gib,
                "remaining_vram_gib": (
                    resolved.budget.ai_vram_gib
                    - estimate_accounting.scheduled_peak_vram_gib
                ),
            }
        except ResolutionError as exc:
            error = exc.to_dict()
            budgets = [_budget(config, snapshot, device) for device in candidates]
            budget = min(budgets, key=lambda b: (-b.ai_vram_gib, b.device_id))
            selection = "resource_preview"
            # Automatic rows are not scheduled selections; report only explicit pins.
            estimates = []
            estimated_pipelines: dict[str, str] = {}
            for role, pin in config.pipelines.items():
                try:
                    pipeline = self.catalog.get(pin)
                except KeyError:
                    continue
                estimates.append(pipeline)
                estimated_pipelines[role] = pipeline.id
            residency = config.resources.residency
            estimate_accounting = _accounting(
                _place(tuple(estimates), residency, budget, config.resources.vram_caps),
                residency, 0.0)
            portfolio_estimate = {
                "resolved": False,
                "method": "explicit selections only; full portfolio is unresolved",
                "pipelines": estimated_pipelines,
                "accounting": estimate_accounting.to_dict(),
                "scheduled_peak_vram_gib": estimate_accounting.scheduled_peak_vram_gib,
                "remaining_vram_gib": (
                    budget.ai_vram_gib - estimate_accounting.scheduled_peak_vram_gib
                ),
            }
        devices = []
        for device in snapshot.devices:
            shared = device.shared_system_memory_gib
            devices.append({
                **device.to_dict(),
                "dedicated_capacity_gib": device.total_vram_gib,
                "dedicated_used_gib": device.total_vram_gib - device.free_vram_gib,
                "dedicated_free_gib": device.free_vram_gib,
                "shared_system_memory_unknown_reason": (
                    device.shared_system_memory_unknown_reason or "Shared capacity not reported"
                ) if shared is None else None,
                "total_gpu_memory_capacity_gib": (
                    device.total_vram_gib + shared if shared is not None else None
                ),
            })
        return {
            "devices": devices, "selected_device_id": budget.device_id,
            "selection": selection, "resolution_error": error, "budget": budget.to_dict(),
            "portfolio_estimate": portfolio_estimate,
            "memory_explanation": (
                "All memory values are GiB. Total GPU memory capacity is dedicated plus DXGI "
                "shared system memory capacity, not currently available memory. Shared memory "
                "overlaps system RAM, is not equivalent to dedicated VRAM, and contributes "
                "nothing to the AI VRAM budget. Unknown shared capacity is not estimated."
            ),
            "selection_explanation": (
                "Device selected by the resolved portfolio" if selection == "resolved_portfolio"
                else "Hardware-only preview: automatic selects maximum AI dedicated VRAM, "
                     "then device ID; explicit CPU/GPU choice is retained. No runnable "
                     "portfolio is implied."
            ),
        }

    def load_configuration(self, path: str | Path | None = None) -> LoadedConfiguration:
        target = config_path(path).resolve()
        before = file_revision(target)
        config = load_configuration(path)
        if file_revision(target) != before:
            raise ConfigurationConflict("Configuration changed while being loaded; reload")
        return LoadedConfiguration(target, config, before)

    def preview_configuration(self, draft: OrchestratorConfig | Mapping[str, Any],
                              hardware_snapshot: HardwareSnapshot) -> ConfigurationPreview:
        catalog_revision = self.catalog.revision
        hardware_revision = _token(hardware_snapshot.to_dict())
        config = None
        draft_revision = "invalid"
        try:
            config = draft if isinstance(draft, OrchestratorConfig) else (
                OrchestratorConfig.from_dict(draft)
            )
            draft_revision = _token(config.to_dict())
            resolved = resolve_configuration(config, hardware_snapshot, self.catalog)
            return ConfigurationPreview(config, resolved, catalog_revision,
                                        hardware_revision, draft_revision)
        except ConfigurationError as exc:
            error = (exc.to_dict() if isinstance(exc, ResolutionError) else
                     {"code": "INVALID_CONFIGURATION", "message": str(exc)})
            return ConfigurationPreview(config, None, catalog_revision, hardware_revision,
                                        draft_revision, (error,))

    def auto_configure(self, draft: OrchestratorConfig | Mapping[str, Any],
                       hardware_snapshot: HardwareSnapshot) -> ConfigurationPreview:
        config = draft if isinstance(draft, OrchestratorConfig) else (
            OrchestratorConfig.from_dict(draft)
        )
        # Existing concrete selections are user pins; only Automatic rows resolve.
        preview = self.preview_configuration(config, hardware_snapshot)
        if not preview.feasible:
            return preview
        assert preview.resolved is not None
        choices = {role: p.id for role, p in preview.resolved.selections.items()}
        return self.preview_configuration(replace(config, pipelines=choices), hardware_snapshot)

    def save_configuration(self, path: str | Path, draft: OrchestratorConfig | Mapping[str, Any],
                           hardware_snapshot: HardwareSnapshot, *, expected_revision: str,
                           preview: ConfigurationPreview) -> LoadedConfiguration:
        """Revalidate exactly the displayed inputs; never silently reselect on save."""
        current = self.preview_configuration(draft, hardware_snapshot)
        self._check_preview(preview, current)
        target = config_path(path).resolve()
        assert current.config is not None
        payload = (json.dumps(current.config.to_dict(), indent=2, allow_nan=False) + "\n").encode()
        target.parent.mkdir(parents=True, exist_ok=True)
        lock = target.with_name(target.name + ".write.lock")
        with _configuration_lock(lock):
            temporary: str | None = None
            try:
                if file_revision(target) != expected_revision:
                    raise ConfigurationConflict("Configuration changed externally; reload before saving")
                with tempfile.NamedTemporaryFile(dir=target.parent, prefix=f".{target.name}.",
                                                 suffix=".tmp", delete=False) as stream:
                    temporary = stream.name
                    stream.write(payload)
                    stream.flush()
                    os.fsync(stream.fileno())
                if file_revision(target) != expected_revision:
                    raise ConfigurationConflict("Configuration changed externally during save")
                os.replace(temporary, target)
                temporary = None
            finally:
                if temporary is not None:
                    Path(temporary).unlink(missing_ok=True)
        return LoadedConfiguration(target, current.config,
                                   "sha256:" + hashlib.sha256(payload).hexdigest())

    @staticmethod
    def _check_preview(previous: ConfigurationPreview, current: ConfigurationPreview) -> None:
        if not current.feasible:
            raise ConfigurationError(json.dumps([dict(e) for e in current.errors]))
        if not previous.feasible or (
            previous.catalog_revision, previous.hardware_revision, previous.draft_revision
        ) != (current.catalog_revision, current.hardware_revision, current.draft_revision):
            raise ConfigurationConflict("Draft, catalog or hardware changed; preview again")

    def preview_cleanup(self, draft: OrchestratorConfig | Mapping[str, Any],
                        hardware_snapshot: HardwareSnapshot) -> CleanupProposal:
        preview = self.preview_configuration(draft, hardware_snapshot)
        self._check_preview(preview, preview)
        assert preview.resolved is not None
        storage = self._cleanup_backend.preview_cleanup(preview.resolved)
        proposal = CleanupProposal(
            uuid.uuid4().hex, preview.draft_revision, preview.catalog_revision,
            preview.hardware_revision,
            tuple(sorted((k, p.id) for k, p in preview.resolved.selections.items())), storage,
        )
        # Only the latest confirmation is valid, and no unbounded proposal cache.
        self._proposals.clear()
        self._proposals[proposal.identity] = proposal
        return proposal

    def cleanup_unused_models(self, proposal: CleanupProposal,
                              draft: OrchestratorConfig | Mapping[str, Any],
                              hardware_snapshot: HardwareSnapshot, *, confirmed: bool) -> Any:
        if confirmed is not True:
            raise ConfigurationError("Explicit cleanup confirmation is required")
        if self._proposals.pop(proposal.identity, None) is not proposal:
            raise ConfigurationConflict("Unknown, replaced or consumed cleanup proposal")
        preview = self.preview_configuration(draft, hardware_snapshot)
        if not preview.feasible or (
            proposal.draft_revision, proposal.catalog_revision, proposal.hardware_revision
        ) != (preview.draft_revision, preview.catalog_revision, preview.hardware_revision):
            raise ConfigurationConflict("Cleanup inputs changed; preview and confirm again")
        assert preview.resolved is not None
        return self._cleanup_backend.cleanup_unused_models(proposal.storage_proposal,
                                                           preview.resolved)