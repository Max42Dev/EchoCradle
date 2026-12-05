"""Re-encode results/scene.png as JPEG (baseline, progressive) and WebP (lossy, lossless).

Needs Pillow, which the repo venv does not have; run it with any Python that has
it, e.g. the cached visual-worker venv (read-only use):

    & "$env:LOCALAPPDATA\\EchoCradle\\cache\\0110-workers\\venv\\Scripts\\python.exe" -I `
        src\\make_formats.py results
"""

from __future__ import annotations

import sys
from pathlib import Path

from PIL import Image

target = Path(sys.argv[1] if len(sys.argv) > 1 else "results")
image = Image.open(target / "scene.png").convert("RGB")
image.save(target / "scene.jpg", "JPEG", quality=85)
image.save(target / "scene_progressive.jpg", "JPEG", quality=85, progressive=True)
image.save(target / "scene_lossy.webp", "WEBP", quality=80)
image.save(target / "scene_lossless.webp", "WEBP", lossless=True)
