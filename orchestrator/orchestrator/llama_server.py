"""One llama.cpp ``llama-server`` process on a free local port.

It runs in a kill-on-close job object, so it also ends when this service is killed.
"""
from __future__ import annotations

import http.client
import os
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
from collections.abc import Callable
from pathlib import Path
from typing import Any

from .hosts.base import HostError
from .visual import WORKERS, _WindowsJob


def _free_port() -> int:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return int(probe.getsockname()[1])


class LlamaServer:
    """``command`` is the server without host and port. Errors carry no path or prompt."""

    def __init__(self, command: list[str], *, cwd: Path, env: dict[str, str],
                 log: Path | None = None) -> None:
        self.command = list(command)
        self.cwd, self.env, self.log = cwd, env, log
        self.port = 0
        self._process: subprocess.Popen[bytes] | None = None
        self._job: _WindowsJob | None = None
        self._log: Any = None
        self._state = threading.Lock()

    @property
    def alive(self) -> bool:
        process = self._process
        return process is not None and process.poll() is None

    @property
    def pids(self) -> tuple[int, ...]:
        process = self._process
        return (process.pid,) if process is not None else ()

    def start(self, *, timeout: float,
              should_stop: Callable[[], bool] | None = None) -> None:
        """Start the server and wait until its model is loaded; ends it on any failure."""
        try:
            self._start(time.monotonic() + timeout, should_stop)
        except BaseException:
            self.close()
            raise

    def _start(self, deadline: float, should_stop: Callable[[], bool] | None) -> None:
        self.port = _free_port()
        # The launcher waits for "go", so the job object holds the server from its start.
        args = [sys.executable, str(WORKERS / "launch.py"), *self.command,
                "--host", "127.0.0.1", "--port", str(self.port)]
        flags = ({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == "nt"
                 else {"start_new_session": True})
        with self._state:
            if self.log is not None:
                self._log = self.log.open("wb")
            output = self._log if self._log is not None else subprocess.DEVNULL
            self._process = subprocess.Popen(args, cwd=self.cwd, env=self.env,
                                             stdin=subprocess.PIPE, stdout=output,
                                             stderr=subprocess.STDOUT, **flags)
        if os.name == "nt":
            self._job = _WindowsJob(self._process.pid)
        assert self._process.stdin is not None
        self._process.stdin.write(b"go\n")
        self._process.stdin.close()
        while True:
            if should_stop is not None and should_stop():
                raise HostError("The start of the model server was stopped")
            if not self.alive:
                raise HostError("The model server ended while it started")
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{self.port}/health",
                                            timeout=2) as response:
                    if response.status == 200:
                        return
            except (urllib.error.URLError, OSError, http.client.HTTPException):
                pass
            if time.monotonic() >= deadline:
                raise TimeoutError("The model server did not become ready")
            time.sleep(0.1)

    def close(self) -> None:
        """End the process tree and wait for it; idempotent."""
        with self._state:
            process, job, log = self._process, self._job, self._log
            self._process = self._job = self._log = None
        try:
            if job is not None:
                job.close()
            elif process is not None and process.poll() is None:
                process.kill()
            if process is not None:
                try:
                    process.wait(timeout=10)
                except subprocess.TimeoutExpired as exc:
                    raise HostError("The model server did not end") from exc
        finally:
            if log is not None:
                log.close()
