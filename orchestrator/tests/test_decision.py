"""System 1: quick typed decisions, from the request to the checked answer."""
from __future__ import annotations

import asyncio
import json
import threading
from contextlib import contextmanager
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from types import SimpleNamespace

import httpx
import pytest

from orchestrator import prompts, timeline
from orchestrator import service as service_module
from orchestrator.admission import AdmissionError, RuntimeAdmission
from orchestrator.catalog import Catalog
from orchestrator.client import ServiceClientError
from orchestrator.config import ALWAYS_LOADED
from orchestrator.hosts.base import HostError
from orchestrator.hosts.decision import DecisionHost, DecisionInputError
from orchestrator.orchestrator import ModelOrchestrator
from orchestrator.pipelines import PipelineCatalog
from orchestrator.resolution import resolve_configuration
from orchestrator.service import ServiceConfig
from orchestrator.service_protocol import DecisionSpec, ServiceError
from orchestrator.store import InstalledModel
from service_fakes import facade
from test_client_contract import bare_client
from test_placement import game_config, hybrid, l4
from test_preload import build, preload
from test_resolution import pipeline
from test_service_contract import dispose, runtime

QUESTIONS = {
    "act": {"type": "choice", "question": "What does the guard do?",
            "options": {"flee": "run away", "fight": None}},
    "rude": {"type": "yes_no", "question": "Is the player rude?"},
    "mood": {"type": "score", "question": "How angry is he?", "levels": ["calm", "cross", "wild"]},
}
REPLY = {"answers": {
    "act": {"type": "choice", "choice": "fight", "probabilities": {"flee": 0.25, "fight": 0.75}},
    "rude": {"type": "noul", "noul": 0.1},
    "mood": {"type": "score", "probabilities": {"0": 0.1, "1": 0.2, "2": 0.7}}}}
ANSWERS = {
    "act": {"type": "choice", "answer": "fight", "probability": 0.75,
            "probabilities": {"flee": 0.25, "fight": 0.75}},
    "rude": {"type": "yes_no", "answer": False, "probability": 0.9,
             "probabilities": {"yes": 0.1, "no": 0.9}},
    "mood": {"type": "score", "answer": 2, "probability": 0.7,
             "probabilities": [0.1, 0.2, 0.7], "average": 1.6}}


# -- the request ------------------------------------------------------------


def test_texts_are_composed_before_the_model_sees_them() -> None:
    spec = DecisionSpec.parse({"situation": "Cafe\u0301", "questions": QUESTIONS})
    assert spec.situation == "Caf\u00e9"
    assert spec.questions == QUESTIONS


@pytest.mark.parametrize("change", [
    {"situation": " "}, {"situation": "x" * 4001}, {"questions": {}}, {"extra": 1},
    {"questions": {str(i): QUESTIONS["rude"] for i in range(9)}},
    {"questions": {"bad id": QUESTIONS["rude"]}},
    {"questions": {"q": "text"}},
    {"questions": {"q": {"type": "noul", "question": "?"}}},
    {"questions": {"q": {"type": ["choice"], "question": "?"}}},
    {"questions": {"q": {**QUESTIONS["rude"], "options": {"a": None, "b": None}}}},
    {"questions": {"q": {**QUESTIONS["act"], "options": {"only": None}}}},
    {"questions": {"q": {**QUESTIONS["act"], "options": ["a", "b"]}}},
    {"questions": {"q": {**QUESTIONS["act"], "options": {"\u00e9": None, "e\u0301": None}}}},
    {"questions": {"q": {**QUESTIONS["mood"], "levels": ["one"]}}},
    {"questions": {"q": {**QUESTIONS["mood"], "levels": ["one", 2]}}},
])
def test_bad_requests_are_refused(change: dict) -> None:
    with pytest.raises(ServiceError) as caught:
        DecisionSpec.parse({"situation": "A guard.", "questions": QUESTIONS, **change})
    assert caught.value.status < 500


# -- the host ---------------------------------------------------------------


@contextmanager
def model_server(status: int, reply: object, seen: list | None = None):
    """A stand-in for llama-server's ``/v1/systemone``."""
    class Handler(BaseHTTPRequestHandler):
        def do_POST(self) -> None:
            data = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            if seen is not None:
                seen.append((self.path, data))
            body = json.dumps(reply).encode()
            self.send_response(status)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *args: object) -> None:
            pass

    server = HTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever)
    thread.start()
    host = DecisionHost()
    host._server = SimpleNamespace(port=server.server_port, alive=True, close=lambda: None)
    try:
        yield host
    finally:
        server.shutdown()
        thread.join()
        server.server_close()


def test_questions_are_translated_and_answers_checked() -> None:
    seen: list = []
    with model_server(200, REPLY, seen) as host:
        assert host.decide("A guard.", QUESTIONS, seconds=5) == ANSWERS
    path, data = seen[0]
    assert path == "/v1/systemone"
    assert data == {"state": "A guard.", "questions": {
        "act": {"type": "choice", "instructions": "What does the guard do?",
                "criteria": {"flee": "run away", "fight": None}},
        "rude": {"type": "noul", "instructions": "Is the player rude?"},
        "mood": {"type": "score", "instructions": "How angry is he?",
                 "criteria": ["calm", "cross", "wild"]}}}


@pytest.mark.parametrize("name,answer", [
    ("act", None), ("act", {"type": "noul", "noul": 1}),
    ("act", {"type": "choice", "probabilities": {"flee": 1.0}}),
    ("act", {"type": "choice", "probabilities": {"flee": 0.5, "fly": 0.5}}),
    ("act", {"type": "choice", "probabilities": {"flee": 0.5, "fight": 0.9}}),
    ("act", {"type": "choice", "probabilities": {"flee": -0.5, "fight": 1.5}}),
    ("rude", {"type": "noul", "noul": True}), ("rude", {"type": "noul", "noul": float("nan")}),
    ("rude", {"type": "noul"}), ("mood", {"type": "score", "probabilities": {"0": 1.0}}),
])
def test_unusable_answers_are_errors(name: str, answer: object) -> None:
    with model_server(200, {"answers": {name: answer}}) as host:
        with pytest.raises(HostError):
            host.decide("A guard.", {name: QUESTIONS[name]}, seconds=5)


def test_a_call_that_waited_too_long_is_not_sent() -> None:
    with pytest.raises(TimeoutError):
        DecisionHost().decide("A guard.", QUESTIONS, seconds=0)


def test_server_errors_are_told_apart() -> None:
    too_long = {"error": {"code": 400, "type": "exceed_context_size_error"}}
    with model_server(400, too_long) as host, pytest.raises(DecisionInputError):
        host.decide("A guard.", QUESTIONS, seconds=5)
    with model_server(500, {}) as host, pytest.raises(HostError, match="HTTP 500"):
        host.decide("A guard.", QUESTIONS, seconds=5)
    with model_server(200, {"answers": {}}) as host, pytest.raises(HostError, match="every"):
        host.decide("A guard.", QUESTIONS, seconds=5)


class FakeServer:
    def __init__(self) -> None:
        self.port, self.alive, self.closed = 1, False, 0

    def start(self, *, timeout: float, should_stop: object = None) -> None:
        self.alive = True

    def close(self) -> None:
        self.alive = False
        self.closed += 1


@pytest.mark.parametrize("right", [True, False])
def test_a_load_asks_the_known_questions_first(tmp_path: Path, monkeypatch, right: bool) -> None:
    model = InstalledModel(Catalog.default().get("h2o-lightning-4b-q4km"), tmp_path)
    check = prompts.load("decision_check")
    # The shipped check is itself a valid request.
    assert DecisionSpec.parse({key: check[key] for key in ("situation", "questions")})
    answers = {name: {"answer": value} for name, value in check["answers"].items()}
    if not right:
        answers["score"] = {"answer": 0}
    host, server = DecisionHost(), FakeServer()
    monkeypatch.setattr(host, "_new_server", lambda model: server)
    monkeypatch.setattr(host, "decide", lambda *args, **kwargs: answers)
    if not right:
        with pytest.raises(HostError, match="wrong answers"):
            host.load(model)
        assert server.closed and host.loaded_model_id is None
        return
    host.load(model)
    assert host.loaded_model_id == "h2o-lightning-4b-q4km"
    server.alive = False  # The process died.
    assert host.loaded_model_id is None


def test_the_server_command_keeps_the_model_on_one_gpu(tmp_path: Path) -> None:
    descriptor = Catalog.default().get("h2o-lightning-4b-q4km")
    (tmp_path / "llama-server.exe").touch()
    (tmp_path / descriptor.downloads[0].path).touch()
    host = DecisionHost(binary_dir=tmp_path, main_gpu=1)
    command = host._new_server(InstalledModel(descriptor, tmp_path)).command
    assert command[command.index("--main-gpu") + 1] == "1"
    assert command[command.index("-c") + 1] == "2048"
    with pytest.raises(HostError, match="not installed"):
        DecisionHost()._new_server(InstalledModel(descriptor, tmp_path))


# -- its place in memory ----------------------------------------------------


def test_nothing_evicts_the_decision_model(tmp_path: Path) -> None:
    admission, hosts = build(tmp_path, {"decision": 3, "agentic": 6, "image": 9}, total=16)
    admission = RuntimeAdmission(admission.resolved, admission.storage, hosts,
                                 admission._snapshot, lambda role: hosts[role].load(),
                                 pinned=ALWAYS_LOADED)
    preload(admission, "decision")
    preload(admission, "agentic")
    with admission.use(admission.admit("image")):
        pass
    assert hosts["decision"].unloads == 0
    assert hosts["agentic"].unloads == 1


def test_the_text_model_leaves_room_for_the_decision_model() -> None:
    small = pipeline("quick", "decision", vram=2.9, ram=1.35)
    speech = [pipeline("voice", "tts", 0, 0.8), pipeline("ears", "stt", 0, 1.2)]
    alone = resolve_configuration(game_config(), l4(), PipelineCatalog([hybrid(), *speech]))
    both = resolve_configuration(game_config(), l4(), PipelineCatalog([hybrid(), *speech, small]))
    freed = (alone.selections["agentic"].peak_vram_gib
             - both.selections["agentic"].peak_vram_gib)
    assert freed == pytest.approx(2.9, abs=0.01)


# -- the facade and the service ---------------------------------------------


def test_the_facade_never_waits_for_admission() -> None:
    host = SimpleNamespace(loaded_model_id=None, decide=lambda *args, **kwargs: ANSWERS)
    orchestrator = ModelOrchestrator.__new__(ModelOrchestrator)
    orchestrator.decision = None
    with pytest.raises(AdmissionError) as caught:
        orchestrator.decide("x", QUESTIONS, 0)
    assert caught.value.code == "UNSUPPORTED_CAPABILITY"
    orchestrator.decision = host
    with pytest.raises(AdmissionError) as caught:
        orchestrator.decide("x", QUESTIONS, 0)
    assert caught.value.code == "DECISION_NOT_READY"
    host.loaded_model_id = "quick"
    assert orchestrator.decide("x", QUESTIONS, 0) == ANSWERS  # No ``admission`` attribute exists.


BODY = {"situation": "A secret guard.", "questions": QUESTIONS}


def post(decide, preload_model=None, times: int = 1):
    """``times`` requests to a ready service with a stand-in facade."""
    async def call():
        app = service_module.create_app(ServiceConfig(port=8765), token="offline-secret")
        service = app.state.service
        service.state, service.loop = "ready", asyncio.get_running_loop()
        service.facade = facade(
            resolved=SimpleNamespace(to_dict=dict, selections={"decision": None}),
            decide=decide, preload=preload_model)
        try:
            async with httpx.AsyncClient(
                    transport=httpx.ASGITransport(app=app, raise_app_exceptions=False),
                    base_url="http://127.0.0.1:8765",
                    headers={"Authorization": "Bearer offline-secret"}) as http:
                replies = []
                for _ in range(times):
                    replies.append(await http.post("/v1/decide", json=BODY))
                    if service.decision_task is not None:
                        await service.decision_task
                return replies
        finally:
            for executor in service.executors.values():
                executor.shutdown(wait=True)
    return asyncio.run(call())


def test_the_endpoint_answers_and_logs_no_text(caplog) -> None:
    caplog.set_level("INFO")
    reply, = post(lambda situation, questions, deadline: ANSWERS)
    assert reply.status_code == 200
    assert reply.json()["answers"] == ANSWERS
    assert reply.json()["milliseconds"] >= 0
    row, = timeline.read(f"2027-01-01 10:00:00,000 INFO x: {record.getMessage()}"
                         for record in caplog.records if "decide" in record.getMessage())
    assert row.name == "decisions" and row.note.startswith("1 x, median")
    assert "secret" not in caplog.text


@pytest.mark.parametrize("raised,status,code", [
    (TimeoutError(), 503, "DECISION_TIMEOUT"), (HostError("C:/secret"), 503, "DECISION_FAILED"),
    (DecisionInputError("long"), 422, "INVALID_SPEC"),
    (AdmissionError("decision", code="UNSUPPORTED_CAPABILITY"), None, "UNSUPPORTED_CAPABILITY"),
])
def test_failures_have_clear_codes(raised: Exception, status: int | None, code: str) -> None:
    def decide(*_: object) -> None:
        raise raised
    reply, = post(decide)
    assert reply.json()["error"]["code"] == code
    assert reply.status_code == status or status is None and reply.status_code >= 400
    assert "secret" not in reply.text


def test_a_missing_model_is_an_immediate_error_and_starts_one_load() -> None:
    loads: list[str] = []

    def decide(*_: object) -> None:
        raise AdmissionError("decision", code="DECISION_NOT_READY", resource="model")

    def load(role: str, *, should_stop, mark) -> None:
        loads.append(role)
        raise HostError("broken")

    first, second = post(decide, load, times=2)
    assert first.status_code == second.status_code == 503
    assert first.json()["error"]["retryable"]
    assert first.json()["error"]["details"] == {"state": "loading", "reason": None}
    # It failed a moment ago: no second try yet, and the caller learns why.
    assert second.json()["error"]["details"] == {"state": "failed", "reason": "HostError"}
    assert loads == ["decision"]


def test_the_ordinary_preload_leaves_the_decision_model_to_its_own_task() -> None:
    service = runtime()
    try:
        service.facade.resolved.selections.update(decision=None, tts=None)
        service.facade.preload = lambda role, **_: None
        asyncio.run(service.preload_all())
        assert list(service.preloads) == ["tts"]
    finally:
        dispose(service)


def test_many_decisions_share_one_timeline_row() -> None:
    lines = [f'2027-01-01 10:00:0{second},000 INFO x: timeline {json.dumps(event)}'
             for second, event in enumerate([
                 {"event": "decide", "ms": 40, "questions": 1},
                 {"event": "decide", "ms": 50, "questions": 3},
                 {"event": "decide_failed", "error": "DECISION_TIMEOUT"}])]
    row, = timeline.read(lines)
    assert row.note == ("2 x, median 45 ms, longest 50 ms, "
                        "1 x failed: DECISION_TIMEOUT")
    assert row.note in timeline.render([row])


# -- the client -------------------------------------------------------------


def test_the_client_returns_typed_decisions(monkeypatch) -> None:
    client = bare_client()
    sent: list = []

    def request(method: str, path: str, **options):
        sent.append((method, path, options["payload"]))
        return {"answers": ANSWERS}

    monkeypatch.setattr(client, "_request", request)
    decisions = client.decide("A guard.", QUESTIONS)
    assert sent == [("POST", "/v1/decide", {"situation": "A guard.", "questions": QUESTIONS})]
    assert decisions["act"].answer == "fight" and decisions["act"].probabilities["flee"] == 0.25
    assert decisions["rude"].answer is False and decisions["rude"].average is None
    assert decisions["mood"].probabilities == (0.1, 0.2, 0.7)
    assert decisions["mood"].average == 1.6
    for broken in ({}, {"answers": {"act": ANSWERS["act"]}},
                   {"answers": {name: {"kind": "?"} for name in QUESTIONS}}):
        monkeypatch.setattr(client, "_request", lambda *args, _reply=broken, **kwargs: _reply)
        with pytest.raises(ServiceClientError) as caught:
            client.decide("A guard.", QUESTIONS)
        assert caught.value.code == "PROTOCOL_ERROR"
