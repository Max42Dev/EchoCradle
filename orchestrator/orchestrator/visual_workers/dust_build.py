"""Resident Blender build worker of the Dust object pipeline (``resident.py`` protocol).

Started by the orchestrator through ``launch.py --resident`` inside a kill-on-close job::

    blender --background --factory-startup --python dust_build.py -- \
        --workers <visual_workers dir> --sand3d <sand3d library dir>

One Blender serves every job, one after the other (a build takes 0.2-4 s; the programs
come from the language model seconds apart). Requests arrive as JSON lines on stdin;
replies go to the original stdout with ``resident.PREFIX`` (fd 1 is redirected to stderr,
so Blender's own prints can never corrupt the channel). Job arguments::

    --program <program.py> --output <mesh.glb> --provenance <provenance.json>

A job resets the scene, re-imports sand3d (no state carries over between programs), runs
the program as written (``dust_program``), joins every visible part into one mesh and writes
the scene-mesh contract GLB (``mesh_contract``): Y-up, centred, base at 0, longest side 1,
at most ``MAX_TRIANGLES`` triangles (collapse-decimated if needed), one embedded PNG whose
cells hold the parts' material base colours (each triangle samples its material's cell), a
second one with their roughness and metal, and a third with their light if something shines.
Errors cross the pipe as exception type names only.
"""
from __future__ import annotations

import json
import math
import os
import struct
import sys
import time
import traceback
import zlib
from pathlib import Path
from typing import NamedTuple


def _options(argv: list[str]) -> dict[str, str]:
    args = argv[argv.index("--") + 1:] if "--" in argv else []
    options = {}
    for index in range(0, len(args) - 1, 2):
        if args[index].startswith("--"):
            options[args[index][2:]] = args[index + 1]
    return options


OPTIONS = _options(sys.argv)
WORKERS = Path(OPTIONS["workers"]).resolve()
SAND3D = Path(OPTIONS["sand3d"]).resolve()
# Blender ignores PYTHONPATH: load the worker modules and the network guard explicitly.
sys.path[:0] = [str(SAND3D), str(WORKERS)]

import importlib.util  # noqa: E402

_guard = importlib.util.spec_from_file_location("echocradle_network_guard",
                                                WORKERS / "sitecustomize.py")
assert _guard is not None and _guard.loader is not None
_guard.loader.exec_module(importlib.util.module_from_spec(_guard))

import bpy  # noqa: E402
import numpy as np  # noqa: E402

import dust_program  # noqa: E402
import mesh_contract  # noqa: E402
import resident  # noqa: E402

#: Pixels per palette cell (a triangle samples its cell's centre; bilinear stays inside).
CELL = 4
MESH_TYPES = frozenset({"MESH", "CURVE", "SURFACE", "FONT", "META"})


def _png(pixels: np.ndarray) -> bytes:
    """RGB8 PNG of an (h, w, 3) uint8 array (stdlib zlib, no image library)."""
    height, width, _ = pixels.shape
    raw = b"".join(b"\0" + pixels[row].tobytes() for row in range(height))

    def chunk(kind: bytes, payload: bytes) -> bytes:
        return (struct.pack(">I", len(payload)) + kind + payload
                + struct.pack(">I", zlib.crc32(kind + payload) & 0xFFFFFFFF))

    return (b"\x89PNG\r\n\x1a\n"
            + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b""))


def _srgb(linear: float) -> int:
    value = min(1.0, max(0.0, float(linear)))
    value = value * 12.92 if value <= 0.0031308 else 1.055 * value ** (1 / 2.4) - 0.055
    return int(round(value * 255))


class Look(NamedTuple):
    """What the game shows of a material: colours in sRGB8, the rest 0-255."""

    colour: tuple[int, int, int] = (200, 200, 200)
    roughness: int = 217
    metal: int = 0
    glow: tuple[int, int, int] = (0, 0, 0)


def _byte(value: float) -> int:
    return int(round(min(max(value, 0.0), 1.0) * 255))


def _look(material) -> Look:
    """The values of a material's Principled node, else its viewport colour."""
    if material is None:
        return Look()
    rgba = tuple(material.diffuse_color)
    node = None
    if material.node_tree is not None:
        node = next((n for n in material.node_tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
    if node is None:
        return Look(tuple(_srgb(channel) for channel in rgba[:3]))

    def value(name: str, fallback):
        socket = node.inputs.get(name)
        return fallback if socket is None or socket.is_linked else socket.default_value

    colour = tuple(_srgb(channel) for channel in tuple(value("Base Color", rgba))[:3])
    strength = min(1.0, float(value("Emission Strength", 0.0)))
    glow = tuple(_srgb(channel * strength) for channel in tuple(value("Emission Color", rgba))[:3])
    return Look(colour, _byte(value("Roughness", 0.85)), _byte(value("Metallic", 0.0)), glow)


def _parts() -> list:
    return [obj for obj in bpy.context.scene.objects
            if obj.type in MESH_TYPES and not obj.hide_render]


def _triangles(depsgraph, objects: list, ratio: float | None) -> tuple:
    """World positions/normals per corner and a look per triangle, Z-up millimetres."""
    positions, normals, looks = [], [], []
    for source in objects:
        evaluated = source.evaluated_get(depsgraph)
        mesh = bpy.data.meshes.new_from_object(evaluated, preserve_all_data_layers=False,
                                               depsgraph=depsgraph)
        holder = None
        try:
            if ratio is not None:
                holder = bpy.data.objects.new("echocradle_decimate", mesh)
                bpy.context.scene.collection.objects.link(holder)
                modifier = holder.modifiers.new("decimate", "DECIMATE")
                modifier.decimate_type, modifier.ratio = "COLLAPSE", ratio
                bpy.context.view_layer.update()
                reduced = bpy.data.meshes.new_from_object(
                    holder.evaluated_get(bpy.context.evaluated_depsgraph_get()))
                bpy.data.objects.remove(holder)
                holder = None
                bpy.data.meshes.remove(mesh)
                mesh = reduced
            mesh.calc_loop_triangles()
            count = len(mesh.loop_triangles)
            if not count:
                continue
            loops = np.empty(count * 3, np.int32)
            mesh.loop_triangles.foreach_get("loops", loops)
            materials = np.empty(count, np.int32)
            mesh.loop_triangles.foreach_get("material_index", materials)
            vertex = np.empty(len(mesh.loops), np.int32)
            mesh.loops.foreach_get("vertex_index", vertex)
            co = np.empty(len(mesh.vertices) * 3, np.float64)
            mesh.vertices.foreach_get("co", co)
            corner = np.empty(len(mesh.loops) * 3, np.float64)
            mesh.corner_normals.foreach_get("vector", corner)
            matrix = np.array(source.matrix_world, dtype=np.float64)
            local = co.reshape(-1, 3)[vertex[loops]]
            world = local @ matrix[:3, :3].T + matrix[:3, 3]
            normal_matrix = np.array(source.matrix_world.to_3x3().inverted_safe().transposed(),
                                     dtype=np.float64)
            n = corner.reshape(-1, 3)[loops] @ normal_matrix.T
            length = np.linalg.norm(n, axis=1, keepdims=True)
            n = np.where(length > 1e-12, n / np.maximum(length, 1e-12), [0.0, 0.0, 1.0])
            slots = [slot.material for slot in source.material_slots] or [None]
            palette = [_look(material) for material in slots]
            looks.extend(palette[min(int(index), len(palette) - 1)] for index in materials)
            positions.append(world)
            normals.append(n)
        finally:
            if holder is not None:
                bpy.data.objects.remove(holder)
            if mesh.name in bpy.data.meshes:
                bpy.data.meshes.remove(mesh)
    if not positions:
        raise mesh_contract.ContractError("The program built no visible geometry")
    return np.concatenate(positions), np.concatenate(normals), looks


def _contract(output: Path, provenance: dict) -> dict:
    depsgraph = bpy.context.evaluated_depsgraph_get()
    objects = _parts()
    total = 0
    for source in objects:
        mesh = source.evaluated_get(depsgraph).to_mesh()
        mesh.calc_loop_triangles()
        total += len(mesh.loop_triangles)
        source.evaluated_get(depsgraph).to_mesh_clear()
    ratio = None
    if total > mesh_contract.MAX_TRIANGLES:
        ratio = 0.95 * mesh_contract.MAX_TRIANGLES / total
    corners, normals, looks = _triangles(depsgraph, objects, ratio)
    unique = sorted(set(looks))
    side = max(1, math.ceil(math.sqrt(len(unique))))
    size = 1 << max(4, math.ceil(math.log2(side * CELL)))
    pixels, surface, glow = (np.zeros((size, size, 3), np.uint8) for _ in range(3))
    cell_uv = {}
    for index, look in enumerate(unique):
        row, column = divmod(index, side)
        cell = np.s_[row * CELL:(row + 1) * CELL, column * CELL:(column + 1) * CELL]
        pixels[cell] = look.colour
        surface[cell] = (255, look.roughness, look.metal)
        glow[cell] = look.glow
        cell_uv[look] = ((column * CELL + CELL / 2) / size, (row * CELL + CELL / 2) / size)
    uvs = np.repeat(np.array([cell_uv[look] for look in looks], np.float64), 3, axis=0)
    vertices = mesh_contract.normalize(mesh_contract.to_y_up(corners, "+z"))
    normals = mesh_contract.to_y_up(normals, "+z")
    rows = np.concatenate([vertices, normals, uvs], axis=1).astype(np.float32)
    table, inverse = np.unique(rows, axis=0, return_inverse=True)
    faces = inverse.reshape(-1, 3)
    summary = mesh_contract.write_glb(
        output, vertices=table[:, :3], faces=faces, uvs=table[:, 6:8], normals=table[:, 3:6],
        texture_png=_png(pixels), surface_png=_png(surface),
        glow_png=_png(glow) if glow.any() else None, extras=mesh_contract.provenance(**provenance),
        name="asset")
    return {"parts": len(objects), "source_triangles": total,
            "triangles": summary["triangles"], "vertices": summary["vertices"],
            "colours": len(unique), "decimated": 1 if ratio is not None else 0}


def _sand3d():
    """A fresh sand3d import per job: programs set module state (units, facets)."""
    for name in [name for name in sys.modules if name == "sand3d" or name.startswith("sand3d.")]:
        del sys.modules[name]
    import sand3d

    return sand3d


def _job(argv: list[str], seed: int) -> dict:
    options = {argv[i][2:]: argv[i + 1] for i in range(0, len(argv) - 1, 2)
               if argv[i].startswith("--")}
    program = Path(options["program"]).read_text(encoding="utf-8")
    provenance = json.loads(Path(options["provenance"]).read_text(encoding="utf-8"))
    began = time.monotonic()
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sand3d = _sand3d()
    dust_program.run(program, sand3d=sand3d, seed=seed, numpy=np)
    built = time.monotonic()
    report = _contract(Path(options["output"]), provenance)
    report.update(program_seconds=round(built - began, 3),
                  export_seconds=round(time.monotonic() - built, 3))
    return report


def main() -> int:
    channel = os.fdopen(os.dup(1), "w", encoding="utf-8", newline="\n", buffering=1)
    os.dup2(2, 1)
    sys.stdout = sys.stderr

    def send(message: dict) -> None:
        channel.write(resident.PREFIX + json.dumps(message, allow_nan=False) + "\n")
        channel.flush()

    started = time.monotonic()
    _sand3d()
    send({"event": "ready", "seconds": round(time.monotonic() - started, 3),
          "memory": resident._memory()})
    for line in iter(sys.stdin.buffer.readline, b""):
        request = resident._request(line)
        if request["op"] == "exit":
            break
        began = time.monotonic()
        report, error, healthy = None, None, True
        try:
            report = _job(request["argv"], request["seed"])
        except MemoryError:
            error, healthy = "MemoryError", False
        except BaseException as exc:  # noqa: BLE001 - reported by type, traced to stderr
            error = type(exc).__name__
            traceback.print_exc(file=sys.stderr)
        send({"event": "done", "id": request["id"], "ok": error is None, "error": error,
              "seconds": round(time.monotonic() - began, 3), "healthy": healthy,
              "report": resident._numbers(report), "memory": resident._memory()})
        sys.stderr.flush()
        if not healthy:
            return 3
    return 0


if __name__ == "__main__":
    code = main()
    sys.stderr.flush()
    os._exit(code)  # Blender would otherwise wait in its own shutdown.
