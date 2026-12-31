"""What a split Mixture-of-Experts text model costs in VRAM and system RAM.

Strata keeps ALL routed experts in RAM; attention, shared experts, router, KV cache and
buffers live on the GPU, and the VRAM above that base caches the experts used most. Rows of
the per-layer n-gram table are read from disk on demand.

``TextPlacement`` is catalog data; ``TextPlacement.plan`` is the ONE pure function that
turns a VRAM budget into the expert cache and the resulting costs. Resolution uses it to
cost the pipeline and TextHost uses it again at load with the same resolved budget, so the
costs admitted and the cache launched agree. A PC whose RAM cannot hold the experts fails
the resolver's RAM check.
"""

from __future__ import annotations

from dataclasses import dataclass, fields
from typing import Any

from .config import ConfigurationError, finite_nonnegative

#: The smallest expert cache; Strata never shrinks below it.
MIN_EXPERT_CACHE_GIB = 1.0


@dataclass(frozen=True)
class PlacementPlan:
    """One concrete split: every expert in RAM, ``expert_cache_gib`` of them also in VRAM."""

    vram_gib: float
    ram_gib: float
    expert_cache_gib: float
    #: False when the budget does not even hold the base and the smallest cache.
    fits_vram: bool

    def summary(self) -> str:
        return f"experts in RAM, {self.expert_cache_gib:.1f} GiB of them cached in VRAM"


@dataclass(frozen=True)
class TextPlacement:
    """A text model's costs in GiB (catalog ``placement`` object).

    ``gpu_base_vram_gib`` is the VRAM without any cached expert: dense weights, KV cache for
    the catalog default context (with several ``TEXT_SLOTS`` one more per slot), prompt buffers
    and CUDA context. ``expert_gib`` is the size of all ``experts`` routed experts together.
    ``host_ram_gib`` is the RAM besides them.
    ``kv_gib_per_1k_tokens`` is the extra GPU KV cache per 1024 tokens of window above the
    default: a larger window keeps the VRAM budget and shrinks the expert cache.
    """

    gpu_base_vram_gib: float
    expert_gib: float
    experts: int
    host_ram_gib: float
    kv_gib_per_1k_tokens: float = 0.0

    def __post_init__(self) -> None:
        for name in ("gpu_base_vram_gib", "expert_gib", "host_ram_gib", "kv_gib_per_1k_tokens"):
            object.__setattr__(self, name, finite_nonnegative(getattr(self, name), name))
        if type(self.experts) is not int or self.experts < 1:
            raise ConfigurationError("experts must be a positive integer")

    @property
    def full_vram_gib(self) -> float:
        """VRAM with every expert cached."""
        return self.gpu_base_vram_gib + self.expert_gib

    def plan(self, vram_budget_gib: float, extra_context_tokens: int = 0) -> PlacementPlan:
        """The largest expert cache the budget allows (never more than all experts).

        ``extra_context_tokens`` is the window above the catalog default context; its KV
        cache comes out of the same budget.
        """
        budget = finite_nonnegative(vram_budget_gib, "vram_budget_gib")
        if type(extra_context_tokens) is not int or extra_context_tokens < 0:
            raise ConfigurationError("extra_context_tokens must be a non-negative integer")
        base = self.gpu_base_vram_gib + self.kv_gib_per_1k_tokens * extra_context_tokens / 1024
        smallest = min(MIN_EXPERT_CACHE_GIB, self.expert_gib)
        cache = min(max(smallest, budget - base), self.expert_gib)
        return PlacementPlan(base + cache, self.host_ram_gib + self.expert_gib, cache,
                             base + smallest <= budget)

    def cached_experts(self, plan: PlacementPlan) -> int:
        """How many experts fit the plan's cache."""
        if not self.expert_gib:
            return 0
        return int(plan.expert_cache_gib / self.expert_gib * self.experts)

    def to_dict(self) -> dict[str, Any]:
        return {field.name: getattr(self, field.name) for field in fields(self)}

    @classmethod
    def from_dict(cls, data: Any) -> TextPlacement:
        allowed = {field.name for field in fields(cls)}
        if not isinstance(data, dict) or set(data) - allowed:
            raise ConfigurationError(f"placement must be an object with keys {sorted(allowed)}")
        missing = allowed - {"kv_gib_per_1k_tokens"} - set(data)
        if missing:
            raise ConfigurationError(f"placement is missing {', '.join(sorted(missing))}")
        return cls(**data)
