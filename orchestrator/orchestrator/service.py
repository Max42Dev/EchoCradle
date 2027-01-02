"""Local REST/JSON-WebSocket service with automatic model/runtime provisioning.

Run with ``python -m orchestrator.service``. The inherited environment must
contain ECHOCRADLE_SERVICE_TOKEN; with ``--standalone`` the service makes its own token
(see ``service_token``) and keeps running while clients come and go. FastAPI, uvicorn and
jsonschema are runtime dependencies; importing this module does not probe hardware or
load models.

Selected dependencies are provisioned by ModelOrchestrator's background queue.
The service instance lock is independent of short-lived store coordination.
This bounded slice intentionally has no device I/O, conversation
history, delivery reconciliation or binary WebSocket audio. PCM uses artifacts.

Jobs (single or batched) carry a caller priority and dependencies and are started by
``orchestrator.scheduler.Scheduler`` as soon as runtime admission says their model
fits; each role has its own single-thread executor, so different stages overlap
when memory allows while one model instance never runs two jobs at once. Native
inference is not forcibly interrupted except for resident visual workers, whose
process tree is killed on cancellation. Native crashes in-process still affect the
entire service process.
"""

from __future__ import annotations

import argparse
import asyncio
import concurrent.futures
import hashlib
import hmac
import json
import logging
import math
import os
import secrets
import signal
import socket
import sys
import tempfile
import threading
import time
from contextlib import asynccontextmanager
from dataclasses import asdict, dataclass, field, replace
from pathlib import Path
from typing import Any, Callable
from urllib.parse import urlsplit
from uuid import uuid4

from orchestrator import service_log, service_token
from orchestrator.admission import AdmissionError
from orchestrator.catalog import Catalog
from orchestrator.config import (ALWAYS_LOADED, PARALLEL_JOBS_LIMIT, ConfigurationError,
                                 OrchestratorConfig)
from orchestrator.hosts.base import HostError
from orchestrator.hosts.decision import DecisionInputError
from orchestrator.hosts.text import ContextLimitError, ImageInputError
from orchestrator.images import (IMAGE_MEDIA_TYPES, IMAGES_BYTES_LIMIT, ImageError,
                                 inspect_image, text_only, tool_images)
from orchestrator.multiplayer import FRIENDS_LIMIT, Guest, Host
from orchestrator.paths import model_store_dir
from orchestrator.peers import PeerFailed, Peers, Work
from orchestrator.runtimes import RuntimeCatalog
from orchestrator.scheduler import INTERACTIVE_ROLES, Away, Scheduler, Task
from orchestrator.service_protocol import (
    ARTIFACT_LIMIT, BATCH_LIMIT, DECISION_QUESTIONS_LIMIT, INPUT_KINDS, JSON_LIMIT,
    MAX_TOKENS_LIMIT, PCM_LIMIT, PRIORITIES, PROTOCOL_VERSION, SITUATION_LIMIT, TERMINAL,
    TEXT_OUTPUT_LIMIT, TOOL_LIMIT, TTL_SECONDS, VISUAL_KINDS,
    VISUAL_LIMIT,
    BatchSpec, DecisionSpec, JobSpec, PlanSpec, ServiceError,
    decode, decode_value, encode, envelope, fields, integer, session_spec, string, uuid_string,
)
from orchestrator.store import ModelStore

log = logging.getLogger(__name__)
#: Wire job kind -> admission role (one executor and one model instance per role).
KIND_ROLES = {"text": "agentic", "tts": "tts", "stt": "stt", "image": "image",
              "image_to_3d": "image_to_3d", "animate_3d": "animation"}
#: ``image_to_3d`` subject -> admission role (objects: Dust; living: the reconstruction).
SUBJECT_ROLES = {"object": "object_3d", "living": "image_to_3d"}
ROLES = (*KIND_ROLES.values(), "object_3d")
#: All that other PCs of a multiplayer game may use: what this one can do, jobs, files.
FRIEND_PATHS = ("/v1/health/", "/v1/capabilities", "/v1/sessions", "/v1/jobs", "/v1/artifacts",
                "/v1/inspection")
INSPECTION_PATH = "/v1/inspection"
#: A look at this PC's memory is at most this old (it asks the GPU and Windows).
MACHINE_SECONDS = 2.0
FRIEND_KINDS = ("text", *VISUAL_KINDS)
SESSIONS_LIMIT = 16
PLANS_LIMIT = 32
#: A plan whose caller sent nothing for this long is dropped.
PLAN_SECONDS = 120.0
#: Role -> the key of its capabilities/diagnostics entry (text jobs use the kind name).
ROLE_KEYS = {"agentic": "text", "animation": "animate_3d"}
#: Jobs that may run on other PCs at the same time (each waits in a thread of its own).
PEER_JOBS = 32
#: Seconds without a job before models nobody asked for are preloaded.
IDLE_SECONDS = 5.0
#: Standalone service: a job no client has asked about for this long lost its client
#: (e.g. a killed game) and is cancelled. Session jobs end with their socket instead.
ABANDONED_SECONDS = 60.0
#: Least seconds between two attempts to load the decision model (it failed or died).
DECISION_RETRY_SECONDS = 30.0
#: A decision that takes longer than this, waiting included, is not a quick one any more.
DECISION_SECONDS = 5.0
QUEUED_PHASES = frozenset({"queued", "waiting_dependency", "waiting_resources"})
#: Schema rules a finished answer may break: a text longer than asked for or an extra
#: field is still a usable answer, not a reason to discard a minute of writing.
TOLERATED_SCHEMA_RULES = frozenset({"maxLength", "additionalProperties"})
ACTIVE_LIMIT = 64
RETAINED_LIMIT = 256
_ORIGIN = time.monotonic()


def _ms(moment: float | None) -> int | None:
    return None if moment is None else int((moment - _ORIGIN) * 1000)


class _ServiceLogFormatter(logging.Formatter):
    """Redact the service credential, including in formatted exception chains."""

    def __init__(self, token: str) -> None:
        super().__init__("%(asctime)s %(levelname)s %(name)s: %(message)s")
        self._token = token

    def format(self, record: logging.LogRecord) -> str:
        return super().format(record).replace(self._token, "[REDACTED]")


class _IntegrationError(ServiceError):
    """Structured orchestrator metadata without exposing arbitrary native prose."""

    def __init__(self, code: str, status: int, details: dict[str, Any],
                 *, retryable: bool = False) -> None:
        super().__init__(code, "Configured capability could not complete.", status)
        self.details = details
        self.retryable = retryable

    def body(self, job_id: str | None = None) -> dict[str, Any]:
        body = super().body(job_id)
        body["error"]["details"] = self.details
        body["error"]["retryable"] = self.retryable
        return body


@dataclass(frozen=True)
class ServiceConfig:
    """Server-owned policy. None of these settings are accepted in job JSON."""

    config_path: Path | None = None
    orchestrator_config: OrchestratorConfig | None = None
    speaker_id: int | None = None
    port: int = 0
    store_root: Path | None = None
    runtime_config: Path | None = None
    model_catalog: Path | None = None
    allowed_origins: tuple[str, ...] = ()
    #: False for a standalone service: no client may shut it down.
    spawned_owner: bool = True

    def __post_init__(self) -> None:
        if type(self.port) is not int or not 0 <= self.port <= 65535:
            raise ValueError("Invalid port")
        if self.config_path is not None and self.orchestrator_config is not None:
            raise ValueError("Choose config_path or orchestrator_config, not both")
        if (self.orchestrator_config is not None
                and not isinstance(self.orchestrator_config, OrchestratorConfig)):
            raise ValueError("orchestrator_config must be a validated OrchestratorConfig")
        if self.speaker_id is not None and self.speaker_id < 0:
            raise ValueError("speaker_id must be nonnegative")
        for origin in self.allowed_origins:
            parsed = urlsplit(origin)
            if (parsed.scheme not in ("http", "https")
                    or parsed.hostname not in ("127.0.0.1", "localhost", "::1")
                    or parsed.username or parsed.password or parsed.path
                    or parsed.query or parsed.fragment):
                raise ValueError("Development origins must be exact loopback origins")


class StoreWriterLock:
    """Service-instance ownership only; does not lock store installation/cleanup.

    ModelStore owns short-lived asset coordination. This separate file only
    prevents two owned service instances using the same service home.
    """

    def __init__(self, root: Path) -> None:
        self.root = root
        self._file: Any = None

    def acquire(self) -> None:
        if self._file is not None:
            return
        self.root.mkdir(parents=True, exist_ok=True)
        handle = (self.root / ".orchestrator-service.lock").open("a+b")
        try:
            handle.seek(0, 2)
            if handle.tell() == 0:
                handle.write(b"\0")
                handle.flush()
            handle.seek(0)
            if os.name == "nt":
                import msvcrt

                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl

                fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError as exc:
            handle.close()
            raise ServiceError("STORE_BUSY", "Another service owns the model store.", 503) from exc
        self._file = handle

    def release(self) -> None:
        if self._file is not None:
            # Closing the descriptor releases either OS advisory lock.
            self._file.close()
            self._file = None


def _from_friend(request: Any) -> bool:
    return request.scope.get("friend") is True


def _authorize(scope: dict[str, Any], token: str, friend_token: str, inspect_token: str,
               config: ServiceConfig) -> None:
    headers: dict[bytes, list[bytes]] = {}
    for key, value in scope.get("headers", []):
        headers.setdefault(key.lower(), []).append(value)
    auth = headers.get(b"authorization", [])
    accepted = [token, *([inspect_token] if scope["path"] == INSPECTION_PATH else [])]
    if (len(auth) == 1
            and hmac.compare_digest(auth[0], f"Bearer {friend_token}".encode("ascii"))):
        # Another PC of the game; its requests come through that PC's own port number.
        if not scope["path"].startswith(FRIEND_PATHS):
            raise ServiceError("FORBIDDEN", "Not for other PCs.", 403)
        scope["friend"] = True
        return
    if len(auth) != 1 or not any(
            hmac.compare_digest(auth[0], f"Bearer {one}".encode("ascii")) for one in accepted):
        raise ServiceError("UNAUTHORIZED", "Bearer authentication required.", 401)
    hosts = headers.get(b"host", [])
    try:
        host = hosts[0].decode("ascii") if len(hosts) == 1 else ""
        parsed = urlsplit(f"http://{host}")
        actual_port = parsed.port or 80
        server = scope.get("server") or ("127.0.0.1", config.port)
        port = config.port or server[1]
        if (parsed.hostname not in ("127.0.0.1", "localhost", "::1")
                or actual_port != port or parsed.username or parsed.password
                or parsed.path or parsed.query or parsed.fragment):
            raise ValueError("host")
    except (ValueError, UnicodeError, IndexError):
        raise ServiceError("INVALID_HOST", "Host must match this loopback listener.", 403)
    origins = headers.get(b"origin", [])
    if origins and (len(origins) != 1
                    or origins[0].decode("latin1") not in config.allowed_origins):
        raise ServiceError("INVALID_ORIGIN", "Browser origin is not permitted.", 403)
    encodings = headers.get(b"content-encoding", [])
    if encodings and encodings != [b"identity"]:
        raise ServiceError("INVALID_ENCODING", "Compressed requests are not supported.", 415)


class _BoundaryMiddleware:
    """Authenticate before reading; count chunked bodies before FastAPI parses."""

    def __init__(self, app: Any, token: str, friend_token: str, inspect_token: str,
                 config: ServiceConfig) -> None:
        self.app, self.token, self.config = app, token, config
        self.friend_token, self.inspect_token = friend_token, inspect_token

    async def __call__(self, scope: dict[str, Any], receive: Any, send: Any) -> None:
        if scope["type"] not in ("http", "websocket"):
            await self.app(scope, receive, send)
            return
        try:
            _authorize(scope, self.token, self.friend_token, self.inspect_token, self.config)
            if scope["type"] == "websocket":
                await self.app(scope, receive, send)
                return
            media_type = next((v for k, v in scope.get("headers", [])
                               if k.lower() == b"content-type"), b"")
            upload_limit = (VISUAL_LIMIT if media_type in
                            (b"image/png", b"model/gltf-binary") else PCM_LIMIT)
            limit = (upload_limit if scope["method"] == "POST"
                     and scope["path"] == "/v1/artifacts" else JSON_LIMIT)
            lengths = [v for k, v in scope.get("headers", []) if k.lower() == b"content-length"]
            if lengths:
                if len(lengths) != 1:
                    raise ServiceError("INVALID_SPEC", "Ambiguous content length.", 400)
                try:
                    length = int(lengths[0])
                except ValueError as exc:
                    raise ServiceError("INVALID_SPEC", "Invalid content length.", 400) from exc
                if length < 0 or length > limit:
                    raise ServiceError("PAYLOAD_TOO_LARGE", "Body exceeds its byte limit.", 413)
            # Buffer one bounded body before routing, including unrecognized routes.
            body = bytearray()
            # A friend's upload comes over the internet.
            body_deadline = asyncio.get_running_loop().time() + (
                60 if scope.get("friend") else 5)
            while True:
                remaining = body_deadline - asyncio.get_running_loop().time()
                if remaining <= 0:
                    raise asyncio.TimeoutError
                message = await asyncio.wait_for(receive(), timeout=remaining)
                if message["type"] == "http.disconnect":
                    return
                body.extend(message.get("body", b""))
                if len(body) > limit:
                    raise ServiceError("PAYLOAD_TOO_LARGE", "Body exceeds its byte limit.", 413)
                if not message.get("more_body", False):
                    break
            delivered = False

            async def bounded_receive() -> dict[str, Any]:
                nonlocal delivered
                if not delivered:
                    delivered = True
                    return {"type": "http.request", "body": bytes(body), "more_body": False}
                return await receive()

            await self.app(scope, bounded_receive, send)
        except (ServiceError, asyncio.TimeoutError) as exc:
            error = (exc if isinstance(exc, ServiceError) else
                     ServiceError("REQUEST_TIMEOUT", "Request body stalled.", 408))
            if scope["type"] == "websocket":
                # An ASGI close before accept is an HTTP 403 denial, not an upgrade.
                await send({"type": "websocket.close", "code": 1008})
            else:
                payload = encode(error.body())
                await send({"type": "http.response.start", "status": error.status,
                            "headers": [(b"content-type", b"application/json"),
                                        (b"content-length", str(len(payload)).encode())]})
                await send({"type": "http.response.body", "body": payload})


@dataclass
class _Artifact:
    pcm: bytes
    sample_rate: int
    created: float = field(default_factory=time.monotonic)
    sha256: str = ""
    media_type: str = "application/octet-stream"

    def __post_init__(self) -> None:
        self.sha256 = hashlib.sha256(self.pcm).hexdigest()


@dataclass
class _Job:
    """``deadline`` is infinite until the job's model is loaded; it then bounds the run
    time (waiting for dependencies, memory or a model load is not run time)."""

    id: str
    spec: JobSpec
    request_hash: str
    deadline: float = math.inf
    state: str = "queued"
    #: Scheduler phase while queued: queued, waiting_dependency or waiting_resources.
    phase: str = "queued"
    wait: dict[str, Any] | None = None
    revision: int = 1
    host_pending: bool = False
    result: Any = None
    error: Any = None
    completed: float | None = None
    cancel: threading.Event = field(default_factory=threading.Event)
    input_pcm: bytes | None = None
    input_visual: bytes | None = None
    #: Bytes of the spec's image parts, in order; ``None`` entries wait for the
    #: image job named by the same index of ``image_jobs``.
    input_images: list[bytes | None] | None = None
    image_jobs: tuple[str | None, ...] = ()
    batch_id: str | None = None
    depends_on: tuple[str, ...] = ()
    input_job: str | None = None
    queued_at: float = field(default_factory=time.monotonic)
    started_at: float | None = None
    #: When its model was loaded: the run time (``deadline_ms``) counts from here.
    ready_at: float | None = None
    #: When a client last asked about it (or it was submitted).
    asked_at: float = field(default_factory=time.monotonic)
    #: The admission ticket while the job runs (preemption of its model load).
    ticket: Any = None
    #: The peer that runs it (or ran it last); ``None``: this PC.
    place: str | None = None
    #: Another PC of the game sent it.
    from_friend: bool = False

    @property
    def role(self) -> str:
        if self.spec.kind == "image_to_3d":
            return SUBJECT_ROLES[self.spec.subject or "living"]
        return KIND_ROLES[self.spec.kind]

    @property
    def key(self) -> str:
        """Its capabilities/diagnostics key (``object_3d`` for object models)."""
        return ROLE_KEYS.get(self.role, self.role)

    def should_stop(self) -> bool:
        return self.cancel.is_set() or time.monotonic() >= self.deadline

    def snapshot(self) -> dict[str, Any]:
        return {
            "job_id": self.id, "session_id": self.spec.session_id,
            "turn_id": self.spec.turn_id, "kind": self.spec.kind, "state": self.state,
            "revision": self.revision, "host_pending": self.host_pending,
            "result": self.result, "error": self.error,
            "priority": self.spec.priority,
            "phase": self.phase if self.state == "queued" else self.state,
            "wait": self.wait if self.state == "queued" else None,
            "batch_id": self.batch_id, "ref": self.spec.ref,
            "depends_on": list(self.depends_on), "input_job": self.input_job,
            "place": self.place,
            "timing": {"queued_ms": _ms(self.queued_at), "started_ms": _ms(self.started_at),
                       "ready_ms": _ms(self.ready_at), "finished_ms": _ms(self.completed)},
        }


def _at_work(job: _Job) -> bool:
    """It occupies a model, also while a cancelled one still comes to its end."""
    return job.state != "queued" and (job.state not in TERMINAL or job.host_pending)


@dataclass
class _Batch:
    id: str
    job_ids: tuple[str, ...]
    request_hash: str
    idempotency_key: str | None = None


@dataclass
class _Plan:
    """Announced tasks (scheduler keys) of one caller and when it was last heard of."""

    tasks: set[str] = field(default_factory=set)
    touched: float = 0.0


@dataclass
class _Session:
    id: str
    tools: list[dict[str, Any]]
    connection: _Connection | None = None
    disconnected_at: float = field(default_factory=time.monotonic)

    @property
    def permitted_tools(self) -> list[str]:
        return [tool["function"]["name"] for tool in self.tools]


@dataclass
class _PendingTool:
    job: _Job
    future: asyncio.Future[Any]
    record: dict[str, Any]


class _Connection:
    """One bounded writer, independent reader, connection-local sequence space."""

    def __init__(self, runtime: _Runtime, session: _Session, websocket: Any) -> None:
        self.runtime, self.session, self.websocket = runtime, session, websocket
        self.queue: asyncio.Queue[tuple[str, dict[str, Any], _Job | None, int]] = (
            asyncio.Queue(maxsize=64)
        )
        self.queued_bytes = 0
        self.next_seq = 1
        self.closed = False
        self.accepted = False
        self.pending: dict[str, _PendingTool] = {}
        self.cleanup_started = False

    def envelope(
        self, event: str, payload: dict[str, Any], job: _Job | None, seq: int,
    ) -> dict[str, Any]:
        return {
            "v": PROTOCOL_VERSION, "seq": seq, "type": event,
            "service_instance_id": self.runtime.instance_id,
            "session_id": self.session.id, "job_id": job.id if job else None,
            "turn_id": job.spec.turn_id if job else None, "payload": payload,
        }

    async def emit(self, event: str, payload: dict[str, Any], job: _Job | None = None) -> None:
        if self.closed or not self.accepted:
            raise ServiceError("SOCKET_LOST", "The session socket is unavailable.", 409)
        # Reserve the largest legal sequence, not an estimated envelope overhead.
        size = len(encode(self.envelope(event, payload, job, 2**64 - 1)))
        deadline = self.runtime.loop.time() + 5
        while self.queued_bytes + size > 256 * 1024 or self.queue.full():
            if self.closed or self.runtime.loop.time() >= deadline:
                raise ServiceError("SLOW_CONSUMER", "Socket backpressure exceeded 5 seconds.", 409)
            await asyncio.sleep(0.01)
        if self.closed:
            raise ServiceError("SOCKET_LOST", "The session socket is unavailable.", 409)
        self.queued_bytes += size
        self.queue.put_nowait((event, payload, job, size))

    async def writer(self) -> None:
        try:
            while not self.closed:
                event, payload, job, size = await self.queue.get()
                self.queued_bytes -= size
                try:
                    if (job is not None and job.should_stop()
                            and event not in ("job.state", "error")):
                        continue
                    data = self.envelope(event, payload, job, self.next_seq)
                    self.next_seq += 1
                    await asyncio.wait_for(self.websocket.send_text(encode(data).decode()), 5)
                finally:
                    self.queue.task_done()
        finally:
            self.closed = True
            self.runtime.disconnect(self.session, self)
            self.runtime.close_connection(self, code=1008)


class _RemoteRegistry:
    """Host-worker adapter: client declarations, client-only execution."""

    def __init__(self, runtime: _Runtime, job: _Job) -> None:
        self.runtime, self.job = runtime, job
        session = runtime.sessions.get(job.spec.session_id or "")
        self.declarations = {
            tool["function"]["name"]: tool for tool in session.tools
        } if session else {}
        self.names = tuple(self.declarations)
        self.count = 0
        self.calls: list[dict[str, Any]] = []

    def specs(self) -> list[dict[str, Any]]:
        return json.loads(encode(list(self.declarations.values())))

    def results_delivered(self, calls: list[Any]) -> None:
        """The host observed a response to a continuation containing these results."""
        for call, record in zip(calls, self.calls):
            record.update(id=call.id, result_delivered=True)

    def invoke(self, name: str, arguments: dict[str, Any]) -> Any:
        from jsonschema import ValidationError, validate

        record = {
            "id": None, "name": name, "arguments": arguments, "result": None,
            "dispatch_id": None, "outcome": "rejected", "result_delivered": False,
        }
        self.calls.append(record)
        if self.job.should_stop():
            raise ServiceError("CANCELLED", "Job was cancelled.", 409)
        if not isinstance(name, str) or name not in self.names:
            record["result"] = {"ok": False, "error": "TOOL_NOT_PERMITTED"}
            return record["result"]
        self.count += 1
        try:
            encode(arguments, TOOL_LIMIT)
            validate(arguments, self.declarations[name]["function"]["parameters"])
        except (ValidationError, ServiceError):
            record["result"] = {"ok": False, "error": "INVALID_TOOL_ARGUMENTS"}
            return record["result"]
        future = asyncio.run_coroutine_threadsafe(
            self.runtime.remote_tool(self.job, name, arguments, record), self.runtime.loop,
        )
        try:
            # The coroutine imposes the job's remote result deadline; allow emission's
            # own bounded backpressure in this outer worker guard.
            guard = self.job.spec.tool_timeout_ms / 1000 + 5.1
            return future.result(timeout=min(guard, max(0.01, self.job.deadline - time.monotonic())))
        except concurrent.futures.TimeoutError as exc:
            future.cancel()
            raise ServiceError("TOOL_TIMEOUT", "Tool outcome is unknown.", 409) from exc


class _Runtime:
    def __init__(
        self, config: ServiceConfig, shutdown_callback: Callable[[], None] | None,
        store_lock: StoreWriterLock | None,
    ) -> None:
        self.config = config
        self.shutdown_callback = shutdown_callback
        self.instance_id = str(uuid4())
        self.state = "starting"
        self._t0 = time.monotonic()
        self.timeline: list[dict[str, Any]] = []
        self.preloads: dict[str, dict[str, Any]] = {}
        self.preload_task: asyncio.Task[Any] | None = None
        self.decision_task: asyncio.Task[Any] | None = None
        self.decision_tried = -math.inf
        self.mark("runtime_created")
        self.startup_error: dict[str, Any] | None = None
        self.diagnostics: dict[str, Any] = {"probe": None, "planned": {}, "actual": {}}
        self.sessions: dict[str, _Session] = {}
        self.jobs: dict[str, _Job] = {}
        self.idempotency: dict[tuple[str | None, str], str] = {}
        self.artifacts: dict[str, _Artifact] = {}
        self.artifact_bytes = 0
        self.batches: dict[str, _Batch] = {}
        self.batch_idempotency: dict[str, str] = {}
        self.loop: asyncio.AbstractEventLoop
        self.facade: Any = None
        self.model_store: ModelStore | None = None
        self.store_lock = store_lock
        # One executor per role: one model instance never runs two jobs at once (text and
        # the 3D roles: up to their pipeline's parallel_jobs, which the scheduler enforces),
        # different roles may overlap whenever admission says they fit.
        self.executors = {
            name: concurrent.futures.ThreadPoolExecutor(
                max_workers=(PARALLEL_JOBS_LIMIT if name in (
                    "agentic", "object_3d", "image_to_3d", "animation") else 1),
                thread_name_prefix=name)
            for name in (*ROLES, "decision", "control")
        }
        #: Looks at this PC and the connected ones for the inspector (they block).
        self.executors["inspection"] = concurrent.futures.ThreadPoolExecutor(
            max_workers=FRIENDS_LIMIT + 2, thread_name_prefix="inspection")
        self._machine_lock = threading.Lock()
        self._machine: tuple[float, dict[str, Any] | None] = (-math.inf, None)
        self.executors["peers"] = concurrent.futures.ThreadPoolExecutor(
            max_workers=PEER_JOBS, thread_name_prefix="peers")
        self.peers = Peers(pipeline=self._pipeline, changed=self._peers_changed)
        #: The multiplayer game this PC takes part in.
        self.multiplayer: Host | Guest | None = None
        #: What friends' orchestrators show to send jobs here (see ``FRIEND_PATHS``).
        self.friend_token = secrets.token_urlsafe(32)
        #: What the inspector shows; it opens only ``INSPECTION_PATH``.
        self.inspect_token = secrets.token_urlsafe(32)
        self.plans: dict[str, _Plan] = {}
        self.scheduler: Scheduler | None = None
        self.startup_task: asyncio.Task[Any] | None = None
        self.housekeeping: asyncio.Task[Any] | None = None
        self.socket_cleanup: set[asyncio.Task[Any]] = set()
        self.ownership_cleanup: asyncio.Task[Any] | None = None
        self.shutdown_task: asyncio.Task[Any] | None = None
        self.drain_task: asyncio.Task[Any] | None = None
        self.native_pending: set[asyncio.Future[Any]] = set()

    def native_call(self, lane: str, function: Callable[..., Any], *args: Any) -> Any:
        future = self.loop.run_in_executor(self.executors[lane], function, *args)
        self.native_pending.add(future)
        future.add_done_callback(self.native_pending.discard)
        return future

    def close_connection(self, connection: _Connection, *, code: int = 1008) -> None:
        """Detach immediately; a stalled transport never holds a lane or reaper."""
        self.disconnect(connection.session, connection)
        if connection.cleanup_started:
            return
        connection.cleanup_started = True

        async def close() -> None:
            try:
                await connection.websocket.close(code=code)
            except Exception:
                pass

        task = asyncio.create_task(close())
        self.socket_cleanup.add(task)
        task.add_done_callback(self.socket_cleanup.discard)
        # Do not await cancellation acknowledgement from a broken transport.
        timer = self.loop.call_later(1, task.cancel)
        task.add_done_callback(lambda _: timer.cancel())

    async def release_ownership(self) -> None:
        """Run only after loading/inference has returned; keep the lock on unload failure."""
        if self.ownership_cleanup is None:
            async def release() -> None:
                if self.facade is not None:
                    await self.loop.run_in_executor(self.executors["control"], self.facade.stop)
                    self.facade = None
                if self.model_store is not None:
                    await self.loop.run_in_executor(self.executors["control"],
                                                    self.model_store.close)
                    self.model_store = None
                if self.store_lock:
                    self.store_lock.release()

            self.ownership_cleanup = asyncio.create_task(release())
        await asyncio.shield(self.ownership_cleanup)

    async def start(self) -> None:
        self.loop = asyncio.get_running_loop()
        self.startup_task = asyncio.create_task(self.load_profile())
        self.housekeeping = asyncio.create_task(self.reaper())

    def mark(self, event: str, **fields: Any) -> None:
        """Record one startup milestone (seconds since this service object was created)."""
        now = round(time.monotonic() - self._t0, 3)
        if len(self.timeline) < 200:
            self.timeline.append({"event": event, "t": now, **fields})
        log.info("startup %s t=%.3f %s", event, now, fields or "")

    def _idle(self) -> bool:
        """No job is queued or running, and the last one ended a moment ago."""
        return all(job.state in TERMINAL and (
            job.completed is None or time.monotonic() - job.completed >= IDLE_SECONDS)
            for job in list(self.jobs.values()))

    async def preload_all(self) -> None:
        """Load each selected model into memory, in configured order, in the background.

        Downloads come from provisioning (same order). Loading runs no inference and
        never evicts: a model that does not fit free memory is skipped and loads on demand.
        Models that are not interactive wait until the service is idle: their load would
        compete for the disk with one a job waits for, and the scheduler loads the models
        of queued jobs ahead anyway.
        """
        selections = self.facade.resolved.selections
        order = [c for c in self.facade.config.provisioning.priority
                 if c in selections and c not in ALWAYS_LOADED]
        self.mark("preload_started", order=order)
        for capability in order:
            while (capability not in INTERACTIVE_ROLES and not self._stopping()
                   and not self._idle()):
                await asyncio.sleep(0.5)
            if self._stopping():
                break
            await self._preload(capability)
        self.mark("preload_done")

    def _stopping(self) -> bool:
        return self.state in ("draining", "stopped")

    async def _preload(self, capability: str) -> None:
        began = time.monotonic()
        entry: dict[str, Any] = {"state": "loading", "reason": None}
        self.preloads[capability] = entry

        def mark(stage: str) -> None:
            entry[stage] = round(time.monotonic() - began, 3)
            self.mark(f"{capability}.{stage}")

        try:
            await asyncio.to_thread(self.facade.preload, capability,
                                    should_stop=self._stopping, mark=mark)
            entry["state"] = "loaded"
        except AdmissionError as exc:
            entry["state"], entry["reason"] = "skipped", exc.code
        except Exception as exc:  # noqa: BLE001 - one model must not stop the others
            entry["state"], entry["reason"] = "failed", type(exc).__name__
        entry["seconds"] = round(time.monotonic() - began, 3)
        self.mark(f"{capability}.{entry['state']}", reason=entry["reason"])

    def load_decisions(self) -> None:
        """Load the decision model in the background, beside every other load: at the start,
        and again when a decision finds it missing (it failed, did not fit or died)."""
        if (self.state != "ready" or "decision" not in self.facade.resolved.selections
                or (self.decision_task is not None and not self.decision_task.done())
                or time.monotonic() - self.decision_tried < DECISION_RETRY_SECONDS):
            return

        async def load() -> None:
            await self._preload("decision")
            self.decision_tried = time.monotonic()

        self.decision_task = asyncio.create_task(load())

    async def decide(self, spec: DecisionSpec) -> dict[str, Any]:
        """Answer at once, past the job queue; a model that is not there is an error, no wait."""
        self.require_ready()
        began = time.monotonic()
        try:
            answers = await self.native_call("decision", self.facade.decide, spec.situation,
                                             spec.questions, began + DECISION_SECONDS)
        except DecisionInputError as exc:
            error = ServiceError("INVALID_SPEC", "The situation and a question are too long "
                                                 "for the decision model.")
            cause: Exception = exc
        except TimeoutError as exc:
            error = ServiceError("DECISION_TIMEOUT", "The decision took too long.", 503)
            cause = exc
        except HostError as exc:
            error = ServiceError("DECISION_FAILED", "The decision model gave no usable answer.",
                                 503)
            cause = exc
        except AdmissionError as exc:
            if exc.code != "DECISION_NOT_READY":
                raise self.service_error(exc) from exc
            self.load_decisions()
            loading = self.decision_task is not None and not self.decision_task.done()
            entry = {} if loading else self.preloads.get("decision", {})
            error = _IntegrationError(exc.code, 503, {
                "state": "loading" if loading else entry.get("state", "not loaded"),
                "reason": entry.get("reason")}, retryable=True)
            cause = exc
        else:
            elapsed = round((time.monotonic() - began) * 1000, 1)
            service_log.record(log, "decide", ms=elapsed, questions=len(spec.questions))
            return {"service_instance_id": self.instance_id,
                    "protocol_version": PROTOCOL_VERSION, "answers": answers,
                    "milliseconds": elapsed}
        service_log.record(log, "decide_failed", error=error.code)
        raise error from cause

    def _new_scheduler(self) -> Scheduler:
        """The job scheduler over the facade's admission; its thread starts separately."""
        if self.scheduler is None:
            def post(callback: Callable[..., Any], *args: Any) -> None:
                self.loop.call_soon_threadsafe(callback, *args)

            self.scheduler = Scheduler(
                roles=ROLES,
                admit=lambda role, reserve, protected, keep: self.facade.admit(
                    role, reserve=reserve, protected=protected, keep=keep),
                prepare=lambda role: self.facade.prepare(role),
                start=self._scheduled,
                fail=lambda entry, error: post(self._rejected, entry.key, error),
                changed=lambda entry: post(self._phase, entry.key, entry.phase,
                                           dict(entry.wait) if entry.wait else None),
                warm=self._warm,
                ahead=lambda role, reserve, protected: (
                    None if self.facade.loaded(role) else self.facade.admit(
                        role, reserve=reserve, protected=protected or (),
                        preload=protected is None)),
                preempt=self._preempt,
                idle=lambda: self.facade.regrow(),
                parallel=self._parallel,
                places=self.peers.places,
                here=lambda role: self._pipeline(role) is not None,
                price=lambda role: self.facade.price(role),
            )
        return self.scheduler

    def _peers_changed(self) -> None:
        if self.scheduler is not None:
            self.scheduler.wake()

    def _pipeline(self, role: str) -> str | None:
        """This PC's own pipeline of ``role``; ``None``: it has none."""
        pipeline = self.facade.resolved.selections.get(role) if self.facade else None
        return pipeline.id if pipeline is not None else None

    async def open_multiplayer(self, create: Callable[[], Host | Guest]) -> dict[str, Any]:
        """Host or join a game (``create`` blocks until the connection stands)."""
        if self._stopping():
            raise ServiceError("NOT_READY", "The service is draining.", 503)
        await self.close_multiplayer()
        line = await self.native_call("peers", create)
        if self._stopping() or self.multiplayer is not None:
            await self.native_call("peers", line.close)
            raise ServiceError("CONFLICT", "Another connection was made meanwhile.", 409)
        self.multiplayer = line
        return line.describe()

    async def close_multiplayer(self) -> None:
        line, self.multiplayer = self.multiplayer, None
        if line is not None:
            await self.native_call("peers", line.close)

    def announce(self, identifier: str, spec: PlanSpec) -> dict[str, Any]:
        """Add a plan or correct it: the scheduler then knows what is coming."""
        plan = self.plans.get(identifier)
        if plan is None:
            if len(self.plans) >= PLANS_LIMIT:
                raise ServiceError("RESOURCE_BUSY", "Too many plans.", 429)
            plan = self.plans[identifier] = _Plan()
        plan.touched = time.monotonic()
        keys = {task.ref: f"{identifier}/{task.ref}" for task in spec.tasks}
        done = {f"{identifier}/{ref}" for ref in spec.done}
        self._new_scheduler().announce([Task(
            keys[task.ref],
            SUBJECT_ROLES[task.subject] if task.subject else KIND_ROLES[task.kind],
            task.priority, frozenset(f"{identifier}/{ref}" for ref in task.after), task.jobs)
            for task in spec.tasks], done)
        plan.tasks = (plan.tasks | set(keys.values())) - done
        if not plan.tasks:
            del self.plans[identifier]
        return {"plan_id": identifier, "open": len(plan.tasks)}

    def forget_plan(self, identifier: str) -> None:
        plan = self.plans.pop(identifier, None)
        if plan is not None:
            self._new_scheduler().announce([], plan.tasks)

    def _price(self, role: str) -> float | None:
        price = getattr(self.facade, "price", None) if self._pipeline(role) else None
        return round(price(role), 1) if callable(price) else None

    def _parallel(self, role: str) -> int:
        """Jobs of ``role`` that run at once (its selected pipeline's ``parallel_jobs``)."""
        pipeline = self.facade.resolved.selections.get(role) if self.facade else None
        return pipeline.parallel_jobs if pipeline is not None else 1

    def start_scheduler(self) -> Scheduler:
        """Start admitting queued jobs (after startup; requires the event loop)."""
        scheduler = self._new_scheduler()
        scheduler.start()
        return scheduler

    def _load_profile(self) -> dict[str, Any]:
        from orchestrator.orchestrator import ModelOrchestrator

        root = self.config.store_root or model_store_dir()
        if self.store_lock is None:
            self.store_lock = StoreWriterLock(root)
        self.store_lock.acquire()
        self.model_store = ModelStore(root)
        self.facade = ModelOrchestrator(
            self.config.config_path, config=self.config.orchestrator_config,
            store=self.model_store,
            catalog=Catalog.default(self.config.model_catalog),
            runtimes=RuntimeCatalog.default(self.config.runtime_config),
        )
        # start resolves configuration and enqueues prefetch, never warms hosts.
        self.facade.start()
        # Shutdown may have started before the facade was constructed.
        if self.state == "draining":
            self._request_provisioning_stop()
        diagnostics = {"probe": self.facade.report.to_dict(), "planned": {}, "actual": {}}
        for capability, pipeline in self.facade.resolved.selections.items():
            diagnostics["planned"][ROLE_KEYS.get(capability, capability)] = {
                "pipeline_id": pipeline.id}
        return diagnostics

    def _set_diagnostics(self, diagnostics: dict[str, Any]) -> None:
        self.diagnostics = diagnostics

    @staticmethod
    def service_error(exc: Exception, *, startup: bool = False) -> ServiceError:
        if isinstance(exc, ServiceError):
            return exc
        # Only typed configuration/resource failures cross this boundary. Native
        # exceptions may contain credentials, prompts or filesystem paths.
        from orchestrator.errors import OrchestratorError
        from orchestrator.provisioning import ProvisioningFailed

        if isinstance(exc, (ConfigurationError, OrchestratorError, ProvisioningFailed)):
            source = exc.error if isinstance(exc, ProvisioningFailed) else exc
            code = getattr(source, "code", "INVALID_CONFIG" if startup else "HOST_FAILED")
            if (isinstance(code, str) and 0 < len(code) <= 80
                    and all(c in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_" for c in code)):
                details = {}
                for name in ("capability", "asset_id", "required_bytes", "free_bytes", "reclaimable_bytes",
                             "required_gib", "available_gib", "resource", "reasons"):
                    value = getattr(source, name, None)
                    if value is not None:
                        details[name] = value
                try:
                    encode(details, 8192)
                except ServiceError:
                    details = {}
                return _IntegrationError(code, 503 if not startup else 422, details,
                                         retryable=getattr(source, "retryable", False) is True)
        return ServiceError("STARTUP_FAILED" if startup else "HOST_FAILED",
                            "Local orchestrator failed.", 503 if startup else 500)

    async def load_profile(self) -> None:
        native = self.native_call("control", self._load_profile)
        try:
            diagnostics = await asyncio.shield(native)
            self.diagnostics = diagnostics
            if self.state == "starting":
                self.start_scheduler()
                self.state = "ready"
                self.mark("ready")
                if self.facade.config.provisioning.preload:
                    self.load_decisions()
                    self.preload_task = asyncio.create_task(self.preload_all())
        except Exception as exc:
            error = self.service_error(exc, startup=True)
            self.startup_error = error.body()["error"]
            if self.state == "starting":
                self.state = "failed"
            log.error("Service startup failed: %s", error.code)
            try:
                await self.release_ownership()
            except Exception:
                log.error("Startup rollback failed; store ownership retained")
        except asyncio.CancelledError:
            # The Python task is cancellable, the native loader is not. Keep an
            # accounted continuation rather than unloading underneath it.
            async def rollback() -> None:
                try:
                    await native
                except Exception:
                    pass
                await self.release_ownership()

            self.state = "draining"
            self.startup_task = asyncio.create_task(rollback())
            raise

    def capabilities(self) -> dict[str, Any]:
        # Snapshot-only API: the orchestrator must not probe or touch disk here.
        snapshot = self.facade.capabilities() if self.state == "ready" else {}
        # Provisioning adapters can retain native exception prose (paths/URLs).
        # Copy before redacting so diagnostics never mutate the facade snapshot.
        def public_snapshot(value: Any) -> Any:
            if isinstance(value, dict):
                return {key: ("Configured dependency could not complete."
                              if key == "message" else public_snapshot(item))
                        for key, item in value.items()}
            if isinstance(value, (list, tuple)):
                return [public_snapshot(item) for item in value]
            return value

        snapshot = public_snapshot(snapshot)
        states = snapshot.get("capabilities", {})
        kinds: dict[str, Any] = {}
        for kind, capability in (("text", "agentic"), ("tts", "tts"), ("stt", "stt"),
                                 ("decision", "decision"),
                                 ("image", "image"), ("object_3d", "object_3d"),
                                 ("image_to_3d", "image_to_3d"), ("animate_3d", "animation")):
            diagnostic = states.get(capability, {})
            host = getattr(self.facade, kind, None) if self.state == "ready" else None
            loaded = bool(host is not None and getattr(host, "loaded_model_id", None))
            if kind in (*VISUAL_KINDS, "object_3d"):
                # The facade reports whether the visual host is loaded (a resident
                # worker whose process lives); availability is checked by
                # provisioning, never on this event loop.
                loaded = diagnostic.get("loaded") is True
                if diagnostic.get("reasons"):
                    diagnostic = {**diagnostic, "reasons": [
                        "Cached visual deployment is missing or invalid; check local deployment metadata."
                    ]}
            kinds[kind] = {
                "state": "queued" if self.state == "starting" else (
                    "unsupported"),
                "loaded": loaded, "warm": loaded, "slots": self._parallel(capability),
                "price": self._price(capability),
                **self.diagnostics["planned"].get(kind, {}),
                **diagnostic, **self.diagnostics["actual"].get(kind, {}),
            }
        # One job kind, two subjects: each reports the pipeline that makes it.
        kinds["image_to_3d"] = {"subjects": {"living": kinds["image_to_3d"],
                                             "object": kinds.pop("object_3d")}}
        return {
            "service_instance_id": self.instance_id, "protocol_version": PROTOCOL_VERSION,
            "state": self.state, "cached_only": False, "portfolio_revision": 1,
            "config": self.facade.config.to_dict() if self.state == "ready" else None,
            "resolved": self.facade.resolved.to_dict() if self.state == "ready" else None,
            "provisioning": snapshot.get("provisioning", {}),
            "startup": {"timeline": list(self.timeline),
                        "preload": {name: dict(entry) for name, entry in self.preloads.items()}},
            "kinds": kinds, **self.diagnostics,
            "limits": {
                "sessions": SESSIONS_LIMIT, "queued_active_jobs": ACTIVE_LIMIT,
                "retained_jobs": RETAINED_LIMIT, "batch_jobs": BATCH_LIMIT,
                "json_bytes": JSON_LIMIT, "tool_bytes": TOOL_LIMIT,
                "pcm_upload_bytes": PCM_LIMIT, "artifact_bytes": ARTIFACT_LIMIT,
                "visual_upload_bytes": VISUAL_LIMIT,
                "artifact_count": 256, "ttl_seconds": TTL_SECONDS,
                "situation_characters": SITUATION_LIMIT,
                "decision_questions": DECISION_QUESTIONS_LIMIT,
                "max_tokens": MAX_TOKENS_LIMIT, "tts_characters": 300, "tts_seconds": 20,
            },
            "pcm": {"format": "pcm_s16le", "channels": 1, "input_sample_rate": 16000},
            "features": {"client_tools": True, "response_schema": True,
                         "binary_websocket": False, "history": False,
                         "delivery_reconciliation": False, "provisioning": True,
                         "joint_resource_admission": True, "job_graphs": True,
                         "resident_visual_workers": True},
            "priorities": list(PRIORITIES),
            "peers": self.peers.describe(),
            "startup_error": self.startup_error,
            # Loaded/active roles, evictions and each resident worker's self-measured
            # memory and load count: lock-protected copies, no probing.
            "residency": (self.facade.residency()
                          if self.state == "ready" and callable(
                              getattr(self.facade, "residency", None)) else None),
        }

    def friend_view(self) -> dict[str, Any]:
        """The capabilities for another PC: what it can do. Of the machine it may see only
        the memory and the models (``friend_inspection``)."""
        full = self.capabilities()
        private = ("reasons", "error", "message")
        def public(entry: dict[str, Any]) -> dict[str, Any]:
            if "subjects" in entry:
                return {"subjects": {k: public(v) for k, v in entry["subjects"].items()}}
            return {k: v for k, v in entry.items() if k not in private}
        return {"service_instance_id": self.instance_id, "protocol_version": PROTOCOL_VERSION,
                "state": self.state, "probe": {},
                "kinds": {kind: public(entry) for kind, entry in full["kinds"].items()}}

    # -- inspection (inspector.py) ---------------------------------------------------

    def machine(self) -> dict[str, Any] | None:
        """This PC's memory and loaded models (blocking); ``None`` until it is ready."""
        with self._machine_lock:
            taken, machine = self._machine
            if time.monotonic() - taken >= MACHINE_SECONDS:
                look = getattr(self.facade, "inspection", None) if self.state == "ready" else None
                machine = look() if callable(look) else None
                self._machine = (time.monotonic(), machine)
            return machine

    def friend_inspection(self) -> dict[str, Any]:
        """What the other PCs of a game may see (blocking): sizes, models and how many jobs
        each runs, never what the jobs are about."""
        machine = self.machine()
        running: dict[str, int] = {}
        for job in list(self.jobs.values()):
            if job.place is None and _at_work(job):
                running[job.role] = running.get(job.role, 0) + 1
        return {"service_instance_id": self.instance_id, "protocol_version": PROTOCOL_VERSION,
                "state": self.state, "machine": machine, "running": running}

    async def inspection(self) -> dict[str, Any]:
        """This PC, the connected ones, and the queue from the next job to the last one,
        followed by what runs."""
        scheduler, line, peers = self.scheduler, self.multiplayer, self.peers.places()
        own = self.native_call("inspection", self.friend_inspection)
        outlook = (self.native_call("inspection", scheduler.outlook)
                   if scheduler is not None else None)
        looks = [(peer.name, "friend", peer.inspection) for peer in peers]
        if isinstance(line, Guest):
            looks.append(("Host", "host", line.inspection))
        seen = await asyncio.gather(*(self.native_call("inspection", look)
                                      for _, _, look in looks))
        view = {**await own, "places": [
            {"name": name, "kind": kind, "reachable": answer is not None,
             "machine": (answer or {}).get("machine"), "running": (answer or {}).get("running", {})}
            for (name, kind, _), answer in zip(looks, seen, strict=True)]}
        queue = await outlook if outlook is not None else []
        now = time.monotonic()

        def entry(job: _Job, expected: str | None) -> dict[str, Any]:
            queued = job.state == "queued"
            return {"id": job.id, "kind": job.spec.kind, "role": job.role,
                    "priority": job.spec.priority, "state": "queued" if queued else "running",
                    "stopping": job.state in TERMINAL, "from_friend": job.from_friend,
                    "loading": not queued and job.ready_at is None,
                    "place": expected if queued else job.place,
                    "seconds": round(now - (job.queued_at if queued else
                                            job.started_at or now), 1),
                    "wait": job.wait if queued else None,
                    "ref": job.spec.ref, "task": job.spec.task,
                    "conversation": job.spec.conversation_id,
                    "spoken": (job.spec.text or "")[:80] if job.spec.kind == "tts" else None}

        waiting = [entry(job, place) for key, place in queue
                   if (job := self.jobs.get(key)) is not None and job.state == "queued"]
        running = sorted((job for job in self.jobs.values() if _at_work(job)),
                         key=lambda job: -(job.started_at or now))
        return {**view, "jobs": [*waiting, *(entry(job, None) for job in running)]}

    def visual_availability(self) -> dict[str, dict[str, Any]]:
        """Visual capability entries by role key (objects: ``object_3d``)."""
        kinds = self.capabilities()["kinds"]
        subjects = kinds["image_to_3d"]["subjects"]
        return {"image": kinds["image"], "object_3d": subjects["object"],
                "image_to_3d": subjects["living"], "animate_3d": kinds["animate_3d"]}

    def require_ready(self) -> None:
        if self.state != "ready":
            raise ServiceError("NOT_READY", "Startup configuration is not resolved.", 503)

    def get_session(self, identifier: str) -> _Session:
        session = self.sessions.get(uuid_string(identifier))
        if session is None:
            raise ServiceError("SESSION_NOT_FOUND", "Unknown or expired session.", 404)
        return session

    def get_job(self, identifier: str) -> _Job:
        job = self.jobs.get(uuid_string(identifier))
        if job is None:
            raise ServiceError("JOB_NOT_FOUND", "Unknown or expired job.", 404)
        return job

    def touch(self, *identifiers: str) -> None:
        """A client asked about these jobs: they, their batches and their inputs are wanted."""
        pending, seen = list(identifiers), set()
        while pending:
            identifier = pending.pop()
            job = self.jobs.get(identifier)
            if job is None or identifier in seen:
                continue
            seen.add(identifier)
            job.asked_at = time.monotonic()
            pending.extend(filter(None, (*job.depends_on, job.input_job)))
            if job.batch_id in self.batches:
                pending.extend(self.batches[job.batch_id].job_ids)

    def job_snapshot(self, job: _Job, **changes: Any) -> dict[str, Any]:
        """Canonical bounded representation for all REST and state events."""
        snapshot = {
            "v": PROTOCOL_VERSION, "protocol_version": PROTOCOL_VERSION,
            "service_instance_id": self.instance_id, **job.snapshot(),
            "selected_model": self.diagnostics["actual"].get(job.key)
            or self.diagnostics["planned"].get(job.key),
        }
        snapshot.update(changes)
        encode(snapshot)
        return snapshot

    def validate_success(self, job: _Job, result: Any) -> None:
        snapshot = self.job_snapshot(
            job, result=result, state="succeeded", host_pending=False,
            revision=job.revision + 2,
        )
        # State event budgets apply even without a currently attached socket.
        session = self.sessions.get(job.spec.session_id or "")
        if session:
            connection = _Connection(self, session, None)
            encode(connection.envelope("job.state", snapshot, job, 2**64 - 1))
            if job.spec.streaming:
                encode(connection.envelope("text.end", {"text": result["text"]},
                                           job, 2**64 - 1))

    def prune(self) -> None:
        now = time.monotonic()
        for identifier, artifact in list(self.artifacts.items()):
            if now - artifact.created >= TTL_SECONDS:
                self.artifact_bytes -= len(artifact.pcm)
                del self.artifacts[identifier]
        def expired(job: _Job) -> bool:
            return (not job.host_pending and job.completed is not None
                    and now - job.completed >= TTL_SECONDS)

        # A batch expires as a unit: every member stays until all of them have expired,
        # so its snapshot always lists every job of a running graph.
        held = {identifier for batch in self.batches.values()
                if not all(identifier not in self.jobs or expired(self.jobs[identifier])
                           for identifier in batch.job_ids)
                for identifier in batch.job_ids}
        for identifier, job in list(self.jobs.items()):
            if identifier not in held and expired(job):
                del self.jobs[identifier]
                if job.spec.idempotency_key:
                    self.idempotency.pop((job.spec.session_id, job.spec.idempotency_key), None)
        for identifier, batch in list(self.batches.items()):
            if not any(job_id in self.jobs for job_id in batch.job_ids):
                del self.batches[identifier]
                if batch.idempotency_key:
                    self.batch_idempotency.pop(batch.idempotency_key, None)

    def publish(self, pcm: bytes, sample_rate: int) -> dict[str, Any]:
        self.prune()
        self.check_artifact_quota(len(pcm))
        identifier = str(uuid4())
        artifact = _Artifact(pcm, sample_rate)
        self.artifacts[identifier] = artifact
        self.artifact_bytes += len(pcm)
        return {"artifact_id": identifier, "sample_rate": sample_rate,
                "sample_count": len(pcm) // 2, "sha256": artifact.sha256}

    def check_artifact_quota(self, additional: int, *, new_artifact: bool = True) -> None:
        input_bytes = sum(len(job.input_pcm or b"") + len(job.input_visual or b"")
                          + sum(len(image or b"") for image in job.input_images or ())
                          for job in self.jobs.values())
        if ((new_artifact and len(self.artifacts) >= 256)
            or self.artifact_bytes + input_bytes + additional > ARTIFACT_LIMIT):
            raise ServiceError("RESOURCE_EXHAUSTED", "Artifact quota exhausted.", 429)

    @staticmethod
    def validate_visual(data: bytes, media_type: str) -> None:
        if not data or len(data) > VISUAL_LIMIT:
            raise ServiceError("INVALID_ARTIFACT", "Visual payload exceeds its bounds.")
        from orchestrator.visual import validate_visual

        try:
            if media_type == "image/jpeg":  # Image input for vision text models only.
                if inspect_image(data).media_type != media_type:
                    raise ValueError("JPEG upload is not a JPEG")
                return
            validate_visual(data, media_type)
        except Exception as exc:
            raise ServiceError("INVALID_ARTIFACT", "Invalid visual container.") from exc

    def publish_visual(self, data: bytes, media_type: str) -> dict[str, Any]:
        self.validate_visual(data, media_type)
        self.prune()
        self.check_artifact_quota(len(data))
        identifier = str(uuid4())
        artifact = _Artifact(data, 0, media_type=media_type)
        self.artifacts[identifier] = artifact
        self.artifact_bytes += len(data)
        return {"artifact_id": identifier, "media_type": media_type,
                "byte_length": len(data), "sha256": artifact.sha256}

    def submit(self, spec: JobSpec) -> _Job:
        self.require_ready()
        self.prune()
        if spec.ref is not None:
            raise ServiceError("INVALID_SPEC", "Refs are only valid inside a batch.")
        fingerprint = hashlib.sha256(encode(asdict(spec))).hexdigest()
        if spec.idempotency_key:
            identifier = self.idempotency.get((spec.session_id, spec.idempotency_key))
            if identifier:
                prior = self.jobs[identifier]
                if prior.request_hash != fingerprint:
                    raise ServiceError(
                        "IDEMPOTENCY_CONFLICT", "Key was used for another request.", 409,
                    )
                return prior
        self._check_quota(1)
        job = self._prepare(spec, fingerprint, {}, None)
        self._register(job)
        return job

    def submit_batch(self, batch: BatchSpec) -> _Batch:
        """All-or-nothing: every job is validated before any is queued."""
        self.require_ready()
        self.prune()
        fingerprint = hashlib.sha256(encode([asdict(spec) for spec in batch.jobs])).hexdigest()
        if batch.idempotency_key:
            identifier = self.batch_idempotency.get(batch.idempotency_key)
            if identifier:
                prior = self.batches[identifier]
                if prior.request_hash != fingerprint:
                    raise ServiceError(
                        "IDEMPOTENCY_CONFLICT", "Key was used for another request.", 409,
                    )
                return prior
        self._check_quota(len(batch.jobs))
        batch_id = str(uuid4())
        refs: dict[str, _Job] = {}
        prepared: list[_Job] = []
        for spec in batch.jobs:
            job = self._prepare(spec, hashlib.sha256(encode(asdict(spec))).hexdigest(),
                                refs, batch_id)
            refs[spec.ref or ""] = job
            prepared.append(job)
        visual_input = sum(len(job.input_visual or b"") for job in prepared)
        self.check_artifact_quota(visual_input, new_artifact=False)
        record = _Batch(batch_id, tuple(job.id for job in prepared), fingerprint,
                        batch.idempotency_key)
        registered: list[_Job] = []
        try:
            for job in prepared:
                self._register(job)
                registered.append(job)
        except ServiceError:
            for job in registered:  # All or nothing.
                self.cancel_job(job)
                self.jobs.pop(job.id, None)
            raise
        self.batches[batch_id] = record
        if batch.idempotency_key:
            self.batch_idempotency[batch.idempotency_key] = batch_id
        return record

    def _check_quota(self, count: int) -> None:
        active = sum(j.state not in TERMINAL or j.host_pending for j in self.jobs.values())
        if active + count > ACTIVE_LIMIT or len(self.jobs) + count > RETAINED_LIMIT:
            raise ServiceError("RESOURCE_BUSY", "Job admission quota exhausted.", 429)

    def _reference(self, reference: str, refs: dict[str, _Job]) -> _Job:
        job = refs.get(reference) or self.jobs.get(reference)
        if job is None:
            raise ServiceError("JOB_NOT_FOUND", "Unknown or expired dependency.", 404)
        if job.state in ("failed", "cancelled"):
            raise ServiceError("DEPENDENCY_FAILED", "A dependency already failed.", 409)
        return job

    def _prepare(self, spec: JobSpec, fingerprint: str, refs: dict[str, _Job],
                 batch_id: str | None) -> _Job:
        """Validate one job against current state; nothing is registered or queued."""
        visual = spec.kind in VISUAL_KINDS
        capability = self.capabilities()["kinds"][spec.kind]
        if spec.kind == "image_to_3d":
            capability = capability["subjects"][spec.subject]
        role = SUBJECT_ROLES[spec.subject] if spec.subject else KIND_ROLES[spec.kind]
        if (capability["state"] in ("unsupported", "disabled", "unavailable")
                and (spec.local_only or not self.peers.offers(role))):
            raise ServiceError("UNSUPPORTED_KIND", "Capability is not enabled.")
        if (spec.image_parts() and capability.get("vision") is not True
                and (spec.local_only or not self.peers.offers(role))):
            raise ServiceError("VISION_UNSUPPORTED", "The agentic model cannot see images.")
        session = self.get_session(spec.session_id) if spec.session_id else None
        if spec.json_schema is not None and session and session.tools:
            raise ServiceError("INVALID_SPEC", "Tools and response schemas cannot be combined.")
        if spec.turn_id and session is None:
            raise ServiceError("INVALID_SPEC", "Turn IDs require a session.")
        connection = session.connection if session else None
        if (spec.streaming or (spec.kind == "text" and session and session.permitted_tools)) and (
                connection is None or not connection.accepted or connection.closed):
            raise ServiceError("SOCKET_REQUIRED", "An attached negotiated socket is required.", 409)
        if session and any(j.spec.session_id == session.id and j.state not in TERMINAL
                           for j in self.jobs.values()):
            raise ServiceError("SESSION_BUSY", "Only one active job per session is permitted.", 409)
        depends_on = tuple(dict.fromkeys(self._reference(ref, refs).id
                                         for ref in spec.depends_on))
        pcm = None
        visual_input = None
        input_job = None
        if spec.input_job is not None:
            source = self._reference(spec.input_job, refs)
            if source.spec.kind != INPUT_KINDS.get(spec.kind):
                raise ServiceError("INVALID_SPEC", "input_job has the wrong kind for this job.")
            if spec.kind == "animate_3d" and source.spec.subject != "living":
                raise ServiceError("INVALID_SPEC", "Only a living subject's model can be animated.")
            input_job = source.id
            if input_job in depends_on:
                raise ServiceError("INVALID_SPEC", "input_job is already a dependency.")
            if source.state == "succeeded":
                artifact = self.artifacts.get(source.result["artifact_id"])
                if artifact is None:
                    raise ServiceError("ARTIFACT_NOT_FOUND", "Input job output expired.", 404)
                visual_input = memoryview(artifact.pcm).tobytes()
        if spec.input_artifact_id:
            artifact = self.artifacts.get(spec.input_artifact_id)
            if artifact is None:
                raise ServiceError("ARTIFACT_NOT_FOUND", "Unknown or consumed artifact.", 404)
            if visual:
                expected = "image/png" if spec.kind == "image_to_3d" else "model/gltf-binary"
                if artifact.media_type != expected:
                    raise ServiceError("INVALID_SPEC", "Visual input has the wrong media type.")
                self.validate_visual(artifact.pcm, expected)
                self.check_artifact_quota(len(artifact.pcm), new_artifact=False)
                visual_input = memoryview(artifact.pcm).tobytes()
            else:
                if (artifact.media_type != "application/octet-stream"
                        or artifact.sample_rate != 16000 or len(artifact.pcm) > PCM_LIMIT):
                    raise ServiceError("INVALID_SPEC", "STT requires bounded 16 kHz PCM input.")
                pcm = artifact.pcm
        images, image_jobs = self._input_images(spec, refs)
        depends_on = tuple(dict.fromkeys((*depends_on, *filter(None, image_jobs))))
        return _Job(str(uuid4()), spec, fingerprint, input_pcm=pcm, input_visual=visual_input,
                    input_images=images, image_jobs=image_jobs,
                    batch_id=batch_id, depends_on=depends_on, input_job=input_job)

    def _input_images(self, spec: JobSpec, refs: dict[str, _Job],
                      ) -> tuple[list[bytes | None] | None, tuple[str | None, ...]]:
        """Copy the bytes of a text job's image parts; image jobs not yet done deliver later.

        An ``artifact_id`` part needs an uploaded PNG/JPEG; a ``job`` part an image
        job (an implicit dependency). Bytes are copied, so the caller may release
        its upload once the job is admitted.
        """
        parts = spec.image_parts()
        if not parts:
            return None, ()
        images: list[bytes | None] = []
        jobs: list[str | None] = []
        for part in parts:
            if "artifact_id" in part:
                artifact = self.artifacts.get(part["artifact_id"])
                if artifact is None:
                    raise ServiceError("ARTIFACT_NOT_FOUND", "Unknown or expired artifact.", 404)
                if artifact.media_type not in IMAGE_MEDIA_TYPES:
                    raise ServiceError("INVALID_IMAGE", "Image parts need a PNG or JPEG artifact.")
                images.append(memoryview(artifact.pcm).tobytes())
                jobs.append(None)
                continue
            source = self._reference(part["job"], refs)
            if source.spec.kind != "image":
                raise ServiceError("INVALID_SPEC", "An image part's job must be an image job.")
            if source.state == "succeeded":
                artifact = self.artifacts.get(source.result["artifact_id"])
                if artifact is None:
                    raise ServiceError("ARTIFACT_NOT_FOUND", "Image job output expired.", 404)
                images.append(memoryview(artifact.pcm).tobytes())
                jobs.append(None)
            else:
                images.append(None)
                jobs.append(source.id)
        total = sum(len(image or b"") for image in images)
        if total > IMAGES_BYTES_LIMIT:
            raise ServiceError("INVALID_IMAGE", "Images exceed the per-request byte limit.")
        self.check_artifact_quota(total, new_artifact=False)
        return images, tuple(jobs)

    def _register(self, job: _Job, pending_refs: dict[str, _Job] | None = None) -> None:
        spec = job.spec
        known = {**self.jobs, **(pending_refs or {})}
        pending = [identifier for identifier in (
            *job.depends_on, *((job.input_job,) if job.input_job else ()))
            if known[identifier].state not in TERMINAL]
        try:
            # Scheduler first: a dependency it already withdrew (failed a moment ago)
            # refuses the job before anything is registered.
            entry = self._new_scheduler().submit(
                job.id, job.role, spec.priority, pending, group=spec.conversation_id,
                local_only=spec.local_only, task=spec.task)
            plan = self.plans.get((spec.task or "").partition("/")[0])
            if plan is not None:
                plan.touched = time.monotonic()
        except ValueError as exc:
            raise ServiceError("DEPENDENCY_FAILED", "A dependency already failed.", 409) from exc
        self.jobs[job.id] = job
        if spec.idempotency_key:
            self.idempotency[(spec.session_id, spec.idempotency_key)] = job.id
        if spec.input_artifact_id and spec.kind == "stt":
            consumed = self.artifacts.pop(spec.input_artifact_id)
            self.artifact_bytes -= len(consumed.pcm)
        job.phase = entry.phase
        if pending:
            job.wait = {"reason": "dependency", "jobs": sorted(pending)}
        service_log.record(log, "queued", job=job.id[:8], ref=spec.ref, role=job.key,
                        kind=spec.kind, priority=spec.priority)

    def batch_snapshot(self, batch: _Batch) -> dict[str, Any]:
        jobs = [self.jobs[identifier] for identifier in batch.job_ids
                if identifier in self.jobs]
        states = [job.state for job in jobs]
        phases = {phase: 0 for phase in ("queued", "waiting_dependency", "waiting_resources",
                                         "running")}
        for job in jobs:
            phase = job.phase if job.state == "queued" else job.state
            if phase in phases:
                phases[phase] += 1
            elif phase == "waiting_tool":
                phases["running"] += 1
        if any(state not in TERMINAL for state in states):
            state = "active"
        elif states and all(state == "succeeded" for state in states):
            state = "succeeded"
        elif "failed" in states:
            state = "failed"
        else:
            state = "cancelled"
        snapshot = {
            "v": PROTOCOL_VERSION, "protocol_version": PROTOCOL_VERSION,
            "service_instance_id": self.instance_id, "batch_id": batch.id,
            "state": state, "revision": sum(job.revision for job in jobs),
            "total": len(batch.job_ids), "done": sum(s in TERMINAL for s in states),
            "succeeded": states.count("succeeded"), "failed": states.count("failed"),
            "cancelled": states.count("cancelled"), "phases": phases,
            "jobs": [{"job_id": job.id, "ref": job.spec.ref, "kind": job.spec.kind,
                      "priority": job.spec.priority, "state": job.state,
                      "phase": job.phase if job.state == "queued" else job.state,
                      "wait": job.wait if job.state == "queued" else None,
                      "revision": job.revision} for job in jobs],
        }
        encode(snapshot)
        return snapshot

    def raise_batch_priority(self, batch: _Batch, priority: str) -> None:
        """Raise every unfinished job of the batch to ``priority`` (never lowers)."""
        if priority not in PRIORITIES:
            raise ServiceError("INVALID_SPEC", "Priority must be interactive, blocking or "
                                               "background.")
        scheduler = self._new_scheduler()
        for identifier in batch.job_ids:
            job = self.jobs.get(identifier)
            if job is None or job.state in TERMINAL:
                continue
            if PRIORITIES.index(priority) < PRIORITIES.index(job.spec.priority):
                scheduler.raise_priority(job.id, priority)
                job.spec = replace(job.spec, priority=priority)
                job.revision += 1

    def cancel_batch(self, batch: _Batch) -> None:
        for identifier in batch.job_ids:
            job = self.jobs.get(identifier)
            if job is not None:
                self.cancel_job(job)

    def cancel_job(self, job: _Job, *, deadline: bool = False) -> None:
        if job.state in TERMINAL:
            return
        job.cancel.set()
        if not job.host_pending:
            job.input_pcm = None
            job.input_visual = job.input_images = None
        job.state = "failed" if deadline else "cancelled"
        job.completed = time.monotonic()
        job.revision += 1
        job.error = ServiceError(
            "DEADLINE_EXCEEDED" if deadline else "CANCELLED",
            "Job deadline exceeded." if deadline else "Job was cancelled.", 409,
        ).body(job.id)["error"]
        self._record_end(job)
        session = self.sessions.get(job.spec.session_id or "")
        if session and session.connection:
            for pending in list(session.connection.pending.values()):
                if pending.job is job and not pending.future.done():
                    pending.future.set_exception(
                        ServiceError("CANCELLED", "Tool outcome is unknown.", 409),
                    )
        if self.scheduler is not None:
            for identifier in self.scheduler.cancel(job.id):
                self._cancel_dependent(identifier, job)

    def _cancel_dependent(self, identifier: str, cause: _Job) -> None:
        """Failure/cancellation propagates: a dependent never runs without its input."""
        job = self.jobs.get(identifier)
        if job is None or job.state in TERMINAL:
            return
        job.cancel.set()
        job.input_pcm = None
        job.input_visual = job.input_images = None
        job.state = "cancelled"
        job.completed = time.monotonic()
        job.revision += 1
        code = "DEPENDENCY_CANCELLED" if cause.state == "cancelled" else "DEPENDENCY_FAILED"
        job.error = _IntegrationError(code, 409, {"dependency_job_id": cause.id}).body(
            job.id)["error"]
        self._record_end(job)
        self._notify_soon(job)

    def _notify_soon(self, job: _Job) -> None:
        if job.spec.session_id and self.sessions.get(job.spec.session_id):
            task = asyncio.ensure_future(self.notify(job, "job.state", self.job_snapshot(job)))
            self.socket_cleanup.add(task)
            task.add_done_callback(self.socket_cleanup.discard)

    def disconnect(self, session: _Session, connection: _Connection) -> None:
        connection.closed = True
        for pending in list(connection.pending.values()):
            if not pending.future.done():
                pending.future.set_exception(
                    ServiceError("SOCKET_LOST", "Tool outcome is unknown.", 409),
                )
        if session.connection is connection:
            session.connection = None
            session.disconnected_at = time.monotonic()
            for job in self.jobs.values():
                if job.spec.session_id == session.id:
                    self.cancel_job(job)

    async def notify(self, job: _Job, event: str, payload: dict[str, Any]) -> None:
        session = self.sessions.get(job.spec.session_id or "")
        connection = session.connection if session else None
        if connection and not connection.closed and connection.accepted:
            try:
                await connection.emit(event, payload, job)
            except Exception:
                self.close_connection(connection)

    async def remote_tool(
        self, job: _Job, name: str, arguments: dict[str, Any], record: dict[str, Any],
    ) -> Any:
        if job.should_stop():
            raise ServiceError("CANCELLED", "Tool outcome is unknown.", 409)
        session = self.get_session(job.spec.session_id or "")
        connection = session.connection
        if connection is None or connection.closed or not connection.accepted:
            raise ServiceError("SOCKET_LOST", "Tool outcome is unknown.", 409)
        if connection.pending:
            raise ServiceError("RESOURCE_BUSY", "One pending tool per session.", 409)
        identifier = str(uuid4())
        record["dispatch_id"] = identifier
        # Allocation/emission failures already make dispatch uncertain; never
        # expose a server-rejected record carrying a dispatch UUID.
        record["outcome"] = "unknown"
        future = self.loop.create_future()
        connection.pending[identifier] = _PendingTool(job, future, record)
        job.state = "waiting_tool"
        job.revision += 1
        try:
            await connection.emit("job.state", self.job_snapshot(job), job)
            # Enqueueing is not proof of execution. Any dispatched attempt stays
            # unknown until an authenticated client result is received.
            await connection.emit("tool.call", {
                "call_id": identifier, "name": name, "arguments": arguments,
                "timeout_ms": job.spec.tool_timeout_ms,
            }, job)
            result = await asyncio.wait_for(
                future, min(job.spec.tool_timeout_ms / 1000,
                            max(0.001, job.deadline - time.monotonic())),
            )
            record["outcome"] = "completed"
            record["result"] = result
            if job.should_stop():
                raise ServiceError("CANCELLED", "Tool outcome is unknown.", 409)
            return self._tool_result_images(result)
        except asyncio.TimeoutError as exc:
            raise ServiceError("TOOL_TIMEOUT", "Tool outcome is unknown.", 409) from exc
        finally:
            connection.pending.pop(identifier, None)
            if future.done() and not future.cancelled():
                # Consume an exception even if disconnect occurred while the
                # tool.call enqueue was still backpressured.
                future.exception()
            if job.state not in TERMINAL:
                job.state = "running"
                job.revision += 1

    def _tool_result_images(self, result: Any) -> Any:
        """Resolve a client tool result's image parts to bytes for the host (event loop).

        A tool returns images as ``"images": [{"type": "image", "artifact_id": ...}]``
        (an uploaded PNG/JPEG, consumed here) or ``{"type": "image", "job": <id>}``
        (a succeeded image job's output). Anything unresolvable becomes a note the
        model reads; the host validates the bytes and the model's vision.
        """
        parts = tool_images(result)
        if not parts or not all(isinstance(part, dict) for part in parts):
            return result
        resolved: list[dict[str, Any]] = []
        for part in parts:
            artifact = None
            if part.keys() == {"type", "artifact_id"} and isinstance(part["artifact_id"], str):
                artifact = self.artifacts.pop(part["artifact_id"], None)
                if artifact is not None:
                    self.artifact_bytes -= len(artifact.pcm)
            elif part.keys() == {"type", "job"} and isinstance(part["job"], str):
                source = self.jobs.get(part["job"])
                if source is not None and source.spec.kind == "image" and source.state == "succeeded":
                    artifact = self.artifacts.get(source.result["artifact_id"])
            if (part.get("type") != "image" or artifact is None
                    or artifact.media_type not in IMAGE_MEDIA_TYPES):
                return {**result, "images": "omitted: unknown, expired or non-image reference"}
            resolved.append({"type": "image", "data": memoryview(artifact.pcm).tobytes()})
        return {**result, "images": resolved}

    @staticmethod
    def _host_messages(job: _Job) -> tuple[list[dict[str, Any]], list[Any]]:
        """The job's messages with image parts carrying their bytes, plus the images."""
        data = list(getattr(job, "input_images", None) or ())
        if any(image is None for image in data):
            raise ServiceError("ARTIFACT_NOT_FOUND", "An input image is unavailable.", 404)
        try:
            images = [inspect_image(image) for image in data]
        except ImageError as exc:
            raise ServiceError("INVALID_IMAGE", str(exc)) from None
        pending = iter(data)
        messages: list[dict[str, Any]] = []
        for message in job.spec.messages:
            content = message["content"]
            if isinstance(content, list):
                content = [{"type": "image", "data": next(pending)} if part["type"] == "image"
                           else dict(part) for part in content]
            messages.append({**message, "content": content})
        return messages, images

    def _emit_from_worker(self, job: _Job, text: str) -> None:
        if job.should_stop():
            return
        # Split UTF-8 deltas conservatively; model output is untrusted too.
        for offset in range(0, len(text), 2048):
            coroutine = self._stream_delta(job, text[offset:offset + 2048])
            future = asyncio.run_coroutine_threadsafe(coroutine, self.loop)
            try:
                future.result(timeout=min(5.1, max(0.01, job.deadline - time.monotonic())))
            except concurrent.futures.TimeoutError as exc:
                future.cancel()
                job.cancel.set()
                raise ServiceError("SLOW_CONSUMER", "Socket output stalled.", 409) from exc

    async def _stream_delta(self, job: _Job, text: str) -> None:
        if job.should_stop():
            return
        session = self.sessions.get(job.spec.session_id or "")
        connection = session.connection if session else None
        if connection is None:
            raise ServiceError("SOCKET_LOST", "Streaming socket disconnected.", 409)
        await connection.emit("text.delta", {"text": text}, job)

    def infer(self, job: _Job, ticket: Any) -> Any:
        """Run on the role's executor under the job's admission ticket (always released)."""
        try:
            if job.should_stop():
                return None
            if job.spec.kind in VISUAL_KINDS:
                return self._infer_visual(job, ticket)
            # The ticket keeps the admission reservation and load lease for the
            # entire inference, so no other job can unload this host meanwhile.
            with self.facade.admitted(ticket):
                if job.should_stop():
                    return None
                return self._infer_admitted(job)
        finally:
            ticket.release()

    def infer_away(self, job: _Job, ticket: Away) -> Any:
        """Run the job on the peer its ticket names (a thread of the peers' executor)."""
        if job.should_stop():
            return None
        spec = job.spec
        text = spec.kind == "text"
        is_ready = False
        size = 0

        def ready() -> None:
            nonlocal is_ready
            if not is_ready:
                is_ready = True
                ticket.on_loaded()

        def on_text(chunk: str) -> None:
            nonlocal size
            size += len(chunk.encode("utf-8"))
            if size > TEXT_OUTPUT_LIMIT:
                raise ServiceError("OUTPUT_LIMIT", "Generated text exceeds its byte limit.")
            if spec.streaming:
                self._emit_from_worker(job, chunk)

        return ticket.place.run(Work(
            spec, messages=self._host_messages(job)[0] if text else [],
            payload=job.input_visual, should_stop=job.should_stop, ready=ready,
            elsewhere=lambda: self.scheduler.elsewhere(job.id), on_text=on_text,
            registry=_RemoteRegistry(self, job) if text else None))

    def _infer_admitted(self, job: _Job) -> Any:
        """Record the serving host's facts, then run the text/speech inference."""
        host = getattr(self.facade, job.spec.kind)
        actual = {"model_id": host.loaded_model_id}
        if job.spec.kind == "tts":
            if self.config.speaker_id is not None:
                if self.config.speaker_id >= host.num_speakers:
                    raise ServiceError("INVALID_CONFIG", "Speaker ID is outside model range.")
                host.speaker_id = self.config.speaker_id
            actual.update(sample_rate=host.sample_rate, speaker_id=host.speaker_id)
        elif job.spec.kind == "stt":
            actual.update(sample_rate=host.sample_rate, partials=host.is_streaming)
        self.loop.call_soon_threadsafe(
            self.diagnostics["actual"].__setitem__, job.spec.kind, actual,
        )
        return self._infer(job)

    def _infer_visual(self, job: _Job, ticket: Any = None) -> tuple[bytes, str]:
        spec = job.spec
        media_type = "image/png" if spec.kind == "image" else "model/gltf-binary"
        with tempfile.TemporaryDirectory(prefix="echocradle-visual-") as directory:
            root = Path(directory)
            output = root / ("output.png" if spec.kind == "image" else "output.glb")
            if spec.kind == "image":
                self.facade.generate_image(
                    spec.text, output, seed=spec.seed, negative_prompt=spec.negative_prompt,
                    pose=spec.pose, frame=spec.frame,
                    should_stop=job.should_stop, ticket=ticket,
                )
            else:
                source = root / ("input.png" if spec.kind == "image_to_3d" else "input.glb")
                source.write_bytes(job.input_visual or b"")
                if spec.kind == "image_to_3d":
                    self.facade.generate_3d(source, output, seed=spec.seed,
                                            subject=spec.subject, should_stop=job.should_stop,
                                            ticket=ticket)
                else:
                    self.facade.animate_3d(source, output, seed=spec.seed,
                                           should_stop=job.should_stop, ticket=ticket)
            if job.should_stop():
                return b"", media_type
            # Bound the read, even if a native worker produced an oversized file.
            with output.open("rb") as handle:
                data = handle.read(VISUAL_LIMIT + 1)
            try:
                self.validate_visual(data, media_type)
            except ServiceError as exc:
                raise ServiceError("INVALID_OUTPUT", "Invalid visual output.", 500) from exc
            return data, media_type

    def _infer(self, job: _Job) -> Any:
        if job.should_stop():
            return None
        spec = job.spec
        if spec.kind in VISUAL_KINDS:
            return self._infer_visual(job)
        if spec.kind == "text":
            registry = _RemoteRegistry(self, job)
            tools = spec.tools if spec.tools is not None else registry.specs()
            messages, images = self._host_messages(job)
            if spec.text:
                messages.append({"role": "user", "content": spec.text})
            host = self.facade.text
            # The call's context window (default: the model's configured context)
            # must fit the model's max_context; the host grows n_ctx to cover it.
            try:
                window = host.context_window(spec.context_window)
            except ContextLimitError as exc:
                raise ServiceError("CONTEXT_LIMIT", f"Context window exceeds the model "
                                   f"maximum of {exc.maximum} tokens.") from None
            # Tokenize a conservative serialized prompt/schema budget before
            # inference; exact model chat-template accounting is a later host API.
            # /tokenize cannot see images: each counts its conservative estimate.
            serialized = encode({
                "messages": [{**message, "content": text_only(message["content"])}
                             for message in messages],
                "tools": tools, "json_schema": spec.json_schema,
            }).decode()
            try:
                image_tokens = host.image_tokens(images) if images else 0
            except ImageInputError as exc:
                raise ServiceError("VISION_UNSUPPORTED", "The agentic model cannot see "
                                   "images.") from exc
            # A reasoning call's thinking allowance comes on top of max_tokens (the
            # answer's budget), so prompt, thinking and answer must all fit.
            allowance = host.reasoning_allowance(spec.reasoning, spec.reasoning_budget)
            if (host.count_tokens(serialized) + image_tokens + allowance
                    + spec.max_tokens + 256 > window):
                raise ServiceError("CONTEXT_LIMIT", f"Prompt, reasoning allowance "
                                   f"({allowance}) and output exceed the {window}-token "
                                   f"context window.")
            options = {"max_tokens": spec.max_tokens, "temperature": spec.temperature,
                       "reasoning": spec.reasoning, "context_window": window,
                       "conversation_id": spec.conversation_id,
                       "reasoning_budget": spec.reasoning_budget}
            output_bytes = 0

            def on_text(chunk: str) -> None:
                nonlocal output_bytes
                output_bytes += len(chunk.encode("utf-8"))
                if output_bytes > TEXT_OUTPUT_LIMIT:
                    raise ServiceError("OUTPUT_LIMIT", "Generated text exceeds its byte limit.")
                if spec.streaming:
                    self._emit_from_worker(job, chunk)

            if spec.tools is not None:
                # One round of the caller's own agent loop: tool calls go back to the
                # caller unexecuted; it sends the next round with the whole history.
                result = host.chat_round(
                    messages, spec.tools, **options,
                    parallel_tool_calls=spec.parallel_tool_calls,
                    on_text=on_text, should_stop=job.should_stop,
                )
                if job.should_stop():
                    return None
                encode(result, JSON_LIMIT - 2048)
                self.validate_success(job, result)
                job.result = result
                return result
            if spec.json_schema is not None:
                from jsonschema import Draft202012Validator

                parts: list[str] = []
                size = 0
                for chunk in host.stream_chat(
                    messages, **options,
                    json_schema=spec.json_schema, should_stop=job.should_stop,
                ):
                    size += len(chunk.encode("utf-8"))
                    if size > TEXT_OUTPUT_LIMIT:
                        raise ServiceError("OUTPUT_LIMIT", "Generated JSON exceeds its byte limit.")
                    parts.append(chunk)
                    if spec.streaming:
                        self._emit_from_worker(job, chunk)
                if job.should_stop():
                    return None
                text = "".join(parts)
                data = decode_value(text, TEXT_OUTPUT_LIMIT)
                if any(error.validator not in TOLERATED_SCHEMA_RULES for error in
                       Draft202012Validator(spec.json_schema).iter_errors(data)):
                    raise ServiceError("INVALID_OUTPUT", "Model response failed its schema.")
                return {"text": text, "calls": []}
            try:
                text, calls = host.stream_chat_with_tools(
                    messages, registry, **options, max_rounds=spec.max_rounds,
                    on_text=on_text, should_stop=job.should_stop,
                )
            except Exception:
                # Preserve side-effect uncertainty even when the host aborts.
                partial = {"text": "", "calls": registry.calls}
                try:
                    self.validate_success(job, partial)
                except ServiceError:
                    pass
                else:
                    job.result = partial
                raise
            # The real host invokes synchronously and returns calls in invocation
            # order. Model IDs are only available after invoke returns; never
            # invent a model_call_id on the socket.
            # Records keep the wire result (image parts as references, not bytes).
            for call, record in zip(calls, registry.calls, strict=True):
                record.update(id=call.id)
            result = {"text": text, "calls": registry.calls}
            encode(result, JSON_LIMIT - 2048)
            self.validate_success(job, result)
            job.result = result
            return result
        import numpy as np

        if spec.kind == "tts":
            samples, rate = self.facade.tts.synthesize_samples(spec.text)
            rate = int(rate)
            audio = np.asarray(samples)
            if (rate <= 0 or rate > 192_000 or audio.ndim != 1
                    or len(audio) > rate * 20 or not np.isfinite(audio).all()):
                raise ServiceError("OUTPUT_LIMIT", "TTS output exceeds its format/duration limits.")
            pcm = np.rint(np.clip(audio, -1, 1) * 32767).astype("<i2").tobytes()
            return pcm, rate
        audio = np.frombuffer(job.input_pcm or b"", dtype="<i2").astype(np.float32) / 32768
        if self.facade.stt.is_streaming:
            def blocks() -> Any:
                for offset in range(0, len(audio), 1600):
                    if job.should_stop():
                        break
                    yield audio[offset:offset + 1600]

            text = self.facade.stt.transcribe_samples(blocks(), rate=16000)
        else:
            # transcribe_samples calls OnlineRecognizer-only APIs. Use the real
            # host's offline decoder directly, with no temporary WAV or fake host.
            text = self.facade.stt._transcribe_offline(audio, 16000)
        string(text, 16_384)
        return {"text": text}

    # -- scheduler callbacks (posted onto the event loop) ---------------------------

    def _scheduled(self, entry: Any, ticket: Any) -> None:
        """Scheduler thread: the job was admitted; run it on the event loop."""
        if isinstance(ticket, Away):
            log.info("Peer %s runs %s job %s (%s)", ticket.place.name, entry.priority,
                     entry.key, entry.role)
            asyncio.run_coroutine_threadsafe(self.run_job(entry.key, ticket), self.loop)
            return
        budget = getattr(ticket, "vram_budget_gib", None)
        log.info("Admitted %s job %s (%s)%s%s", entry.priority, entry.key, entry.role,
                 f"; evicted {', '.join(ticket.evicted)}" if ticket.evicted else "",
                 f"; split planned for {budget:.2f} GiB VRAM" if budget is not None else "")
        asyncio.run_coroutine_threadsafe(self.run_job(entry.key, ticket), self.loop)

    def _phase(self, identifier: str, phase: str, wait: dict[str, Any] | None) -> None:
        job = self.jobs.get(identifier)
        # "running" is set by run_job itself; a late queued-phase note never overrides it.
        if (job is None or job.state != "queued" or phase not in QUEUED_PHASES
                or (job.phase, job.wait) == (phase, wait)):
            return
        was, job.phase, job.wait = job.wait or {}, phase, wait
        job.revision += 1
        # The amounts change with every snapshot; a new line only for a new reason.
        if wait and any(wait.get(key) != was.get(key) for key in ("reason", "resource")):
            service_log.record(log, "wait", job=job.id[:8], **{
                key: wait.get(key) for key in ("reason", "resource", "required_gib",
                                               "available_gib")})
        self._notify_soon(job)

    def _rejected(self, identifier: str, error: BaseException) -> None:
        """The scheduler can never admit this job (e.g. a failed dependency install)."""
        job = self.jobs.get(identifier)
        if job is not None and job.state not in TERMINAL:
            job.state = "failed"
            job.error = self.service_error(error).body(job.id)["error"]
            job.completed = time.monotonic()
            job.input_pcm = None
            job.input_visual = job.input_images = None
            job.revision += 1
            self._record_end(job)
            self._notify_soon(job)
        self._finished(identifier, ok=False)

    @staticmethod
    def _record_end(job: _Job) -> None:
        service_log.record(log, "end", job=job.id[:8], state=job.state,
                        error=(job.error or {}).get("code"))

    def _preempt(self, entry: Any) -> bool:
        """Scheduler thread: abort a background job's model load (nothing produced yet);
        ``run_job`` then requeues it."""
        job = self.jobs.get(entry.key)
        ticket = job.ticket if job is not None else None
        if ticket is None or not ticket.preempt():
            return False
        log.info("Preempting the model load of background job %s (%s)", job.id, job.spec.kind)
        return True

    def _warm(self, role: str, ticket: Any) -> None:
        """Scheduler thread: load a model without a job (an interactive model evicted for
        preparation, or the model of the jobs that come next)."""
        log.info("Loading %s without a job", role)

        def run() -> None:
            try:
                ticket.should_stop = lambda: self.state in ("draining", "stopped")
                with self.facade.admitted(ticket):
                    pass
            except Exception as exc:  # noqa: BLE001 - best effort: a job loads it anyway
                log.warning("Loading %s without a job stopped: %s", role, type(exc).__name__)
            finally:
                ticket.release()
                if self.scheduler is not None:
                    self.scheduler.warm_done(role)

        self.executors[role].submit(run)

    def _deliver(self, job: _Job) -> None:
        """Hand a succeeded visual output to the jobs that consume it (before any await)."""
        artifact = self.artifacts.get((job.result or {}).get("artifact_id", ""))
        for other in list(self.jobs.values()):
            if other.input_job == job.id and other.state not in TERMINAL:
                if artifact is None:
                    self._cancel_dependent(other.id, job)
                else:
                    other.input_visual = memoryview(artifact.pcm).tobytes()
            if job.id in other.image_jobs and other.state not in TERMINAL:
                if artifact is None or other.input_images is None:
                    self._cancel_dependent(other.id, job)
                    continue
                for index, source in enumerate(other.image_jobs):
                    if source == job.id:
                        other.input_images[index] = memoryview(artifact.pcm).tobytes()

    def _finished(self, identifier: str, *, ok: bool) -> None:
        if self.scheduler is None:
            return
        cause = self.jobs.get(identifier)
        for dependent in self.scheduler.finish(identifier, ok):
            if cause is not None:
                self._cancel_dependent(dependent, cause)

    async def run_job(self, identifier: str, ticket: Any) -> None:
        """Run one admitted job to its terminal state (the former per-lane loop body)."""
        job = self.jobs.get(identifier)
        if job is None or job.state in TERMINAL:
            ticket.release()
            self._finished(identifier, ok=False)
            return
        name = "visual" if job.spec.kind in VISUAL_KINDS else job.spec.kind
        job.deadline = math.inf  # Starts once the model is loaded (ticket.on_loaded).
        job.started_at = time.monotonic()
        job.host_pending = True
        job.state = "running"
        job.phase, job.wait = "running", None
        job.place = ticket.place.name if isinstance(ticket, Away) else None
        job.revision += 1
        service_log.record(log, "start", job=job.id[:8], place=job.place)
        native: asyncio.Future[Any] | None = None
        #: Why the job goes back to the queue: nothing came of this try.
        again: str | None = None
        try:
            await self.notify(job, "job.state", self.job_snapshot(job))
            # A model load under this ticket stops when the job is cancelled
            # (or preempted, see ``_preempt``).
            ticket.should_stop = job.should_stop

            def loaded(job: _Job = job) -> None:
                job.ready_at = time.monotonic()
                job.deadline = job.ready_at + job.spec.deadline_ms / 1000
                if self.scheduler is not None:
                    self.scheduler.ready(job.id)
                service_log.record(log, "ready", job=job.id[:8])

            ticket.on_loaded = loaded
            job.ticket = ticket
            native = (self.native_call("peers", self.infer_away, job, ticket)
                      if isinstance(ticket, Away)
                      else self.native_call(job.role, self.infer, job, ticket))
            try:
                result = await asyncio.shield(native)
            except asyncio.CancelledError:
                self.cancel_job(job)
                # Keep host_pending honest until native code actually exits.
                try:
                    await asyncio.shield(native)
                except Exception:
                    pass
                raise
            # Native inference has returned and no longer owns these buffers.
            # Publication must charge retained artifacts and other jobs, not
            # this completed input. Pending/cancelled natives keep theirs.
            job.input_pcm = None
            job.input_visual = job.input_images = None
            if job.should_stop():
                self.cancel_job(job, deadline=not job.cancel.is_set())
            elif job.state not in TERMINAL:
                if name == "visual":
                    published = {**self.publish_visual(*result),
                                 "seed": job.spec.seed, "experimental": True}
                else:
                    published = self.publish(*result) if name == "tts" else result
                try:
                    self.validate_success(job, published)
                except ServiceError:
                    if name in ("tts", "visual"):
                        artifact = self.artifacts.pop(published["artifact_id"])
                        self.artifact_bytes -= len(artifact.pcm)
                    raise ServiceError("OUTPUT_LIMIT", "Result exceeds its wire budget.")
                job.result = published
                job.state = "succeeded"
                job.completed = time.monotonic()
                job.revision += 1
                self._record_end(job)
                if name == "visual":
                    self._deliver(job)
                if name == "text" and job.spec.streaming:
                    await self.notify(job, "text.end", {"text": job.result["text"]})
        except Exception as exc:
            if job.state == "running" and not job.should_stop():
                if isinstance(exc, AdmissionError) and exc.code == "PREEMPTED":
                    again = "preempted"
                elif isinstance(exc, PeerFailed):
                    log.warning("Peer %s did not finish job %s (%s): %s", exc.peer, job.id,
                                job.spec.kind, exc.code)
                    if self.scheduler is not None and self.scheduler.elsewhere(job.id):
                        again = "peer_failed"
            if isinstance(exc, PeerFailed):
                exc = ServiceError("PEER_FAILED", "The PC that ran this job did not finish it "
                                                  f"({exc.code}).", 503)
            if not isinstance(exc, ServiceError) and again is None:
                log.exception("Local inference failed: kind=%s job=%s", job.spec.kind, job.id)
            if job.state not in TERMINAL and again is None:
                error = self.service_error(exc)
                job.state = "failed"
                # Do not let an invalid partial result poison every GET.
                try:
                    self.job_snapshot(job)
                except ServiceError:
                    job.result = None
                job.error = error.body(job.id)["error"]
                job.completed = time.monotonic()
                job.revision += 1
                self._record_end(job)
                await self.notify(job, "error", {"error": job.error})
        finally:
            job.ticket = None
            requeued = (again is not None and self.scheduler is not None
                        and self.scheduler.requeue(job.id, avoid=job.place))
            if requeued:
                # Nothing was produced: back to the queue, inputs kept.
                job.host_pending = False
                job.state, job.phase, job.wait = "queued", "queued", None
                job.started_at = job.ready_at = None
                job.deadline = math.inf
                service_log.record(log, "wait", job=job.id[:8], reason=again)
            elif again is not None:
                self.cancel_job(job)  # Cancelled while its load was being preempted.
            if requeued:
                pass
            elif native is not None and not native.done():
                # Repeated task cancellation can interrupt even the shielded drain.
                # Native completion still owns its input and its model instance.
                def returned(future: asyncio.Future[Any], job: _Job = job) -> None:
                    if not future.cancelled():
                        future.exception()
                    job.host_pending = False
                    job.input_pcm = None
                    job.input_visual = job.input_images = None
                    job.revision += 1
                    self._finished(job.id, ok=job.state == "succeeded")

                native.add_done_callback(returned)
            else:
                if native is None:
                    ticket.release()
                job.host_pending = False
                job.input_pcm = None
                job.input_visual = job.input_images = None
                self._finished(job.id, ok=job.state == "succeeded")
            job.revision += 1
            await self.notify(job, "job.state", self.job_snapshot(job))

    async def idle(self, timeout: float = 5.0) -> None:
        """Wait until every job is terminal and no native call is pending (tests, drain)."""
        deadline = self.loop.time() + timeout
        while any(job.state not in TERMINAL or job.host_pending for job in self.jobs.values()):
            if self.loop.time() >= deadline:
                raise asyncio.TimeoutError
            await asyncio.sleep(0.01)

    async def reaper(self) -> None:
        while True:
            await asyncio.sleep(0.2)
            self.prune()
            for identifier, plan in list(self.plans.items()):
                if any((job.spec.task or "").startswith(identifier) and job.state not in TERMINAL
                       for job in self.jobs.values()):
                    plan.touched = time.monotonic()
                elif time.monotonic() - plan.touched >= PLAN_SECONDS:
                    log.warning("Plan %s was abandoned", identifier)
                    self.forget_plan(identifier)
            for job in list(self.jobs.values()):
                if job.state not in TERMINAL and time.monotonic() >= job.deadline:
                    self.cancel_job(job, deadline=True)
                    await self.notify(job, "job.state", self.job_snapshot(job))
                elif ((not self.config.spawned_owner or job.spec.local_only)
                      and job.spec.session_id is None
                      and time.monotonic() - job.asked_at >= ABANDONED_SECONDS):
                    self.cancel_job(job)
            for identifier, session in list(self.sessions.items()):
                if session.connection is None and time.monotonic() - session.disconnected_at >= 60:
                    for job in self.jobs.values():
                        if job.spec.session_id == identifier:
                            self.cancel_job(job)
                    self.sessions.pop(identifier, None)

    def _request_provisioning_stop(self) -> None:
        """Unblock dependency waiters without using an occupied lane executor."""
        coordinator = getattr(self.facade, "provisioning", None)
        if coordinator is not None:
            coordinator.request_stop()

    def begin_shutdown(self) -> None:
        if self.state in ("draining", "stopped"):
            return
        self.state = "draining"
        if self.preload_task is not None:
            self.preload_task.cancel()  # Stops before the next model; a running load is asked to stop.
        for job in list(self.jobs.values()):
            self.cancel_job(job)
        if self.scheduler is not None:
            self.scheduler.stop(wait=False)
        # Lane natives can be blocked in provisioning Future.result(). Signal
        # first; facade.stop() joins adapters and releases leases only after drain.
        self._request_provisioning_stop()

    async def stop(self) -> None:
        if self.shutdown_task is None:
            self.shutdown_task = asyncio.create_task(self._stop())
        await asyncio.shield(self.shutdown_task)

    async def _stop(self) -> None:
        self.begin_shutdown()
        if self.housekeeping:
            self.housekeeping.cancel()
            await asyncio.gather(self.housekeeping, return_exceptions=True)
        for session in list(self.sessions.values()):
            connection = session.connection
            if connection:
                self.close_connection(connection, code=1001)
        pending = []
        if self.startup_task:
            pending.append(self.startup_task)
        async def drain() -> None:
            await asyncio.gather(*pending, return_exceptions=True)
            # A task cancellation is not proof that native loading/inference ended.
            if self.native_pending:
                await asyncio.gather(*self.native_pending, return_exceptions=True)
            await self.close_multiplayer()
            await self.loop.run_in_executor(self.executors["peers"], self.peers.close)
            if self.startup_task and self.startup_task not in pending:
                await asyncio.gather(self.startup_task, return_exceptions=True)
            try:
                await self.release_ownership()
            except Exception:
                log.warning("Host unload incomplete; store ownership retained")
            else:
                self.state = "stopped"
            finally:
                for executor in self.executors.values():
                    executor.shutdown(wait=False, cancel_futures=False)

        self.drain_task = asyncio.create_task(drain())
        try:
            await asyncio.wait_for(asyncio.shield(self.drain_task), 5)
        except asyncio.TimeoutError:
            # Completion remains accounted for and will unload only after return.
            log.warning("Native work remains pending; owner termination may be required")


def create_app(
    config: ServiceConfig | None = None, *, token: str | None = None,
    shutdown_callback: Callable[[], None] | None = None,
    store_lock: StoreWriterLock | None = None,
) -> Any:
    """Build a FastAPI app. Hosts load only during its lifespan, in a worker."""
    from fastapi import FastAPI, Request, WebSocket
    from fastapi.responses import JSONResponse, Response
    from fastapi.exceptions import RequestValidationError
    from starlette.exceptions import HTTPException
    # FastAPI resolves postponed endpoint annotations in the module namespace.
    globals().update(Request=Request, WebSocket=WebSocket)
    config = config or ServiceConfig()
    token = token if token is not None else os.environ.get("ECHOCRADLE_SERVICE_TOKEN", "")
    if not token or not token.isascii() or any(c.isspace() for c in token):
        raise ValueError("ECHOCRADLE_SERVICE_TOKEN must contain an ASCII bearer secret")
    runtime = _Runtime(config, shutdown_callback, store_lock)

    @asynccontextmanager
    async def lifespan(app: Any) -> Any:
        await runtime.start()
        try:
            yield
        finally:
            await runtime.stop()

    app = FastAPI(lifespan=lifespan, docs_url=None, redoc_url=None, openapi_url=None)
    app.state.service = runtime
    app.add_middleware(_BoundaryMiddleware, token=token, friend_token=runtime.friend_token,
                       inspect_token=runtime.inspect_token, config=config)

    @app.exception_handler(ServiceError)
    async def service_error(request: Request, exc: ServiceError) -> Any:
        return JSONResponse(exc.body(), status_code=exc.status)

    @app.exception_handler(HTTPException)
    async def http_error(request: Request, exc: HTTPException) -> Any:
        code = {404: "NOT_FOUND", 405: "METHOD_NOT_ALLOWED"}.get(exc.status_code, "HTTP_ERROR")
        error = ServiceError(code, "HTTP request could not be served.", exc.status_code)
        return JSONResponse(error.body(), status_code=error.status, headers=exc.headers)

    @app.exception_handler(RequestValidationError)
    async def validation_error(request: Request, exc: RequestValidationError) -> Any:
        error = ServiceError("INVALID_SPEC", "Invalid request parameters.")
        return JSONResponse(error.body(), status_code=error.status)

    @app.exception_handler(Exception)
    async def unexpected_error(request: Request, exc: Exception) -> Any:
        error = ServiceError("INTERNAL_ERROR", "The service could not complete the request.", 500)
        return JSONResponse(error.body(), status_code=error.status)

    async def body(request: Request) -> dict[str, Any]:
        if request.headers.get("content-type", "").split(";")[0].strip() != "application/json":
            raise ServiceError("INVALID_CONTENT_TYPE", "Expected application/json.", 415)
        return decode(await request.body())

    @app.get("/v1/health/live")
    async def live() -> dict[str, Any]:
        return {"service_instance_id": runtime.instance_id, "protocol_version": PROTOCOL_VERSION,
            "state": runtime.state, "live": True}

    @app.get("/v1/health/ready")
    async def ready() -> Any:
        return JSONResponse({**await live(), "state": runtime.state,
                             "ready": runtime.state == "ready", "error": runtime.startup_error},
                            status_code=200 if runtime.state == "ready" else 503)

    @app.get("/v1/capabilities")
    async def capabilities(request: Request) -> dict[str, Any]:
        return runtime.friend_view() if _from_friend(request) else runtime.capabilities()

    @app.get(INSPECTION_PATH)
    async def inspection(request: Request) -> dict[str, Any]:
        if _from_friend(request):
            return await runtime.native_call("inspection", runtime.friend_inspection)
        return await runtime.inspection()

    @app.post("/v1/sessions", status_code=201)
    async def create_session(request: Request) -> dict[str, Any]:
        if runtime.state in ("draining", "stopped"):
            raise ServiceError("NOT_READY", "The service is draining.", 503)
        tools = session_spec(await body(request))
        if len(runtime.sessions) >= SESSIONS_LIMIT:
            raise ServiceError("RESOURCE_BUSY", "Session quota exhausted.", 429)
        identifier = str(uuid4())
        runtime.sessions[identifier] = _Session(identifier, tools)
        return {**await live(), "session_id": identifier,
            "permitted_tools": runtime.sessions[identifier].permitted_tools,
                "events_path": f"/v1/sessions/{identifier}/events"}

    @app.delete("/v1/sessions/{session_id}")
    async def delete_session(session_id: str) -> dict[str, Any]:
        session = runtime.get_session(session_id)
        for job in runtime.jobs.values():
            if job.spec.session_id == session.id:
                runtime.cancel_job(job)
        connection = session.connection
        if connection:
            runtime.close_connection(connection, code=1001)
        runtime.sessions.pop(session.id, None)
        return {"session_id": session.id, "state": "expired"}

    @app.post("/v1/decide")
    async def decide(request: Request) -> dict[str, Any]:
        return await runtime.decide(DecisionSpec.parse(await body(request)))

    @app.get("/v1/multiplayer")
    async def multiplayer() -> dict[str, Any]:
        line = runtime.multiplayer
        return {"role": None} if line is None else line.describe()

    @app.post("/v1/multiplayer/host", status_code=201)
    async def host_game(request: Request) -> dict[str, Any]:
        data = await body(request)
        fields(data, {"port", "game_port"}, {"port", "game_port"})
        port, game = integer(data["port"], 0, 65535), integer(data["game_port"], 1, 65535)
        return await runtime.open_multiplayer(lambda: Host(
            port=port, game_port=game, arrived=runtime.peers.join, left=runtime.peers.leave,
            look=runtime.friend_inspection))

    @app.post("/v1/multiplayer/join", status_code=201)
    async def join_game(request: Request) -> dict[str, Any]:
        data = await body(request)
        fields(data, {"invitation", "name"}, {"invitation", "name"})
        invitation, name = string(data["invitation"], 512, empty=False), string(data["name"], 80)
        return await runtime.open_multiplayer(lambda: Guest(
            invitation, name=name, service_port=config.port, token=runtime.friend_token))

    @app.delete("/v1/multiplayer")
    async def leave_game() -> dict[str, Any]:
        await runtime.close_multiplayer()
        return {"role": None}

    @app.post("/v1/plans", status_code=201)
    async def new_plan(request: Request) -> dict[str, Any]:
        runtime.require_ready()
        return runtime.announce(str(uuid4()), PlanSpec.parse(await body(request)))

    @app.post("/v1/plans/{plan_id}")
    async def correct_plan(plan_id: str, request: Request) -> dict[str, Any]:
        runtime.require_ready()
        return runtime.announce(uuid_string(plan_id), PlanSpec.parse(await body(request)))

    @app.delete("/v1/plans/{plan_id}")
    async def drop_plan(plan_id: str) -> dict[str, Any]:
        runtime.forget_plan(plan_id)
        return {"plan_id": plan_id, "open": 0}

    @app.post("/v1/jobs", status_code=202)
    async def submit_job(request: Request) -> dict[str, Any]:
        spec = JobSpec.parse(await body(request))
        if _from_friend(request) and not (spec.local_only and spec.kind in FRIEND_KINDS):
            raise ServiceError("FORBIDDEN", "Not for other PCs.", 403)
        job = runtime.submit(spec)
        job.from_friend = _from_friend(request)
        return runtime.job_snapshot(job)

    @app.post("/v1/batches", status_code=202)
    async def submit_batch(request: Request) -> dict[str, Any]:
        batch = runtime.submit_batch(BatchSpec.parse(await body(request)))
        return runtime.batch_snapshot(batch)

    def get_batch(identifier: str) -> _Batch:
        runtime.prune()
        batch = runtime.batches.get(uuid_string(identifier))
        if batch is None:
            raise ServiceError("BATCH_NOT_FOUND", "Unknown or expired batch.", 404)
        runtime.touch(*batch.job_ids)
        return batch

    @app.get("/v1/batches/{batch_id}")
    async def batch_state(batch_id: str) -> dict[str, Any]:
        return runtime.batch_snapshot(get_batch(batch_id))

    @app.post("/v1/batches/{batch_id}/cancel")
    async def cancel_batch(batch_id: str) -> dict[str, Any]:
        batch = get_batch(batch_id)
        runtime.cancel_batch(batch)
        return runtime.batch_snapshot(batch)

    @app.post("/v1/batches/{batch_id}/priority")
    async def raise_batch_priority(batch_id: str, request: Request) -> dict[str, Any]:
        data = await body(request)
        fields(data, {"priority"}, {"priority"})
        batch = get_batch(batch_id)
        runtime.raise_batch_priority(batch, data["priority"])
        return runtime.batch_snapshot(batch)

    @app.get("/v1/jobs/{job_id}")
    async def get_job(job_id: str) -> dict[str, Any]:
        runtime.prune()
        job = runtime.get_job(job_id)
        runtime.touch(job.id)
        return runtime.job_snapshot(job)

    @app.post("/v1/jobs/{job_id}/cancel")
    async def cancel_job(job_id: str) -> dict[str, Any]:
        job = runtime.get_job(job_id)
        runtime.cancel_job(job)
        snapshot = runtime.job_snapshot(job)
        await runtime.notify(job, "job.state", snapshot)
        return runtime.job_snapshot(job)

    @app.post("/v1/artifacts", status_code=201)
    async def upload_artifact(request: Request) -> dict[str, Any]:
        if runtime.state in ("draining", "stopped"):
            raise ServiceError("NOT_READY", "The service is draining.", 503)
        media_type = request.headers.get("content-type")
        if media_type in ("image/png", "image/jpeg", "model/gltf-binary"):
            return runtime.publish_visual(await request.body(), media_type)
        if request.headers.get("content-type") != "application/octet-stream":
            raise ServiceError("INVALID_CONTENT_TYPE", "Expected raw PCM octet-stream.", 415)
        if request.headers.getlist("x-sample-rate") != ["16000"]:
            raise ServiceError("INVALID_SPEC", "PCM sample rate must be 16000.")
        pcm = await request.body()
        if not pcm or len(pcm) % 2 or len(pcm) > PCM_LIMIT:
            raise ServiceError("INVALID_PCM", "Expected 1..480000 PCM16 mono samples.")
        result = runtime.publish(pcm, 16000)
        return {"artifact_id": result["artifact_id"]}

    @app.get("/v1/artifacts/{artifact_id}")
    async def get_artifact(artifact_id: str) -> Any:
        runtime.prune()
        artifact = runtime.artifacts.get(uuid_string(artifact_id))
        if artifact is None:
            raise ServiceError("ARTIFACT_NOT_FOUND", "Unknown or expired artifact.", 404)
        headers = {
            "X-Content-SHA256": artifact.sha256, "ETag": f'"{artifact.sha256}"',
            "Cache-Control": "no-store",
        }
        if artifact.media_type == "application/octet-stream":
            headers.update({"X-Sample-Rate": str(artifact.sample_rate),
                            "X-Sample-Count": str(len(artifact.pcm) // 2)})
        return Response(artifact.pcm, media_type=artifact.media_type, headers=headers)

    @app.delete("/v1/artifacts/{artifact_id}")
    async def delete_artifact(artifact_id: str) -> dict[str, Any]:
        runtime.prune()
        identifier = uuid_string(artifact_id)
        artifact = runtime.artifacts.pop(identifier, None)
        if artifact is None:
            raise ServiceError("ARTIFACT_NOT_FOUND", "Unknown or expired artifact.", 404)
        runtime.artifact_bytes -= len(artifact.pcm)
        return {"artifact_id": identifier, "state": "deleted"}

    @app.post("/v1/control/shutdown", status_code=202)
    async def shutdown() -> dict[str, Any]:
        if not config.spawned_owner:
            raise ServiceError("FORBIDDEN", "Only the spawned owner may shut down.", 403)
        runtime.begin_shutdown()
        if runtime.shutdown_callback:
            runtime.loop.call_later(0.05, runtime.shutdown_callback)
        return {**await live(), "state": "draining"}

    @app.websocket("/v1/sessions/{session_id}/events")
    async def events(websocket: WebSocket, session_id: str) -> None:
        from starlette.websockets import WebSocketDisconnect

        connection: _Connection | None = None
        writer: asyncio.Task[Any] | None = None
        try:
            if runtime.state in ("draining", "stopped"):
                raise ServiceError("NOT_READY", "The service is draining.", 503)
            session = runtime.get_session(session_id)
            if session.connection is not None:
                raise ServiceError("SOCKET_EXISTS", "One socket per session.", 409)
            connection = _Connection(runtime, session, websocket)
            session.connection = connection
            await websocket.accept()
            sequence = 1
            while not connection.closed:
                raw = await asyncio.wait_for(websocket.receive(), 15 if sequence > 1 else 5)
                if raw["type"] == "websocket.disconnect":
                    break
                if raw.get("bytes") is not None:
                    raise ServiceError("PROTOCOL_ERROR", "Binary socket audio is unsupported.", 400)
                data = decode(raw.get("text") or "")
                event, payload = envelope(data, sequence)
                sequence += 1
                if data.get("service_instance_id", runtime.instance_id) != runtime.instance_id:
                    raise ServiceError("PROTOCOL_ERROR", "Wrong service instance.", 400)
                if data.get("session_id", session.id) != session.id:
                    raise ServiceError("PROTOCOL_ERROR", "Wrong session.", 400)
                if not connection.accepted:
                    if event != "hello" or payload:
                        raise ServiceError(
                            "PROTOCOL_ERROR", "First event must be hello with {}.", 400,
                        )
                    connection.accepted = True
                    writer = asyncio.create_task(connection.writer())
                    await connection.emit("hello.accepted", {
                        "protocol_version": PROTOCOL_VERSION, "json_bytes": JSON_LIMIT,
                        "tool_bytes": TOOL_LIMIT, "ping_interval_ms": 5000,
                        "idle_timeout_ms": 15000,
                    })
                elif event == "ping":
                    fields(payload, set())
                    await connection.emit("pong", {})
                elif event == "turn.cancel":
                    fields(payload, {"job_id"}, {"job_id"})
                    job = runtime.get_job(uuid_string(payload["job_id"]))
                    if job.spec.session_id != session.id:
                        raise ServiceError("FORBIDDEN", "Job belongs to another session.", 403)
                    runtime.cancel_job(job)
                    await connection.emit("job.state", runtime.job_snapshot(job), job)
                elif event == "tool.result":
                    fields(payload, {"call_id", "result"}, {"call_id", "result"})
                    encode(payload["result"], TOOL_LIMIT)
                    identifier = uuid_string(payload["call_id"])
                    pending = connection.pending.get(identifier)
                    if pending is None or pending.future.done() or pending.job.should_stop():
                        # A late/duplicate result never resumes cancelled work.
                        await connection.emit("error", ServiceError(
                            "STALE_TOOL_RESULT", "Unknown, late or duplicate tool result.", 409,
                        ).body())
                        continue
                    if (data.get("job_id", pending.job.id) != pending.job.id
                            or data.get("turn_id", pending.job.spec.turn_id)
                            != pending.job.spec.turn_id):
                        raise ServiceError("PROTOCOL_ERROR", "Tool result identity mismatch.", 400)
                    pending.future.set_result(payload["result"])
                    pending.record.update(outcome="completed", result=payload["result"])
                else:
                    raise ServiceError("PROTOCOL_ERROR", "Unsupported socket event.", 400)
        except (WebSocketDisconnect, asyncio.TimeoutError):
            pass
        except ServiceError as exc:
            if connection and connection.accepted and not connection.closed:
                try:
                    await connection.emit("error", exc.body())
                    await asyncio.wait_for(connection.queue.join(), 0.2)
                except (ServiceError, asyncio.TimeoutError):
                    pass
            if connection:
                runtime.close_connection(connection, code=1009 if exc.status == 413 else
                                         1002 if exc.status in (400, 422) else 1008)
        finally:
            if connection:
                runtime.close_connection(connection, code=1001)
            if writer:
                writer.cancel()
                # Writer cleanup is detached as well as transport close.
                runtime.socket_cleanup.add(writer)
                writer.add_done_callback(runtime.socket_cleanup.discard)

    return app


def main(argv: list[str] | None = None) -> int:
    """Bind loopback, emit the sole bootstrap stdout line, then serve."""
    parser = argparse.ArgumentParser(description="EchoCradle configured local service")
    parser.add_argument("--port", type=int, default=0)
    parser.add_argument("--config-path", type=Path)
    parser.add_argument("--speaker-id", type=int)
    parser.add_argument("--runtime-config", type=Path)
    parser.add_argument("--model-catalog", type=Path)
    parser.add_argument("--store-root", type=Path,
                        help="folder of the model files (two services need one each)")
    parser.add_argument("--standalone", action="store_true",
                        help="keep running for clients that attach by port; stop with Ctrl+C")
    options = vars(parser.parse_args(argv))
    standalone = options.pop("standalone")
    bootstrap = sys.stdout
    # All dependency/native prints and uvicorn/access logs go to stderr.
    sys.stdout = sys.stderr
    listener: socket.socket | None = None
    lock: StoreWriterLock | None = None
    token_file: Path | None = None
    inspect_file: Path | None = None
    try:
        import uvicorn

        config = ServiceConfig(**options, spawned_owner=not standalone)
        token = (secrets.token_urlsafe(32) if standalone
                 else os.environ.get("ECHOCRADLE_SERVICE_TOKEN", ""))
        if not token or not token.isascii() or any(c.isspace() for c in token):
            raise ValueError("ECHOCRADLE_SERVICE_TOKEN is required")
        lock = StoreWriterLock(config.store_root or model_store_dir())
        lock.acquire()
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.bind(("127.0.0.1", config.port))
        listener.listen(64)
        port = listener.getsockname()[1]
        config = replace(config, port=port)
        if standalone:
            token_file = service_token.write_token(port, token)
            if os.name == "nt":
                from orchestrator.visual import _WindowsJob

                # Nobody contains this process: if it is killed, its model servers (20 GB
                # of locked RAM) must end with it. Held, never closed, until process exit.
                containment = _WindowsJob(os.getpid())  # noqa: F841
                # uvicorn repeats a received signal after its clean stop: end like Ctrl+C.
                signal.signal(signal.SIGBREAK, signal.default_int_handler)
        app = create_app(config, token=token, store_lock=lock)
        # Keep access logs disabled: URLs are untrusted and may contain secrets
        # despite the protocol refusing URL-based authentication.
        logging_config: dict[str, Any] = {
            "version": 1, "disable_existing_loggers": False,
            "formatters": {"default": {"format": "%(levelname)s: %(message)s"}},
            "handlers": {"default": {"class": "logging.StreamHandler",
                                     "stream": "ext://sys.stderr",
                                     "formatter": "default"}},
            "root": {"handlers": ["default"], "level": "INFO"},
            "loggers": {"uvicorn": {"handlers": ["default"], "level": "INFO",
                                     "propagate": False}},
        }
        # Trusted launcher environment only; never accept a request-supplied path.
        log_path = Path(os.environ.get("ECHOCRADLE_SERVICE_LOG") or service_log.new_log_path())
        # Capture jobs and memory decisions, not access/native logs, headers, bodies
        # or environment.
        logging_config["formatters"]["service"] = {"()": _ServiceLogFormatter, "token": token}
        logging_config["handlers"]["service"] = {
            "class": "logging.FileHandler", "filename": str(log_path.resolve()),
            "mode": "a", "encoding": "utf-8", "errors": "backslashreplace",
            "formatter": "service",
        }
        for name in (log.name, "orchestrator.admission", "orchestrator.peers",
                     "orchestrator.multiplayer"):
            logging_config["loggers"][name] = {
                "handlers": ["default", "service"], "level": "INFO", "propagate": False,
            }
        server = uvicorn.Server(uvicorn.Config(
            app, host="127.0.0.1", port=port, workers=1, access_log=False,
            ws_max_size=JSON_LIMIT, ws_max_queue=4, ws_per_message_deflate=False,
            timeout_keep_alive=5, timeout_graceful_shutdown=5, limit_concurrency=32,
            log_config=logging_config,
        ))
        inspect_file = service_token.write_inspect_token(port, app.state.service.inspect_token)
        app.state.service.shutdown_callback = lambda: setattr(server, "should_exit", True)
        bootstrap.write(json.dumps({"port": port,
                                    "service_instance_id": app.state.service.instance_id,
                                    "protocol_version": PROTOCOL_VERSION}) + "\n")
        bootstrap.flush()
        server.run(sockets=[listener])
        return 0
    except KeyboardInterrupt:  # Ctrl+C, after uvicorn's clean stop.
        return 0
    except (ImportError, ValueError, OSError, ServiceError) as exc:
        # Do not emit paths, secrets, model prompts or arbitrary native exceptions.
        code = getattr(exc, "code", type(exc).__name__)
        print(f"Service launch failed: {code}", file=sys.stderr)
        return 1
    finally:
        if token_file:
            token_file.unlink(missing_ok=True)
        if inspect_file:
            inspect_file.unlink(missing_ok=True)
        if listener:
            listener.close()
        # Retain an acquired lock if native workers still run; the OS releases
        # it on process death. Clean lifespan shutdown releases it explicitly.
        # Do not restore stdout: cancelled native workers may still print after
        # uvicorn returns. Bootstrap remains the only stdout output from this CLI.


if __name__ == "__main__":
    raise SystemExit(main())