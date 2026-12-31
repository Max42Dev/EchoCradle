"""Multiple image_to_3d backends: deployment gating, dispatch, contract, worker CLI.

No GPU, model weights or native inference: workers are faked, meshes synthetic.
"""
from __future__ import annotations

import hashlib
import json
import math
import re
import struct
import sys
import types
from dataclasses import replace
from pathlib import Path

import pytest

np = pytest.importorskip("numpy")

import orchestrator.visual as visual  # noqa: E402
from orchestrator.pipelines import PipelineCatalog  # noqa: E402
from orchestrator.resolution import resolve_configuration  # noqa: E402
from orchestrator.visual import RECONSTRUCTIONS, VisualBackend, VisualError  # noqa: E402
from orchestrator.visual_workers import mesh_contract, projection_bake  # noqa: E402
from orchestrator.visual_workers import trellis_worker, triposg_worker  # noqa: E402
from test_resolution import config, hardware  # noqa: E402
from test_visual_backend import (  # noqa: E402,F401
    backend, glb, isolated_debug_environment, png, resident, runner,
)

TRIPOSG = "triposg:cuda"
TRELLIS = "trellis-image-large:cuda"
SOURCE, MODEL, RMBG = "a" * 40, "b" * 40, "c" * 40
TRELLIS_MODEL, DINO = "d" * 40, "f" * 40
FIXTURE_SHA256 = hashlib.sha256(b"fixture").hexdigest()
HUB_REPO = "torch_hub/hub/facebookresearch_dinov2_main"


def tetrahedron() -> tuple[np.ndarray, np.ndarray]:
    vertices = np.array([[0, 0, 0], [2, 0, 0], [0, 3, 0], [0, 0, 4]], dtype=np.float64)
    faces = np.array([[0, 2, 1], [0, 1, 3], [0, 3, 2], [1, 2, 3]])
    return vertices, faces


def contract_glb(path: Path, pipeline_id: str = TRIPOSG) -> dict:
    vertices, faces = tetrahedron()
    vertices = mesh_contract.normalize(vertices)
    extras = mesh_contract.provenance(
        backend="triposg", pipeline_id=pipeline_id, model_revision=MODEL,
        source_revision=SOURCE, seed=7, settings={"steps": 50, "guidance": 7.0})
    return mesh_contract.write_glb(
        path, vertices=vertices, faces=faces, uvs=np.zeros((4, 2)),
        normals=mesh_contract.vertex_normals(vertices, faces), texture_png=png(),
        extras=extras)


def snapshot(root: Path, files: tuple[str, ...], revision: str) -> None:
    for name in files:
        path = root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("fixture")
        metadata = root / ".cache/huggingface/download" / f"{name}.metadata"
        metadata.parent.mkdir(parents=True, exist_ok=True)
        metadata.write_text(f"{revision}\netag\n1.0\n")


def files(root: Path, names) -> None:
    for name in names:
        path = root / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("fixture")


def git(heads: dict[str, str], dirty: str = ""):
    """Fake ``git -C <checkout>``: HEAD by checkout folder name, optional dirty status."""
    def check_output(args, **kwargs):
        folder = Path(args[args.index("-C") + 1]).name
        return heads.get(folder, SOURCE) if "rev-parse" in args else dirty
    return check_output


@pytest.fixture
def packaged(backend, tmp_path, monkeypatch, resident):
    """The fake 0110 deployment plus TripoSG and TRELLIS keys, files and pinned snapshots.

    Both packaged backends and the animation chain have their (stand-in) resident workers
    loaded.
    """
    support = replace(visual.BIREFNET, code_sha256=tuple(
        (name, FIXTURE_SHA256) for name, _ in visual.BIREFNET.code_sha256))
    hub = replace(visual.DINOV2, weight_size=len(b"fixture"))
    for pipeline_id in (TRIPOSG, TRELLIS):
        spec = RECONSTRUCTIONS[pipeline_id]
        monkeypatch.setitem(RECONSTRUCTIONS, pipeline_id, replace(
            spec, support=(support,), hub=hub if spec.hub else None))
        files(tmp_path / f"{spec.key}_checkout", spec.checkout_files)
    snapshot(tmp_path / "triposg_model", RECONSTRUCTIONS[TRIPOSG].model_files, MODEL)
    snapshot(tmp_path / "trellis_model", RECONSTRUCTIONS[TRELLIS].model_files, TRELLIS_MODEL)
    snapshot(tmp_path / "birefnet_model", visual.BIREFNET.files, RMBG)
    files(tmp_path / HUB_REPO, hub.repo_files)
    files(tmp_path / "torch_hub/hub/checkpoints", (hub.weight,))
    files(tmp_path / "plugin", ("nvdiffrast_plugin.pyd",))
    data = json.loads(backend.config_path.read_text())
    data.update(triposg_checkout="triposg_checkout",
                triposg_revision=SOURCE, triposg_model="triposg_model",
                triposg_model_revision=MODEL, birefnet_model="birefnet_model",
                birefnet_revision=RMBG, trellis_checkout="trellis_checkout",
                trellis_revision=SOURCE, trellis_model="trellis_model",
                trellis_model_revision=TRELLIS_MODEL, dinov2_hub="torch_hub",
                dinov2_revision=DINO, nvdiffrast_plugin="plugin/nvdiffrast_plugin.pyd",
                nvdiffrast_plugin_sha256=FIXTURE_SHA256)
    backend.config_path.write_text(json.dumps(data))
    monkeypatch.setattr(visual.subprocess, "check_output",
                        git({"facebookresearch_dinov2_main": DINO}))
    deployed = VisualBackend(backend.config_path)
    for pipeline_id in (TRIPOSG, TRELLIS):
        deployed.open_worker("image_to_3d", pipeline_id)
    deployed.open_worker("animate_3d", visual.ANIMATION)
    yield deployed
    for pipeline_id in list(deployed.workers):
        deployed.close_worker(pipeline_id)


def test_packaged_backends_available_alongside_triposr(packaged):
    state = packaged.availability()
    assert state[TRIPOSG] == {"available": True, "reasons": []}
    assert state[TRELLIS] == {"available": True, "reasons": []}
    assert state["triposr:cuda"]["available"]


BOTH = (TRIPOSG, TRELLIS)


@pytest.mark.parametrize("damage, broken", [
    ("missing_key", BOTH), ("bad_revision", (TRIPOSG,)), ("missing_weight", (TRIPOSG,)),
    ("empty_weight", (TRIPOSG,)), ("unpinned_snapshot", (TRIPOSG,)),
    ("snapshot_mismatch", (TRIPOSG,)), ("support_mismatch", BOTH),
    ("missing_checkout_file", (TRIPOSG,)), ("remote_code_edited", BOTH),
    ("trellis_missing_key", (TRELLIS,)), ("trellis_snapshot_mismatch", (TRELLIS,)),
    ("trellis_missing_submodule_file", (TRELLIS,)), ("hub_missing_key", (TRELLIS,)),
    ("hub_bad_revision", (TRELLIS,)), ("hub_missing_repo_file", (TRELLIS,)),
    ("hub_weight_wrong_size", (TRELLIS,)), ("hub_weight_missing", (TRELLIS,)),
    ("plugin_missing_key", (TRELLIS,)), ("plugin_missing_hash", (TRELLIS,)),
    ("plugin_hash_mismatch", (TRELLIS,)), ("plugin_wrong_name", (TRELLIS,)),
])
def test_broken_packaged_deployment_only_disables_affected_backends(packaged, tmp_path,
                                                                    damage, broken):
    data = json.loads(packaged.config_path.read_text())
    weight = tmp_path / "triposg_model/transformer/diffusion_pytorch_model.safetensors"
    metadata = (tmp_path / "triposg_model/.cache/huggingface/download/transformer"
                / "diffusion_pytorch_model.safetensors.metadata")
    hub_weight = tmp_path / "torch_hub/hub/checkpoints" / visual.DINOV2.weight
    if damage == "missing_key":
        del data["birefnet_model"]
    elif damage == "bad_revision":
        data["triposg_model_revision"] = "main"
    elif damage == "missing_weight":
        weight.unlink()
    elif damage == "empty_weight":
        weight.write_bytes(b"")
    elif damage == "unpinned_snapshot":
        metadata.unlink()
    elif damage == "snapshot_mismatch":
        metadata.write_text("d" * 40 + "\n")
    elif damage == "support_mismatch":
        data["birefnet_revision"] = "e" * 40
    elif damage == "remote_code_edited":
        (tmp_path / "birefnet_model/birefnet.py").write_text("fixture\nimport os\n")
    elif damage == "missing_checkout_file":
        (tmp_path / "triposg_checkout/triposg/inference_utils.py").unlink()
    elif damage == "trellis_missing_key":
        del data["trellis_model"]
    elif damage == "trellis_snapshot_mismatch":
        data["trellis_model_revision"] = MODEL
    elif damage == "trellis_missing_submodule_file":
        (tmp_path / "trellis_checkout/trellis/representations/mesh/flexicubes"
         / "flexicubes.py").unlink()
    elif damage == "hub_missing_key":
        del data["dinov2_hub"]
    elif damage == "hub_bad_revision":
        data["dinov2_revision"] = "main"
    elif damage == "hub_missing_repo_file":
        (tmp_path / HUB_REPO / "hubconf.py").unlink()
    elif damage == "hub_weight_wrong_size":
        hub_weight.write_text("fixture!")
    elif damage == "hub_weight_missing":
        hub_weight.unlink()
    elif damage == "plugin_missing_key":
        del data["nvdiffrast_plugin"]
    elif damage == "plugin_missing_hash":
        del data["nvdiffrast_plugin_sha256"]
    elif damage == "plugin_hash_mismatch":
        (tmp_path / "plugin/nvdiffrast_plugin.pyd").write_text("tampered")
    else:
        (tmp_path / "plugin/nvdiffrast_plugin.pyd").rename(tmp_path / "plugin/other.pyd")
        data["nvdiffrast_plugin"] = "plugin/other.pyd"
    packaged.config_path.write_text(json.dumps(data))
    state = VisualBackend(packaged.config_path).availability()
    for name in broken:
        assert not state[name]["available"] and state[name]["reasons"]
    assert all(state[name]["available"] for name in state if name not in broken)


def test_dirty_triposg_checkout_is_rejected_only_when_pins_are_verified(packaged, monkeypatch):
    monkeypatch.setattr(visual.subprocess, "check_output", lambda args, **kw:
                        SOURCE if "rev-parse" in args else " M triposg/inference_utils.py")
    assert not packaged.pipeline_availability("image_to_3d", TRIPOSG)["available"]
    assert packaged.pipeline_availability("image_to_3d", TRIPOSG, pins=False)["available"]


@pytest.mark.parametrize("heads, dirty", [
    ({"facebookresearch_dinov2_main": SOURCE}, ""),  # Hub repo at the wrong commit.
    ({"trellis_checkout": DINO, "facebookresearch_dinov2_main": DINO}, ""),
    ({"facebookresearch_dinov2_main": DINO},
     " M trellis/representations/mesh/flexicubes"),  # Submodule moved.
])
def test_trellis_and_hub_checkouts_are_pinned(packaged, monkeypatch, heads, dirty):
    monkeypatch.setattr(visual.subprocess, "check_output", git(heads, dirty))
    assert not packaged.pipeline_availability("image_to_3d", TRELLIS)["available"]
    assert packaged.pipeline_availability("image_to_3d", TRELLIS, pins=False)["available"]


def test_triposg_dispatch_command_environment_and_publication(packaged, tmp_path, monkeypatch):
    calls = []

    def run(command, **kwargs):
        calls.append((command, kwargs))
        contract_glb(Path(command[command.index("--output") + 1]))

    monkeypatch.setattr(visual, "_run_process", run)
    image = tmp_path / "prop.png"
    image.write_bytes(png())
    out = packaged.generate_3d(image, tmp_path / "prop.glb", seed=7, pipeline_id=TRIPOSG)
    summary = mesh_contract.check_glb(out.read_bytes(), pipeline_id=TRIPOSG)
    assert summary["provenance"]["seed"] == 7
    (command, kwargs), (finish, _) = calls
    # The CPU part runs in its own process, outside the loaded worker.
    assert finish == [str(tmp_path / "python"), str(visual.WORKERS / "triposg_finish.py"),
                      "--output", str(kwargs["cwd"] / "mesh.glb")]
    worker = packaged.workers[TRIPOSG]
    assert command[0] == str(tmp_path / "python")
    assert command[1] == str(visual.WORKERS / "resident.py")
    assert command[2] == str(visual.WORKERS / "triposg_worker.py")
    # Load arguments stay with the resident worker; a job sends paths and its seed only.
    assert worker.calls == [["--input", str(kwargs["cwd"] / "input.png"),
                             "--output", str(kwargs["cwd"] / "mesh.glb"), "--seed", "7"]]
    assert worker.seeds == [7]

    def value(flag):
        return command[command.index(flag) + 1]

    assert value("--checkout") == str(tmp_path / "triposg_checkout")
    assert value("--model") == str(tmp_path / "triposg_model")
    assert value("--rmbg-model") == str(tmp_path / "birefnet_model")
    assert (value("--model-revision"), value("--source-revision"), value("--rmbg-revision"),
            value("--pipeline-id"), value("--seed")) == (MODEL, SOURCE, RMBG, TRIPOSG, "7")
    env = kwargs["env"]
    assert env["ECHOCRADLE_VISUAL_PYTHON"] == str(tmp_path / "python")
    assert env["HF_HUB_OFFLINE"] == "1" and env["PYTHONHASHSEED"] == "0"
    # Worker-lifetime HF home (pinned remote code), removed when the worker is killed.
    assert Path(env["HF_HOME"]).parent == worker.scratch
    assert not kwargs["cwd"].exists()
    # TripoSR runs its packaged per-job worker with the same interpreter.
    triposr = []
    monkeypatch.setattr(visual, "_run_process", lambda command, **kw: (
        triposr.append(command), Path(command[command.index("--output") + 1]).write_bytes(glb())))
    packaged.generate_3d(image, tmp_path / "coarse.glb", seed=7, pipeline_id="triposr:cuda")
    assert triposr[0][0] == str(tmp_path / "python")
    assert Path(triposr[0][3]) == visual.WORKERS / "triposr_worker.py"


def test_trellis_dispatch_passes_hub_plugin_and_torch_home(packaged, tmp_path, monkeypatch):
    calls = []

    def run(command, **kwargs):
        calls.append((command, kwargs))
        contract_glb(Path(command[command.index("--output") + 1]), pipeline_id=TRELLIS)

    monkeypatch.setattr(visual, "_run_process", run)
    monkeypatch.setenv("TORCH_HOME", str(tmp_path / "inherited"))
    image = tmp_path / "prop.png"
    image.write_bytes(png())
    out = packaged.generate_3d(image, tmp_path / "prop.glb", seed=9, pipeline_id=TRELLIS)
    assert mesh_contract.check_glb(out.read_bytes(), pipeline_id=TRELLIS)
    (command, kwargs), = calls
    assert command[2] == str(visual.WORKERS / "trellis_worker.py")

    def value(flag):
        assert command.count(flag) == 1
        return command[command.index(flag) + 1]

    hub = tmp_path / "torch_hub"
    assert value("--checkout") == str(tmp_path / "trellis_checkout")
    assert value("--model") == str(tmp_path / "trellis_model")
    assert value("--rmbg-model") == str(tmp_path / "birefnet_model")
    assert value("--dinov2-repo") == str(hub / "hub/facebookresearch_dinov2_main")
    assert value("--dinov2-weights") == str(hub / "hub/checkpoints" / visual.DINOV2.weight)
    assert value("--dinov2-sha256") == visual.DINOV2.weight_sha256
    assert value("--nvdiffrast-plugin") == str(tmp_path / "plugin/nvdiffrast_plugin.pyd")
    assert value("--nvdiffrast-plugin-sha256") == FIXTURE_SHA256
    assert (value("--model-revision"), value("--source-revision"), value("--rmbg-revision"),
            value("--dinov2-revision"), value("--pipeline-id"), value("--seed")) == (
        TRELLIS_MODEL, SOURCE, RMBG, DINO, TRELLIS, "9")
    env = kwargs["env"]
    assert env["TORCH_HOME"] == str(hub) and env["HF_HUB_OFFLINE"] == "1"
    # Load and job arguments together are exactly what the worker's own CLI accepts.
    args = trellis_worker.parse_args(command[3:])
    assert args.dinov2_revision == DINO and args.seed == 9
    # TripoSG keeps no TORCH_HOME (inherited value dropped, no hub declared).
    triposg = []
    monkeypatch.setattr(visual, "_run_process", lambda command, **kw: (
        triposg.append(kw["env"]), contract_glb(Path(command[command.index("--output") + 1]))))
    packaged.generate_3d(image, tmp_path / "sg.glb", seed=9, pipeline_id=TRIPOSG)
    assert "TORCH_HOME" not in triposg[0]


def test_missing_worker_python_leaves_only_dust(packaged):
    data = json.loads(packaged.config_path.read_text())
    del data["python"]  # Dust runs llama-server and Blender; every other stage needs it.
    packaged.config_path.write_text(json.dumps(data))
    state = VisualBackend(packaged.config_path).availability()
    assert [name for name in state if state[name]["available"]] == [visual.DUST]


@pytest.mark.parametrize("status", ["-815e075 trellis/representations/mesh/flexicubes",
                                    "+815e075 trellis/representations/mesh/flexicubes (x)"])
def test_uninitialised_or_moved_submodule_is_rejected(packaged, monkeypatch, status):
    heads = {"facebookresearch_dinov2_main": DINO}

    def check_output(args, **kwargs):
        if "submodule" in args:
            return status + "\n" if Path(args[2]).name == "trellis_checkout" else ""
        return git(heads)(args, **kwargs)

    monkeypatch.setattr(visual.subprocess, "check_output", check_output)
    assert not packaged.pipeline_availability("image_to_3d", TRELLIS)["available"]
    assert packaged.pipeline_availability("image_to_3d", TRIPOSG)["available"]


@pytest.mark.parametrize("bad", ["plain", "other_pipeline"])
def test_contract_violations_are_never_published(packaged, tmp_path, monkeypatch, bad):
    def run(command, **kwargs):
        output = Path(command[command.index("--output") + 1])
        if bad == "plain":
            output.write_bytes(glb())
        else:
            contract_glb(output, pipeline_id="trellis-image-large:cuda")

    monkeypatch.setattr(visual, "_run_process", run)
    image = tmp_path / "prop.png"
    image.write_bytes(png())
    out = tmp_path / "prop.glb"
    with pytest.raises(VisualError, match="mesh contract"):
        packaged.generate_3d(image, out, seed=1, pipeline_id=TRIPOSG)
    assert not out.exists()
    assert not list(tmp_path.glob(".visual-*"))


def test_animation_bridges_normalised_character_before_rigging(packaged, runner, tmp_path):
    mesh = tmp_path / "character.glb"
    contract_glb(mesh)
    packaged.animate_3d(mesh, tmp_path / "anim.glb", seed=1, pipeline_id="unirig-retarget:cuda")
    commands = [command for command, _ in runner]
    bridge = commands[0]
    assert any(arg.endswith("character_bridge.py") for arg in bridge)
    bridged = Path(bridge[bridge.index("--output") + 1])
    rig = next(c for c in commands if "rig" in c)
    assert rig[rig.index("--input") + 1] == str(bridged)
    # The bridged mesh is Z-up like TripoSR, so the chain keeps its proven orientation.
    inspect = next(c for c in commands if any(a.endswith("inspect_render.py") for a in c))
    assert inspect[inspect.index("--source-up") + 1] == "triposr-z"
    assert (tmp_path / "anim.glb").is_file()


def _image_to_3d_catalog(deployment: Path, monkeypatch) -> PipelineCatalog:
    monkeypatch.setenv("ECHOCRADLE_VISUAL_CONFIG", str(deployment))
    rows = [p for p in PipelineCatalog.default() if p.capability == "image_to_3d"]
    return PipelineCatalog(rows, capabilities={
        role: role == "image_to_3d" for role in ("agentic", "tts", "stt", "image",
                                                 "image_to_3d", "animation")})


@pytest.mark.parametrize("vram, expected", [
    (24, TRELLIS), (16, TRIPOSG), (8, "triposr:cuda"), (4, "placeholder-box:cpu"),
])
def test_auto_prefers_best_quality_reconstruction_that_fits(packaged, monkeypatch, vram,
                                                            expected):
    catalog = _image_to_3d_catalog(packaged.config_path, monkeypatch)
    assert {p.id for p in catalog if p.eligible} == {
        "placeholder-box:cpu", "triposr:cuda", TRIPOSG, TRELLIS}
    pick = resolve_configuration(config(), hardware(vram, 64), catalog).selections
    assert pick["image_to_3d"].id == expected


def test_auto_respects_ram_budget_for_trellis(packaged, monkeypatch):
    catalog = _image_to_3d_catalog(packaged.config_path, monkeypatch)
    ram = (RECONSTRUCTIONS[TRIPOSG].peak_ram_gib + RECONSTRUCTIONS[TRELLIS].peak_ram_gib) / 2
    pick = resolve_configuration(config(), hardware(24, ram), catalog).selections
    assert pick["image_to_3d"].id == TRIPOSG


@pytest.mark.parametrize("missing, expected", [
    ("triposg_model", TRELLIS), ("trellis_model", TRIPOSG), ("dinov2_hub", TRIPOSG),
    ("nvdiffrast_plugin", TRIPOSG),
])
def test_auto_skips_unavailable_backend_without_touching_others(packaged, monkeypatch,
                                                                missing, expected):
    data = json.loads(packaged.config_path.read_text())
    del data[missing]
    packaged.config_path.write_text(json.dumps(data))
    catalog = _image_to_3d_catalog(packaged.config_path, monkeypatch)
    assert catalog.get("triposr:cuda").eligible
    pick = resolve_configuration(config(), hardware(24, 64), catalog).selections
    assert pick["image_to_3d"].id == expected


def test_auto_falls_back_to_triposr_when_both_packaged_backends_are_missing(packaged,
                                                                            monkeypatch):
    data = json.loads(packaged.config_path.read_text())
    del data["birefnet_model"]  # Shared support model.
    packaged.config_path.write_text(json.dumps(data))
    catalog = _image_to_3d_catalog(packaged.config_path, monkeypatch)
    assert not catalog.get(TRIPOSG).eligible and not catalog.get(TRELLIS).eligible
    pick = resolve_configuration(config(), hardware(24, 64), catalog).selections
    assert pick["image_to_3d"].id == "triposr:cuda"


def test_real_registry_pins_birefnet_remote_code():
    pinned = dict(visual.BIREFNET.code_sha256)
    assert set(pinned) == {"birefnet.py", "BiRefNet_config.py"}
    assert all(len(digest) == 64 for digest in pinned.values())


def test_catalog_reasons_do_not_leak_machine_paths(packaged, tmp_path, monkeypatch):
    (tmp_path / "triposg_model/vae/config.json").unlink()
    catalog = _image_to_3d_catalog(packaged.config_path, monkeypatch)
    reasons = catalog.get(TRIPOSG).eligibility_reasons
    assert reasons == ("Cached deployment incomplete: Missing provisioned file: config.json",)


def test_reconstruction_registry_quality_order_and_profiles():
    triposg, trellis = RECONSTRUCTIONS[TRIPOSG], RECONSTRUCTIONS[TRELLIS]
    assert trellis.quality > triposg.quality > 1.0  # TripoSR is 1.0.
    assert trellis.peak_vram_gib > triposg.peak_vram_gib > 6.0
    assert trellis.peak_ram_gib > 0 and triposg.peak_ram_gib > 0
    for spec in (triposg, trellis):
        assert (visual.WORKERS / spec.worker).is_file()
    # Only the checkpoints the image -> mesh + Gaussian path loads are provisioned.
    assert not any("slat_dec_rf" in name or "slat_enc" in name for name in trellis.model_files)
    names = {name.rsplit(".", 1)[0] for name in trellis.model_files if name.startswith("ckpts/")}
    assert len(names) == len(trellis_worker.MODELS)
    assert trellis.support == (visual.BIREFNET,) and trellis.hub is visual.DINOV2
    assert re.fullmatch(r"[0-9a-f]{64}", visual.DINOV2.weight_sha256)


# -- shared mesh contract ---------------------------------------------------------

def test_normalise_axes_scale_base_and_centre():
    vertices, _ = tetrahedron()
    vertices = vertices + [5, -2, 9]
    result = mesh_contract.normalize(vertices)
    low, high = result.min(axis=0), result.max(axis=0)
    assert np.isclose((high - low).max(), 1.0)
    assert np.isclose(low[1], 0.0)
    assert np.isclose(low[0] + high[0], 0.0) and np.isclose(low[2] + high[2], 0.0)
    assert np.allclose(high - low, np.array([2, 3, 4]) / 4)  # Uniform scale.


def test_z_up_conversion_keeps_handedness():
    z_up = np.array([[0.0, 0.0, 1.0], [1.0, 0.0, 0.0], [0.0, 1.0, 0.0]])
    y_up = mesh_contract.to_y_up(z_up, "+z")
    assert np.allclose(y_up, [[0, 1, 0], [1, 0, 0], [0, 0, -1]])
    assert np.isclose(np.linalg.det(y_up), np.linalg.det(z_up))
    with pytest.raises(mesh_contract.ContractError):
        mesh_contract.to_y_up(z_up, "-x")


def test_written_glb_passes_container_and_contract_checks(tmp_path):
    summary = contract_glb(tmp_path / "asset.glb")
    data = (tmp_path / "asset.glb").read_bytes()
    visual.validate_visual(data, "model/gltf-binary")
    assert summary["triangles"] == 4 and summary["vertices"] == 4
    extras = summary["provenance"]
    assert list(extras) == ["contract", "backend", "pipeline_id", "model_revision",
                            "source_revision", "seed", "settings"]
    assert extras["contract"] == mesh_contract.CONTRACT
    assert extras["settings"] == {"steps": 50, "guidance": 7.0}
    with pytest.raises(mesh_contract.ContractError, match="different pipeline"):
        mesh_contract.check_glb(data, pipeline_id="triposr:cuda")


def test_writer_rejects_unnormalised_or_over_budget_meshes(tmp_path, monkeypatch):
    vertices, faces = tetrahedron()
    extras = mesh_contract.provenance(backend="b", pipeline_id=TRIPOSG, model_revision=MODEL,
                                      source_revision=SOURCE, seed=0, settings={})
    common = dict(faces=faces, uvs=np.zeros((4, 2)), texture_png=png(), extras=extras,
                  normals=mesh_contract.vertex_normals(vertices, faces))
    with pytest.raises(mesh_contract.ContractError, match="not normalised"):
        mesh_contract.write_glb(tmp_path / "raw.glb", vertices=vertices, **common)
    assert not (tmp_path / "raw.glb").exists()
    monkeypatch.setattr(mesh_contract, "MAX_TRIANGLES", 3)
    with pytest.raises(mesh_contract.ContractError, match="budget"):
        mesh_contract.write_glb(tmp_path / "big.glb",
                                vertices=mesh_contract.normalize(vertices), **common)


def test_metal_and_light_of_a_thing_reach_the_material(tmp_path):
    vertices, faces = tetrahedron()
    vertices = mesh_contract.normalize(vertices)
    extras = mesh_contract.provenance(backend="b", pipeline_id=TRIPOSG, model_revision=MODEL,
                                      source_revision=SOURCE, seed=0, settings={})
    common = dict(vertices=vertices, faces=faces, uvs=np.zeros((4, 2)), texture_png=png(),
                  normals=mesh_contract.vertex_normals(vertices, faces), extras=extras)

    def material(name: str, **pictures) -> dict:
        path = tmp_path / name
        mesh_contract.write_glb(path, **common, **pictures)
        data = path.read_bytes()
        doc = json.loads(data[20:20 + struct.unpack_from("<I", data, 12)[0]])
        assert len(doc["images"]) == len(doc["textures"]) == 1 + len(pictures)
        return doc["materials"][0]

    assert "emissiveTexture" not in material("plain.glb")
    lamp = material("lamp.glb", surface_png=png(), glow_png=png())
    assert lamp["pbrMetallicRoughness"]["metallicRoughnessTexture"] == {"index": 1}
    assert lamp["pbrMetallicRoughness"]["metallicFactor"] == 1.0
    assert lamp["emissiveTexture"] == {"index": 2}
    assert material("glow.glb", glow_png=png())["emissiveTexture"] == {"index": 1}
    with pytest.raises(mesh_contract.ContractError, match="PNG"):
        material("bad.glb", glow_png=b"jpeg")


def test_checker_rejects_missing_provenance_and_bad_header(tmp_path):
    contract_glb(tmp_path / "asset.glb")
    data = bytearray((tmp_path / "asset.glb").read_bytes())
    size = struct.unpack_from("<I", data, 12)[0]
    doc = json.loads(data[20:20 + size])
    del doc["asset"]["extras"]["seed"]
    text = json.dumps(doc, separators=(",", ":")).encode()
    text += b" " * (size - len(text))
    with pytest.raises(mesh_contract.ContractError, match="provenance"):
        mesh_contract.check_glb(bytes(data[:20] + text + data[20 + size:]))
    with pytest.raises(mesh_contract.ContractError, match="Invalid GLB"):
        mesh_contract.check_glb(b"glTF")


def _mutated(path: Path, change) -> bytes:
    data = bytearray(path.read_bytes())
    size = struct.unpack_from("<I", data, 12)[0]
    doc = json.loads(data[20:20 + size])
    change(doc)
    text = json.dumps(doc, separators=(",", ":")).encode()
    assert len(text) <= size
    return bytes(data[:20] + text + b" " * (size - len(text)) + data[20 + size:])


def _set(path: list, value):
    def change(doc):
        target = doc
        for key in path[:-1]:
            target = target[key]
        target[path[-1]] = value
    return change


@pytest.mark.parametrize("change", [
    _set(["meshes"], ["x"]), _set(["meshes", 0, "primitives"], [7]),
    _set(["accessors", 0], 5), _set(["accessors", 0, "count"], [4]),
    _set(["meshes", 0, "primitives", 0, "attributes", "POSITION"], -1),
    _set(["meshes", 0, "primitives", 0, "attributes", "POSITION"], True),
    _set(["meshes", 0, "primitives", 0, "material"], True),
    _set(["accessors", 0, "bufferView"], -1), _set(["accessors", 0, "max"], [9, 9, 9]),
    _set(["accessors", 0, "min"], None), _set(["bufferViews", 0, "byteOffset"], -4),
    _set(["accessors", 3, "count"], 7), _set(["asset"], 3),
])
def test_checker_turns_malformed_documents_into_contract_errors(tmp_path, change):
    contract_glb(tmp_path / "asset.glb")
    with pytest.raises(mesh_contract.ContractError):
        mesh_contract.check_glb(_mutated(tmp_path / "asset.glb", change))


@pytest.mark.parametrize("view", [0, 1, 2])
def test_checker_rejects_non_finite_vertex_data(tmp_path, view):
    contract_glb(tmp_path / "asset.glb")
    data = bytearray((tmp_path / "asset.glb").read_bytes())
    size = struct.unpack_from("<I", data, 12)[0]
    doc = json.loads(data[20:20 + size])
    start = 20 + size + 8 + doc["bufferViews"][view]["byteOffset"]
    struct.pack_into("<f", data, start + 4, math.nan)  # Not the first element.
    with pytest.raises(mesh_contract.ContractError, match="Non-finite"):
        mesh_contract.check_glb(bytes(data))


def test_packaged_cancellation_never_publishes_and_removes_scratch(packaged, tmp_path,
                                                                   monkeypatch):
    homes = []

    def run(command, **kwargs):
        homes.append(Path(kwargs["env"]["HF_HOME"]))
        (homes[-1] / "modules").mkdir()
        contract_glb(Path(command[command.index("--output") + 1]))

    monkeypatch.setattr(visual, "_run_process", run)
    image = tmp_path / "prop.png"
    image.write_bytes(png())
    out = tmp_path / "prop.glb"
    with pytest.raises(visual.VisualCancelled):
        packaged.generate_3d(image, out, seed=1, pipeline_id=TRIPOSG,
                             should_stop=lambda: bool(homes))
    assert not out.exists()
    assert not list(tmp_path.glob(".visual-*"))
    # The worker-lifetime HF home goes with the worker tree.
    assert homes[0].exists()
    packaged.close_worker(TRIPOSG)
    assert not homes[0].exists()


def test_worker_environment_drops_inherited_cache_overrides(packaged, tmp_path, monkeypatch):
    for key in ("HF_MODULES_CACHE", "HF_HUB_CACHE", "TRANSFORMERS_CACHE", "TORCH_HOME"):
        monkeypatch.setenv(key, str(tmp_path / "shared"))
    environment = packaged._environment(tmp_path, 1, python=tmp_path / "python",
                                        hf_home=tmp_path / "home")
    assert not {"HF_MODULES_CACHE", "HF_HUB_CACHE", "TRANSFORMERS_CACHE",
                "TORCH_HOME"} & set(environment)


@pytest.mark.parametrize("changes", [
    {"model_revision": "main"}, {"seed": -1}, {"settings": {"nested": {"a": 1}}},
    {"settings": {"x": float("nan")}}, {"backend": ""},
])
def test_provenance_validation(changes):
    values = dict(backend="b", pipeline_id=TRIPOSG, model_revision=MODEL,
                  source_revision=SOURCE, seed=0, settings={})
    with pytest.raises(mesh_contract.ContractError):
        mesh_contract.provenance(**{**values, **changes})


# -- worker CLI and projection helpers --------------------------------------------

def worker_args(**overrides: str) -> list[str]:
    values = {"--checkout": "c", "--model": "m", "--rmbg-model": "r", "--input": "in.png",
              "--output": "out.glb", "--seed": "3", "--pipeline-id": TRIPOSG,
              "--model-revision": MODEL, "--source-revision": SOURCE,
              "--rmbg-revision": RMBG, **overrides}
    return [item for pair in values.items() for item in pair]


def test_worker_cli_defaults_and_paths():
    args = triposg_worker.parse_args(worker_args())
    assert (args.seed, args.steps, args.guidance, args.max_triangles, args.texture_size,
            args.octree_depth) == (3, 50, 7.0, 30000, 1024, 9)
    assert args.output == Path("out.glb") and args.rmbg_model == Path("r")


@pytest.mark.parametrize("overrides", [
    {"--seed": "-1"}, {"--seed": str(2 ** 32)}, {"--model-revision": "main"},
    {"--max-triangles": "30001"}, {"--texture-size": "300"}, {"--steps": "0"},
    {"--output": "out.obj"}, {"--guidance": "nan"},
])
def test_worker_cli_rejects_bad_arguments(overrides):
    with pytest.raises(SystemExit):
        triposg_worker.parse_args(worker_args(**overrides))


def test_worker_cli_requires_every_pin():
    arguments = worker_args()
    index = arguments.index("--rmbg-revision")
    with pytest.raises(SystemExit):
        triposg_worker.parse_args(arguments[:index] + arguments[index + 2:])


def test_rasterizer_depth_and_coverage():
    xy = np.array([[0, 0], [8, 0], [0, 8], [8, 8]], dtype=np.float64)
    faces = np.array([[0, 1, 2], [1, 3, 2]])
    face_id, bary, depth = projection_bake.rasterize(xy, np.array([0.0, 0, 0, 1]), faces, 8, 8)
    assert (face_id >= 0).all()
    assert np.allclose(bary.sum(axis=-1), 1.0)
    # An occluding nearer triangle wins the depth test.
    near = np.vstack([xy, [[0, 0], [8, 0], [0, 8]]])
    faces2 = np.array([[0, 1, 2], [4, 5, 6]])
    face_id, _, _ = projection_bake.rasterize(near, np.array([0.0, 0, 0, 0, 5, 5, 5]),
                                              faces2, 8, 8)
    assert (face_id[face_id >= 0] == 1).all()


def test_bake_uses_reference_colour_on_visible_side_and_gltf_v_down():
    pytest.importorskip("scipy")
    # A front-facing quad (normal +Z) filling the reference: left half red, right
    # half blue over green. UVs: u = x, v = 1 - y (glTF: v grows downwards).
    vertices = np.array([[-0.5, 0, 0], [0.5, 0, 0], [0.5, 1, 0], [-0.5, 1, 0]], dtype=float)
    faces = np.array([[0, 1, 2], [0, 2, 3]])
    normals = np.tile([0.0, 0.0, 1.0], (4, 1))
    uvs = np.array([[0, 1], [1, 1], [1, 0], [0, 0]], dtype=float)
    rgb = np.zeros((64, 64, 3), dtype=np.uint8)
    rgb[:, :32] = [255, 0, 0]
    rgb[:32, 32:] = [0, 0, 255]
    rgb[32:, 32:] = [0, 255, 0]
    mask = np.ones((64, 64), dtype=bool)
    camera = {"yaw_deg": 0.0, "pitch_deg": 0.0, "mask_bbox": [0, 0, 64, 64]}
    texture, stats = projection_bake.bake(vertices, normals, faces, uvs, rgb, mask, camera,
                                          size=32)
    assert stats["direct_fraction"] > 0.9
    assert tuple(texture[16, 4]) == (255, 0, 0)  # left
    assert tuple(texture[4, 28]) == (0, 0, 255)  # top right: small v = image top
    assert tuple(texture[28, 28]) == (0, 255, 0)  # bottom right


def test_camera_fit_recovers_yaw_of_asymmetric_prop():
    pytest.importorskip("scipy")
    pytest.importorskip("PIL")
    # An L-shaped block: silhouette depends on yaw.
    boxes = [((-0.5, 0, -0.1), (0.5, 0.3, 0.1)), ((0.3, 0, -0.1), (0.5, 0.8, 0.1)),
             ((-0.5, 0, -0.6), (-0.3, 0.3, 0.1))]
    vertices, faces = [], []
    for low, high in boxes:
        corners = np.array([[x, y, z] for x in (low[0], high[0]) for y in (low[1], high[1])
                            for z in (low[2], high[2])])
        base = len(vertices) * 8
        vertices.append(corners)
        for quad in ((0, 1, 3, 2), (4, 6, 7, 5), (0, 4, 5, 1), (2, 3, 7, 6),
                     (0, 2, 6, 4), (1, 5, 7, 3)):
            faces += [[base + quad[0], base + quad[1], base + quad[2]],
                      [base + quad[0], base + quad[2], base + quad[3]]]
    vertices, faces = np.vstack(vertices), np.array(faces)
    rotation = projection_bake.rotation(30.0, 20.0)
    projected = vertices @ rotation.T
    scale = 200 / np.ptp(projected[:, :2], axis=0).max()
    pixels = (projected[:, :2] - projected[:, :2].min(axis=0)) * scale + 28
    pixels[:, 1] = 256 - pixels[:, 1]
    face_id, _, _ = projection_bake.rasterize(pixels, projected[:, 2], faces, 256, 256)
    camera = projection_bake.fit_camera(vertices, faces, face_id >= 0, seed=1)
    assert abs(camera["yaw_deg"] - 30.0) <= 6 and abs(camera["pitch_deg"] - 20.0) <= 8
    assert camera["silhouette_iou"] > 0.85


# -- TRELLIS worker ---------------------------------------------------------------

def trellis_args(**overrides: str) -> list[str]:
    values = {"--checkout": "c", "--model": "m", "--rmbg-model": "r",
              "--dinov2-repo": "hub/facebookresearch_dinov2_main",
              "--dinov2-weights": "hub/checkpoints/w.pth", "--dinov2-sha256": FIXTURE_SHA256,
              "--nvdiffrast-plugin": "p/nvdiffrast_plugin.pyd",
              "--nvdiffrast-plugin-sha256": FIXTURE_SHA256, "--input": "in.png",
              "--output": "out.glb", "--seed": "3", "--pipeline-id": TRELLIS,
              "--model-revision": MODEL, "--source-revision": SOURCE,
              "--rmbg-revision": RMBG, "--dinov2-revision": DINO, **overrides}
    return [item for pair in values.items() for item in pair]


def test_trellis_cli_defaults_follow_upstream_app():
    args = trellis_worker.parse_args(trellis_args())
    assert (args.ss_steps, args.ss_guidance, args.slat_steps, args.slat_guidance) == (
        12, 7.5, 12, 3.0)
    assert (args.seed, args.max_triangles, args.texture_size) == (3, 30000, 1024)
    assert args.dinov2_weights == Path("hub/checkpoints/w.pth")


@pytest.mark.parametrize("overrides", [
    {"--seed": "-1"}, {"--dinov2-revision": "main"}, {"--dinov2-sha256": "abc"},
    {"--max-triangles": "30001"}, {"--texture-size": "300"}, {"--ss-steps": "0"},
    {"--slat-guidance": "nan"}, {"--output": "out.obj"},
    {"--nvdiffrast-plugin": "p/other.pyd"},
])
def test_trellis_cli_rejects_bad_arguments(overrides):
    with pytest.raises(SystemExit):
        trellis_worker.parse_args(trellis_args(**overrides))


@pytest.mark.parametrize("flag", ["--dinov2-revision", "--dinov2-sha256", "--rmbg-revision",
                                  "--nvdiffrast-plugin", "--nvdiffrast-plugin-sha256",
                                  "--dinov2-weights"])
def test_trellis_cli_requires_every_pin(flag):
    arguments = trellis_args()
    index = arguments.index(flag)
    with pytest.raises(SystemExit):
        trellis_worker.parse_args(arguments[:index] + arguments[index + 2:])


@pytest.mark.parametrize("raw, ratio", [
    (20_000, 0.0), (100_000, 0.745), (1_240_520, 1 - 0.85 * 30000 / 1_240_520),
    (100_000_000, 0.995),
])
def test_trellis_simplify_ratio_targets_the_triangle_budget(raw, ratio):
    assert math.isclose(trellis_worker.simplify_ratio(raw, 30000), ratio)


def test_trellis_smooth_normals_ignore_uv_seams(monkeypatch):
    monkeypatch.syspath_prepend(str(visual.WORKERS))  # Worker imports mesh_contract flat.
    vertices, faces = tetrahedron()
    # Split vertex 0 into a seam duplicate used only by the last-but-one face.
    split = np.vstack([vertices, vertices[:1]])
    split_faces = faces.copy()
    split_faces[2, 0] = 4
    normals = trellis_worker.smooth_normals(split, split_faces)
    assert np.allclose(normals[0], normals[4])
    assert np.allclose(normals[:4], mesh_contract.vertex_normals(vertices, faces))


def test_trellis_dinov2_redirect_is_local_pinned_and_strict(tmp_path, monkeypatch):
    hub = tmp_path / "hub"
    files(hub, ("facebookresearch_dinov2_main/hubconf.py", "checkpoints/w.pth"))
    calls = []
    fake = types.ModuleType("torch")
    fake.hub = types.SimpleNamespace(get_dir=lambda: str(hub),
                                     load=lambda *a, **kw: calls.append((a, kw)) or "model")
    monkeypatch.setitem(sys.modules, "torch", fake)
    repo, weights = hub / "facebookresearch_dinov2_main", hub / "checkpoints/w.pth"
    with pytest.raises(RuntimeError, match="SHA-256"):
        trellis_worker._offline_dinov2(repo, weights, "0" * 64)
    assert not calls
    with pytest.raises(RuntimeError, match="TORCH_HOME"):
        trellis_worker._offline_dinov2(repo, tmp_path / "elsewhere.pth", FIXTURE_SHA256)
    trellis_worker._offline_dinov2(repo, weights, FIXTURE_SHA256)
    assert fake.hub.load("facebookresearch/dinov2", "dinov2_vitl14_reg",
                         pretrained=True) == "model"
    assert calls == [((str(repo), "dinov2_vitl14_reg"),
                      {"source": "local", "pretrained": True})]
    for bad in (("other/repo", "dinov2_vitl14_reg"), ("facebookresearch/dinov2", "x"),
                ("facebookresearch/dinov2", "dinov2_vitl14_reg", 1)):
        with pytest.raises(RuntimeError, match="Unexpected"):
            fake.hub.load(*bad)
    with pytest.raises(RuntimeError, match="Unexpected"):
        fake.hub.load("facebookresearch/dinov2", "x", force_reload=True)


def test_outward_flips_only_inverted_meshes():
    vertices, faces = tetrahedron()
    assert mesh_contract.outward(vertices, faces) is faces
    inverted = faces[:, ::-1]
    assert np.array_equal(mesh_contract.outward(vertices, inverted), faces)


def test_keep_object_drops_specks_and_rejects_empty_foreground():
    pytest.importorskip("scipy")
    from orchestrator.visual_workers import foreground

    alpha = np.zeros((64, 64), dtype=np.uint8)
    alpha[10:40, 10:40] = 255  # Object.
    alpha[50, 50] = 255  # Speck below the 64-pixel floor.
    mask = foreground.keep_object(alpha)
    assert mask[20, 20] and not mask[50, 50]
    speck = np.zeros((64, 64), dtype=np.uint8)
    speck[0, 0] = 255
    with pytest.raises(RuntimeError, match="no usable foreground"):
        foreground.keep_object(speck)


@pytest.fixture
def fake_trellis(tmp_path, monkeypatch):
    """Fake ``trellis`` modules recording the local checkpoints _load_pipeline loads."""
    loaded = []

    class Pipeline:
        def __init__(self, models=None, **kwargs):
            self.models, self.kwargs = models, kwargs

    models = types.ModuleType("trellis.models")
    models.from_pretrained = lambda path: loaded.append(path) or path
    pipelines = types.ModuleType("trellis.pipelines")
    pipelines.TrellisImageTo3DPipeline = Pipeline
    pipelines.samplers = types.SimpleNamespace(
        FlowEulerGuidanceIntervalSampler=lambda **kw: ("sampler", kw))
    package = types.ModuleType("trellis")
    package.models, package.pipelines = models, pipelines
    for name, module in (("trellis", package), ("trellis.models", models),
                         ("trellis.pipelines", pipelines)):
        monkeypatch.setitem(sys.modules, name, module)
    root = tmp_path / "trellis_model"
    sampler = {"name": "FlowEulerGuidanceIntervalSampler", "args": {"sigma_min": 1e-5},
               "params": {"steps": 25}}
    spec = {"name": "TrellisImageTo3DPipeline", "args": {
        "models": {name: f"ckpts/{name}" for name in (*trellis_worker.MODELS,
                                                       "slat_decoder_rf")},
        "sparse_structure_sampler": sampler, "slat_sampler": sampler,
        "slat_normalization": {"mean": [0], "std": [1]},
        "image_cond_model": "dinov2_vitl14_reg"}}
    files(root, [f"ckpts/{name}.{suffix}" for name in trellis_worker.MODELS
                 for suffix in ("json", "safetensors")])
    (root / "pipeline.json").write_text(json.dumps(spec))
    return root, spec, loaded


def test_trellis_loader_reads_only_the_needed_local_checkpoints(fake_trellis):
    root, _, loaded = fake_trellis
    pipe = trellis_worker._load_pipeline(root)
    assert sorted(Path(path).name for path in loaded) == sorted(trellis_worker.MODELS)
    assert "slat_decoder_rf" not in pipe.models
    assert pipe.slat_sampler_params == {"steps": 25}
    with pytest.raises(RuntimeError, match="rembg is disabled"):
        pipe.rembg_session.predict(None)


@pytest.mark.parametrize("damage", ["missing_weight", "traversal", "pipeline_name", "sampler"])
def test_trellis_loader_refuses_anything_that_would_reach_the_hub(fake_trellis, damage):
    root, spec, loaded = fake_trellis
    if damage == "missing_weight":
        (root / "ckpts/slat_flow_model.safetensors").unlink()
    elif damage == "traversal":
        spec["args"]["models"]["slat_flow_model"] = "../elsewhere/model"
    elif damage == "pipeline_name":
        spec["name"] = "TrellisTextTo3DPipeline"
    else:
        spec["args"]["slat_sampler"] = dict(spec["args"]["slat_sampler"], name="Other")
    if damage != "missing_weight":
        (root / "pipeline.json").write_text(json.dumps(spec))
    with pytest.raises(RuntimeError):
        trellis_worker._load_pipeline(root)
    assert "slat_flow_model" not in {Path(path).name for path in loaded} or damage == "sampler"
