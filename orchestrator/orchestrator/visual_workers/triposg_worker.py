"""TripoSG image-to-3D worker: one object PNG -> normalised, textured contract GLB.

Runs inside the isolated 3D worker interpreter as a resident worker (``resident.py``
loads the models once via ``load``, then serves ``run`` per job; ``sitecustomize``
blocks non-loopback network). ``main`` is the one-shot CLI for experiments.
Pipeline, all local and offline:

1. Foreground (shared ``foreground`` helper): a valid input alpha is reused;
   otherwise BiRefNet (MIT, ``ZhengPeng7/BiRefNet``) predicts it. Largest
   component plus non-trivial parts are kept.
2. Conditioning image as upstream ``scripts/image_process.py``: crop to the
   object, pad 10 % to a square, composite on white.
3. TripoSG (official pipeline from a pinned, patched checkout, fp16, flash
   decoder). The patch (``environment/patches/TripoSG.patch``) extracts the surface
   with scikit-image marching cubes when DISO (a CUDA source build) is absent.
4. Clean-up + quadric decimation (pymeshlab) to <= ``--max-triangles``.
5. Contract normalisation (Y-up, centred X/Z, base 0, longest side 1).
6. xatlas UV unwrap, then ``projection_bake`` albedo from the reference view.
7. ``mesh_contract.write_glb`` with provenance in ``asset.extras``.

Side files (cut-out, conditioning image, texture, report JSON) go next to the
output GLB, which is the orchestrator's scratch directory.
"""
from __future__ import annotations

import argparse
import gc
import io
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


def _clean_and_decimate(vertices: Any, faces: Any, budget: int) -> tuple[Any, Any, dict]:
    import numpy as np
    import pymeshlab

    used = np.unique(faces)
    remap = np.full(len(vertices), -1, dtype=np.int64)
    remap[used] = np.arange(len(used))
    meshes = pymeshlab.MeshSet()
    meshes.add_mesh(pymeshlab.Mesh(vertex_matrix=vertices[used].astype(np.float64),
                                   face_matrix=remap[faces].astype(np.int32)))
    raw_faces = len(faces)
    meshes.meshing_merge_close_vertices()
    meshes.meshing_remove_duplicate_faces()
    meshes.meshing_remove_connected_component_by_face_number(
        mincomponentsize=max(50, raw_faces // 1000))
    meshes.meshing_remove_unreferenced_vertices()
    target = budget
    for _ in range(4):
        if meshes.current_mesh().face_number() <= budget:
            break
        meshes.meshing_decimation_quadric_edge_collapse(
            targetfacenum=target, preservenormal=True, planarquadric=True,
            optimalplacement=True, autoclean=True)
        target = int(target * 0.95)
    mesh = meshes.current_mesh()
    if not 0 < mesh.face_number() <= budget:
        raise RuntimeError(f"Decimation failed: {mesh.face_number()} faces")
    return (np.asarray(mesh.vertex_matrix(), dtype=np.float64),
            np.asarray(mesh.face_matrix(), dtype=np.int64),
            {"raw_faces": int(raw_faces), "raw_vertices_referenced": int(len(used))})


def _unwrap(vertices: Any, faces: Any, size: int) -> tuple[Any, Any, Any]:
    """xatlas charts packed for the target texture with a 4-texel gutter."""
    import numpy as np
    import xatlas

    atlas = xatlas.Atlas()
    atlas.add_mesh(vertices.astype(np.float32), faces.astype(np.uint32))
    pack = xatlas.PackOptions()
    pack.resolution, pack.padding, pack.bilinear = size, 4, True
    atlas.generate(xatlas.ChartOptions(), pack)
    if atlas.atlas_count != 1:
        raise RuntimeError(f"UV packing produced {atlas.atlas_count} atlases")
    mapping, uv_faces, uvs = atlas[0]
    return mapping, uv_faces.astype(np.int64), uvs.astype(np.float64)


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
    import projection_bake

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
    raw_vertices = np.asarray(sample[0], dtype=np.float64)
    raw_faces = np.asarray(sample[1], dtype=np.int64)
    del sample
    torch.cuda.synchronize()
    peak_allocated = torch.cuda.max_memory_allocated()
    peak_reserved = torch.cuda.max_memory_reserved()
    gc.collect()
    torch.cuda.empty_cache()
    now = mark("triposg_inference", now)

    vertices, faces, cleanup = _clean_and_decimate(raw_vertices, raw_faces, args.max_triangles)
    del raw_vertices, raw_faces
    now = mark("decimate", now)

    # TripoSG's canonical frame is already glTF-like: +Y up, front +Z.
    vertices = mesh_contract.normalize(mesh_contract.to_y_up(vertices, "+y"))
    faces = mesh_contract.outward(vertices, faces)
    normals = mesh_contract.vertex_normals(vertices, faces)
    mapping, uv_faces, uvs = _unwrap(vertices, faces, args.texture_size)
    vertices, normals = vertices[mapping], normals[mapping]
    now = mark("uv_unwrap", now)

    camera = projection_bake.fit_camera(vertices, uv_faces, mask, seed=args.seed)
    texture, bake_stats = projection_bake.bake(vertices, normals, uv_faces, uvs, rgb, mask,
                                               camera, size=args.texture_size)
    stream = io.BytesIO()
    Image.fromarray(texture).save(stream, format="PNG", optimize=True)
    texture_png = stream.getvalue()
    (scratch / "texture.png").write_bytes(texture_png)
    now = mark("texture_bake", now)

    settings = {"steps": args.steps, "guidance": args.guidance,
                "octree_depth": args.octree_depth, "max_triangles": args.max_triangles,
                "texture_size": args.texture_size, "dtype": "float16",
                "background_removal": method, "rmbg_model": "ZhengPeng7/BiRefNet",
                "rmbg_revision": args.rmbg_revision, "texture_method": TEXTURE_METHOD}
    extras = mesh_contract.provenance(
        backend=BACKEND, pipeline_id=args.pipeline_id, model_revision=args.model_revision,
        source_revision=args.source_revision, seed=args.seed, settings=settings)
    summary = mesh_contract.write_glb(args.output, vertices=vertices, faces=uv_faces,
                                      uvs=uvs, normals=normals, texture_png=texture_png,
                                      extras=extras, name="SM_Generated")
    mark("write_glb", now)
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
              "triangles": summary["triangles"], "vertices": summary["vertices"],
              "glb_bytes": args.output.stat().st_size, "texture_png_bytes": len(texture_png),
              "background_removal": method, "camera_fit": camera, "bake": bake_stats,
              **cleanup}
    (scratch / "triposg_report.json").write_text(json.dumps(report, indent=2),
                                                 encoding="utf-8")
    print(json.dumps(report), flush=True)
    return report


def main(argv: list[str] | None = None) -> None:
    args = parse_args(argv)
    run(load(args), args)


if __name__ == "__main__":
    main()
