"""Step 1: build the temporary Qwen4 config and resolve it on the live hardware.

Writes results/orchestrator.qwen4.json (copy of the committed OrchestratorGame.json
with only ``agentic`` replaced, unless --pin role=pipeline overrides more) and
results/resolve[-<tag>].json with selections, budget, accounting, placement and
warnings. No store, host, download or inference is touched.
Run from orchestrator/: ../.venv/Scripts/python.exe <this file> [--pin image_to_3d=...]
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path

from orchestrator.configuration import ConfigurationFacade

HERE = Path(__file__).resolve().parents[1]
ROOT = HERE.parents[2]
RESULTS = HERE / "results"
SOURCE = ROOT / "Unity/Assets/Data/OrchestratorGame.json"
AGENTIC = "qwen4-35b-a3b-ud-q4kxl:cuda"


def build_config(pins: dict[str, str]) -> dict:
    config = json.loads(SOURCE.read_text(encoding="utf-8"))
    config["pipelines"]["agentic"] = AGENTIC
    config["pipelines"].update(pins)
    return config


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--pin", action="append", default=[], help="role=pipeline-id")
    parser.add_argument("--tag", default="")
    parser.add_argument("--write-config", action="store_true",
                        help="also write results/orchestrator.qwen4.json (service input)")
    args = parser.parse_args()
    pins = dict(item.split("=", 1) for item in args.pin)
    config = build_config(pins)
    RESULTS.mkdir(exist_ok=True)
    if args.write_config:
        (RESULTS / "orchestrator.qwen4.json").write_text(json.dumps(config, indent=4) + "\n",
                                                         encoding="utf-8")
    facade = ConfigurationFacade()
    hardware = facade.probe_configuration_hardware()
    preview = facade.preview_configuration(config, hardware)
    out: dict = {"config": config, "hardware": hardware.to_dict(), "feasible": preview.feasible}
    if preview.resolved is None:
        out["errors"] = [dict(e) for e in preview.errors]
        out["hardware_view"] = facade.describe_hardware(hardware, config)
    else:
        resolved = preview.resolved.to_dict()
        out["resolved"] = resolved
        print("budget", json.dumps(resolved["budget"], indent=1))
        print("accounting", json.dumps(resolved["accounting"], indent=1))
        for role, sel in resolved["selections"].items():
            print(f"{role:12s} {sel['id']:32s} peakV={sel['peak_vram_gib']} "
                  f"resV={sel['resident_vram_gib']} peakR={sel['peak_ram_gib']} "
                  f"resR={sel['resident_ram_gib']} opts={sel['adapter_options']} "
                  f"limits={sel['workload_limits']}")
        for role, reasons in resolved["reasons"].items():
            print("reason", role, reasons)
        for warning in resolved["warnings"]:
            print("warn", warning)
        for cid, why in resolved["excluded_candidates"].items():
            if "visual" in cid or any(k in cid for k in ("trellis", "triposg", "triposr",
                                                          "dreamshaper", "unirig", "qwen4")):
                print("excluded", cid, why)
    if preview.resolved is None:
        print(json.dumps(out["errors"], indent=1))
    name = f"resolve{'-' + args.tag if args.tag else ''}.json"
    (RESULTS / name).write_text(json.dumps(out, indent=1, default=str), encoding="utf-8")
    print("wrote", RESULTS / name)


if __name__ == "__main__":
    main()
