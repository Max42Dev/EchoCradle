"""The visual worker recipe: deployment template, sources and placeholders."""
import json

import pytest

from orchestrator import worker_setup
from orchestrator.visual import DUST_PATHS, RECONSTRUCTIONS

TEMPLATE = json.loads((worker_setup.ENVIRONMENT / "deployment.json").read_text("utf-8"))


def test_every_source_has_a_template_checkout_and_pins():
    patches = {path.stem for path in worker_setup.PATCHES.glob("*.patch")}
    for key in worker_setup.SOURCES:
        name = TEMPLATE[f"{key}_checkout"].removeprefix("{workers}/src/")
        upstream, revision = TEMPLATE[f"{key}_upstream_revision"], TEMPLATE[f"{key}_revision"]
        assert len(upstream) == len(revision) == 40
        # A patched checkout is pinned to the patch commit, never to upstream itself.
        assert (upstream != revision) == (name in patches)
    assert patches == {"SkinTokens", "TripoSG", "TripoSR"}


def test_patches_are_lf_unified_diffs():
    for patch in worker_setup.PATCHES.glob("*.patch"):
        data = patch.read_bytes()
        assert data.startswith(b"diff --git ") and b"\r\n" not in data


def test_template_covers_dust_and_triposg_but_not_trellis():
    assert all(key in TEMPLATE for key in DUST_PATHS)
    triposg = RECONSTRUCTIONS["triposg:cuda"]
    assert all(f"{key}" in TEMPLATE for key in (
        "triposg_checkout", "triposg_model", *(f"{s.key}_model" for s in triposg.support)))
    # TRELLIS needs compiled CUDA extensions the setup does not build.
    assert not any(key.startswith("trellis") for key in TEMPLATE)


def test_render_fills_placeholders_with_forward_slashes():
    rendered = worker_setup.render_deployment(
        {"python": "{workers}/env/Scripts/python.exe", "steps": 2, "flag": True},
        {"workers": r"C:\w", "models": "m", "blender": "b", "blender_addons": "a"})
    assert rendered == {"python": "C:/w/env/Scripts/python.exe", "steps": 2, "flag": True}


def test_render_rejects_unknown_placeholders():
    with pytest.raises(worker_setup.SetupError, match="home"):
        worker_setup.render_deployment({"x": "{home}/x"}, {"workers": "w"})


def test_whole_template_renders():
    rendered = worker_setup.render_deployment(TEMPLATE, dict.fromkeys(
        ("workers", "models", "blender", "blender_addons"), "root"))
    assert not any("{" in value for value in rendered.values() if isinstance(value, str))


def test_lock_pins_the_cuda_torch_build():
    lock = (worker_setup.ENVIRONMENT / "requirements.lock").read_text("utf-8")
    assert "torch==2.7.0+cu128" in lock.splitlines()
    assert not any(name in lock for name in ("flash-attn", "diso==", "kaolin", "spconv"))
