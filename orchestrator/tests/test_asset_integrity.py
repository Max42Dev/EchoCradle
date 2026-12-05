"""Exact artifact metadata is consumed offline; never download real weights."""

from __future__ import annotations

import hashlib
import io
import json
import tarfile
import threading
import zipfile
from dataclasses import replace
from pathlib import Path

import pytest

from orchestrator.catalog import Catalog, ModelDescriptor, Modality
from orchestrator.deployment import DependencyNotReady, RuntimeAssets
from orchestrator.errors import ModelDownloadError
from orchestrator.runtimes import RuntimeCatalog, RuntimeDescriptor
from orchestrator.store import ModelStore


def model(**changes) -> ModelDescriptor:
    return ModelDescriptor(**{
        "id": "fixture", "modality": Modality.TEXT, "family": "fixture", "tier": 0,
        "quality": 1, "license": "MIT", "shippable": True,
        "url": "https://example.invalid/pinned/weights", "size_gb": 0,
        "single_file": True, **changes,
    })


def responses(monkeypatch, payloads: dict[str, bytes], length: bool = False) -> list[str]:
    calls = []

    def open_url(url, **kwargs):
        calls.append(url)
        response = io.BytesIO(payloads[url])
        response.headers = {"Content-Length": str(len(payloads[url]))} if length else {}
        return response

    monkeypatch.setattr("urllib.request.urlopen", open_url)
    return calls


@pytest.mark.parametrize("changes", [
    {"sha256": "invented"}, {"sha256": "A" * 64}, {"size_bytes": True},
    {"size_bytes": 1.0}, {"size_bytes": -1}, {"installed_size_bytes": "1"},
    {"temporary_bytes": False}, {"revision": "main"}, {"revision": "../bad"},
    {"url": "http://example.invalid/x"}, {"url": "https://u:p@example.invalid/x"},
    {"url": "https://example.invalid/x?token=x"}, {"url": "https://example.invalid/x#x"},
    {"url": "https://example.invalid/\nx"}, {"url": "https://example.invalid/\\x"},
])
def test_model_metadata_validation_is_strict(changes) -> None:
    with pytest.raises(ValueError):
        model(**changes)


def test_metadata_roundtrip_and_optional_defaults() -> None:
    original = model(revision="deadbeef", sha256="a" * 64, size_bytes=7,
                     installed_size_bytes=7, temporary_bytes=0)
    assert ModelDescriptor.from_dict(original.to_dict()) == original
    assert model().sha256 is None
    assert "sha256" not in model().to_dict()


def test_packaged_metadata_matches_published_audit() -> None:
    audit = json.loads((Path(__file__).parents[1] / "orchestrator" /
                        "pipeline_evidence.json").read_text(encoding="utf-8"))
    for descriptor in Catalog.default():
        record = audit["models"][descriptor.id]
        assert descriptor.source_url == record["download_source"]
        assert descriptor.revision == record["revision"]
        assert descriptor.sha256 == record["sha256"]
        assert descriptor.size_bytes == record["size_bytes"]
        # Multi-file models pin every file; the audit records each one.
        assert [(d.url, d.sha256, d.size_bytes) for d in descriptor.downloads] == [
            (d["url"], d["sha256"], d["size_bytes"]) for d in record.get("downloads", [])]
    runtime = RuntimeCatalog.default().get("llama.cpp")
    record = audit["runtimes"][RuntimeAssets.identity(runtime)]
    assert runtime.archives == tuple(a["url"] for a in record["archives"])
    assert runtime.archive_sha256 == tuple(a["sha256"] for a in record["archives"])
    assert runtime.archive_size_bytes == tuple(a["size_bytes"] for a in record["archives"])
    assert not audit["complete_stack_approvals"]


def test_model_exact_url_hash_and_progress_without_content_length(monkeypatch, tmp_path) -> None:
    payload = b"verified weights"
    descriptor = model(size_bytes=len(payload), sha256=hashlib.sha256(payload).hexdigest())
    calls = responses(monkeypatch, {descriptor.url: payload})
    progress = []
    with ModelStore(tmp_path / "cache") as store:
        result = store.ensure(descriptor, progress=lambda *args: progress.append(args))
        assert result.path.read_bytes() == payload
        assert calls == [descriptor.url]
        assert progress[-1] == (descriptor.id, len(payload), len(payload))
        result.path.write_bytes(b"corrupt weights!")
        assert not store.is_installed(descriptor)


def test_unowned_single_file_cache_still_requires_matching_hash(monkeypatch, tmp_path) -> None:
    payload = b"verified weights"
    descriptor = model(size_bytes=len(payload), sha256=hashlib.sha256(payload).hexdigest())
    monkeypatch.setattr("urllib.request.urlopen", lambda *a, **k: pytest.fail("No network"))
    with ModelStore(tmp_path / "cache") as store:
        target = store.path_for(descriptor)
        target.write_bytes(payload)
        before = store.storage.snapshot()
        assert store.is_installed(descriptor)
        target.write_bytes(b"x" * len(payload))
        assert not store.is_installed(descriptor)
        assert store.installed(descriptor) is None
        assert target.read_bytes() == b"x" * len(payload)
        assert store.storage.snapshot() == before


@pytest.mark.parametrize("length", [False, True])
@pytest.mark.parametrize("failure", ["hash", "short", "long", "installed"])
def test_model_mismatch_never_publishes(monkeypatch, tmp_path, failure, length) -> None:
    payload = b"weights"
    descriptor = model(size_bytes=len(payload), sha256=hashlib.sha256(payload).hexdigest())
    if failure == "hash":
        descriptor = replace(descriptor, sha256="0" * 64)
    elif failure == "short":
        descriptor = replace(descriptor, size_bytes=len(payload) + 1)
    elif failure == "long":
        descriptor = replace(descriptor, size_bytes=len(payload) - 1)
    else:
        descriptor = replace(descriptor, installed_size_bytes=100)
    responses(monkeypatch, {descriptor.url: payload}, length)
    with ModelStore(tmp_path / "cache") as store:
        with pytest.raises(ModelDownloadError, match="mismatch"):
            store.ensure(descriptor)
        assert not store.path_for(descriptor).exists()
        assert not store.storage.snapshot()["assets"]
        assert not store.storage.snapshot()["installations"]
        assert not list(store.root.rglob("*.part"))


def test_archive_model_verifies_download_and_extracted_bytes(monkeypatch, tmp_path) -> None:
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w:gz") as archive:
        member = tarfile.TarInfo("top/model.onnx")
        member.size = 7
        archive.addfile(member, io.BytesIO(b"weights"))
    payload = buffer.getvalue()
    descriptor = model(single_file=False, files=("model.onnx",), size_bytes=len(payload),
                       sha256=hashlib.sha256(payload).hexdigest(), installed_size_bytes=8)
    responses(monkeypatch, {descriptor.url: payload})
    with ModelStore(tmp_path / "cache") as store:
        with pytest.raises(ModelDownloadError, match="installed size"):
            store.ensure(descriptor)
        assert not store.path_for(descriptor).exists()
        installed = store.ensure(replace(descriptor, installed_size_bytes=7))
        assert installed.file("model.onnx").read_bytes() == b"weights"


@pytest.mark.parametrize("changes", [
    {"archive_sha256": ("bad",)}, {"archive_size_bytes": (True,)},
    {"archive_size_bytes": (-1,)}, {"archive_sha256": (None, None)},
    {"archive_size_bytes": (1, 2)}, {"installed_size_bytes": False},
    {"temporary_bytes": -1},
])
def test_runtime_metadata_validation(changes) -> None:
    with pytest.raises(ValueError):
        RuntimeDescriptor("engine", "v1", "cpu", "server.exe",
                          ("https://example.invalid/runtime.zip",), **changes)


@pytest.mark.parametrize("failure", [None, "hash", "size", "installed"])
def test_runtime_all_archives_verified_before_publication(monkeypatch, tmp_path, failure) -> None:
    urls = ("https://example.invalid/server.zip", "https://example.invalid/deps.zip")
    payloads = {}
    for url, filename in zip(urls, ("server.exe", "dependency.dll")):
        buffer = io.BytesIO()
        with zipfile.ZipFile(buffer, "w") as archive:
            archive.writestr(filename, b"fixture")
        payloads[url] = buffer.getvalue()
    hashes = tuple(hashlib.sha256(payloads[url]).hexdigest() for url in urls)
    sizes = tuple(len(payloads[url]) for url in urls)
    descriptor = RuntimeDescriptor(
        "engine", "v1", "cpu", "server.exe", urls,
        archive_sha256=(hashes[0], "0" * 64) if failure == "hash" else hashes,
        archive_size_bytes=(sizes[0], sizes[1] + 1) if failure == "size" else sizes,
        installed_size_bytes=15 if failure == "installed" else 14,
    )
    calls = responses(monkeypatch, payloads)
    reports = []
    with ModelStore(tmp_path / "cache") as store:
        assets = RuntimeAssets(store, RuntimeCatalog([descriptor]))
        key = assets.identity(descriptor)
        if failure:
            with pytest.raises((ModelDownloadError, DependencyNotReady), match="mismatch"):
                assets.ensure(key, threading.Event(), reports.append)
            assert not assets.ready(key)
            assert not assets.path(descriptor).exists()
            assert not store.storage.snapshot()["assets"]
        else:
            assets.ensure(key, threading.Event(), reports.append)
            assert assets.ready(key)
            downloading = [report for report in reports if report.state == "downloading"]
            assert downloading[-1].completed_bytes == sum(sizes)
            assert all(report.total_bytes == sum(sizes) for report in downloading)
        assert calls == list(urls)
        assert not store.storage.snapshot()["installations"]