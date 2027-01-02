"""Two service processes that share jobs through the encrypted connection of a multiplayer
game, with stand-in models (no GPU)."""

import json
import os
import socket
import ssl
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
        #: What the host calls this PC.
        self.name = f"Player {self.port}"
        self.http: Any = None
        self.process = subprocess.Popen(
            [sys.executable, str(PROGRAM), "--port", str(self.port), "--store-root",
             str(home / f"store-{self.port}"), "--seconds", str(seconds)],
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            env={**os.environ, "ECHOCRADLE_HOME": str(home)})

    def wait_ready(self) -> None:
        assert json.loads(self.process.stdout.readline())["port"] == self.port
        self.http = httpx.Client(
            base_url=f"http://127.0.0.1:{self.port}", trust_env=False, timeout=20,
            headers={"Authorization": f"Bearer {read_token(self.port)}"})
        wait_for(lambda: self.http.get("/v1/health/ready").status_code == 200)

    def client(self) -> ServiceClient:
        return ServiceClient.attach(f"http://127.0.0.1:{self.port}", token=read_token(self.port))

    def submit(self, **job: Any) -> str:
        answer = self.http.post("/v1/jobs", json={"priority": "blocking", **job})
        assert answer.status_code == 202, answer.text
        return answer.json()["job_id"]

    def job(self, identifier: str) -> dict[str, Any]:
        return self.http.get(f"/v1/jobs/{identifier}").json()

    def done(self, identifier: str) -> dict[str, Any]:
        wait_for(lambda: self.job(identifier)["state"] in ("succeeded", "failed", "cancelled"))
        return self.job(identifier)

    def host(self, game_port: int = 9) -> str:
        """Open a multiplayer game here; returns the invitation."""
        answer = self.http.post("/v1/multiplayer/host", json={"port": 0, "game_port": game_port})
        assert answer.status_code == 201, answer.text
        return "127.0.0.1:{port}#{code}".format(**answer.json())

    def join(self, invitation: str) -> httpx.Response:
        return self.http.post("/v1/multiplayer/join",
                              json={"invitation": invitation, "name": self.name})

    def peers(self) -> list[dict[str, Any]]:
        return self.http.get("/v1/capabilities").json()["peers"]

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
        answer = helper.join(host.host())
        assert answer.status_code == 201, answer.text
        wait_for(lambda: bool(host.peers()))
        assert host.peers()[0]["roles"]["object_3d"] == {"slots": 5, "price": 0.0}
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


@pytest.mark.parametrize("pair", [2.0], indirect=True)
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
    assert helper.http.delete("/v1/multiplayer").json() == {"role": None}
    wait_for(lambda: host.peers() == [])
    assert host.http.get("/v1/multiplayer").json()["friends"] == []
    assert host.job(away)["state"] == "cancelled"


@pytest.mark.parametrize("pair", [2.0], indirect=True)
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


def test_nobody_enters_without_the_code(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    place, code = host.host().split("#")  # A new game: the friend of the old one is out.
    wait_for(lambda: host.peers() == [])
    for invitation, error in ((f"{place}#{'A' * len(code)}", "WRONG_CODE"),
                              (f"127.0.0.1:1#{code}", "HOST_UNREACHABLE"),
                              (place, "INVALID_INVITATION")):
        assert helper.join(invitation).json()["error"]["code"] == error
    address = ("127.0.0.1", int(place.rpartition(":")[2]))
    with socket.create_connection(address, 5) as plain:  # No encryption at all.
        plain.sendall(b"GET /v1/capabilities HTTP/1.1\r\n\r\n")
        assert b"HTTP" not in plain.recv(1000)
    context = ssl._create_unverified_context()  # Encryption without the code.
    with pytest.raises((ssl.SSLError, OSError)), socket.create_connection(address, 5) as raw:
        with context.wrap_socket(raw) as channel:
            channel.recv(1)
    assert helper.join(f"{place}#{code}").status_code == 201


def test_a_friend_opens_nothing_but_jobs_and_files(tmp_path: Path) -> None:
    """What the host could do with the friend's token, and what it learns."""
    from fastapi.testclient import TestClient

    from orchestrator.service import ServiceConfig, create_app
    from service_fakes import facade

    app = create_app(ServiceConfig(store_root=tmp_path), token="owner")
    runtime = app.state.service
    runtime._load_profile = lambda: setattr(runtime, "facade", facade()) or {
        "probe": {"gpus": ["secret"]}, "planned": {}, "actual": {}}
    with TestClient(app, base_url="http://127.0.0.1:12345") as http:
        friend = {"Authorization": f"Bearer {runtime.friend_token}"}
        for method, path in (("POST", "/v1/control/shutdown"), ("POST", "/v1/decide"),
                             ("GET", "/v1/multiplayer"), ("POST", "/v1/multiplayer/host"),
                             ("POST", "/v1/plans"), ("POST", "/v1/batches")):
            assert http.request(method, path, headers=friend, json={}).status_code == 403, path
        seen = http.get("/v1/capabilities", headers=friend).json()
        assert set(seen) == {"service_instance_id", "protocol_version", "state", "probe", "kinds"}
        assert seen["probe"] == {}
        job = {"kind": "text", "text": "hi", "priority": "blocking"}
        assert http.post("/v1/jobs", headers=friend, json=job).status_code == 403
        speech = {"kind": "tts", "text": "hi", "priority": "blocking", "local_only": True}
        assert http.post("/v1/jobs", headers=friend, json=speech).status_code == 403


def test_the_games_talk_through_the_same_port(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    with socket.create_server(("127.0.0.1", 0)) as game:
        answer = helper.join(host.host(game.getsockname()[1])).json()
        with socket.create_connection(("127.0.0.1", answer["game_port"]), 5) as player:
            game.settimeout(5)
            there, _ = game.accept()
            with there:
                player.sendall(b"hello")
                assert there.recv(100) == b"hello"
                there.sendall(b"x" * 300_000)
                received = 0
                while received < 300_000:
                    received += len(player.recv(65536))


def test_the_host_learns_when_a_friend_comes_back(pair: tuple[Service, Service]) -> None:
    host, _ = pair
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    from orchestrator.multiplayer import Guest, Host

    arrived: list[str] = []
    left: list[str] = []
    first = Host(port=port, game_port=9, arrived=lambda *a: arrived.append(a[0]),
                 left=left.append, look=dict)
    guest = Guest(f"127.0.0.1:{port}#{first.code}", name="Anna", service_port=host.port,
                  token="t" * 32)
    try:
        wait_for(lambda: arrived == ["Anna"])
        hello = next(iter(first._friends))
        writers = [task.get_coro().cr_frame.f_locals["writer"] for task in list(first._tasks)]
        for writer in writers:  # A router on the way loses all connections.
            first._loop.call_soon_threadsafe(writer.transport.abort)
        wait_for(lambda: left == ["Anna"] and arrived == ["Anna", "Anna"])
        assert next(iter(first._friends)) != hello
        assert guest.describe()["connected"] is True
    finally:
        guest.close()
        first.close()


def test_announced_work_is_planned_and_forgotten(pair: tuple[Service, Service]) -> None:
    host, _ = pair
    made = host.http.post("/v1/plans", json={"tasks": [
        {"ref": "people", "kind": "text", "priority": "blocking"},
        {"ref": "faces", "kind": "image", "priority": "blocking", "after": ["people"],
         "jobs": 3}]})
    assert made.status_code == 201, made.text
    plan = made.json()["plan_id"]
    assert made.json() == {"plan_id": plan, "open": 2}
    job = host.submit(kind="text", text="who lives here?", task=f"{plan}/people")
    assert host.done(job)["state"] == "succeeded"
    path = f"/v1/plans/{plan}"
    assert host.http.post(path, json={"done": ["people"]}).json()["open"] == 1
    assert host.http.post(path, json={"tasks": [
        {"ref": "x", "kind": "image_to_3d", "priority": "blocking"}]}).status_code == 422
    assert host.http.post(path, json={"done": ["faces"]}).json()["open"] == 0


def test_each_side_sees_the_other_ones_memory_and_models(pair: tuple[Service, Service]) -> None:
    host, helper = pair
    job = busy(host)
    seen = host.http.get("/v1/inspection").json()
    assert [(one["id"], one["state"], one["place"]) for one in seen["jobs"]] == [
        (job, "running", None)]
    friend, = seen["places"]
    assert (friend["name"], friend["kind"], friend["reachable"]) == (helper.name, "friend", True)
    assert friend["machine"]["vram"]["total_gib"] == 24.0
    there, = helper.http.get("/v1/inspection").json()["places"]
    assert (there["kind"], there["running"]) == ("host", {"agentic": 1})
    assert there["machine"] == seen["machine"]
    assert "jobs" not in there


def test_the_inspector_token_opens_nothing_else(pair: tuple[Service, Service]) -> None:
    from orchestrator.inspector import look
    from orchestrator.service_token import inspectable

    host, _ = pair
    port, view = look(host.port)
    assert port == host.port and view["state"] == "ready"
    token = next(one.token for one in inspectable() if one.port == host.port)
    with httpx.Client(base_url=f"http://127.0.0.1:{host.port}", trust_env=False,
                      headers={"Authorization": f"Bearer {token}"}) as http:
        assert http.get("/v1/inspection").status_code == 200
        assert http.get("/v1/capabilities").status_code == 401
        assert http.post("/v1/jobs", json={}).status_code == 401
