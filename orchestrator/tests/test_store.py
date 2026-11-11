"""Store: install detection, archive extraction, and the shared path."""

from __future__ import annotations

import tarfile
import io
from concurrent.futures import CancelledError
from pathlib import Path

import pytest

from orchestrator.catalog import ModelDescriptor, Modality
from orchestrator.errors import ModelDownloadError
from orchestrator.storage import InstallEstimate, StorageError
from orchestrator.store import ModelStore


def _model(**overrides) -> ModelDescriptor:
    base = dict(
        id="test-model",
        modality=Modality.TEXT,
        family="Test",
        tier=0,
        quality=0.5,
        license="MIT",
        shippable=True,
        url="https://example.invalid/x",
        size_gb=0.1,
    )
    base.update(overrides)
    return ModelDescriptor(**base)


def test_single_file_install_detection(tmp_path: Path):
    store = ModelStore(tmp_path)
    model = _model(single_file=True)
    assert not store.is_installed(model)
    store.path_for(model).write_bytes(b"weights")
    assert store.is_installed(model)


def test_archive_install_requires_all_files(tmp_path: Path):
    store = ModelStore(tmp_path)
    model = _model(files=("model.onnx", "tokens.txt"))
    target = store.path_for(model)
    target.mkdir(parents=True)
    (target / "model.onnx").write_bytes(b"x")
    assert not store.is_installed(model)
    (target / "tokens.txt").write_bytes(b"x")
    assert store.is_installed(model)


def test_installed_returns_none_when_missing(tmp_path: Path):
    store = ModelStore(tmp_path)
    assert store.installed(_model(single_file=True)) is None


def test_extract_flattens_single_top_level_dir(tmp_path: Path):
    store = ModelStore(tmp_path)
    archive = tmp_path / "a.tar.gz"
    payload = tmp_path / "payload"
    (payload / "inner").mkdir(parents=True)
    (payload / "inner" / "model.onnx").write_bytes(b"weights")
    (payload / "inner" / "tokens.txt").write_bytes(b"tok")
    with tarfile.open(archive, "w:gz") as tar:
        tar.add(payload / "inner", arcname="top/inner")

    target = tmp_path / "out"
    store._extract(archive, target)
    assert (target / "inner" / "model.onnx").exists()
    assert (target / "inner" / "tokens.txt").exists()


def test_extract_rejects_corrupt_archive(tmp_path: Path):
    store = ModelStore(tmp_path)
    bad = tmp_path / "bad.tar.bz2"
    bad.write_bytes(b"not an archive")
    with pytest.raises(ModelDownloadError):
        store._extract(bad, tmp_path / "out")


def test_remove_refuses_unregistered_files(tmp_path: Path) -> None:
    model = _model(single_file=True)
    with ModelStore(tmp_path) as store:
        target = store.path_for(model)
        target.write_bytes(b"weights")
        with pytest.raises(StorageError, match="unowned model"):
            store.remove(model)
        assert target.read_bytes() == b"weights"
        assert store.is_installed(model)
        assert model.id not in store.storage.snapshot()["assets"]


def test_remove_deletes_owned_files_only(tmp_path: Path) -> None:
    model = _model(single_file=True)
    other = _model(id="other-model", single_file=True)
    with ModelStore(tmp_path) as store:
        for entry in (model, other):
            with store.storage.installation(entry.id, InstallEstimate(7)) as install:
                payload = install.staging / "payload"
                payload.write_bytes(b"weights")
                install.publish(payload, entry.id)
        unregistered = tmp_path / "user-model"
        unregistered.write_bytes(b"user data")

        store.remove(model)

        assert not store.path_for(model).exists()
        assert not store.is_installed(model)
        assert model.id not in store.storage.snapshot()["assets"]
        assert store.path_for(other).read_bytes() == b"weights"
        assert other.id in store.storage.snapshot()["assets"]
        assert unregistered.read_bytes() == b"user data"


def test_disk_usage_counts_files(tmp_path: Path):
    store = ModelStore(tmp_path)
    (tmp_path / "a.bin").write_bytes(b"x" * 1024)
    assert store.disk_usage_gb() > 0


def test_cancellation_removes_unverified_partial_download(monkeypatch, tmp_path: Path) -> None:
    response = io.BytesIO(b"weights")
    response.headers = {}
    monkeypatch.setattr("urllib.request.urlopen", lambda *args, **kwargs: response)

    def cancel(*args) -> None:
        raise CancelledError()

    with ModelStore(tmp_path / "cache") as store:
        with pytest.raises(CancelledError):
            store.ensure(_model(single_file=True, size_bytes=7), progress=cancel)
        assert not store.path_for(_model()).exists()
        assert not list(store.root.rglob("*.part"))
        assert not store.storage.snapshot()["assets"]
        assert not store.storage.snapshot()["installations"]


def test_exact_metadata_reserves_measured_disk_bytes(monkeypatch, tmp_path: Path) -> None:
    with ModelStore(tmp_path / "cache") as store:
        estimates = []

        def reserve(asset_id, estimate, **kwargs):
            estimates.append(estimate)
            raise RuntimeError("stop before downloading")

        monkeypatch.setattr(store.storage, "installation", reserve)
        with pytest.raises(RuntimeError, match="stop before downloading"):
            store.ensure(_model(size_gb=999, size_bytes=7, installed_size_bytes=11,
                                temporary_bytes=3))
        assert estimates == [InstallEstimate(7, extracted_bytes=11, temporary_bytes=3)]
