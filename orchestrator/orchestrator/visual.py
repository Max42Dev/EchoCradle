"""Cached visual workers; no inference libraries enter this interpreter.

Every stage runs packaged workers under ``visual_workers/`` in one worker
interpreter (deployment key ``python``) that ``orchestrator.worker_setup`` builds
from downloads only. ``image_to_3d`` reconstructions (TripoSG, TRELLIS) are
described by ``RECONSTRUCTIONS``; adding a backend means adding a worker, a registry
entry and its deployment keys. TRELLIS needs compiled CUDA extensions that the setup
does not build, so its keys are absent and it reports unavailable.
Stage ``object_3d`` (``image_to_3d`` jobs whose subject is an object) runs Dust 4B
(``visual_dust``): a picture becomes a checked sand3d program, built in Blender.
``availability()`` returns per-pipeline ``{available: bool, reasons: list[str]}``.
Configuration is the trusted, server-owned deployment JSON, not request data.
"""
from __future__ import annotations

import json
import math
import os
import queue
import re
import hashlib
import shutil
import signal
import struct
import subprocess
import sys
import tempfile
import threading
import time
import zlib
from collections.abc import Callable, Iterator
from contextlib import ExitStack, contextmanager, nullcontext
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from .visual_workers import mesh_contract
from .visual_workers.menu_frames import FRAMES

MAX_VISUAL_BYTES = 32 * 1024 * 1024
Stop = Callable[[], bool] | None
WORKERS = Path(__file__).with_name("visual_workers")
#: Blender script turning a scene-contract character into the rig chain's input.
BRIDGE = WORKERS / "character_bridge.py"
_SHA = re.compile(r"[0-9a-f]{40}")


@dataclass(frozen=True)
class SupportModel:
    """Extra pinned Hugging Face snapshot a packaged worker needs.

    Deployment keys ``<key>_model`` (directory) and ``<key>_revision`` (40-hex).
    The worker receives ``<flag>-model`` and ``<flag>-revision``. ``code_sha256``
    pins files that run as ``trust_remote_code``: the snapshot metadata alone
    would not notice a locally edited module.
    """

    key: str
    flag: str
    files: tuple[str, ...]
    code_sha256: tuple[tuple[str, str], ...] = ()


@dataclass(frozen=True)
class TorchHub:
    """Offline ``TORCH_HOME`` holding one pinned torch.hub repository and its weight.

    Deployment keys ``<key>_hub`` (the TORCH_HOME directory) and ``<key>_revision``
    (40-hex commit of the git checkout at ``hub/<repo>``, verified clean like any
    checkout). ``weight`` lives in ``hub/checkpoints`` and must have its published
    byte size; the worker also checks ``weight_sha256`` before loading it with
    ``weights_only=True``. The worker runs with ``TORCH_HOME`` set to the hub and
    gets ``<flag>-repo``, ``<flag>-weights``, ``<flag>-sha256``, ``<flag>-revision``.
    """

    key: str
    flag: str
    repo: str
    repo_files: tuple[str, ...]
    weight: str
    weight_size: int
    weight_sha256: str


@dataclass(frozen=True)
class NativePlugin:
    """Prebuilt native extension a worker preloads instead of JIT-compiling it.

    Deployment keys ``<key>`` (file path) and ``<key>_sha256`` (64-hex, checked on
    every deployment check: the file is small and runs as native code). The worker
    gets ``<flag> <path>`` and ``<flag>-sha256`` and checks the hash again on load.
    """

    key: str
    flag: str
    filename: str


@dataclass(frozen=True)
class Reconstruction:
    """One packaged image_to_3d backend; the worker writes a mesh_contract GLB.

    Deployment keys: ``<key>_checkout`` + ``<key>_revision`` (pinned git source,
    including submodules), ``<key>_model`` + ``<key>_model_revision``
    (snapshot_download(local_dir=...) of the model repo; its download metadata must
    name that revision), plus the keys of each support model, torch hub and native
    plugin, and the shared ``python`` worker interpreter. Resource figures are
    measured on the L4 (nvidia-smi over baseline, worker working set): peaks with
    headroom, and what the resident worker keeps between jobs (weights, BiRefNet and
    the CUDA context; see the 0113 experiment's orchestration results).
    """

    pipeline_id: str
    key: str
    worker: str
    checkout_files: tuple[str, ...]
    model_files: tuple[str, ...]
    support: tuple[SupportModel, ...]
    quality: float
    peak_vram_gib: float
    peak_ram_gib: float
    label: str
    resident_vram_gib: float = 0.0
    resident_ram_gib: float = 0.0
    hub: TorchHub | None = None
    plugins: tuple[NativePlugin, ...] = ()
    #: Packaged CPU step run per job after the resident worker's GPU part ("": none).
    #: The loaded model serves the next job meanwhile, so such a backend runs
    #: ``parallel_jobs`` jobs at once: one on the GPU, the others finishing.
    finish: str = ""
    parallel_jobs: int = 1


BIREFNET = SupportModel("birefnet", "--rmbg", (
    "config.json", "BiRefNet_config.py", "birefnet.py", "model.safetensors"), code_sha256=(
    ("birefnet.py", "208771ae626f653d64128fbf2d6ac9f8e645c5cc5e286258a73ec3322bbfe5ef"),
    ("BiRefNet_config.py", "e7b8c2a74f6cea6a59553d517f71d47f2c1d90e670a13416af17c25fe2f3dc52"),
))
# Apache-2.0 source and weights (dl.fbaipublicfiles.com, anonymous); TRELLIS conditioning.
DINOV2 = TorchHub("dinov2", "--dinov2", "facebookresearch_dinov2_main",
                  ("hubconf.py", "dinov2/hub/backbones.py",
                   "dinov2/models/vision_transformer.py"),
                  "dinov2_vitl14_reg4_pretrain.pth", 1_217_607_321,
                  "36e4deffbaef061a2576705b0c36f93621e2ae20bf6274694821b0b492551b51")
# nvdiffrast 0.3.3 JIT-compiles on every run (needs cl.exe); the build is preloaded.
NVDIFFRAST = NativePlugin("nvdiffrast_plugin", "--nvdiffrast-plugin", "nvdiffrast_plugin.pyd")
RECONSTRUCTIONS: dict[str, Reconstruction] = {spec.pipeline_id: spec for spec in (
    Reconstruction(
        pipeline_id="triposg:cuda", key="triposg", worker="triposg_worker.py",
        checkout_files=("triposg/pipelines/pipeline_triposg.py",
                        "triposg/inference_utils.py"),
        model_files=("model_index.json", "scheduler/scheduler_config.json",
                     "transformer/config.json",
                     "transformer/diffusion_pytorch_model.safetensors",
                     "vae/config.json", "vae/diffusion_pytorch_model.safetensors",
                     "image_encoder_dinov2/config.json",
                     "image_encoder_dinov2/model.safetensors",
                     "feature_extractor_dinov2/preprocessor_config.json"),
        # L4, 2026-11-28 (0113): nvidia-smi peak 12.2 GiB over baseline during flash
        # decoding (torch reserved 8.7 GiB); worker peak working set 6.8 GiB.
        # Resident worker, 2026-11-29: 4.8 GiB VRAM and 2.1 GiB working set between
        # jobs (TripoSG fp16 + BiRefNet + context); job peak 9.9 GiB VRAM sampled,
        # load peak working set 6.1 GiB.
        # Worker interpreter with scikit-image surface extraction (CPU; DISO ran on the
        # GPU), 2026-12-21: whole-card peak 8.97 GiB over idle (nvidia-smi every 0.1 s,
        # full job incl. CUDA context and BiRefNet); torch reserved 8.75 GiB.
        support=(BIREFNET,), quality=2.0, peak_vram_gib=9.0, resident_vram_gib=4.8,
        peak_ram_gib=8.5, resident_ram_gib=2.2,
        label="TripoSG + BiRefNet, projected albedo",
        # ~47 s on the GPU and ~35 s on the CPU per job (2026-12-21).
        finish="triposg_finish.py", parallel_jobs=2,
    ),
    Reconstruction(
        pipeline_id="trellis-image-large:cuda", key="trellis", worker="trellis_worker.py",
        checkout_files=("trellis/pipelines/trellis_image_to_3d.py",
                        "trellis/utils/postprocessing_utils.py",
                        "trellis/representations/mesh/flexicubes/flexicubes.py"),
        model_files=("pipeline.json", *(f"ckpts/{name}.{suffix}" for name in (
            "ss_flow_img_dit_L_16l8_fp16", "ss_dec_conv3d_16l8_fp16",
            "slat_flow_img_dit_L_64l8p2_fp16", "slat_dec_gs_swin8_B_64l8gs32_fp16",
            "slat_dec_mesh_swin8_B_64l8m256c_fp16") for suffix in ("json", "safetensors"))),
        # L4, 2026-11-28 (0113): nvidia-smi peak 16.0 GiB over baseline (chest, 1.24 M
        # raw faces; torch reserved 15.8 GiB in the mesh decoder), 12.3 GiB (lantern);
        # worker peak working set 7.7 GiB.
        # Resident worker, 2026-11-29: 6.3 GiB VRAM and 2.7 GiB working set between
        # jobs; job peak 17.4 GiB VRAM sampled (weights stay loaded during the bake),
        # load peak working set 7.1 GiB.
        support=(BIREFNET,), quality=3.0, peak_vram_gib=19.0, resident_vram_gib=6.3,
        peak_ram_gib=10.0, resident_ram_gib=2.8,
        label="TRELLIS v1 + BiRefNet, native texture bake",
        hub=DINOV2, plugins=(NVDIFFRAST,),
    ),
)}
TRIPOSR = "triposr:cuda"
DREAMSHAPER = "dreamshaper-8:cuda"
#: Dust 4B (Sandflow, CC BY-NC 4.0) as a locally made 4-bit GGUF, plus sand3d in Blender.
DUST = "dust-research-v1-4b-q4km:cuda"
#: SkinTokens rig, MoMask motions, Blender retargeting.
ANIMATION = "unirig-retarget:cuda"
VISUAL_PIPELINES: dict[str, tuple[str, ...]] = {
    "image": (DREAMSHAPER,),
    "object_3d": (DUST,),
    "image_to_3d": (TRIPOSR, *RECONSTRUCTIONS),
    "animate_3d": (ANIMATION,),
}
#: Pipelines whose weights stay loaded in a long-lived worker (``resident.py``; Dust:
#: ``visual_dust.DustWorker``) between jobs. TripoSR stays per-job.
RESIDENT_PIPELINES = frozenset({DREAMSHAPER, DUST, ANIMATION, *RECONSTRUCTIONS})
#: DreamShaper resident worker on the L4, 2026-11-29: 2.2 GiB VRAM resident (fp16
#: UNet/VAE/CLIP + context), job peak 3.4 GiB (512 px, 35 steps); 1.6 GiB working set
#: between jobs, load peak 2.3 GiB. VRAM figures are the measured values without extra
#: headroom: admission already applies the configured safety margin once, and a second
#: margin here kept a picture from ever running beside a TripoSG mesh on a 23 GB card.
DREAMSHAPER_PROFILE = {"peak_vram_gib": 3.4, "resident_vram_gib": 2.2,
                       "peak_ram_gib": 3.0, "resident_ram_gib": 1.8}
#: Dust worker on the L4, 2026-12-21: llama-server with 5 slots x 8192 tokens, no mmap,
#: no prompt cache: 5.18 GiB VRAM and 0.85 GB working set after load (llama.cpp
#: allocates weights, KV and compute buffers at start); the Blender builder adds
#: ~0.25 GB working set. Jobs of the role run ``parallel_jobs`` at once.
DUST_PROFILE = {"peak_vram_gib": 5.2, "resident_vram_gib": 5.2,
                "peak_ram_gib": 2.0, "resident_ram_gib": 1.2, "parallel_jobs": 5}
#: Animation worker (rig and motion models), measured on an L4 (2026-12-22), three
#: characters at once: 5.2 GiB VRAM peak (2.1 idle, 2.2 after jobs); RAM 3.9 GiB loaded,
#: about 3 GiB more while three Blender steps run beside it.
ANIMATION_PROFILE = {"peak_vram_gib": 5.4, "resident_vram_gib": 2.2,
                     "peak_ram_gib": 7.0, "resident_ram_gib": 3.9, "parallel_jobs": 3}
#: Deployment keys of the Dust pipeline that name files (resolved like other paths).
DUST_PATHS = ("llama_server", "dust_model", "dust_mmproj", "sand3d_lib")


class VisualError(RuntimeError):
    """Deployment or worker failure (never a successful artifact)."""


class VisualCancelled(VisualError):
    """The caller cancelled before publication and cleanup has finished."""


def _json(data: bytes) -> Any:
    def pairs(items: list[tuple[str, Any]]) -> dict[str, Any]:
        result: dict[str, Any] = {}
        for key, value in items:
            if key in result:
                raise ValueError("Duplicate JSON key")
            result[key] = value
        return result

    def constant(value: str) -> None:
        raise ValueError(f"Non-finite JSON value: {value}")

    def number(value: str) -> float:
        result = float(value)
        if not math.isfinite(result):
            raise ValueError("Non-finite JSON number")
        return result

    try:
        return json.loads(data.decode("utf-8"), object_pairs_hook=pairs,
                          parse_constant=constant, parse_float=number)
    except (UnicodeError, RecursionError, OverflowError) as exc:
        raise ValueError("Invalid visual JSON") from exc


def validate_visual(data: bytes, media_type: str) -> None:
    """Validate a <=32 MiB PNG or self-contained GLB; raise ValueError on failure.

    Container/resource validation, not a full glTF semantic or native-import safety proof.
    GLB resources must use the BIN chunk, never URI/data URI/extension resources.
    Embedded images must be PNG, matching the experiment's exported textures.
    PNG CRCs, chunk ordering, bounded zlib stream and scanline filters are checked.
    """
    if not isinstance(data, bytes) or not 0 < len(data) <= MAX_VISUAL_BYTES:
        raise ValueError("Visual payload must be 1..32 MiB")
    if media_type == "image/png":
        _validate_png(data)
    elif media_type == "model/gltf-binary":
        _glb(data)
    else:
        raise ValueError("Unsupported visual media type")


def _validate_png(data: bytes) -> None:
    if not data.startswith(b"\x89PNG\r\n\x1a\n"):
        raise ValueError("Invalid PNG signature")
    offset, kinds, compressed = 8, [], bytearray()
    width = height = depth = colour = interlace = 0
    palette = 0
    while offset < len(data):
        if offset + 12 > len(data):
            raise ValueError("Truncated PNG chunk")
        size, kind = struct.unpack_from(">I4s", data, offset)
        end = offset + 12 + size
        if end > len(data) or not re.fullmatch(b"[A-Za-z]{4}", kind) or kind[2] & 32:
            raise ValueError("Invalid PNG chunk")
        payload = data[offset + 8:end - 4]
        crc = struct.unpack_from(">I", data, end - 4)[0]
        if zlib.crc32(kind + payload) & 0xFFFFFFFF != crc:
            raise ValueError("PNG CRC mismatch")
        if not kinds and kind != b"IHDR":
            raise ValueError("PNG must start with IHDR")
        if kind == b"IHDR":
            if kinds or size != 13:
                raise ValueError("Invalid PNG IHDR")
            width, height, depth, colour, compression, filtering, interlace = struct.unpack(
                ">IIBBBBB", payload
            )
            depths = {0: (1, 2, 4, 8, 16), 2: (8, 16), 3: (1, 2, 4, 8),
                      4: (8, 16), 6: (8, 16)}
            if (not 1 <= width <= 8192 or not 1 <= height <= 8192
                    or width * height > 16_777_216 or depth not in depths.get(colour, ())
                    or compression or filtering or interlace not in (0, 1)):
                raise ValueError("Unsupported PNG IHDR")
        elif kind == b"PLTE":
            if (b"PLTE" in kinds or b"IDAT" in kinds or colour in (0, 4)
                    or not 3 <= size <= 768 or size % 3):
                raise ValueError("Invalid PNG palette")
            palette = size // 3
            if colour == 3 and palette > 2 ** depth:
                raise ValueError("PNG palette exceeds bit depth")
        elif kind == b"IDAT":
            if (b"IDAT" in kinds and kinds[-1] != b"IDAT") or (colour == 3 and not palette):
                raise ValueError("Invalid PNG IDAT order")
            compressed.extend(payload)
        elif kind == b"IEND":
            if size or b"IDAT" not in kinds or end != len(data):
                raise ValueError("Invalid PNG end")
        elif kind in (b"acTL", b"fcTL", b"fdAT") or not kind[0] & 32:
            raise ValueError("Unsupported PNG critical/animation chunk")
        kinds.append(kind)
        offset = end
    if not kinds or kinds[-1] != b"IEND":
        raise ValueError("Missing PNG IEND")
    channels = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}[colour]
    passes = [(0, 0, 1, 1)] if not interlace else [
        (0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4),
        (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2),
    ]
    rows = []
    for x, y, dx, dy in passes:
        w, h = max(0, (width - x + dx - 1) // dx), max(0, (height - y + dy - 1) // dy)
        if w and h:
            rows.extend([1 + (w * channels * depth + 7) // 8] * h)
    expected = sum(rows)
    if expected > 128 * 1024 * 1024:
        raise ValueError("PNG decompression limit")
    try:
        stream = zlib.decompressobj()
        raw = stream.decompress(compressed, expected + 1)
        if (len(raw) != expected or not stream.eof or stream.unused_data
                or stream.unconsumed_tail):
            raise ValueError("Invalid PNG zlib stream")
    except zlib.error as exc:
        raise ValueError("Invalid PNG compression") from exc
    offset = 0
    for size in rows:
        if raw[offset] > 4:
            raise ValueError("Invalid PNG scanline filter")
        offset += size


def _glb(data: bytes) -> dict[str, Any]:
    if len(data) < 20 or struct.unpack_from("<4sII", data) != (b"glTF", 2, len(data)):
        raise ValueError("Invalid GLB header")
    chunks: list[tuple[bytes, bytes]] = []
    offset = 12
    while offset < len(data):
        if offset + 8 > len(data):
            raise ValueError("Truncated GLB chunk")
        size, kind = struct.unpack_from("<I4s", data, offset)
        if size % 4 or offset + 8 + size > len(data):
            raise ValueError("Invalid GLB chunk length")
        chunks.append((kind, data[offset + 8:offset + 8 + size]))
        offset += size + 8
    if [kind for kind, _ in chunks] not in ([b"JSON"], [b"JSON", b"BIN\0"]):
        raise ValueError("GLB requires JSON then optional BIN")
    doc = _json(chunks[0][1])
    if not isinstance(doc, dict) or not isinstance(doc.get("asset"), dict):
        raise ValueError("Missing glTF asset")
    if doc["asset"].get("version") != "2.0":
        raise ValueError("Unsupported glTF version")

    def resources(value: Any, depth: int = 0) -> None:
        if depth > 64:
            raise ValueError("GLB nesting limit")
        if isinstance(value, dict):
            # Reject extension resource loaders as well as standard external references.
            if "uri" in value or value.get("extensionsRequired"):
                raise ValueError("GLB must be self-contained without required extensions")
            for key, child in value.items():
                if key == "extensions" and child:
                    allowed = {"KHR_materials_unlit", "KHR_materials_specular",
                               "KHR_materials_ior", "KHR_texture_transform",
                               "KHR_materials_emissive_strength"}
                    if not isinstance(child, dict) or set(child) - allowed:
                        raise ValueError("Unsupported GLB extension")
                resources(child, depth + 1)
        elif isinstance(value, list):
            for child in value:
                resources(child, depth + 1)

    resources(doc)
    binary = chunks[1][1] if len(chunks) == 2 else b""
    buffers = doc.get("buffers", [])
    if not isinstance(buffers, list) or len(buffers) > 1:
        raise ValueError("Invalid GLB buffers")
    length = 0
    if buffers:
        if not isinstance(buffers[0], dict):
            raise ValueError("Invalid GLB buffer")
        length = buffers[0].get("byteLength")
        if type(length) is not int or length <= 0 or not length <= len(binary) <= length + 3:
            raise ValueError("GLB BIN length mismatch")
    elif binary:
        raise ValueError("Unreferenced GLB BIN")
    views = doc.get("bufferViews", [])
    if not isinstance(views, list):
        raise ValueError("Invalid GLB bufferViews")
    for view in views:
        if not isinstance(view, dict):
            raise ValueError("Invalid GLB bufferView")
        start, size = view.get("byteOffset", 0), view.get("byteLength")
        if (type(view.get("buffer")) is not int or view["buffer"] != 0 or not buffers
                or type(start) is not int or type(size) is not int
                or start < 0 or size <= 0 or start + size > length):
            raise ValueError("GLB bufferView out of bounds")
    images = doc.get("images", [])
    if not isinstance(images, list):
        raise ValueError("Invalid GLB images")
    for image in images:
        if (not isinstance(image, dict) or type(image.get("bufferView")) is not int
                or not 0 <= image["bufferView"] < len(views)
                or image.get("mimeType") != "image/png"):
            raise ValueError("GLB image must be embedded PNG")
        view = views[image["bufferView"]]
        start = view.get("byteOffset", 0)
        _validate_png(binary[start:start + view["byteLength"]])
    return doc


def _read_visual(path: Path, media_type: str) -> bytes:
    with path.open("rb") as stream:
        data = stream.read(MAX_VISUAL_BYTES + 1)
    validate_visual(data, media_type)
    return data


def _stop(should_stop: Stop) -> None:
    if should_stop is not None and should_stop():
        raise VisualCancelled("Visual generation cancelled")


class _WindowsJob:
    """Kill-on-close Job Object: includes SkinTokens' new-process-group child.

    The stdlib launcher waits for a pipe gate, so assignment precedes any child spawn.
    Assignment failure fails closed, before the gate is released.
    """

    def __init__(self, pid: int) -> None:
        import ctypes
        from ctypes import wintypes

        class Basic(ctypes.Structure):
            _fields_ = [("process_time", ctypes.c_int64), ("job_time", ctypes.c_int64),
                        ("flags", wintypes.DWORD), ("min_ws", ctypes.c_size_t),
                        ("max_ws", ctypes.c_size_t), ("active", wintypes.DWORD),
                        ("affinity", ctypes.c_size_t), ("priority", wintypes.DWORD),
                        ("scheduling", wintypes.DWORD)]

        class IO(ctypes.Structure):
            _fields_ = [(name, ctypes.c_uint64) for name in
                        ("read_ops", "write_ops", "other_ops", "read", "write", "other")]

        class Extended(ctypes.Structure):
            _fields_ = [("basic", Basic), ("io", IO), ("process_memory", ctypes.c_size_t),
                        ("job_memory", ctypes.c_size_t), ("peak_process", ctypes.c_size_t),
                        ("peak_job", ctypes.c_size_t)]

        api = ctypes.WinDLL("kernel32", use_last_error=True)
        for name, args, result in (
            ("CreateJobObjectW", [ctypes.c_void_p, wintypes.LPCWSTR], wintypes.HANDLE),
            ("SetInformationJobObject", [wintypes.HANDLE, ctypes.c_int,
                                         ctypes.c_void_p, wintypes.DWORD], wintypes.BOOL),
            ("OpenProcess", [wintypes.DWORD, wintypes.BOOL, wintypes.DWORD], wintypes.HANDLE),
            ("AssignProcessToJobObject", [wintypes.HANDLE, wintypes.HANDLE], wintypes.BOOL),
            ("TerminateJobObject", [wintypes.HANDLE, wintypes.UINT], wintypes.BOOL),
            ("QueryInformationJobObject", [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p,
                                           wintypes.DWORD, ctypes.c_void_p], wintypes.BOOL),
            ("CloseHandle", [wintypes.HANDLE], wintypes.BOOL),
        ):
            function = getattr(api, name)
            function.argtypes, function.restype = args, result
        self.api = api
        self.handle = api.CreateJobObjectW(None, None)
        if not self.handle:
            raise ctypes.WinError(ctypes.get_last_error())
        info = Extended()
        info.basic.flags = 0x2000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        process = api.OpenProcess(0x0100 | 0x0001, False, pid)
        try:
            if (not process or not api.SetInformationJobObject(
                    self.handle, 9, ctypes.byref(info), ctypes.sizeof(info))
                    or not api.AssignProcessToJobObject(self.handle, process)):
                raise ctypes.WinError(ctypes.get_last_error())
        except BaseException:
            self.close()
            raise
        finally:
            if process:
                api.CloseHandle(process)

    def close(self) -> None:
        if self.handle:
            import ctypes
            from ctypes import wintypes

            class Accounting(ctypes.Structure):
                _fields_ = [(name, ctypes.c_int64) for name in
                            ("user", "kernel", "period_user", "period_kernel")] + [
                                (name, wintypes.DWORD) for name in
                                ("faults", "total", "active", "terminated")]

            try:
                if not self.api.TerminateJobObject(self.handle, 1):
                    raise ctypes.WinError(ctypes.get_last_error())
                deadline = time.monotonic() + 10
                tick = threading.Event()
                while True:
                    accounting = Accounting()
                    if not self.api.QueryInformationJobObject(
                            self.handle, 1, ctypes.byref(accounting),
                            ctypes.sizeof(accounting), None):
                        raise ctypes.WinError(ctypes.get_last_error())
                    if accounting.active == 0:
                        break
                    if time.monotonic() >= deadline:
                        raise VisualError("Visual process tree did not terminate")
                    tick.wait(0.02)
            finally:
                self.api.CloseHandle(self.handle)
                self.handle = None


def _run_process(command: list[str], *, cwd: Path, env: dict[str, str],
                 timeout: float, should_stop: Stop) -> None:
    """Optionally stream worker output to trusted, server-owned debug files."""
    with ExitStack() as files:
        log = env.get("ECHOCRADLE_VISUAL_LOG")
        stdout = files.enter_context(Path(f"{log}.stdout.log").open("wb")) if log else None
        stderr = files.enter_context(Path(f"{log}.stderr.log").open("wb")) if log else None
        _run_worker(command, cwd=cwd, env=env, timeout=timeout, should_stop=should_stop,
                    stdout=stdout, stderr=stderr)


def _run_worker(command: list[str], *, cwd: Path, env: dict[str, str],
                timeout: float, should_stop: Stop, stdout: Any, stderr: Any) -> None:
    """Run a gated process tree; no shell, captured pipes, downloads or detached children."""
    _stop(should_stop)
    launcher = Path(__file__).with_name("visual_workers") / "launch.py"
    # The configured worker interpreter is used even for the stdlib-only launcher.
    args = [env["ECHOCRADLE_VISUAL_PYTHON"], str(launcher), *command]
    flags = {"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == "nt" else {
        "start_new_session": True
    }
    process = subprocess.Popen(args, cwd=cwd, env=env, stdin=subprocess.PIPE,
                               stdout=stdout if stdout is not None else subprocess.DEVNULL,
                               stderr=stderr if stderr is not None else subprocess.DEVNULL,
                               **flags)
    job = None
    try:
        if os.name == "nt":
            job = _WindowsJob(process.pid)
        assert process.stdin is not None
        process.stdin.write(b"go\n")
        process.stdin.flush()
        process.stdin.close()
        deadline = time.monotonic() + timeout
        while process.poll() is None:
            _stop(should_stop)
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError("Visual worker deadline exceeded")
            try:
                process.wait(timeout=min(0.1, remaining))
            except subprocess.TimeoutExpired:
                pass
        _stop(should_stop)
        if process.returncode:
            raise VisualError(f"Visual worker failed with exit code {process.returncode}")
    finally:
        try:
            if process.stdin is not None and not process.stdin.closed:
                try:
                    process.stdin.close()
                except OSError:
                    # Buffered close may flush into an exited launcher. Preserve the
                    # original failure, but always terminate the tree and reap below.
                    pass
        finally:
            try:
                if job is not None:
                    job.close()  # Wait for descendants before scratch removal, even on success.
                elif os.name != "nt":
                    try:
                        os.killpg(process.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        pass
                elif process.poll() is None:
                    process.kill()  # Job assignment failed; gate was never released.
            finally:
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired as exc:
                    raise VisualError(
                        "Worker tree did not terminate; refusing publication"
                    ) from exc


_RESIDENT_PREFIX = b"@@echocradle-resident@@ "


class ResidentWorker:
    """One long-lived worker process tree serving jobs one at a time over its pipes.

    The tree runs in a kill-on-close job object assigned before the launcher gate
    opens, exactly like per-job workers. Requests go to stdin as JSON lines; only
    prefixed stdout lines are protocol, everything else (library prints) is ignored.
    stderr goes to a trusted debug log or DEVNULL, never to an undrained pipe.
    A timed-out, crashed or unhealthy job kills the whole tree, and so does a cancelled
    one unless another job is ``using`` the worker (then its step runs to the end and only
    its result is dropped); the owning host then reports itself unloaded and admission
    reloads it for the next job.
    """

    def __init__(self, command: list[str], *, cwd: Path, env: dict[str, str],
                 scratch: Path, log: Path | None = None) -> None:
        self.command = list(command)
        self.cwd, self.env, self.scratch, self.log = cwd, env, scratch, log
        self.load_seconds: float | None = None
        self.memory: dict[str, int] = {}
        self.jobs = 0
        self._users = 0
        self._call = threading.Lock()
        self._state = threading.Lock()
        self._process: subprocess.Popen[bytes] | None = None
        self._job: _WindowsJob | None = None
        self._reader: threading.Thread | None = None
        self._stderr: Any = None
        self._messages: queue.Queue[dict[str, Any] | None] = queue.Queue()
        self._next = 0

    @property
    def alive(self) -> bool:
        process = self._process
        return process is not None and process.poll() is None

    @property
    def pids(self) -> tuple[int, ...]:
        process = self._process
        return (process.pid,) if process is not None else ()

    @contextmanager
    def using(self) -> Iterator[None]:
        """Held by a job from before its first to after its last ``call``."""
        with self._state:
            self._users += 1
        try:
            yield
        finally:
            with self._state:
                self._users -= 1

    def start(self, *, timeout: float, should_stop: Stop = None) -> None:
        _stop(should_stop)
        launcher = Path(__file__).with_name("visual_workers") / "launch.py"
        args = [self.env["ECHOCRADLE_VISUAL_PYTHON"], str(launcher), "--resident", *self.command]
        flags = {"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == "nt" else {
            "start_new_session": True}
        with self._state:
            self._stderr = self.log.open("wb") if self.log is not None else None
            try:
                self._process = subprocess.Popen(
                    args, cwd=self.cwd, env=self.env, stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE,
                    stderr=self._stderr if self._stderr is not None else subprocess.DEVNULL,
                    **flags)
            except BaseException:
                if self._stderr is not None:
                    self._stderr.close()
                    self._stderr = None
                raise
        try:
            if os.name == "nt":
                self._job = _WindowsJob(self._process.pid)
            self._reader = threading.Thread(target=self._read, args=(self._process.stdout,),
                                            name="visual-resident-reader", daemon=True)
            self._reader.start()
            assert self._process.stdin is not None
            self._process.stdin.write(b"go\n")
            self._process.stdin.flush()
            message = self._wait(lambda m: m.get("event") == "ready", timeout, should_stop)
            seconds = message.get("seconds")
            if not isinstance(seconds, (int, float)) or isinstance(seconds, bool):
                raise VisualError("Invalid resident worker ready message")
            self.load_seconds = float(seconds)
            self.memory = _memory_figures(message.get("memory"))
        except BaseException:
            self.kill()
            raise

    def _read(self, stream: Any) -> None:
        try:
            for raw in iter(stream.readline, b""):
                if not raw.startswith(_RESIDENT_PREFIX) or len(raw) > 1024 * 1024:
                    continue  # Library output; the channel itself is redirected away.
                try:
                    message = _json(raw[len(_RESIDENT_PREFIX):].strip())
                except ValueError:
                    message = {"event": "invalid"}
                self._messages.put(message if isinstance(message, dict) else {"event": "invalid"})
        except (OSError, ValueError):
            pass
        finally:
            self._messages.put(None)

    def _wait(self, accept: Callable[[dict[str, Any]], bool], timeout: float,
              should_stop: Stop) -> dict[str, Any]:
        deadline = time.monotonic() + timeout
        while True:
            _stop(should_stop)
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError("Resident visual worker deadline exceeded")
            try:
                message = self._messages.get(timeout=min(0.1, remaining))
            except queue.Empty:
                continue
            if message is None:
                raise VisualError("Resident visual worker exited")
            if not accept(message):
                raise VisualError("Unexpected resident visual worker message")
            return message

    def call(self, argv: list[str], *, seed: int, tmp: Path, timeout: float,
             should_stop: Stop = None) -> dict[str, Any]:
        """Run one job; any failure other than an orderly job error kills the tree."""
        with self._call:
            _stop(should_stop)  # Cancelled while another job held the worker.
            if not self.alive:
                raise VisualError("Resident visual worker is not running")
            self._next += 1
            identifier = self._next
            request = json.dumps({"op": "run", "id": identifier, "seed": seed,
                                  "argv": list(argv), "tmp": str(tmp)}).encode() + b"\n"
            try:
                try:
                    process = self._process
                    if process is None or process.stdin is None:
                        raise OSError("worker killed")
                    process.stdin.write(request)
                    process.stdin.flush()
                except (OSError, ValueError) as exc:  # ValueError: pipe closed by kill()
                    raise VisualError("Resident visual worker exited") from exc
                # Killing the tree for a cancelled job would fail the others with it.
                stop = should_stop and (lambda: self._users < 2 and should_stop())
                message = self._wait(lambda m: m.get("event") == "done"
                                     and m.get("id") == identifier, timeout, stop)
                ok, healthy = message.get("ok"), message.get("healthy")
                error = message.get("error")
                if (type(ok) is not bool or type(healthy) is not bool
                        or not (error is None or (isinstance(error, str)
                                                  and re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]{0,63}",
                                                                   error)))):
                    raise VisualError("Invalid resident visual worker reply")
            except BaseException:
                self.kill()
                raise
            self.jobs += 1
            self.memory = _memory_figures(message.get("memory"))
            if not healthy:
                self.kill()
            _stop(should_stop)
            if not ok:
                raise VisualError(f"Visual worker job failed: {error}")
            return message

    def kill(self) -> None:
        """Terminate the whole tree and wait for it; idempotent and thread-safe."""
        with self._state:
            process, job, stderr = self._process, self._job, self._stderr
            self._process = self._job = self._stderr = None
            if process is None:
                return
            try:
                try:
                    if process.stdin is not None:
                        process.stdin.close()
                except OSError:
                    pass
                if job is not None:
                    job.close()
                elif os.name != "nt":
                    try:
                        os.killpg(process.pid, signal.SIGKILL)
                    except ProcessLookupError:
                        pass
                elif process.poll() is None:
                    process.kill()
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired as exc:
                    raise VisualError("Resident worker tree did not terminate") from exc
            finally:
                if process.stdout is not None:
                    try:
                        process.stdout.close()
                    except OSError:
                        pass
                if stderr is not None:
                    stderr.close()
                if self._reader is not None:
                    self._reader.join(5)
                shutil.rmtree(self.scratch, ignore_errors=True)


def _memory_figures(value: Any) -> dict[str, int]:
    if not isinstance(value, dict):
        return {}
    return {key: item for key, item in value.items()
            if isinstance(key, str) and type(item) is int and item >= 0}


def _start_resident(command: list[str], *, cwd: Path, env: dict[str, str], scratch: Path,
                    log: Path | None, timeout: float, should_stop: Stop) -> ResidentWorker:
    """Seam for tests: start a resident worker and wait until its weights are loaded."""
    worker = ResidentWorker(command, cwd=cwd, env=env, scratch=scratch, log=log)
    worker.start(timeout=timeout, should_stop=should_stop)
    return worker


class VisualBackend:
    """Blocking cached-only visual stages. Missing deployment is diagnostic, not startup failure."""

    def __init__(self, config: Path, *, shippable_only: bool = False) -> None:
        self.config_path = Path(config).resolve()
        self.shippable_only = shippable_only
        #: Loaded resident workers by pipeline (opened/closed by the admission hosts).
        self.workers: dict[str, ResidentWorker] = {}
        self._workers_lock = threading.Lock()
        self._config: dict[str, Any] = {}
        self._config_error = ""
        #: (path, size, mtime) of GGUF files whose pinned SHA-256 matched (hashed once).
        self._hashed: set[tuple[str, int, int]] = set()
        try:
            config_data = _json(self.config_path.read_bytes())
            if not isinstance(config_data, dict):
                raise ValueError("Visual config must be an object")
            self._config = config_data
            packaged = [name for spec in RECONSTRUCTIONS.values() for name in (
                f"{spec.key}_checkout", f"{spec.key}_model",
                *(f"{support.key}_model" for support in spec.support),
                *((f"{spec.hub.key}_hub",) if spec.hub else ()),
                *(plugin.key for plugin in spec.plugins))]
            for key in ("python", "blender", "image_model", "tripo_model", "tripo_checkout",
                        "rig_checkout", "rig_checkpoint", "hf_home", "foreground_model",
                        "motion_checkout", "motion_models", "bvh_addon", *DUST_PATHS, *packaged):
                value = self._config.get(key)
                if isinstance(value, str) and value:
                    path = Path(value)
                    self._config[key] = str((self.config_path.parent / path).resolve())
        except (OSError, ValueError) as exc:
            self._config_error = str(exc)

    def _path(self, key: str) -> Path:
        value = self._config.get(key)
        if not isinstance(value, str) or not value:
            raise ValueError(f"Missing configured path: {key}")
        return Path(value)

    def _clips(self) -> list[dict[str, Any]]:
        doc = _json((WORKERS / "animations.json").read_bytes())
        clips = doc.get("clips") if isinstance(doc, dict) else None
        if not isinstance(clips, list) or len(clips) != 5:
            raise ValueError("Expected five motion clips")
        names = set()
        for clip in clips:
            if not isinstance(clip, dict):
                raise ValueError("Invalid motion clip")
            name = clip.get("id")
            if (not isinstance(name, str) or not re.fullmatch(r"[A-Za-z][A-Za-z0-9_]{0,63}", name)
                    or name.casefold() in names):
                raise ValueError("Invalid/duplicate motion ID")
            names.add(name.casefold())
            if (not isinstance(clip.get("prompt"), str) or not 1 <= len(clip["prompt"]) <= 1000
                    or type(clip.get("frames")) is not int or not 4 <= clip["frames"] <= 196
                    or clip["frames"] % 4 or type(clip.get("fps")) is not int
                    or clip["fps"] != 20 or type(clip.get("seed")) is not int
                    or not 0 <= clip["seed"] < 2 ** 32
                    or clip.get("root_motion") not in ("in_place", "travel")
                    or type(clip.get("loop")) is not bool):
                raise ValueError("Invalid motion specification")
        return clips

    def _verify_checkout(self, key: str, checkout: Path | None = None) -> None:
        """Require HEAD == ``<key>_revision``, no tracked changes and every submodule
        initialised at its recorded commit (regardless of local ignore settings)."""
        checkout = checkout or self._path(f"{key}_checkout")
        revision = self._config.get(f"{key}_revision")
        if not isinstance(revision, str) or not _SHA.fullmatch(revision):
            raise ValueError(f"Missing pinned revision: {key}")
        actual = subprocess.check_output(
            ["git", "-C", str(checkout), "rev-parse", "HEAD"], timeout=10,
            text=True, stderr=subprocess.DEVNULL,
        ).strip()
        dirty = subprocess.check_output(
            ["git", "-C", str(checkout), "status", "--porcelain", "--untracked-files=no",
             "--ignore-submodules=none"],
            timeout=10, text=True, stderr=subprocess.DEVNULL,
        ).strip()
        # "-" uninitialised (a plain folder would pass file checks), "+" moved, "U" conflict.
        submodules = subprocess.check_output(
            ["git", "-C", str(checkout), "submodule", "status", "--recursive"],
            timeout=10, text=True, stderr=subprocess.DEVNULL,
        )
        if any(line[:1] in ("-", "+", "U") for line in submodules.splitlines()):
            dirty = dirty or "submodule"
        if actual != revision or dirty:
            raise ValueError(f"Pinned source mismatch or tracked modifications: {key}")

    def _snapshot(self, directory: Path, revision_key: str, files: tuple[str, ...]) -> None:
        """Require each file plus its snapshot_download metadata naming the pinned commit."""
        revision = self._config.get(revision_key)
        if not isinstance(revision, str) or not _SHA.fullmatch(revision):
            raise ValueError(f"Missing pinned revision: {revision_key}")
        for name in files:
            path = directory / name
            if not path.is_file() or path.stat().st_size == 0:
                raise ValueError(f"Missing provisioned file: {path}")
            metadata = directory / ".cache/huggingface/download" / f"{name}.metadata"
            try:
                with metadata.open("r", encoding="utf-8") as stream:
                    pinned = stream.readline().strip()
            except OSError as exc:
                raise ValueError(f"Unpinned model snapshot file: {path}") from exc
            if pinned != revision:
                raise ValueError(f"Model snapshot revision mismatch: {path}")

    def _packaged(self, spec: Reconstruction, pins: bool) -> None:
        files = [self._path("python"), WORKERS / "launch.py", WORKERS / "sitecustomize.py",
                 WORKERS / "resident.py", WORKERS / "mesh_contract.py",
                 WORKERS / "foreground.py", WORKERS / "projection_bake.py",
                 WORKERS / spec.worker, *([WORKERS / spec.finish] if spec.finish else []),
                 *(self._path(f"{spec.key}_checkout") / name for name in spec.checkout_files)]
        checkouts: list[tuple[str, Path | None]] = [(spec.key, None)]
        if spec.hub is not None:
            repo = self._path(f"{spec.hub.key}_hub") / "hub" / spec.hub.repo
            files += [repo / name for name in spec.hub.repo_files]
            checkouts.append((spec.hub.key, repo))
        for path in files:
            if not path.is_file() or path.stat().st_size == 0:
                raise ValueError(f"Missing provisioned file: {path}")
        if spec.hub is not None:
            weight = self._hub_weight(spec.hub)
            if not weight.is_file() or weight.stat().st_size != spec.hub.weight_size:
                raise ValueError(f"Missing or wrong-size hub weight: {weight}")
        for plugin in spec.plugins:
            path = self._path(plugin.key)
            digest = self._config.get(f"{plugin.key}_sha256")
            if path.name != plugin.filename or not path.is_file():
                raise ValueError(f"Missing provisioned file: {path}")
            if not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
                raise ValueError(f"Missing pinned hash: {plugin.key}_sha256")
            if hashlib.sha256(path.read_bytes()).hexdigest() != digest:
                raise ValueError(f"Native plugin differs from its pinned hash: {path.name}")
        self._snapshot(self._path(f"{spec.key}_model"), f"{spec.key}_model_revision",
                       spec.model_files)
        for support in spec.support:
            directory = self._path(f"{support.key}_model")
            self._snapshot(directory, f"{support.key}_revision", support.files)
            for name, digest in support.code_sha256:
                if hashlib.sha256((directory / name).read_bytes()).hexdigest() != digest:
                    raise ValueError(f"Remote-code file differs from its pinned hash: {name}")
        for key, checkout in checkouts:
            if pins:
                self._verify_checkout(key, checkout)
            elif not _SHA.fullmatch(str(self._config.get(f"{key}_revision", ""))):
                raise ValueError(f"Missing pinned revision: {key}")

    def _dust(self, *, hashes: bool) -> None:
        """Dust files, pins and sizes; ``hashes`` also checks the GGUF SHA-256 pins (once
        per file version: 3.8 GB take seconds to hash, and each load would repeat it)."""
        files = [self._path("blender"), self._path("llama_server"),
                 *(WORKERS / name for name in ("launch.py", "sitecustomize.py", "resident.py",
                                               "mesh_contract.py", "dust_program.py",
                                               "dust_build.py")),
                 self._path("sand3d_lib") / "sand3d" / "__init__.py"]
        for path in files:
            if not path.is_file() or path.stat().st_size == 0:
                raise ValueError(f"Missing provisioned file: {path}")
        for key in ("dust_model_revision", "sand3d_revision"):
            if not _SHA.fullmatch(str(self._config.get(key, ""))):
                raise ValueError(f"Missing pinned revision: {key}")
        for key in ("dust_model", "dust_mmproj"):
            path = self._path(key)
            digest = self._config.get(f"{key}_sha256")
            if not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
                raise ValueError(f"Missing pinned hash: {key}_sha256")
            if not path.is_file() or path.stat().st_size == 0:
                raise ValueError(f"Missing provisioned file: {path}")
            stat = path.stat()
            version = (str(path), stat.st_size, stat.st_mtime_ns)
            if hashes and version not in self._hashed:
                sha = hashlib.sha256()
                with path.open("rb") as stream:
                    for block in iter(lambda: stream.read(16 * 1024 * 1024), b""):
                        sha.update(block)
                if sha.hexdigest() != digest:
                    raise ValueError(f"Model file differs from its pinned hash: {path.name}")
                self._hashed.add(version)

    def _open_dust(self, should_stop: Stop) -> Any:
        """Start the Dust worker (model server + Blender builder) after the hash check."""
        from .visual_dust import SLOT_CONTEXT, SLOTS, start_dust

        try:
            self._dust(hashes=True)
        except (OSError, ValueError) as exc:
            raise VisualError(f"Visual stage unavailable: {exc}") from exc
        scratch = Path(tempfile.mkdtemp(prefix="echocradle-dust-")).resolve()
        try:
            # The stdlib-only process gate runs on this interpreter: Dust needs no
            # worker virtual environment (model server and Blender are native).
            env = self._environment(scratch, 0, python=Path(sys.executable), hf_home=scratch)
            server = self._path("llama_server")
            log_dir = None
            debug_root = os.environ.get("ECHOCRADLE_VISUAL_DEBUG_DIR")
            if debug_root:
                stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S.%fZ")
                log_dir = Path(debug_root).resolve() / f"{stamp}-object_3d-dust"
                log_dir.mkdir(parents=True, exist_ok=True)
                env["PYTHONUNBUFFERED"] = "1"
            return start_dust(
                server=[str(server), "-m", str(self._path("dust_model")),
                        "--mmproj", str(self._path("dust_mmproj")), "-ngl", "99",
                        "-np", str(SLOTS), "-c", str(SLOTS * SLOT_CONTEXT),
                        # Weights are copied to VRAM: no mmap pages, no prompt cache (each
                        # picture is new), so RAM stays at the measured 0.85 GB.
                        "--load-mode", "none", "--cache-ram", "0",
                        "--jinja", "--no-webui"],
                builder=[str(self._path("blender")), "--background", "--factory-startup",
                         "--python-exit-code", "1", "--python", str(WORKERS / "dust_build.py"),
                         "--", "--workers", str(WORKERS),
                         "--sand3d", str(self._path("sand3d_lib"))],
                cwd=server.parent, env=env, scratch=scratch, log_dir=log_dir,
                timeout=self._config.get("timeout_seconds", 600), should_stop=should_stop)
        except BaseException:
            shutil.rmtree(scratch, ignore_errors=True)
            raise

    def _hub_weight(self, hub: TorchHub) -> Path:
        return self._path(f"{hub.key}_hub") / "hub" / "checkpoints" / hub.weight

    def _deployment(self, stage: str, pipeline_id: str, *, pins: bool = True) -> None:
        """Raise ValueError/OSError/SubprocessError when a pipeline is not deployed.

        ``pins=False`` skips git execution (catalog discovery); every other key,
        file and snapshot revision is still checked.
        """
        if pipeline_id not in VISUAL_PIPELINES.get(stage, ()):
            raise ValueError(f"Unknown {stage} pipeline: {pipeline_id}")
        if self.shippable_only:
            raise ValueError("Experimental visual stages forbidden in shippable_only mode")
        if self._config_error:
            raise ValueError(self._config_error)
        timeout = self._config.get("timeout_seconds", 600)
        if type(timeout) is not int or not 1 <= timeout <= 1800:
            raise ValueError("timeout_seconds must be 1..1800 (whole stage budget)")
        if pipeline_id in RECONSTRUCTIONS:
            self._packaged(RECONSTRUCTIONS[pipeline_id], pins)
            return
        if stage == "object_3d":
            self._dust(hashes=False)
            return
        files = [self._path("python"), WORKERS / "launch.py", WORKERS / "sitecustomize.py"]
        directories = [self._path("hf_home"), self._path("foreground_model")]
        checkouts = []
        if stage == "image":
            model = self._path("image_model")
            files += [WORKERS / "resident.py", WORKERS / "dreamshaper_worker.py",
                      WORKERS / "menu_frames.py",
                      model / "model_index.json",
                      model / "scheduler/scheduler_config.json", model / "tokenizer/vocab.json",
                      model / "tokenizer/merges.txt", model / "tokenizer/tokenizer_config.json",
                      model / "unet/config.json", model / "vae/config.json",
                      model / "text_encoder/config.json",
                      model / "unet/diffusion_pytorch_model.fp16.safetensors",
                      model / "vae/diffusion_pytorch_model.fp16.safetensors",
                      model / "text_encoder/model.fp16.safetensors"]
        elif stage == "image_to_3d":
            model = self._path("tripo_model")
            files += [WORKERS / "triposr_worker.py", model / "config.yaml",
                      model / "model.ckpt", self._path("foreground_model") / "u2netp.onnx",
                      Path(__file__).with_name("visual_workers") / "seed_worker.py"]
            checkouts = ["tripo"]
            cache = self._path("hf_home") / "hub/models--facebook--dino-vitb16/snapshots"
            # TripoSR constructs ViT from config; its own checkpoint contains DINO weights.
            if not any((p / "config.json").is_file() for p in cache.glob("*")):
                raise ValueError("Missing cached TripoSR DINO dependency")
        else:  # animate_3d; membership was checked against VISUAL_PIPELINES above.
            files += [self._path("blender"), self._path("rig_checkpoint"), BRIDGE,
                      *[WORKERS / name for name in (
                          "resident.py", "animation_worker.py",
                          "rig_worker.py", "humanoid.py", "inspect_render.py",
                          "texture_bake.py",
                          "motion_worker.py", "retarget_motion.py", "validate_playback.py",
                          "verify_result.py")],
                      self._path("rig_checkout") / "bpy_server.py",
                      self._path("rig_checkout") / "experiments/skin_vae_2_10_32768/last.ckpt",
                      self._path("rig_checkout") / "models/Qwen3-0.6B/config.json",
                      self._path("bvh_addon") / "io_anim_bvh/__init__.py"]
            models = self._path("motion_models")
            files += [models / "ViT-B-32.pt"]
            for name, checkpoint in (
                ("rvq_nq6_dc512_nc512_noshare_qdp0.2", "net_best_fid.tar"),
                ("t2m_nlayer8_nhead6_ld384_ff1024_cdp0.1_rvq6ns", "latest.tar"),
                ("tres_nlayer8_ld384_ff1024_rvq6ns_cdp0.2_sw", "net_best_fid.tar"),
            ):
                files += [models / "t2m" / name / "opt.txt",
                          models / "t2m" / name / "model" / checkpoint]
            vq = models / "t2m/rvq_nq6_dc512_nc512_noshare_qdp0.2/meta"
            files += [vq / "mean.npy", vq / "std.npy"]
            directories += [self._path("hf_home")]
            checkouts = ["rig", "motion"]
            if self._config.get("texture_resolution", 1024) not in (512, 1024, 2048):
                raise ValueError("Unsupported texture_resolution")
            self._clips()
        for path in files:
            if not path.is_file() or path.stat().st_size == 0:
                raise ValueError(f"Missing provisioned file: {path}")
        for path in directories:
            if not path.is_dir():
                raise ValueError(f"Missing provisioned directory: {path}")
        for key in checkouts:
            if pins:
                self._verify_checkout(key)
            elif not _SHA.fullmatch(str(self._config.get(f"{key}_revision", ""))):
                raise ValueError(f"Missing pinned revision: {key}")

    def pipeline_availability(self, stage: str, pipeline_id: str, *,
                              pins: bool = True) -> dict[str, Any]:
        """Non-inferencing deployment check of one pipeline; never raises for absence."""
        try:
            self._deployment(stage, pipeline_id, pins=pins)
        except (OSError, ValueError, subprocess.SubprocessError) as exc:
            return {"available": False, "reasons": [str(exc)]}
        return {"available": True, "reasons": []}

    def availability(self) -> dict[str, dict[str, Any]]:
        """Per-pipeline checks. Does not certify CUDA/ABI or model licenses."""
        return {pipeline: self.pipeline_availability(stage, pipeline)
                for stage, pipelines in VISUAL_PIPELINES.items() for pipeline in pipelines}

    def _environment(self, scratch: Path, seed: int, *, python: Path,
                     hf_home: Path) -> dict[str, str]:
        env = dict(os.environ)
        # Inherited cache overrides would redirect remote-code/module copies away
        # from the configured (or per-job) HF home.
        for key in ("PYTHONPATH", "PYTHONHOME", "HF_TOKEN", "HUGGING_FACE_HUB_TOKEN",
                    "ECHOCRADLE_VISUAL_LOG", "HF_MODULES_CACHE", "HF_HUB_CACHE",
                    "HUGGINGFACE_HUB_CACHE", "TRANSFORMERS_CACHE", "HF_DATASETS_CACHE",
                    "TORCH_HOME", "XDG_CACHE_HOME"):
            env.pop(key, None)
        for key in list(env):
            if key.lower() in ("http_proxy", "https_proxy", "all_proxy"):
                env.pop(key)
        env.update(HF_HUB_OFFLINE="1", TRANSFORMERS_OFFLINE="1", DIFFUSERS_OFFLINE="1",
                   HF_HUB_DISABLE_TELEMETRY="1", HF_HUB_DISABLE_IMPLICIT_TOKEN="1",
                   DO_NOT_TRACK="1", GRADIO_ANALYTICS_ENABLED="False", WANDB_MODE="disabled",
                   NO_PROXY="localhost,127.0.0.1,::1", HF_HOME=str(hf_home),
                   PYTHONNOUSERSITE="1", PYTHONHASHSEED=str(seed),
                   ECHOCRADLE_VISUAL_PYTHON=str(python), PYTHONPATH=str(WORKERS),
                   TMP=str(scratch), TEMP=str(scratch), TMPDIR=str(scratch))
        if "foreground_model" in self._config:
            env["U2NET_HOME"] = str(self._path("foreground_model"))
        return env

    def _resident_command(self, pipeline_id: str) -> tuple[list[str], Path, bool]:
        """(resident.py command, interpreter, packaged?) with only load-time arguments."""
        if pipeline_id == DREAMSHAPER:
            python = self._path("python")
            return ([str(python), str(WORKERS / "resident.py"),
                     str(WORKERS / "dreamshaper_worker.py"),
                     "--model", str(self._path("image_model"))], python, False)
        python = self._path("python")
        if pipeline_id == ANIMATION:
            command = [str(python), str(WORKERS / "resident.py"),
                       str(WORKERS / "animation_worker.py")]
            for name in ("rig_checkout", "rig_checkpoint", "motion_checkout", "motion_models"):
                command += [f"--{name.replace('_', '-')}", str(self._path(name))]
            return command, python, False
        spec = RECONSTRUCTIONS[pipeline_id]
        command = [str(python), str(WORKERS / "resident.py"), str(WORKERS / spec.worker),
                   "--checkout", str(self._path(f"{spec.key}_checkout")),
                   "--model", str(self._path(f"{spec.key}_model")),
                   "--pipeline-id", spec.pipeline_id,
                   "--model-revision", self._config[f"{spec.key}_model_revision"],
                   "--source-revision", self._config[f"{spec.key}_revision"]]
        for support in spec.support:
            command += [f"{support.flag}-model", str(self._path(f"{support.key}_model")),
                        f"{support.flag}-revision", self._config[f"{support.key}_revision"]]
        if spec.hub is not None:
            hub = spec.hub
            command += [f"{hub.flag}-repo",
                        str(self._path(f"{hub.key}_hub") / "hub" / hub.repo),
                        f"{hub.flag}-weights", str(self._hub_weight(hub)),
                        f"{hub.flag}-sha256", hub.weight_sha256,
                        f"{hub.flag}-revision", self._config[f"{hub.key}_revision"]]
        for plugin in spec.plugins:  # The worker re-checks the hash before loading.
            command += [plugin.flag, str(self._path(plugin.key)), f"{plugin.flag}-sha256",
                        self._config[f"{plugin.key}_sha256"]]
        return command, python, True

    def close_worker(self, pipeline_id: str) -> None:
        """Kill a pipeline's resident worker tree (its memory is released on return)."""
        with self._workers_lock:
            worker = self.workers.pop(pipeline_id, None)
        if worker is not None:
            worker.kill()

    def open_worker(self, stage: str, pipeline_id: str,
                    should_stop: Stop = None) -> ResidentWorker:
        """(Re)start a pipeline's resident worker; blocks until its weights are loaded.

        The deployment (including git pins) is verified first and again before every
        job. The worker gets a private scratch directory for its lifetime (TMP, and
        for packaged workers an empty HF home for pinned remote code), removed when
        the tree is killed. PYTHONHASHSEED is fixed; RNGs are reset per job.
        """
        if pipeline_id not in RESIDENT_PIPELINES:
            raise VisualError(f"{pipeline_id} has no resident worker")
        self.close_worker(pipeline_id)
        if pipeline_id == DUST:
            try:
                self._deployment(stage, pipeline_id)
            except (OSError, ValueError, subprocess.SubprocessError) as exc:
                raise VisualError(f"Visual stage unavailable: {exc}") from exc
            dust = self._open_dust(should_stop)
            with self._workers_lock:
                previous = self.workers.get(pipeline_id)
                self.workers[pipeline_id] = dust
            if previous is not None:
                previous.kill()
            return dust
        try:
            self._deployment(stage, pipeline_id)
        except (OSError, ValueError, subprocess.SubprocessError) as exc:
            raise VisualError(f"Visual stage unavailable: {exc}") from exc
        command, python, packaged = self._resident_command(pipeline_id)
        scratch = Path(tempfile.mkdtemp(prefix="echocradle-resident-")).resolve()
        try:
            if packaged:
                hf_home = scratch / "hf-home"
                hf_home.mkdir()
            else:
                hf_home = self._path("hf_home")
            env = self._environment(scratch, 0, python=python, hf_home=hf_home)
            spec = RECONSTRUCTIONS.get(pipeline_id)
            if spec is not None and spec.hub is not None:
                # Read-only offline hub; anything absent from it would need a download,
                # which the network guard refuses.
                env["TORCH_HOME"] = str(self._path(f"{spec.hub.key}_hub"))
            log = None
            debug_root = os.environ.get("ECHOCRADLE_VISUAL_DEBUG_DIR")
            if debug_root:
                root = Path(debug_root).resolve()
                root.mkdir(parents=True, exist_ok=True)
                stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S.%fZ")
                log = root / f"{stamp}-{pipeline_id.replace(':', '-')}-resident.stderr.log"
                env["PYTHONUNBUFFERED"] = "1"
            worker = _start_resident(command, cwd=scratch, env=env, scratch=scratch, log=log,
                                     timeout=self._config.get("timeout_seconds", 600),
                                     should_stop=should_stop)
        except BaseException:
            shutil.rmtree(scratch, ignore_errors=True)
            raise
        with self._workers_lock:
            previous = self.workers.get(pipeline_id)
            self.workers[pipeline_id] = worker
        if previous is not None:
            previous.kill()
        return worker

    def _execute(self, stage: str, pipeline_id: str, output: Path, seed: int,
                 should_stop: Stop, build: Callable[..., Path]) -> Path:
        """Run one job in a private scratch folder; validate, then publish atomically.

        ``build(scratch, run, call)``: ``run(command)`` starts a per-job worker tree,
        ``call(argv)`` sends one job to the loaded resident worker. Both share the
        stage deadline and the cancellation callback.
        """
        if type(seed) is not int or not 0 <= seed < 2 ** 32:
            raise ValueError("seed must be an unsigned 32-bit integer")
        worker = self.workers.get(pipeline_id) if pipeline_id in RESIDENT_PIPELINES else None
        _stop(should_stop)
        debug = None
        debug_root = os.environ.get("ECHOCRADLE_VISUAL_DEBUG_DIR")
        if debug_root:
            root = Path(debug_root).resolve()
            root.mkdir(parents=True, exist_ok=True)
            stamp = datetime.now(timezone.utc).strftime("%Y%m%dT%H%M%S.%fZ")
            debug = Path(tempfile.mkdtemp(prefix=f"{stamp}-{stage}-", dir=root))
        status, error = "failed", None
        worker_count = 0
        resident_report: dict[str, Any] = {}
        try:
            try:
                self._deployment(stage, pipeline_id)
            except (OSError, ValueError, subprocess.SubprocessError) as exc:
                raise VisualError(f"Visual stage unavailable: {exc}") from exc
            if pipeline_id in RESIDENT_PIPELINES and (worker is None or not worker.alive):
                raise VisualError(f"Resident visual worker for {pipeline_id} is not loaded")
            output = Path(output).absolute()
            output.parent.mkdir(parents=True, exist_ok=True)
            with tempfile.TemporaryDirectory(prefix=".visual-", dir=output.parent) as folder:
                scratch = Path(folder).resolve()
                try:
                    if pipeline_id in RECONSTRUCTIONS:
                        # Packaged workers get an empty per-job HF home (remote
                        # code module cache); models come from explicit paths.
                        hf_home = scratch / "hf-home"
                        hf_home.mkdir()
                        env = self._environment(scratch, seed, hf_home=hf_home,
                                                python=self._path("python"))
                    else:
                        env = self._environment(scratch, seed, python=self._path("python"),
                                                hf_home=self._path("hf_home"))
                    deadline = time.monotonic() + self._config.get("timeout_seconds", 600)

                    def remaining() -> float:
                        _stop(should_stop)
                        left = deadline - time.monotonic()
                        if left <= 0:
                            raise TimeoutError("Visual stage deadline exceeded")
                        return left

                    def run(command: list[str]) -> None:
                        nonlocal worker_count
                        left = remaining()
                        worker_count += 1
                        worker_env = env
                        if debug is not None:
                            worker_env = dict(env, PYTHONUNBUFFERED="1")
                            worker_env["ECHOCRADLE_VISUAL_LOG"] = str(
                                debug / f"worker-{worker_count:03d}"
                            )
                        _run_process(command, cwd=scratch, env=worker_env,
                                     timeout=left, should_stop=should_stop)

                    def call(argv: list[str]) -> dict[str, Any]:
                        nonlocal worker_count, resident_report
                        left = remaining()
                        worker_count += 1
                        assert worker is not None
                        reply = worker.call(argv, seed=seed, tmp=scratch, timeout=left,
                                            should_stop=should_stop)
                        report = reply.get("report")
                        resident_report = report if isinstance(report, dict) else {}
                        return reply

                    with getattr(worker, "using", nullcontext)():
                        artifact = build(scratch, run, call)
                    media = "image/png" if stage == "image" else "model/gltf-binary"
                    _read_visual(artifact, media)
                    _stop(should_stop)
                    if time.monotonic() >= deadline:
                        raise TimeoutError("Visual stage deadline exceeded")
                    if debug is not None:
                        # Snapshot before atomic publication moves the final artifact.
                        shutil.copytree(scratch, debug / "scratch")
                    artifact.replace(output)
                    status = "success"
                finally:
                    if debug is not None and status != "success":
                        shutil.copytree(scratch, debug / "scratch", dirs_exist_ok=True)
        except BaseException as exc:
            status = "cancelled" if isinstance(exc, VisualCancelled) else "failed"
            # Never serialize commands, environment, exception text or tracebacks:
            # these can contain credentials. Preserve the chain for service logging.
            error = {"type": type(exc).__name__}
            raise
        finally:
            if debug is not None:
                manifest = dict(stage=stage, pipeline_id=pipeline_id, seed=seed,
                                status=status, error=error, workers=worker_count,
                                resident=worker is not None, report=resident_report)
                (debug / "manifest.json").write_text(
                    json.dumps(manifest, indent=2) + "\n", encoding="utf-8"
                )
        return output

    def generate_image(self, text: str, output: Path, *, seed: int, pipeline_id: str,
                       negative_prompt: str = "", pose: str | None = None,
                       frame: str | None = None,
                       should_stop: Stop = None) -> Path:
        if not isinstance(text, str) or not 1 <= len(text) <= 24576:
            raise ValueError("text must contain 1..24576 characters")
        if not isinstance(negative_prompt, str) or len(negative_prompt) > 24576:
            raise ValueError("negative_prompt must contain at most 24576 characters")
        if pose not in (None, "standing"):
            raise ValueError("pose must be standing or absent")
        if frame is not None and (frame not in FRAMES or pose):
            raise ValueError("frame must be panel or button, without a pose")

        def build(scratch: Path, run: Callable[..., None], call: Callable[..., Any]) -> Path:
            spec = scratch / "spec.json"
            spec.write_text(json.dumps(dict(prompt=text, negative_prompt=negative_prompt,
                                           seed=seed, width=512, height=512, steps=35,
                                           guidance=8.0, pose=pose, frame=frame)), encoding="utf-8")
            result = scratch / "reference.png"
            call(["--spec", str(spec), "--output", str(result)])
            return result

        return self._execute("image", pipeline_id, output, seed, should_stop, build)

    def generate_3d(self, image: Path, output: Path, *, seed: int, pipeline_id: str,
                    should_stop: Stop = None) -> Path:
        """Reconstruct one PNG with the pipeline selected for this host (living subjects:
        an image_to_3d reconstruction; objects: Dust, stage ``object_3d``)."""
        spec = RECONSTRUCTIONS.get(pipeline_id)
        stage = "object_3d" if pipeline_id in VISUAL_PIPELINES["object_3d"] else "image_to_3d"

        def build(scratch: Path, run: Callable[..., None], call: Callable[..., Any]) -> Path:
            source = scratch / "input.png"
            source.write_bytes(_read_visual(Path(image), "image/png"))
            result = scratch / "mesh.glb"
            if stage == "object_3d":
                worker = self.workers.get(pipeline_id)
                if worker is None or not worker.alive:
                    raise VisualError("Dust worker is not loaded")
                provenance = dict(
                    backend="dust-sand3d", pipeline_id=pipeline_id,
                    model_revision=self._config["dust_model_revision"],
                    source_revision=self._config["sand3d_revision"], seed=seed,
                    settings={"weights": "Q4_K_M", "slots": worker.slots, "decoding": "greedy",
                              "texture": "material palette"})
                report = worker.generate(
                    source.read_bytes(), result, seed=seed, tmp=scratch, provenance=provenance,
                    deadline=time.monotonic() + self._config.get("timeout_seconds", 600),
                    should_stop=should_stop)
                # Numbers only (tokens, timings, parts); kept with the debug scratch copy.
                (scratch / "report.json").write_text(json.dumps(report), encoding="utf-8")
                data = _read_visual(result, "model/gltf-binary")
                try:
                    mesh_contract.check_glb(data, pipeline_id=pipeline_id)
                except mesh_contract.ContractError as exc:
                    raise VisualError(f"Dust build broke the mesh contract: {exc}") from exc
                return result
            if spec is None:
                seeded = WORKERS / "seed_worker.py"
                run([str(self._path("python")), str(seeded), str(seed),
                     str(WORKERS / "triposr_worker.py"),
                     "--checkout", str(self._path("tripo_checkout")), "--model",
                     str(self._path("tripo_model")), "--input", str(source),
                     "--output", str(result)])
                return result
            call(["--input", str(source), "--output", str(result), "--seed", str(seed)])
            if spec.finish:
                run([str(self._path("python")), str(WORKERS / spec.finish),
                     "--output", str(result)])
            data = _read_visual(result, "model/gltf-binary")
            try:
                mesh_contract.check_glb(data, pipeline_id=spec.pipeline_id)
            except mesh_contract.ContractError as exc:
                raise VisualError(f"Reconstruction broke the mesh contract: {exc}") from exc
            return result

        return self._execute(stage, pipeline_id, output, seed, should_stop, build)

    def animate_3d(self, mesh: Path, output: Path, *, seed: int, pipeline_id: str,
                   should_stop: Stop = None) -> Path:
        def build(scratch: Path, run: Callable[..., None], call: Callable[..., Any]) -> Path:
            source = scratch / "input.glb"
            data = _read_visual(Path(mesh), "model/gltf-binary")
            extras = _glb(data)["asset"].get("extras")
            blender = [str(self._path("blender")), "--background", "--factory-startup",
                       "--python-exit-code", "1", "--python"]
            if isinstance(extras, dict) and extras.get("contract") == mesh_contract.CONTRACT:
                # The rig chain is proven on TripoSR's Z-up, vertex-coloured output. A
                # normalised scene-contract character (TripoSG/TRELLIS) is bridged into
                # that form first: texture sampled to vertex colours, geometry Z-up.
                contract = scratch / "contract.glb"
                contract.write_bytes(data)
                run([*blender, str(BRIDGE), "--", "--input", str(contract),
                     "--output", str(source)])
                _read_visual(source, "model/gltf-binary")
            else:
                source.write_bytes(data)
            # The rig worker samples skeletons until one is a mappable humanoid.
            rigged = scratch / "rigged.glb"
            call(["rig", "--input", str(source), "--output", str(rigged), "--seed", str(seed)])
            _read_visual(rigged, "model/gltf-binary")
            spec = scratch / "spec.json"
            spec.write_text(json.dumps({"id": "visual", "height_m": 1.7}), encoding="utf-8")
            motions = scratch / "motions"
            specs = scratch / "motion_specs.json"
            clips = [dict(clip, seed=(seed + index) % (2 ** 32))
                     for index, clip in enumerate(self._clips())]
            specs.write_text(json.dumps(clips), encoding="utf-8")
            call(["motion", "--specs", str(specs), "--output", str(motions)])
            for clip in clips:
                bvh = motions / clip["id"] / "motion.bvh"
                if not bvh.is_file() or not bvh.stat().st_size:
                    raise VisualError("Motion worker did not produce BVH")
                clip["bvh"] = str(bvh)
            motion_set = scratch / "motion_set.json"
            motion_set.write_text(json.dumps(clips), encoding="utf-8")
            prepared = scratch / "prepared"
            prepared.mkdir()
            run([*blender, str(WORKERS / "inspect_render.py"), "--", "--input", str(rigged),
                 "--output", str(prepared), "--spec", str(spec), "--source-up", "triposr-z",
                 "--texture-resolution", str(self._config.get("texture_resolution", 1024))])
            character = prepared / "SK_visual.glb"
            _read_visual(character, "model/gltf-binary")
            run([*blender, str(WORKERS / "retarget_motion.py"), "--", "--character",
                 str(character), "--motion-set", str(motion_set), "--asset-id", "visual",
                 "--bvh-addon", str(self._path("bvh_addon")), "--output", str(scratch)])
            result = scratch / "SK_visual.glb"
            data = _read_visual(result, "model/gltf-binary")
            self._validate_animation(_glb(data), [clip["id"] for clip in clips])
            report = scratch / "playback.json"
            run([*blender, str(WORKERS / "validate_playback.py"), "--", "--input",
                 str(result), "--clips", str(motion_set), "--report", str(report)])
            if not report.is_file():
                raise VisualError("Playback validation did not produce a report")
            return result

        return self._execute("animate_3d", pipeline_id, output, seed, should_stop, build)

    @staticmethod
    def _validate_animation(doc: dict[str, Any], names: list[str]) -> None:
        primitives = [p for mesh in doc.get("meshes", []) for p in mesh.get("primitives", [])]
        animations = doc.get("animations", [])
        if (len(doc.get("skins", [])) != 1 or not primitives
                or sorted(a.get("name", "") for a in animations) != sorted(names)
                or any(not a.get("channels") for a in animations)):
            raise VisualError("Missing learned rig or expected animation clips")
        for primitive in primitives:
            if not {"JOINTS_0", "WEIGHTS_0", "TEXCOORD_0"} <= set(primitive.get("attributes", {})):
                raise VisualError("Missing skin weights or texture coordinates")
            try:
                material = doc["materials"][primitive["material"]]
                texture = material["pbrMetallicRoughness"]["baseColorTexture"]["index"]
                image = doc["images"][doc["textures"][texture]["source"]]
                if "bufferView" not in image:
                    raise ValueError("Missing embedded texture")
            except (KeyError, IndexError, TypeError, ValueError) as exc:
                raise VisualError("Missing embedded base-colour texture") from exc