"""DreamShaper (Stable Diffusion 1.5 family) reference-image worker, resident on the GPU.

Runs in the 0110 worker interpreter (Diffusers, offline, local snapshot only) under
``resident.py``: ``load`` builds the fp16 pipeline once, ``run`` renders one PNG per job
from a server-written spec (prompt, negative prompt, seed, size, steps, guidance). The
seeded CUDA generator makes a job reproducible; nothing is downloaded.
"""
from __future__ import annotations

import argparse
import json
import time
from pathlib import Path
from typing import Any


def load_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--model", type=Path, required=True, help="local Diffusers directory")
    return parser.parse_args(argv)


def job_args(argv: list[str]) -> argparse.Namespace:
    parser = argparse.ArgumentParser()
    parser.add_argument("--spec", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args(argv)
    if args.output.suffix.lower() != ".png":
        parser.error("--output must be a .png path")
    return args


def load(args: argparse.Namespace) -> dict[str, Any]:
    import torch
    from diffusers import DiffusionPipeline

    if not args.model.is_dir() or not torch.cuda.is_available():
        raise RuntimeError("A provisioned local Diffusers directory and CUDA are required")
    started = time.monotonic()
    pipeline = DiffusionPipeline.from_pretrained(
        str(args.model), torch_dtype=torch.float16, local_files_only=True, variant="fp16",
        safety_checker=None, feature_extractor=None, requires_safety_checker=False,
    )
    pipeline.to("cuda")
    pipeline.set_progress_bar_config(disable=True)
    print(f"[dreamshaper] load: {time.monotonic() - started:.1f}s", flush=True)
    return {"pipeline": pipeline}


def _spec(path: Path) -> dict[str, Any]:
    spec = json.loads(path.read_text(encoding="utf-8"))
    if (not isinstance(spec, dict)
            or set(spec) != {"prompt", "negative_prompt", "seed", "width", "height",
                             "steps", "guidance"}
            or not isinstance(spec["prompt"], str) or not isinstance(spec["negative_prompt"], str)
            or any(type(spec[key]) is not int for key in ("seed", "width", "height", "steps"))
            or not 0 <= spec["seed"] < 2 ** 32
            or type(spec["guidance"]) not in (int, float)):
        raise ValueError("Invalid image spec")
    return spec


def run(state: dict[str, Any], args: argparse.Namespace) -> dict[str, Any]:
    import torch

    spec = _spec(args.spec)
    started = time.monotonic()
    torch.cuda.reset_peak_memory_stats()
    generator = torch.Generator(device="cuda").manual_seed(spec["seed"])
    image = state["pipeline"](
        prompt=spec["prompt"], negative_prompt=spec["negative_prompt"],
        width=spec["width"], height=spec["height"], num_inference_steps=spec["steps"],
        guidance_scale=spec["guidance"], generator=generator,
    ).images[0]
    image.save(args.output)
    return {"seconds": round(time.monotonic() - started, 3),
            "cuda_peak_allocated_bytes": int(torch.cuda.max_memory_allocated()),
            "cuda_peak_reserved_bytes": int(torch.cuda.max_memory_reserved())}
