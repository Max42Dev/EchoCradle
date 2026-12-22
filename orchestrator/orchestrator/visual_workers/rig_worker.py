"""Rig one character mesh with the pinned, patched SkinTokens (TokenRig) checkout.

Uses the library as its demo's command-line path does, without the demo file (which
imports the gradio web UI): load the TokenRig checkpoint, read the mesh through
SkinTokens' own Blender helper (``bpy_server.py``, a loopback HTTP server in the
worker interpreter), predict skeleton and skin, and transfer the skin onto the input
mesh before export. Sampling settings are the demo's defaults; seeds are fixed. The
model samples until a skeleton is a humanoid the motions can drive
(``humanoid.map_humanoid``), each time with the next seed: loading takes far longer
than one sample. Several rig workers may run at once, each with its own helper port.
Model output is tokens decoded into joints and weights, never executable. The
checkout's patch (``environment/patches/SkinTokens.patch``) makes FlashAttention
optional, so on Windows TokenRig uses PyTorch's built-in attention, and lets
``BPY_PORT`` choose the helper's port.
"""

from __future__ import annotations

import argparse
import os
import random
import socket
import subprocess
import sys
import tempfile
import time
from pathlib import Path

from humanoid import SkeletonError, map_humanoid, skeleton

#: The demo's command-line defaults (TokenRig sampling).
GENERATE = dict(max_new_tokens=512, top_k=5, top_p=0.95, temperature=1.0,
                repetition_penalty=2.0, num_return_sequences=1, num_beams=10, do_sample=True)
HELPER_START_SECONDS = 60
#: A sample can end mid-joint or without a skin (the library then raises or returns no
#: asset), or be no humanoid. Retry with the next seed.
SAMPLE_ATTEMPTS = 8


def _free_port() -> int:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


def _await_helper(helper: subprocess.Popen, address: str) -> None:
    """Wait until SkinTokens' Blender mesh helper answers ``/ping``."""
    import requests

    deadline = time.monotonic() + HELPER_START_SECONDS
    while True:
        if helper.poll() is not None:
            raise RuntimeError(f"SkinTokens mesh helper exited ({helper.returncode})")
        try:
            requests.get(f"{address}/ping", timeout=1)
            return
        except requests.RequestException:
            if time.monotonic() > deadline:
                raise RuntimeError("SkinTokens mesh helper did not start")
            time.sleep(0.5)


def _helper_call(address: str, endpoint: str, payload: dict) -> object:
    """POST a payload file reference, as the library's helper protocol expects."""
    import requests
    from src.server.spec import bytes_to_object, object_to_bytes

    handle, name = tempfile.mkstemp(prefix=f"skintokens_{endpoint}_", suffix=".pt")
    try:
        with os.fdopen(handle, "wb") as file:
            file.write(object_to_bytes(payload))
        response = requests.post(f"{address}/{endpoint}",
                                 data=object_to_bytes({"payload_path": name}))
        response.raise_for_status()
        result = bytes_to_object(response.content)
        if isinstance(result, dict) and result.get("error") is not None:
            raise RuntimeError(result.get("traceback") or result["error"])
        return result
    finally:
        Path(name).unlink(missing_ok=True)  # The helper deletes it once read.


def _seed(seed: int) -> None:
    import numpy as np
    import torch

    random.seed(seed)
    np.random.seed(seed % 2 ** 32)
    torch.manual_seed(seed)
    torch.cuda.manual_seed_all(seed)


def rig(checkpoint: Path, source: Path, output: Path, helper: subprocess.Popen,
        seed: int) -> None:
    started = time.monotonic()
    import torch
    from src.data.dataset import DatasetConfig, RigDatasetModule
    from src.data.transform import Transform
    from src.server.spec import BPY_SERVER, get_model
    from src.tokenizer.parse import get_tokenizer

    model = get_model(str(checkpoint))
    tokenizer = get_tokenizer(**model.tokenizer_config)
    transform = Transform.parse(**model.transform_config["predict_transform"])
    config = DatasetConfig.parse(
        # One mesh per run: load it in this process, no data-loader worker processes.
        shuffle=False, batch_size=1, num_workers=0, pin_memory=False,
        persistent_workers=False,
        datapath={"data_name": None, "loader": "bpy_server",
                  "filepaths": {"articulation": [str(source)]}},
    ).split_by_cls()
    loader = RigDatasetModule(predict_dataset_config=config, predict_transform=transform,
                              tokenizer=tokenizer, process_fn=model._process_fn,
                              ).predict_dataloader()["articulation"]
    _await_helper(helper, BPY_SERVER)
    batch = next(iter(loader))
    batch = {key: value.to("cuda") if isinstance(value, torch.Tensor) else value
             for key, value in batch.items()}
    # Full prediction: the input character has no skeleton yet.
    batch.pop("skeleton_tokens", None)
    batch.pop("skeleton_mask", None)
    batch["generate_kwargs"] = dict(GENERATE)
    print(f"[rig] ready: {time.monotonic() - started:.1f}s", flush=True)
    asset, failure = None, ""
    for attempt in range(SAMPLE_ATTEMPTS):
        _seed(seed + attempt)
        began = time.monotonic()
        try:
            result = model.predict_step(batch, skeleton_tokens=None, make_asset=True)
            asset = result["results"][0].asset
            # The helper's coordinates: x to the character's left, up is -y.
            map_humanoid(skeleton([(x, z, -y) for x, y, z in asset.joints], asset.parents))
            failure = ""
        except (ValueError, AssertionError, IndexError) as exc:  # A malformed sample.
            failure = f"malformed sample ({type(exc).__name__})"
        except SkeletonError as exc:
            failure = str(exc)
        print(f"[rig] sample {attempt}: {time.monotonic() - began:.1f}s, "
              f"{failure or f'{len(asset.joints)} bones'}, peak "
              f"{torch.cuda.max_memory_reserved() / 2 ** 30:.2f} GiB", flush=True)
        if not failure:
            break
    if failure:
        raise RuntimeError(f"No usable rig in {SAMPLE_ATTEMPTS} samples: {failure}")
    output.parent.mkdir(parents=True, exist_ok=True)
    result = _helper_call(BPY_SERVER, "transfer", dict(
        source_asset=asset, target_path=asset.path, export_path=str(output),
        group_per_vertex=4))
    if result != "ok" or not output.is_file():
        raise RuntimeError(f"Rig export failed: {result}")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--checkout", type=Path, required=True)
    parser.add_argument("--checkpoint", type=Path, required=True)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--seed", type=int, required=True)
    args = parser.parse_args()
    _seed(args.seed)
    checkout = args.checkout.resolve()
    paths = args.checkpoint.resolve(), args.input.resolve(), args.output.resolve()
    sys.path.insert(0, str(checkout))
    os.environ["BPY_PORT"] = str(_free_port())  # Read by the library and its helper.
    os.chdir(checkout)  # The library resolves its bundled configs relative to the checkout.
    # The helper imports Blender while this process loads the model.
    helper = subprocess.Popen([sys.executable, str(checkout / "bpy_server.py")], cwd=checkout)
    try:
        rig(*paths, helper, args.seed)
    finally:
        helper.kill()
        helper.wait(timeout=30)


if __name__ == "__main__":
    main()
