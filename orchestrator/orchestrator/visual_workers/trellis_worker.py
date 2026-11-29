"""TRELLIS image-to-3D worker: one object PNG -> normalised, natively textured contract GLB.

Runs inside the isolated 3D worker interpreter as a resident worker (``resident.py``
loads the models once via ``load``, then serves ``run`` per job; ``sitecustomize``
blocks non-loopback network). ``main`` is the one-shot CLI for experiments.
Pipeline, all local and offline:

1. Foreground (shared ``foreground`` helper): a valid input alpha is reused;
   otherwise BiRefNet predicts it. Largest component plus non-trivial parts are kept.
2. Conditioning: upstream ``TrellisImageTo3DPipeline.preprocess_image`` on the RGBA
   cut-out (its alpha path: crop, 1.2x square, 518 px, black premultiplied).
3. Official TRELLIS v1 (``microsoft/TRELLIS`` pinned checkout,
   ``microsoft/TRELLIS-image-large``): DINOv2 ViT-L/14-reg conditioning,
   sparse-structure flow, structured-latent flow, then the Gaussian and mesh
   decoders (fp16 as shipped).
4. Native textured mesh: ``postprocessing_utils.to_glb`` (decimation to the
   triangle budget, hole filling, xatlas, texture baked from 100 Gaussian renders).
5. Contract normalisation and ``mesh_contract.write_glb``.

Runtime adaptations; the checkout stays clean for the pin check:

* ``SPCONV_ALGO=native`` (no per-run spconv benchmarking), ``ATTN_BACKEND=flash_attn``.
* Only the five checkpoints this path uses are loaded. Upstream ``from_pretrained``
  would also load ``slat_dec_rf`` and silently fall back to the Hub when it is absent.
* ``torch.hub.load('facebookresearch/dinov2', ...)`` is redirected to the pinned
  local checkout (``source='local'``). Its loader reads ``TORCH_HOME/hub/checkpoints``
  with ``weights_only=True``; the weight's SHA-256 is checked before that.
* nvdiffrast 0.3.3 JIT-compiles its CUDA plugin and needs ``cl.exe`` on every run.
  The prebuilt plugin (same nvdiffrast source and torch) is preloaded instead.
* ``rembg`` (u2net, would download) is never reached; its session is a sentinel.

Side files (cut-out, conditioning image, texture, report JSON) go next to the
output GLB, which is the orchestrator's scratch directory.
"""
from __future__ import annotations

import argparse
import gc
import hashlib
import io
import json
import os
import re
import sys
import time
from pathlib import Path
from typing import Any, Callable

BACKEND = "trellis"
DINOV2_REPO = "facebookresearch/dinov2"
DINOV2_MODEL = "dinov2_vitl14_reg"  # The one the pinned weight belongs to.
NVDIFFRAST_VERSION = "0.3.3"  # The Python side the prebuilt plugin was built from.
#: Checkpoints the image -> mesh + Gaussian path needs (``slat_decoder_rf`` is unused).
MODELS = ("sparse_structure_flow_model", "sparse_structure_decoder", "slat_flow_model",
          "slat_decoder_gs", "slat_decoder_mesh")
_SHA = re.compile(r"[0-9a-f]{40}")
_SHA256 = re.compile(r"[0-9a-f]{64}")
_CKPT = re.compile(r"ckpts/[A-Za-z0-9_]+")


def _revision(value: str) -> str:
    if not _SHA.fullmatch(value):
        raise argparse.ArgumentTypeError("expected a 40-hex revision")
    return value


def _digest(value: str) -> str:
    if not _SHA256.fullmatch(value):
        raise argparse.ArgumentTypeError("expected a 64-hex SHA-256")
    return value


def _bounded(kind: type, low: float, high: float) -> Callable[[str], Any]:
    def parse(value: str) -> Any:
        result = kind(value)
        if not low <= result <= high:
            raise argparse.ArgumentTypeError(f"must be within {low}..{high}")
        return result
    return parse


def _load_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--checkout", type=Path, required=True, help="pinned TRELLIS checkout")
    parser.add_argument("--model", type=Path, required=True,
                        help="microsoft/TRELLIS-image-large snapshot")
    parser.add_argument("--rmbg-model", type=Path, required=True,
                        help="ZhengPeng7/BiRefNet snapshot")
    parser.add_argument("--dinov2-repo", type=Path, required=True,
                        help="pinned facebookresearch/dinov2 checkout under TORCH_HOME/hub")
    parser.add_argument("--dinov2-weights", type=Path, required=True,
                        help="dinov2_vitl14_reg4_pretrain.pth under TORCH_HOME/hub/checkpoints")
    parser.add_argument("--dinov2-sha256", type=_digest, required=True)
    parser.add_argument("--nvdiffrast-plugin", type=Path, required=True,
                        help="prebuilt nvdiffrast_plugin.pyd")
    parser.add_argument("--nvdiffrast-plugin-sha256", type=_digest, required=True)
    parser.add_argument("--pipeline-id", required=True)
    parser.add_argument("--model-revision", type=_revision, required=True)
    parser.add_argument("--source-revision", type=_revision, required=True)
    parser.add_argument("--rmbg-revision", type=_revision, required=True)
    parser.add_argument("--dinov2-revision", type=_revision, required=True)
    return parser


def _job_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--seed", type=_bounded(int, 0, 2 ** 32 - 1), required=True)
    # Sampler defaults follow upstream app.py / example.py.
    parser.add_argument("--ss-steps", type=_bounded(int, 1, 100), default=12)
    parser.add_argument("--ss-guidance", type=_bounded(float, 0.0, 20.0), default=7.5)
    parser.add_argument("--slat-steps", type=_bounded(int, 1, 100), default=12)
    parser.add_argument("--slat-guidance", type=_bounded(float, 0.0, 20.0), default=3.0)
    parser.add_argument("--max-triangles", type=_bounded(int, 1000, 30000), default=30000)
    parser.add_argument("--texture-size", type=int, choices=(512, 1024, 2048), default=1024)
    return parser


def _checked(parser: argparse.ArgumentParser, argv: list[str] | None) -> argparse.Namespace:
    args = parser.parse_args(argv)
    if hasattr(args, "output") and args.output.suffix.lower() != ".glb":
        parser.error("--output must be a .glb path")
    if (hasattr(args, "nvdiffrast_plugin")
            and args.nvdiffrast_plugin.name != "nvdiffrast_plugin.pyd"):
        parser.error("--nvdiffrast-plugin must name nvdiffrast_plugin.pyd")
    return args


def load_args(argv: list[str]) -> argparse.Namespace:
    return _checked(argparse.ArgumentParser(parents=[_load_parser()]), argv)


def job_args(argv: list[str]) -> argparse.Namespace:
    return _checked(argparse.ArgumentParser(parents=[_job_parser()]), argv)


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    """One-shot CLI: load and job arguments together."""
    return _checked(argparse.ArgumentParser(
        description=__doc__.splitlines()[0], parents=[_load_parser(), _job_parser()]), argv)


def simplify_ratio(raw_faces: int, budget: int) -> float:
    """to_glb's ``simplify`` (fraction of faces removed), spending the triangle budget.

    Aims at 85 % of the budget: pyvista's decimation lands near the target and hole
    filling adds a few faces back. Upstream's fixed 0.95 would throw away detail
    on small meshes and overshoot the budget on large ones. 0 skips decimation.
    """
    if raw_faces <= 0:
        raise RuntimeError("TRELLIS produced an empty mesh")
    return min(0.995, max(0.0, 1.0 - 0.85 * budget / raw_faces))


def smooth_normals(vertices: Any, faces: Any) -> Any:
    """Vertex normals on positions welded across UV seams (no seam shading)."""
    import numpy as np

    import mesh_contract

    welded, inverse = np.unique(vertices, axis=0, return_inverse=True)
    inverse = inverse.reshape(-1)
    return mesh_contract.vertex_normals(welded, inverse[faces])[inverse]


def _check_sha256(path: Path, expected: str) -> None:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(16 * 1024 * 1024), b""):
            digest.update(block)
    if digest.hexdigest() != expected:
        raise RuntimeError(f"{path.name} differs from its pinned SHA-256")


def _offline_dinov2(repo: Path, weights: Path, sha256: str) -> None:
    """Redirect TRELLIS's one torch.hub call to the pinned local DINOv2 checkout."""
    import torch

    checkpoints = Path(torch.hub.get_dir()) / "checkpoints"
    if weights.resolve().parent != checkpoints.resolve() or not weights.is_file():
        raise RuntimeError("DINOv2 weights must be provisioned in TORCH_HOME/hub/checkpoints")
    if not (repo / "hubconf.py").is_file():
        raise RuntimeError("Missing pinned DINOv2 hubconf.py")
    _check_sha256(weights, sha256)
    original = torch.hub.load

    def load(repo_or_dir: str, model: str, *args: Any, **kwargs: Any) -> Any:
        if (repo_or_dir != DINOV2_REPO or model != DINOV2_MODEL or args
                or set(kwargs) - {"pretrained"}):
            raise RuntimeError(f"Unexpected torch.hub.load({repo_or_dir!r}) in TRELLIS worker")
        # The checkout's loader finds the weight file in TORCH_HOME and never downloads.
        return original(str(repo), model, source="local", **kwargs)

    torch.hub.load = load


def _preload_nvdiffrast(plugin: Path, sha256: str) -> None:
    """Install the prebuilt CUDA plugin so nvdiffrast never JIT-compiles (no cl.exe)."""
    import importlib.machinery
    import importlib.util

    import torch  # noqa: F401  (adds torch's DLL directory for the plugin's imports)
    import nvdiffrast
    import nvdiffrast.torch.ops as ops

    if nvdiffrast.__version__ != NVDIFFRAST_VERSION:
        raise RuntimeError(f"nvdiffrast {nvdiffrast.__version__} does not match the "
                           f"prebuilt {NVDIFFRAST_VERSION} plugin")
    _check_sha256(plugin, sha256)

    loader = importlib.machinery.ExtensionFileLoader("nvdiffrast_plugin", str(plugin))
    spec = importlib.util.spec_from_file_location("nvdiffrast_plugin", plugin, loader=loader)
    if spec is None:
        raise RuntimeError("Cannot load the nvdiffrast plugin")
    module = importlib.util.module_from_spec(spec)
    loader.exec_module(module)
    sys.modules["nvdiffrast_plugin"] = module
    ops._cached_plugin[False] = module


class _NoRembg:
    """Session sentinel: upstream rembg/u2net would download weights at runtime."""

    def predict(self, *args: Any, **kwargs: Any) -> Any:
        raise RuntimeError("rembg is disabled; the worker supplies the RGBA cut-out")


def _load_pipeline(model: Path) -> Any:
    """Upstream from_pretrained, restricted to the local checkpoints in ``MODELS``."""
    from trellis import models
    from trellis.pipelines import TrellisImageTo3DPipeline, samplers

    config = json.loads((model / "pipeline.json").read_text(encoding="utf-8"))
    if config.get("name") != "TrellisImageTo3DPipeline":
        raise RuntimeError("Unexpected TRELLIS pipeline.json")
    spec = config["args"]
    loaded = {}
    for name in MODELS:
        relative = spec["models"][name]
        if not isinstance(relative, str) or not _CKPT.fullmatch(relative):
            raise RuntimeError(f"Unexpected checkpoint path for {name}")
        base = model / relative
        for suffix in (".json", ".safetensors"):
            if not Path(f"{base}{suffix}").is_file():  # Upstream would try the Hub.
                raise RuntimeError(f"Missing TRELLIS checkpoint: {relative}{suffix}")
        loaded[name] = models.from_pretrained(str(base))

    def sampler(entry: dict[str, Any]) -> Any:
        if entry["name"] != "FlowEulerGuidanceIntervalSampler":
            raise RuntimeError(f"Unexpected TRELLIS sampler: {entry['name']}")
        return getattr(samplers, entry["name"])(**entry["args"])

    pipe = TrellisImageTo3DPipeline(
        models=loaded, sparse_structure_sampler=sampler(spec["sparse_structure_sampler"]),
        slat_sampler=sampler(spec["slat_sampler"]),
        slat_normalization=spec["slat_normalization"],
        image_cond_model=spec["image_cond_model"])
    pipe.sparse_structure_sampler_params = dict(spec["sparse_structure_sampler"]["params"])
    pipe.slat_sampler_params = dict(spec["slat_sampler"]["params"])
    pipe.rembg_session = _NoRembg()
    return pipe


def load(args: argparse.Namespace) -> dict[str, Any]:
    """TRELLIS (fp16, five checkpoints), DINOv2 and BiRefNet on the GPU, kept for every job."""
    # Upstream reads these at import time.
    os.environ.update(SPCONV_ALGO="native", ATTN_BACKEND="flash_attn",
                      SPARSE_BACKEND="spconv", SPARSE_ATTN_BACKEND="flash_attn")
    for name in ("SPARSE_DEBUG", "ATTN_DEBUG"):
        os.environ.pop(name, None)
    import torch

    import foreground

    if not torch.cuda.is_available():
        raise RuntimeError("TRELLIS worker requires CUDA")
    started = time.monotonic()
    _preload_nvdiffrast(args.nvdiffrast_plugin, args.nvdiffrast_plugin_sha256)
    _offline_dinov2(args.dinov2_repo, args.dinov2_weights, args.dinov2_sha256)
    # Appended: the checkout provides only the ``trellis`` package and must not
    # shadow installed libraries.
    sys.path.append(str(args.checkout.resolve()))
    from trellis.utils import postprocessing_utils

    if args.checkout.resolve() not in Path(postprocessing_utils.__file__).resolve().parents:
        raise RuntimeError("An installed trellis package shadows the pinned checkout")
    pipe = _load_pipeline(args.model)
    pipe.cuda()
    rmbg = foreground.load_birefnet(args.rmbg_model, "cuda")
    print(f"[trellis] load: {time.monotonic() - started:.1f}s", flush=True)
    return {"args": args, "pipe": pipe, "rmbg": rmbg, "postprocessing": postprocessing_utils}


def run(state: dict[str, Any], job: argparse.Namespace) -> dict[str, Any]:
    import numpy as np
    import torch
    from PIL import Image

    import foreground
    import mesh_contract

    args = argparse.Namespace(**{**vars(state["args"]), **vars(job)})
    pipe, postprocessing_utils = state["pipe"], state["postprocessing"]
    device = "cuda"
    started = time.monotonic()
    timings: dict[str, float] = {}

    def mark(name: str, since: float) -> float:
        now = time.monotonic()
        timings[name] = round(now - since, 3)
        print(f"[trellis] {name}: {timings[name]:.1f}s", flush=True)
        return now

    torch.cuda.reset_peak_memory_stats()
    scratch = args.output.parent
    scratch.mkdir(parents=True, exist_ok=True)
    with Image.open(args.input) as opened:
        image = opened.copy()
    if max(image.size) > 2048:
        image.thumbnail((2048, 2048), Image.LANCZOS)
    rgb, alpha, method = foreground.foreground(image, state["rmbg"], device)
    mask = foreground.keep_object(alpha)
    cutout = Image.fromarray(np.dstack([rgb, (alpha * mask).astype(np.uint8)]))
    cutout.save(scratch / "cutout.png")
    # A transparent margin guarantees upstream's alpha path (never rembg) and lets
    # its 1.2x square crop extend past an object touching the image border.
    margin = max(cutout.size) // 4
    padded = Image.new("RGBA", (cutout.width + 2 * margin, cutout.height + 2 * margin))
    padded.paste(cutout, (margin, margin))
    now = mark("foreground", started)

    condition = pipe.preprocess_image(padded)
    condition.save(scratch / "condition.png")
    outputs = pipe.run(
        condition, seed=args.seed, formats=["gaussian", "mesh"], preprocess_image=False,
        sparse_structure_sampler_params={"steps": args.ss_steps,
                                         "cfg_strength": args.ss_guidance},
        slat_sampler_params={"steps": args.slat_steps, "cfg_strength": args.slat_guidance})
    gaussian, extracted = outputs["gaussian"][0], outputs["mesh"][0]
    raw_faces, raw_vertices = int(extracted.faces.shape[0]), int(extracted.vertices.shape[0])
    del outputs
    torch.cuda.synchronize()
    peak_inference = torch.cuda.max_memory_allocated()
    peak_reserved_inference = torch.cuda.max_memory_reserved()
    gc.collect()
    torch.cuda.empty_cache()
    torch.cuda.reset_peak_memory_stats()
    now = mark("trellis_inference", now)

    simplify = simplify_ratio(raw_faces, args.max_triangles)
    if raw_faces * (1.0 - simplify) > args.max_triangles:  # Fail before the ~30 s bake.
        raise RuntimeError(f"TRELLIS mesh too dense for the budget: {raw_faces} faces")
    textured = postprocessing_utils.to_glb(gaussian, extracted, simplify=simplify,
                                           texture_size=args.texture_size, verbose=False)
    torch.cuda.synchronize()
    peak_bake = torch.cuda.max_memory_allocated()
    peak_reserved = torch.cuda.max_memory_reserved()
    del gaussian, extracted
    gc.collect()
    torch.cuda.empty_cache()
    now = mark("to_glb", now)

    # to_glb already rotated TRELLIS's Z-up frame to glTF Y-up.
    vertices = mesh_contract.normalize(mesh_contract.to_y_up(
        np.asarray(textured.vertices, dtype=np.float64), "+y"))
    faces = mesh_contract.outward(vertices, np.asarray(textured.faces, dtype=np.int64))
    if not 0 < len(faces) <= args.max_triangles:
        raise RuntimeError(f"to_glb produced {len(faces)} faces (budget {args.max_triangles})")
    uvs = np.asarray(textured.visual.uv, dtype=np.float64).copy()
    uvs[:, 1] = 1.0 - uvs[:, 1]  # trimesh/OpenGL v-up -> glTF v-down (as trimesh's exporter).
    normals = smooth_normals(vertices, faces)
    texture = textured.visual.material.baseColorTexture.convert("RGB")
    stream = io.BytesIO()
    texture.save(stream, format="PNG", optimize=True)
    texture_png = stream.getvalue()
    (scratch / "texture.png").write_bytes(texture_png)

    settings = {"ss_steps": args.ss_steps, "ss_guidance": args.ss_guidance,
                "slat_steps": args.slat_steps, "slat_guidance": args.slat_guidance,
                "simplify": round(simplify, 6), "max_triangles": args.max_triangles,
                "texture_size": args.texture_size, "texture_method": "trellis-to_glb-opt",
                "fill_holes": True, "background_removal": method,
                "rmbg_model": "ZhengPeng7/BiRefNet", "rmbg_revision": args.rmbg_revision,
                "image_cond_model": "dinov2_vitl14_reg", "dinov2_revision": args.dinov2_revision,
                "dinov2_sha256": args.dinov2_sha256}
    extras = mesh_contract.provenance(
        backend=BACKEND, pipeline_id=args.pipeline_id, model_revision=args.model_revision,
        source_revision=args.source_revision, seed=args.seed, settings=settings)
    summary = mesh_contract.write_glb(args.output, vertices=vertices, faces=faces, uvs=uvs,
                                      normals=normals, texture_png=texture_png, extras=extras,
                                      name="SM_Generated")
    mark("write_glb", now)
    try:
        import psutil

        memory = psutil.Process().memory_info()
        peak_ram = int(getattr(memory, "peak_wset", 0) or memory.rss)
    except ImportError:
        peak_ram = None
    report = {"backend": BACKEND, "pipeline_id": args.pipeline_id, "seed": args.seed,
              "seconds": round(time.monotonic() - started, 3), "timings": timings,
              "peak_allocated_inference_bytes": int(peak_inference),
              "peak_reserved_inference_bytes": int(peak_reserved_inference),
              "peak_allocated_bake_bytes": int(peak_bake),
              "peak_reserved_bake_bytes": int(peak_reserved), "peak_ram_bytes": peak_ram,
              "raw_faces": raw_faces, "raw_vertices": raw_vertices, "simplify": simplify,
              "triangles": summary["triangles"], "vertices": summary["vertices"],
              "glb_bytes": args.output.stat().st_size, "texture_png_bytes": len(texture_png),
              "background_removal": method}
    (scratch / "trellis_report.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(json.dumps(report), flush=True)
    return report


def main(argv: list[str] | None = None) -> None:
    args = parse_args(argv)
    run(load(args), args)


if __name__ == "__main__":
    main()
