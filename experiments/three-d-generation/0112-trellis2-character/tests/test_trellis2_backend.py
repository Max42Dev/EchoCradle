"""Offline loader, native export bridge, and fail-closed provisioning contracts."""
from __future__ import annotations

import json
from pathlib import Path
import struct
import sys
from types import ModuleType, SimpleNamespace

import numpy as np
from PIL import Image
import pytest
import trimesh

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
import trellis2_preflight as preflight
import trellis2_worker as worker
import automatic_pipeline


def weight(path: Path, truncate: bool = False) -> None:
    header = json.dumps({"weight": {"dtype": "F32", "shape": [1],
                                     "data_offsets": [0, 4]}}).encode()
    path.write_bytes(struct.pack("<Q", len(header)) + header + (b"\0" if truncate else b"\0" * 4))


@pytest.fixture
def provisioned(tmp_path: Path) -> dict:
    model, dino = tmp_path / "models", tmp_path / "dinov3"
    model.mkdir()
    dino.mkdir()
    paths = {key: key for key in preflight.MODEL_KEYS}
    args = {"models": paths, "default_pipeline_type": "512",
            "image_cond_model": {"name": "DinoV3FeatureExtractor",
                                 "args": {"model_name": "forbidden/remote"}},
            "rembg_model": {"name": "BiRefNet", "args": {"model_name": "forbidden/RMBG"}}}
    for prefix in ("sparse_structure", "shape_slat", "tex_slat"):
        args[f"{prefix}_sampler"] = {"name": "FlowEulerGuidanceIntervalSampler",
                                     "args": {"sigma_min": 1e-5}, "params": {"steps": 12}}
    for prefix in ("shape_slat", "tex_slat"):
        args[f"{prefix}_normalization"] = {"mean": [0.] * 32, "std": [1.] * 32}
    for value in paths.values():
        (model / f"{value}.json").write_text('{"name":"SLatFlowModel","args":{}}')
        weight(model / f"{value}.safetensors")
    (model / "pipeline.json").write_text(json.dumps(
        {"name": "Trellis2ImageTo3DPipeline", "args": args}))
    (dino / "config.json").write_text('{"model_type":"dinov3_vit","hidden_size":1024}')
    weight(dino / "model.safetensors")
    executable = tmp_path / "python.exe"
    executable.touch()
    checkout = tmp_path / "checkout"
    checkout.mkdir()
    return {"trellis2_model": str(model), "dinov3_model": str(dino),
            "trellis2_python": str(executable), "trellis2_checkout": str(checkout),
            "trellis2_revision": preflight.REVISION, "research_only": True,
            "dinov3_terms_accepted": True, "trellis2_platform_verified": False}


def test_explicit_loader_is_512_local_without_rembg(provisioned: dict, monkeypatch) -> None:
    loaded, extracted = [], []
    package = ModuleType("trellis2")
    package.models = SimpleNamespace(from_pretrained=lambda path: loaded.append(path) or path)
    pipelines = ModuleType("trellis2.pipelines")
    pipelines.Trellis2ImageTo3DPipeline = lambda **kwargs: kwargs
    pipelines.samplers = SimpleNamespace(FlowEulerGuidanceIntervalSampler=lambda **kw: kw)
    modules = ModuleType("trellis2.modules")
    modules.image_feature_extractor = SimpleNamespace(
        DinoV3FeatureExtractor=lambda **kw: extracted.append(kw) or kw)
    for name, module in (("trellis2", package), ("trellis2.pipelines", pipelines),
                         ("trellis2.modules", modules)):
        monkeypatch.setitem(sys.modules, name, module)
    monkeypatch.setattr(sys, "path", list(sys.path))
    result = worker.load_pipeline(provisioned)
    assert set(result["models"]) == preflight.MODEL_KEYS
    assert len(loaded) == 6 and all(Path(p).is_absolute() for p in loaded)
    assert all("1024" not in p for p in loaded)
    assert extracted == [{"model_name": str(Path(provisioned["dinov3_model"]).resolve())}]
    assert result["rembg_model"] is None
    assert result["low_vram"] is True and result["default_pipeline_type"] == "512"
    assert "trellis2.pipelines.rembg" not in sys.modules


@pytest.mark.parametrize("defect", ["1024", "remote", "truncated", "missing", "normalization"])
def test_manifest_rejects_incomplete_or_non512(provisioned: dict, defect: str) -> None:
    root = Path(provisioned["trellis2_model"])
    path = root / "pipeline.json"
    document = json.loads(path.read_text())
    key = "shape_slat_flow_model_512"
    if defect == "1024":
        document["args"]["models"]["shape_slat_flow_model_1024"] = "unused"
    elif defect == "remote":
        document["args"]["models"][key] = "../remote"
    elif defect == "normalization":
        document["args"]["tex_slat_normalization"]["std"][0] = 0
    elif defect == "truncated":
        weight(root / f"{key}.safetensors", truncate=True)
    else:
        (root / f"{key}.safetensors").unlink()
    path.write_text(json.dumps(document))
    with pytest.raises((ValueError, OSError)):
        preflight.read_local_manifest(provisioned)


def test_dinov3_shards_are_all_required(provisioned: dict) -> None:
    root = Path(provisioned["dinov3_model"])
    (root / "model.safetensors.index.json").write_text(
        json.dumps({"weight_map": {"a": "missing-shard.safetensors"}}))
    with pytest.raises(ValueError, match="incomplete_weight"):
        preflight.check_dinov3(provisioned)


def test_platform_bool_is_not_kernel_proof(provisioned: dict) -> None:
    provisioned["trellis2_platform_verified"] = True
    with pytest.raises(ValueError, match="kernel_proof"):
        preflight.check_kernel_proof(provisioned)


def test_proof_requires_each_real_operation(provisioned: dict, tmp_path: Path) -> None:
    path = tmp_path / "proof.json"
    provisioned.update(trellis2_platform_verified=True, trellis2_kernel_proof=str(path))
    document = {"status": "passed", "revision": preflight.REVISION,
                "python": provisioned["trellis2_python"], "cuda_device": "test device",
                "torch_version": "test only", "commands": ["test-only fixture"],
                "kernels": {key: "passed" for key in preflight.KERNELS}}
    path.write_text(json.dumps(document))
    preflight.check_kernel_proof(provisioned)
    document["kernels"]["cumesh"] = "imported"
    path.write_text(json.dumps(document))
    with pytest.raises(ValueError, match="actual_kernel_proof"):
        preflight.check_kernel_proof(provisioned)


def test_source_pin_and_submodule_gates(provisioned: dict, monkeypatch) -> None:
    def git(command, **kwargs) -> str:
        if "rev-parse" in command:
            return preflight.REVISION
        if "submodule" in command:
            return " 21e4582d1739107337a03460c81412981130373e o-voxel/third_party/eigen\n"
        return ""

    monkeypatch.setattr(preflight.subprocess, "check_output", git)
    preflight.check_source(provisioned)
    provisioned["trellis2_revision"] = "wrong"
    with pytest.raises(ValueError, match="revision_mismatch"):
        preflight.check_source(provisioned)


def test_unprovisioned_blocks_no_inference(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setattr(worker, "load_pipeline", lambda _: pytest.fail("must not load"))
    report = preflight.check_backend({}, tmp_path)
    assert report["status"] == "blocked" and report["downloads"] == "none"
    assert "research_only_must_be_true" in report["issues"]
    assert "missing_local_path:dinov3_model" in report["issues"]
    with pytest.raises(RuntimeError, match="preflight blocked"):
        worker.generate({}, tmp_path / "missing.png", tmp_path / "mesh.glb", 4)


@pytest.mark.parametrize("mode,alpha", [("RGB", 255), ("RGBA", 255), ("RGBA", 0),
                                      ("RGBA", 204)])
def test_invalid_cutout_is_rejected(mode: str, alpha: int) -> None:
    image = Image.new(mode, (16, 16), (50, 60, 70, alpha) if mode == "RGBA" else (50, 60, 70))
    with pytest.raises(ValueError):
        worker.validate_cutout(image)


def test_valid_cutout() -> None:
    image = Image.new("RGBA", (16, 16), (0, 0, 0, 0))
    image.paste((60, 70, 80, 205), (4, 4, 12, 12))
    worker.validate_cutout(image)


def test_export_preserves_native_and_inverts_only_bridge(tmp_path: Path) -> None:
    native = trimesh.Trimesh(vertices=[[0, 0, 0], [1, 0, 0], [0, 1, 0]],
                             faces=[[0, 1, 2]], process=False)
    native.visual = trimesh.visual.TextureVisuals(
        uv=[[0, 0], [1, 0], [0, 1]],
        material=trimesh.visual.material.PBRMaterial(
            baseColorTexture=Image.new("RGB", (8, 8), (100, 150, 200))))
    source = SimpleNamespace(vertices="vertices", faces="faces", attrs="attrs",
                             coords="coords", layout="layout", voxel_size=1 / 512)
    calls = []
    postprocess = SimpleNamespace(to_glb=lambda **kw: calls.append(kw) or native)
    report = worker.export_mesh(source, tmp_path / "mesh.glb", postprocess)
    assert calls[0]["decimation_target"] == 30000
    assert calls[0]["texture_size"] == 1024 and calls[0]["remesh"] is False
    assert calls[0]["attr_volume"] == "attrs" and calls[0]["attr_layout"] == "layout"
    preserved = trimesh.load(tmp_path / "textured_mesh.glb", force="mesh", process=False)
    bridge = trimesh.load(tmp_path / "mesh.glb", force="mesh", process=False)
    np.testing.assert_allclose(preserved.vertices, native.vertices)
    np.testing.assert_allclose(bridge.vertices, [[0, 0, 0], [1, 0, 0], [0, 0, 1]])
    assert preserved.visual.kind == "texture" and bridge.visual.kind == "vertex"
    assert report["source_up"] == "z" and report["native_textured_up"] == "y"


@pytest.mark.parametrize("defect", ["nan", "empty", "budget", "degenerate"])
def test_geometry_gate(defect: str) -> None:
    mesh = trimesh.Trimesh(vertices=[[0., 0, 0], [1., 0, 0], [0., 1, 0]],
                           faces=[[0, 1, 2]], process=False)
    if defect == "nan":
        mesh.vertices[0, 0] = float("nan")
    elif defect == "empty":
        mesh.faces = np.empty((0, 3), dtype=int)
    elif defect == "budget":
        mesh.faces = np.tile(mesh.faces, (30001, 1))
    else:
        mesh.faces = [[0, 0, 0]]
    with pytest.raises(ValueError):
        worker.validate_mesh(mesh)


def test_cli_and_direct_execute_both_block(tmp_path: Path, monkeypatch) -> None:
    config = tmp_path / "config.json"
    config.write_text("{}")
    output = tmp_path / "cli-run"
    monkeypatch.setattr(sys, "argv", ["automatic_pipeline", "--config", str(config),
                                      "--output", str(output)])
    monkeypatch.setattr(automatic_pipeline, "run_stage", lambda *a: pytest.fail("no stage"))
    assert automatic_pipeline.main() == 2
    manifest = json.loads((output / "automatic_manifest.json").read_text())
    assert manifest["status"] == "blocked" and not manifest["stages"]


def test_generate_passes_actual_preprocessed_input_once(provisioned: dict,
                                                      tmp_path: Path, monkeypatch) -> None:
    image = Image.new("RGBA", (16, 16), (0, 0, 0, 0))
    image.paste((60, 70, 80, 255), (4, 4, 12, 12))
    input_path = tmp_path / "cutout.png"
    image.save(input_path)
    processed = Image.new("RGB", (10, 10), (11, 22, 33))
    calls = []
    pipeline = SimpleNamespace(cuda=lambda: None, preprocess_image=lambda image: processed,
                               run=lambda image, **kw: calls.append((image, kw)) or ["mesh"])
    torch = ModuleType("torch")
    torch.cuda = SimpleNamespace(is_available=lambda: True, reset_peak_memory_stats=lambda: None,
                                 max_memory_allocated=lambda: 1234)
    o_voxel = ModuleType("o_voxel")
    o_voxel.postprocess = "test"
    monkeypatch.setitem(sys.modules, "torch", torch)
    monkeypatch.setitem(sys.modules, "o_voxel", o_voxel)
    monkeypatch.setattr(worker, "check_backend", lambda *a: {"status": "ready"})
    monkeypatch.setattr(worker, "load_pipeline", lambda config: pipeline)
    monkeypatch.setattr(worker, "export_mesh", lambda *a: {"source_up": "z"})
    report = worker.generate(provisioned, input_path, tmp_path / "out" / "mesh.glb", 91)
    assert calls == [(processed, {"seed": 91, "num_samples": 1, "pipeline_type": "512",
                                  "preprocess_image": False})]
    with Image.open(tmp_path / "out" / "reconstruction_input.png") as saved:
        assert saved.size == (10, 10) and saved.getpixel((0, 0)) == (11, 22, 33)
    assert report["research_only"] is True and report["backend"] == "TRELLIS.2-4B"