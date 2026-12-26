"""A standalone service (``--standalone``) as a real process, with fake hosts (no models)."""

import json
import os
import signal
import subprocess
import sys
import time
from collections.abc import Callable, Iterator
from pathlib import Path

import httpx
import pytest

from orchestrator.client import ServiceClient
from orchestrator.service_token import read_token, token_path, write_token

#: Runs the real CLI. Text jobs answer "quick" at once and otherwise run until cancelled; a
#: child process stands in for the model server. Jobs count as abandoned after 1.5 s.
PROGRAM = """
import subprocess, sys, time
from pathlib import Path
from orchestrator import service
from service_fakes import facade

def load(self):
    child = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(120)"])
    Path(sys.argv[1]).write_text(str(child.pid))
    self.facade = facade(stop=child.kill)
    return {"probe": {"gpus": []}, "planned": {}, "actual": {}}

def infer(self, job, ticket):
    ticket.on_loaded()
    while job.spec.text != "quick" and not job.should_stop():
        time.sleep(0.02)
    ticket.release()
    return {"text": "ok", "calls": []}

service.ABANDONED_SECONDS = 1.5
service._Runtime._load_profile = load
service._Runtime.infer = infer
sys.exit(service.main(["--standalone"]))
"""


class Standalone:
    def __init__(self, home: Path) -> None:
        self.pid_file = home / "model-server.pid"
        tests = Path(__file__).resolve().parent
        self.process = subprocess.Popen(
            [sys.executable, "-c", PROGRAM, str(self.pid_file)], stdout=subprocess.PIPE,
            env={**os.environ, "PYTHONPATH": os.pathsep.join([str(tests.parent), str(tests)])},
            creationflags=getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0))
        self.port = json.loads(self.process.stdout.readline())["port"]
        self.url = f"http://127.0.0.1:{self.port}"

    def http(self) -> httpx.Client:
        return httpx.Client(base_url=self.url, trust_env=False, timeout=5,
                            headers={"Authorization": f"Bearer {read_token(self.port)}"})


def wait_for(condition: Callable[[], bool], seconds: float = 20) -> None:
    deadline = time.monotonic() + seconds
    while not condition():
        assert time.monotonic() < deadline, "Timed out"
        time.sleep(0.05)


@pytest.fixture
def service(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Iterator[Standalone]:
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    monkeypatch.delenv("ECHOCRADLE_SERVICE_TOKEN", raising=False)
    running = Standalone(tmp_path)
    try:
        with running.http() as http:
            wait_for(lambda: http.get("/v1/health/ready").status_code == 200)
        yield running
    finally:
        running.process.kill()
        running.process.wait()
        running.process.stdout.close()


def text_job(text: str) -> dict:
    return {"kind": "text", "priority": "interactive", "text": text, "deadline_ms": 60000}


def test_clients_come_and_go(service: Standalone) -> None:
    for _ in range(2):  # Each start of the game: a fresh client of the same service.
        with ServiceClient.attach(service.url, token=read_token(service.port)) as client:
            assert client.capabilities()["state"] == "ready"
    with service.http() as http:
        assert http.post("/v1/control/shutdown").status_code == 403
        assert http.get("/v1/health/ready").status_code == 200
    assert service.process.poll() is None


def test_jobs_of_a_killed_client_are_cancelled(service: Standalone) -> None:
    with service.http() as http:
        assert http.post("/v1/sessions", json={"tools": []}).status_code == 201
        gone = http.post("/v1/jobs", json=text_job("the killed game's")).json()["job_id"]
        batch = http.post("/v1/batches", json={"jobs": [
            {**text_job("watched"), "ref": "a"},
            {**text_job("waiting"), "ref": "b", "depends_on": ["a"]}]}).json()
        for _ in range(30):  # 3 s: twice the limit. The batch's client keeps asking.
            time.sleep(0.1)
            state = http.get(f"/v1/batches/{batch['batch_id']}").json()["state"]
        assert state == "active"
        assert http.get(f"/v1/jobs/{gone}").json()["state"] == "cancelled"
        http.post(f"/v1/batches/{batch['batch_id']}/cancel")

        # The next game's work runs.
        job = http.post("/v1/jobs", json=text_job("quick")).json()["job_id"]
        wait_for(lambda: http.get(f"/v1/jobs/{job}").json()["state"] == "succeeded")


def test_stop_removes_the_token_file(service: Standalone) -> None:
    assert token_path(service.port).exists()
    service.process.send_signal(
        signal.CTRL_BREAK_EVENT if os.name == "nt" else signal.SIGINT)
    assert service.process.wait(timeout=20) == 0
    assert not token_path(service.port).exists()


@pytest.mark.skipif(os.name != "nt", reason="Windows job objects")
def test_killed_service_leaves_no_model_server(service: Standalone) -> None:
    pid = service.pid_file.read_text()

    def alive() -> bool:
        listing = subprocess.run(["tasklist", "/FI", f"PID eq {pid}", "/NH"],
                                 capture_output=True, text=True, check=True).stdout
        return pid in listing

    assert alive()
    service.process.kill()
    wait_for(lambda: not alive())


def test_token_file_is_private_and_replaced(tmp_path: Path,
                                            monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    write_token(5010, "old")
    path = write_token(5010, "new")
    assert read_token(5010) == "new"
    if os.name == "nt":
        listing = subprocess.run(["icacls", str(path)], capture_output=True, text=True,
                                 check=True).stdout
        assert listing.count(":(") == 1 and f"{os.environ['USERNAME']}:(F)" in listing
    else:
        assert path.stat().st_mode & 0o077 == 0
