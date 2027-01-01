"""Small application contracts; results are deeply immutable JSON snapshots."""

from __future__ import annotations

from dataclasses import dataclass
from types import MappingProxyType
from typing import Any, Literal, Mapping, Protocol, TypedDict


JsonValue = None | bool | int | float | str | tuple["JsonValue", ...] | Mapping[str, "JsonValue"]
TerminalState = Literal["succeeded", "failed", "cancelled"]
#: One reasoning interface for every text model (models without reasoning ignore it).
Reasoning = Literal["off", "low", "high"]


def freeze_json(value: Any) -> JsonValue:
    """Detach from mutable wire/registry values (validated before freezing)."""
    if isinstance(value, Mapping):
        return MappingProxyType({key: freeze_json(item) for key, item in value.items()})
    if isinstance(value, (list, tuple)):
        return tuple(freeze_json(item) for item in value)
    return value


class Message(TypedDict):
    """``content`` is text, or a list of parts: ``{"type": "text", "text": str}`` and,
    in user messages, images: ``{"type": "image", "data": <PNG/JPEG bytes>}`` (uploaded
    by the client), ``{"type": "image", "artifact_id": str}`` (an uploaded image, see
    ``ServiceClient.upload_image``) or ``{"type": "image", "job": str}`` (an image
    job's output). Needs ``kinds.text.vision`` in the capabilities."""

    role: Literal["system", "user", "assistant"]
    content: str | list[dict[str, Any]]


class ToolRegistry(Protocol):
    def specs(self) -> list[dict[str, Any]]: ...
    def invoke(self, name: str, arguments: dict[str, Any]) -> Any: ...


class KindCapability(TypedDict, total=False):
    state: Literal["queued", "downloading", "installing", "ready", "failed",
                   "disabled", "unsupported", "unavailable"]
    pipeline_id: str
    loaded: bool
    warm: bool
    completed_bytes: int
    total_bytes: int
    blocking_asset: str | None
    ready_assets: int
    total_assets: int
    error: dict[str, Any] | None
    model_id: str
    #: Text only: the configured agentic model sees images (image parts accepted).
    vision: bool
    sample_rate: int
    speaker_id: int
    partials: bool


class PcmCapability(TypedDict):
    format: str
    channels: int
    input_sample_rate: int


class Capabilities(TypedDict):
    service_instance_id: str
    protocol_version: int
    state: str
    cached_only: bool
    config: dict[str, Any] | None
    resolved: dict[str, Any] | None
    provisioning: dict[str, Any]
    portfolio_revision: int
    kinds: dict[str, KindCapability]
    probe: dict[str, Any] | None
    limits: dict[str, int]
    pcm: PcmCapability
    features: dict[str, bool]
    startup_error: dict[str, Any] | None
    planned: dict[str, Any]
    actual: dict[str, Any]


@dataclass(frozen=True)
class ToolOutcome:
    """Server attempt facts and independent evidence of this client's execution.

    ``completed`` means the service received a result, not that a gameplay side
    effect succeeded. ``result_delivered`` means a response was observed to a model
    continuation containing the result, NOT registry receipt or a socket send.
    Rejected attempts can deliver an error result. Unknown outcomes never imply
    side effects were undone.
    A locally executed call missing from the final snapshot has no known model ID.
    """

    model_call_id: str | None
    dispatch_id: str | None
    name: str
    arguments: JsonValue
    result: JsonValue
    outcome: Literal["rejected", "completed", "unknown"]
    result_delivered: bool
    executed_locally: bool = False

    def __post_init__(self) -> None:
        object.__setattr__(self, "arguments", freeze_json(self.arguments))
        object.__setattr__(self, "result", freeze_json(self.result))


@dataclass(frozen=True)
class Decision:
    """System 1's answer to one question (``ServiceClient.decide``).

    ``answer`` is the option's name (``choice``), a bool (``yes_no``) or the level's index
    (``score``); ``probability`` is how sure the model is of it. ``probabilities`` maps every
    option (``yes``/``no``) to its share, or lists the share of each level."""

    type: Literal["choice", "yes_no", "score"]
    answer: str | bool | int
    probability: float
    probabilities: JsonValue
    #: Scores only: the average level, weighted by probability (can lie between two levels).
    average: float | None = None

    def __post_init__(self) -> None:
        object.__setattr__(self, "probabilities", freeze_json(self.probabilities))


@dataclass(frozen=True)
class VisualResult:
    """Verified, reusable visual artifact; payload is detached immutable bytes."""

    artifact_id: str
    media_type: str
    byte_length: int
    sha256: str
    seed: int
    experimental: bool
    payload: bytes

    def __post_init__(self) -> None:
        object.__setattr__(self, "payload", bytes(self.payload))


@dataclass(frozen=True)
class TextResult:
    state: TerminalState
    text: str
    job_id: str
    turn_id: str | None
    calls: tuple[ToolOutcome, ...] = ()

    def __post_init__(self) -> None:
        object.__setattr__(self, "calls", tuple(self.calls))


@dataclass(frozen=True)
class ToolCallRequest:
    """A tool call the model asked for in one round; the caller runs it.

    ``arguments`` is the model's JSON text: parse it to run the call, and send it
    back unchanged in the round's assistant message (``as_message``)."""
    id: str
    name: str
    arguments: str


@dataclass(frozen=True)
class TextRound:
    """One model round of a caller-run agent loop (``ServiceClient.chat_round``)."""
    job_id: str
    text: str
    reasoning: str
    tool_calls: tuple[ToolCallRequest, ...]
    finish_reason: str | None
    #: Text engine timings (prompt_n, prompt_ms, predicted_n, predicted_ms, ...).
    timings: Mapping[str, Any] | None = None

    def as_message(self) -> dict[str, Any]:
        """The round's assistant message for the next round's history."""
        message: dict[str, Any] = {"role": "assistant", "content": self.text}
        if self.reasoning:
            message["reasoning"] = self.reasoning
        if self.tool_calls:
            message["tool_calls"] = [{"id": c.id, "name": c.name, "arguments": c.arguments}
                                     for c in self.tool_calls]
        return message


Priority = Literal["interactive", "blocking", "background"]


@dataclass(frozen=True)
class BatchJob:
    """One node of a job graph submitted with ``ServiceClient.run_batch``.

    ``fields`` are the kind's ordinary job fields (``text``, ``seed``, ``messages``...).
    ``depends_on`` names earlier refs (or job IDs); ``input_job`` makes another job's
    output this job's input (image -> image_to_3d -> animate_3d). ``input`` supplies
    the visual input directly instead (bytes are uploaded, a ``VisualResult`` reused).
    """

    ref: str
    kind: str
    priority: Priority
    fields: Mapping[str, Any]
    depends_on: tuple[str, ...] = ()
    input_job: str | None = None
    input: bytes | VisualResult | None = None

    def __post_init__(self) -> None:
        object.__setattr__(self, "fields", MappingProxyType(dict(self.fields)))
        object.__setattr__(self, "depends_on", tuple(self.depends_on))


@dataclass(frozen=True)
class JobProgress:
    ref: str
    job_id: str
    kind: str
    priority: str
    #: queued, running, waiting_tool or a terminal state.
    state: str
    #: queued, waiting_dependency, waiting_resources, running, waiting_tool or terminal.
    phase: str
    #: Why a queued job waits (reason: dependency, model_busy, provisioning,
    #: resources with required/available GiB, queued_behind), else None.
    wait: JsonValue


@dataclass(frozen=True)
class BatchProgress:
    batch_id: str
    #: active, succeeded, failed or cancelled.
    state: str
    revision: int
    total: int
    done: int
    succeeded: int
    failed: int
    cancelled: int
    phases: JsonValue
    jobs: tuple[JobProgress, ...]


@dataclass(frozen=True)
class BatchOutcome:
    """Final batch state, verified results by ref and the error of every failed job."""

    progress: BatchProgress
    results: Mapping[str, Any]
    errors: Mapping[str, Any]
