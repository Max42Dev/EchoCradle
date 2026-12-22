"""CPU part of a TripoSG job: raw surface -> normalised, textured contract GLB.

Reads ``raw.npz`` (written by ``triposg_worker``) next to ``--output``:

1. Clean-up + quadric decimation (pymeshlab) to the triangle budget.
2. Contract normalisation (Y-up, centred X/Z, base 0, longest side 1).
3. xatlas UV unwrap, then ``projection_bake`` albedo from the reference view.
4. ``mesh_contract.write_glb`` with provenance in ``asset.extras``.

A process of its own (no GPU, no model), so it runs beside the next job's inference.
"""
from __future__ import annotations

import argparse
import io
import json
import time
from pathlib import Path
from typing import Any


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


def finish(output: Path) -> dict[str, Any]:
    import numpy as np
    from PIL import Image

    import mesh_contract
    import projection_bake

    started = now = time.monotonic()
    timings: dict[str, float] = {}

    def mark(name: str) -> None:
        nonlocal now
        since, now = now, time.monotonic()
        timings[name] = round(now - since, 3)
        print(f"[triposg] {name}: {timings[name]:.1f}s", flush=True)

    with np.load(output.parent / "raw.npz", allow_pickle=False) as raw:
        vertices, faces, rgb, mask = (raw[name] for name in ("vertices", "faces", "rgb", "mask"))
        job = json.loads(str(raw["job"]))
    size, seed = job["texture_size"], job["seed"]
    vertices, faces, cleanup = _clean_and_decimate(vertices, faces, job["max_triangles"])
    mark("decimate")

    # TripoSG's canonical frame is already glTF-like: +Y up, front +Z.
    vertices = mesh_contract.normalize(mesh_contract.to_y_up(vertices, "+y"))
    faces = mesh_contract.outward(vertices, faces)
    normals = mesh_contract.vertex_normals(vertices, faces)
    mapping, uv_faces, uvs = _unwrap(vertices, faces, size)
    vertices, normals = vertices[mapping], normals[mapping]
    mark("uv_unwrap")

    camera = projection_bake.fit_camera(vertices, uv_faces, mask, seed=seed)
    texture, bake_stats = projection_bake.bake(vertices, normals, uv_faces, uvs, rgb, mask,
                                               camera, size=size)
    stream = io.BytesIO()
    Image.fromarray(texture).save(stream, format="PNG", optimize=True)
    texture_png = stream.getvalue()
    (output.parent / "texture.png").write_bytes(texture_png)
    mark("texture_bake")

    summary = mesh_contract.write_glb(output, vertices=vertices, faces=uv_faces, uvs=uvs,
                                      normals=normals, texture_png=texture_png,
                                      extras=job["extras"], name="SM_Generated")
    mark("write_glb")
    report = {"seconds": round(time.monotonic() - started, 3), "timings": timings,
              "triangles": summary["triangles"], "vertices": summary["vertices"],
              "glb_bytes": output.stat().st_size, "texture_png_bytes": len(texture_png),
              "camera_fit": camera, "bake": bake_stats, **cleanup}
    (output.parent / "finish_report.json").write_text(json.dumps(report, indent=2),
                                                      encoding="utf-8")
    print(json.dumps(report), flush=True)
    return report


def main(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--output", type=Path, required=True)
    finish(parser.parse_args(argv).output)


if __name__ == "__main__":
    main()
