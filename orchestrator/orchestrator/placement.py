"""Text-model placement across VRAM and system RAM (llama.cpp MoE offload).

A text model that does not fit the AI VRAM budget can still run when its routed
Mixture-of-Experts weights are split: attention, shared experts, router, KV
cache and compute buffers stay on the GPU, while the routed experts of the
FIRST ``N`` layers live in system RAM (llama.cpp ``--n-cpu-moe N``). Large,
row-looked-up tables (e.g. a per-layer n-gram embedding) never go to the GPU
(``-ot <pattern>=CPU``) and are memory-mapped from disk.

``TextPlacement`` is catalog data; ``TextPlacement.plan`` is the ONE pure
function that turns a VRAM budget into ``N`` and the resulting VRAM/RAM costs.
Resolution uses it to cost the pipeline and TextHost uses it again at load with
the same resolved budget, so the costs admitted and the flags launched agree.
Bigger budgets simply keep more expert layers on the GPU (``N`` = 0 is full GPU).

RAM accounting: CPU-resident expert bytes are charged in full (every token
routes through 8 of the experts of each layer, so over a session all pages are
touched). Memory-mapped host-only tables are charged only their declared
working set (``ram_gib``): llama.cpp reads their rows on demand (``--lazy-mode``)
and the OS keeps them in reclaimable page cache, so charging the full file would
reject machines that run the model fine. That working set is an estimate until
measured.
"""

from __future__ import annotations

import re
from dataclasses import dataclass
from typing import Any

#: Slots the catalog's ``gpu_base_vram_gib`` was measured with (llama-server ``-np``).
BASE_SLOTS = 2

from .config import ConfigurationError, finite_nonnegative

#: llama.cpp ``-ot`` takes ``<regex>=<buffer>`` pairs separated by commas.
_PATTERN = re.compile(r"[A-Za-z0-9_.\\|()\[\]^$*+?{}-]+")


@dataclass(frozen=True)
class HostTensor:
    """Tensors that always stay in system RAM, matched by a llama.cpp name regex."""

    pattern: str
    #: Bytes of the matched tensors in the GGUF, GiB (diagnostics; not charged).
    size_gib: float
    #: RAM charged for them: page-cache working set of the memory-mapped rows.
    ram_gib: float

    def __post_init__(self) -> None:
        if not isinstance(self.pattern, str) or not _PATTERN.fullmatch(self.pattern):
            raise ConfigurationError("Host tensor pattern must be a llama.cpp tensor regex "
                                     "without commas, '=' or whitespace")
        for name in ("size_gib", "ram_gib"):
            object.__setattr__(self, name, finite_nonnegative(getattr(self, name), name))
        if self.ram_gib > self.size_gib:
            raise ConfigurationError("Host tensor RAM charge exceeds its size")

    def to_dict(self) -> dict[str, Any]:
        return {"pattern": self.pattern, "size_gib": self.size_gib, "ram_gib": self.ram_gib}


@dataclass(frozen=True)
class PlacementPlan:
    """One concrete split: routed experts of the first ``cpu_moe_layers`` on the CPU."""

    cpu_moe_layers: int
    moe_layers: int
    vram_gib: float
    ram_gib: float
    #: False when even every expert on the CPU exceeds the VRAM budget.
    fits_vram: bool
    host_patterns: tuple[str, ...] = ()

    @property
    def full_gpu(self) -> bool:
        """Every weight on the GPU; nothing needs the memory-mapped file afterwards."""
        return self.cpu_moe_layers == 0 and not self.host_patterns

    def summary(self) -> str:
        if self.cpu_moe_layers == 0:
            return "experts on GPU" + (" (host-only tensors in RAM)" if self.host_patterns else "")
        return f"hybrid: {self.cpu_moe_layers}/{self.moe_layers} MoE layers' experts in RAM"

    def server_args(self) -> list[str]:
        """llama-server flags for this split (verified against llama.cpp b11471 and b13007).

        ``--fit off``: the split is computed here from the resolved budget, which
        admission has already reserved; llama.cpp's own fitting would re-derive it
        from momentary free memory (and may shrink the context). ``--load-mode
        none`` only when everything is on the GPU. A split keeps the default mmap:
        reloads take 12-44 s instead of 2-3 min (staged residency reloads after
        visual jobs), at ~40% slower prompt processing; TextHost trims the
        server's working set after load so copied-to-VRAM pages stop holding RAM
        (exp. 0115). The host table stays lazily read either way.
        """
        args = ["--fit", "off"]
        if self.cpu_moe_layers:
            args += ["--n-cpu-moe", str(self.cpu_moe_layers)]
        if self.host_patterns:
            args += ["--override-tensor",
                     ",".join(f"{pattern}=CPU" for pattern in self.host_patterns)]
        if self.full_gpu:
            args += ["--load-mode", "none"]
        return args


@dataclass(frozen=True)
class TextPlacement:
    """A text model's VRAM/RAM split profile (catalog ``placement`` object).

    Costs are GiB. ``gpu_base_vram_gib`` is the VRAM with EVERY routed expert in
    RAM: non-expert weights (attention, shared experts, router, norms, output),
    KV cache for the catalog default context, compute buffers and CUDA context.
    ``expert_gib_per_layer`` is the routed-expert bytes (``ffn_*_exps``) per MoE
    layer: one number for uniform layers, or ``moe_layers`` numbers in layer
    order, since ``--n-cpu-moe`` moves layers from layer 0 upwards.
    ``host_ram_gib`` is the process RAM independent of the split (CPU compute
    buffers, input token embedding, runtime). ``kv_gib_per_1k_tokens`` is the
    extra GPU KV cache per 1024 tokens of n_ctx above the default context: a
    per-call larger window keeps the same VRAM budget and moves more experts to
    RAM instead. ``vision_vram_gib`` is the GPU vision projector (llama.cpp
    ``--mmproj``, offloaded): its weights plus the compute buffer of the largest
    image the server accepts (``--image-max-tokens``). It is part of the GPU base
    whenever it is non-zero, which the catalog allows exactly for models with an
    ``mmproj`` download: TextHost always loads their projector.
    ``slot_state_vram_gib`` is the GPU state every llama-server slot holds besides
    the shared KV pool (a hybrid model's recurrent state; 0 for plain transformers);
    ``slots`` is the configured slot count (``resources.text_slots``), and each slot
    above :data:`BASE_SLOTS` adds its state to the GPU base.
    """

    gpu_base_vram_gib: float
    moe_layers: int
    expert_gib_per_layer: tuple[float, ...]
    host_ram_gib: float
    host_tensors: tuple[HostTensor, ...] = ()
    kv_gib_per_1k_tokens: float = 0.0
    vision_vram_gib: float = 0.0
    slot_state_vram_gib: float = 0.0
    slots: int = BASE_SLOTS

    def __post_init__(self) -> None:
        object.__setattr__(self, "gpu_base_vram_gib",
                           finite_nonnegative(self.gpu_base_vram_gib, "gpu_base_vram_gib"))
        object.__setattr__(self, "vision_vram_gib",
                           finite_nonnegative(self.vision_vram_gib, "vision_vram_gib"))
        object.__setattr__(self, "slot_state_vram_gib", finite_nonnegative(
            self.slot_state_vram_gib, "slot_state_vram_gib"))
        if type(self.slots) is not int or self.slots < 1:
            raise ConfigurationError("slots must be a positive integer")
        object.__setattr__(self, "host_ram_gib",
                           finite_nonnegative(self.host_ram_gib, "host_ram_gib"))
        object.__setattr__(self, "kv_gib_per_1k_tokens",
                           finite_nonnegative(self.kv_gib_per_1k_tokens, "kv_gib_per_1k_tokens"))
        if type(self.moe_layers) is not int or self.moe_layers < 1:
            raise ConfigurationError("moe_layers must be a positive integer")
        experts = self.expert_gib_per_layer
        if type(experts) in (int, float):
            experts = (experts,) * self.moe_layers
        if not isinstance(experts, (tuple, list)) or len(experts) != self.moe_layers:
            raise ConfigurationError("expert_gib_per_layer needs one value or one per MoE layer")
        object.__setattr__(self, "expert_gib_per_layer", tuple(
            finite_nonnegative(value, "expert_gib_per_layer") for value in experts))
        tensors = self.host_tensors
        if not isinstance(tensors, (tuple, list)) or any(
                not isinstance(t, HostTensor) for t in tensors):
            raise ConfigurationError("host_tensors must contain HostTensor entries")
        if len({t.pattern for t in tensors}) != len(tensors):
            raise ConfigurationError("Duplicate host tensor pattern")
        object.__setattr__(self, "host_tensors", tuple(tensors))
        # suffix[n] = expert VRAM when the first n layers' experts are in RAM.
        suffix = [0.0] * (self.moe_layers + 1)
        for layer in range(self.moe_layers - 1, -1, -1):
            suffix[layer] = suffix[layer + 1] + self.expert_gib_per_layer[layer]
        object.__setattr__(self, "_suffix", tuple(suffix))

    @property
    def _base_vram_gib(self) -> float:
        """GPU base with the projector and the state of the configured slots."""
        return (self.gpu_base_vram_gib + self.vision_vram_gib
                + self.slot_state_vram_gib * (self.slots - BASE_SLOTS))

    @property
    def full_vram_gib(self) -> float:
        return self._base_vram_gib + self._suffix[0]  # type: ignore[attr-defined]

    def plan(self, vram_budget_gib: float, extra_context_tokens: int = 0) -> PlacementPlan:
        """Fewest expert layers in RAM such that the GPU part fits the budget.

        ``extra_context_tokens`` is n_ctx above the catalog default context; its
        KV cache is GPU-resident and comes out of the same budget. Deterministic
        and monotone: a larger budget never moves more to the CPU.
        """
        budget = finite_nonnegative(vram_budget_gib, "vram_budget_gib")
        if type(extra_context_tokens) is not int or extra_context_tokens < 0:
            raise ConfigurationError("extra_context_tokens must be a non-negative integer")
        base = self._base_vram_gib + self.kv_gib_per_1k_tokens * extra_context_tokens / 1024
        suffix: tuple[float, ...] = self._suffix  # type: ignore[attr-defined]
        layers = next((n for n in range(self.moe_layers + 1)
                       if base + suffix[n] <= budget), self.moe_layers)
        vram = base + suffix[layers]
        ram = (self.host_ram_gib + sum(t.ram_gib for t in self.host_tensors)
               + (suffix[0] - suffix[layers]))
        return PlacementPlan(layers, self.moe_layers, vram, ram, vram <= budget,
                             tuple(t.pattern for t in self.host_tensors))

    def to_dict(self) -> dict[str, Any]:
        experts = self.expert_gib_per_layer
        return {
            "gpu_base_vram_gib": self.gpu_base_vram_gib, "moe_layers": self.moe_layers,
            "expert_gib_per_layer": (experts[0] if len(set(experts)) == 1 else list(experts)),
            "host_ram_gib": self.host_ram_gib,
            "host_tensors": [t.to_dict() for t in self.host_tensors],
            "kv_gib_per_1k_tokens": self.kv_gib_per_1k_tokens,
            **({"vision_vram_gib": self.vision_vram_gib} if self.vision_vram_gib else {}),
            **({"slot_state_vram_gib": self.slot_state_vram_gib}
               if self.slot_state_vram_gib else {}),
            **({"slots": self.slots} if self.slots != BASE_SLOTS else {}),
        }

    @classmethod
    def from_dict(cls, data: Any) -> TextPlacement:
        allowed = {"gpu_base_vram_gib", "moe_layers", "expert_gib_per_layer", "host_ram_gib",
                   "host_tensors", "kv_gib_per_1k_tokens", "vision_vram_gib",
                   "slot_state_vram_gib", "slots"}
        if not isinstance(data, dict) or set(data) - allowed:
            raise ConfigurationError(f"placement must be an object with keys {sorted(allowed)}")
        tensors = data.get("host_tensors", [])
        if not isinstance(tensors, list) or any(
                not isinstance(t, dict) or set(t) != {"pattern", "size_gib", "ram_gib"}
                for t in tensors):
            raise ConfigurationError("host_tensors entries need pattern, size_gib and ram_gib")
        try:
            return cls(
                gpu_base_vram_gib=data["gpu_base_vram_gib"], moe_layers=data["moe_layers"],
                expert_gib_per_layer=data["expert_gib_per_layer"],
                host_ram_gib=data["host_ram_gib"],
                host_tensors=tuple(HostTensor(**t) for t in tensors),
                kv_gib_per_1k_tokens=data.get("kv_gib_per_1k_tokens", 0.0),
                vision_vram_gib=data.get("vision_vram_gib", 0.0),
                slot_state_vram_gib=data.get("slot_state_vram_gib", 0.0),
                slots=data.get("slots", BASE_SLOTS),
            )
        except KeyError as exc:
            raise ConfigurationError(f"placement is missing {exc.args[0]}") from exc
