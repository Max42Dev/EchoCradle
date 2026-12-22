"""Configuration inspection must not create application or model directories."""

import importlib
from pathlib import Path
from types import SimpleNamespace

import pytest

from orchestrator.config import OrchestratorConfig, config_path
from orchestrator.configuration import ConfigurationFacade
from orchestrator.paths import app_dir, cache_dir, logs_dir, model_store_dir
from orchestrator.pipelines import PipelineCatalog
from orchestrator.resolution import HardwareSnapshot


@pytest.mark.parametrize("operation", ["describe", "load", "probe"])
def test_default_facade_never_attempts_mkdir(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, operation: str,
) -> None:
    home = tmp_path / "absent" / "home"
    monkeypatch.setenv("ECHOCRADLE_HOME", str(home))
    monkeypatch.delenv("ECHOCRADLE_CONFIG", raising=False)
    probe_module = importlib.import_module("orchestrator.probe")
    resolution = importlib.import_module("orchestrator.resolution")
    monkeypatch.setattr(probe_module, "_query_nvidia_smi", lambda: [])
    monkeypatch.setattr(probe_module, "_total_ram_gb", lambda: 32.0)
    monkeypatch.setattr(resolution, "_available_ram_gib", lambda: 12.0)
    monkeypatch.setattr(resolution, "_available_commit_gib", lambda: 40.0)
    disk_paths = []

    def disk_usage(path: Path) -> SimpleNamespace:
        disk_paths.append(path)
        assert path == tmp_path
        return SimpleNamespace(free=64 * 1024 ** 3)

    def forbid_mkdir(self: Path, *args: object, **kwargs: object) -> None:
        pytest.fail(f"Read-only operation attempted mkdir: {self}")

    monkeypatch.setattr(probe_module.shutil, "disk_usage", disk_usage)
    with monkeypatch.context() as readonly:
        readonly.setattr(Path, "mkdir", forbid_mkdir)
        facade = ConfigurationFacade()
        if operation == "describe":
            assert facade.describe_configuration_options()["schema_version"] == 1
        elif operation == "load":
            loaded = facade.load_configuration()
            assert loaded.path == home / "orchestrator.json"
            assert loaded.config == OrchestratorConfig()
            assert loaded.revision == "missing"
        else:
            hardware = facade.probe_configuration_hardware()
            assert hardware.devices == ()
            assert hardware.available_ram_gib == 12.0
            assert hardware.free_disk_gib == 64.0
    assert disk_paths == ([tmp_path] if operation == "probe" else [])
    assert not home.parent.exists()


def test_explicit_save_creates_missing_parent(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
) -> None:
    home = tmp_path / "absent" / "home"
    monkeypatch.setenv("ECHOCRADLE_HOME", str(home))
    monkeypatch.delenv("ECHOCRADLE_CONFIG", raising=False)
    facade = ConfigurationFacade(PipelineCatalog([]))
    hardware = HardwareSnapshot((), 32, 64, 123)
    draft = OrchestratorConfig()
    preview = facade.preview_configuration(draft, hardware)
    assert preview.feasible
    path = config_path()
    assert not home.exists()
    saved = facade.save_configuration(
        path, draft, hardware, expected_revision="missing", preview=preview,
    )
    assert path.is_file()
    assert saved == facade.load_configuration(path)
    assert not (home / "models").exists()


def test_catalog_visual_discovery_is_read_only_and_never_constructs_host(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
) -> None:
    """Reconstruction rows read deployment metadata only: no hosts, git or directories."""
    from orchestrator import visual, visual_deployment

    deployment = tmp_path / "absent" / "visual.json"
    monkeypatch.setenv("ECHOCRADLE_VISUAL_CONFIG", str(deployment))

    def forbidden(*args: object, **kwargs: object) -> None:
        pytest.fail("Catalog inspection constructed a host, ran git or created a directory")

    monkeypatch.setattr(visual_deployment, "VisualHost", forbidden)
    monkeypatch.setattr(visual.subprocess, "check_output", forbidden)
    monkeypatch.setattr(Path, "mkdir", forbidden)
    options = ConfigurationFacade().describe_configuration_options()
    assert all(row["supported"] for row in options["capabilities"])
    assert not deployment.parent.exists()


@pytest.mark.parametrize("directory, name", [
    (app_dir, ""), (model_store_dir, "models"),
    (cache_dir, "cache"), (logs_dir, "logs"),
])
def test_writer_path_helpers_still_create_directories(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch, directory, name: str,
) -> None:
    home = tmp_path / "absent" / "home"
    monkeypatch.setenv("ECHOCRADLE_HOME", str(home))
    result = directory()
    assert result == home / name
    assert result.is_dir()