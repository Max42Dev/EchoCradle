"""Bake an albedo texture by projecting the single reference image onto a mesh (MVP).

Image-to-3D models such as TripoSG return geometry in a *canonical* frame
(front = +Z, up = +Y), not in the camera frame of the reference picture. A
three-quarter reference therefore needs its view recovered before projection:

1. ``fit_camera`` searches an orthographic camera (yaw within the front
   hemisphere, modest pitch) whose mesh silhouette best matches the cut-out
   mask (bounding-box normalised IoU with an aspect-ratio penalty). Limiting yaw
   to +/-90 degrees is the prior that resolves the front/back silhouette mirror.
2. ``bake`` rasterises the UV layout; each texel gets a surface point/normal.
   * Visible from the fitted camera (depth test, front-facing): reference colour.
   * Otherwise, its X-mirrored point (-x, y, z) when that is visible: the
     canonical frame is near-symmetric for most props, so the hidden side copies
     the seen side.
   * Otherwise (back, bottom, deep cavities): the colour at the same projected
     position in a strongly blurred reference, i.e. the local material colour
     without duplicating sharp front details.
   Blends are weighted by how directly the surface faces the camera. Reference
   colours are extended beyond the mask edge (nearest-colour), so small silhouette
   misfits never sample the background, and unused texels get nearest-colour
   gutter fill. Lighting baked into the reference stays in the texture.

All functions are NumPy/SciPy only and deterministic for a given input.
"""
from __future__ import annotations

from typing import Any

import numpy as np

YAW_RANGE = (-90.0, 90.0)
PITCH_RANGE = (-15.0, 45.0)


def rotation(yaw_deg: float, pitch_deg: float) -> np.ndarray:
    """World->camera rotation; camera looks along -Z, positive pitch looks down."""
    yaw, pitch = np.radians(yaw_deg), np.radians(pitch_deg)
    cy, sy, cp, sp = np.cos(yaw), np.sin(yaw), np.cos(pitch), np.sin(pitch)
    ry = np.array([[cy, 0, sy], [0, 1, 0], [-sy, 0, cy]])
    rx = np.array([[1, 0, 0], [0, cp, -sp], [0, sp, cp]])
    return rx @ ry


def rasterize(xy: np.ndarray, depth: np.ndarray, faces: np.ndarray, width: int,
              height: int) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Z-buffer rasteriser (pixel centres, larger depth = closer).

    Returns ``(face_id, barycentric, depth)``; ``face_id`` is -1 where empty.
    """
    face_id = np.full((height, width), -1, dtype=np.int64)
    bary = np.zeros((height, width, 3), dtype=np.float64)
    zbuf = np.full((height, width), -np.inf, dtype=np.float64)
    tri = xy[faces]
    tz = depth[faces]
    lo = np.floor(tri.min(axis=1) - 0.5).astype(np.int64)
    hi = np.ceil(tri.max(axis=1) - 0.5).astype(np.int64)
    lo = np.maximum(lo, 0)
    hi[:, 0] = np.minimum(hi[:, 0], width - 1)
    hi[:, 1] = np.minimum(hi[:, 1], height - 1)
    for index in np.nonzero((hi >= lo).all(axis=1))[0]:
        (ax, ay), (bx, by), (cx, cy) = tri[index]
        area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
        if abs(area) < 1e-12:
            continue
        xs = np.arange(lo[index, 0], hi[index, 0] + 1) + 0.5
        ys = np.arange(lo[index, 1], hi[index, 1] + 1) + 0.5
        px, py = np.meshgrid(xs, ys)
        w0 = ((bx - px) * (cy - py) - (by - py) * (cx - px)) / area
        w1 = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) / area
        w2 = 1.0 - w0 - w1
        inside = (w0 >= -1e-9) & (w1 >= -1e-9) & (w2 >= -1e-9)
        if not inside.any():
            continue
        z = w0 * tz[index, 0] + w1 * tz[index, 1] + w2 * tz[index, 2]
        rows = slice(lo[index, 1], hi[index, 1] + 1)
        cols = slice(lo[index, 0], hi[index, 0] + 1)
        closer = inside & (z > zbuf[rows, cols])
        if not closer.any():
            continue
        zbuf[rows, cols][closer] = z[closer]
        face_id[rows, cols][closer] = index
        bary[rows, cols][closer] = np.stack([w0, w1, w2], axis=-1)[closer]
    return face_id, bary, zbuf


def sample_surface(vertices: np.ndarray, faces: np.ndarray, count: int,
                   seed: int) -> np.ndarray:
    """Deterministic area-weighted surface samples."""
    rng = np.random.default_rng(seed)
    tri = vertices[faces]
    area = np.linalg.norm(np.cross(tri[:, 1] - tri[:, 0], tri[:, 2] - tri[:, 0]), axis=1)
    chosen = rng.choice(len(faces), size=count, p=area / area.sum())
    r1, r2 = rng.random(count), rng.random(count)
    root = np.sqrt(r1)
    a, b, c = 1 - root, root * (1 - r2), root * r2
    t = tri[chosen]
    return a[:, None] * t[:, 0] + b[:, None] * t[:, 1] + c[:, None] * t[:, 2]


def _bbox(mask: np.ndarray) -> tuple[int, int, int, int]:
    rows, cols = np.nonzero(mask)
    if not len(rows):
        raise ValueError("Empty foreground mask")
    return int(cols.min()), int(rows.min()), int(cols.max()) + 1, int(rows.max()) + 1


def _silhouette(points: np.ndarray, grid: int) -> tuple[np.ndarray, float]:
    from scipy import ndimage

    low, high = points.min(axis=0), points.max(axis=0)
    span = np.maximum(high - low, 1e-9)
    ix = np.clip(((points[:, 0] - low[0]) / span[0] * grid).astype(int), 0, grid - 1)
    iy = np.clip(((high[1] - points[:, 1]) / span[1] * grid).astype(int), 0, grid - 1)
    image = np.zeros((grid, grid), dtype=bool)
    image[iy, ix] = True
    image = ndimage.binary_closing(image, iterations=2, border_value=0)
    return ndimage.binary_fill_holes(image), float(span[0] / span[1])


def fit_camera(vertices: np.ndarray, faces: np.ndarray, mask: np.ndarray, *,
               seed: int = 0, grid: int = 96) -> dict[str, Any]:
    """Coarse-to-fine silhouette search for the reference view (see module doc)."""
    from PIL import Image
    from scipy import ndimage

    x0, y0, x1, y1 = _bbox(mask)
    target = np.asarray(Image.fromarray(mask[y0:y1, x0:x1].astype(np.uint8) * 255).resize(
        (grid, grid), Image.NEAREST)) > 127
    target = ndimage.binary_fill_holes(target)
    target_aspect = (x1 - x0) / (y1 - y0)
    points = sample_surface(vertices, faces, 60_000, seed)

    def score(yaw: float, pitch: float) -> tuple[float, float]:
        projected = points @ rotation(yaw, pitch).T
        silhouette, aspect = _silhouette(projected[:, :2], grid)
        union = np.logical_or(silhouette, target).sum()
        iou = float(np.logical_and(silhouette, target).sum() / max(union, 1))
        return iou - 0.5 * abs(np.log(aspect / target_aspect)), iou

    def search(yaws: np.ndarray, pitches: np.ndarray) -> tuple[float, float, float, float]:
        best = (-np.inf, 0.0, 0.0, 0.0)
        for yaw in yaws:
            for pitch in pitches:
                value, iou = score(float(yaw), float(pitch))
                if value > best[0]:
                    best = (value, iou, float(yaw), float(pitch))
        return best

    coarse = search(np.arange(YAW_RANGE[0], YAW_RANGE[1] + 1e-6, 7.5),
                    np.arange(PITCH_RANGE[0], PITCH_RANGE[1] + 1e-6, 7.5))
    _, _, yaw, pitch = coarse
    fine = search(np.clip(np.arange(yaw - 6, yaw + 6.01, 1.5), *YAW_RANGE),
                  np.clip(np.arange(pitch - 6, pitch + 6.01, 2.0), *PITCH_RANGE))
    value, iou, yaw, pitch = max(coarse, fine)
    return {"yaw_deg": yaw, "pitch_deg": pitch, "silhouette_iou": iou, "score": value,
            "mask_bbox": [x0, y0, x1, y1]}


class _Projector:
    """Maps world points into reference-image pixels for a fitted camera."""

    def __init__(self, vertices: np.ndarray, camera: dict[str, Any]) -> None:
        self.rotation = rotation(camera["yaw_deg"], camera["pitch_deg"])
        projected = vertices @ self.rotation.T
        self.low = projected[:, :2].min(axis=0)
        self.span = np.maximum(projected[:, :2].max(axis=0) - self.low, 1e-9)
        x0, y0, x1, y1 = camera["mask_bbox"]
        self.origin = np.array([x0, y0], dtype=np.float64)
        self.size = np.array([x1 - x0, y1 - y0], dtype=np.float64)

    def __call__(self, points: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        camera = points @ self.rotation.T
        unit = (camera[:, :2] - self.low) / self.span
        unit[:, 1] = 1.0 - unit[:, 1]
        return self.origin + unit * self.size, camera[:, 2]

    def facing(self, normals: np.ndarray) -> np.ndarray:
        return (normals @ self.rotation.T)[:, 2]


def _extend_colours(rgb: np.ndarray, mask: np.ndarray) -> np.ndarray:
    """Replace background (and a 2 px edge halo) with the nearest object colour."""
    from scipy import ndimage

    core = ndimage.binary_erosion(mask, iterations=2)
    if not core.any():
        core = mask
    _, (rows, cols) = ndimage.distance_transform_edt(~core, return_indices=True)
    return rgb[rows, cols]


def _bilinear(image: np.ndarray, xy: np.ndarray) -> np.ndarray:
    height, width = image.shape[:2]
    x = np.clip(xy[:, 0] - 0.5, 0, width - 1.001)
    y = np.clip(xy[:, 1] - 0.5, 0, height - 1.001)
    x0, y0 = np.floor(x).astype(int), np.floor(y).astype(int)
    fx, fy = (x - x0)[:, None], (y - y0)[:, None]
    top = image[y0, x0] * (1 - fx) + image[y0, x0 + 1] * fx
    bottom = image[y0 + 1, x0] * (1 - fx) + image[y0 + 1, x0 + 1] * fx
    return top * (1 - fy) + bottom * fy


def bake(vertices: np.ndarray, normals: np.ndarray, faces: np.ndarray, uvs: np.ndarray,
         rgb: np.ndarray, mask: np.ndarray, camera: dict[str, Any],
         size: int = 1024) -> tuple[np.ndarray, dict[str, float]]:
    """Return an (size, size, 3) uint8 albedo for UVs in glTF convention (v down)."""
    from scipy import ndimage

    if rgb.shape[:2] != mask.shape or rgb.ndim != 3:
        raise ValueError("Reference image and mask disagree")
    project = _Projector(vertices, camera)
    colour = _extend_colours(rgb.astype(np.float64) / 255.0, mask)
    x0, y0, x1, y1 = camera["mask_bbox"]
    sigma = 0.06 * max(x1 - x0, y1 - y0)
    blurred = np.stack([ndimage.gaussian_filter(colour[..., c], sigma) for c in range(3)],
                       axis=-1)

    # Depth from the fitted camera, in reference-image pixels.
    height, width = mask.shape
    xy, depth = project(vertices)
    _, _, zbuf = rasterize(xy, depth, faces, width, height)
    extent = float((vertices.max(axis=0) - vertices.min(axis=0)).max())
    epsilon = 0.015 * extent

    # Surface point/normal per texel.
    face_id, bary, _ = rasterize(uvs * size, np.zeros(len(uvs)), faces, size, size)
    covered = face_id >= 0
    ids, weights = face_id[covered], bary[covered]
    corners = faces[ids]
    points = np.einsum("nk,nkd->nd", weights, vertices[corners])
    texel_normals = np.einsum("nk,nkd->nd", weights, normals[corners])
    texel_normals /= np.maximum(np.linalg.norm(texel_normals, axis=1, keepdims=True), 1e-12)

    # 3x3 max of the depth buffer tolerates rasterisation gaps at silhouettes.
    front = ndimage.maximum_filter(zbuf, size=3)

    def visibility(p: np.ndarray, n: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        pixel, z = project(p)
        col = np.clip(pixel[:, 0].astype(int), 0, width - 1)
        row = np.clip(pixel[:, 1].astype(int), 0, height - 1)
        nearest = front[row, col]
        seen = (z >= nearest - epsilon) & np.isfinite(nearest)
        weight = np.clip((project.facing(n) - 0.1) / 0.3, 0.0, 1.0) * seen
        return weight, pixel

    direct_w, direct_px = visibility(points, texel_normals)
    mirror = points * np.array([-1.0, 1.0, 1.0])
    mirror_n = texel_normals * np.array([-1.0, 1.0, 1.0])
    mirror_w, mirror_px = visibility(mirror, mirror_n)
    fallback = _bilinear(blurred, direct_px)
    hidden = mirror_w[:, None] * _bilinear(colour, mirror_px) + (1 - mirror_w[:, None]) * fallback
    texel = direct_w[:, None] * _bilinear(colour, direct_px) + (1 - direct_w[:, None]) * hidden

    texture = np.zeros((size, size, 3), dtype=np.float64)
    texture[covered] = texel
    if not covered.all():
        _, (rows, cols) = ndimage.distance_transform_edt(~covered, return_indices=True)
        texture = texture[rows, cols]
    stats = {"uv_coverage": float(covered.mean()),
             "direct_fraction": float((direct_w > 0.5).mean()),
             "mirror_fraction": float(((direct_w <= 0.5) & (mirror_w > 0.5)).mean()),
             "fallback_fraction": float(((direct_w <= 0.5) & (mirror_w <= 0.5)).mean())}
    return (np.clip(texture, 0, 1) * 255 + 0.5).astype(np.uint8), stats
