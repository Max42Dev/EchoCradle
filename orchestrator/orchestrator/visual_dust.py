"""Dust object worker: llama-server with parallel slots plus one Blender build worker.

The ``object_3d`` role (subject ``object`` of an ``image_to_3d`` job) turns a picture
into a sand3d program with Dust 4B (Sandflow, CC BY-NC 4.0, 4-bit GGUF) and builds it in
Blender. ``DustWorker`` is the resident worker of that pipeline:

* ``llama-server`` runs the model with ``SLOTS`` parallel sequences, so up to ``SLOTS``
  jobs generate their programs at the same time (the scheduler runs that many jobs of
  the role at once; callers just submit jobs, the rest queue).
* One background Blender (``visual_workers/dust_build.py``, the ``resident.py`` protocol)
  builds the checked programs one after the other: a build takes 0.2-4 s, programs
  arrive seconds apart (exp. 0122). A builder that dies (cancelled build, crash) is
  restarted for the next job; the model server keeps running.

Both process trees run in kill-on-close job objects. A program is model output: it is
checked (``dust_program.check``) before it reaches Blender and runs there only inside the
checked language. Errors carry no prompt, program or path.
"""
from __future__ import annotations

import base64
import http.client
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

from .visual import ResidentWorker, Stop, VisualError, _WindowsJob, _start_resident, _stop
from .visual_workers import dust_program

#: Parallel sequences of the model server (= jobs the role runs at once).
SLOTS = 5
#: Context of one slot: the picture and header take ~2.3k tokens, programs 0.9-3k (exp. 0122).
SLOT_CONTEXT = 8192
#: Answer cap per program (what a slot leaves after the prompt).
MAX_TOKENS = 5632
#: The model card's request: a system line, a JSON header, then the picture.
SYSTEM = "You are a Sandflow 3D model."
HEADER = json.dumps({"task": "generate", "lang": "sand3d", "version": "1.x.x", "form": "parts",
                     "joints": False}, separators=(",", ":"))


class DustError(VisualError):
    """The model produced no usable program (empty, outside the language, or cut off)."""


def _free_port() -> int:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return int(probe.getsockname()[1])


class DustWorker:
    """Resident ``object_3d`` worker; ``generate`` is safe to call from ``SLOTS`` threads."""

    def __init__(self, *, server: list[str], builder: list[str], cwd: Path,
                 env: dict[str, str], scratch: Path, log_dir: Path | None = None,
                 slots: int = SLOTS) -> None:
        self.server_command = list(server)
        self.builder_command = list(builder)
        self.cwd, self.env, self.scratch, self.log_dir = cwd, env, scratch, log_dir
        self.slots = slots
        self.port = 0
        self.load_seconds: float | None = None
        self.jobs = 0
        self.builds = 0
        self._process: subprocess.Popen[bytes] | None = None
        self._job: _WindowsJob | None = None
        self._log: Any = None
        self._builder: ResidentWorker | None = None
        self._builder_lock = threading.Lock()
        self._state = threading.Lock()
        self._timeout = 600.0

    # -- lifecycle -------------------------------------------------------------

    @property
    def alive(self) -> bool:
        process = self._process
        return process is not None and process.poll() is None

    @property
    def memory(self) -> dict[str, int]:
        builder = self._builder
        return {f"builder_{key}": value for key, value in (builder.memory if builder else {}).items()}

    def start(self, *, timeout: float, should_stop: Stop = None) -> None:
        """Start the model server and the builder; blocks until both are ready."""
        began = time.monotonic()
        self._timeout = timeout
        try:
            self._start_server(timeout, should_stop)
            self._start_builder(max(1.0, timeout - (time.monotonic() - began)), should_stop)
        except BaseException:
            self.kill()
            raise
        self.load_seconds = round(time.monotonic() - began, 3)

    def _start_server(self, timeout: float, should_stop: Stop) -> None:
        _stop(should_stop)
        self.port = _free_port()
        command = [*self.server_command, "--port", str(self.port)]
        launcher = Path(__file__).with_name("visual_workers") / "launch.py"
        args = [self.env["ECHOCRADLE_VISUAL_PYTHON"], str(launcher), *command]
        flags = ({"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == "nt"
                 else {"start_new_session": True})
        with self._state:
            if self.log_dir is not None:
                self._log = (self.log_dir / "llama-server.log").open("wb")
            self._process = subprocess.Popen(
                args, cwd=self.cwd, env=self.env, stdin=subprocess.PIPE,
                stdout=self._log if self._log is not None else subprocess.DEVNULL,
                stderr=subprocess.STDOUT if self._log is not None else subprocess.DEVNULL,
                **flags)
        if os.name == "nt":
            self._job = _WindowsJob(self._process.pid)
        assert self._process.stdin is not None
        self._process.stdin.write(b"go\n")
        self._process.stdin.flush()
        self._process.stdin.close()
        deadline = time.monotonic() + timeout
        while True:
            _stop(should_stop)
            if not self.alive:
                raise VisualError("Dust model server exited during startup")
            try:
                with urllib.request.urlopen(f"http://127.0.0.1:{self.port}/health",
                                            timeout=2) as response:
                    if response.status == 200:
                        return
            except (urllib.error.URLError, OSError, http.client.HTTPException):
                pass
            if time.monotonic() >= deadline:
                raise TimeoutError("Dust model server did not become ready")
            time.sleep(0.2)

    def _start_builder(self, timeout: float, should_stop: Stop) -> None:
        """(Re)start the Blender builder (caller holds ``_builder_lock`` or is ``start``)."""
        folder = Path(tempfile.mkdtemp(prefix="builder-", dir=self.scratch))
        log = self.log_dir / f"builder-{self.builds + 1:03d}.stderr.log" if self.log_dir else None
        self._builder = _start_resident(self.builder_command, cwd=folder, env=self.env,
                                        scratch=folder, log=log, timeout=timeout,
                                        should_stop=should_stop)
        self.builds += 1

    def kill(self) -> None:
        """Terminate both trees and wait for them; idempotent."""
        builder, self._builder = self._builder, None
        try:
            if builder is not None:
                builder.kill()
        finally:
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
                        raise VisualError("Dust model server did not terminate") from exc
            finally:
                if log is not None:
                    log.close()
                shutil.rmtree(self.scratch, ignore_errors=True)

    # -- jobs --------------------------------------------------------------------

    def generate(self, image_png: bytes, output: Path, *, seed: int, tmp: Path,
                 provenance: dict[str, Any], deadline: float,
                 should_stop: Stop = None) -> dict[str, Any]:
        """Picture -> checked program -> contract GLB at ``output``; returns a report."""
        began = time.monotonic()
        program, info = self.program(image_png, deadline=deadline, should_stop=should_stop)
        try:
            dust_program.check(program)
        except dust_program.ProgramError as exc:
            raise DustError(f"Dust program rejected: {exc}") from exc
        generated = time.monotonic()
        source = tmp / "program.py"
        source.write_text(program, encoding="utf-8")
        details = tmp / "provenance.json"
        details.write_text(json.dumps(provenance), encoding="utf-8")
        argv = ["--program", str(source), "--output", str(output), "--provenance", str(details)]
        with self._builder_lock:
            if self._builder is None or not self._builder.alive:
                self._start_builder(max(1.0, deadline - time.monotonic()), should_stop)
            builder = self._builder
            assert builder is not None
            reply = builder.call(argv, seed=seed, tmp=tmp,
                                 timeout=max(0.1, deadline - time.monotonic()),
                                 should_stop=should_stop)
        self.jobs += 1
        report = reply.get("report") if isinstance(reply.get("report"), dict) else {}
        return {**report, **info, "generate_seconds": round(generated - began, 3),
                "build_seconds": round(time.monotonic() - generated, 3)}

    def program(self, image_png: bytes, *, deadline: float,
                should_stop: Stop = None) -> tuple[str, dict[str, Any]]:
        """Stream one program from a free slot; cancelling closes the request (frees it)."""
        url = "data:image/png;base64," + base64.b64encode(image_png).decode("ascii")
        payload = {
            "messages": [{"role": "system", "content": SYSTEM},
                         {"role": "user", "content": [
                             {"type": "text", "text": HEADER + "\n\n"},
                             {"type": "image_url", "image_url": {"url": url}}]}],
            # The card's settings: greedy decoding.
            "temperature": 0, "top_k": 1, "max_tokens": MAX_TOKENS, "stream": True,
            "cache_prompt": False, "timings_per_token": False,
        }
        body = json.dumps(payload).encode("utf-8")
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=30)
        stopped = threading.Event()
        finished = threading.Event()

        def watch() -> None:
            while not finished.wait(0.05):
                if (should_stop is not None and should_stop()) or time.monotonic() >= deadline:
                    stopped.set()
                    sock = connection.sock
                    if sock is not None:
                        try:
                            sock.shutdown(socket.SHUT_RDWR)
                        except OSError:
                            pass
                        if sys.platform == "win32":
                            sock._real_close()  # Wakes a recv blocked behind a makefile.
                    return

        watcher = threading.Thread(target=watch, name="dust-program-cancel", daemon=True)
        parts: list[str] = []
        final: dict[str, Any] = {}
        try:
            connection.request("POST", "/v1/chat/completions", body=body,
                               headers={"Content-Type": "application/json"})
            if connection.sock is not None:
                connection.sock.settimeout(None)  # The watcher bounds the wait.
            watcher.start()
            response = connection.getresponse()
            if response.status != 200:
                raise VisualError(f"Dust model server answered HTTP {response.status}")
            for raw in response:
                line = raw.decode("utf-8", errors="replace").strip()
                if not line.startswith("data:"):
                    continue
                data = line[5:].strip()
                if data == "[DONE]":
                    break
                try:
                    chunk = json.loads(data)
                except ValueError:
                    continue
                for choice in chunk.get("choices") or ():
                    delta = choice.get("delta") or {}
                    if isinstance(delta.get("content"), str):
                        parts.append(delta["content"])
                    if choice.get("finish_reason"):
                        final["finish_reason"] = choice["finish_reason"]
                if isinstance(chunk.get("timings"), dict):
                    final["timings"] = chunk["timings"]
        except (OSError, http.client.HTTPException) as exc:
            if stopped.is_set():
                _stop(should_stop)
                raise TimeoutError("Dust program deadline exceeded") from exc
            raise VisualError("Dust model server request failed") from exc
        finally:
            finished.set()
            if watcher.is_alive():
                watcher.join()
            connection.close()
        if stopped.is_set():
            _stop(should_stop)
            raise TimeoutError("Dust program deadline exceeded")
        program = dust_program.strip_fence("".join(parts))
        if not program.strip():
            raise DustError("Dust returned no program")
        timings = final.get("timings") or {}
        info = {"program_tokens": int(timings.get("predicted_n", 0) or 0),
                "prompt_tokens": int(timings.get("prompt_n", 0) or 0),
                "tokens_per_second": round(float(timings.get("predicted_per_second", 0) or 0), 2),
                "truncated": 1 if final.get("finish_reason") == "length" else 0}
        return program, info


def start_dust(*, server: list[str], builder: list[str], cwd: Path, env: dict[str, str],
               scratch: Path, log_dir: Path | None, timeout: float,
               should_stop: Stop) -> DustWorker:
    """Seam for tests: start a Dust worker and wait until model and builder are ready."""
    worker = DustWorker(server=server, builder=builder, cwd=cwd, env=env, scratch=scratch,
                        log_dir=log_dir)
    worker.start(timeout=timeout, should_stop=should_stop)
    return worker


