"""Menu frames: the drawn shape a picture starts from, and the cut that frees its text area.

The image model repaints the shape in the asked style (image-to-image). It also decorates the
middle, so the middle is never taken from the picture: the drawn shape decides what stays.
A finished frame is an RGBA picture with a transparent outside and a transparent middle for
text. The left half is mirrored to the right, so an edge can be repeated along a wide menu.

The sizes are a contract with the game (``MenuSkin.cs``): a ``panel`` is 480x480 with its
middle starting 60 pixels inside, a ``button`` is 496x176 with 42 pixels.
"""
from __future__ import annotations

from dataclasses import dataclass
from typing import Any

#: Share of the steps that repaint the shape: more, and the frame loses its even width.
FRAME_STRENGTH = 0.65
#: The background the shape is drawn on; the outside is found by its brightness.
BACKGROUND = 222


@dataclass(frozen=True)
class Frame:
    """Boxes are (left, top, right, bottom) in the 512 pixel picture."""

    crop: tuple[int, int, int, int]
    outer: tuple[int, int, int, int]
    middle: tuple[int, int, int, int]
    radius: int
    knobs: int  #: Radius of the corner ornaments; 0 = none.


FRAMES = {
    "panel": Frame((16, 16, 496, 496), (24, 24, 488, 488), (76, 76, 436, 436), 28, 44),
    "button": Frame((8, 168, 504, 344), (16, 176, 496, 336), (50, 210, 462, 302), 30, 0),
}


def _grow(box: tuple[int, int, int, int], by: int) -> tuple[int, int, int, int]:
    return box[0] - by, box[1] - by, box[2] + by, box[3] + by


def draw(name: str, size: int, seed: int) -> Any:
    """The shape on white, with a little noise so the model has something to work on."""
    import numpy as np
    from PIL import Image, ImageDraw

    frame, scale = FRAMES[name], size * 4 / 512  # Drawn four times larger, then smoothed.
    image = Image.new("RGB", (size * 4, size * 4), "white")
    pen = ImageDraw.Draw(image)

    def box(edges: tuple[int, int, int, int], radius: int, fill: tuple[int, int, int]) -> None:
        pen.rounded_rectangle([edge * scale for edge in edges], radius * scale, fill=fill)

    dark, rail = (70, 62, 56), (165, 145, 120)
    box(frame.outer, frame.radius, dark)
    box(_grow(frame.outer, -8), frame.radius - 4, rail)
    box(_grow(frame.middle, 10), 12, (95, 82, 70))
    box(frame.middle, 8, (38, 36, 38))
    if frame.knobs:
        left, top, right, bottom = _grow(frame.outer, -36)
        for x, y in ((left, top), (right, top), (left, bottom), (right, bottom)):
            for radius, fill in ((frame.knobs, dark), (frame.knobs - 8, (185, 165, 135))):
                pen.ellipse([edge * scale for edge in _grow((x, y, x, y), radius)], fill=fill)
    pixels = np.asarray(image.resize((size, size), Image.LANCZOS), dtype=np.float32)
    noise = np.random.default_rng(seed).normal(0, 14, (size, size, 1))
    return Image.fromarray(np.clip(pixels + noise, 0, 255).astype(np.uint8))


def cut(name: str, picture: Any) -> Any:
    """The painted frame as RGBA: outside and middle transparent, left half mirrored."""
    import numpy as np
    from PIL import Image, ImageDraw, ImageFilter
    from scipy import ndimage

    frame = FRAMES[name]
    if picture.size != (512, 512):
        raise ValueError("A frame is cut from a 512x512 picture")
    rgb = np.array(picture.convert("RGB"))
    # Outside: what is bright and connected to the picture's edge. Ornaments that reach over
    # the drawn shape stay; the shape itself always stays, even where it is painted white.
    labels, _ = ndimage.label(rgb.min(axis=2) >= BACKGROUND)
    edge = np.unique(np.concatenate([labels[0], labels[-1], labels[:, 0], labels[:, -1]]))
    visible = ~np.isin(labels, edge[edge > 0])

    def mask(box: tuple[int, int, int, int], radius: int) -> Any:
        image = Image.new("L", picture.size, 0)
        ImageDraw.Draw(image).rounded_rectangle(box, radius, fill=255)
        return np.asarray(image) > 0

    visible |= mask(_grow(frame.outer, -8), frame.radius)
    parts, count = ndimage.label(visible)
    if count > 1:  # Loose specks on the background are not part of the frame.
        visible = parts == np.bincount(parts.ravel())[1:].argmax() + 1
    visible &= ~mask(frame.middle, 8)
    alpha = Image.fromarray((visible * 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(0.8))
    result = np.dstack([rgb, np.asarray(alpha)])
    left, top, right, bottom = frame.middle  # The blur must not leave a veil over the text.
    result[top + 3:bottom - 3, left + 3:right - 3, 3] = 0
    result[:, 256:] = result[:, 255::-1]
    return Image.fromarray(result).crop(frame.crop)
