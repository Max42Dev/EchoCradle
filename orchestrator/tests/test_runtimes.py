"""Runtime configuration and provisioning tests without network or native inference."""

from __future__ import annotations

import io
import json
import tarfile
import threading
from dataclasses import replace
from pathlib import Path
from unittest.mock import Mock

import pytest

from orchestrator.catalog import Catalog, Modality
from orchestrator.deployment import RuntimeAssets
from orchestrator.runtimes import RuntimeCatalog
from orchestrator.service import ServiceConfig, _Runtime
from orchestrator.storage import ManagedStorage
from orchestrator.store import ModelStore


def write_runtime(path: Path, **changes: object) -> Path:
    entry = {
        "id": "llama.cpp", "version": "b12345", "variant": "win-cpu-x64",
        "executable": "custom-server.exe",
        "archives": ["https://example.com/runtime.zip"],
        **changes,
    }
    path.write_text(json.dumps({"runtimes": [entry]}), encoding="utf-8")
    return path


def test_packaged_runtime_is_pinned() -> None:
    engine, dust = (RuntimeCatalog.default().get(name) for name in ("strata", "llama.cpp"))
    assert (engine.version, engine.variant) == ("0.1.100", "win-cuda13-x64")
    assert (dust.version, dust.variant) == ("b13603", "win-cuda-12.4-x64")
    assert all(len(r.archives) == len(r.archive_sha256) == 2 for r in (engine, dust))


def test_runtime_override_precedence(monkeypatch, tmp_path: Path) -> None:
    environment = write_runtime(tmp_path / "environment.json")
    explicit = write_runtime(tmp_path / "explicit.json", version="b54321")
    monkeypatch.setenv("ECHOCRADLE_RUNTIME_CONFIG", str(environment))
    assert RuntimeCatalog.default().get("llama.cpp").version == "b12345"
    assert RuntimeCatalog.default(explicit).get("llama.cpp").version == "b54321"


def test_invalid_override_does_not_fall_back(monkeypatch, tmp_path: Path) -> None:
    monkeypatch.setenv("ECHOCRADLE_RUNTIME_CONFIG", str(tmp_path / "missing.json"))
    with pytest.raises(FileNotFoundError):
        RuntimeCatalog.default()


@pytest.mark.parametrize("changes", [
    {"version": "../escape"}, {"version": "latest"}, {"variant": "/absolute"},
    {"executable": "../server.exe"}, {"archives": []}, {"archives": "wrong"},
    {"archives": [42]}, {"archives": ["http://example.com/runtime.zip"]},
    {"archives": ["https://user:secret@example.com/runtime.zip"]},
    {"archives": ["https://example.com/runtime.tar"]},
    {"archives": ["https://example.com/a.zip", "https://other.example/a.zip"]},
    {"unknown": True},
])
def test_invalid_runtime_config_is_rejected(tmp_path: Path, changes: dict) -> None:
    with pytest.raises(ValueError):
        RuntimeCatalog.from_json(write_runtime(tmp_path / "runtimes.json", **changes))


def test_duplicate_runtime_ids_are_rejected() -> None:
    runtime = RuntimeCatalog.default().get("llama.cpp")
    with pytest.raises(ValueError, match="Duplicate"):
        RuntimeCatalog([runtime, runtime])


def test_runtime_optional_exact_metadata_loads(tmp_path: Path) -> None:
    runtime = RuntimeCatalog.from_json(write_runtime(
        tmp_path / "exact.json", archive_sha256=["a" * 64], archive_size_bytes=[123],
        installed_size_bytes=456, temporary_bytes=78,
    )).get("llama.cpp")
    assert runtime.archive_sha256 == ("a" * 64,)
    assert runtime.archive_size_bytes == (123,)
    assert runtime.installed_size_bytes == 456
    assert runtime.temporary_bytes == 78


@pytest.mark.parametrize("changes", [
    {"archive_sha256": "a" * 64}, {"archive_sha256": ["bad"]},
    {"archive_size_bytes": [True]}, {"archive_size_bytes": [1, 2]},
    {"temporary_bytes": "1"}, {"installed_size_bytes": -1},
])
def test_runtime_invalid_exact_metadata_rejected(tmp_path: Path, changes: dict) -> None:
    with pytest.raises(ValueError):
        RuntimeCatalog.from_json(write_runtime(tmp_path / "invalid.json", **changes))


def test_cache_isolated_by_version_and_variant(tmp_path: Path) -> None:
    runtime = RuntimeCatalog.default().get("llama.cpp")
    assert runtime.cache_dir(tmp_path) != replace(runtime, version="b12345").cache_dir(tmp_path)
    assert runtime.cache_dir(tmp_path) != replace(runtime, variant="win-cpu-x64").cache_dir(tmp_path)


def _tarred_runtime(tmp_path: Path, monkeypatch, *names: str) -> tuple[RuntimeAssets, str]:
    runtime = RuntimeCatalog.from_json(write_runtime(
        tmp_path / "config.json", archives=["https://example.com/engine.tar.gz"])).get("llama.cpp")
    store = ModelStore(tmp_path / "store", storage=ManagedStorage(tmp_path / "store",
                                                                  min_free_gib=0))

    def fetch(url: str, destination: Path, *args: object, **kwargs: object) -> None:
        with tarfile.open(destination, "w:gz") as archive:
            for name in names:
                member = tarfile.TarInfo(name)
                member.size = 4
                archive.addfile(member, io.BytesIO(b"data"))

    monkeypatch.setattr(store, "_fetch_file", fetch)
    return RuntimeAssets(store, RuntimeCatalog([runtime])), RuntimeAssets.identity(runtime)


def test_a_tarred_runtime_is_installed(monkeypatch, tmp_path: Path) -> None:
    assets, identity = _tarred_runtime(tmp_path, monkeypatch, "engine/custom-server.exe")
    assets.ensure(identity, threading.Event(), lambda progress: None)
    assert assets.ready(identity)
    assets.store.close()


def test_a_tarred_runtime_cannot_leave_its_folder(monkeypatch, tmp_path: Path) -> None:
    assets, identity = _tarred_runtime(tmp_path, monkeypatch, "custom-server.exe", "../evil.txt")
    with pytest.raises(tarfile.OutsideDestinationError):
        assets.ensure(identity, threading.Event(), lambda progress: None)
    assert not assets.ready(identity) and not list(tmp_path.rglob("evil.txt"))
    assets.store.close()


def test_model_catalog_override_precedence(monkeypatch, tmp_path: Path) -> None:
    def write_catalog(name: str, preference: str) -> Path:
        path = tmp_path / name
        path.write_text(json.dumps({
            "models": [], "preferred_models": {"text": preference},
        }), encoding="utf-8")
        return path

    environment = write_catalog("environment.json", "environment-model")
    explicit = write_catalog("explicit.json", "explicit-model")
    monkeypatch.setenv("ECHOCRADLE_MODEL_CATALOG", str(environment))
    assert Catalog.default().preferred_model_id(Modality.TEXT) == "environment-model"
    assert Catalog.default(explicit).preferred_model_id(Modality.TEXT) == "explicit-model"


def test_service_startup_uses_external_configs_and_store_root(monkeypatch, tmp_path: Path) -> None:
    runtime_path = write_runtime(tmp_path / "runtime.json")
    model_path = tmp_path / "models.json"
    model_path.write_text('{"models": []}', encoding="utf-8")
    facade = Mock()
    facade.runtimes = RuntimeCatalog.from_json(runtime_path)
    facade._hosts = {}
    facade.start.side_effect = RuntimeError("stop before model loading")
    factory = Mock(return_value=facade)
    monkeypatch.setattr("orchestrator.orchestrator.ModelOrchestrator", factory)
    root = tmp_path / "store"
    runtime = _Runtime(ServiceConfig(
        store_root=root, runtime_config=runtime_path, model_catalog=model_path,
    ), None, Mock())
    runtime.loop = Mock()
    try:
        with pytest.raises(RuntimeError, match="stop before model loading"):
            runtime._load_profile()
        assert len(factory.call_args.kwargs["catalog"]) == 0
        assert factory.call_args.kwargs["runtimes"].get("llama.cpp").version == "b12345"
        assert factory.call_args.kwargs["store"].root == root
        facade.start.assert_called_once_with()
    finally:
        if runtime.model_store is not None:
            runtime.model_store.close()
        for executor in runtime.executors.values():
            executor.shutdown(wait=True)