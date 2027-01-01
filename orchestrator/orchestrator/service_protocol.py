"""Strict, bounded wire contracts for the local service (protocol version 1).

Every job names a caller priority (``interactive`` > ``blocking`` > ``background``)
and may depend on other jobs. Its input can be a finished artifact
(``input_artifact_id``) or the output of another job (``input_job``), which is then
an implicit dependency. A batch (``BatchSpec``) submits up to ``BATCH_LIMIT`` jobs at
once; inside it jobs refer to each other by a caller ``ref`` (earlier entries only,
so a batch is acyclic by construction) or to existing jobs by ID.
"""

from __future__ import annotations

import json
import math
import re
import unicodedata
from dataclasses import dataclass, field
from typing import Any, Literal
from uuid import UUID

from jsonschema import Draft202012Validator
from jsonschema.exceptions import SchemaError

from .images import IMAGES_LIMIT
from .text_params import CONTEXT_CEILING, CONTEXT_FLOOR, REASONING_MODES
from .visual_workers.menu_frames import FRAMES


PROTOCOL_VERSION = 1
#: Wire bounds (memory safety, not policy): an agent turn's result carries every
#: call's arguments and result, and tool arguments may be whole script files.
JSON_LIMIT = 4 * 1024 * 1024
TOOL_LIMIT = 1024 * 1024
PCM_LIMIT = 960_000
VISUAL_LIMIT = 32 * 1024 * 1024
VISUAL_KINDS = frozenset({"image", "image_to_3d", "animate_3d"})
ARTIFACT_LIMIT = 64 * 1024 * 1024
TTL_SECONDS = 600
TERMINAL = frozenset({"succeeded", "failed", "cancelled"})
PRIORITIES = ("interactive", "blocking", "background")
#: Progress phases of a nonterminal job (terminal jobs report their state).
PHASES = frozenset({"queued", "waiting_dependency", "waiting_resources", "running",
                    "waiting_tool"})
BATCH_LIMIT = 32
DEPENDENCY_LIMIT = 16
#: Announced tasks of one plan.
PLAN_LIMIT = 256
#: Answer tokens of one text call (a reasoning call's thinking allowance comes on
#: top, see ``TextModelParams.reasoning_allowance``); the per-call context window
#: budget (prompt + images + allowance + max_tokens) is the binding limit below this.
MAX_TOKENS_LIMIT = 32_768
#: Run-time bound of a text job: long agent turns (many tool rounds) need up to an hour.
TEXT_DEADLINE_LIMIT_MS = 3_600_000
#: Generated text of one job (answer text, or the JSON of a schema call).
TEXT_OUTPUT_LIMIT = 1024 * 1024
#: Default tool rounds of an agent turn and default wait for one remote tool result;
#: callers choose their own (``max_rounds``, ``tool_timeout_ms``).
DEFAULT_MAX_ROUNDS = 4
DEFAULT_TOOL_TIMEOUT_MS = 5000
SPEECH_DEADLINE_LIMIT_MS = 120_000
#: Bounds of one ``/v1/decide`` request: the decision model reads short texts.
SITUATION_LIMIT = 4000
DECISION_TEXT_LIMIT = 500
DECISION_NAME_LIMIT = 64
DECISION_QUESTIONS_LIMIT = 8
DECISION_OPTIONS_LIMIT = 32
DECISION_LEVELS_LIMIT = 10
#: Visual input kinds: the job kind whose output a job may consume via ``input_job``.
INPUT_KINDS = {"image_to_3d": "image", "animate_3d": "image_to_3d"}
#: What an ``image_to_3d`` job models: ``object`` (props, items, structures: Dust, several
#: jobs at once) or ``living`` (characters, creatures: the reconstruction the animation
#: chain rigs). Required on every ``image_to_3d`` job.
SUBJECTS = ("object", "living")
_REF = re.compile(r"[A-Za-z0-9_.-]{1,64}")
#: A caller-chosen conversation key (e.g. ``npc.ilse`` or a UUID).
_CONVERSATION = re.compile(r"[A-Za-z0-9_.:-]{1,64}")
#: Messages of one text job: a caller's agent loop resends its whole history.
MESSAGES_LIMIT = 256
#: Characters of one message's text, a tool call's arguments or a round's reasoning.
MESSAGE_TEXT_LIMIT = 131_072


class ServiceError(Exception):
    """A public error with no secret, prompt, path or native traceback."""

    def __init__(self, code: str, message: str, status: int = 422) -> None:
        super().__init__(message)
        self.code = code
        self.message = message
        self.status = status

    def body(self, job_id: str | None = None) -> dict[str, Any]:
        return {"error": {
            "code": self.code, "message": self.message,
            "retryable": self.status in (429, 503), "job_id": job_id,
        }}


def encode(value: Any, limit: int = JSON_LIMIT) -> bytes:
    """Serialize JSON without NaN, applying a byte cap."""
    try:
        result = json.dumps(value, ensure_ascii=False, allow_nan=False,
                            separators=(",", ":")).encode("utf-8")
    except (ValueError, TypeError, RecursionError, UnicodeError) as exc:
        raise ServiceError("INVALID_JSON", "Invalid JSON value.", 400) from exc
    if len(result) > limit:
        raise ServiceError("PAYLOAD_TOO_LARGE", "JSON exceeds its byte limit.", 413)
    return result


def _pairs(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
    result: dict[str, Any] = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate key")
        result[key] = value
    return result


def _constant(value: str) -> Any:
    raise ValueError("non-finite JSON")


def decode_value(raw: bytes | str, limit: int = JSON_LIMIT) -> Any:
    """Reject duplicate keys, non-finite values and excessive structural depth."""
    try:
        if len(raw.encode("utf-8") if isinstance(raw, str) else raw) > limit:
            raise ServiceError("PAYLOAD_TOO_LARGE", "Message exceeds its byte limit.", 413)
        result = json.loads(raw, object_pairs_hook=_pairs, parse_constant=_constant)
        stack = [(result, 0)]
        while stack:
            value, depth = stack.pop()
            if depth > 16:
                raise ValueError("depth")
            if isinstance(value, dict):
                stack.extend((item, depth + 1) for item in value.values())
            elif isinstance(value, list):
                stack.extend((item, depth + 1) for item in value)
            elif isinstance(value, float) and not math.isfinite(value):
                raise ValueError("non-finite number")
        return result
    except (ValueError, RecursionError, UnicodeError) as exc:
        raise ServiceError("INVALID_JSON", "Expected a bounded JSON value.", 400) from exc


def decode(raw: bytes | str, limit: int = JSON_LIMIT) -> dict[str, Any]:
    """Request and event envelopes must remain objects."""
    result = decode_value(raw, limit)
    if not isinstance(result, dict):
        raise ServiceError("INVALID_JSON", "Expected a bounded JSON object.", 400)
    return result


def fields(data: dict[str, Any], allowed: set[str], required: set[str] | None = None) -> None:
    if set(data) - allowed or (required or set()) - set(data):
        raise ServiceError("INVALID_SPEC", "Unknown or missing fields.")


def uuid_string(value: Any) -> str:
    if not isinstance(value, str):
        raise ServiceError("INVALID_SPEC", "Expected a UUID string.")
    try:
        return str(UUID(value))
    except ValueError as exc:
        raise ServiceError("INVALID_SPEC", "Expected a UUID string.") from exc


def string(value: Any, maximum: int, *, empty: bool = True) -> str:
    if not isinstance(value, str) or len(value) > maximum or (not empty and not value):
        raise ServiceError("INVALID_SPEC", "String is missing or exceeds its limit.")
    return value


def integer(value: Any, minimum: int, maximum: int) -> int:
    if type(value) is not int or not minimum <= value <= maximum:
        raise ServiceError("INVALID_SPEC", "Integer is outside its permitted range.")
    return value


def session_spec(data: dict[str, Any]) -> list[dict[str, Any]]:
    """Tool declarations cross the wire; implementations stay client-side."""
    fields(data, {"tools"})
    return tool_declarations(data.get("tools", []))


def tool_declarations(tools: Any) -> list[dict[str, Any]]:
    """Validate OpenAI-style function declarations (at most sixteen)."""
    if not isinstance(tools, list) or len(tools) > 16:
        raise ServiceError("INVALID_SPEC", "At most sixteen tools are permitted.")
    encode({"tools": tools}, TOOL_LIMIT)
    names: set[str] = set()
    for tool in tools:
        if not isinstance(tool, dict):
            raise ServiceError("INVALID_SPEC", "Expected a tool declaration.")
        fields(tool, {"type", "function"}, {"type", "function"})
        function = tool["function"]
        if tool["type"] != "function" or not isinstance(function, dict):
            raise ServiceError("INVALID_SPEC", "Expected a function declaration.")
        fields(function, {"name", "description", "parameters"}, {"name", "parameters"})
        name = string(function["name"], 64, empty=False)
        if not all(char.isascii() and (char.isalnum() or char in "_-") for char in name):
            raise ServiceError("INVALID_SPEC", "Invalid tool name.")
        if name in names:
            raise ServiceError("INVALID_SPEC", "Duplicate tool name.")
        names.add(name)
        string(function.get("description", ""), 4096)
        schema = function["parameters"]
        if not isinstance(schema, dict) or schema.get("type") != "object":
            raise ServiceError("INVALID_SPEC", "Tool parameters must be an object schema.")
        JobSpec.parse({"kind": "text", "priority": "interactive", "text": "validate",
                       "json_schema": schema})
    return tools


def _reference(value: Any, batch: bool) -> str:
    """A job reference: an existing job ID, or (inside a batch) an earlier entry's ref."""
    if batch and isinstance(value, str) and _REF.fullmatch(value) and not _is_uuid(value):
        return value
    return uuid_string(value)


def _references(data: dict[str, Any], batch: bool) -> tuple[tuple[str, ...], str | None]:
    depends = data.get("depends_on", [])
    if not isinstance(depends, list) or len(depends) > DEPENDENCY_LIMIT:
        raise ServiceError("INVALID_SPEC", "At most sixteen dependencies are permitted.")
    resolved = tuple(_reference(item, batch) for item in depends)
    if len(set(resolved)) != len(resolved):
        raise ServiceError("INVALID_SPEC", "Duplicate dependency.")
    source = data.get("input_job")
    return resolved, _reference(source, batch) if source is not None else None


def _decision_text(value: Any, maximum: int) -> str:
    """Nonblank text in composed Unicode form (NFC), the form the decision model knows."""
    text = unicodedata.normalize("NFC", string(value, maximum))
    if not text.strip():
        raise ServiceError("INVALID_SPEC", "Decision texts must not be empty.")
    return text


@dataclass(frozen=True)
class DecisionSpec:
    """A short ``situation`` and 1..8 typed ``questions`` about it (id -> question).

    ``{"type": "choice", "question", "options": {name: description or null}}`` picks one of
    2..32 named options, ``{"type": "yes_no", "question"}`` answers yes or no, and
    ``{"type": "score", "question", "levels": [text, ...]}`` picks one of 2..10 levels,
    lowest first. Questions are answered independently of each other."""

    situation: str
    questions: dict[str, dict[str, Any]]

    @classmethod
    def parse(cls, data: dict[str, Any]) -> DecisionSpec:
        fields(data, {"situation", "questions"}, {"situation", "questions"})
        questions = data["questions"]
        if not isinstance(questions, dict) or not 1 <= len(questions) <= DECISION_QUESTIONS_LIMIT:
            raise ServiceError("INVALID_SPEC", "A decision holds 1..8 questions by id.")
        if any(not _REF.fullmatch(name) for name in questions):
            raise ServiceError("INVALID_SPEC", "Question ids are 1..64 [A-Za-z0-9_.-] "
                                               "characters.")
        return cls(_decision_text(data["situation"], SITUATION_LIMIT),
                   {name: cls._question(question) for name, question in questions.items()})

    @staticmethod
    def _question(data: Any) -> dict[str, Any]:
        kind = data.get("type") if isinstance(data, dict) else None
        extra = {"choice": {"options"}, "yes_no": set(), "score": {"levels"}}.get(
            kind if isinstance(kind, str) else "")
        if extra is None:
            raise ServiceError("INVALID_SPEC", "Question type must be choice, yes_no or score.")
        fields(data, {"type", "question", *extra}, {"type", "question", *extra})
        question = {"type": kind, "question": _decision_text(data["question"],
                                                             DECISION_TEXT_LIMIT)}
        if kind == "choice":
            options = data["options"]
            if not isinstance(options, dict) or not 2 <= len(options) <= DECISION_OPTIONS_LIMIT:
                raise ServiceError("INVALID_SPEC", "A choice has 2..32 options by name.")
            question["options"] = {
                _decision_text(name, DECISION_NAME_LIMIT):
                    None if text is None else _decision_text(text, DECISION_TEXT_LIMIT)
                for name, text in options.items()}
            if len(question["options"]) != len(options):
                raise ServiceError("INVALID_SPEC", "Duplicate option.")
        elif kind == "score":
            levels = data["levels"]
            if not isinstance(levels, list) or not 2 <= len(levels) <= DECISION_LEVELS_LIMIT:
                raise ServiceError("INVALID_SPEC", "A score has 2..10 levels, lowest first.")
            question["levels"] = [_decision_text(level, DECISION_TEXT_LIMIT) for level in levels]
        return question


@dataclass(frozen=True)
class JobSpec:
    """``deadline_ms`` bounds a job's run time from the moment it starts; how long it
    waits for dependencies and resources is unbounded (callers cancel).

    Text jobs: ``reasoning`` (``off``/``low``/``high``; absent or ``null`` = the
    model's default mode, catalog ``reasoning.default``) works the same for every
    model (models without reasoning ignore it); ``context_window``
    (tokens, optional) is the window the call needs, default the model's
    configured context, bounded by the model's ``max_context``; ``temperature``
    ``None`` uses the model's sampling default for the reasoning mode, an explicit
    value overrides it. ``conversation_id`` (optional, 1..64 ``[A-Za-z0-9_.:-]``)
    names the conversation or agent loop a call continues: the host keeps that
    conversation's prompt cache for its next call, so only new tokens are
    processed. A call without one is a one-shot and never evicts a conversation's
    cache. (``session_id`` is the socket transport of streaming/tool turns, not a
    conversation: clients open a new one per call or tool set.) ``max_rounds`` is
    how many model rounds a tool turn may take (default 4) and ``tool_timeout_ms`` how
    long the service waits for one remote tool result (default 5000); both are the
    caller's choice, bounded only by the job's ``deadline_ms``.

    Caller-run agent loops: a text job with ``tools`` (function declarations) is ONE
    model round. The service returns the model's tool calls without executing them
    (result ``{"text", "reasoning", "tool_calls", "finish_reason", "timings"}``);
    the caller runs them and submits the next round with the whole history: the
    round's assistant message (``tool_calls`` as returned, ``reasoning``) and one
    ``tool`` message per call (``tool_call_id``; text, or text and image parts).
    Keep the same ``conversation_id`` for every round.
    ``parallel_tool_calls`` lets the model request several calls per round.
    ``reasoning_budget`` (tokens, any text job) replaces the reasoning mode's
    thinking allowance for a call that thinks.

    ``image`` jobs may ask for ``pose`` ``standing``: one whole person from the front with
    free arms and legs, which is what rigging a character's model needs. ``frame`` (``panel``
    or ``button``, see ``FRAMES``) asks for a menu frame instead: its outside and its middle,
    where the text goes, are transparent.
    ``image_to_3d`` jobs name their ``subject`` (``object`` or ``living``, see
    ``SUBJECTS``); only a ``living`` model can be the input of an ``animate_3d`` job.

    ``local_only``: this service runs the job itself and never passes it on to a peer
    (see ``peers.py``, which sets it, so a job travels one step at most).

    ``task`` (``<plan_id>/<ref>``): the announced task this job belongs to (``PlanSpec``)."""

    kind: Literal["text", "tts", "stt", "image", "image_to_3d", "animate_3d"]
    priority: str = "interactive"
    session_id: str | None = None
    turn_id: str | None = None
    messages: list[dict[str, str]] = field(default_factory=list)
    text: str | None = None
    input_artifact_id: str | None = None
    max_tokens: int = 512
    temperature: float | None = None
    reasoning: str | None = None
    context_window: int | None = None
    conversation_id: str | None = None
    max_rounds: int = DEFAULT_MAX_ROUNDS
    tool_timeout_ms: int = DEFAULT_TOOL_TIMEOUT_MS
    deadline_ms: int = 30_000
    idempotency_key: str | None = None
    streaming: bool = False
    json_schema: dict[str, Any] | None = None
    tools: list[dict[str, Any]] | None = None
    parallel_tool_calls: bool | None = None
    reasoning_budget: int | None = None
    seed: int | None = None
    negative_prompt: str = ""
    pose: str | None = None
    frame: str | None = None
    subject: str | None = None
    depends_on: tuple[str, ...] = ()
    input_job: str | None = None
    ref: str | None = None
    local_only: bool = False
    task: str | None = None

    def wire(self) -> dict[str, Any]:
        """The job as JSON for another service: what to do, without this service's IDs
        (session, inputs, dependencies), which the sender replaces."""
        names = (set(self.__dataclass_fields__)
                 - {"session_id", "turn_id", "input_artifact_id", "input_job", "depends_on",
                    "ref", "idempotency_key", "streaming", "local_only", "task"})
        default = JobSpec(kind=self.kind)
        # Fields that do not belong to the kind keep their default and are left out.
        changed = {name: getattr(self, name) for name in names
                   if getattr(self, name) != getattr(default, name)}
        return {**changed, "kind": self.kind, "priority": self.priority,
                "deadline_ms": self.deadline_ms}

    @classmethod
    def parse(cls, data: dict[str, Any], *, batch: bool = False) -> JobSpec:
        """Validate one job. ``batch`` requires a ``ref`` and allows refs as references
        (resolved by the service) and forbids sessions and per-job idempotency."""
        if not isinstance(data, dict):
            raise ServiceError("INVALID_SPEC", "Expected a job object.")
        common = {"priority", "depends_on", "local_only", "task"} | ({"ref"} if batch else set())
        if type(data.get("local_only", False)) is not bool:
            raise ServiceError("INVALID_SPEC", "local_only must be boolean.")
        if data.get("priority") not in PRIORITIES:
            raise ServiceError("INVALID_SPEC", "Priority must be interactive, blocking or "
                                               "background.")
        if batch and (not isinstance(data.get("ref"), str) or not _REF.fullmatch(data["ref"])
                      or _is_uuid(data["ref"])):
            raise ServiceError("INVALID_SPEC", "Batch jobs require a ref of 1..64 "
                                               "[A-Za-z0-9_.-] characters.")
        depends_on, input_job = _references(data, batch)
        meta = dict(priority=data["priority"], depends_on=depends_on,
                    ref=data["ref"] if batch else None,
                    local_only=data.get("local_only", False),
                    task=(string(data["task"], 128, empty=False)
                          if data.get("task") is not None else None))
        if isinstance(data.get("kind"), str) and data["kind"] in VISUAL_KINDS:
            kind = data["kind"]
            allowed = {"kind", "seed", "deadline_ms", *common}
            required = {"kind", "seed", *common - {"depends_on", "local_only", "task"}}
            if not batch:
                allowed.add("idempotency_key")
            if kind == "image":
                allowed.update({"text", "negative_prompt", "pose", "frame"})
                required.add("text")
                if "pose" in data and data["pose"] != "standing":
                    raise ServiceError("INVALID_SPEC", "pose must be standing.")
                if "frame" in data and (data["frame"] not in tuple(FRAMES) or "pose" in data):
                    raise ServiceError("INVALID_SPEC", "frame must be panel or button, "
                                                       "without a pose.")
            else:
                if kind == "image_to_3d":
                    allowed.add("subject")
                    required.add("subject")
                    if "subject" in data and data["subject"] not in SUBJECTS:
                        raise ServiceError("INVALID_SPEC", "subject must be object or living.")
                allowed.update({"input_artifact_id", "input_job"})
                if ("input_artifact_id" in data) == ("input_job" in data):
                    raise ServiceError("INVALID_SPEC", "Give exactly one of input_artifact_id "
                                                       "and input_job.")
            fields(data, allowed, required)
            if input_job is not None and input_job in depends_on:
                raise ServiceError("INVALID_SPEC", "input_job is already a dependency.")
            return cls(
                kind=kind, **meta,
                text=string(data["text"], 16_384, empty=False) if kind == "image" else None,
                negative_prompt=string(data.get("negative_prompt", ""), 16_384),
                seed=integer(data["seed"], 0, 2**32 - 1),
                pose=data.get("pose"),
                frame=data.get("frame"),
                subject=data.get("subject"),
                input_artifact_id=(uuid_string(data["input_artifact_id"])
                                   if "input_artifact_id" in data else None),
                input_job=input_job,
                deadline_ms=integer(data.get("deadline_ms", 600_000), 1000, 3_600_000),
                idempotency_key=(string(data["idempotency_key"], 128, empty=False)
                                 if "idempotency_key" in data else None),
            )
        # New visual fields must not relax the existing text/audio parser.
        allowed = (set(cls.__dataclass_fields__) - {"seed", "negative_prompt", "input_job",
                                                     "ref", "subject", "pose", "frame"}) | common
        if batch:
            allowed -= {"session_id", "turn_id", "streaming", "idempotency_key"}
        fields(data, allowed, {"kind", "priority"} | ({"ref"} if batch else set()))
        kind = data["kind"]
        if kind not in ("text", "tts", "stt"):
            raise ServiceError("UNSUPPORTED_KIND", "Unsupported job kind.")
        messages = data.get("messages", [])
        if not isinstance(messages, list) or len(messages) > MESSAGES_LIMIT:
            raise ServiceError("INVALID_SPEC", f"At most {MESSAGES_LIMIT} messages are "
                                               f"permitted.")
        images = sum(_message(message, batch) for message in messages)
        if images > IMAGES_LIMIT:
            raise ServiceError("INVALID_SPEC", f"At most {IMAGES_LIMIT} images per request.")
        if images and kind != "text":
            raise ServiceError("INVALID_SPEC", "Images require a text job.")
        temperature = data.get("temperature")
        if temperature is not None and (
                type(temperature) not in (int, float) or not 0 <= temperature <= 2
                or not math.isfinite(temperature)):
            raise ServiceError("INVALID_SPEC", "Temperature must be finite and within 0..2.")
        reasoning = data.get("reasoning")
        if reasoning is not None and reasoning not in REASONING_MODES:
            raise ServiceError("INVALID_SPEC", "Reasoning must be off, low, high or null.")
        window = data.get("context_window")
        if window is not None:
            window = integer(window, CONTEXT_FLOOR, CONTEXT_CEILING)
        conversation = data.get("conversation_id")
        if conversation is not None and (not isinstance(conversation, str)
                                         or not _CONVERSATION.fullmatch(conversation)):
            raise ServiceError("INVALID_SPEC", "conversation_id must be 1..64 "
                                               "[A-Za-z0-9_.:-] characters.")
        rounds = data.get("max_rounds")
        tool_timeout = data.get("tool_timeout_ms")
        tools = data.get("tools")
        parallel = data.get("parallel_tool_calls")
        budget = data.get("reasoning_budget")
        if kind != "text" and (reasoning is not None or window is not None
                               or conversation is not None or rounds is not None
                               or tool_timeout is not None or tools is not None
                               or parallel is not None or budget is not None):
            raise ServiceError("INVALID_SPEC", "Reasoning, context window, conversation, "
                                               "rounds, tools and tool timeout require a "
                                               "text job.")
        if tools is not None:
            tools = tool_declarations(tools)
            if rounds is not None or tool_timeout is not None:
                raise ServiceError("INVALID_SPEC", "A job with tools is one round: the caller "
                                                   "runs the tools and the loop.")
            if data.get("json_schema") is not None:
                raise ServiceError("INVALID_SPEC", "A job with tools has no json_schema.")
        if parallel is not None and (type(parallel) is not bool or tools is None):
            raise ServiceError("INVALID_SPEC", "parallel_tool_calls is a boolean of a job "
                                               "with tools.")
        if budget is not None:
            budget = integer(budget, 0, MAX_TOKENS_LIMIT)
        rounds = DEFAULT_MAX_ROUNDS if rounds is None else integer(rounds, 1, 1_000_000)
        tool_timeout = (DEFAULT_TOOL_TIMEOUT_MS if tool_timeout is None
                        else integer(tool_timeout, 1, TEXT_DEADLINE_LIMIT_MS))
        streaming = data.get("streaming", False)
        if type(streaming) is not bool:
            raise ServiceError("INVALID_SPEC", "Streaming must be boolean.")
        schema = data.get("json_schema")
        if schema is not None:
            if kind != "text" or not isinstance(schema, dict):
                raise ServiceError("INVALID_SPEC", "Schemas require a text job.")
            schema = decode(encode(schema, TOOL_LIMIT), TOOL_LIMIT)
            # No external references: validation must never access network or files.
            stack = [schema]
            while stack:
                node = stack.pop()
                if isinstance(node, dict):
                    if any(key in node for key in ("$ref", "$dynamicRef", "$recursiveRef")):
                        raise ServiceError("INVALID_SPEC", "Schema references are not supported.")
                    stack.extend(node.values())
                elif isinstance(node, list):
                    stack.extend(node)
            try:
                Draft202012Validator.check_schema(schema)
            except SchemaError as exc:
                raise ServiceError("INVALID_SPEC", "Invalid response schema.") from exc
        text = data.get("text")
        if text is not None:
            string(text, 300 if kind == "tts" else 16_384, empty=False)
        artifact = data.get("input_artifact_id")
        if kind == "stt":
            if artifact is None or text is not None or messages or streaming:
                raise ServiceError("INVALID_SPEC", "STT requires only a PCM artifact input.")
        elif artifact is not None:
            raise ServiceError("INVALID_SPEC", "PCM input is only valid for STT.")
        if kind == "tts" and (not text or messages or streaming):
            raise ServiceError("INVALID_SPEC", "TTS requires text and is not socket streaming.")
        if kind == "text" and not messages and not text:
            raise ServiceError("INVALID_SPEC", "Text jobs require messages or text.")
        return cls(
            kind=kind, **meta,
            session_id=(uuid_string(data["session_id"])
                        if data.get("session_id") is not None else None),
            turn_id=(uuid_string(data["turn_id"])
                     if data.get("turn_id") is not None else None),
            messages=messages, text=text,
            input_artifact_id=uuid_string(artifact) if artifact is not None else None,
            max_tokens=integer(data.get("max_tokens", 512), 1, MAX_TOKENS_LIMIT),
            temperature=float(temperature) if temperature is not None else None,
            reasoning=reasoning, context_window=window, conversation_id=conversation,
            max_rounds=rounds, tool_timeout_ms=tool_timeout,
            deadline_ms=integer(data.get("deadline_ms", 30_000), 1000,
                                TEXT_DEADLINE_LIMIT_MS if kind == "text"
                                else SPEECH_DEADLINE_LIMIT_MS),
            idempotency_key=(string(data["idempotency_key"], 128, empty=False)
                             if data.get("idempotency_key") is not None else None),
            streaming=streaming, json_schema=schema, tools=tools,
            parallel_tool_calls=parallel, reasoning_budget=budget,
        )

    def image_parts(self) -> list[dict[str, str]]:
        """The image parts of the messages, in order (validated by :meth:`parse`)."""
        return [part for message in self.messages if isinstance(message["content"], list)
                for part in message["content"] if part["type"] == "image"]

    @property
    def image_jobs(self) -> tuple[str, ...]:
        """Jobs (IDs or batch refs) whose output images the messages reference."""
        return tuple(dict.fromkeys(part["job"] for part in self.image_parts() if "job" in part))


def _message(message: Any, batch: bool) -> int:
    """Validate one message; returns its image count.

    ``system``/``user``: ``{role, content}``. ``assistant``: ``{role, content}``
    plus, in a caller's agent loop, ``tool_calls`` (``[{id, name, arguments}]``,
    arguments the model's JSON text) and ``reasoning``. ``tool``: ``{role,
    tool_call_id, content}``. Content is text or a list of parts.
    """
    if not isinstance(message, dict):
        raise ServiceError("INVALID_SPEC", "Expected a message object.")
    role = message.get("role")
    if role in ("system", "user"):
        fields(message, {"role", "content"}, {"role", "content"})
    elif role == "assistant":
        fields(message, {"role", "content", "tool_calls", "reasoning"}, {"role", "content"})
        string(message.get("reasoning", ""), MESSAGE_TEXT_LIMIT)
        calls = message.get("tool_calls", [])
        if not isinstance(calls, list) or len(calls) > 16:
            raise ServiceError("INVALID_SPEC", "At most sixteen tool calls per message.")
        for call in calls:
            if not isinstance(call, dict):
                raise ServiceError("INVALID_SPEC", "Expected a tool call object.")
            fields(call, {"id", "name", "arguments"}, {"id", "name", "arguments"})
            string(call["id"], 128)
            string(call["name"], 64, empty=False)
            string(call["arguments"], MESSAGE_TEXT_LIMIT)
    elif role == "tool":
        fields(message, {"role", "tool_call_id", "content"},
               {"role", "tool_call_id", "content"})
        string(message["tool_call_id"], 128)
    else:
        raise ServiceError("INVALID_SPEC", "Invalid message role.")
    if isinstance(message["content"], list):
        return _content_parts(message["content"], role, batch)
    string(message["content"], MESSAGE_TEXT_LIMIT)
    return 0


def _content_parts(parts: Any, role: str, batch: bool) -> int:
    """Validate a message's content parts; returns its image count.

    ``{"type": "text", "text": str}`` and, in user and tool messages only,
    ``{"type": "image", "artifact_id": <uploaded PNG/JPEG artifact>}`` or
    ``{"type": "image", "job": <image job ID, or an earlier batch ref>}``.
    No URLs or inline data: images are uploaded artifacts or job outputs.
    """
    if not isinstance(parts, list) or not 1 <= len(parts) <= 32:
        raise ServiceError("INVALID_SPEC", "Message content holds 1..32 parts.")
    images = 0
    for part in parts:
        if not isinstance(part, dict) or part.get("type") not in ("text", "image"):
            raise ServiceError("INVALID_SPEC", "Content parts are text or image parts.")
        if part["type"] == "text":
            fields(part, {"type", "text"}, {"type", "text"})
            string(part["text"], MESSAGE_TEXT_LIMIT)
            continue
        if role not in ("user", "tool"):
            raise ServiceError("INVALID_SPEC", "Images are only valid in user and tool "
                                               "messages.")
        if set(part) == {"type", "artifact_id"}:
            if uuid_string(part["artifact_id"]) != part["artifact_id"]:
                raise ServiceError("INVALID_SPEC", "Expected a canonical UUID string.")
        elif set(part) == {"type", "job"}:
            if _reference(part["job"], batch) != part["job"]:
                raise ServiceError("INVALID_SPEC", "Expected a canonical job reference.")
        else:
            raise ServiceError("INVALID_SPEC", "An image part names an artifact_id or a job.")
        images += 1
    return images


@dataclass(frozen=True)
class BatchSpec:
    """A job graph: references point to EARLIER refs in the same batch or to job IDs."""

    jobs: tuple[JobSpec, ...]
    idempotency_key: str | None = None

    @classmethod
    def parse(cls, data: dict[str, Any]) -> BatchSpec:
        fields(data, {"jobs", "idempotency_key"}, {"jobs"})
        jobs = data["jobs"]
        if not isinstance(jobs, list) or not 1 <= len(jobs) <= BATCH_LIMIT:
            raise ServiceError("INVALID_SPEC", "A batch holds 1..32 jobs.")
        parsed: list[JobSpec] = []
        refs: set[str] = set()
        for item in jobs:
            spec = JobSpec.parse(item, batch=True)
            if spec.ref in refs:
                raise ServiceError("INVALID_SPEC", "Duplicate batch ref.")
            for reference in (*spec.depends_on, *((spec.input_job,) if spec.input_job else ()),
                              *spec.image_jobs):
                if reference not in refs and not _is_uuid(reference):
                    raise ServiceError("INVALID_SPEC", "A batch ref may only name an earlier "
                                                       "job of the same batch.")
            refs.add(spec.ref)  # type: ignore[arg-type]
            parsed.append(spec)
        key = data.get("idempotency_key")
        return cls(tuple(parsed), string(key, 128, empty=False) if key is not None else None)


@dataclass(frozen=True)
class PlannedTask:
    ref: str
    kind: str
    subject: str | None
    priority: str
    after: tuple[str, ...]
    jobs: int


@dataclass(frozen=True)
class PlanSpec:
    """What a caller is going to ask for, before the jobs exist: ``tasks`` (kind, number of
    jobs, and the tasks whose answers they need) and, in an update, the tasks that are
    ``done``. An update may add tasks and correct numbers. Jobs name their task (``task``);
    the caller turns the answer of one task into the input of the next."""

    tasks: tuple[PlannedTask, ...]
    done: tuple[str, ...]

    @classmethod
    def parse(cls, data: dict[str, Any]) -> PlanSpec:
        fields(data, {"tasks", "done"})
        tasks, done = data.get("tasks", []), data.get("done", [])
        if (not isinstance(tasks, list) or not isinstance(done, list)
                or len(tasks) > PLAN_LIMIT or len(done) > PLAN_LIMIT):
            raise ServiceError("INVALID_SPEC", f"A plan holds at most {PLAN_LIMIT} tasks.")
        return cls(tuple(cls._task(task) for task in tasks), tuple(map(_plan_ref, done)))

    @staticmethod
    def _task(data: Any) -> PlannedTask:
        if not isinstance(data, dict):
            raise ServiceError("INVALID_SPEC", "Expected a task object.")
        fields(data, {"ref", "kind", "subject", "priority", "after", "jobs"},
               {"ref", "kind", "priority"})
        kind, subject, after = data["kind"], data.get("subject"), data.get("after", [])
        if kind not in ("text", *VISUAL_KINDS):
            raise ServiceError("INVALID_SPEC", "Tasks are text, image, image_to_3d or animate_3d.")
        if (kind == "image_to_3d") != (subject is not None) or (
                subject is not None and subject not in SUBJECTS):
            raise ServiceError("INVALID_SPEC", "image_to_3d tasks name their subject.")
        if data["priority"] not in PRIORITIES:
            raise ServiceError("INVALID_SPEC", "Unknown priority.")
        if not isinstance(after, list) or len(after) > DEPENDENCY_LIMIT:
            raise ServiceError("INVALID_SPEC", "after lists the refs of other tasks.")
        return PlannedTask(_plan_ref(data["ref"]), kind, subject, data["priority"],
                           tuple(map(_plan_ref, after)), integer(data.get("jobs", 1), 0, 1000))


def _plan_ref(value: Any) -> str:
    if not isinstance(value, str) or not _REF.fullmatch(value):
        raise ServiceError("INVALID_SPEC", "A task ref is 1..64 [A-Za-z0-9_.-] characters.")
    return value


def _is_uuid(value: str) -> bool:
    try:
        return str(UUID(value)) == value
    except ValueError:
        return False


def envelope(data: dict[str, Any], expected_seq: int) -> tuple[str, dict[str, Any]]:
    fields(data, {"v", "seq", "type", "payload", "service_instance_id", "session_id",
                  "job_id", "turn_id"}, {"v", "seq", "type", "payload"})
    if type(data["v"]) is not int or data["v"] != PROTOCOL_VERSION:
        raise ServiceError("PROTOCOL_ERROR", "Protocol version must be 1.", 400)
    if integer(data["seq"], 1, 2**64 - 1) != expected_seq:
        raise ServiceError("PROTOCOL_ERROR", "Sequence must be contiguous.", 400)
    event = string(data["type"], 64, empty=False)
    payload = data["payload"]
    if not isinstance(payload, dict):
        raise ServiceError("PROTOCOL_ERROR", "Payload must be an object.", 400)
    return event, payload