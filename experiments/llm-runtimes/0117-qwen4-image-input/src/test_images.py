"""Deterministic test PNGs (stdlib only): flat shapes plus a few words of block text.

``scene(width, height)`` draws a sky/ground backdrop, a red square, a blue circle,
a yellow triangle and the words ``ECHO CRADLE`` in black 5x7 block letters, so a
vision model has unambiguous content to name. ``render(...)`` draws a simpler
"Blender render" stand-in: a grey floor, a green cube and a caption.
"""

from __future__ import annotations

import struct
import zlib

_FONT = {
    "A": ("01110", "10001", "10001", "11111", "10001", "10001", "10001"),
    "B": ("11110", "10001", "10001", "11110", "10001", "10001", "11110"),
    "C": ("01110", "10001", "10000", "10000", "10000", "10001", "01110"),
    "D": ("11110", "10001", "10001", "10001", "10001", "10001", "11110"),
    "E": ("11111", "10000", "10000", "11110", "10000", "10000", "11111"),
    "F": ("11111", "10000", "10000", "11110", "10000", "10000", "10000"),
    "G": ("01110", "10001", "10000", "10111", "10001", "10001", "01111"),
    "H": ("10001", "10001", "10001", "11111", "10001", "10001", "10001"),
    "I": ("01110", "00100", "00100", "00100", "00100", "00100", "01110"),
    "K": ("10001", "10010", "10100", "11000", "10100", "10010", "10001"),
    "L": ("10000", "10000", "10000", "10000", "10000", "10000", "11111"),
    "M": ("10001", "11011", "10101", "10101", "10001", "10001", "10001"),
    "N": ("10001", "11001", "10101", "10011", "10001", "10001", "10001"),
    "O": ("01110", "10001", "10001", "10001", "10001", "10001", "01110"),
    "P": ("11110", "10001", "10001", "11110", "10000", "10000", "10000"),
    "R": ("11110", "10001", "10001", "11110", "10100", "10010", "10001"),
    "S": ("01111", "10000", "10000", "01110", "00001", "00001", "11110"),
    "T": ("11111", "00100", "00100", "00100", "00100", "00100", "00100"),
    "U": ("10001", "10001", "10001", "10001", "10001", "10001", "01110"),
    "W": ("10001", "10001", "10001", "10101", "10101", "10101", "01010"),
    "Y": ("10001", "10001", "01010", "00100", "00100", "00100", "00100"),
    "2": ("01110", "10001", "00001", "00010", "00100", "01000", "11111"),
    "7": ("11111", "00001", "00010", "00100", "01000", "01000", "01000"),
    " ": ("00000",) * 7,
}


class Canvas:
    def __init__(self, width: int, height: int, colour: tuple[int, int, int]) -> None:
        self.width, self.height = width, height
        self.rows = [bytearray(bytes(colour) * width) for _ in range(height)]

    def pixel(self, x: int, y: int, colour: tuple[int, int, int]) -> None:
        if 0 <= x < self.width and 0 <= y < self.height:
            self.rows[y][3 * x:3 * x + 3] = bytes(colour)

    def rect(self, x0: int, y0: int, x1: int, y1: int, colour: tuple[int, int, int]) -> None:
        x0, x1 = max(0, x0), min(self.width, x1)
        for y in range(max(0, y0), min(self.height, y1)):
            self.rows[y][3 * x0:3 * x1] = bytes(colour) * (x1 - x0)

    def circle(self, cx: int, cy: int, r: int, colour: tuple[int, int, int]) -> None:
        for y in range(cy - r, cy + r + 1):
            dx = int((r * r - (y - cy) ** 2) ** 0.5)
            self.rect(cx - dx, y, cx + dx + 1, y + 1, colour)

    def triangle(self, cx: int, top: int, base: int, half: int,
                 colour: tuple[int, int, int]) -> None:
        for y in range(top, base):
            dx = int(half * (y - top) / max(1, base - top))
            self.rect(cx - dx, y, cx + dx + 1, y + 1, colour)

    def text(self, x: int, y: int, words: str, scale: int, colour: tuple[int, int, int]) -> None:
        for index, char in enumerate(words.upper()):
            glyph = _FONT[char]
            for row, bits in enumerate(glyph):
                for column, bit in enumerate(bits):
                    if bit == "1":
                        gx = x + (index * 6 + column) * scale
                        self.rect(gx, y + row * scale, gx + scale, y + (row + 1) * scale, colour)

    def png(self) -> bytes:
        raw = b"".join(b"\x00" + bytes(row) for row in self.rows)

        def chunk(kind: bytes, data: bytes) -> bytes:
            return (struct.pack(">I", len(data)) + kind + data
                    + struct.pack(">I", zlib.crc32(kind + data) & 0xFFFFFFFF))

        header = struct.pack(">IIBBBBB", self.width, self.height, 8, 2, 0, 0, 0)
        return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header)
                + chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))


def scene(width: int = 1024, height: int = 768) -> bytes:
    """Shapes and the words ECHO CRADLE (scaled to the canvas)."""
    unit = min(width, height)
    canvas = Canvas(width, height, (200, 225, 250))
    canvas.rect(0, height * 2 // 3, width, height, (150, 200, 140))
    canvas.rect(width // 10, height // 3, width // 10 + unit // 4, height // 3 + unit // 4,
                (220, 30, 30))
    canvas.circle(width // 2, height // 2, unit // 8, (30, 60, 220))
    canvas.triangle(width * 4 // 5, height // 3, height // 3 + unit // 4, unit // 8,
                    (240, 210, 20))
    scale = max(1, width // 120)
    words = "ECHO CRADLE"
    canvas.text((width - len(words) * 6 * scale) // 2, height // 12, words, scale, (0, 0, 0))
    return canvas.png()


def render(width: int = 1024, height: int = 768) -> bytes:
    """A 'render' stand-in: grey floor, one green cube, caption RENDER 27."""
    canvas = Canvas(width, height, (40, 40, 48))
    canvas.rect(0, height * 3 // 5, width, height, (120, 120, 120))
    side = min(width, height) // 3
    x0, y0 = (width - side) // 2, height * 3 // 5 - side
    canvas.rect(x0, y0, x0 + side, y0 + side, (40, 170, 60))
    canvas.rect(x0 + side // 6, y0 - side // 6, x0 + side + side // 6, y0, (70, 210, 90))
    canvas.rect(x0 + side, y0 - side // 6, x0 + side + side // 6, y0 + side - side // 6,
                (25, 120, 40))
    scale = max(1, width // 160)
    canvas.text(width // 20, height // 20, "RENDER 27", scale, (255, 255, 255))
    return canvas.png()


if __name__ == "__main__":
    import sys
    from pathlib import Path

    target = Path(sys.argv[1] if len(sys.argv) > 1 else ".")
    target.mkdir(parents=True, exist_ok=True)
    (target / "scene.png").write_bytes(scene())
    (target / "render.png").write_bytes(render())
