"""The access token files of a service.

A service started by the game or a client gets its token from that parent. A standalone
service (``python -m orchestrator.service --standalone``) makes its own and leaves it in a
file only the current user can read, so a client needs nothing but the port. The game
reads the same file (``OwnedOrchestrator.TokenPath``).

Every service, also one the game started, leaves a second file for the inspector
(``inspector.py``). Its token opens nothing but ``GET /v1/inspection``, so no client can
take over a service that belongs to a game.
"""

from __future__ import annotations

import json
import os
import subprocess
from dataclasses import dataclass
from pathlib import Path

from orchestrator.paths import app_dir
from orchestrator.usage import is_running


def token_path(port: int) -> Path:
    return app_dir() / f"service-{port}.token"


def write_token(port: int, token: str) -> Path:
    return _write_private(token_path(port), token)


def _write_private(path: Path, text: str) -> Path:
    """The file is closed to other users before the text is in it."""
    path.unlink(missing_ok=True)  # Left by a service that was killed.
    os.close(os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600))
    try:
        if os.name == "nt":
            user = f"{os.environ['USERDOMAIN']}\\{os.environ['USERNAME']}"
            done = subprocess.run(
                ["icacls", str(path), "/inheritance:r", "/grant:r", f"{user}:F"],
                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=False)
            if done.returncode:
                raise OSError("Cannot restrict the token file to the current user")
        path.write_text(text, encoding="ascii")
    except BaseException:
        path.unlink(missing_ok=True)
        raise
    return path


def read_token(port: int) -> str:
    """The token of the standalone service on ``port``; FileNotFoundError if none runs."""
    return token_path(port).read_text(encoding="ascii")


@dataclass(frozen=True)
class Inspectable:
    """A running service and the token that lets the inspector look at it."""

    port: int
    token: str


def write_inspect_token(port: int, token: str) -> Path:
    for path, pid, _ in _inspect_files():
        if not is_running(pid):  # Left by a service that was killed.
            path.unlink(missing_ok=True)
    return _write_private(app_dir() / f"inspect-{port}.json", json.dumps(
        {"port": port, "pid": os.getpid(), "token": token}))


def inspectable() -> list[Inspectable]:
    """The services that run on this PC, the newest first."""
    return [found for _, pid, found in _inspect_files() if is_running(pid)]


def _inspect_files() -> list[tuple[Path, int, Inspectable]]:
    found = []
    for path in app_dir(create=False).glob("inspect-*.json"):
        try:
            data = json.loads(path.read_text(encoding="ascii"))
            found.append((path.stat().st_mtime, path, int(data["pid"]),
                          Inspectable(int(data["port"]), str(data["token"]))))
        except (OSError, ValueError, KeyError, TypeError):
            continue  # Being written or removed at this moment.
    return [entry[1:] for entry in sorted(found, key=lambda entry: entry[0], reverse=True)]
