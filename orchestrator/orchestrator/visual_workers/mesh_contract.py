"""Shared scene-asset mesh contract for packaged image-to-3D workers.

Every reconstruction backend (TripoSG, TRELLIS) publishes one
self-contained GLB with the same shape:

* glTF Y-up, metres; centred on X/Z, minimum Y = 0, longest bounding-box side 1.0
  (Unity scales per entity);
* at most ``MAX_TRIANGLES`` indexed triangles, one primitive, POSITION/NORMAL/TEXCOORD_0;
* one embedded PNG baseColor texture (no external URIs, no extensions);
* provenance in ``asset.extras``: contract, backend, pipeline_id, model_revision,
  source_revision, seed, settings.

Writer functions run inside the worker interpreter and import NumPy lazily.
``check_glb`` is stdlib-only so the orchestrator process can enforce the
contract on untrusted worker output after ``validate_visual``.
"""
from __future__ import annotations

import json
import math
import re
import struct
from array import array
from collections.abc import Mapping
from pathlib import Path
from typing import Any

CONTRACT = "echocradle-scene-mesh/1"
MAX_TRIANGLES = 30_000
TOLERANCE = 1e-3
_REVISION = re.compile(r"[0-9a-f]{40}")
_EXTRAS = ("contract", "backend", "pipeline_id", "model_revision", "source_revision",
           "seed", "settings")


class ContractError(ValueError):
    """A mesh does not satisfy the scene-asset contract."""


def provenance(*, backend: str, pipeline_id: str, model_revision: str, source_revision: str,
               seed: int, settings: Mapping[str, Any]) -> dict[str, Any]:
    """Build validated ``asset.extras``; settings must be flat JSON scalars."""
    for name, value in (("backend", backend), ("pipeline_id", pipeline_id)):
        if not isinstance(value, str) or not 1 <= len(value) <= 128:
            raise ContractError(f"{name} must be a short nonempty string")
    for name, value in (("model_revision", model_revision),
                        ("source_revision", source_revision)):
        if not isinstance(value, str) or not _REVISION.fullmatch(value):
            raise ContractError(f"{name} must be a 40-hex commit")
    if type(seed) is not int or not 0 <= seed < 2 ** 32:
        raise ContractError("seed must be an unsigned 32-bit integer")
    if not isinstance(settings, Mapping):
        raise ContractError("settings must be an object")
    flat: dict[str, Any] = {}
    for key, value in settings.items():
        if (not isinstance(key, str) or not key or type(value) not in (str, int, float, bool)
                or (type(value) is float and not math.isfinite(value))):
            raise ContractError(f"Invalid setting: {key!r}")
        flat[key] = value
    return {"contract": CONTRACT, "backend": backend, "pipeline_id": pipeline_id,
            "model_revision": model_revision, "source_revision": source_revision,
            "seed": seed, "settings": flat}


def to_y_up(vertices: Any, source_up: str) -> Any:
    """Rotate a right-handed mesh whose up axis is ``source_up`` into glTF Y-up."""
    import numpy as np

    v = np.asarray(vertices, dtype=np.float64)
    if source_up == "+y":
        return v.copy()
    if source_up == "+z":  # (x, y, z) Z-up -> (x, z, -y) Y-up; keeps handedness.
        return np.stack([v[:, 0], v[:, 2], -v[:, 1]], axis=1)
    raise ContractError(f"Unsupported source up axis: {source_up}")


def normalize(vertices: Any) -> Any:
    """Centre X/Z, put the base at y=0 and scale the longest side to 1.0 (metres)."""
    import numpy as np

    v = np.asarray(vertices, dtype=np.float64)
    if v.ndim != 2 or v.shape[1] != 3 or len(v) < 3 or not np.isfinite(v).all():
        raise ContractError("Vertices must be a finite (N, 3) array")
    low, high = v.min(axis=0), v.max(axis=0)
    extent = float((high - low).max())
    if extent <= 1e-9:
        raise ContractError("Degenerate mesh extent")
    centre = (low + high) / 2
    shifted = v - np.array([centre[0], low[1], centre[2]])
    return shifted / extent


def vertex_normals(vertices: Any, faces: Any) -> Any:
    """Area-weighted unit vertex normals (fallback +Y for isolated vertices)."""
    import numpy as np

    v = np.asarray(vertices, dtype=np.float64)
    f = np.asarray(faces, dtype=np.int64)
    face = np.cross(v[f[:, 1]] - v[f[:, 0]], v[f[:, 2]] - v[f[:, 0]])
    normals = np.zeros_like(v)
    for corner in range(3):
        np.add.at(normals, f[:, corner], face)
    length = np.linalg.norm(normals, axis=1, keepdims=True)
    fallback = np.tile([0.0, 1.0, 0.0], (len(v), 1))
    return np.where(length > 1e-12, normals / np.maximum(length, 1e-12), fallback)


def outward(vertices: Any, faces: Any) -> Any:
    """Flip the winding if the (closed-ish) mesh has negative signed volume."""
    import numpy as np

    tri = np.asarray(vertices, dtype=np.float64)[faces]
    volume = np.einsum("ij,ij->i", tri[:, 0], np.cross(tri[:, 1], tri[:, 2])).sum()
    return faces[:, ::-1].copy() if volume < 0 else faces


def _pad(data: bytes, fill: bytes = b"\0") -> bytes:
    return data + fill * (-len(data) % 4)


def write_glb(path: Path, *, vertices: Any, faces: Any, uvs: Any, normals: Any,
              texture_png: bytes, extras: Mapping[str, Any], name: str = "asset",
              surface_png: bytes | None = None, glow_png: bytes | None = None) -> dict:
    """Write a contract GLB (already normalised geometry). Returns a summary.

    ``surface_png`` holds roughness (G) and metal (B), ``glow_png`` the light the thing gives.
    """
    import numpy as np

    v = np.ascontiguousarray(vertices, dtype=np.float32)
    n = np.ascontiguousarray(normals, dtype=np.float32)
    t = np.ascontiguousarray(uvs, dtype=np.float32)
    f = np.ascontiguousarray(faces, dtype=np.uint32)
    if (v.ndim != 2 or v.shape[1] != 3 or n.shape != v.shape or t.shape != (len(v), 2)
            or f.ndim != 2 or f.shape[1] != 3 or not len(f) or f.max() >= len(v)):
        raise ContractError("Inconsistent mesh arrays")
    if len(f) > MAX_TRIANGLES:
        raise ContractError(f"Triangle budget exceeded: {len(f)} > {MAX_TRIANGLES}")
    if not (np.isfinite(v).all() and np.isfinite(n).all() and np.isfinite(t).all()):
        raise ContractError("Non-finite vertex data")
    pictures = [("BaseColor", texture_png), ("Surface", surface_png), ("Glow", glow_png)]
    pictures = [(kind, png) for kind, png in pictures if png is not None]
    if not all(png.startswith(b"\x89PNG\r\n\x1a\n") for _, png in pictures):
        raise ContractError("Texture must be PNG")
    index = f.astype(np.uint16) if len(v) <= 65535 else f
    blobs = [v.tobytes(), n.tobytes(), t.tobytes(), index.tobytes(),
             *(png for _, png in pictures)]
    targets = [34962, 34962, 34962, 34963, *(None for _ in pictures)]
    views, binary = [], b""
    for blob, target in zip(blobs, targets):
        view = {"buffer": 0, "byteOffset": len(binary), "byteLength": len(blob)}
        if target is not None:
            view["target"] = target
        views.append(view)
        binary += _pad(blob)
    slot = {kind: {"index": number} for number, (kind, _) in enumerate(pictures)}
    look: dict[str, Any] = {"baseColorTexture": slot["BaseColor"], "metallicFactor": 0.0,
                            "roughnessFactor": 0.85}
    if "Surface" in slot:
        look.update(metallicRoughnessTexture=slot["Surface"], metallicFactor=1.0,
                    roughnessFactor=1.0)
    material: dict[str, Any] = {"name": f"M_{name}", "pbrMetallicRoughness": look}
    if "Glow" in slot:
        material.update(emissiveTexture=slot["Glow"], emissiveFactor=[1.0, 1.0, 1.0])
    doc = {
        "asset": {"version": "2.0", "generator": "EchoCradle mesh_contract",
                  "extras": dict(extras)},
        "scene": 0, "scenes": [{"nodes": [0]}],
        "nodes": [{"mesh": 0, "name": name}],
        "meshes": [{"name": name, "primitives": [{
            "attributes": {"POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2},
            "indices": 3, "material": 0, "mode": 4}]}],
        "materials": [material],
        "textures": [{"source": number, "sampler": 0} for number in range(len(pictures))],
        "samplers": [{"magFilter": 9729, "minFilter": 9987, "wrapS": 33071, "wrapT": 33071}],
        "images": [{"bufferView": 4 + number, "mimeType": "image/png", "name": f"T_{name}_{kind}"}
                   for number, (kind, _) in enumerate(pictures)],
        "accessors": [
            {"bufferView": 0, "componentType": 5126, "count": len(v), "type": "VEC3",
             "min": v.min(axis=0).tolist(), "max": v.max(axis=0).tolist()},
            {"bufferView": 1, "componentType": 5126, "count": len(v), "type": "VEC3"},
            {"bufferView": 2, "componentType": 5126, "count": len(v), "type": "VEC2"},
            {"bufferView": 3, "componentType": 5123 if index.dtype == np.uint16 else 5125,
             "count": int(f.size), "type": "SCALAR"},
        ],
        "bufferViews": views,
        "buffers": [{"byteLength": len(binary)}],
    }
    text = _pad(json.dumps(doc, separators=(",", ":"), allow_nan=False).encode(), b" ")
    total = 12 + 8 + len(text) + 8 + len(binary)
    data = (struct.pack("<4sII", b"glTF", 2, total) + struct.pack("<I4s", len(text), b"JSON")
            + text + struct.pack("<I4s", len(binary), b"BIN\0") + binary)
    summary = check_glb(data)
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return summary


def _chunks(data: bytes) -> tuple[dict[str, Any], bytes]:
    if len(data) < 20 or struct.unpack_from("<4sII", data) != (b"glTF", 2, len(data)):
        raise ContractError("Invalid GLB header")
    size, kind = struct.unpack_from("<I4s", data, 12)
    if kind != b"JSON":
        raise ContractError("GLB must start with JSON")
    doc = json.loads(data[20:20 + size].decode("utf-8"))
    offset = 20 + size
    binary = b""
    if offset + 8 <= len(data):
        length, kind = struct.unpack_from("<I4s", data, offset)
        if kind != b"BIN\0":
            raise ContractError("Second GLB chunk must be BIN")
        binary = data[offset + 8:offset + 8 + length]
    return doc, binary


def _item(container: Any, key: str, index: Any) -> dict[str, Any]:
    """Strict glTF index: a non-bool int inside a list of objects (no negatives)."""
    items = container.get(key) if isinstance(container, dict) else None
    if (not isinstance(items, list) or type(index) is not int
            or not 0 <= index < len(items) or not isinstance(items[index], dict)):
        raise ContractError(f"Invalid {key} reference")
    return items[index]


def _accessor(doc: dict[str, Any], binary: bytes, index: Any, kind: str,
              components: tuple[int, ...]) -> tuple[array, int]:
    widths = {"SCALAR": 1, "VEC2": 2, "VEC3": 3}
    codes = {5126: "f", 5125: "I", 5123: "H"}
    accessor = _item(doc, "accessors", index)
    if accessor.get("type") != kind or accessor.get("componentType") not in components:
        raise ContractError(f"Unexpected accessor layout for {kind}")
    if (accessor.get("sparse") is not None or accessor.get("byteOffset", 0) != 0
            or accessor.get("normalized", False) is not False):
        raise ContractError("Sparse/offset/normalised accessors are not part of the contract")
    view = _item(doc, "bufferViews", accessor.get("bufferView"))
    if view.get("byteStride") is not None:
        raise ContractError("Interleaved views are not part of the contract")
    count, start, length = accessor.get("count"), view.get("byteOffset", 0), view.get(
        "byteLength")
    if any(type(value) is not int for value in (count, start, length)) or count <= 0:
        raise ContractError("Invalid accessor count or view range")
    values = array(codes[accessor["componentType"]])
    if values.itemsize != struct.calcsize(values.typecode):
        raise ContractError("Unsupported platform word size")
    size = values.itemsize * count * widths[kind]
    if start < 0 or size > length or start + size > len(binary):
        raise ContractError("Accessor exceeds its buffer view")
    values.frombytes(binary[start:start + size])
    if values.typecode == "f" and not all(map(math.isfinite, values)):
        raise ContractError(f"Non-finite {kind} accessor data")
    return values, count


def check_glb(data: bytes, *, pipeline_id: str | None = None) -> dict[str, Any]:
    """Verify geometry/texture/provenance of an already container-validated GLB.

    Untrusted worker output: every failure is a ContractError, never another type.
    """
    try:
        doc, binary = _chunks(data)
        asset = doc.get("asset") if isinstance(doc, dict) else None
        extras = asset.get("extras") if isinstance(asset, dict) else None
        if not isinstance(extras, dict) or tuple(extras) != _EXTRAS:
            raise ContractError("asset.extras must hold exactly the provenance fields")
        provenance(**{key: extras[key] for key in _EXTRAS[1:]})
        if extras["contract"] != CONTRACT:
            raise ContractError("Unknown mesh contract")
        if pipeline_id is not None and extras["pipeline_id"] != pipeline_id:
            raise ContractError("Provenance names a different pipeline")
        meshes = doc.get("meshes")
        if not isinstance(meshes, list) or len(meshes) != 1:
            raise ContractError("Expected exactly one mesh")
        primitives = _item(doc, "meshes", 0).get("primitives")
        if not isinstance(primitives, list) or len(primitives) != 1:
            raise ContractError("Expected exactly one mesh primitive")
        primitive = _item(doc["meshes"][0], "primitives", 0)
        attributes = primitive.get("attributes")
        if (not isinstance(attributes, dict) or primitive.get("mode", 4) != 4
                or "indices" not in primitive
                or not {"POSITION", "NORMAL", "TEXCOORD_0"} <= set(attributes)):
            raise ContractError("Primitive must be indexed triangles with normals and UVs")
        positions, vertex_count = _accessor(doc, binary, attributes["POSITION"], "VEC3",
                                            (5126,))
        indices, index_count = _accessor(doc, binary, primitive["indices"], "SCALAR",
                                         (5123, 5125))
        if index_count % 3 or index_count // 3 > MAX_TRIANGLES:
            raise ContractError(f"Triangle budget exceeded or invalid: {index_count / 3}")
        if max(indices) >= vertex_count:
            raise ContractError("Index out of range")
        for name, kind in (("NORMAL", "VEC3"), ("TEXCOORD_0", "VEC2")):
            if _accessor(doc, binary, attributes[name], kind, (5126,))[1] != vertex_count:
                raise ContractError(f"{name} count mismatch")
        low = [min(positions[axis::3]) for axis in range(3)]
        high = [max(positions[axis::3]) for axis in range(3)]
        declared = doc["accessors"][attributes["POSITION"]]
        for key, actual in (("min", low), ("max", high)):
            bound = declared.get(key)
            if (not isinstance(bound, list) or len(bound) != 3
                    or any(type(v) not in (int, float) or abs(v - a) > 1e-5
                           for v, a in zip(bound, actual))):
                raise ContractError(f"POSITION {key} missing or wrong")
        extent = max(h - l for h, l in zip(high, low))
        if (abs(extent - 1.0) > TOLERANCE or abs(low[1]) > TOLERANCE
                or abs(low[0] + high[0]) > 2 * TOLERANCE
                or abs(low[2] + high[2]) > 2 * TOLERANCE):
            raise ContractError("Mesh is not normalised (Y-up, centred X/Z, base 0, size 1)")
        material = _item(doc, "materials", primitive.get("material"))
        texture = material["pbrMetallicRoughness"]["baseColorTexture"]["index"]
        image = _item(doc, "images", _item(doc, "textures", texture).get("source"))
        if image.get("mimeType") != "image/png" or "bufferView" not in image:
            raise ContractError("Missing embedded PNG baseColor texture")
    except ContractError:
        raise
    except (AttributeError, KeyError, IndexError, TypeError, ValueError, OverflowError,
            RecursionError, struct.error) as exc:
        raise ContractError(f"Malformed contract GLB: {type(exc).__name__}") from exc
    return {"triangles": index_count // 3, "vertices": vertex_count,
            "bounds": [low, high], "provenance": extras}
