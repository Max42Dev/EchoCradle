"""The model store moves to the fast disk's copy while that copy exists (paths.fast_dir)."""
import json

import pytest

from orchestrator import worker_setup
from orchestrator.paths import FAST_DISK_FILE, app_dir, fast_dir, logs_dir, model_store_dir
from orchestrator.visual_deployment import visual_config_path


@pytest.fixture
def home(tmp_path, monkeypatch):
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path / "home"))
    monkeypatch.delenv("ECHOCRADLE_VISUAL_CONFIG", raising=False)
    return app_dir()


def point(home, target) -> None:
    (home / FAST_DISK_FILE).write_text(json.dumps({"home": str(target)}), "utf-8")


def test_store_and_worker_deployment_come_from_the_copy(home, tmp_path):
    copy = tmp_path / "fast"
    (copy / "models").mkdir(parents=True)
    point(home, copy)
    assert model_store_dir() == copy / "models"
    assert visual_config_path() == home / "visual.json"  # Not copied: no worker setup yet.
    (copy / "visual.json").write_text("{}", "utf-8")
    assert visual_config_path() == copy / "visual.json"
    assert logs_dir() == home / "logs"  # Only the store moves.


def test_a_wiped_disk_falls_back_to_the_home(home, tmp_path):
    point(home, tmp_path / "gone")
    assert fast_dir() is None
    assert model_store_dir(create=False) == home / "models"
    assert visual_config_path() == home / "visual.json"


@pytest.mark.parametrize("text", ["", "[]", "{}", '{"home": 3}', '{"home": "relative"}'])
def test_a_broken_pointer_is_ignored(home, text):
    (home / FAST_DISK_FILE).write_text(text, "utf-8")
    assert model_store_dir(create=False) == home / "models"


def test_a_new_worker_setup_drops_the_outdated_copy(home, tmp_path, monkeypatch):
    point(home, tmp_path)
    for name in ("interpreter", "checkout", "link_folder", "sand3d", "dust_runtime"):
        monkeypatch.setattr(worker_setup, name, lambda *args: None)
    monkeypatch.setattr(worker_setup, "_uv", lambda: "uv")
    monkeypatch.setattr(worker_setup, "blender_addons", lambda blender: tmp_path)
    assert worker_setup.main(["--blender", str(tmp_path / "blender.exe")]) == 0
    assert (home / "visual.json").is_file() and not (home / FAST_DISK_FILE).exists()
