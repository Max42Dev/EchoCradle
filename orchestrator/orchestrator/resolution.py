"""Deterministic joint quality optimization with single-device, GiB accounting.

Resident portfolios conservatively sum full peaks (minus explicitly verified
shared allocations). Staging estimates each capability independently on demand;
it makes no coexistence guarantee. Runtime admission must independently enforce
host concurrency and recheck memory before loading and inference. A full RAM
peak does not establish residency; unknown residency receives no runtime credit.
"""

from __future__ import annotations

import ctypes
import math
import os
import shutil
import sys
from collections.abc import Mapping
from dataclasses import dataclass, field, replace
from types import MappingProxyType
from typing import Any, TYPE_CHECKING

from .config import (ALWAYS_LOADED, CAPABILITIES, ConfigurationError, OrchestratorConfig,
                     finite_nonnegative)
from .gpu_memory import SharedMemoryReport, probe_shared_gpu_memory
from .pipelines import PipelineCatalog, PipelineDescriptor

if TYPE_CHECKING:
    from .probe import ProbeReport


class ResolutionError(ConfigurationError):
    """A complete portfolio could not be resolved; never silently disables roles."""

    def __init__(self, message: str, *, code: str = "CONFIGURATION_UNRESOLVABLE",
                 reasons: Mapping[str, Any] | None = None) -> None:
        super().__init__(message)
        self.code = code
        self.reasons = dict(reasons or {})

    def to_dict(self) -> dict[str, Any]:
        return {"code": self.code, "message": str(self), "reasons": self.reasons}


@dataclass(frozen=True)
class GPUDevice:
    id: str
    total_vram_gib: float
    free_vram_gib: float
    name: str = ""
    backend: str = "cuda"
    game_vram_used_gib: float | None = None
    shared_system_memory_gib: float | None = None
    shared_system_memory_unknown_reason: str | None = None

    def __post_init__(self) -> None:
        if not isinstance(self.id, str) or not self.id or self.id in ("auto", "cpu"):
            raise ConfigurationError("GPU needs a unique identifier other than auto/cpu")
        if self.backend != "cuda":
            raise ConfigurationError("Only the implemented cuda GPU backend is supported")
        for name in ("total_vram_gib", "free_vram_gib", "game_vram_used_gib",
                     "shared_system_memory_gib"):
            value = getattr(self, name)
            if value is not None or name in ("total_vram_gib", "free_vram_gib"):
                object.__setattr__(self, name, finite_nonnegative(value, name))
        reason = self.shared_system_memory_unknown_reason
        if reason is not None and (not isinstance(reason, str) or not reason.strip()):
            raise ConfigurationError("Shared memory unknown reason must be a nonempty string")
        if self.shared_system_memory_gib is not None and reason is not None:
            raise ConfigurationError("Known shared memory capacity cannot have an unknown reason")
        if self.free_vram_gib > self.total_vram_gib:
            raise ConfigurationError("Free VRAM exceeds dedicated capacity")
        if (self.game_vram_used_gib is not None
                and self.game_vram_used_gib > self.total_vram_gib - self.free_vram_gib):
            raise ConfigurationError("Attributed game memory exceeds used device memory")

    def to_dict(self) -> dict[str, Any]:
        return dict(vars(self))


@dataclass(frozen=True)
class HardwareSnapshot:
    devices: tuple[GPUDevice, ...] = ()
    available_ram_gib: float = 0.0
    free_disk_gib: float = 0.0
    probed_at: float = 0.0
    assumptions: tuple[str, ...] = ()
    #: Memory Windows can still promise to programs (RAM plus swap file, GPU memory
    #: included); ``None`` where the system sets no such limit.
    available_commit_gib: float | None = None
    #: Physical RAM of the PC; ``None``: unknown.
    total_ram_gib: float | None = None

    def __post_init__(self) -> None:
        if not isinstance(self.devices, (tuple, list)) or any(
            not isinstance(d, GPUDevice) for d in self.devices
        ):
            raise ConfigurationError("devices must contain GPUDevice snapshots")
        object.__setattr__(self, "devices", tuple(self.devices))
        if len({d.id for d in self.devices}) != len(self.devices):
            raise ConfigurationError("Duplicate GPU identifiers")
        for name in ("available_ram_gib", "free_disk_gib", "probed_at"):
            object.__setattr__(self, name, finite_nonnegative(getattr(self, name), name))
        if not isinstance(self.assumptions, (list, tuple)) or any(
            not isinstance(v, str) for v in self.assumptions
        ):
            raise ConfigurationError("assumptions must be strings")
        object.__setattr__(self, "assumptions", tuple(self.assumptions))

    def to_dict(self) -> dict[str, Any]:
        return {"devices": [d.to_dict() for d in self.devices],
                "available_ram_gib": self.available_ram_gib,
                "free_disk_gib": self.free_disk_gib, "probed_at": self.probed_at,
                "available_commit_gib": self.available_commit_gib,
                "total_ram_gib": self.total_ram_gib,
                "assumptions": list(self.assumptions)}


def _windows_memory() -> Any:
    """GlobalMemoryStatusEx (bytes), or ``None``."""
    if sys.platform == "win32":
        class MemoryStatus(ctypes.Structure):
            _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong)] + [
                (name, ctypes.c_ulonglong) for name in (
                    "total_phys", "avail_phys", "total_page", "avail_page",
                    "total_virtual", "avail_virtual", "avail_extended",
                )
            ]
        status = MemoryStatus()
        status.length = ctypes.sizeof(status)
        if ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(status)):
            return status
    return None


def _available_commit_gib() -> float | None:
    """What programs may still allocate before Windows refuses (it counts GPU memory too)."""
    status = _windows_memory()
    if status is None:
        return None
    swap = (status.total_page - status.total_phys) / 1024 ** 3
    return status.avail_page / 1024 ** 3 + _swap_growth_gib(swap)


def _swap_growth_gib(swap_gib: float) -> float:
    """How far Windows may still enlarge a swap file it manages itself: up to an eighth of
    the system drive (measured 2026-12-22: 20 GiB of 160), and only into free disk space."""
    try:
        import winreg

        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control"
                            r"\Session Manager\Memory Management") as key:
            files = winreg.QueryValueEx(key, "PagingFiles")[0]
        if not any(str(file).startswith("?:") for file in files):
            return 0.0  # A fixed size, or none.
        disk = shutil.disk_usage(os.environ.get("SystemDrive", "C:") + "\\")
    except (ImportError, OSError):
        return 0.0
    return max(0.0, min(disk.total / 8, disk.free + swap_gib * 1024 ** 3) / 1024 ** 3 - swap_gib)


def _available_ram_gib() -> float:
    """Query available physical RAM, never substitute legacy total capacity."""
    if sys.platform == "win32":
        status = _windows_memory()
        if status is not None:
            return status.avail_phys / 1024 ** 3
    elif sys.platform.startswith("linux"):
        from pathlib import Path

        try:
            for line in Path("/proc/meminfo").read_text().splitlines():
                if line.startswith("MemAvailable:"):
                    return int(line.split()[1]) / 1024 ** 2
        except (OSError, ValueError):
            pass
    return 0.0  # Unknown memory must not become an unlimited budget.


def hardware_from_report(report: ProbeReport, *,
                         available_ram_gib: float | None = None,
                         obtain_shared_memory: bool = True,
                         shared_memory_report: SharedMemoryReport | None = None,
                         ) -> HardwareSnapshot:
    """Adapt legacy binary-GiB measurements, discarding its pooled/slack budget.

    Multi-GPU legacy sampling pools free memory; only raw per-device readings are
    used there. The single-GPU minimum sample is usable. IDs are cuda:<ordinal>;
    callers needing stable UUID placement should construct a fresh snapshot.
    """
    if shared_memory_report is None:
        shared_memory_report = (probe_shared_gpu_memory() if obtain_shared_memory and report.gpus
                                else SharedMemoryReport(unknown_reason="DXGI query not requested"))
    capacities = shared_memory_report.match(tuple(gpu.name for gpu in report.gpus))
    devices = []
    for index, gpu in enumerate(report.gpus):
        free = gpu.free_gb
        if len(report.gpus) == 1:
            free = min(free, report.min_free_vram_gb)
        capacity = capacities[index]
        devices.append(GPUDevice(
            f"cuda:{index}", gpu.total_gb, free, name=gpu.name,
            shared_system_memory_gib=capacity.gib,
            shared_system_memory_unknown_reason=capacity.unknown_reason,
        ))
    ram = _available_ram_gib() if available_ram_gib is None else available_ram_gib
    return HardwareSnapshot(
        devices=tuple(devices), available_ram_gib=ram, free_disk_gib=report.free_disk_gb,
        probed_at=report.probed_at, available_commit_gib=_available_commit_gib(),
        total_ram_gib=report.ram_gb or None,
        assumptions=(
            "Legacy GB fields are binary GiB (MiB/1024 and bytes/1024**3)",
            "Legacy total RAM, pooled free VRAM and old reserve/slack are not used",
            "Multi-GPU free memory is a per-device reading, not a sampled minimum",
            "Game memory attribution unavailable; conservatively subtract full game reserve",
            "DXGI shared system memory is capacity, overlaps RAM and is never dedicated VRAM",
        ),
    )


@dataclass(frozen=True)
class ResourceBudget:
    device_id: str
    total_vram_gib: float
    free_vram_gib: float
    unconsumed_game_vram_reserve_gib: float
    safety_margin_gib: float
    ai_vram_gib: float
    available_ram_gib: float
    game_ram_reserve_gib: float
    ai_ram_gib: float

    def to_dict(self) -> dict[str, Any]:
        return dict(vars(self))


@dataclass(frozen=True)
class PortfolioAccounting:
    summed_peak_vram_gib: float
    summed_peak_ram_gib: float
    resident_peak_vram_gib: float
    resident_peak_ram_gib: float
    scheduled_peak_vram_gib: float
    scheduled_peak_ram_gib: float
    on_demand_peaks_gib: Mapping[str, tuple[float, float]]
    shared_asset_ids: tuple[str, ...]
    normalized_quality: float

    def to_dict(self) -> dict[str, Any]:
        return {**vars(self), "on_demand_peaks_gib": {
                role: {"vram_gib": peak[0], "ram_gib": peak[1]}
                for role, peak in self.on_demand_peaks_gib.items()},
                "shared_asset_ids": list(self.shared_asset_ids)}


@dataclass(frozen=True)
class ResolvedConfiguration:
    config: OrchestratorConfig
    hardware: HardwareSnapshot
    catalog_revision: str
    selections: Mapping[str, PipelineDescriptor]
    effective_residency: str
    budget: ResourceBudget
    accounting: PortfolioAccounting
    reasons: Mapping[str, tuple[str, ...]] = field(default_factory=dict)
    warnings: tuple[str, ...] = ()
    excluded_candidates: Mapping[str, tuple[str, ...]] = field(default_factory=dict)

    def __post_init__(self) -> None:
        for name in ("selections", "reasons", "excluded_candidates"):
            object.__setattr__(self, name, MappingProxyType(dict(getattr(self, name))))

    def to_dict(self) -> dict[str, Any]:
        return {
            "schema_version": 1, "configuration": self.config.to_dict(),
            "hardware": self.hardware.to_dict(), "catalog_revision": self.catalog_revision,
            "selections": {k: v.to_dict() for k, v in self.selections.items()},
            "effective_residency": self.effective_residency, "budget": self.budget.to_dict(),
            "accounting": self.accounting.to_dict(),
            "reasons": {k: list(v) for k, v in self.reasons.items()},
            "warnings": list(self.warnings),
            "excluded_candidates": {k: list(v) for k, v in self.excluded_candidates.items()},
        }


def _device_candidates(config: OrchestratorConfig,
                       hardware: HardwareSnapshot) -> list[GPUDevice | None]:
    """One device-policy implementation for resolution and hardware-only previews."""
    choice = config.resources.device
    if choice == "auto":
        return sorted(hardware.devices, key=lambda d: d.id) or [None]
    if choice == "cpu":
        return [None]
    devices = [d for d in hardware.devices if d.id == choice]
    if not devices:
        raise ResolutionError(f"Unknown device: {choice}", code="UNKNOWN_DEVICE")
    return devices


def _budget(config: OrchestratorConfig, hardware: HardwareSnapshot,
            device: GPUDevice | None) -> ResourceBudget:
    resources = config.resources
    used = device.game_vram_used_gib if device is not None else 0.0
    reserve = max(0.0, resources.game_vram_reserve_gib - (used or 0.0)) if device else 0.0
    margin = device.total_vram_gib * resources.vram_safety_margin_fraction if device else 0.0
    free = device.free_vram_gib if device else 0.0
    return ResourceBudget(
        device.id if device else "cpu", device.total_vram_gib if device else 0.0,
        free, reserve, margin, max(0.0, free - reserve - margin),
        hardware.available_ram_gib, resources.game_ram_reserve_gib,
        max(0.0, hardware.available_ram_gib - resources.game_ram_reserve_gib),
    )


def _cost(pipelines: tuple[PipelineDescriptor, ...]) -> tuple[float, float]:
    """Conservative peak sum, deduping ONLY explicitly shared memory allocations."""
    vram = sum(float(p.peak_vram_gib) for p in pipelines)  # type: ignore[arg-type]
    ram = sum(float(p.peak_ram_gib) for p in pipelines)  # type: ignore[arg-type]
    seen: set[str] = set()
    for pipeline in pipelines:
        for shared in pipeline.shared_resources:
            if shared.asset_id in seen:
                vram -= shared.vram_gib
                ram -= shared.ram_gib
            seen.add(shared.asset_id)
    return max(0.0, vram), max(0.0, ram)


#: VRAM a placement split leaves unused below its budget. The budget is measured once
#: (free VRAM minus game reserve and margin) while the live budget drifts by MiBs (the
#: game, drivers, idle CUDA contexts): a split filling it exactly could never load again
#: after an eviction (exp. 0120: 15.242 GiB needed, 15.235-15.239 GiB free for an hour).
PLACEMENT_HEADROOM_GIB = 0.5


def _placed(pipeline: PipelineDescriptor, vram_gib: float) -> PipelineDescriptor:
    """Re-cost a placement-aware pipeline for the VRAM it may use on this device.

    The allotted VRAM (``PLACEMENT_HEADROOM_GIB`` below ``vram_gib``) travels as
    ``vram_budget_gib`` so the host derives the same split at load
    (``TextPlacement.plan`` is the single source of the split).
    """
    if pipeline.placement is None:
        return pipeline
    # Floor to micro-GiB steps: never round a budget up past the device.
    allotted = math.floor(max(0.0, vram_gib - PLACEMENT_HEADROOM_GIB) * 1e6) / 1e6
    plan = pipeline.placement.plan(allotted)
    return replace(
        pipeline, peak_vram_gib=plan.vram_gib, resident_vram_gib=plan.vram_gib,
        peak_ram_gib=plan.ram_gib, resident_ram_gib=plan.ram_gib,
        adapter_options={**pipeline.adapter_options, "vram_budget_gib": allotted},
        workload_limits={**pipeline.workload_limits, "placement": plan.summary()},
    )


def _place(selected: tuple[PipelineDescriptor, ...], residency: str,
           budget: ResourceBudget) -> tuple[PipelineDescriptor, ...]:
    """Split placement-aware pipelines against the VRAM the portfolio leaves them.

    Staged: each capability is costed alone, so it may use the whole AI budget except what
    ``ALWAYS_LOADED`` roles hold (it gives VRAM back while others need it). Resident:
    everything coexists, so the split gets what fixed-cost selections leave, in canonical
    role order.
    Deterministic: a pure function of the selection, residency and budget.
    """
    if all(p.placement is None for p in selected):
        return selected
    if residency == "staged":
        held = _cost(tuple(p for p in selected if p.capability in ALWAYS_LOADED))[0]
        return tuple(_placed(p, max(0.0, budget.ai_vram_gib - held)) for p in selected)
    remaining = budget.ai_vram_gib - _cost(tuple(p for p in selected if p.placement is None))[0]
    placed = []
    for pipeline in selected:
        if pipeline.placement is not None:
            pipeline = _placed(pipeline, remaining)
            remaining -= float(pipeline.peak_vram_gib)  # type: ignore[arg-type]
        placed.append(pipeline)
    return tuple(placed)


def _fits(cost: tuple[float, float], budget: ResourceBudget) -> bool:
    return cost[0] <= budget.ai_vram_gib and cost[1] <= budget.ai_ram_gib


def _ever_fits(pipeline: PipelineDescriptor, config: OrchestratorConfig,
               hardware: HardwareSnapshot, device: GPUDevice | None) -> bool:
    """Could this PC run the pipeline alone, with every other program closed?"""
    if "cpu" not in pipeline.devices and (device is None
                                          or device.backend not in pipeline.devices):
        return False
    resources = config.resources
    vram = 0.0 if device is None else device.total_vram_gib * (
        1 - resources.vram_safety_margin_fraction) - resources.game_vram_reserve_gib
    peak_vram, peak_ram = _cost((_placed(pipeline, max(0.0, vram)),))
    return peak_vram <= max(0.0, vram) and (
        hardware.total_ram_gib is None
        or peak_ram <= hardware.total_ram_gib - resources.game_ram_reserve_gib)


def _accounting(selected: tuple[PipelineDescriptor, ...], residency: str,
                score: float) -> PortfolioAccounting:
    resident = _cost(selected)
    on_demand = {p.capability: _cost((p,)) for p in selected} if residency == "staged" else {}
    # Every staged role runs beside the ones that are always loaded.
    always = tuple(p for p in selected if p.capability in ALWAYS_LOADED)
    costs = ([_cost((p, *always)) for p in selected if p not in always] or [_cost(always)]
             if residency == "staged" else [resident])
    counts: dict[str, int] = {}
    for pipeline in selected:
        for shared in pipeline.shared_resources:
            counts[shared.asset_id] = counts.get(shared.asset_id, 0) + 1
    return PortfolioAccounting(
        sum(float(p.peak_vram_gib) for p in selected),  # type: ignore[arg-type]
        sum(float(p.peak_ram_gib) for p in selected),  # type: ignore[arg-type]
        *resident, max((c[0] for c in costs), default=0.0),
        max((c[1] for c in costs), default=0.0),
        MappingProxyType(on_demand),
        tuple(sorted(k for k, count in counts.items() if count > 1)), score,
    )


def resolve_configuration(config: OrchestratorConfig, hardware: HardwareSnapshot | ProbeReport,
                          pipelines: PipelineCatalog) -> ResolvedConfiguration:
    """Maximize mean normalized unique-quality rank, with pins fixed.

    Normalize each role's eligible catalog qualities to unique ordinal ranks in
    [0, 1] (a single quality gets 1). Hardware filtering does not renormalize.
    Equal score: lower scheduled VRAM, then RAM, then resident VRAM/RAM, stable
    pipeline IDs in canonical capability order, then device ID. A role that no permitted
    device of this PC could ever run is left out: in a multiplayer game another PC does that
    work. Disk is not a selection input. Search is bounded and fails explicitly, never approximately.
    """
    if not isinstance(config, OrchestratorConfig) or not isinstance(pipelines, PipelineCatalog):
        raise ConfigurationError("Expected validated configuration and pipeline catalog")
    if not isinstance(hardware, HardwareSnapshot):
        hardware = hardware_from_report(hardware)
    roles = []
    candidates: dict[str, tuple[PipelineDescriptor, ...]] = {}
    ranks: dict[str, float] = {}
    excluded: dict[str, tuple[str, ...]] = {}
    reasons: dict[str, tuple[str, ...]] = {}
    for role in CAPABILITIES:
        choice = config.pipelines.get(role, "auto")
        if not pipelines.capabilities[role]:
            if role in config.pipelines:
                raise ResolutionError(f"Capability {role} is unsupported",
                                      code="UNSUPPORTED_CAPABILITY")
            reasons[role] = ("Unsupported; absent entry does not enable this capability",)
            continue
        eligible = []
        for pipeline in pipelines.candidates(role):
            if pipeline.eligible:
                eligible.append(pipeline)
            else:
                excluded[pipeline.id] = pipeline.eligibility_reasons
        qualities = sorted({p.quality for p in eligible})
        for pipeline in eligible:
            ranks[pipeline.id] = (qualities.index(pipeline.quality) / (len(qualities) - 1)
                                  if len(qualities) > 1 else 1.0)
        if choice != "auto":
            try:
                pin = pipelines.get(choice)
            except KeyError as exc:
                raise ResolutionError(f"Unknown pipeline ID: {choice}",
                                      code="UNKNOWN_PIPELINE") from exc
            if pin.capability != role:
                raise ResolutionError(f"{choice} belongs to {pin.capability}, not {role}",
                                      code="WRONG_CAPABILITY")
            if not pin.eligible:
                raise ResolutionError(f"Ineligible pin: {choice}", code="INELIGIBLE_PIPELINE",
                                      reasons={choice: list(pin.eligibility_reasons)})
            eligible = [pin]
        if not eligible:
            raise ResolutionError(f"No eligible pipeline for {role}", code="NO_ELIGIBLE_PIPELINE",
                                  reasons={k: list(v) for k, v in excluded.items()})
        candidates[role] = tuple(sorted(eligible, key=lambda p: (-ranks[p.id], p.id)))
        roles.append(role)

    devices = _device_candidates(config, hardware)
    possible = {role: tuple(p for p in candidates[role] if any(
        _ever_fits(p, config, hardware, device) for device in devices)) for role in roles}
    if any(possible.values()):  # Otherwise the search below reports what is missing.
        for role in [role for role in roles if not possible[role]]:
            roles.remove(role)
            for pipeline in candidates.pop(role):
                excluded[pipeline.id] = ("This PC can never run it: too little memory, or no "
                                         "suitable graphics card",)
            reasons[role] = ("Not possible on this PC",)
    policies = (config.resources.residency,)
    evaluations = 0
    failures: dict[str, Any] = {}
    over_budget_winner: tuple[Any, ...] | None = None
    over_budget_result: tuple[tuple[PipelineDescriptor, ...], ResourceBudget,
                              PortfolioAccounting, str] | None = None
    for residency in policies:
        best: tuple[Any, ...] | None = None
        winner = None
        for device in devices:
            budget = _budget(config, hardware, device)
            fitting = []
            for role in roles:
                choices = []
                for pipeline in candidates[role]:
                    support = "cpu" in pipeline.devices or (
                        device is not None and device.backend in pipeline.devices
                    )
                    if support:
                        choices.append(pipeline)
                        alone = _cost((_placed(pipeline, budget.ai_vram_gib),))
                        if not _fits(alone, budget):
                            vram_peak, ram_peak = alone
                            limits = []
                            if vram_peak > budget.ai_vram_gib:
                                limits.append(
                                    f"VRAM peak {vram_peak:.2f} GiB exceeds AI budget "
                                    f"{budget.ai_vram_gib:.2f} GiB"
                                )
                            if ram_peak > budget.ai_ram_gib:
                                limits.append(
                                    f"RAM peak {ram_peak:.2f} GiB exceeds AI budget "
                                    f"{budget.ai_ram_gib:.2f} GiB"
                                )
                            failures[f"{budget.device_id}/{pipeline.id}"] = "; ".join(limits)
                    else:
                        failures[f"{budget.device_id}/{pipeline.id}"] = (
                            f"Device {budget.device_id} is unsupported"
                        )
                fitting.append(choices)
            if any(not group for group in fitting):
                continue

            def search(index: int, selected: tuple[PipelineDescriptor, ...], score: float) -> None:
                nonlocal evaluations, best, winner
                evaluations += 1
                if evaluations > 1_000_000:
                    raise ResolutionError("Curated catalog search exceeds 1000000 states",
                                          code="SEARCH_LIMIT_EXCEEDED")
                # Quality upper bound; equal-quality branches must still visit tie-breaks.
                upper = score + sum(max(ranks[p.id] for p in group) for group in fitting[index:])
                if (best is not None and best[0] == 0 and roles
                    and upper / len(roles) < -best[1]):
                    return
                if index < len(roles):
                    for pipeline in fitting[index]:
                        search(index + 1, selected + (pipeline,), score + ranks[pipeline.id])
                    return
                quality = score / len(roles) if roles else 0.0
                selected = _place(selected, residency, budget)
                accounting = _accounting(selected, residency, quality)
                fits = _fits((accounting.scheduled_peak_vram_gib,
                          accounting.scheduled_peak_ram_gib), budget)
                excess = (
                    max(0.0, accounting.scheduled_peak_vram_gib - budget.ai_vram_gib)
                    / max(budget.ai_vram_gib, 1.0)
                    + max(0.0, accounting.scheduled_peak_ram_gib - budget.ai_ram_gib)
                    / max(budget.ai_ram_gib, 1.0)
                )
                key = ((0, -quality, accounting.scheduled_peak_vram_gib,
                    accounting.scheduled_peak_ram_gib) if fits else
                       (1, excess, -quality, accounting.scheduled_peak_vram_gib,
                    accounting.scheduled_peak_ram_gib))
                key += (accounting.resident_peak_vram_gib,
                    accounting.resident_peak_ram_gib, tuple(p.id for p in selected),
                    budget.device_id)
                if best is None or key < best:
                    best = key
                    winner = (selected, budget, accounting)

            search(0, (), 0.0)
        if winner is not None:
            selected, budget, accounting = winner
            fits = _fits((accounting.scheduled_peak_vram_gib,
                          accounting.scheduled_peak_ram_gib), budget)
            if not fits:
                excess = (
                    max(0.0, accounting.scheduled_peak_vram_gib - budget.ai_vram_gib)
                    / max(budget.ai_vram_gib, 1.0)
                    + max(0.0, accounting.scheduled_peak_ram_gib - budget.ai_ram_gib)
                    / max(budget.ai_ram_gib, 1.0)
                )
                fallback_key = (excess, -accounting.normalized_quality,
                                accounting.scheduled_peak_vram_gib,
                                accounting.scheduled_peak_ram_gib,
                                tuple(p.id for p in selected), budget.device_id)
                if over_budget_winner is None or fallback_key < over_budget_winner:
                    over_budget_winner = fallback_key
                    over_budget_result = (selected, budget, accounting, residency)
                continue
            selected_ids = {p.id for p in selected}
            for role in roles:
                for alternative in pipelines.candidates(role):
                    if alternative.id not in selected_ids and alternative.id not in excluded:
                        excluded[alternative.id] = (
                            "Not selected under pins, device budgets, residency policy and "
                            "joint quality/resource/ID tie-breaks",
                        )
            for pipeline in selected:
                choice = config.pipelines.get(pipeline.capability, "auto")
                reasons[pipeline.capability] = (
                    "Exact pin retained" if choice != "auto" else "Joint normalized-quality optimum",
                    f"Selected {pipeline.id} under {residency} accounting",
                )
            warnings = []
            if residency == "staged":
                warnings.append(
                    "Staged residency: independent on-demand peaks, not coexistence guarantees; "
                    "inactive models may be unloaded under memory pressure"
                )
            if any(d.game_vram_used_gib is None for d in hardware.devices
                   if d.id == budget.device_id):
                warnings.append("No reliable game attribution; full game reserve conservatively subtracted")
            warnings.append("Startup estimates are not reservations; runtime admission must recheck memory")
            for pipeline in selected:
                warnings.extend(
                    f"{pipeline.id}: {reason}" for reason in dict.fromkeys(
                        (*pipeline.audit_warnings, *pipeline.audit_reasons)
                    )
                )
            if any(p.resident_vram_gib is None for p in selected):
                warnings.append(
                    "Unknown resident VRAM: runtime admission must conservatively reserve full peaks"
                )
            if any(p.resident_ram_gib is None for p in selected):
                warnings.append(
                    "Unknown resident RAM: runtime admission reserves full RAM peaks even when loaded"
                )
            return ResolvedConfiguration(
                config, hardware, pipelines.revision, {p.capability: p for p in selected},
                residency, budget, accounting, reasons, tuple(warnings),
                {**excluded, **{k: (v,) for k, v in failures.items()}},
            )
    if over_budget_result is not None:
        selected, budget, accounting, residency = over_budget_result
        selected_ids = {p.id for p in selected}
        for role in roles:
            for alternative in pipelines.candidates(role):
                if alternative.id not in selected_ids and alternative.id not in excluded:
                    excluded[alternative.id] = (
                        "Not selected under pins, device budgets and resource-overrun fallback",
                    )
        for pipeline in selected:
            choice = config.pipelines.get(pipeline.capability, "auto")
            reasons[pipeline.capability] = (
                "Exact pin retained" if choice != "auto" else
                "Best available selection; no complete portfolio fits the resource budget",
                f"Selected {pipeline.id} under {residency} accounting",
            )
        warnings = [
            "No complete portfolio fits the configured resource budget; selected the portfolio "
            "with the smallest normalized VRAM/RAM overrun. Runtime admission may still reject it.",
            "Startup estimates are not reservations; runtime admission must recheck memory",
        ]
        if residency == "staged":
            warnings.append(
                "Staged residency: independent on-demand peaks, not coexistence guarantees; "
                "inactive models may be unloaded under memory pressure"
            )
        return ResolvedConfiguration(
            config, hardware, pipelines.revision, {p.capability: p for p in selected},
            residency, budget, accounting, reasons, tuple(warnings),
            {**excluded, **{k: (v,) for k, v in failures.items()}},
        )
    raise ResolutionError(
        "No complete portfolio fits the permitted residency/device budgets",
        code="INSUFFICIENT_RESOURCES", reasons={
            "candidates": failures,
            "budgets": [_budget(config, hardware, d).to_dict() for d in devices],
            "policy": config.resources.residency,
        },
    )