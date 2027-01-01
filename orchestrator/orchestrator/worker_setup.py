"""Build the visual worker interpreter, its pinned sources and the deployment JSON.

    python -m orchestrator.worker_setup [--root DIR] [--models DIR] [--blender EXE]
                                        [--output JSON] [--lock]

Everything comes from downloads; nothing is compiled. The recipe lives next to the
workers in ``visual_workers/environment``:

* ``requirements.in``: what the workers import; ``requirements.lock`` pins the
  resolution (``--lock`` regenerates it). Installed with ``uv pip sync`` from PyPI
  plus the PyTorch CUDA 12.8 index into ``<root>/env`` (Python 3.11).
* ``deployment.json``: the deployment with ``{workers}``, ``{models}``,
  ``{blender}`` and ``{blender_addons}`` placeholders, rendered to ``--output``
  (default ``<app home>/visual.json``, which the orchestrator reads).

Git sources are fetched into ``<root>/src`` at ``<key>_upstream_revision``. Where
``visual_workers/environment/patches/<name>.patch`` exists (research code that needs
Linux-only builds: FlashAttention, DISO), it is committed on top with a fixed
identity and date, so the result is the pinned ``<key>_revision``; otherwise the
upstream commit is the revision. sand3d (Dust's Blender library) is installed into
``<root>/sand3d-lib``; the llama.cpp build that runs Dust comes from ``runtimes.json`` into
``--models``. Model weights are not handled here: they stay in ``--models``.
Rerunning is cheap: finished steps are kept, the lock is re-synced exactly.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import threading
from pathlib import Path
from typing import Any

from .deployment import RuntimeAssets
from .errors import OrchestratorError
from .paths import FAST_DISK_FILE, app_dir
from .runtimes import RuntimeCatalog
from .store import ModelStore

ENVIRONMENT = Path(__file__).with_name("visual_workers") / "environment"
PATCHES = ENVIRONMENT / "patches"
#: Fixed author and date make a patch commit's hash reproducible.
PATCH_COMMIT = {"GIT_AUTHOR_NAME": "EchoCradle setup",
                "GIT_AUTHOR_EMAIL": "setup@echocradle.invalid",
                "GIT_AUTHOR_DATE": "2026-12-21T00:00:00+00:00",
                "GIT_COMMITTER_NAME": "EchoCradle setup",
                "GIT_COMMITTER_EMAIL": "setup@echocradle.invalid",
                "GIT_COMMITTER_DATE": "2026-12-21T00:00:00+00:00"}
PYTHON_VERSION = "3.11"
INDEXES = ("--index-url", "https://pypi.org/simple",
           "--extra-index-url", "https://download.pytorch.org/whl/cu128",
           "--index-strategy", "unsafe-best-match")
#: Deployment key prefix -> official repository of the pinned checkout.
SOURCES = {
    "tripo": "https://github.com/VAST-AI-Research/TripoSR",
    "rig": "https://github.com/VAST-AI-Research/SkinTokens",
    "motion": "https://github.com/EricGuo5513/momask-codes",
    "triposg": "https://github.com/VAST-AI-Research/TripoSG",
}
SAND3D = "https://github.com/Sandflow-ai/sand3d"
#: SkinTokens reads these weight folders relative to its checkout.
RIG_LINKS = ("experiments", "models")
RIG_WEIGHTS = "skintokens-character"
_PLACEHOLDER = re.compile(r"\{(workers|models|blender|blender_addons)\}")


class SetupError(RuntimeError):
    """A setup step failed; the message names the step."""


def render_deployment(template: dict[str, Any], values: dict[str, str]) -> dict[str, Any]:
    """Replace placeholders in string values; any unknown placeholder is an error."""
    rendered: dict[str, Any] = {}
    for key, value in template.items():
        if isinstance(value, str):
            for name in re.findall(r"\{([a-z_]+)\}", value):
                if name not in values:
                    raise SetupError(f"Unknown placeholder {{{name}}} in {key}")
            value = _PLACEHOLDER.sub(lambda match: values[match.group(1)].replace("\\", "/"),
                                     value)
        rendered[key] = value
    return rendered


def find_blender() -> Path:
    """The newest ``Blender Foundation/Blender X.Y/blender.exe`` under Program Files."""
    root = Path(os.environ.get("ProgramFiles", r"C:\Program Files")) / "Blender Foundation"
    found = [(tuple(int(part) for part in match.groups()), path)
             for path in root.glob("Blender */blender.exe")
             if (match := re.fullmatch(r"Blender (\d+)\.(\d+)", path.parent.name))]
    if not found:
        raise SetupError("Blender not found; pass --blender")
    return max(found)[1]


def blender_addons(blender: Path) -> Path:
    """``<version>/scripts/addons_core`` next to the Blender executable."""
    folders = [path for path in blender.parent.glob("*/scripts/addons_core")
               if re.fullmatch(r"\d+\.\d+", path.parent.parent.name)]
    if len(folders) != 1:
        raise SetupError(f"Expected one <version>/scripts/addons_core next to {blender}")
    return folders[0]


def _run(step: str, command: list[str], **options: Any) -> None:
    print(f"[setup] {step}", flush=True)
    result = subprocess.run(command, **options)
    if result.returncode:
        raise SetupError(f"{step} failed (exit {result.returncode})")


def _uv() -> str:
    uv = shutil.which("uv")
    if uv is None:
        raise SetupError("uv is required (https://docs.astral.sh/uv/)")
    return uv


def lock(uv: str) -> None:
    """Resolve requirements.in into requirements.lock for Windows, Python 3.11."""
    _run("resolve requirements.lock", [
        uv, "pip", "compile", str(ENVIRONMENT / "requirements.in"),
        "-o", str(ENVIRONMENT / "requirements.lock"), "--python-version", PYTHON_VERSION,
        "--python-platform", "x86_64-pc-windows-msvc", "--no-header", *INDEXES])


def interpreter(uv: str, root: Path) -> Path:
    """Create ``<root>/env`` if needed and sync it exactly to the lock."""
    python = root / "env" / "Scripts" / "python.exe"
    if not python.is_file():
        _run("create Python environment",
             [uv, "venv", "--python", PYTHON_VERSION, str(root / "env")])
    _run("install packages", [uv, "pip", "sync", "--python", str(python),
                              str(ENVIRONMENT / "requirements.lock"), *INDEXES])
    _run("check PyTorch sees the GPU", [str(python), "-c",
         "import torch; assert torch.cuda.is_available(), 'no CUDA device'"])
    return python


def checkout(path: Path, repository: str, upstream: str, revision: str,
             patch: Path | None) -> None:
    """Shallow-fetch ``upstream`` into ``path``, commit ``patch`` on top, require
    HEAD == ``revision`` (a plain git checkout, detached, line endings untouched)."""
    git = ["git", "-C", str(path)]
    if not (path / ".git").exists():
        path.mkdir(parents=True, exist_ok=True)
        _run(f"init {path.name}", [*git, "init", "-q"])
        _run(f"add {path.name} remote", [*git, "remote", "add", "origin", repository])
    _run(f"configure {path.name}", [*git, "config", "core.autocrlf", "false"])
    head = subprocess.run([*git, "rev-parse", "HEAD"], capture_output=True, text=True)
    if head.stdout.strip() != revision:
        _run(f"fetch {path.name}", [*git, "fetch", "-q", "--depth", "1", "origin", upstream])
        _run(f"check out {path.name}", [*git, "checkout", "-q", "-f", "--detach", upstream])
        if patch is not None:
            _run(f"apply {patch.name}", [*git, "apply", "--index", str(patch)])
            _run(f"commit {patch.name}", [*git, "commit", "-q", "--no-verify", "-m",
                                          f"EchoCradle: {patch.name}"],
                 env={**os.environ, **PATCH_COMMIT})
    _run(f"submodules of {path.name}",
         [*git, "submodule", "update", "-q", "--init", "--recursive", "--depth", "1"])
    head = subprocess.run([*git, "rev-parse", "HEAD"], capture_output=True, text=True)
    if head.stdout.strip() != revision:
        raise SetupError(f"{path.name} is {head.stdout.strip()}, pinned {revision}")


def link_folder(link: Path, target: Path) -> None:
    """Directory junction (Windows) or symlink from ``link`` to ``target``."""
    if link.exists():
        return
    if not target.is_dir():
        raise SetupError(f"Missing model folder {target}")
    if sys.platform == "win32":
        import _winapi
        _winapi.CreateJunction(str(target), str(link))
    else:
        link.symlink_to(target, target_is_directory=True)


def sand3d(uv: str, root: Path, revision: str) -> Path:
    """sand3d at ``revision`` into ``<root>/sand3d-lib`` (Blender supplies bpy)."""
    target = root / "sand3d-lib"
    marker = target / ".revision"
    if marker.is_file() and marker.read_text(encoding="utf-8").strip() == revision:
        return target
    if target.exists():
        shutil.rmtree(target)
    _run("install sand3d", [uv, "pip", "install", "--target", str(target), "--no-deps",
                            "--python-version", "3.13", f"sand3d @ git+{SAND3D}@{revision}"])
    marker.write_text(revision, encoding="utf-8")
    return target


def dust_runtime(models: Path) -> Path:
    """The pinned llama.cpp build that runs the Dust model."""
    runtimes = RuntimeCatalog.default()
    with ModelStore(models) as store:
        assets = RuntimeAssets(store, runtimes)
        identity = assets.identity(runtimes.get("llama.cpp"))
        if not assets.ready(identity):
            print("[setup] download llama.cpp", flush=True)
            assets.ensure(identity, threading.Event(), lambda progress: None)
        return assets.path(runtimes.get("llama.cpp"))


def main(argv: list[str] | None = None) -> int:
    home = app_dir(create=False)
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--root", type=Path, default=home / "visual-workers")
    parser.add_argument("--models", type=Path, default=home / "models")
    parser.add_argument("--blender", type=Path)
    parser.add_argument("--output", type=Path, default=home / "visual.json")
    parser.add_argument("--lock", action="store_true", help="re-resolve requirements.lock")
    args = parser.parse_args(argv)
    try:
        uv = _uv()
        root, models = args.root.resolve(), args.models.resolve()
        blender = (args.blender or find_blender()).resolve()
        template = json.loads((ENVIRONMENT / "deployment.json").read_text(encoding="utf-8"))
        if args.lock:
            lock(uv)
        interpreter(uv, root)
        for key, repository in SOURCES.items():
            name = Path(template[f"{key}_checkout"]).name
            patch = PATCHES / f"{name}.patch"
            checkout(root / "src" / name, repository, template[f"{key}_upstream_revision"],
                     template[f"{key}_revision"], patch if patch.is_file() else None)
        rig = root / "src" / Path(template["rig_checkout"]).name
        for name in RIG_LINKS:
            link_folder(rig / name, models / RIG_WEIGHTS / name)
        sand3d(uv, root, template["sand3d_revision"])
        dust_runtime(models)
        deployment = render_deployment(template, {
            "workers": str(root), "models": str(models), "blender": str(blender),
            "blender_addons": str(blender_addons(blender))})
        args.output.parent.mkdir(parents=True, exist_ok=True)
        staged = args.output.with_suffix(".tmp")
        staged.write_text(json.dumps(deployment, indent=4) + "\n", encoding="utf-8")
        staged.replace(args.output)
        print(f"[setup] wrote {args.output}", flush=True)
        if (home / FAST_DISK_FILE).exists():
            (home / FAST_DISK_FILE).unlink()  # That copy no longer matches this setup.
            print("[setup] copy the models and visual.json to the fast disk again to use it", flush=True)
    except (SetupError, OrchestratorError, OSError, KeyError, json.JSONDecodeError) as exc:
        print(f"[setup] failed: {exc}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
