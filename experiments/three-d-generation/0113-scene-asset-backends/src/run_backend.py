"""Run one image_to_3d backend through the real ModelOrchestrator path and record it.

Run from ``orchestrator/`` with the repo venv (the orchestrator package must import):

    ../.venv/Scripts/python.exe \
        ../experiments/three-d-generation/0113-scene-asset-backends/src/run_backend.py \
        --pipeline triposg:cuda --image reference.png --seed 11 --name treasure_chest

Writes ``results/<pipeline name>-<UTC timestamp>/``: input, cut-out, conditioning image,
texture, GLB, worker report, nvidia-smi samples, turntable views and ``run.json``.
Only ``image_to_3d`` is in the catalog, so no other role is resolved or provisioned.
"""
from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from datetime import datetime, timezone
from pathlib import Path

from orchestrator.config import CAPABILITIES, OrchestratorConfig
from orchestrator.orchestrator import ModelOrchestrator
from orchestrator.pipelines import PipelineCatalog
from orchestrator.storage import ManagedStorage
from orchestrator.store import ModelStore
from orchestrator.visual_workers import mesh_contract

HERE = Path(__file__).resolve().parent
BLENDER = Path("C:/Program Files/Blender Foundation/Blender 5.2/blender.exe")


def gpu_used_mib() -> int:
    out = subprocess.check_output(["nvidia-smi", "--query-gpu=memory.used",
                                   "--format=csv,noheader,nounits"], text=True)
    return int(out.split()[0])


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--pipeline", required=True)
    parser.add_argument("--image", type=Path, required=True)
    parser.add_argument("--seed", type=int, default=11)
    parser.add_argument("--name", default="prop")
    parser.add_argument("--results", type=Path, default=HERE.parent / "results")
    parser.add_argument("--no-game-reserve", action="store_true",
                        help="no game is running: admit against all free VRAM and RAM")
    args = parser.parse_args()

    stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%SZ")
    folder = args.results / f"{args.pipeline.split(':')[0].split('-')[0]}-{stamp}"
    folder.mkdir(parents=True)
    source = folder / "input.png"
    shutil.copyfile(args.image, source)
    os.environ["ECHOCRADLE_VISUAL_DEBUG_DIR"] = str(folder / "debug")

    rows = [p for p in PipelineCatalog.default() if p.capability == "image_to_3d"]
    catalog = PipelineCatalog(rows, capabilities={c: c == "image_to_3d" for c in CAPABILITIES})
    settings = OrchestratorConfig.from_dict({
        "pipelines": {"image_to_3d": args.pipeline},
        **({"resources": {"game_vram_reserve_gib": 0.0, "game_ram_reserve_gib": 0.0,
                          "vram_safety_margin_fraction": 0.0}}
           if args.no_game_reserve else {}),
        "storage": {"min_free_gib": 0}, "provisioning": {"startup_prefetch": False}})
    baseline = gpu_used_mib()
    samples_path = folder / "nvidia_smi_used_mib.csv"
    with tempfile.TemporaryDirectory(prefix="run-backend-store-") as store_dir, \
            samples_path.open("w") as samples:
        store = ModelStore(Path(store_dir), storage=ManagedStorage(Path(store_dir),
                                                                   min_free_gib=0))
        sampler = subprocess.Popen(["nvidia-smi", "--query-gpu=memory.used",
                                    "--format=csv,noheader,nounits", "-lms", "250"],
                                   stdout=samples)
        try:
            mo = ModelOrchestrator(config=settings, pipeline_catalog=catalog, store=store,
                                   resolved_path=folder / "resolved.json")
            with mo:
                selected = mo.resolved.selections["image_to_3d"]
                started = time.monotonic()
                output = mo.generate_3d(source, folder / f"SM_{args.name}.glb", seed=args.seed)
                wall = time.monotonic() - started
        finally:
            sampler.terminate()
            sampler.wait(10)
            store.close()
    used = [int(line) for line in samples_path.read_text().split() if line.strip().isdigit()]

    data = output.read_bytes()
    summary = mesh_contract.check_glb(data, pipeline_id=args.pipeline)
    scratch = next((folder / "debug").glob("*/scratch"))
    reports = sorted(scratch.glob("*_report.json"))
    for path in [*(scratch / name for name in ("cutout.png", "condition.png", "texture.png")),
                 *reports]:
        if path.is_file():
            shutil.copyfile(path, folder / path.name)
    worker = json.loads(reports[0].read_text()) if reports else None

    subprocess.run([str(BLENDER), "--background", "--factory-startup", "--python-exit-code",
                    "1", "--python", str(HERE / "render_views.py"), "--", "--input",
                    str(output), "--output", str(folder / "views"), "--size", "512"],
                   check=True, stdout=subprocess.DEVNULL)
    run = {
        "pipeline_id": selected.id, "selected_peak_vram_gib": selected.peak_vram_gib,
        "seed": args.seed, "input": str(args.image), "wall_seconds": round(wall, 2),
        "gpu_baseline_mib": baseline, "gpu_peak_mib": max(used, default=None),
        "gpu_peak_over_baseline_mib": max(used, default=baseline) - baseline,
        "gpu_samples": len(used), "glb_bytes": len(data),
        "triangles": summary["triangles"], "vertices": summary["vertices"],
        "bounds": summary["bounds"], "provenance": summary["provenance"], "worker": worker,
    }
    (folder / "run.json").write_text(json.dumps(run, indent=2), encoding="utf-8")
    print(json.dumps({k: run[k] for k in ("wall_seconds", "gpu_peak_over_baseline_mib",
                                          "triangles", "glb_bytes")}))
    print(folder)


if __name__ == "__main__":
    sys.exit(main())
