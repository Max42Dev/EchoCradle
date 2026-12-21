"""Visual contracts with synthetic containers, fake workers and no model inference."""
from __future__ import annotations

import hashlib
import json
import os
import runpy
import shutil
import socket
import struct
import sys
import zlib
from pathlib import Path
from unittest.mock import Mock

import pytest

import orchestrator.visual as visual
from orchestrator import ModelOrchestrator
from orchestrator.config import ConfigurationError, OrchestratorConfig
from orchestrator.pipelines import PipelineCatalog
from orchestrator.probe import ProbeReport
from orchestrator.resolution import ResolutionError
from orchestrator.visual import VisualBackend, VisualCancelled, VisualError, validate_visual

IMAGE, TRIPOSR, ANIMATION = "dreamshaper-8:cuda", "triposr:cuda", "unirig-retarget:cuda"


@pytest.fixture(autouse=True)
def isolated_debug_environment(monkeypatch):
    monkeypatch.delenv("ECHOCRADLE_VISUAL_DEBUG_DIR", raising=False)
    monkeypatch.delenv("ECHOCRADLE_VISUAL_LOG", raising=False)


def chunk(kind: bytes, data: bytes) -> bytes:
    return struct.pack(">I", len(data)) + kind + data + struct.pack(
        ">I", zlib.crc32(kind + data) & 0xFFFFFFFF
    )


def png() -> bytes:
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(b"\0\xff\0\0")) + chunk(b"IEND", b""))


def glb(doc: dict | None = None, binary: bytes = b"") -> bytes:
    doc = {"asset": {"version": "2.0"}} if doc is None else doc
    payload = json.dumps(doc).encode()
    payload += b" " * (-len(payload) % 4)
    body = struct.pack("<I4s", len(payload), b"JSON") + payload
    if binary:
        binary += b"\0" * (-len(binary) % 4)
        body += struct.pack("<I4s", len(binary), b"BIN\0") + binary
    return struct.pack("<4sII", b"glTF", 2, len(body) + 12) + body


def animated() -> bytes:
    image = png()
    return glb({
        "asset": {"version": "2.0"}, "buffers": [{"byteLength": len(image)}],
        "bufferViews": [{"buffer": 0, "byteLength": len(image)}],
        "images": [{"bufferView": 0, "mimeType": "image/png"}],
        "textures": [{"source": 0}],
        "materials": [{"pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}}],
        "skins": [{"joints": [0]}],
        "meshes": [{"primitives": [{"attributes": {
            "JOINTS_0": 0, "WEIGHTS_0": 1, "TEXCOORD_0": 2}, "material": 0}]}],
        "animations": [{"name": name, "channels": [{}]}
                       for name in ("Idle", "Walk", "Run", "Jump", "Attack")],
    }, image)


class ForwardingResident:
    """Resident-worker stand-in: each job runs the (patched) per-job ``_run_process``.

    The forwarded command is the resident start command followed by the job argv, so
    per-job fakes keep seeing ``--output`` etc.; the environment is the worker's own.
    """

    def __init__(self, command, *, cwd, env, scratch, log, **_):
        self.command, self.cwd, self.env, self.scratch, self.log = (
            list(command), cwd, env, scratch, log)
        self.alive = True
        self.jobs = 0
        self.memory: dict = {}
        self.load_seconds = 0.0
        self.calls: list[list[str]] = []
        self.seeds: list[int] = []

    def call(self, argv, *, seed, tmp, timeout, should_stop=None):
        self.calls.append(list(argv))
        self.seeds.append(seed)
        visual._run_process([*self.command, *argv], cwd=tmp, env=self.env, timeout=timeout,
                            should_stop=should_stop)
        self.jobs += 1
        return {"event": "done", "ok": True, "healthy": True, "report": {"seconds": 1.0}}

    def kill(self):
        self.alive = False
        shutil.rmtree(self.scratch, ignore_errors=True)


#: SHA-256 of the b"fixture" stand-in files.
FIXTURE_DIGEST = hashlib.sha256(b"fixture").hexdigest()


@pytest.fixture
def resident(monkeypatch):
    """Patch resident worker start-up; returns every started stand-in in order."""
    started: list[ForwardingResident] = []

    def start(command, **kwargs):
        worker = ForwardingResident(command, **kwargs)
        started.append(worker)
        return worker

    monkeypatch.setattr(visual, "_start_resident", start)
    return started


@pytest.fixture
def backend(tmp_path, monkeypatch, resident):
    """A full fake deployment, exercising real deployment checks except git execution.

    The image pipeline's resident worker is loaded, as its admission host would do.
    """
    revision = "a" * 40
    config = {}
    for name in ("python", "blender", "image_model", "tripo_model", "tripo_checkout",
                 "rig_checkout", "rig_checkpoint", "hf_home", "foreground_model",
                 "motion_checkout", "motion_models", "bvh_addon", "animation_spec"):
        config[name] = name
    config.update({f"{key}_revision": revision for key in ("tripo", "rig", "motion")})
    config.update(timeout_seconds=60, texture_resolution=512)
    # Dust (objects): model server, GGUF weights pinned by hash, sand3d in Blender.
    config.update(llama_server="llama/llama-server.exe", dust_model="dust/model.gguf",
                  dust_mmproj="dust/mmproj.gguf", sand3d_lib="sand3d_lib",
                  dust_model_revision=revision, sand3d_revision=revision,
                  dust_model_sha256=FIXTURE_DIGEST, dust_mmproj_sha256=FIXTURE_DIGEST)
    config_path = tmp_path / "automatic.local.json"
    config_path.write_text(json.dumps(config))

    def file(name):
        path = tmp_path / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("fixture")

    for name in ("python", "blender", "rig_checkpoint",
                 "rig_checkout/bpy_server.py",
                 "rig_checkout/experiments/skin_vae_2_10_32768/last.ckpt",
                 "rig_checkout/models/Qwen3-0.6B/config.json", "bvh_addon/io_anim_bvh/__init__.py",
                 "foreground_model/u2netp.onnx", "tripo_model/config.yaml",
                 "tripo_model/model.ckpt", "motion_models/ViT-B-32.pt",
                 "hf_home/hub/models--facebook--dino-vitb16/snapshots/rev/config.json",
                 "llama/llama-server.exe", "dust/model.gguf", "dust/mmproj.gguf",
                 "sand3d_lib/sand3d/__init__.py"):
        file(name)
    for name in ("model_index.json", "scheduler/scheduler_config.json", "tokenizer/vocab.json",
                 "tokenizer/merges.txt", "tokenizer/tokenizer_config.json", "unet/config.json",
                 "vae/config.json", "text_encoder/config.json",
                 "unet/diffusion_pytorch_model.fp16.safetensors",
                 "vae/diffusion_pytorch_model.fp16.safetensors",
                 "text_encoder/model.fp16.safetensors"):
        file(f"image_model/{name}")
    for name, checkpoint in (
        ("rvq_nq6_dc512_nc512_noshare_qdp0.2", "net_best_fid.tar"),
        ("t2m_nlayer8_nhead6_ld384_ff1024_cdp0.1_rvq6ns", "latest.tar"),
        ("tres_nlayer8_ld384_ff1024_rvq6ns_cdp0.2_sw", "net_best_fid.tar"),
    ):
        file(f"motion_models/t2m/{name}/opt.txt")
        file(f"motion_models/t2m/{name}/model/{checkpoint}")
    for name in ("mean.npy", "std.npy"):
        file(f"motion_models/t2m/rvq_nq6_dc512_nc512_noshare_qdp0.2/meta/{name}")
    clips = [{"id": name, "prompt": name, "frames": 80, "fps": 20, "seed": i,
              "root_motion": "in_place", "loop": True}
             for i, name in enumerate(("Idle", "Walk", "Run", "Jump", "Attack"))]
    (tmp_path / "animation_spec").write_text(json.dumps({"clips": clips}))
    monkeypatch.setattr(visual.subprocess, "check_output", lambda args, **kw:
                        revision if "rev-parse" in args else "")
    deployed = VisualBackend(config_path)
    deployed.open_worker("image", IMAGE)
    yield deployed
    for pipeline in list(deployed.workers):
        deployed.close_worker(pipeline)


@pytest.fixture
def runner(monkeypatch):
    calls = []

    def run(command, **kwargs):
        calls.append((command, kwargs))
        output = Path(command[command.index("--output") + 1]) if "--output" in command else None
        if any(name.endswith("dreamshaper_worker.py") for name in command):
            output.write_bytes(png())
        elif any(name.endswith(("triposr_worker.py", "rig_worker.py", "character_bridge.py"))
                 for name in command):
            output.write_bytes(glb())
        elif any(name.endswith("inspect_render.py") for name in command):
            (output / "SK_visual.glb").write_bytes(glb())
        elif any(name.endswith("motion_worker.py") for name in command):
            (output / "motion.bvh").write_text("HIERARCHY")
        elif any(name.endswith("retarget_motion.py") for name in command):
            (output / "SK_visual.glb").write_bytes(animated())
        elif "--report" in command:
            Path(command[command.index("--report") + 1]).write_text("{}")

    monkeypatch.setattr(visual, "_run_process", run)
    return calls


@pytest.mark.parametrize("data,media", [(png(), "image/png"), (glb(), "model/gltf-binary"),
                                         (animated(), "model/gltf-binary")])
def test_valid_containers(data, media):
    assert validate_visual(data, media) is None


@pytest.mark.parametrize("data,media", [
    (b"", "image/png"), (png()[:-1], "image/png"), (png() + b"tail", "image/png"),
    (png()[:40] + b"bad" + png()[43:], "image/png"), (b"not png", "image/png"),
    (glb()[:-1], "model/gltf-binary"), (glb() + b"tail", "model/gltf-binary"),
    (glb({"asset": {"version": "1.0"}}), "model/gltf-binary"),
    (glb({"asset": {"version": "2.0"}, "images": [{"uri": "file:///secret"}]}),
     "model/gltf-binary"),
    (glb({"asset": {"version": "2.0"}, "buffers": [{"uri": "data:x", "byteLength": 4}]}),
     "model/gltf-binary"),
    (glb({"asset": {"version": "2.0"}, "buffers": [{"byteLength": 100}]}, b"1234"),
     "model/gltf-binary"),
    (glb({"asset": {"version": "2.0"}, "bufferViews": [{"buffer": 0, "byteLength": 4}]}),
     "model/gltf-binary"), (png(), "application/octet-stream"),
])
def test_reject_bad_containers(data, media):
    with pytest.raises(ValueError):
        validate_visual(data, media)


def test_png_zlib_bomb_and_bad_filter_rejected():
    header = chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0))
    for raw in (b"x" * 100000, b"\x05\0\0\0", b"\0\0"):
        data = b"\x89PNG\r\n\x1a\n" + header + chunk(b"IDAT", zlib.compress(raw))
        with pytest.raises(ValueError):
            validate_visual(data + chunk(b"IEND", b""), "image/png")


@pytest.mark.parametrize("width,height", [(8193, 1), (1, 8193), (8192, 8192)])
def test_glb_embedded_png_dimensions_rejected(width: int, height: int) -> None:
    image = (b"\x89PNG\r\n\x1a\n"
             + chunk(b"IHDR", struct.pack(">IIBBBBB", width, height, 8, 2, 0, 0, 0))
             + chunk(b"IDAT", zlib.compress(b"\0\xff\0\0")) + chunk(b"IEND", b""))
    with pytest.raises(ValueError, match="PNG IHDR"):
        validate_visual(embedded_image(image), "model/gltf-binary")


def embedded_image(image: bytes, media_type: str = "image/png") -> bytes:
    # Nonzero offset and trailing bytes ensure validation uses the exact bufferView slice.
    return glb({
        "asset": {"version": "2.0"}, "buffers": [{"byteLength": len(image) + 8}],
        "bufferViews": [{"buffer": 0, "byteOffset": 4, "byteLength": len(image)}],
        "images": [{"bufferView": 0, "mimeType": media_type}],
    }, b"head" + image + b"tail")


@pytest.mark.parametrize("image", [
    b"not png", png()[:-1], png() + b"tail", png()[:40] + b"bad" + png()[43:],
    b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 1, 1, 8, 2, 0, 0, 0))
    + chunk(b"IDAT", zlib.compress(b"x" * 100000)) + chunk(b"IEND", b""),
])
def test_glb_malformed_embedded_png_rejected(image: bytes) -> None:
    with pytest.raises(ValueError):
        validate_visual(embedded_image(image), "model/gltf-binary")


def test_glb_embedded_png_exact_slice_and_jpeg_rejection() -> None:
    validate_visual(embedded_image(png()), "model/gltf-binary")
    with pytest.raises(ValueError, match="PNG"):
        validate_visual(embedded_image(b"\xff\xd8\xff\xd9", "image/jpeg"), "model/gltf-binary")


def test_limit(monkeypatch):
    monkeypatch.setattr(visual, "MAX_VISUAL_BYTES", 20)
    with pytest.raises(ValueError, match="32 MiB"):
        validate_visual(png(), "image/png")


def test_worker_network_guard_allows_only_loopback(monkeypatch):
    original_connect = Mock()
    original_bind = Mock()
    original_resolve = Mock(return_value=[])
    # Register restoration before executing the worker-only customization in this test.
    monkeypatch.setattr(socket.socket, "connect", original_connect)
    monkeypatch.setattr(socket.socket, "connect_ex", Mock())
    monkeypatch.setattr(socket.socket, "bind", original_bind)
    monkeypatch.setattr(socket, "getaddrinfo", original_resolve)
    guard = Path(visual.__file__).with_name("visual_workers") / "sitecustomize.py"
    runpy.run_path(str(guard))
    fake = Mock(family=socket.AF_INET)
    with pytest.raises(OSError, match="cached-only"):
        socket.socket.connect(fake, ("huggingface.co", 443))
    with pytest.raises(OSError, match="cached-only"):
        socket.getaddrinfo("huggingface.co", 443)
    socket.socket.connect(fake, ("127.0.0.1", 59876))
    original_connect.assert_called_once_with(fake, ("127.0.0.1", 59876))
    socket.socket.bind(fake, ("0.0.0.0", 59876))
    original_bind.assert_called_once_with(fake, ("127.0.0.1", 59876))
    socket.getaddrinfo("0.0.0.0", 59876)
    original_resolve.assert_called_once_with("127.0.0.1", 59876)


def test_availability_and_missing_deployment(backend, tmp_path):
    state = backend.availability()
    assert all(state[name]["available"] for name in (IMAGE, TRIPOSR, ANIMATION))
    # This fixture has no packaged-worker keys: only those backends are unavailable.
    for packaged, key in (("triposg:cuda", "triposg"), ("trellis-image-large:cuda", "trellis")):
        assert state[packaged] == {
            "available": False, "reasons": [f"Missing configured path: {key}_checkout"]}
    (tmp_path / "image_model/text_encoder/model.fp16.safetensors").unlink()
    state = backend.availability()
    assert not state[IMAGE]["available"]
    assert state[TRIPOSR]["available"]
    assert "model.fp16.safetensors" in state[IMAGE]["reasons"][0]
    assert not VisualBackend(tmp_path / "missing.json").availability()[IMAGE]["available"]


def test_unknown_pipeline_for_stage_is_unavailable(backend):
    assert not backend.pipeline_availability("image_to_3d", IMAGE)["available"]
    assert not backend.pipeline_availability("image", TRIPOSR)["available"]


def test_pinned_source_rejected(backend, monkeypatch):
    monkeypatch.setattr(visual.subprocess, "check_output", lambda *a, **kw: "dirty")
    assert not backend.availability()[ANIMATION]["available"]
    assert backend.pipeline_availability("animate_3d", ANIMATION, pins=False)["available"]


@pytest.mark.parametrize("name", [
    "rig_checkout/bpy_server.py", "rig_checkout/experiments/skin_vae_2_10_32768/last.ckpt",
])
@pytest.mark.parametrize("empty", [False, True])
def test_animation_transitive_dependencies_required(backend, tmp_path, name, empty):
    dependency = tmp_path / name
    if empty:
        dependency.write_bytes(b"")
    else:
        dependency.unlink()
    state = backend.availability()
    assert not state[ANIMATION]["available"]
    assert str(dependency) in state[ANIMATION]["reasons"][0]
    assert state[IMAGE]["available"] and state[TRIPOSR]["available"]


def test_shippable_rejected(backend, runner, tmp_path):
    backend.shippable_only = True
    assert not backend.availability()[IMAGE]["available"]
    with pytest.raises(VisualError, match="shippable_only"):
        backend.generate_image("test", tmp_path / "out.png", seed=1, pipeline_id=IMAGE)
    assert not runner


def test_image_resident_worker_offline_and_cleanup(backend, runner, resident, tmp_path):
    worker, = resident
    # Load-time command: the 0110 interpreter runs resident.py with the DreamShaper
    # worker and only the model path; prompts never appear on a command line.
    assert worker.command[0] == str(tmp_path / "python")
    assert worker.command[1] == str(visual.WORKERS / "resident.py")
    assert worker.command[2:] == [str(visual.WORKERS / "dreamshaper_worker.py"),
                                  "--model", str(tmp_path / "image_model")]
    env = worker.env
    assert env["HF_HUB_OFFLINE"] == env["TRANSFORMERS_OFFLINE"] == "1"
    assert env["HF_HOME"] == str(tmp_path / "hf_home")
    assert env["U2NET_HOME"] == str(tmp_path / "foreground_model")
    assert env["PYTHONHASHSEED"] == "0" and "visual_workers" in env["PYTHONPATH"]
    out = tmp_path / "result.png"
    for seed in (42, 43):
        assert backend.generate_image("hi; not shell", out, seed=seed, pipeline_id=IMAGE,
                                      negative_prompt="no") == out
        validate_visual(out.read_bytes(), "image/png")
    assert len(resident) == 1 and worker.jobs == 2 and worker.seeds == [42, 43]
    assert [argv[0::2] for argv in worker.calls] == [["--spec", "--output"]] * 2
    assert all(not kwargs["cwd"].exists() for _, kwargs in runner)
    assert not list(tmp_path.glob(".visual-*"))
    backend.close_worker(IMAGE)
    assert not worker.alive and not worker.scratch.exists()
    with pytest.raises(VisualError, match="not loaded"):
        backend.generate_image("hi", out, seed=1, pipeline_id=IMAGE)


@pytest.mark.parametrize("debug_enabled", [False, True])
@pytest.mark.parametrize("failure", ["git_missing", "git_failed", "preflight", "config",
                                    "output_parent", "scratch"])
def test_early_failure_diagnostics(
    backend, runner, tmp_path, monkeypatch, debug_enabled: bool, failure: str,
) -> None:
    root = tmp_path / "debug"
    if debug_enabled:
        monkeypatch.setenv("ECHOCRADLE_VISUAL_DEBUG_DIR", str(root))
    secret = "private-token-must-not-be-serialized"
    out = tmp_path / "result.glb"
    out.write_bytes(b"previous")
    cause_type = ValueError
    expected_type = "VisualError"
    if failure.startswith("git"):
        cause_type = (FileNotFoundError if failure == "git_missing"
                      else visual.subprocess.CalledProcessError)
        error = (FileNotFoundError(secret) if failure == "git_missing"
                 else visual.subprocess.CalledProcessError(1, ["git", secret], output=secret))
        monkeypatch.setattr(visual.subprocess, "check_output", Mock(side_effect=error))
    elif failure == "preflight":
        (tmp_path / "tripo_model/model.ckpt").unlink()
    elif failure == "config":
        backend = VisualBackend(tmp_path / "missing.json")
    elif failure == "output_parent":
        out = out / "result.glb"  # Parent is an existing file.
        expected_type = "FileExistsError"
    else:
        monkeypatch.setattr(visual.tempfile, "TemporaryDirectory",
                            Mock(side_effect=PermissionError(secret)))
        expected_type = "PermissionError"
    before = set(tmp_path.rglob("*"))
    with pytest.raises((VisualError, OSError)) as caught:
        backend.generate_3d(tmp_path / "unused.png", out, seed=42, pipeline_id=TRIPOSR)
    if expected_type == "VisualError":
        assert isinstance(caught.value.__cause__, cause_type)
        assert "Visual stage unavailable" in str(caught.value)
    assert not runner
    assert (tmp_path / "result.glb").read_bytes() == b"previous"
    if debug_enabled:
        debug, = root.iterdir()
        assert "-image_to_3d-" in debug.name
        manifest_text = (debug / "manifest.json").read_text()
        assert json.loads(manifest_text) == {
            "stage": "image_to_3d", "pipeline_id": TRIPOSR, "seed": 42, "status": "failed",
            "error": {"type": expected_type}, "workers": 0, "resident": False, "report": {},
        }
        assert secret not in manifest_text
        assert set(debug.iterdir()) == {debug / "manifest.json"}
    else:
        assert set(tmp_path.rglob("*")) == before
    assert not list(tmp_path.glob(".visual-*"))


@pytest.mark.parametrize("outcome", ["success", "failure", "cancelled", "invalid", "timeout"])
def test_debug_preserves_complete_scratch_and_safe_manifest(
    backend, tmp_path, monkeypatch, outcome,
):
    root = tmp_path / "debug"
    monkeypatch.setenv("ECHOCRADLE_VISUAL_DEBUG_DIR", str(root))
    monkeypatch.setenv("HF_TOKEN", "private-token")
    out = tmp_path / "result.png"
    out.write_bytes(b"previous")
    scratches = []
    environments = []

    def run(command, **kwargs):
        scratch = kwargs["cwd"]
        scratches.append(scratch)
        environments.append(kwargs["env"])
        (scratch / "nested").mkdir(exist_ok=True)
        (scratch / "nested" / "intermediate.bin").write_bytes(b"intermediate")
        Path(command[-1]).write_bytes(b"bad" if outcome == "invalid" else png())
        if outcome == "failure":
            raise VisualError("private-token must not appear in manifest")
        if outcome == "cancelled":
            raise VisualCancelled("private-token")
        if outcome == "timeout":
            raise TimeoutError("private-token")

    monkeypatch.setattr(visual, "_run_process", run)
    if outcome == "success":
        backend.generate_image("prompt", out, seed=42, pipeline_id=IMAGE)
        assert out.read_bytes() == png()
    else:
        with pytest.raises((VisualError, ValueError, TimeoutError)):
            backend.generate_image("prompt", out, seed=42, pipeline_id=IMAGE)
        assert out.read_bytes() == b"previous"
    debug, = root.iterdir()
    assert "-image-" in debug.name and debug.name[:8].isdigit()
    snapshot = debug / "scratch"
    assert (snapshot / "nested" / "intermediate.bin").read_bytes() == b"intermediate"
    assert (snapshot / "reference.png").read_bytes() == (
        b"bad" if outcome == "invalid" else png()
    )
    assert json.loads((snapshot / "spec.json").read_text())["prompt"] == "prompt"
    manifest_text = (debug / "manifest.json").read_text()
    manifest = json.loads(manifest_text)
    expected = outcome if outcome in ("success", "cancelled") else "failed"
    assert manifest["status"] == expected
    assert manifest["stage"] == "image" and manifest["seed"] == 42
    assert manifest["workers"] == 1
    assert manifest["error"] == (None if outcome == "success" else {
        "type": {"failure": "VisualError", "cancelled": "VisualCancelled",
                 "invalid": "ValueError", "timeout": "TimeoutError"}[outcome]
    })
    assert "private-token" not in manifest_text
    # The resident worker has one lifetime log; jobs never redirect it.
    assert manifest["resident"] is True
    assert "ECHOCRADLE_VISUAL_LOG" not in environments[0]
    assert all(not scratch.exists() for scratch in scratches)
    assert not list(tmp_path.glob(".visual-*"))


def test_debug_unique_stages_and_sequential_worker_logs(backend, runner, tmp_path, monkeypatch):
    root = tmp_path / "debug"
    monkeypatch.setenv("ECHOCRADLE_VISUAL_DEBUG_DIR", str(root))
    for _ in range(2):
        backend.generate_image("prompt", tmp_path / "image.png", seed=9, pipeline_id=IMAGE)
    mesh = tmp_path / "mesh.glb"
    mesh.write_bytes(glb())
    backend.animate_3d(mesh, tmp_path / "animated.glb", seed=9, pipeline_id=ANIMATION)
    assert len(list(root.glob("*-image-*"))) == 2 and len(list(root.glob("*-animate_3d-*"))) == 1
    logs = [kwargs["env"]["ECHOCRADLE_VISUAL_LOG"] for _, kwargs in runner[2:]]
    assert len(set(logs)) == len(logs)
    animation = next(root.glob("*-animate_3d-*"))
    assert logs == [str(animation / f"worker-{index:03d}") for index in range(1, 10)]
    assert (animation / "scratch" / "input.glb").is_file()
    assert not list(tmp_path.glob(".visual-*"))


def test_no_debug_ignores_inherited_worker_log(backend, runner, tmp_path, monkeypatch):
    log = tmp_path / "untrusted-log"
    monkeypatch.setenv("ECHOCRADLE_VISUAL_LOG", str(log))
    backend.generate_image("prompt", tmp_path / "image.png", seed=9, pipeline_id=IMAGE)
    assert "ECHOCRADLE_VISUAL_LOG" not in runner[0][1]["env"]
    assert not list(tmp_path.glob("*.log"))


@pytest.mark.parametrize("exit_code", [0, 7])
def test_real_cpu_worker_stdout_stderr_preserved(tmp_path, exit_code):
    log = tmp_path / "worker-001"
    env = dict(os.environ, ECHOCRADLE_VISUAL_PYTHON=sys.executable,
               ECHOCRADLE_VISUAL_LOG=str(log))
    command = [sys.executable, "-c",
               "import sys; print('worker output', flush=True); "
               f"print('actual worker failure', file=sys.stderr); sys.exit({exit_code})"]
    if exit_code:
        with pytest.raises(VisualError, match="exit code 7"):
            visual._run_process(command, cwd=tmp_path, env=env, timeout=10, should_stop=None)
    else:
        visual._run_process(command, cwd=tmp_path, env=env, timeout=10, should_stop=None)
    assert "worker output" in Path(f"{log}.stdout.log").read_text()
    assert "actual worker failure" in Path(f"{log}.stderr.log").read_text()
    # Streams must be closed even after a failing worker (Windows disallows open-file deletion).
    Path(f"{log}.stdout.log").unlink()
    Path(f"{log}.stderr.log").unlink()


def test_independent_handoff_full_animation(backend, runner, tmp_path):
    image = backend.generate_image("human", tmp_path / "image.png", seed=9, pipeline_id=IMAGE)
    mesh = backend.generate_3d(image, tmp_path / "mesh.glb", seed=9, pipeline_id=TRIPOSR)
    asset = backend.animate_3d(mesh, tmp_path / "animated.glb", seed=9, pipeline_id=ANIMATION)
    validate_visual(asset.read_bytes(), "model/gltf-binary")
    assert len(runner) == 11  # image, reconstruction, 5 motions, rig, prep, retarget, playback
    commands = [args for args, _ in runner]
    assert any("seed_worker.py" in arg for arg in commands[1])
    # The clips come first: they do not depend on the rig, which may be sampled again.
    assert all(any(a.endswith("motion_worker.py") for a in c) for c in commands[2:7])
    rig = commands[7]
    assert rig[-2:] == ["--seed", "9"]
    assert runner[7][1]["cwd"] == tmp_path / "rig_checkout"
    assert image.is_file() and mesh.is_file()  # Reusable, never consumed/deleted.
    assert not list(tmp_path.glob(".visual-*"))


def test_unmappable_skeleton_is_rigged_again_with_the_next_seed(backend, runner, monkeypatch,
                                                                 tmp_path):
    record = visual._run_process
    retargets = []

    def run(command, **kwargs):
        if any(name.endswith("retarget_motion.py") for name in command):
            retargets.append(command)
            if len(retargets) == 1:
                raise visual.WorkerExit(visual.SKELETON_EXIT)
        record(command, **kwargs)

    monkeypatch.setattr(visual, "_run_process", run)
    image = backend.generate_image("human", tmp_path / "image.png", seed=9, pipeline_id=IMAGE)
    mesh = backend.generate_3d(image, tmp_path / "mesh.glb", seed=9, pipeline_id=TRIPOSR)
    backend.animate_3d(mesh, tmp_path / "animated.glb", seed=9, pipeline_id=ANIMATION)
    seeds = [c[c.index("--seed") + 1] for c, _ in runner
             if any(a.endswith("rig_worker.py") for a in c)]
    assert seeds == ["9", "1009"] and len(retargets) == 2
    assert (tmp_path / "animated.glb").is_file()


@pytest.mark.parametrize("code", [1, visual.SKELETON_EXIT])
def test_rig_retries_stop_at_other_failures_and_the_last_sample(backend, runner, monkeypatch,
                                                                tmp_path, code):
    record = visual._run_process

    def run(command, **kwargs):
        if any(name.endswith("retarget_motion.py") for name in command):
            raise visual.WorkerExit(code)
        record(command, **kwargs)

    monkeypatch.setattr(visual, "_run_process", run)
    image = backend.generate_image("human", tmp_path / "image.png", seed=9, pipeline_id=IMAGE)
    mesh = backend.generate_3d(image, tmp_path / "mesh.glb", seed=9, pipeline_id=TRIPOSR)
    with pytest.raises(VisualError, match=f"exit code {code}"):
        backend.animate_3d(mesh, tmp_path / "animated.glb", seed=9, pipeline_id=ANIMATION)
    rigs = [c for c, _ in runner if any(a.endswith("rig_worker.py") for a in c)]
    assert len(rigs) == (visual.RIG_ATTEMPTS if code == visual.SKELETON_EXIT else 1)


def test_inputs_validated_before_native_import(backend, runner, tmp_path):
    source = tmp_path / "bad.png"
    source.write_bytes(b"bad")
    with pytest.raises(ValueError):
        backend.generate_3d(source, tmp_path / "mesh.glb", seed=0, pipeline_id=TRIPOSR)
    source.write_bytes(glb({"asset": {"version": "2.0"}, "images": [{"uri": "https://x"}]}))
    with pytest.raises(ValueError):
        backend.animate_3d(source, tmp_path / "anim.glb", seed=0, pipeline_id=ANIMATION)
    assert not runner


@pytest.mark.parametrize("seed", [True, -1, 2 ** 32, 1.0])
def test_bad_seed(backend, runner, tmp_path, seed):
    with pytest.raises(ValueError, match="seed"):
        backend.generate_image("hi", tmp_path / "out", seed=seed, pipeline_id=IMAGE)
    assert not runner


def test_failure_and_late_cancellation_preserve_output(backend, tmp_path, monkeypatch):
    out = tmp_path / "result.png"
    out.write_bytes(b"previous")
    cancelled = False

    def fail(command, **kwargs):
        Path(command[-1]).write_bytes(png())
        raise VisualError("fake worker failure")

    monkeypatch.setattr(visual, "_run_process", fail)
    with pytest.raises(VisualError):
        backend.generate_image("test", out, seed=0, pipeline_id=IMAGE)
    assert out.read_bytes() == b"previous"

    def finish(command, **kwargs):
        nonlocal cancelled
        Path(command[-1]).write_bytes(png())
        cancelled = True

    monkeypatch.setattr(visual, "_run_process", finish)
    with pytest.raises(VisualCancelled):
        backend.generate_image("test", out, seed=0, pipeline_id=IMAGE,
                               should_stop=lambda: cancelled)
    assert out.read_bytes() == b"previous"
    assert not list(tmp_path.glob(".visual-*"))


def test_timeout_budget_and_bad_output(backend, tmp_path, monkeypatch):
    def run(command, **kwargs):
        assert 0 < kwargs["timeout"] <= 60
        Path(command[-1]).write_bytes(b"invalid")

    monkeypatch.setattr(visual, "_run_process", run)
    with pytest.raises(ValueError):
        backend.generate_image("test", tmp_path / "out", seed=0, pipeline_id=IMAGE)
    assert not (tmp_path / "out").exists()


def test_stage_deadline_no_publication(backend, tmp_path, monkeypatch):
    clock = [0.0]
    monkeypatch.setattr(visual.time, "monotonic", lambda: clock[0])

    def run(command, **kwargs):
        Path(command[-1]).write_bytes(png())
        clock[0] = 61.0

    monkeypatch.setattr(visual, "_run_process", run)
    with pytest.raises(TimeoutError):
        backend.generate_image("test", tmp_path / "out", seed=0, pipeline_id=IMAGE)
    assert not (tmp_path / "out").exists()
    assert not list(tmp_path.glob(".visual-*"))


def test_server_owned_image_and_motion_specs(backend, tmp_path, monkeypatch, runner):
    original = visual._run_process
    specs = []

    def capture(command, **kwargs):
        if "--spec" in command:
            specs.append(json.loads(Path(command[command.index("--spec") + 1]).read_text()))
        original(command, **kwargs)

    monkeypatch.setattr(visual, "_run_process", capture)
    image = backend.generate_image("custom prompt", tmp_path / "im.png", seed=42, pipeline_id=IMAGE,
                                   negative_prompt="custom negative")
    assert specs[0] == dict(prompt="custom prompt", negative_prompt="custom negative", seed=42,
                            width=512, height=512, steps=35, guidance=8.0)
    mesh = backend.generate_3d(image, tmp_path / "mesh.glb", seed=42, pipeline_id=TRIPOSR)
    backend.animate_3d(mesh, tmp_path / "anim.glb", seed=42, pipeline_id=ANIMATION)
    assert [item["seed"] for item in specs if "frames" in item] == [42, 43, 44, 45, 46]


def test_motion_failure_cleans_scratch_and_never_publishes(backend, tmp_path, monkeypatch, runner):
    mesh = tmp_path / "mesh.glb"
    mesh.write_bytes(glb())
    original = visual._run_process

    def run(command, **kwargs):
        if any(arg.endswith("motion_worker.py") for arg in command):
            raise VisualCancelled("cancelled during motion")
        original(command, **kwargs)

    monkeypatch.setattr(visual, "_run_process", run)
    with pytest.raises(VisualCancelled):
        backend.animate_3d(mesh, tmp_path / "anim.glb", seed=0, pipeline_id=ANIMATION)
    assert mesh.is_file()
    assert not (tmp_path / "anim.glb").exists()
    assert not list(tmp_path.glob(".visual-*"))


def _without_capability(capability: str) -> PipelineCatalog:
    shipped = PipelineCatalog.default()
    return PipelineCatalog(
        [p for p in shipped if p.capability != capability],
        capabilities={**shipped.capabilities, capability: False},
    )


@pytest.mark.parametrize("capability", ["image", "image_to_3d", "animation"])
def test_auto_omits_unsupported_visual_capability(capability: str) -> None:
    from orchestrator.resolution import GPUDevice, HardwareSnapshot, resolve_configuration

    hardware = HardwareSnapshot((GPUDevice("cuda:0", 48, 48),), 128)
    result = resolve_configuration(OrchestratorConfig(), hardware, _without_capability(capability))
    assert capability not in result.selections


@pytest.mark.parametrize("capability", ["image", "image_to_3d", "animation"])
def test_product_catalog_rejects_pinned_visual_before_side_effects(
    monkeypatch, tmp_path: Path, capability: str,
) -> None:
    import orchestrator.orchestrator as module

    inventory = _without_capability(capability)
    assert not inventory.capabilities[capability]
    assert inventory.candidates(capability) == ()
    choices = {capability: "experimental-0110"}
    constructors = {}
    for name in ("ModelStore", "TextHost", "TtsHost", "SttHost",
                 "ProvisioningCoordinator"):
        constructors[name] = Mock(side_effect=AssertionError(f"Unexpected {name} construction"))
        monkeypatch.setattr(module, name, constructors[name])
    resolved = tmp_path / "resolved.json"

    with pytest.raises(ResolutionError, match=f"Capability {capability} is unsupported") as error:
        ModelOrchestrator(
            config=OrchestratorConfig(pipelines=choices),
            report=ProbeReport(ram_gb=16), pipeline_catalog=inventory,
            resolved_path=resolved,
        )

    assert error.value.code == "UNSUPPORTED_CAPABILITY"
    assert not resolved.exists()
    for constructor in constructors.values():
        constructor.assert_not_called()


@pytest.mark.parametrize("options", [
    {"visual_config": "automatic.local.json"},
    {"shippable_only": False},
    {"visual_config": "automatic.local.json", "shippable_only": False},
])
def test_product_constructor_has_no_experimental_visual_bypass(options: dict) -> None:
    with pytest.raises(TypeError, match="unexpected keyword argument"):
        ModelOrchestrator(**options)


@pytest.mark.parametrize("options", [
    {"visual_config": "automatic.local.json"},
    {"shippable_only": False},
    {"allow_experimental_visual": True},
])
def test_product_configuration_has_no_experimental_visual_bypass(options: dict) -> None:
    with pytest.raises(ConfigurationError, match="Unknown configuration fields"):
        OrchestratorConfig.from_dict(options)


@pytest.mark.parametrize("failure", ["cancel", "timeout", "exit", "assign"])
def test_owned_process_tree_cleanup(monkeypatch, tmp_path, failure):
    """No real child launched: test gate assignment ordering and tree cleanup on every exit."""
    events = []

    class Pipe:
        closed = False

        def write(self, data):
            events.append("gate")

        def flush(self):
            pass

        def close(self):
            self.closed = True

    process = Mock(pid=123, stdin=Pipe(), returncode=4 if failure == "exit" else None)
    process.poll.return_value = 4 if failure == "exit" else None
    process.wait.return_value = 0
    monkeypatch.setattr(visual.os, "name", "nt")
    monkeypatch.setattr(visual.subprocess, "CREATE_NEW_PROCESS_GROUP", 512, raising=False)
    monkeypatch.setattr(visual.subprocess, "Popen", Mock(return_value=process))

    class Job:
        def __init__(self, pid):
            events.append("assign")
            if failure == "assign":
                raise OSError("cannot assign")

        def close(self):
            events.append("kill-tree")

    monkeypatch.setattr(visual, "_WindowsJob", Job)
    polls = iter([False, failure == "cancel", True])
    with pytest.raises((VisualError, TimeoutError, OSError)):
        visual._run_process(["worker"], cwd=tmp_path, env={"ECHOCRADLE_VISUAL_PYTHON": "py"},
                            timeout=0 if failure == "timeout" else 1,
                            should_stop=lambda: next(polls, True))
    if failure == "assign":
        assert events == ["assign"]
        process.kill.assert_called_once()
    else:
        assert events == ["assign", "gate", "kill-tree"]
    process.wait.assert_called()


@pytest.mark.parametrize("failure", ["write", "flush", "close", "assign", "job"])
def test_process_teardown_errors_still_close_job_and_reap(monkeypatch, tmp_path, failure):
    events = []

    class Pipe:
        closed = False

        def write(self, data):
            if failure == "write":
                raise BrokenPipeError("gate write failed")

        def flush(self):
            if failure == "flush":
                raise BrokenPipeError("gate flush failed")

        def close(self):
            events.append("close-pipe")
            # Buffered close can raise while flushing, including during teardown.
            raise BrokenPipeError("gate close failed")

    process = Mock(pid=123, stdin=Pipe())
    process.poll.return_value = None
    process.kill.side_effect = lambda: events.append("kill")
    process.wait.side_effect = lambda **kwargs: events.append("wait")
    monkeypatch.setattr(visual.os, "name", "nt")
    monkeypatch.setattr(visual.subprocess, "CREATE_NEW_PROCESS_GROUP", 512, raising=False)
    monkeypatch.setattr(visual.subprocess, "Popen", Mock(return_value=process))

    class Job:
        def __init__(self, pid):
            if failure == "assign":
                raise OSError("cannot assign")

        def close(self):
            events.append("close-job")
            if failure == "job":
                raise OSError("cannot close job")

    monkeypatch.setattr(visual, "_WindowsJob", Job)
    message = {"write": "write", "flush": "flush", "close": "close",
               "assign": "assign", "job": "close job"}[failure]
    with pytest.raises(OSError, match=message):
        visual._run_process(["worker"], cwd=tmp_path,
                            env={"ECHOCRADLE_VISUAL_PYTHON": "py"},
                            timeout=1, should_stop=None)
    assert events[-2:] == (["kill", "wait"] if failure == "assign" else ["close-job", "wait"])
    process.wait.assert_called_once_with(timeout=10)