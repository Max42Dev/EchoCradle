"""Reuse the exact prior TextHost cache without claiming ownership or integrity."""
from __future__ import annotations

import hashlib
import json
import os
import threading
from dataclasses import replace
from pathlib import Path
from unittest.mock import Mock

import pytest

from orchestrator.deployment import RuntimeAssets
from orchestrator.catalog import Catalog
from orchestrator.config import CAPABILITIES, OrchestratorConfig
from orchestrator.hosts.text import TextHost
from orchestrator.orchestrator import ModelOrchestrator
from orchestrator.pipelines import PipelineCatalog, PipelineDescriptor
from orchestrator.runtimes import RuntimeCatalog, RuntimeDescriptor
from orchestrator.store import ModelStore
from test_resolution import hardware


@pytest.fixture
def restored(tmp_path: Path, monkeypatch):
    monkeypatch.setattr("urllib.request.urlopen", Mock(side_effect=AssertionError("No network")))
    runtime = RuntimeDescriptor(
        "llama.cpp", "b11471", "win-cuda-12.4-x64", "llama-server.exe",
        ("https://example.invalid/b11471/runtime.zip",),
        archive_sha256=("a" * 64,), archive_size_bytes=(650_000_000,),
        installed_size_bytes=14,
    )
    with ModelStore(tmp_path / "models") as store:
        cached = runtime.cache_dir(store.root)
        cached.mkdir(parents=True)
        (cached / runtime.executable).write_bytes(b"fixture")
        (cached / "dependency.dll").write_bytes(b"fixture")
        yield store, runtime, cached


def test_prior_binary_is_reused_readonly_without_archive_hash_or_adoption(restored):
    store, runtime, cached = restored
    speech_model = Catalog.default().get("piper-en-amy-low")
    inventory = Catalog([model for model in Catalog.default()] + [speech_model])
    assets = RuntimeAssets(store, RuntimeCatalog([runtime]))
    before = store.storage.snapshot()
    files = {p: (p.read_bytes(), p.stat().st_mtime_ns) for p in cached.iterdir()}
    key = assets.identity(runtime)
    assert assets.path(runtime) == cached
    assert assets.ready(key)
    report = Mock(side_effect=AssertionError("No installation should run"))
    assert assets.ensure(key, threading.Event(), report) == cached
    host = TextHost(runtime=runtime, binary_dir=assets.path(runtime), provision_on_load=False)
    assert host._ensure_binary() == cached / runtime.executable
    assert store.storage.snapshot() == before
    preview = store.storage.preview_cleanup((), draft_id="fixture", kinds=("runtime",))
    assert not preview.candidates
    assert {p: (p.read_bytes(), p.stat().st_mtime_ns) for p in cached.iterdir()} == files


@pytest.mark.parametrize("change", ["version", "variant", "executable", "size", "empty"])
def test_previous_cache_requires_exact_pinned_build_and_extracted_metadata(restored, change):
    store, runtime, cached = restored
    if change == "size":
        runtime = replace(runtime, installed_size_bytes=15)
    elif change == "empty":
        (cached / runtime.executable).write_bytes(b"")
    else:
        runtime = replace(runtime, **{change: "different"})
    assets = RuntimeAssets(store, RuntimeCatalog([runtime]))
    assert not assets.ready(assets.identity(runtime))
    assert assets.path(runtime) != cached
    assert not store.storage.snapshot()["assets"]


@pytest.mark.parametrize("link", ["hardlink", "symlink", "ancestor"])
def test_prior_runtime_cache_rejects_unsafe_tree_even_without_size_metadata(restored, link):
    store, runtime, cached = restored
    runtime = replace(runtime, installed_size_bytes=None)
    external = store.root.parent / "external"
    external.mkdir()
    (external / "other.dll").write_bytes(b"outside")
    try:
        if link == "hardlink":
            os.link(external / "other.dll", cached / "other.dll")
        elif link == "symlink":
            (cached / "other.dll").symlink_to(external / "other.dll")
        else:
            moved = external / "version"
            cached.parent.rename(moved)
            cached.parent.symlink_to(moved, target_is_directory=True)
    except OSError as error:
        pytest.skip(f"Filesystem link capability unavailable: {error}")
    assets = RuntimeAssets(store, RuntimeCatalog([runtime]))
    assert not assets.ready(assets.identity(runtime))
    assert assets.path(runtime) != cached
    assert not store.storage.snapshot()["assets"]


def test_prior_cache_readiness_never_opens_manifest_transaction(restored, monkeypatch):
    store, runtime, cached = restored
    monkeypatch.setattr(store.storage, "snapshot", Mock(side_effect=AssertionError("Manifest I/O")))
    assets = RuntimeAssets(store, RuntimeCatalog([runtime]))
    assert assets.ready(assets.identity(runtime))
    assert assets.path(runtime) == cached


def test_real_constructor_and_start_without_prefetch_reuse_cached_granite(
    restored, tmp_path, monkeypatch,
):
    store, runtime, cached = restored
    payload = b"offline Granite fixture, not inference weights"
    model = replace(Catalog.default().get("granite-4.2-8b-q4km"),
                    size_bytes=len(payload), installed_size_bytes=len(payload),
                    sha256=hashlib.sha256(payload).hexdigest())
    inventory = Catalog([model])
    store.path_for(model).write_bytes(payload)
    base_pipelines = PipelineCatalog.default(inventory)
    pipelines = PipelineCatalog(
        [p for p in base_pipelines if p.capability == "agentic"],
        capabilities={role: role == "agentic" for role in CAPABILITIES},
    )
    identifier = f"{model.id}:cuda"
    settings = OrchestratorConfig.from_dict({
        "pipelines": {"agentic": identifier},
        "provisioning": {"startup_prefetch": False},
    })
    ensure_model = Mock(side_effect=AssertionError("No model downloads"))
    ensure_runtime = Mock(side_effect=AssertionError("No runtime downloads"))
    monkeypatch.setattr(store, "ensure", ensure_model)
    monkeypatch.setattr(RuntimeAssets, "ensure", ensure_runtime)
    monkeypatch.setattr(TextHost, "load", Mock(side_effect=AssertionError("No inference")))
    before = store.storage.snapshot()["assets"]
    mo = ModelOrchestrator(
        config=settings, catalog=inventory, pipeline_catalog=pipelines, store=store,
        runtimes=RuntimeCatalog([runtime]), report=hardware(24, 128),
        resolved_path=tmp_path / "resolved.json",
    )
    try:
        assert isinstance(mo.text, TextHost)
        assert mo.text.binary_dir == cached
        assert mo.text.n_gpu_layers == 99
        assert mo.text.provision_on_load is False
        selection = mo.resolved.selections["agentic"]
        assert selection.resident_vram_gib == selection.peak_vram_gib
        assert store.is_installed(model)
        assert mo._deployment.ready(RuntimeAssets.identity(runtime))
        assert all(a.is_ready() for a in mo.provisioning._assets.values())
        mo.start()
        assert not mo.provisioning._queue
        assert not mo.provisioning._futures
        assert mo.text.loaded_model_id is None
        ensure_model.assert_not_called()
        ensure_runtime.assert_not_called()
        report = json.loads(mo.resolved_path.read_text(encoding="utf-8"))
        assert report["selections"]["agentic"]["resident_vram_gib"] == selection.peak_vram_gib
    finally:
        mo.stop()
    assert store.storage.snapshot()["assets"] == before
    assert (cached / runtime.executable).read_bytes() == b"fixture"