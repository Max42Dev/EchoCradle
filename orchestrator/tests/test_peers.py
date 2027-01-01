"""Two service processes on two ports that share jobs, with stand-in models (no GPU)."""

import json
import os
import socket
import subprocess
import sys
import threading
import time
from collections.abc import Callable, Iterator
from pathlib import Path
from typing import Any

import httpx
import pytest

from orchestrator.client import ServiceClient, ServiceClientError
from orchestrator.service_token import read_token

PROGRAM = Path(__file__).with_name("placeholder_service.py")
TOOL = {"type": "function", "function": {
    "name": "give_item", "description": "Give an item to the player.",
    "parameters": {"type": "object", "properties": {"item": {"type": "string"}},
                   "required": ["item"], "additionalProperties": False}}}


class Service:
    def __init__(self, home: Path, seconds: float) -> None:
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 0))
            self.port = probe.getsockname()[1]
        self.name = f"127.0.0.1:{self.port}"
        self.http: Any = None
        self.process = subprocess.Popen(
            [sys.executable, str(PROGRAM), "--port", str(self.port), "--store-root",
             str(home / f"store-{self.port}"), "--seconds", str(seconds)],
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            env={**os.environ, "ECHOCRADLE_HOME": str(home)})

    def wait_ready(self) -> None:
        assert json.loads(self.process.stdout.readline())["port"] == self.port
        self.http = httpx.Client(
            base_url=f"http://{self.name}", trust_env=False, timeout=20,
            headers={"Authorization": f"Bearer {read_token(self.port)}"})
        wait_for(lambda: self.http.get("/v1/health/ready").status_code == 200)

    def client(self) -> ServiceClient:
        return ServiceClient.attach(f"http://{self.name}", token=read_token(self.port))

    def submit(self, **job: Any) -> str:
        answer = self.http.post("/v1/jobs", json={"priority": "blocking", **job})
        assert answer.status_code == 202, answer.text
        return answer.json()["job_id"]

    def job(self, identifier: str) -> dict[str, Any]:
        return self.http.get(f"/v1/jobs/{identifier}").json()

    def done(self, identifier: str) -> dict[str, Any]:
        wait_for(lambda: self.job(identifier)["state"] in ("succeeded", "failed", "cancelled"))
        return self.job(identifier)

    def stop(self) -> None:
        if self.http is not None:
            self.http.close()
        self.process.kill()
        self.process.wait()
        self.process.stdout.close()


def wait_for(condition: Callable[[], bool], seconds: float = 20) -> None:
    deadline = time.monotonic() + seconds
    while not condition():
        assert time.monotonic() < deadline, "Timed out"
        time.sleep(0.05)


@pytest.fixture
def pair(tmp_path: Path, monkeypatch: pytest.MonkeyPatch,
         request: pytest.FixtureRequest) -> Iterator[tuple[Service, Service]]:
    """A host and a helper that has joined it. The parameter: seconds per job."""
    monkeypatch.setenv("ECHOCRADLE_HOME", str(tmp_path))
    services: list[Service] = []
    try:
        for _ in range(2):
            services.append(Service(tmp_path, getattr(request, "param", 0.5)))
        for service in services:
            service.wait_ready()
        host, helper = services
        answer = host.http.post("/v1/peers", json={"port": helper.port})
        assert answer.status_code == 201, answer.text
        assert answer.json()["peers"][0]["roles"]["object_3d"] == {"slots": 5, "loaded": True}
        yield host, helper
    finally:
        for service in services:
            service.stop()


def busy(host: Service) -> str:
    """Take this PC's slot for work that is not the player's."""
    job = host.submit(kind="text", text="long work", local_only=True, conversation_id="writer")
    wait_for(lambda: host.job(job)["state"] == "running")
    return job


def test_an_area_is_made_on_both_pcs(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    jobs: list[dict[str, Any]] = []
    for index in range(4):
        subject = "living" if index < 2 else "object"
        common = {"priority": "blocking", "seed": index}
        jobs.append({**common, "kind": "image", "ref": f"p{index}", "text": f"thing {index}"})
        jobs.append({**common, "kind": "image_to_3d", "ref": f"m{index}", "subject": subject,
                     "input_job": f"p{index}"})
        if subject == "living":
            jobs.append({**common, "kind": "animate_3d", "ref": f"a{index}",
                         "input_job": f"m{index}"})
    batch = host.http.post("/v1/batches", json={"jobs": jobs}).json()["batch_id"]
    wait_for(lambda: host.http.get(f"/v1/batches/{batch}").json()["state"] != "active")
    done = host.http.get(f"/v1/batches/{batch}").json()
    assert done["state"] == "succeeded", done
    made = [host.job(job["job_id"]) for job in done["jobs"]]
    assert {job["place"] for job in made} == {None, helper.name}
    for job in made:  # Every file is on the host, wherever it was made.
        artifact = host.http.get(f"/v1/artifacts/{job['result']['artifact_id']}")
        assert artifact.status_code == 200 and artifact.content


def test_tools_of_a_model_on_the_other_pc_run_in_this_game(
        pair: tuple[Service, Service]) -> None:
    host, helper = pair
    busy(host)
    asked: list[dict[str, Any]] = []

    class Game:
        def specs(self) -> list[dict[str, Any]]:
            return [TOOL]

        def invoke(self, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
            asked.append({name: arguments})
            return {"ok": True, "message": "taken"}

    heard: list[str] = []
    with host.client() as client:
        result = client.stream_chat_with_tools(
            [{"role": "user", "content": "Give me the sword."}], Game(), on_text=heard.append,
            conversation_id="npc.smith", priority="background")
    assert asked == [{"give_item": {"item": "sword"}}]  # Once, and here.
    assert result.text == f"{helper.port} heard 1 messages. The game said taken."
    assert "".join(heard).strip() == result.text
    call, = result.calls
    assert (call.model_call_id, call.outcome, call.result_delivered) == ("call-1", "completed", True)


def test_answers_with_a_schema_and_pictures(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    picture = host.submit(kind="image", text="a well", seed=1)
    host.done(picture)
    busy(host)
    schema = {"type": "object", "properties": {"port": {"type": "integer"}},
              "required": ["port"]}
    job = host.done(host.submit(kind="text", json_schema=schema, messages=[
        {"role": "user", "content": [{"type": "text", "text": "What is this?"},
                                     {"type": "image", "job": picture}]}]))
    assert job["state"] == "succeeded", job
    assert job["place"] == helper.name
    assert json.loads(job["result"]["text"]) == {"port": helper.port}


def test_a_conversation_stays_on_its_pc(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    blocker = busy(host)
    talk = dict(kind="text", text="hello", conversation_id="npc.smith")
    assert host.done(host.submit(**talk))["place"] == helper.name
    host.done(blocker)
    assert host.done(host.submit(**talk))["place"] == helper.name
    assert host.done(host.submit(**{**talk, "conversation_id": "npc.miller"}))["place"] is None


@pytest.mark.parametrize("pair", [2.0], indirect=True)
def test_work_of_a_pc_that_leaves_is_done_here(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    jobs = [host.submit(kind="image", text=f"thing {i}", seed=i) for i in range(2)]
    wait_for(lambda: any(host.job(job)["place"] == helper.name for job in jobs))
    helper.process.kill()
    done = [host.done(job) for job in jobs]
    assert [(job["state"], job["place"]) for job in done] == [("succeeded", None)] * 2


@pytest.mark.parametrize("pair", [2.0], indirect=True)
def test_disconnecting_and_cancelling(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    jobs = [host.submit(kind="image", text=f"thing {i}", seed=i) for i in range(2)]
    wait_for(lambda: any(host.job(job)["place"] == helper.name for job in jobs))
    away = next(job for job in jobs if host.job(job)["place"] == helper.name)
    host.http.post(f"/v1/jobs/{away}/cancel")
    wait_for(lambda: host.job(away)["host_pending"] is False, 2)  # It was stopped there too.
    answer = host.http.delete(f"/v1/peers/{helper.name}")
    assert answer.json() == {"peers": []}
    assert host.http.delete(f"/v1/peers/{helper.name}").status_code == 404
    assert host.job(away)["state"] == "cancelled"


def test_a_tool_never_runs_twice(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    busy(host)
    asked: list[str] = []

    class Game:
        def specs(self) -> list[dict[str, Any]]:
            return [TOOL]

        def invoke(self, name: str, arguments: dict[str, Any]) -> dict[str, Any]:
            asked.append(name)
            helper.process.kill()  # The world has changed already; the answer is lost.
            return {"ok": True, "message": "taken"}

    with host.client() as client, pytest.raises(ServiceClientError):
        client.stream_chat_with_tools([{"role": "user", "content": "Give me the sword."}], Game(),
                                      conversation_id="npc.smith", priority="background")
    assert asked == ["give_item"]


def test_refused_connections(pair: tuple[Service, Service]) -> None:
    host, helper = pair

    def join(**body: Any) -> tuple[int, str]:
        answer = host.http.post("/v1/peers", json=body)
        return answer.status_code, answer.json()["error"]["code"]

    assert join(port=host.port) == (422, "INVALID_SPEC")  # Itself.
    assert join(port=helper.port, token="wrong") == (503, "PEER_UNAVAILABLE")
    assert join(port=1) == (503, "PEER_UNAVAILABLE")
    assert len(host.http.get("/v1/capabilities").json()["peers"]) == 1


def test_jobs_do_not_travel_on(pair: tuple[Service, Service]) -> None:
    """Both PCs help each other: a job from the other one stays."""
    host, helper = pair
    assert helper.http.post("/v1/peers", json={"port": host.port}).status_code == 201
    threads = [threading.Thread(target=lambda s=s: [s.done(s.submit(
        kind="image", text="thing", seed=i)) for i in range(2)]) for s in (host, helper) * 2]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join(30)
        assert not thread.is_alive()
