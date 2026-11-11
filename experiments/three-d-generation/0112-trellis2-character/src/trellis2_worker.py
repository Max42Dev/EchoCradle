"""Local-only pinned TRELLIS.2 512 inference, native PBR and Z-up rig bridge."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import sys
import time
from typing import Any

from trellis2_preflight import check_backend, check_dinov3, read_local_manifest, REVISION


def load_pipeline(config: dict) -> Any:
    """Construct official components explicitly: never initialize/download RMBG."""
    args, paths = read_local_manifest(config)
    dino = check_dinov3(config)
    checkout = Path(config["trellis2_checkout"]).resolve()
    sys.path.insert(0, str(checkout))
    from trellis2 import models
    from trellis2.pipelines import Trellis2ImageTo3DPipeline, samplers
    from trellis2.modules import image_feature_extractor

    kwargs = {"models": {key: models.from_pretrained(str(path)) for key, path in paths.items()}}
    for prefix in ("sparse_structure", "shape_slat", "tex_slat"):
        entry = args[f"{prefix}_sampler"]
        kwargs[f"{prefix}_sampler"] = getattr(samplers, entry["name"])(**entry["args"])
        kwargs[f"{prefix}_sampler_params"] = dict(entry["params"])
    for prefix in ("shape_slat", "tex_slat"):
        kwargs[f"{prefix}_normalization"] = args[f"{prefix}_normalization"]
    extractor_args = dict(args["image_cond_model"]["args"], model_name=str(dino))
    kwargs["image_cond_model"] = image_feature_extractor.DinoV3FeatureExtractor(**extractor_args)
    return Trellis2ImageTo3DPipeline(
        **kwargs, rembg_model=None, low_vram=True, default_pipeline_type="512",
    )


def validate_cutout(image: Any) -> None:
    import numpy as np

    if image.mode != "RGBA":
        raise ValueError("TRELLIS2 requires a supplied RGBA cutout, not synthesized alpha")
    alpha = np.asarray(image)[:, :, 3]
    foreground = np.argwhere(alpha > 204)
    if len(foreground) == 0 or not np.any(alpha == 0):
        raise ValueError("Cutout requires nonempty alpha>204 and fully transparent pixels")
    if max(np.ptp(foreground, axis=0)) < 2:
        raise ValueError("Cutout foreground bounding box is degenerate")


def validate_mesh(mesh: Any) -> None:
    import numpy as np

    vertices, faces = np.asarray(mesh.vertices), np.asarray(mesh.faces)
    if (vertices.ndim != 2 or vertices.shape[1] != 3 or len(vertices) == 0
            or not np.isfinite(vertices).all() or faces.ndim != 2 or faces.shape[1] != 3
            or not 0 < len(faces) <= 30000 or not np.issubdtype(faces.dtype, np.integer)
            or faces.min() < 0 or faces.max() >= len(vertices)):
        raise ValueError("TRELLIS2 mesh failed finite geometry / 1..30000 triangle gate")
    if np.any(np.linalg.norm(np.cross(vertices[faces[:, 1]] - vertices[faces[:, 0]],
                                     vertices[faces[:, 2]] - vertices[faces[:, 0]]), axis=1) <= 0):
        raise ValueError("TRELLIS2 mesh contains degenerate triangles")


def export_mesh(mesh: Any, output: Path, postprocess: Any) -> dict:
    import numpy as np

    textured = postprocess.to_glb(
        vertices=mesh.vertices, faces=mesh.faces, attr_volume=mesh.attrs,
        coords=mesh.coords, attr_layout=mesh.layout, voxel_size=mesh.voxel_size,
        aabb=[[-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]],
        decimation_target=30000, texture_size=1024, remesh=False,
    )
    # Keep the official native Y-up textured export even if the rig gate rejects it.
    textured.export(output.parent / "textured_mesh.glb")
    validate_mesh(textured)
    bridge = textured.copy()
    bridge.visual = bridge.visual.to_color()
    if not np.isfinite(bridge.visual.vertex_colors).all():
        raise ValueError("Nonfinite sampled vertex colors")
    # Pinned o_voxel/postprocess.py maps source (x,y,z) -> GLB (x,z,-y).
    # Inverse maps ONLY the rig copy to (x,-glb_z,glb_y), retaining source Z-up.
    bridge.apply_transform(np.array([[1, 0, 0, 0], [0, 0, -1, 0],
                                    [0, 1, 0, 0], [0, 0, 0, 1]], dtype=float))
    validate_mesh(bridge)
    bridge.export(output)
    return {"triangles": len(bridge.faces), "vertices": len(bridge.vertices),
            "native_textured_up": "y", "source_up": "z",
            "coordinate_bridge": "inverse_of_pinned_o_voxel_export_x_z_minus_y",
            "appearance_bridge": "UV_texture_sampled_to_vertex_colors_for_SkinTokens",
            "texture_detail_loss": "possible; compare textured_mesh.glb and mesh.glb"}


def generate(config: dict, input_path: Path, output: Path, seed: int) -> dict:
    if type(seed) is not int or not 0 <= seed < 2 ** 32:
        raise ValueError("Seed must be an unsigned 32-bit integer")
    input_path, output = input_path.resolve(), output.resolve()
    report = check_backend(config, output.parent)
    if report["status"] != "ready":
        raise RuntimeError(f"TRELLIS2 preflight blocked: {report['issues']}")
    os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1",
                      HF_HUB_DISABLE_TELEMETRY="1", DO_NOT_TRACK="1")
    if config.get("hf_home"):
        os.environ["HF_HOME"] = config["hf_home"]
    from PIL import Image
    import torch

    with Image.open(input_path) as opened:
        image = opened.copy()
    validate_cutout(image)
    if not torch.cuda.is_available():
        raise RuntimeError("TRELLIS2 requires CUDA; no unverified CPU fallback")
    output.parent.mkdir(parents=True, exist_ok=True)
    for name in (output.name, "textured_mesh.glb", "foreground.png",
                 "reconstruction_input.png", "shape_metrics.json"):
        if (output.parent / name).exists():
            raise ValueError(f"Preserve existing artifact: {name}")
    image.save(output.parent / "foreground.png")
    start = time.monotonic()
    torch.cuda.reset_peak_memory_stats()
    pipeline = load_pipeline(config)
    pipeline.cuda()
    # Validate again after upstream downsampling, before its alpha bbox reduction.
    if max(image.size) > 1024:
        scale = 1024 / max(image.size)
        image = image.resize((int(image.width * scale), int(image.height * scale)),
                             Image.Resampling.LANCZOS)
        validate_cutout(image)
    preprocessed = pipeline.preprocess_image(image)
    preprocessed.save(output.parent / "reconstruction_input.png")
    result = pipeline.run(preprocessed, seed=seed, num_samples=1,
                          pipeline_type="512", preprocess_image=False)
    if len(result) != 1:
        raise RuntimeError("Expected exactly one seeded TRELLIS2 sample")
    from o_voxel import postprocess

    metrics = export_mesh(result[0], output, postprocess)
    metrics.update(backend="TRELLIS.2-4B", revision=REVISION, pipeline_type="512",
                   low_vram=True, seed=seed, research_only=True,
                   commercial_clearance="not_established",
                   bitwise_reproducibility="not_verified", seconds=time.monotonic() - start,
                   peak_allocated_bytes=torch.cuda.max_memory_allocated())
    (output.parent / "shape_metrics.json").write_text(
        json.dumps(metrics, indent=2), encoding="utf-8")
    return metrics


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--seed", type=int, required=True)
    args = parser.parse_args()
    config = json.loads(args.config.read_text(encoding="utf-8"))
    print(json.dumps(generate(config, args.input, args.output, args.seed)))


if __name__ == "__main__":
    main()