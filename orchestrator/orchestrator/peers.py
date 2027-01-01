"""Other PCs' orchestrators that run jobs for this one (multiplayer, one service per player).

There is no second protocol: this service is an ordinary client of the other one
(``ServiceClient``) and gives it jobs over the same API the game uses. The scheduler
decides which PC runs a job (see ``scheduler.Place``), ``Peer.run`` runs it there.

* Each job carries everything it needs: the whole conversation, input pictures and models
  are uploaded first. A peer keeps nothing, so any peer can run the next job.
* A tool call of the language model comes back here and goes to this PC's game, exactly as
  if the model ran here. Only that game changes the world; a peer never sees the game.
* A peer does only jobs its own model is made for: the same pipeline as here, so pictures
  and models look alike wherever they were made.
* A peer that leaves, fails or does not get to a job gives it back: it is queued again here.

Speech and quick decisions are not shared; each player's PC does its own.
"""

from __future__ import annotations

import logging
import threading
import time
from collections.abc import Callable, Mapping
from dataclasses import dataclass, field
from typing import Any
from uuid import uuid4

from .client import ServiceClient, ServiceClientError, _failure, _identifier, _Turn
from .service_protocol import TERMINAL, VISUAL_KINDS, JobSpec, ServiceError

log = logging.getLogger(__name__)

#: Roles whose jobs may run on another PC -> where its capabilities describe them.
SHARED_ROLES: dict[str, tuple[str, ...]] = {
    "agentic": ("text",), "image": ("image",), "animation": ("animate_3d",),
    "object_3d": ("image_to_3d", "subjects", "object"),
    "image_to_3d": ("image_to_3d", "subjects", "living"),
}
#: Seconds between two looks at what a peer offers.
REFRESH_SECONDS = 2.0
#: Seconds between two looks at a job that runs on a peer.
POLL_SECONDS = 0.2
#: A job whose peer has not answered for this long is given back.
SILENT_SECONDS = 10.0
#: A job that waits in a peer's queue for this long is given back, if another PC can do it.
UNSTARTED_SECONDS = 15.0
#: Extra time for a tool result that travels to the game and back.
TOOL_TRAVEL_MS = 2000
#: No limit of its own for the client: the peer bounds the run time of each job.
FOREVER = 30 * 24 * 3600.0
#: Errors that the same job would meet on every PC.
FINAL_ERRORS = frozenset({"DEADLINE_EXCEEDED", "CONTEXT_LIMIT", "OUTPUT_LIMIT", "INVALID_SPEC",
                          "INVALID_IMAGE", "ARTIFACT_INVALID"})


class PeerFailed(Exception):
    """A peer did not finish a job and nothing came of it: another PC may run it."""

    def __init__(self, peer: str, code: str) -> None:
        super().__init__(f"{peer}: {code}")
        self.peer, self.code = peer, code


@dataclass
class Work:
    """One job for a peer and the ties to the job here (called from worker threads)."""

    spec: JobSpec
    #: Messages with their pictures' bytes (text jobs).
    messages: list[dict[str, Any]] = field(default_factory=list)
    #: The picture or model it starts from (3D and animation jobs).
    payload: bytes | None = None
    should_stop: Callable[[], bool] = lambda: False
    #: The peer has loaded the model: the run time counts from now.
    ready: Callable[[], None] = lambda: None
    #: Could another PC run it, should this peer not get to it?
    elsewhere: Callable[[], bool] = lambda: False
    on_text: Callable[[str], None] | None = None
    #: The game's tools (``specs`` and ``invoke``), for a turn in which the model uses them.
    registry: Any = None


class _Link(ServiceClient):
    """The client side of one peer: runs whole jobs and never waits for a service to start."""

    def _wait_ready(self) -> None:
        self._request("GET", "/v1/health/live", identity=True)

    def _wait(self, job: dict[str, Any], work: Work) -> dict[str, Any]:
        """Follow a submitted job to its end; cancel it there when it is not wanted."""
        identifier = job["job_id"]
        began = answered = time.monotonic()
        is_ready = False
        try:
            while job["state"] not in TERMINAL:
                if work.should_stop():
                    job = self._cancel(identifier)
                    continue
                if (job["state"] == "queued" and work.elsewhere()
                        and time.monotonic() - began >= UNSTARTED_SECONDS):
                    raise _failure("PEER_BUSY", "The peer did not get to this job.")
                if not is_ready and (job.get("timing") or {}).get("ready_ms") is not None:
                    is_ready = True
                    work.ready()
                if self._closing.wait(POLL_SECONDS):
                    raise _failure("CLIENT_CLOSED", "The peer was disconnected.")
                try:
                    job = self._snapshot(identifier)
                    answered = time.monotonic()
                except ServiceClientError as error:
                    if (error.code != "TRANSPORT_ERROR"
                            or time.monotonic() - answered >= SILENT_SECONDS):
                        raise
            return job
        except BaseException:
            self._cleanup_cancel(identifier, time.monotonic() + 1)
            raise
        finally:
            with self._lock:
                self._jobs.discard(identifier)

    def visual(self, work: Work) -> tuple[bytes, str]:
        """Run a picture, 3D or animation job; returns its file and media type."""
        spec = {**work.spec.wire(), "local_only": True}
        uploaded: str | None = None
        if work.payload is not None:
            media_type = "image/png" if work.spec.kind == "image_to_3d" else "model/gltf-binary"
            artifact = self._request("POST", "/v1/artifacts", content=work.payload,
                                     headers={"Content-Type": media_type},
                                     deadline=time.monotonic() + 60)
            uploaded = spec["input_artifact_id"] = _identifier(artifact.get("artifact_id"))
        try:
            job = self._submit(spec)
        finally:
            if uploaded is not None:  # The peer copied it when it accepted the job.
                self.release_artifact(uploaded)
        result = self._result(self._wait(job, work))
        output = self._fetch_visual(result, work.spec.kind, work.spec.seed,
                                    time.monotonic() + 60)
        self.release_artifact(output.artifact_id)
        return output.payload, output.media_type

    def text(self, work: Work) -> dict[str, Any]:
        """Run a text job without a live connection; returns its result."""
        spec = {**work.spec.wire(), "messages": work.messages, "local_only": True}
        return self._result(self._wait(self._submit(spec), work))

    def turn(self, work: Work) -> dict[str, Any]:
        """Run a text job whose text arrives as it is written and whose tool calls come back
        to this PC's game; returns its result."""
        spec = {**work.spec.wire(), "messages": work.messages, "local_only": True}
        tools = work.registry.specs()
        if tools:
            spec["tool_timeout_ms"] = work.spec.tool_timeout_ms + TOOL_TRAVEL_MS
        session = _identifier(self._request("POST", "/v1/sessions", payload={"tools": tools},
                                            identity=True).get("session_id"))
        calls = _Calls(work.registry)
        stop = _Stop(work)

        def on_text(text: str) -> None:
            work.ready()
            if work.on_text is not None:
                work.on_text(text)

        turn = stop.turn = _Turn(
            self, session, str(uuid4()), calls, [tool["function"]["name"] for tool in tools],
            on_text, stop, time.monotonic() + FOREVER, work.spec.priority)
        try:
            result = self._result(turn.drive(spec))
        except ServiceClientError:
            if calls.error is not None:  # What really went wrong, in this PC's game.
                raise calls.error from None
            if stop.unstarted:
                raise _failure("PEER_BUSY", "The peer did not get to this job.") from None
            raise
        finally:
            turn.close()
            try:
                self._request("DELETE", f"/v1/sessions/{session}", closing=True,
                              deadline=time.monotonic() + 5)
            except ServiceClientError:
                pass  # The peer drops a session without a connection by itself.
        if "calls" in result:
            result = {**result, "calls": calls.merged(result["calls"])}
        return result


class _Stop:
    """The cancellation of one turn: the job here ended, or the peer does not get to it."""

    def __init__(self, work: Work) -> None:
        self.work, self.turn = work, None
        self.began = time.monotonic()
        self.unstarted = False

    def is_set(self) -> bool:
        if (not self.unstarted and self.turn is not None and not self.turn.started
                and time.monotonic() - self.began >= UNSTARTED_SECONDS
                and self.work.elsewhere()):
            self.unstarted = True
        return self.unstarted or self.work.should_stop()


class _Calls:
    """The game's tools for a turn on a peer. The client hides why a tool failed; this
    remembers it."""

    def __init__(self, registry: Any) -> None:
        self.registry = registry
        self.error: Exception | None = None

    def invoke(self, name: str, arguments: dict[str, Any]) -> Any:
        try:
            return self.registry.invoke(name, arguments)
        except Exception as error:
            self.error = error
            raise

    def merged(self, records: list[dict[str, Any]]) -> list[dict[str, Any]]:
        """The peer's list of calls, with this PC's record (the ID its game knows) of each
        call that reached the game."""
        here = iter(self.registry.calls)
        merged = []
        for record in records:
            own = next(here, None) if record.get("dispatch_id") is not None else None
            merged.append(record if own is None else {
                **own, "id": record.get("id"),
                "result_delivered": record.get("result_delivered") is True})
        return merged


class Peer:
    """One connected PC (``scheduler.Place``). What it offers is refreshed in the background,
    so the scheduler never waits for the network."""

    def __init__(self, url: str, token: str, *, pipeline: Callable[[str], str | None],
                 changed: Callable[[], None], gone: Callable[[Peer], None]) -> None:
        """``pipeline(role)``: this PC's own pipeline of a role (``None``: it has none)."""
        self.name = url.split("://", 1)[1]
        self._pipeline, self._changed, self._gone = pipeline, changed, gone
        self._link = _Link(url=url, token=token)
        self.instance_id = self._link._instance
        self.reachable = True
        #: role -> {"slots": jobs at once, "loaded": in memory}; replaced as a whole.
        self._offers: Mapping[str, dict[str, Any]] = {}
        self._closed = threading.Event()
        try:
            self._refresh()
        except BaseException:
            self._link.close()
            raise
        threading.Thread(target=self._watch, name=f"peer-{self.name}", daemon=True).start()

    # -- scheduler.Place ---------------------------------------------------------------

    def offers(self, role: str) -> bool:
        return self.reachable and not self._closed.is_set() and role in self._offers

    def slots(self, role: str) -> int:
        return self._offers.get(role, {}).get("slots", 0)

    def loaded(self, role: str) -> bool:
        return self._offers.get(role, {}).get("loaded", False)

    # -- jobs --------------------------------------------------------------------------

    def run(self, work: Work) -> Any:
        """Run one job there (blocking); the result has the form of a local one.

        Raises ``PeerFailed`` when another PC may try, and ``ServiceError`` when the job
        itself is at fault. ``None``: it was cancelled here meanwhile."""
        touched = False

        def on_text(text: str) -> None:
            nonlocal touched
            touched = True
            if work.on_text is not None:
                work.on_text(text)

        live = work.spec.kind == "text" and work.registry is not None and (
            work.spec.streaming or bool(work.registry.specs()))
        try:
            if work.spec.kind in VISUAL_KINDS:
                return self._link.visual(work)
            if not live:
                return self._link.text(work)
            return self._link.turn(Work(**{**vars(work), "on_text": on_text}))
        except ServiceClientError as error:
            if work.should_stop():
                return None
            # Once the game has seen text or run a tool, a second try would do it twice.
            touched = touched or bool(live and work.registry.calls)
            if touched or error.code in FINAL_ERRORS:
                raise ServiceError(error.code, "The job failed on another PC.", 503) from error
            raise PeerFailed(self.name, error.code) from error

    # -- upkeep ------------------------------------------------------------------------

    def _refresh(self) -> None:
        kinds = self._link.capabilities()["kinds"]
        offers = {}
        for role, path in SHARED_ROLES.items():
            entry: Any = kinds
            for key in path:
                entry = entry.get(key) or {}
            own = self._pipeline(role)
            if entry.get("state") == "ready" and own in (None, entry.get("pipeline_id")):
                offers[role] = {"slots": int(entry.get("slots", 1)),
                                "loaded": entry.get("loaded") is True}
        was, self._offers = (self.reachable, self._offers), offers
        self.reachable = True
        if was != (True, offers):
            self._changed()

    def _watch(self) -> None:
        while not self._closed.wait(REFRESH_SECONDS):
            try:
                self._refresh()
            except ServiceClientError as error:
                if error.code not in ("TRANSPORT_ERROR", "DEADLINE_EXCEEDED"):
                    log.info("Peer %s left: %s", self.name, error.code)
                    self._gone(self)  # It was restarted, or stops: it must join again.
                    return
                if self.reachable:
                    log.info("Peer %s does not answer", self.name)
                    self.reachable = False
                    self._changed()

    def describe(self) -> dict[str, Any]:
        return {"name": self.name, "service_instance_id": self.instance_id,
                "reachable": self.reachable,
                "roles": {role: dict(offer) for role, offer in self._offers.items()}}

    def close(self) -> None:
        """Cancel what runs there and hang up (blocking)."""
        if not self._closed.is_set():
            self._closed.set()
            self._link.close()


class Peers:
    """The connected PCs of this service (thread-safe)."""

    def __init__(self, *, instance_id: str, pipeline: Callable[[str], str | None],
                 changed: Callable[[], None]) -> None:
        self.instance_id, self._pipeline, self._changed = instance_id, pipeline, changed
        self._lock = threading.Lock()
        self._peers: tuple[Peer, ...] = ()
        self._closed = False

    def places(self) -> tuple[Peer, ...]:
        return self._peers

    def offers(self, role: str) -> bool:
        return any(peer.offers(role) for peer in self._peers)

    def describe(self) -> list[dict[str, Any]]:
        return [peer.describe() for peer in self._peers]

    def join(self, port: int, token: str) -> Peer:
        """Connect to the service on ``port`` of this PC (blocking). A PC that is connected
        already is connected anew."""
        try:
            peer = Peer(f"http://127.0.0.1:{port}", token, pipeline=self._pipeline,
                        changed=self._changed, gone=self._remove)
        except ServiceClientError as error:
            raise ServiceError("PEER_UNAVAILABLE", "No orchestrator accepted the connection "
                                                   f"({error.code}).", 503) from error
        if peer.instance_id == self.instance_id:
            peer.close()
            raise ServiceError("INVALID_SPEC", "A service cannot be its own peer.")
        with self._lock:
            closed = self._closed
            old = [other for other in self._peers if other.name == peer.name]
            if not closed:
                self._peers = (*(p for p in self._peers if p not in old), peer)
        if closed:
            peer.close()
            raise ServiceError("NOT_READY", "The service is draining.", 503)
        for other in old:
            other.close()
        log.info("Peer %s joined: %s", peer.name, ", ".join(peer.describe()["roles"]) or "-")
        self._changed()
        return peer

    def leave(self, name: str) -> None:
        """Disconnect one PC (blocking); its unfinished jobs are queued here again."""
        peer = next((peer for peer in self._peers if peer.name == name), None)
        if peer is None:
            raise ServiceError("PEER_NOT_FOUND", "Unknown peer.", 404)
        self._remove(peer)

    def _remove(self, peer: Peer) -> None:
        with self._lock:
            self._peers = tuple(other for other in self._peers if other is not peer)
        peer.close()
        self._changed()

    def close(self) -> None:
        with self._lock:
            self._closed = True
            peers, self._peers = self._peers, ()
        for peer in peers:
            peer.close()
