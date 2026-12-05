"""Feed measured placement numbers into the orchestrator's pure planner (read-only use).

Run from C:/projects/EchoCradle/orchestrator so the package imports:
    ../.venv/Scripts/python.exe ../experiments/llm-runtimes/0115-qwen4-35b-a3b-placement/src/plan.py
"""
from __future__ import annotations

import json
import sys

from orchestrator.placement import TextPlacement

# Routed-expert GiB per layer from the GGUF tensor table, rounded UP to 4 decimals.
EXPERTS = [0.4532] * 16 + [0.4864] * 8 + [0.5489] * 16
PLACEMENT = {
    "gpu_base_vram_gib": float(sys.argv[1]) if len(sys.argv) > 1 else 3.3,
    "moe_layers": 40,
    "expert_gib_per_layer": EXPERTS,
    "host_ram_gib": float(sys.argv[2]) if len(sys.argv) > 2 else 2.5,
    "host_tensors": [{"pattern": "per_layer_token_embd", "size_gib": 10.73, "ram_gib": 1.5}],
    "kv_gib_per_1k_tokens": 0.027,
}
p = TextPlacement.from_dict(PLACEMENT)
print("full_vram_gib", round(p.full_vram_gib, 3))
for budget in (15.38, 12.0, 18.0, 20.5):
    for extra in (0, 16384, 49152, 114688):
        plan = p.plan(budget, extra)
        print(f"budget={budget:5.2f} ctx=+{extra:6d} N={plan.cpu_moe_layers:2d} "
              f"vram={plan.vram_gib:6.2f} ram={plan.ram_gib:6.2f} fits={plan.fits_vram}")
print(json.dumps(p.to_dict()))
