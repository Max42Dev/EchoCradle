"""The access token file of a standalone service.

A service started by the game or a client gets its token from that parent. A standalone
service (``python -m orchestrator.service --standalone``) makes its own and leaves it in a
file only the current user can read, so a client needs nothing but the port. The game
reads the same file (``OwnedOrchestrator.TokenPath``).
"""

from __future__ import annotations

import os
import subprocess
from pathlib import Path

from orchestrator.paths import app_dir


def token_path(port: int) -> Path:
    return app_dir() / f"service-{port}.token"


def write_token(port: int, token: str) -> Path:
    """Store the token; the file is closed to other users before the token is in it."""
    path = token_path(port)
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
        path.write_text(token, encoding="ascii")
    except BaseException:
        path.unlink(missing_ok=True)
        raise
    return path


def read_token(port: int) -> str:
    """The token of the standalone service on ``port``; FileNotFoundError if none runs."""
    return token_path(port).read_text(encoding="ascii")
