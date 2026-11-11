"""Offline adapter for pinned FishWoWater Hunyuan + TRELLIS image-to-3D code."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import sys
import time


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--seed", type=int, required=True)
    args = parser.parse_args()
    config = json.loads(args.config.read_text(encoding="utf-8"))
    checkout = Path(config["hybrid_checkout"]).resolve()
    input_path, output_path = args.input.resolve(), args.output.resolve()
    output_path.parent.mkdir(parents=True, exist_ok=True)
    hybrid_output = output_path.parent / "hybrid"
    hybrid_output.mkdir(exist_ok=True)
    os.environ.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1",
                      HF_HOME=config["hf_home"], TORCH_HOME=config["torch_home"])
    os.chdir(checkout)
    sys.path.insert(0, str(checkout))
    sys.path.insert(0, str(checkout / "TRELLIS"))
    import numpy as np
    import torch
    from PIL import Image
    from hy3dgen.shapegen import Hunyuan3DDiTFlowMatchingPipeline
    from trellis.pipelines import TrellisImageTo3DPipeline

    # TRELLIS uses torch.hub for DINOv2. No implicit source downloads during inference.
    original_hub_load = torch.hub.load

    def local_hub_load(repo: str, model: str, *args: object, **kwargs: object) -> object:
        if "dinov2" not in str(repo).lower():
            raise RuntimeError(f"Unapproved torch.hub dependency: {repo}")
        kwargs.pop("source", None)
        return original_hub_load(config["dinov2_checkout"], model, *args,
                                 source="local", **kwargs)

    torch.hub.load = local_hub_load
    from pipe import HunyuanTrellisImageTo3D

    class LocalHybrid(HunyuanTrellisImageTo3D):
        def _initialize_models(self) -> None:
            self.geometry_pipeline = Hunyuan3DDiTFlowMatchingPipeline.from_pretrained(
                config["hunyuan_model"], subfolder="hunyuan3d-dit-v2-mini-turbo",
                use_safetensors=False, device=self.device,
            )
            self.geometry_pipeline.enable_flashvdm(topk_mode="merge")
            self.tex_pipeline = TrellisImageTo3DPipeline.from_pretrained(
                config["trellis_model"], skip_models=self.trellis_skip_models,
            )
            self.tex_pipeline.to(self.device)

        def run_geometry(self, image: object) -> object:
            return self.geometry_pipeline(
                image=image, num_inference_steps=5, octree_resolution=192,
                num_chunks=20000, generator=torch.manual_seed(args.seed), output_type="trimesh",
            )[0]

        def run_tex(self, image: object, binary_voxel: object,
                    num_steps: int = 12, cfg: float = 3.5) -> dict:
            return self.tex_pipeline.run_detail_variation(
                binary_voxel, image, seed=args.seed,
                slat_sampler_params={"steps": num_steps, "cfg_strength": cfg},
                formats=["gaussian", "mesh"] if self.use_trellis_mesh else ["gaussian"],
            )

    start = time.monotonic()
    torch.cuda.reset_peak_memory_stats()
    image = Image.open(input_path).convert("RGBA")
    image.save(output_path.parent / "foreground.png")
    image.save(output_path.parent / "reconstruction_input.png")
    pipeline = LocalHybrid(use_hunyuan_mini=True, use_trellis_mesh=False,
                           save_gs_video=False, require_rembg=False)
    raw, textured = pipeline.image_to_3d(
        image, image, num_trellis_steps=12, trellis_cfg=3.5, trellis_bake_mode="fast",
        fill_mesh_holes=False, savedir=str(hybrid_output),
        get_mesh=True, seed=args.seed,
    )
    # Upstream geometry and texture objects use Z-up here; retain that convention for
    # the existing SkinTokens/Blender bridge, and preserve the textured original for review.
    textured.export(output_path.parent / "textured_mesh.glb")
    if len(textured.faces) > 30000:
        raise RuntimeError("Hybrid mesh exceeds 30k triangle budget; no silent over-budget rig")
    textured.visual = textured.visual.to_color()
    if not np.isfinite(textured.vertices).all() or len(textured.faces) == 0:
        raise RuntimeError("Hybrid generated invalid geometry")
    textured.export(output_path)
    report = {"backend": "Hunyuan3D-2mini-turbo + TRELLIS-image-large",
              "seconds": time.monotonic() - start, "triangles": len(textured.faces),
              "vertices": len(textured.vertices), "source_up": "z",
              "seed": args.seed, "bitwise_reproducibility": "not_verified",
              "appearance_bridge": "UV_texture_sampled_to_vertex_colors_for_SkinTokens",
              "texture_detail_loss": "possible; inspect textured_mesh.glb versus mesh.glb",
              "integration_validation": "requires_actual_backend_run",
              "peak_allocated_bytes": torch.cuda.max_memory_allocated()}
    (output_path.parent / "shape_metrics.json").write_text(json.dumps(report, indent=2))
    print(json.dumps(report))


if __name__ == "__main__":
    main()