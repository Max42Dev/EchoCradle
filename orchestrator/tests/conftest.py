"""Runs tests of visual worker code in the Python that this code really runs in.

The visual workers have their own Python with their own packages (scipy and others), which the
orchestrator's Python does not need. A test marked ``worker_python`` is therefore handed over
to the workers' Python. It is skipped only where no visual workers are installed.
"""
from __future__ import annotations

import json
import os
import subprocess
from pathlib import Path

import pytest

TESTS = Path(__file__).resolve().parent
#: Set in the handed-over run, so that it runs the test instead of handing it on.
INSIDE = "ECHOCRADLE_TEST_IN_WORKER_PYTHON"
# The orchestrator's own packages come last: the workers' versions win.
RUN = ("import sys; sys.path.insert(0, sys.argv[1]); sys.path.append(sys.argv[2]); import pytest; "
       "sys.exit(pytest.main([sys.argv[3], '-q', '-p', 'no:cacheprovider']))")


def _installed_worker_python() -> Path | None:
    from orchestrator.visual_deployment import visual_config_path

    try:
        python = Path(json.loads(visual_config_path().read_text("utf-8"))["python"])
    except (OSError, ValueError, KeyError):
        return None
    return python if python.is_file() else None


# Looked up once, before any test points the application home somewhere else.
WORKER_PYTHON = None if os.environ.get(INSIDE) else _installed_worker_python()


def pytest_configure(config: pytest.Config) -> None:
    config.addinivalue_line("markers", "worker_python: runs in the visual workers' own Python")


@pytest.hookimpl(tryfirst=True)
def pytest_pyfunc_call(pyfuncitem: pytest.Function) -> bool | None:
    if pyfuncitem.get_closest_marker("worker_python") is None or os.environ.get(INSIDE):
        return None
    if WORKER_PYTHON is None:
        pytest.skip("The visual workers are not installed on this PC")
    packages = Path(pytest.__file__).resolve().parents[1]
    test = f"{pyfuncitem.path}::{pyfuncitem.name}"
    done = subprocess.run(
        [str(WORKER_PYTHON), "-c", RUN, str(TESTS.parent), str(packages), test],
        cwd=TESTS.parent, capture_output=True, text=True, encoding="utf-8", errors="replace",
        timeout=120, env={**os.environ, INSIDE: "1", "PYTHONDONTWRITEBYTECODE": "1"})
    if done.returncode != 0 or "1 passed" not in done.stdout:
        pytest.fail(f"In {WORKER_PYTHON}:\n{done.stdout}{done.stderr}", pytrace=False)
    return True
