"""TripoSG image-to-3D worker: one object PNG -> raw surface for ``triposg_finish``.

Runs inside the isolated 3D worker interpreter as a resident worker (``resident.py``
loads the models once via ``load``, then serves ``run`` per job; ``sitecustomize``
blocks non-loopback network). Only the GPU part runs here; ``triposg_finish.py`` turns
the raw surface into the contract GLB in a process of its own, so the loaded model
starts the next job meanwhile. ``main`` is the one-shot CLI (both parts) for experiments.
All local and offline:

1. Foreground (shared ``foreground`` helper): a valid input alpha is reused;
   otherwise BiRefNet (MIT, ``ZhengPeng7/BiRefNet``) predicts it. Largest
   component plus non-trivial parts are kept.
2. Conditioning image as upstream ``scripts/image_process.py``: crop to the
   object, pad 10 % to a square, composite on white.
3. TripoSG (official pipeline from a pinned, patched checkout, fp16, flash
   decoder). The patch (``environment/patches/TripoSG.patch``) extracts the surface
   with scikit-image marching cubes when DISO (a CUDA source build) is absent.

Files (``raw.npz`` for the finish step, cut-out, conditioning image, report JSON) go to
the output GLB's folder, which is the orchestrator's scratch directory.
"""
from __future__ import annotations

import argparse
import gc
import json
import re
import sys
import time
from pathlib import Path
from typing import Any

BACKEND = "triposg"
TEXTURE_METHOD = "front-projection+mirror+blur-fill/1"
_SHA = re.compile(r"[0-9a-f]{40}")


def _revision(value: str) -> str:
    if not _SHA.fullmatch(value):
        raise argparse.ArgumentTypeError("expected a 40-hex revision")
    return value


def _bounded(kind: type, low: float, high: float):
    def parse(value: str):
        result = kind(value)
        if not low <= result <= high:
            raise argparse.ArgumentTypeError(f"must be within {low}..{high}")
        return result
    return parse


def _load_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--checkout", type=Path, required=True, help="pinned TripoSG checkout")
    parser.add_argument("--model", type=Path, required=True, help="VAST-AI/TripoSG snapshot")
    parser.add_argument("--rmbg-model", type=Path, required=True,
                        help="ZhengPeng7/BiRefNet snapshot")
    parser.add_argument("--pipeline-id", required=True)
    parser.add_argument("--model-revision", type=_revision, required=True)
    parser.add_argument("--source-revision", type=_revision, required=True)
    parser.add_argument("--rmbg-revision", type=_revision, required=True)
    return parser


def _job_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--seed", type=_bounded(int, 0, 2 ** 32 - 1), required=True)
    parser.add_argument("--steps", type=_bounded(int, 1, 200), default=50)
    parser.add_argument("--guidance", type=_bounded(float, 0.0, 20.0), default=7.0)
    parser.add_argument("--octree-depth", type=_bounded(int, 7, 10), default=9)
    parser.add_argument("--max-triangles", type=_bounded(int, 1000, 30000), default=30000)
    parser.add_argument("--texture-size", type=int, choices=(512, 1024, 2048), default=1024)
    return parser


def _checked(parser: argparse.ArgumentParser, argv: list[str] | None) -> argparse.Namespace:
    args = parser.parse_args(argv)
    if hasattr(args, "output") and args.output.suffix.lower() != ".glb":
        parser.error("--output must be a .glb path")
    return args


def load_args(argv: list[str]) -> argparse.Namespace:
    return _checked(argparse.ArgumentParser(parents=[_load_parser()]), argv)


def job_args(argv: list[str]) -> argparse.Namespace:
    return _checked(argparse.ArgumentParser(parents=[_job_parser()]), argv)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    """One-shot CLI: load and job arguments together."""
    return _checked(argparse.ArgumentParser(
        description=__doc__.splitlines()[0], parents=[_load_parser(), _job_parser()]), argv)


def _conditioning(rgb: Any, alpha: Any, mask: Any) -> Any:
    """Upstream crop/pad: bbox crop, 10 % padding to a square, white background."""
    import numpy as np
    from PIL import Image

    rows, cols = np.nonzero(mask)
    y0, y1, x0, x1 = rows.min(), rows.max() + 1, cols.min(), cols.max() + 1
    weight = (alpha * mask)[..., None].astype(np.float64) / 255.0
    composite = rgb.astype(np.float64) / 255.0 * weight + (1.0 - weight)
    crop = composite[y0:y1, x0:x1]
    height, width = crop.shape[:2]
    side = int(max(width, height) * 1.2)
    canvas = np.ones((side, side, 3))
    top, left = (side - height) // 2, (side - width) // 2
    canvas[top:top + height, left:left + width] = crop
    return Image.fromarray((canvas * 255 + 0.5).astype(np.uint8))


def load(args: argparse.Namespace) -> dict[str, Any]:
    """TripoSG (fp16) and BiRefNet on the GPU, kept for every following job."""
    import torch

    import foreground

    if not torch.cuda.is_available():
        raise RuntimeError("TripoSG worker requires CUDA")
    # Appended: the checkout provides only the ``triposg`` package and must not
    # shadow installed libraries.
    sys.path.append(str(args.checkout.resolve()))
    from triposg.pipelines import pipeline_triposg  # Namespace package: no triposg.__file__.
    from triposg.pipelines.pipeline_triposg import TripoSGPipeline

    if args.checkout.resolve() not in Path(pipeline_triposg.__file__).resolve().parents:
        raise RuntimeError("An installed triposg package shadows the pinned checkout")
    started = time.monotonic()
    pipe = TripoSGPipeline.from_pretrained(str(args.model)).to("cuda", torch.float16)
    rmbg = foreground.load_birefnet(args.rmbg_model, "cuda")
    print(f"[triposg] load: {time.monotonic() - started:.1f}s", flush=True)
    return {"args": args, "pipe": pipe, "rmbg": rmbg}


def run(state: dict[str, Any], job: argparse.Namespace) -> dict[str, Any]:
    import numpy as np
    import torch
    from PIL import Image

    import foreground
    import mesh_contract

    args = argparse.Namespace(**{**vars(state["args"]), **vars(job)})
    pipe = state["pipe"]
    device = "cuda"
    started = time.monotonic()
    timings: dict[str, float] = {}

    def mark(name: str, since: float) -> float:
        now = time.monotonic()
        timings[name] = round(now - since, 3)
        print(f"[triposg] {name}: {timings[name]:.1f}s", flush=True)
        return now

    torch.cuda.reset_peak_memory_stats()
    scratch = args.output.parent
    scratch.mkdir(parents=True, exist_ok=True)
    image = Image.open(args.input)
    image.load()
    if max(image.size) > 2048:
        image.thumbnail((2048, 2048), Image.LANCZOS)
    rgb, alpha, method = foreground.foreground(image, state["rmbg"], device)
    mask = foreground.keep_object(alpha)
    Image.fromarray(np.dstack([rgb, (alpha * mask).astype(np.uint8)])).save(
        scratch / "cutout.png")
    condition = _conditioning(rgb, alpha, mask)
    condition.save(scratch / "condition.png")
    now = mark("foreground", started)

    generator = torch.Generator(device=device).manual_seed(args.seed)
    with torch.no_grad():
        sample = pipe(image=condition, generator=generator, num_inference_steps=args.steps,
                      guidance_scale=args.guidance, flash_octree_depth=args.octree_depth,
                      use_flash_decoder=True).samples[0]
    vertices = np.asarray(sample[0], dtype=np.float64)
    faces = np.asarray(sample[1], dtype=np.int64)
    del sample
    torch.cuda.synchronize()
    peak_allocated = torch.cuda.max_memory_allocated()
    peak_reserved = torch.cuda.max_memory_reserved()
    gc.collect()
    torch.cuda.empty_cache()
    now = mark("triposg_inference", now)

    settings = {"steps": args.steps, "guidance": args.guidance,
                "octree_depth": args.octree_depth, "max_triangles": args.max_triangles,
                "texture_size": args.texture_size, "dtype": "float16",
                "background_removal": method, "rmbg_model": "ZhengPeng7/BiRefNet",
                "rmbg_revision": args.rmbg_revision, "texture_method": TEXTURE_METHOD}
    extras = mesh_contract.provenance(
        backend=BACKEND, pipeline_id=args.pipeline_id, model_revision=args.model_revision,
        source_revision=args.source_revision, seed=args.seed, settings=settings)
    np.savez(scratch / "raw.npz", vertices=vertices, faces=faces, rgb=rgb, mask=mask,
             job=json.dumps({"seed": args.seed, "max_triangles": args.max_triangles,
                             "texture_size": args.texture_size, "extras": extras}))
    mark("write_raw", now)
    try:  # Optional diagnostics; psutil is not a TripoSG requirement.
        import psutil

        memory = psutil.Process().memory_info()
        peak_ram = int(getattr(memory, "peak_wset", 0) or memory.rss)
    except ImportError:
        peak_ram = None
    report = {"backend": BACKEND, "pipeline_id": args.pipeline_id, "seed": args.seed,
              "seconds": round(time.monotonic() - started, 3), "timings": timings,
              "peak_allocated_bytes": int(peak_allocated),
              "peak_reserved_bytes": int(peak_reserved), "peak_ram_bytes": peak_ram,
              "background_removal": method}
    (scratch / "triposg_report.json").write_text(json.dumps(report, indent=2),
                                                 encoding="utf-8")
    print(json.dumps(report), flush=True)
    return report


def main(argv: list[str] | None = None) -> None:
    import triposg_finish

    args = parse_args(argv)
    run(load(args), args)
    triposg_finish.finish(args.output)


if __name__ == "__main__":
    main()
