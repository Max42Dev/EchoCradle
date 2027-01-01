"""Deterministic CPU placeholder visual backend for fast local gameplay.

Generates standards-compliant, self-contained PNG and GLB 2.0 containers (with
seeded colors, baked bitmap text labels on every box face, and 5 legacy motion
clips) in milliseconds on CPU using only the Python standard library. Never
touches the GPU or unloads resident language models.
"""

from __future__ import annotations

import hashlib
import json
import math
import re
import struct
import zlib
from collections.abc import Callable
from pathlib import Path
from typing import Any

from .visual import VisualCancelled, validate_visual

Stop = Callable[[], bool] | None

PLACEHOLDER_PIPELINES = {
    "image": "placeholder-image:cpu",
    "object_3d": "placeholder-object-box:cpu",
    "image_to_3d": "placeholder-box:cpu",
    "animation": "placeholder-motion:cpu",
}

# Compact 5x7 uppercase/digit/punctuation bitmap font (each row is a 5-bit mask).
_FONT_5X7: dict[str, tuple[int, ...]] = {
    " ": (0, 0, 0, 0, 0, 0, 0),
    "!": (4, 4, 4, 4, 4, 0, 4),
    '"': (10, 10, 0, 0, 0, 0, 0),
    "#": (10, 31, 10, 10, 31, 10, 0),
    "'": (4, 4, 0, 0, 0, 0, 0),
    "(": (2, 4, 8, 8, 8, 4, 2),
    ")": (8, 4, 2, 2, 2, 4, 8),
    "+": (0, 4, 4, 31, 4, 4, 0),
    ",": (0, 0, 0, 0, 4, 4, 8),
    "-": (0, 0, 0, 31, 0, 0, 0),
    ".": (0, 0, 0, 0, 0, 4, 4),
    "/": (1, 1, 2, 4, 8, 16, 16),
    ":": (0, 4, 4, 0, 4, 4, 0),
    "?": (14, 17, 1, 2, 4, 0, 4),
    "_": (0, 0, 0, 0, 0, 0, 31),
    "[": (14, 8, 8, 8, 8, 8, 14),
    "]": (14, 2, 2, 2, 2, 2, 14),
    "0": (14, 17, 19, 21, 25, 17, 14),
    "1": (4, 12, 4, 4, 4, 4, 14),
    "2": (14, 17, 1, 6, 8, 16, 31),
    "3": (31, 2, 4, 6, 1, 17, 14),
    "4": (2, 6, 10, 18, 31, 2, 2),
    "5": (31, 16, 30, 1, 1, 17, 14),
    "6": (6, 8, 16, 30, 17, 17, 14),
    "7": (31, 1, 2, 4, 8, 8, 8),
    "8": (14, 17, 17, 14, 17, 17, 14),
    "9": (14, 17, 17, 15, 1, 2, 12),
    "A": (14, 17, 17, 31, 17, 17, 17),
    "B": (30, 17, 17, 30, 17, 17, 30),
    "C": (14, 17, 16, 16, 16, 17, 14),
    "D": (28, 18, 17, 17, 17, 18, 28),
    "E": (31, 16, 16, 30, 16, 16, 31),
    "F": (31, 16, 16, 30, 16, 16, 16),
    "G": (14, 17, 16, 23, 17, 17, 15),
    "H": (17, 17, 17, 31, 17, 17, 17),
    "I": (14, 4, 4, 4, 4, 4, 14),
    "J": (7, 2, 2, 2, 2, 18, 12),
    "K": (17, 18, 20, 24, 20, 18, 17),
    "L": (16, 16, 16, 16, 16, 16, 31),
    "M": (17, 27, 21, 21, 17, 17, 17),
    "N": (17, 25, 21, 19, 17, 17, 17),
    "O": (14, 17, 17, 17, 17, 17, 14),
    "P": (30, 17, 17, 30, 16, 16, 16),
    "Q": (14, 17, 17, 17, 21, 18, 13),
    "R": (30, 17, 17, 30, 20, 18, 17),
    "S": (15, 16, 16, 14, 1, 1, 30),
    "T": (31, 4, 4, 4, 4, 4, 4),
    "U": (17, 17, 17, 17, 17, 17, 14),
    "V": (17, 17, 17, 17, 17, 10, 4),
    "W": (17, 17, 17, 21, 21, 27, 17),
    "X": (17, 17, 10, 4, 10, 17, 17),
    "Y": (17, 17, 10, 4, 4, 4, 4),
    "Z": (31, 1, 2, 4, 8, 16, 31),
}

_STOP_PREFIXES = (
    "full body character reference, single person, neutral background, front view.",
    "full body character reference",
    "character reference",
    "placeholder",
    "3d model of",
    "image of",
)


def _check_stop(should_stop: Stop) -> None:
    if should_stop is not None and should_stop():
        raise VisualCancelled("Visual generation cancelled")


def clean_label(text: str) -> str:
    """Extract a concise human-readable label from a prompt."""
    cleaned = re.sub(r"\s+", " ", (text or "").strip())
    lowered = cleaned.lower()
    for prefix in _STOP_PREFIXES:
        if lowered.startswith(prefix):
            cleaned = cleaned[len(prefix):].strip(" ,:-.")
            lowered = cleaned.lower()
    cleaned = re.sub(r"[^\x20-\x7E]", " ", cleaned)
    cleaned = re.sub(r"\s+", " ", cleaned).strip()
    return (cleaned or "OBJECT")[:72]


def _wrap_lines(label: str, max_cols: int = 12, max_lines: int = 4) -> list[str]:
    words = label.upper().split()
    if not words:
        return ["OBJECT"]
    lines: list[str] = []
    current = ""
    for word in words:
        while len(word) > max_cols:
            if current:
                lines.append(current)
                current = ""
                if len(lines) >= max_lines:
                    return lines
            lines.append(word[:max_cols])
            word = word[max_cols:]
            if len(lines) >= max_lines:
                return lines
        candidate = f"{current} {word}".strip() if current else word
        if len(candidate) <= max_cols:
            current = candidate
        else:
            if current:
                lines.append(current)
            current = word
            if len(lines) >= max_lines:
                return lines
    if current and len(lines) < max_lines:
        lines.append(current)
    return lines or ["OBJECT"]


def _palette_from_seed(label: str, seed: int) -> tuple[tuple[int, int, int], tuple[int, int, int]]:
    digest = hashlib.sha256(f"{label.lower()}:{seed}".encode("utf-8")).digest()
    hue = (int.from_bytes(digest[:2], "big") % 360) / 360.0
    sat = 0.58 + (digest[2] / 255.0) * 0.24
    val = 0.62 + (digest[3] / 255.0) * 0.22
    bg = _hsv_to_rgb(hue, sat, val)
    border = _hsv_to_rgb((hue + 0.08) % 1.0, min(0.92, sat + 0.12), max(0.28, val - 0.28))
    return bg, border


def _hsv_to_rgb(h: float, s: float, v: float) -> tuple[int, int, int]:
    i = int(h * 6.0)
    f = h * 6.0 - i
    p = v * (1.0 - s)
    q = v * (1.0 - f * s)
    t = v * (1.0 - (1.0 - f) * s)
    r, g, b = (
        (v, t, p),
        (q, v, p),
        (p, v, t),
        (p, q, v),
        (t, p, v),
        (v, p, q),
    )[i % 6]
    return int(round(r * 255)), int(round(g * 255)), int(round(b * 255))


def _png_chunk(kind: bytes, payload: bytes) -> bytes:
    crc = zlib.crc32(kind + payload) & 0xFFFFFFFF
    return struct.pack(">I4s", len(payload), kind) + payload + struct.pack(">I", crc)


def render_labeled_png(text: str, seed: int, size: int = 128) -> bytes:
    """Render a valid RGBA PNG with a colored box background, border, and crisp label."""
    label = clean_label(text)
    bg, border = _palette_from_seed(label, seed)
    luma = 0.299 * bg[0] + 0.587 * bg[1] + 0.114 * bg[2]
    fg = (20, 22, 28) if luma > 165 else (248, 250, 252)
    shadow = (240, 240, 245) if luma > 165 else (18, 20, 26)

    pixels = bytearray(size * size * 4)
    thickness = max(4, size // 20)
    for y in range(size):
        row_offset = y * size * 4
        for x in range(size):
            is_border = (
                x < thickness or x >= size - thickness
                or y < thickness or y >= size - thickness
            )
            stripe = ((x + y) // max(8, size // 12)) % 2 == 0
            if is_border:
                r, g, b = border
            elif stripe:
                r, g, b = bg
            else:
                r = max(0, bg[0] - 12)
                g = max(0, bg[1] - 12)
                b = max(0, bg[2] - 12)
            idx = row_offset + x * 4
            pixels[idx:idx + 4] = bytes((r, g, b, 255))

    scale = max(1, size // 84)
    char_w = 5 * scale
    char_h = 7 * scale
    gap_x = 1 * scale
    gap_y = 3 * scale
    usable = size - thickness * 4
    max_cols = max(6, usable // max(1, char_w + gap_x))
    lines = _wrap_lines(label, max_cols=max_cols, max_lines=4)
    total_h = len(lines) * char_h + max(0, len(lines) - 1) * gap_y
    start_y = max(thickness + 2, (size - total_h) // 2)

    def set_px(px: int, py: int, color: tuple[int, int, int]) -> None:
        if 0 <= px < size and 0 <= py < size:
            idx = (py * size + px) * 4
            pixels[idx:idx + 4] = bytes((color[0], color[1], color[2], 255))

    for line_idx, line in enumerate(lines):
        line_w = len(line) * char_w + max(0, len(line) - 1) * gap_x
        start_x = max(thickness + 2, (size - line_w) // 2)
        y0 = start_y + line_idx * (char_h + gap_y)
        for char_idx, ch in enumerate(line):
            glyph = _FONT_5X7.get(ch, _FONT_5X7["?"])
            x0 = start_x + char_idx * (char_w + gap_x)
            for gy, mask in enumerate(glyph):
                for gx in range(5):
                    if mask & (1 << (4 - gx)):
                        for sy in range(scale):
                            for sx in range(scale):
                                set_px(x0 + gx * scale + sx + 1, y0 + gy * scale + sy + 1, shadow)
                                set_px(x0 + gx * scale + sx, y0 + gy * scale + sy, fg)

    scanlines = bytearray()
    stride = size * 4
    for y in range(size):
        scanlines.append(0)  # Filter type 0 (None)
        scanlines.extend(pixels[y * stride:(y + 1) * stride])

    ihdr = struct.pack(">IIBBBBB", size, size, 8, 6, 0, 0, 0)
    meta_payload = b"EchoCradleLabel\x00" + label.encode("ascii", errors="replace")
    png = (
        b"\x89PNG\r\n\x1a\n"
        + _png_chunk(b"IHDR", ihdr)
        + _png_chunk(b"tEXt", meta_payload)
        + _png_chunk(b"IDAT", zlib.compress(bytes(scanlines), level=6))
        + _png_chunk(b"IEND", b"")
    )
    validate_visual(png, "image/png")
    return png


def _extract_png_label(png: bytes) -> str | None:
    if not png.startswith(b"\x89PNG\r\n\x1a\n"):
        return None
    offset = 8
    while offset + 12 <= len(png):
        size, kind = struct.unpack_from(">I4s", png, offset)
        end = offset + 12 + size
        if end > len(png):
            break
        if kind == b"tEXt":
            payload = png[offset + 8:end - 4]
            if payload.startswith(b"EchoCradleLabel\x00"):
                return payload[len(b"EchoCradleLabel\x00"):].decode("ascii", errors="replace")
        offset = end
    return None


def build_box_glb(
    texture_png: bytes,
    *,
    seed: int,
    z_up: bool = True,
    animated: bool = False,
) -> bytes:
    """Build a valid glTF 2.0 binary box textured on all 6 faces with optional clips."""
    validate_visual(texture_png, "image/png")
    hx, hy, hz = 0.42, 0.28, 0.72
    if not z_up:
        # Y-up standing box (width 0.84, height 1.44, depth 0.56), base at Y=0.
        faces = [
            # +Z front
            ((-hx, 0.0, hy), (hx, 0.0, hy), (hx, 2 * hz, hy), (-hx, 2 * hz, hy), (0.0, 0.0, 1.0)),
            # -Z back
            ((hx, 0.0, -hy), (-hx, 0.0, -hy), (-hx, 2 * hz, -hy), (hx, 2 * hz, -hy), (0.0, 0.0, -1.0)),
            # +X right
            ((hx, 0.0, hy), (hx, 0.0, -hy), (hx, 2 * hz, -hy), (hx, 2 * hz, hy), (1.0, 0.0, 0.0)),
            # -X left
            ((-hx, 0.0, -hy), (-hx, 0.0, hy), (-hx, 2 * hz, hy), (-hx, 2 * hz, -hy), (-1.0, 0.0, 0.0)),
            # +Y top
            ((-hx, 2 * hz, hy), (hx, 2 * hz, hy), (hx, 2 * hz, -hy), (-hx, 2 * hz, -hy), (0.0, 1.0, 0.0)),
            # -Y bottom
            ((-hx, 0.0, -hy), (hx, 0.0, -hy), (hx, 0.0, hy), (-hx, 0.0, hy), (0.0, -1.0, 0.0)),
        ]
    else:
        # Z-up standing box (matches TripoSR convention where Unity preview applies -90 X).
        faces = [
            # +Y front (becomes -Z facing camera after -90 X)
            ((hx, hy, 0.0), (-hx, hy, 0.0), (-hx, hy, 2 * hz), (hx, hy, 2 * hz), (0.0, 1.0, 0.0)),
            # -Y back
            ((-hx, -hy, 0.0), (hx, -hy, 0.0), (hx, -hy, 2 * hz), (-hx, -hy, 2 * hz), (0.0, -1.0, 0.0)),
            # +X right
            ((hx, -hy, 0.0), (hx, hy, 0.0), (hx, hy, 2 * hz), (hx, -hy, 2 * hz), (1.0, 0.0, 0.0)),
            # -X left
            ((-hx, hy, 0.0), (-hx, -hy, 0.0), (-hx, -hy, 2 * hz), (-hx, hy, 2 * hz), (-1.0, 0.0, 0.0)),
            # +Z top
            ((-hx, -hy, 2 * hz), (hx, -hy, 2 * hz), (hx, hy, 2 * hz), (-hx, hy, 2 * hz), (0.0, 0.0, 1.0)),
            # -Z bottom
            ((-hx, hy, 0.0), (hx, hy, 0.0), (hx, -hy, 0.0), (-hx, -hy, 0.0), (0.0, 0.0, -1.0)),
        ]

    positions: list[tuple[float, float, float]] = []
    normals: list[tuple[float, float, float]] = []
    uvs: list[tuple[float, float]] = []
    indices: list[int] = []
    face_uvs = ((0.0, 1.0), (1.0, 1.0), (1.0, 0.0), (0.0, 0.0))

    for p0, p1, p2, p3, normal in faces:
        base = len(positions)
        positions.extend((p0, p1, p2, p3))
        normals.extend((normal, normal, normal, normal))
        uvs.extend(face_uvs)
        indices.extend((base, base + 1, base + 2, base, base + 2, base + 3))

    pos_min = [min(p[i] for p in positions) for i in range(3)]
    pos_max = [max(p[i] for p in positions) for i in range(3)]

    bin_data = bytearray()
    buffer_views: list[dict[str, Any]] = []
    accessors: list[dict[str, Any]] = []

    def add_view(raw: bytes, *, target: int | None = None) -> int:
        while len(bin_data) % 4:
            bin_data.append(0)
        offset = len(bin_data)
        bin_data.extend(raw)
        entry: dict[str, Any] = {"buffer": 0, "byteOffset": offset, "byteLength": len(raw)}
        if target is not None:
            entry["target"] = target
        buffer_views.append(entry)
        return len(buffer_views) - 1

    def add_accessor(
        view_idx: int,
        component_type: int,
        count: int,
        kind: str,
        *,
        minimum: list[float] | None = None,
        maximum: list[float] | None = None,
    ) -> int:
        entry: dict[str, Any] = {
            "bufferView": view_idx,
            "componentType": component_type,
            "count": count,
            "type": kind,
        }
        if minimum is not None:
            entry["min"] = minimum
        if maximum is not None:
            entry["max"] = maximum
        accessors.append(entry)
        return len(accessors) - 1

    pos_bytes = b"".join(struct.pack("<3f", *p) for p in positions)
    norm_bytes = b"".join(struct.pack("<3f", *n) for n in normals)
    uv_bytes = b"".join(struct.pack("<2f", *u) for u in uvs)
    idx_bytes = b"".join(struct.pack("<H", idx) for idx in indices)

    pos_acc = add_accessor(
        add_view(pos_bytes, target=34962), 5126, len(positions), "VEC3",
        minimum=pos_min, maximum=pos_max,
    )
    norm_acc = add_accessor(add_view(norm_bytes, target=34962), 5126, len(normals), "VEC3")
    uv_acc = add_accessor(add_view(uv_bytes, target=34962), 5126, len(uvs), "VEC2")
    idx_acc = add_accessor(
        add_view(idx_bytes, target=34963), 5123, len(indices), "SCALAR",
        minimum=[0], maximum=[len(positions) - 1],
    )
    img_view = add_view(texture_png)

    animations: list[dict[str, Any]] = []
    if animated:
        times = [0.0, 0.25, 0.5, 0.75, 1.0]
        time_bytes = b"".join(struct.pack("<f", t) for t in times)
        time_acc = add_accessor(
            add_view(time_bytes), 5126, len(times), "SCALAR",
            minimum=[times[0]], maximum=[times[-1]],
        )

        def quat_y(deg: float) -> tuple[float, float, float, float]:
            rad = math.radians(deg) * 0.5
            return (0.0, math.sin(rad), 0.0, math.cos(rad))

        def quat_x(deg: float) -> tuple[float, float, float, float]:
            rad = math.radians(deg) * 0.5
            return (math.sin(rad), 0.0, 0.0, math.cos(rad))

        clip_specs = [
            (
                "Idle",
                [(0.0, 0.0, 0.0), (0.0, 0.04, 0.0), (0.0, 0.0, 0.0), (0.0, 0.04, 0.0), (0.0, 0.0, 0.0)],
                [quat_y(0.0), quat_y(3.0), quat_y(0.0), quat_y(-3.0), quat_y(0.0)],
            ),
            (
                "Walk",
                [(0.0, 0.0, 0.0), (-0.04, 0.07, 0.0), (0.0, 0.0, 0.0), (0.04, 0.07, 0.0), (0.0, 0.0, 0.0)],
                [quat_y(0.0), quat_y(8.0), quat_y(0.0), quat_y(-8.0), quat_y(0.0)],
            ),
            (
                "Run",
                [(0.0, 0.0, 0.0), (-0.06, 0.14, 0.04), (0.0, 0.02, 0.0), (0.06, 0.14, 0.04), (0.0, 0.0, 0.0)],
                [quat_x(10.0), quat_x(14.0), quat_x(10.0), quat_x(14.0), quat_x(10.0)],
            ),
            (
                "Jump",
                [(0.0, 0.0, 0.0), (0.0, 0.36, 0.0), (0.0, 0.52, 0.0), (0.0, 0.22, 0.0), (0.0, 0.0, 0.0)],
                [quat_x(0.0), quat_x(-8.0), quat_x(0.0), quat_x(6.0), quat_x(0.0)],
            ),
            (
                "Attack",
                [(0.0, 0.0, 0.0), (0.0, 0.04, -0.08), (0.0, 0.08, 0.24), (0.0, 0.02, 0.06), (0.0, 0.0, 0.0)],
                [quat_x(0.0), quat_x(-14.0), quat_x(22.0), quat_x(6.0), quat_x(0.0)],
            ),
        ]
        for clip_name, translations, rotations in clip_specs:
            trans_bytes = b"".join(struct.pack("<3f", *v) for v in translations)
            rot_bytes = b"".join(struct.pack("<4f", *q) for q in rotations)
            trans_acc = add_accessor(add_view(trans_bytes), 5126, len(translations), "VEC3")
            rot_acc = add_accessor(add_view(rot_bytes), 5126, len(rotations), "VEC4")
            animations.append({
                "name": clip_name,
                "samplers": [
                    {"input": time_acc, "interpolation": "LINEAR", "output": trans_acc},
                    {"input": time_acc, "interpolation": "LINEAR", "output": rot_acc},
                ],
                "channels": [
                    {"sampler": 0, "target": {"node": 0, "path": "translation"}},
                    {"sampler": 1, "target": {"node": 0, "path": "rotation"}},
                ],
            })

    doc: dict[str, Any] = {
        "asset": {
            "version": "2.0",
            "generator": f"EchoCradle PlaceholderBox seed={seed}",
        },
        "scene": 0,
        "scenes": [{"nodes": [0]}],
        "nodes": [{"name": "PlaceholderBox", "mesh": 0}],
        "meshes": [{
            "name": "BoxMesh",
            "primitives": [{
                "attributes": {
                    "POSITION": pos_acc,
                    "NORMAL": norm_acc,
                    "TEXCOORD_0": uv_acc,
                },
                "indices": idx_acc,
                "material": 0,
            }],
        }],
        "materials": [{
            "name": "BoxMaterial",
            "doubleSided": False,
            "pbrMetallicRoughness": {
                "baseColorTexture": {"index": 0},
                "metallicFactor": 0.05,
                "roughnessFactor": 0.85,
            },
        }],
        "textures": [{"sampler": 0, "source": 0}],
        "samplers": [{
            "magFilter": 9728,  # NEAREST so pixel font stays razor-sharp
            "minFilter": 9729,  # LINEAR
            "wrapS": 33071,
            "wrapT": 33071,
        }],
        "images": [{"bufferView": img_view, "mimeType": "image/png"}],
        "buffers": [{"byteLength": len(bin_data)}],
        "bufferViews": buffer_views,
        "accessors": accessors,
    }
    if animations:
        doc["animations"] = animations

    json_bytes = json.dumps(doc, separators=(",", ":"), allow_nan=False).encode("utf-8")
    while len(json_bytes) % 4:
        json_bytes += b" "
    while len(bin_data) % 4:
        bin_data.append(0)

    total_length = 12 + 8 + len(json_bytes) + 8 + len(bin_data)
    glb = (
        struct.pack("<4sII", b"glTF", 2, total_length)
        + struct.pack("<I4s", len(json_bytes), b"JSON")
        + json_bytes
        + struct.pack("<I4s", len(bin_data), b"BIN\0")
        + bytes(bin_data)
    )
    validate_visual(glb, "model/gltf-binary")
    return glb


def extract_embedded_png(glb_bytes: bytes) -> bytes | None:
    """Recover the embedded PNG texture from an input GLB so labels survive animation."""
    doc = validate_visual_doc(glb_bytes)
    images = doc.get("images") or []
    views = doc.get("bufferViews") or []
    if not images or not views:
        return None
    view = views[images[0]["bufferView"]]
    json_len = struct.unpack_from("<I", glb_bytes, 12)[0]
    bin_start = 20 + json_len + 8
    start = int(view.get("byteOffset", 0))
    length = int(view["byteLength"])
    candidate = glb_bytes[bin_start + start:bin_start + start + length]
    validate_visual(candidate, "image/png")
    return candidate


def validate_visual_doc(glb_bytes: bytes) -> dict[str, Any]:
    validate_visual(glb_bytes, "model/gltf-binary")
    json_len = struct.unpack_from("<I", glb_bytes, 12)[0]
    return json.loads(glb_bytes[20:20 + json_len].decode("utf-8"))


class PlaceholderVisualBackend:
    """Instant CPU mockup backend compatible with VisualBackend's interface."""

    is_placeholder = True

    def __init__(self) -> None:
        self.config_path = Path(__file__).resolve()

    def pipeline_availability(self, stage: str, pipeline_id: str, *,
                              pins: bool = True) -> dict[str, Any]:
        return {"available": True, "reasons": []}

    def availability(self) -> dict[str, dict[str, Any]]:
        return {pipeline: {"available": True, "reasons": []}
                for pipeline in PLACEHOLDER_PIPELINES.values()}

    def generate_image(
        self,
        text: str,
        output: Path,
        *,
        seed: int,
        pipeline_id: str,
        negative_prompt: str = "",
        pose: str | None = None,
        frame: str | None = None,
        should_stop: Stop = None,
    ) -> Path:
        _ = negative_prompt, pose, frame
        _check_stop(should_stop)
        png = render_labeled_png(text, seed=seed, size=128)
        _check_stop(should_stop)
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_bytes(png)
        return output

    def generate_3d(
        self,
        image: Path,
        output: Path,
        *,
        seed: int,
        pipeline_id: str,
        should_stop: Stop = None,
    ) -> Path:
        _check_stop(should_stop)
        raw_png = Path(image).read_bytes()
        validate_visual(raw_png, "image/png")
        glb = build_box_glb(raw_png, seed=seed, z_up=True, animated=False)
        _check_stop(should_stop)
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_bytes(glb)
        return output

    def animate_3d(
        self,
        mesh: Path,
        output: Path,
        *,
        seed: int,
        pipeline_id: str,
        should_stop: Stop = None,
    ) -> Path:
        _check_stop(should_stop)
        raw_glb = Path(mesh).read_bytes()
        texture = extract_embedded_png(raw_glb)
        if texture is None:
            texture = render_labeled_png("CHARACTER", seed=seed, size=128)
        animated = build_box_glb(texture, seed=seed, z_up=False, animated=True)
        _check_stop(should_stop)
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_bytes(animated)
        return output
