"""Decision host: System 1, quick typed decisions with probabilities.

H2O Lightning 4B runs in its own llama-server and answers on ``/v1/systemone``: it reads the
situation and one question at a time and returns how likely each allowed answer is. It writes
no text, so a short question takes about 40 ms on the GPU (1.5 s on the CPU, which is why it
lives on the GPU). The model file brings its own prompt; callers only send texts.

Every answer is checked before it leaves this host. A load ends with three questions whose
answers are known (``prompts/decision_check.json``): a wrong build or a broken file would
otherwise give random answers without any error. They also warm the model up.
"""

from __future__ import annotations

import http.client
import json
import math
import os
import time
from collections.abc import Callable
from pathlib import Path
from typing import Any

from orchestrator import prompts
from orchestrator.catalog import FileRole
from orchestrator.hosts.base import HostError
from orchestrator.llama_server import LlamaServer
from orchestrator.store import InstalledModel

#: Seconds the server may take to read 2.7 GB from a slow disk.
START_SECONDS = 180.0
#: Tokens read at once. Questions are short; a larger batch only costs VRAM.
BATCH_TOKENS = 256
#: Our question types and what the server calls them.
_TYPES = {"choice": "choice", "yes_no": "noul", "score": "score"}


class DecisionInputError(HostError):
    """The situation and one question together are longer than the model's window."""


class DecisionHost:
    """Runs the decision model behind llama.cpp's ``llama-server``."""

    modality = "decision"

    def __init__(self, *, binary_dir: Path | None = None, main_gpu: int = 0) -> None:
        self.binary_dir = binary_dir
        self.main_gpu = main_gpu
        self._server: LlamaServer | None = None
        self._model_id: str | None = None

    @property
    def loaded_model_id(self) -> str | None:
        """``None`` also when the server process died."""
        server = self._server
        return self._model_id if server is not None and server.alive else None

    @property
    def pids(self) -> tuple[int, ...]:
        """The processes whose trees hold the model (see ``usage``)."""
        server = self._server
        return server.pids if server is not None else ()

    def load(self, model: InstalledModel,
             should_stop: Callable[[], bool] | None = None) -> None:
        if self.loaded_model_id == model.descriptor.id:
            return
        self.unload()
        server = self._new_server(model)
        self._server = server
        try:
            server.start(timeout=START_SECONDS, should_stop=should_stop)
            self._check()
        except BaseException:
            self.unload()
            raise
        self._model_id = model.descriptor.id

    def unload(self) -> None:
        self._model_id = None
        server, self._server = self._server, None
        if server is not None:
            server.close()

    def _new_server(self, model: InstalledModel) -> LlamaServer:
        found = (next(self.binary_dir.rglob("llama-server.exe"), None)
                 if self.binary_dir else None)
        weights = model.role_file(FileRole.MODEL)
        if found is None or weights is None or not weights.is_file():
            raise HostError("The decision model or its engine is not installed")
        command = [str(found), "-m", str(weights), "-ngl", "99",
                   "--split-mode", "none", "--main-gpu", str(self.main_gpu),
                   "-c", str(model.descriptor.params["context"]),
                   "-b", str(BATCH_TOKENS), "-ub", str(BATCH_TOKENS),
                   # One slot: more would change the probabilities a little (model card).
                   "-np", "1", "--no-kv-unified",
                   # The weights are copied to VRAM and need not stay in RAM too.
                   "--load-mode", "none", "--no-webui"]
        return LlamaServer(command, cwd=found.parent, env=dict(os.environ), log=_debug_log())

    def _check(self) -> None:
        check = prompts.load("decision_check")
        answers = self.decide(check["situation"], check["questions"], seconds=30.0)
        if {name: answer["answer"] for name, answer in answers.items()} != check["answers"]:
            raise HostError("The decision model gave wrong answers to its start check")

    # -- decisions ---------------------------------------------------------

    def decide(self, situation: str, questions: dict[str, dict[str, Any]], *,
               seconds: float) -> dict[str, dict[str, Any]]:
        """Answer validated questions (``service_protocol.DecisionSpec``) about a situation.

        Each answer is ``{"type", "answer", "probability", "probabilities"}``; a score also
        has its ``average``. Raises ``TimeoutError`` after ``seconds``.
        """
        if seconds <= 0:
            raise TimeoutError
        server = self._server
        if server is None:
            raise HostError("The decision model is not loaded")
        reply = self._post(server.port, {"state": situation, "questions": {
            name: _wire(question) for name, question in questions.items()}}, seconds)
        answers = reply.get("answers")
        if not isinstance(answers, dict) or set(answers) != set(questions):
            raise HostError("The decision model did not answer every question")
        return {name: _answer(question, answers[name]) for name, question in questions.items()}

    @staticmethod
    def _post(port: int, payload: dict[str, Any], seconds: float) -> dict[str, Any]:
        connection = http.client.HTTPConnection("127.0.0.1", port, timeout=seconds)
        try:
            connection.request("POST", "/v1/systemone", body=json.dumps(payload).encode(),
                               headers={"Content-Type": "application/json"})
            response = connection.getresponse()
            status, reply = response.status, json.loads(response.read())
        except TimeoutError:
            raise
        except (OSError, http.client.HTTPException, ValueError) as exc:
            raise HostError("The decision model server did not answer") from exc
        finally:
            connection.close()
        if status != 200:
            error = reply.get("error") if isinstance(reply, dict) else None
            if isinstance(error, dict) and error.get("type") == "exceed_context_size_error":
                raise DecisionInputError("The situation and the question are too long")
            raise HostError(f"The decision model server answered HTTP {status}")
        if not isinstance(reply, dict):
            raise HostError("The decision model server sent no answer object")
        return reply


def _wire(question: dict[str, Any]) -> dict[str, Any]:
    wire = {"type": _TYPES[question["type"]], "instructions": question["question"]}
    if question["type"] == "choice":
        wire["criteria"] = question["options"]
    elif question["type"] == "score":
        wire["criteria"] = question["levels"]
    return wire


def _share(value: Any) -> float:
    if (type(value) not in (int, float) or not math.isfinite(value)
            or not -1e-6 <= value <= 1.000001):
        raise HostError("The decision model sent an invalid probability")
    return min(1.0, max(0.0, float(value)))


def _answer(question: dict[str, Any], reply: Any) -> dict[str, Any]:
    """The checked answer: only allowed options, and probabilities that add up to 1."""
    kind = question["type"]
    if not isinstance(reply, dict) or reply.get("type") != _TYPES[kind]:
        raise HostError("The decision model sent an answer of the wrong type")
    if kind == "yes_no":
        yes = _share(reply.get("noul"))
        return {"type": kind, "answer": yes >= 0.5, "probability": round(max(yes, 1 - yes), 4),
                "probabilities": {"yes": round(yes, 4), "no": round(1 - yes, 4)}}
    names = (list(question["options"]) if kind == "choice"
             else [str(level) for level in range(len(question["levels"]))])
    shares = reply.get("probabilities")
    if not isinstance(shares, dict) or set(shares) != set(names):
        raise HostError("The decision model answered with other options than asked")
    values = [_share(shares[name]) for name in names]
    if abs(sum(values) - 1) > 0.01:
        raise HostError("The decision model's probabilities do not add up to 1")
    best = max(range(len(names)), key=values.__getitem__)
    rounded = [round(value, 4) for value in values]
    if kind == "choice":
        return {"type": kind, "answer": names[best], "probability": rounded[best],
                "probabilities": dict(zip(names, rounded))}
    return {"type": kind, "answer": best, "probability": rounded[best],
            "probabilities": rounded,
            "average": round(sum(level * value for level, value in enumerate(values)), 4)}


#: Directory for the server's log (opt-in, like ``ECHOCRADLE_TEXT_DEBUG_DIR``).
DEBUG_DIR_ENV = "ECHOCRADLE_DECISION_DEBUG_DIR"


def _debug_log() -> Path | None:
    root = os.environ.get(DEBUG_DIR_ENV)
    if not root:
        return None
    path = Path(root).resolve()
    path.mkdir(parents=True, exist_ok=True)
    return path / f"llama-server-{time.strftime('%Y%m%d-%H%M%S')}.log"
