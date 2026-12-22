"""Tests for deterministic CPU placeholder visual pipelines (PNG + labeled box GLB)."""

from __future__ import annotations

import json
import struct
from pathlib import Path
from unittest.mock import Mock

import pytest

from orchestrator.catalog import Catalog
from orchestrator.config import OrchestratorConfig
from orchestrator.orchestrator import ModelOrchestrator
from orchestrator.pipelines import PipelineCatalog
from orchestrator.resolution import HardwareSnapshot
from orchestrator.service import ServiceConfig, _Runtime
from orchestrator.service_protocol import JobSpec
from orchestrator.storage import ManagedStorage
from orchestrator.store import InstalledModel, ModelStore
from orchestrator.visual import validate_visual
from orchestrator.visual_placeholder import (
    PLACEHOLDER_PIPELINES,
    PlaceholderVisualBackend,
    clean_label,
    extract_embedded_png,
    render_labeled_png,
)
from text_models import SMALL, small_catalog


def test_clean_label_strips_reference_prefixes_and_bounds_length() -> None:
    label = clean_label(
        "Full body character reference, single person, neutral background, front view. "
        "Cybernetic Knight with plasma lance"
    )
    assert label == "Cybernetic Knight with plasma lance"
    assert len(clean_label("x" * 200)) == 72


def test_placeholder_backend_roundtrips_valid_png_static_glb_and_animated_glb(
    tmp_path: Path,
) -> None:
    backend = PlaceholderVisualBackend()
    assert all(state["available"] for state in backend.availability().values())

    png_path = backend.generate_image("Sci-Fi Medic Drone", tmp_path / "drone.png", seed=42,
                                      pipeline_id=PLACEHOLDER_PIPELINES["image"])
    png_bytes = png_path.read_bytes()
    validate_visual(png_bytes, "image/png")

    png_other = render_labeled_png("Medieval Blacksmith", seed=42)
    assert png_bytes != png_other

    glb_path = backend.generate_3d(png_path, tmp_path / "drone.glb", seed=42,
                                   pipeline_id=PLACEHOLDER_PIPELINES["image_to_3d"])
    glb_bytes = glb_path.read_bytes()
    validate_visual(glb_bytes, "model/gltf-binary")
    assert extract_embedded_png(glb_bytes) == png_bytes

    anim_path = backend.animate_3d(glb_path, tmp_path / "drone_anim.glb", seed=99,
                                   pipeline_id=PLACEHOLDER_PIPELINES["animation"])
    anim_bytes = anim_path.read_bytes()
    validate_visual(anim_bytes, "model/gltf-binary")

    json_len = struct.unpack_from("<I", anim_bytes, 12)[0]
    doc = json.loads(anim_bytes[20:20 + json_len].decode("utf-8"))
    clip_names = [clip["name"] for clip in doc.get("animations", [])]
    assert clip_names == ["Idle", "Walk", "Run", "Jump", "Attack"]


def test_placeholder_pipelines_are_zero_vram_and_do_not_unload_text_host(
    tmp_path: Path,
) -> None:
    inventory = PipelineCatalog.default(small_catalog())
    for role, pid in PLACEHOLDER_PIPELINES.items():
        descriptor = inventory.get(pid)
        assert descriptor.capability == role
        assert descriptor.eligible
        assert descriptor.peak_vram_gib == 0.0
        assert descriptor.devices == ("cpu",)

    text_model = SMALL["granite-4.2-8b-q4km"]
    catalog = Catalog([text_model])
    sub_inventory = PipelineCatalog([
        inventory.get("granite-4.2-8b-q4km:cuda"),
        inventory.get(PLACEHOLDER_PIPELINES["image"]),
        inventory.get(PLACEHOLDER_PIPELINES["object_3d"]),
        inventory.get(PLACEHOLDER_PIPELINES["image_to_3d"]),
        inventory.get(PLACEHOLDER_PIPELINES["animation"]),
    ])

    text_host = Mock(loaded_model_id=None, base_url=None, _process=None)
    text_host.load.side_effect = lambda m: setattr(text_host, "loaded_model_id", m.descriptor.id)
    text_host.unload.side_effect = lambda: setattr(text_host, "loaded_model_id", None)

    store_dir = tmp_path / "store"
    store = ModelStore(store_dir, storage=ManagedStorage(store_dir, min_free_gib=0))
    store.ensure = Mock(side_effect=AssertionError("No download permitted"))
    store.is_installed = Mock(return_value=True)
    store.installed = Mock(side_effect=lambda m: InstalledModel(m, store_dir / m.id))

    from orchestrator.resolution import GPUDevice

    hw = HardwareSnapshot(
        devices=(GPUDevice("cuda:0", total_vram_gib=24.0, free_vram_gib=20.0),),
        available_ram_gib=32.0,
    )
    cfg = OrchestratorConfig.from_dict({
        "schema_version": 1,
        "resources": {"residency": "staged"},
        "pipelines": {
            "agentic": "granite-4.2-8b-q4km:cuda",
            **PLACEHOLDER_PIPELINES,
        },
        "provisioning": {"startup_prefetch": False},
        "storage": {"min_free_gib": 0.0},
    })
    mo = ModelOrchestrator(
        config=cfg,
        catalog=catalog,
        pipeline_catalog=sub_inventory,
        store=store,
        hosts={"agentic": text_host},
        report=hw,
        runtime_ready=lambda _r: True,
        runtime_ensure=lambda _r, _c, _p: store_dir,
        resolved_path=tmp_path / "resolved.json",
    )
    try:
        mo.ensure_model("agentic")
        assert text_host.loaded_model_id == "granite-4.2-8b-q4km"
        out_img = mo.generate_image("Plasma Relic", tmp_path / "relic.png", seed=7)
        prop = mo.generate_3d(out_img, tmp_path / "prop.glb", seed=7, subject="object")
        assert prop.is_file()
        out_glb = mo.generate_3d(out_img, tmp_path / "relic.glb", seed=7, subject="living")
        out_anim = mo.animate_3d(out_glb, tmp_path / "relic_anim.glb", seed=7)
        assert out_anim.is_file()
        # Crucially, placeholder CPU visual generation must NEVER unload the text model!
        text_host.unload.assert_not_called()
        assert text_host.loaded_model_id == "granite-4.2-8b-q4km"
    finally:
        mo.stop()
        store.close()
