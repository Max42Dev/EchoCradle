"""Multi-file model assets: descriptor, download, cheap verification, adoption, roles."""

from __future__ import annotations

import hashlib
import io
import json
import os
from concurrent.futures import CancelledError
from dataclasses import replace
from pathlib import Path
from unittest.mock import Mock

import pytest

from orchestrator import store as store_module
from orchestrator.catalog import Catalog, FileRole, ModelDescriptor, ModelFile, Modality
from orchestrator.errors import ModelDownloadError
from orchestrator.hosts.base import HostError
from orchestrator.hosts.text import TextHost
from orchestrator.pipelines import _deployment_fingerprint
from orchestrator.storage import InstallEstimate
from orchestrator.store import InstalledModel, ModelStore

REVISION = "85a51187d937d87d799be9a10fa30732ee31432c"
BASE = f"https://huggingface.co/example/Split-GGUF/resolve/{REVISION}"
PAYLOADS = {
    "Q4/Split-Q4-00001-of-00002.gguf": (FileRole.MODEL, b"first split weights"),
    "Q4/Split-Q4-00002-of-00002.gguf": (FileRole.PART, b"engram table"),
    "mmproj-F16.gguf": (FileRole.MMPROJ, b"vision projector"),
}
TOTAL = sum(len(data) for _, data in PAYLOADS.values())
VISION = {"patch_px": 32, "max_image_tokens": 1024}


def _file(key: str, /, **changes) -> ModelFile:
    role, data = PAYLOADS[key]
    return ModelFile(**{"role": role, "path": key, "url": f"{BASE}/{key}",
                        "sha256": hashlib.sha256(data).hexdigest(),
                        "size_bytes": len(data), **changes})


def _model(**changes) -> ModelDescriptor:
    values = {
        "id": "split-model", "modality": Modality.TEXT, "family": "fixture", "tier": 0,
        "quality": 1.0, "license": "Apache-2.0", "shippable": True, "size_gb": 0.0,
        "revision": REVISION, "downloads": tuple(_file(path) for path in PAYLOADS),
        **changes,
    }
    # A projector requires the vision params (the catalog enforces both directions).
    if "params" not in changes and any(item.role is FileRole.MMPROJ
                                       for item in values["downloads"]):
        values["params"] = {"vision": VISION}
    return ModelDescriptor(**values)


def _serve(monkeypatch, payloads: dict[str, bytes] | None = None) -> list[str]:
    payloads = payloads or {f"{BASE}/{path}": data for path, (_, data) in PAYLOADS.items()}
    calls = []

    def open_url(url, **kwargs):
        calls.append(url)
        response = io.BytesIO(payloads[url])
        response.headers = {"Content-Length": str(len(payloads[url]))}
        return response

    monkeypatch.setattr("urllib.request.urlopen", open_url)
    return calls


def _no_hashing(monkeypatch) -> None:
    monkeypatch.setattr(store_module, "_sha256",
                        Mock(side_effect=AssertionError("must not re-hash")))


def _incoming(directory: Path) -> Path:
    directory.mkdir(parents=True)
    for path, (_, data) in PAYLOADS.items():
        (directory / Path(path).name).write_bytes(data)
    return directory


# -- descriptor ------------------------------------------------------------


def test_descriptor_round_trip_and_shape() -> None:
    model = _model()
    data = model.to_dict()
    assert {"url", "single_file", "files", "sha256", "size_bytes"}.isdisjoint(data)
    assert data["downloads"][0] == {
        "role": "model", "path": "Q4/Split-Q4-00001-of-00002.gguf",
        "url": f"{BASE}/Q4/Split-Q4-00001-of-00002.gguf",
        "sha256": hashlib.sha256(b"first split weights").hexdigest(),
        "size_bytes": len(b"first split weights"),
    }
    assert ModelDescriptor.from_dict(json.loads(json.dumps(data))) == model
    assert model.download_bytes == TOTAL
    assert model.source_url == f"{BASE}/Q4/Split-Q4-00001-of-00002.gguf"
    assert model.download("mmproj").path == "mmproj-F16.gguf"
    assert model.download(FileRole.PART).path.endswith("00002-of-00002.gguf")


def test_deployment_fingerprint_covers_downloads_and_keeps_existing_hashes() -> None:
    model = _model()
    changed = replace(model, downloads=(*model.downloads[:2],
                                        _file("mmproj-F16.gguf", size_bytes=99)))
    assert _deployment_fingerprint(model) != _deployment_fingerprint(changed)
    # Single-file descriptors keep their audited fingerprints (no new keys).
    audit = json.loads((Path(__file__).parents[1] / "orchestrator" /
                        "pipeline_evidence.json").read_text(encoding="utf-8"))
    granite = Catalog.default().get("granite-4.2-8b-q4km")
    assert (_deployment_fingerprint(granite)
            == audit["models"][granite.id]["descriptor_sha256"])


@pytest.mark.parametrize("changes", [
    {"url": f"{BASE}/x.gguf"},
    {"single_file": True},
    {"files": ("x.gguf",)},
    {"sha256": "a" * 64},
    {"size_bytes": 1},
    {"revision": None},
    {"revision": "0" * 40},  # URLs resolve a different revision.
    {"downloads": ()},  # Neither url nor downloads.
    {"downloads": (_file("mmproj-F16.gguf"),)},  # No model file.
    {"downloads": (_file("Q4/Split-Q4-00001-of-00002.gguf"),
                   _file("Q4/Split-Q4-00002-of-00002.gguf", role=FileRole.MODEL))},
    {"downloads": (_file("Q4/Split-Q4-00001-of-00002.gguf"), _file("mmproj-F16.gguf"),
                   _file("mmproj-F16.gguf", path="b/mmproj-F16.gguf"))},
    {"downloads": (_file("Q4/Split-Q4-00001-of-00002.gguf"), _file("mmproj-F16.gguf"),
                   _file("mmproj-F16.gguf", role=FileRole.PART, path="MMPROJ-f16.gguf"))},
    {"downloads": (_file("Q4/Split-Q4-00001-of-00002.gguf",
                         url=f"{BASE.replace(REVISION, 'main')}/x.gguf"),)},
])
def test_descriptor_rejects_incoherent_multi_file_layouts(changes) -> None:
    with pytest.raises(ValueError):
        _model(**changes)


@pytest.mark.parametrize("changes", [
    {"path": "../escape.gguf"}, {"path": "/abs.gguf"}, {"path": "a//b.gguf"},
    {"path": "a\\b.gguf"}, {"path": "C:x.gguf"}, {"path": "./x.gguf"}, {"path": ""},
    {"sha256": None}, {"sha256": "A" * 64}, {"size_bytes": None}, {"size_bytes": True},
    {"role": "weights"}, {"url": "http://example.invalid/x"},
])
def test_model_file_validation_is_strict(changes) -> None:
    with pytest.raises(ValueError):
        _file("mmproj-F16.gguf", **changes)


@pytest.mark.parametrize("url", [
    "https://huggingface.co/a/b/resolve/main/x.gguf",
    "https://huggingface.co/a/b/resolve/0123/x.gguf",
])
def test_single_file_hugging_face_urls_must_resolve_the_pinned_revision(url) -> None:
    with pytest.raises(ValueError, match="pinned revision"):
        _model(downloads=(), url=url, single_file=True, revision="abcd")


# -- download --------------------------------------------------------------


def test_download_installs_every_file_with_overall_progress(monkeypatch, tmp_path) -> None:
    calls = _serve(monkeypatch)
    model = _model()
    progress = []
    with ModelStore(tmp_path / "cache") as store:
        installed = store.ensure(model, progress=lambda *args: progress.append(args))
        assert calls == [item.url for item in model.downloads]
        for path, (_, data) in PAYLOADS.items():
            assert (installed.path / path).read_bytes() == data
        assert installed.path == store.path_for(model)
        assert {label for label, _, _ in progress} == {model.id}
        assert {total for _, _, total in progress} == {TOTAL}
        done = [value for _, value, _ in progress]
        assert done == sorted(done) and done[-1] == TOTAL
        assert model.id in store.storage.snapshot()["assets"]
        _no_hashing(monkeypatch)
        assert store.is_installed(model)
        assert store.ensure(model).path == installed.path


def test_disk_reservation_uses_the_total_of_all_files(monkeypatch, tmp_path) -> None:
    with ModelStore(tmp_path / "cache") as store:
        estimates = []

        def reserve(asset_id, estimate, **kwargs):
            estimates.append(estimate)
            raise RuntimeError("stop before downloading")

        monkeypatch.setattr(store.storage, "installation", reserve)
        with pytest.raises(RuntimeError, match="stop before downloading"):
            store.ensure(_model(size_gb=999, temporary_bytes=3))
        assert estimates == [InstallEstimate(TOTAL, temporary_bytes=3)]


@pytest.mark.parametrize("failure", ["hash", "size", "cancel"])
def test_failed_or_cancelled_multi_file_download_publishes_nothing(
    monkeypatch, tmp_path, failure,
) -> None:
    payloads = {f"{BASE}/{path}": data for path, (_, data) in PAYLOADS.items()}
    second = f"{BASE}/Q4/Split-Q4-00002-of-00002.gguf"
    if failure == "hash":
        payloads[second] = b"engram tablX"
    elif failure == "size":
        payloads[second] = b"engram table!"
    calls = _serve(monkeypatch, payloads)

    def progress(label: str, done: int, total: int) -> None:
        if failure == "cancel" and done > len(b"first split weights"):
            raise CancelledError()

    model = _model()
    error = CancelledError if failure == "cancel" else ModelDownloadError
    with ModelStore(tmp_path / "cache") as store:
        with pytest.raises(error):
            store.ensure(model, progress=progress)
        assert calls == [item.url for item in model.downloads[:2]]
        assert not store.path_for(model).exists()
        assert not store.storage.snapshot()["assets"]
        assert not store.storage.snapshot()["installations"]
        assert not list(store.root.rglob("*.part"))
        assert not list(store.root.glob(".staging-*"))
        assert not store.is_installed(model)


# -- cheap verification ----------------------------------------------------


def test_is_installed_rehashes_only_when_the_record_is_stale(monkeypatch, tmp_path) -> None:
    _serve(monkeypatch)
    model = _model()
    with ModelStore(tmp_path / "cache") as store:
        installed = store.ensure(model)
        record = store._record_path(model)
        assert record.is_file()
        projector = installed.role_file("mmproj")

        # Same size, new content: the mtime moves, so the record is stale.
        projector.write_bytes(b"vision projectoX")
        assert not store.is_installed(model)

        # Restored content with a fresh mtime: re-hashed, not yet re-recorded.
        projector.write_bytes(b"vision projector")
        hashes = Mock(wraps=store_module._sha256)
        monkeypatch.setattr(store_module, "_sha256", hashes)
        assert store.is_installed(model)
        assert hashes.call_count == len(PAYLOADS)

        # Once the file has settled, the re-hash writes a fresh record.
        settled = projector.stat().st_mtime_ns - 10 * 10 ** 9
        os.utime(projector, ns=(settled, settled))
        assert store.is_installed(model)
        _no_hashing(monkeypatch)
        assert store.is_installed(model)

        # A missing record falls back to hashing.
        record.unlink()
        monkeypatch.setattr(store_module, "_sha256", hashes)
        hashes.reset_mock()
        assert store.is_installed(model)
        assert hashes.call_count == len(PAYLOADS)


def test_wrong_size_or_missing_file_fails_without_hashing(monkeypatch, tmp_path) -> None:
    _serve(monkeypatch)
    model = _model()
    with ModelStore(tmp_path / "cache") as store:
        installed = store.ensure(model)
        _no_hashing(monkeypatch)
        part = installed.role_file(FileRole.PART)
        part.write_bytes(b"short")
        assert not store.is_installed(model)
        part.unlink()
        assert not store.is_installed(model)
        assert store.installed(model) is None


def test_large_single_file_uses_the_record_too(monkeypatch, tmp_path) -> None:
    payload = b"single weights"
    url = "https://example.invalid/pinned/single.gguf"
    _serve(monkeypatch, {url: payload})
    model = _model(downloads=(), url=url, single_file=True, sha256=hashlib.sha256(
        payload).hexdigest(), size_bytes=len(payload))
    with ModelStore(tmp_path / "cache") as store:
        installed = store.ensure(model)
        assert installed.path.read_bytes() == payload
        with monkeypatch.context() as patch:
            _no_hashing(patch)
            assert store.is_installed(model)
        installed.path.write_bytes(b"single weightX")
        assert not store.is_installed(model)


# -- adoption --------------------------------------------------------------


def test_adopt_moves_verified_files_into_the_store(monkeypatch, tmp_path) -> None:
    monkeypatch.setattr("urllib.request.urlopen", Mock(side_effect=AssertionError("network")))
    incoming = _incoming(tmp_path / "incoming")
    model = _model()
    progress = []
    with ModelStore(tmp_path / "cache") as store:
        installed = store.adopt(model, incoming, progress=lambda *a: progress.append(a))
        assert not any(incoming.iterdir())
        for path, (_, data) in PAYLOADS.items():
            assert (installed.path / path).read_bytes() == data
        assert progress[-1] == (model.id, TOTAL, TOTAL)
        assert model.id in store.storage.snapshot()["assets"]
        assert not store.storage.snapshot()["installations"]
        _no_hashing(monkeypatch)
        assert store.is_installed(model)
        assert store.ensure(model).path == installed.path
        with pytest.raises(ModelDownloadError, match="already present"):
            store.adopt(model, incoming)


@pytest.mark.parametrize("failure", ["hash", "size", "missing", "installed"])
def test_adopt_mismatch_leaves_the_source_untouched(tmp_path, failure) -> None:
    incoming = _incoming(tmp_path / "incoming")
    model = _model()
    if failure == "hash":
        (incoming / "mmproj-F16.gguf").write_bytes(b"vision projectoX")
    elif failure == "size":
        (incoming / "mmproj-F16.gguf").write_bytes(b"vision")
    elif failure == "missing":
        (incoming / "mmproj-F16.gguf").unlink()
    else:
        model = replace(model, installed_size_bytes=TOTAL + 1)
    before = {path.name: path.read_bytes() for path in incoming.iterdir()}
    with ModelStore(tmp_path / "cache") as store:
        with pytest.raises(ModelDownloadError,
                           match="mismatch" if failure != "missing" else "missing"):
            store.adopt(model, incoming)
        assert {path.name: path.read_bytes() for path in incoming.iterdir()} == before
        assert not store.path_for(model).exists()
        assert not store.storage.snapshot()["assets"]
        assert not store.storage.snapshot()["installations"]
        assert not list(store.root.glob(".staging-*"))


def test_adopt_requires_a_multi_file_descriptor(tmp_path) -> None:
    single = _model(downloads=(), url="https://example.invalid/x.gguf", single_file=True)
    with ModelStore(tmp_path / "cache") as store:
        with pytest.raises(ModelDownloadError, match="multi-file"):
            store.adopt(single, tmp_path)


def test_adopt_command_uses_the_catalog_and_store_home(monkeypatch, tmp_path, capsys) -> None:
    incoming = _incoming(tmp_path / "incoming")
    catalog = tmp_path / "catalog.json"
    catalog.write_text(json.dumps({"models": [_model().to_dict()]}), encoding="utf-8")
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path / "home"))
    assert store_module.main(["adopt", "split-model", str(incoming),
                              "--catalog", str(catalog)]) == 0
    target = tmp_path / "home" / "models" / "split-model"
    assert (target / "mmproj-F16.gguf").read_bytes() == b"vision projector"
    assert "installed at" in capsys.readouterr().out


# -- roles and the text host -----------------------------------------------


def test_role_lookup(tmp_path) -> None:
    model = InstalledModel(_model(), tmp_path)
    assert model.role_file("model") == tmp_path / "Q4/Split-Q4-00001-of-00002.gguf"
    assert model.role_file(FileRole.MMPROJ) == tmp_path / "mmproj-F16.gguf"
    assert model.role_file("part") == tmp_path / "Q4/Split-Q4-00002-of-00002.gguf"
    without_projector = InstalledModel(_model(downloads=_model().downloads[:2]), tmp_path)
    assert without_projector.role_file("mmproj") is None
    single = InstalledModel(Catalog.default().get("granite-4.2-8b-q4km"), tmp_path / "w.gguf")
    assert single.role_file("model") == tmp_path / "w.gguf"
    assert single.role_file("mmproj") is None
    archive = InstalledModel(Catalog.default().get("kokoro-en-v0_19"), tmp_path)
    assert archive.role_file("model") is None
    with pytest.raises(ValueError):
        model.role_file("weights")


@pytest.mark.parametrize("layout", ["multi", "single", "missing"])
def test_text_host_passes_the_model_role_file(monkeypatch, tmp_path, layout) -> None:
    monkeypatch.setattr("orchestrator.hosts.text._download",
                        Mock(side_effect=AssertionError("downloads are forbidden")))
    host = TextHost(binary_dir=tmp_path, startup_timeout_s=0)
    monkeypatch.setattr(host, "_ensure_binary", Mock(return_value=tmp_path / "server.exe"))
    monkeypatch.setattr(host, "_wait_for_health", Mock())
    spawn = Mock()
    monkeypatch.setattr("orchestrator.hosts.text.subprocess.Popen", spawn)
    if layout == "single":
        expected = tmp_path / "weights.gguf"
        expected.write_bytes(b"x")
        model = InstalledModel(Catalog.default().get("granite-4.2-8b-q4km"), expected)
    else:
        directory = tmp_path / "split-model"
        expected = directory / "Q4/Split-Q4-00001-of-00002.gguf"
        expected.parent.mkdir(parents=True)
        if layout == "multi":
            expected.write_bytes(b"x")
            (directory / "mmproj-F16.gguf").write_bytes(b"p")
        model = InstalledModel(_model(), directory)
    if layout == "missing":
        with pytest.raises(HostError, match="GGUF not found"):
            host._start_server(model)
        spawn.assert_not_called()
        return
    host._start_server(model)
    command = spawn.call_args.args[0]
    assert command[command.index("-m") + 1] == str(expected)
    if layout == "single":
        assert "--mmproj" not in command and not host.vision
        return
    # A model with a projector loads it on the GPU with the catalog's per-image cap.
    assert command[command.index("--mmproj") + 1] == str(directory / "mmproj-F16.gguf")
    assert "--mmproj-offload" in command
    assert command[command.index("--image-max-tokens") + 1] == "1024"


def test_missing_projector_fails_the_load(monkeypatch, tmp_path) -> None:
    host = TextHost(binary_dir=tmp_path, startup_timeout_s=0, n_gpu_layers=0)
    monkeypatch.setattr(host, "_ensure_binary", Mock(return_value=tmp_path / "server.exe"))
    spawn = Mock()
    monkeypatch.setattr("orchestrator.hosts.text.subprocess.Popen", spawn)
    directory = tmp_path / "split-model"
    (directory / "Q4").mkdir(parents=True)
    (directory / "Q4/Split-Q4-00001-of-00002.gguf").write_bytes(b"x")
    with pytest.raises(HostError, match="vision projector not found"):
        host._start_server(InstalledModel(_model(), directory))
    spawn.assert_not_called()


def test_cpu_text_model_keeps_its_projector_on_the_cpu(monkeypatch, tmp_path) -> None:
    host = TextHost(binary_dir=tmp_path, startup_timeout_s=0, n_gpu_layers=0)
    monkeypatch.setattr(host, "_ensure_binary", Mock(return_value=tmp_path / "server.exe"))
    monkeypatch.setattr(host, "_wait_for_health", Mock())
    spawn = Mock()
    monkeypatch.setattr("orchestrator.hosts.text.subprocess.Popen", spawn)
    directory = tmp_path / "split-model"
    (directory / "Q4").mkdir(parents=True)
    (directory / "Q4/Split-Q4-00001-of-00002.gguf").write_bytes(b"x")
    (directory / "mmproj-F16.gguf").write_bytes(b"p")
    host._start_server(InstalledModel(_model(), directory))
    assert "--no-mmproj-offload" in spawn.call_args.args[0]


@pytest.mark.parametrize("changes, message", [
    ({"params": {}}, "params.vision exactly"),
    ({"downloads": (_file("Q4/Split-Q4-00001-of-00002.gguf"),),
      "params": {"vision": VISION}}, "params.vision exactly"),
    ({"modality": Modality.TTS}, "Only text models"),
])
def test_vision_declarations_match_the_projector(changes, message) -> None:
    with pytest.raises(ValueError, match=message):
        _model(**changes)


def test_vision_property_follows_the_projector() -> None:
    assert _model().vision
    assert not _model(downloads=(_file("Q4/Split-Q4-00001-of-00002.gguf"),)).vision
    assert Catalog.default().get("qwen4-35b-a3b-ud-q4kxl").vision
    assert not Catalog.default().get("granite-4.2-8b-q4km").vision
