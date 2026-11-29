"""Shared object cut-out for packaged image-to-3D workers (runs in the worker interpreter).

A valid input alpha is reused; otherwise BiRefNet (MIT, ``ZhengPeng7/BiRefNet``,
pinned remote code read before use, local snapshot only) predicts it. Resident
workers load the network once (``load_birefnet``) and keep it beside their model. The binary
object mask keeps the largest component plus non-trivial parts.
"""
from __future__ import annotations

import gc
from pathlib import Path
from typing import Any


def valid_alpha(alpha: Any) -> bool:
    """TripoSG heuristic: at least 1 % fully transparent and 1 % opaque pixels."""
    total = alpha.size * 0.01
    return (alpha <= 12).sum() >= total and (alpha >= 243).sum() >= total


def keep_object(alpha: Any) -> Any:
    """Binary foreground: largest component plus parts >= 1 % of it.

    Holes are kept: background seen through a gap (e.g. under an open lid) must
    not become object colour.
    """
    import numpy as np
    from scipy import ndimage

    mask = alpha >= 128
    labels, count = ndimage.label(mask)
    if not count:
        raise RuntimeError("Background removal found no foreground object")
    sizes = np.bincount(labels.ravel())[1:]
    keep = np.flatnonzero(sizes >= max(sizes.max() * 0.01, 64)) + 1
    if not len(keep):
        raise RuntimeError("Background removal found no usable foreground object")
    return np.isin(labels, keep)


def load_birefnet(rmbg: Path, device: str) -> Any:
    """BiRefNet from the local pinned snapshot only (reviewed remote code, offline mode)."""
    from transformers import AutoModelForImageSegmentation

    return AutoModelForImageSegmentation.from_pretrained(
        str(rmbg), trust_remote_code=True, local_files_only=True).to(device).eval()


def foreground(image: Any, net: Any, device: str) -> tuple[Any, Any, str]:
    """Return (rgb uint8, alpha uint8, method) for a PIL image, using a loaded BiRefNet."""
    import numpy as np
    import torch
    from PIL import Image

    if image.mode in ("LA", "PA") or (image.mode == "P" and "transparency" in image.info):
        image = image.convert("RGBA")
    if image.mode == "RGBA":
        alpha = np.asarray(image.getchannel("A"))
        if valid_alpha(alpha):
            return np.asarray(image.convert("RGB")), alpha, "input_alpha"
        white = Image.new("RGBA", image.size, (255, 255, 255, 255))
        image = Image.alpha_composite(white, image)
    rgb = image.convert("RGB")
    tensor = torch.from_numpy(
        np.asarray(rgb.resize((1024, 1024), Image.BICUBIC), dtype=np.float32) / 255.0)
    mean = torch.tensor([0.485, 0.456, 0.406])
    std = torch.tensor([0.229, 0.224, 0.225])
    tensor = ((tensor - mean) / std).permute(2, 0, 1)[None].to(device)
    with torch.no_grad():
        prediction = net(tensor)[-1].sigmoid()[0, 0].float().cpu().numpy()
    del tensor
    gc.collect()
    if device.startswith("cuda"):
        torch.cuda.empty_cache()
    alpha = Image.fromarray((prediction * 255 + 0.5).astype(np.uint8)).resize(
        rgb.size, Image.BILINEAR)
    return np.asarray(rgb), np.asarray(alpha), "birefnet"
