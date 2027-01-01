"""DreamShaper (Stable Diffusion 1.5 family) reference-image worker, resident on the GPU.

Runs in the 0110 worker interpreter (Diffusers, offline, local snapshot only) under
``resident.py``: ``load`` builds the fp16 pipeline once, ``run`` renders one PNG per job
from a server-written spec (prompt, negative prompt, seed, size, steps, guidance, pose, frame).
With pose ``standing`` the picture starts from a drawn mannequin (image-to-image), so it
shows one whole person with free arms and legs, which a prompt alone does not ensure. With
``frame`` it starts from a drawn menu frame and is cut out around it (``menu_frames``). The
seeded CUDA generator makes a job reproducible; nothing is downloaded.
"""
from __future__ import annotations

import argparse
import json
import time
from pathlib import Path
from typing import Any

import menu_frames

#: Share of the steps that repaint the mannequin: the pose stays, everything else is new.
POSE_STRENGTH = 0.85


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
    from diffusers import DiffusionPipeline, StableDiffusionImg2ImgPipeline

    if not args.model.is_dir() or not torch.cuda.is_available():
        raise RuntimeError("A provisioned local Diffusers directory and CUDA are required")
    started = time.monotonic()
    pipeline = DiffusionPipeline.from_pretrained(
        str(args.model), torch_dtype=torch.float16, local_files_only=True, variant="fp16",
        safety_checker=None, feature_extractor=None, requires_safety_checker=False,
    )
    pipeline.to("cuda")
    pipeline.set_progress_bar_config(disable=True)
    # Same weights, second entry point: starts from a picture instead of pure noise.
    posed = StableDiffusionImg2ImgPipeline(**pipeline.components, requires_safety_checker=False)
    posed.set_progress_bar_config(disable=True)
    print(f"[dreamshaper] load: {time.monotonic() - started:.1f}s", flush=True)
    return {"pipeline": pipeline, "posed": posed}


def mannequin(size: int) -> Any:
    """A person seen from the front on white: arms and legs apart, feet on the ground."""
    from PIL import Image, ImageDraw

    scale = size * 4 / 512  # Drawn four times larger, then smoothed; units: 512 px.
    image = Image.new("RGB", (size * 4, size * 4), "white")
    draw = ImageDraw.Draw(image)
    body, skin = (150, 140, 132), (205, 175, 155)

    def limb(points: list[tuple[int, int]], width: int) -> None:
        for (ax, ay), (bx, by) in zip(points, points[1:]):
            draw.line([ax * scale, ay * scale, bx * scale, by * scale], fill=body,
                      width=int(width * scale))
        for x, y in points:
            draw.ellipse([(x - width / 2) * scale, (y - width / 2) * scale,
                          (x + width / 2) * scale, (y + width / 2) * scale], fill=body)

    draw.ellipse([232 * scale, 32 * scale, 280 * scale, 92 * scale], fill=skin)
    limb([(256, 90), (256, 115)], 20)
    torso = [(212, 112), (300, 112), (288, 190), (292, 258), (220, 258), (224, 190)]
    draw.polygon([(x * scale, y * scale) for x, y in torso], fill=body)
    for side in (1, -1):
        limb([(256 + side * 44, 124), (256 + side * 76, 188), (256 + side * 104, 250)], 24)
        limb([(256 + side * 104, 250), (256 + side * 110, 264)], 20)
        limb([(256 + side * 20, 258), (256 + side * 38, 360), (256 + side * 50, 462)], 36)
        limb([(256 + side * 50, 468), (256 + side * 60, 476)], 24)
    return image.resize((size, size), Image.LANCZOS)


def _spec(path: Path) -> dict[str, Any]:
    spec = json.loads(path.read_text(encoding="utf-8"))
    if (not isinstance(spec, dict)
            or set(spec) != {"prompt", "negative_prompt", "seed", "width", "height",
                             "steps", "guidance", "pose", "frame"}
            or spec["pose"] not in (None, "standing")
            or spec["frame"] not in (None, *menu_frames.FRAMES)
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
    settings = dict(prompt=spec["prompt"], negative_prompt=spec["negative_prompt"],
                    num_inference_steps=spec["steps"], guidance_scale=spec["guidance"],
                    generator=generator)
    if spec["frame"]:
        shape = menu_frames.draw(spec["frame"], spec["width"], spec["seed"])
        image = menu_frames.cut(spec["frame"], state["posed"](
            image=shape, strength=menu_frames.FRAME_STRENGTH, **settings).images[0])
    elif spec["pose"]:
        image = state["posed"](image=mannequin(spec["width"]), strength=POSE_STRENGTH,
                               **settings).images[0]
    else:
        image = state["pipeline"](width=spec["width"], height=spec["height"],
                                  **settings).images[0]
    image.save(args.output)
    return {"seconds": round(time.monotonic() - started, 3),
            "cuda_peak_allocated_bytes": int(torch.cuda.max_memory_allocated()),
            "cuda_peak_reserved_bytes": int(torch.cuda.max_memory_reserved())}
