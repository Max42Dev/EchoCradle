"""Text host: runs the agentic model on the Strata engine (exp. 0124).

Strata serves an OpenAI-compatible chat API. Every routed expert of the MoE model stays
locked in RAM; the VRAM above the fixed base (``PlacementPlan.expert_cache_gib``) caches the
ones used most. The host owns the server process: it prepares the engine's view of the model
once, starts the server, waits for ``/health``, and stops it on unload.

Structured output names the JSON schema in ``response_format``; Strata puts it into the
prompt, so the caller still validates the answer (Golden Rule 5).

Every call names its reasoning mode and, optionally, the context window it needs (see
:mod:`orchestrator.text_params`). The window only grows: a call needing more than the
running one restarts the server with a larger power-of-two bucket (bounded by the model's
``max_context``) once in-flight calls have finished.

Up to ``TEXT_SLOTS`` requests run at once. One alone takes Strata's normal path; a second one
shares the speed with it. Each slot keeps its own KV cache in VRAM (0.42 GiB at 32k tokens);
Strata cannot lend it to the expert cache together with ``vram_elastic``. Strata finds a
conversation it has seen by its text and keeps parked conversations in RAM, so a turn that
continues one processes only its new tokens.

A caller that runs its own agent loop sends one model round at a time
(:meth:`TextHost.chat_round`): the round returns the model's tool calls without
executing them, and the next round carries the full history back. Reasoning text arrives in
``reasoning_content`` and never reaches returned or streamed text; it is kept
only in the tool-round history sent back to the model.
"""

from __future__ import annotations

import http.client
import json
import logging
import math
import os
import socket
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
from contextlib import closing, contextmanager
from pathlib import Path
from typing import Any, Callable, Iterator

from orchestrator.catalog import FileRole
from orchestrator.config import TEXT_SLOTS
from orchestrator.hosts.base import HostError
from orchestrator.images import (IMAGES_LIMIT, ImageError, ImageInput, estimate_tokens,
                                 openai_messages, tool_message)
from orchestrator.placement import TextPlacement
from orchestrator.store import InstalledModel
from orchestrator.text_params import TextModelParams, context_bucket

log = logging.getLogger(__name__)

#: Parked conversations (part of the placement's ``host_ram_gib``).
CONVERSATION_CACHE_MIB = 512
#: The prompt path keeps converted dense weights in VRAM (part of ``gpu_base_vram_gib``).
PROMPT_WEIGHT_CACHE_MIB = 1536
ENGINE_ENV = {"STRATA_PF_W8A8_CACHE_MIB": str(PROMPT_WEIGHT_CACHE_MIB)}
#: Seconds without a sign of life after which Strata restarts its engine.
ENGINE_SILENCE_S = 120


class ContextLimitError(HostError):
    """A call asked for a larger context window than the model may use."""

    def __init__(self, window: int, maximum: int) -> None:
        super().__init__(f"context window {window} exceeds the model maximum {maximum}")
        self.window = window
        self.maximum = maximum


class ImageInputError(HostError):
    """A request's images are invalid, exceed their bounds, or the model cannot see them."""

    def __init__(self, message: str, *, vision: bool = True) -> None:
        super().__init__(message)
        #: False when the request failed only because the model has no vision projector.
        self.vision = vision


class TextHost:
    """Runs a split MoE GGUF chat model behind Strata's server."""

    modality = "text"

    def __init__(
        self,
        *,
        port: int = 8080,
        base_url: str | None = None,
        context: int = 4096,
        max_context: int | None = None,
        startup_timeout_s: float = 600.0,
        binary_dir: Path | None = None,
        main_gpu: int | None = None,
        placement: TextPlacement | None = None,
        vram_budget_gib: float | None = None,
    ) -> None:
        #: When ``base_url`` is set the host talks to an *external* server and never
        #: spawns a process.
        self.base_url = base_url.rstrip("/") if base_url else None
        self.port = port
        #: The window of a call that names none, and the server's at load.
        self.default_context = context
        #: Window of the running server (grows on demand, reset on load).
        self.context = context
        #: Optional external bound on the model's ``max_context`` (placement/memory).
        self.context_bound = max_context
        #: Reading and locking 20 GiB of experts takes over three minutes on a slow disk.
        self.startup_timeout_s = startup_timeout_s
        self.main_gpu = main_gpu
        #: VRAM/RAM costs of the model and the resolved device VRAM it may use.
        self.placement = placement
        self.vram_budget_gib = vram_budget_gib
        #: The provisioned Strata runtime (engine and server).
        self.binary_dir = binary_dir
        self._process: subprocess.Popen | None = None
        self._model: InstalledModel | None = None
        # In-flight calls hold a lease; a context restart waits for them to finish
        # and blocks new ones until the server is healthy again.
        self._lifecycle = threading.Condition()
        self._active = 0
        self._restarting = False

    # -- lifecycle ---------------------------------------------------------

    @property
    def loaded_model_id(self) -> str | None:
        return self._model.descriptor.id if self._model else None

    @property
    def pids(self) -> tuple[int, ...]:
        """The processes whose trees hold the model (see ``usage``)."""
        process = self._process
        return (process.pid,) if process is not None else ()

    @property
    def vision(self) -> bool:
        """True when the loaded model sees images (its catalog entry ships an mmproj)."""
        return self._model is not None and _sees_images(self._model)

    def reasoning_allowance(self, reasoning: str | None, budget: int | None = None) -> int:
        """Thinking tokens a call with ``reasoning`` gets on top of its ``max_tokens``.

        ``budget`` replaces the mode's allowance for a call that thinks (a caller's
        own thinking budget); a call that does not think gets none."""
        params = self._params()
        if budget is not None:
            return budget if params.thinks(reasoning) else 0
        return params.reasoning_allowance(reasoning)

    def image_tokens(self, images: list[ImageInput]) -> int:
        """Conservative prompt tokens of ``images`` (``/tokenize`` does not count them)."""
        vision = self._params().vision
        if not images:
            return 0
        if vision is None:
            raise ImageInputError("The text model cannot see images.", vision=False)
        return sum(estimate_tokens(image, vision.patch_px, vision.max_image_tokens)
                   for image in images)

    def _messages(self, messages: list[dict[str, Any]]) -> tuple[list[dict[str, Any]], int]:
        """Caller messages as server messages; returns them and the image count.

        Image parts (``{"type": "image", "data": <bytes>}``) are validated and sent
        as data URIs; a model without a projector rejects them.
        """
        try:
            converted, images = openai_messages(messages)
        except ImageError as exc:
            raise ImageInputError(str(exc)) from exc
        if images and not self.vision:
            raise ImageInputError("The text model cannot see images.", vision=False)
        return converted, len(images)

    def load(self, model: InstalledModel) -> None:
        if self._model and self._model.descriptor.id == model.descriptor.id:
            return
        self.unload()
        _parse_params(model.descriptor.params)
        self.context = self.default_context
        if self.base_url is None:
            try:
                self._start_server(model)
            except BaseException:
                # Startup may have spawned a process before failing or being interrupted.
                self.unload()
                raise
        self._model = model

    def unload(self) -> None:
        self._stop_process()
        self._model = None

    def _stop_process(self) -> None:
        if self._process is not None:
            if sys.platform == "win32" and type(self._process.pid) is int:
                # The engine is a child of the server: end both.
                subprocess.run(["taskkill", "/PID", str(self._process.pid), "/T", "/F"],
                               capture_output=True, check=False)
            self._process.terminate()
            try:
                self._process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                self._process.kill()
                self._process.wait(timeout=5)
            self._process = None

    # -- context window ----------------------------------------------------

    @property
    def max_context(self) -> int:
        """Largest window a call may request: the model's ``max_context``, further
        bounded by ``context_bound`` (placement), never below the default window."""
        limit = self._params().max_context
        if self.context_bound is not None:
            limit = min(limit, self.context_bound)
        return max(limit, self.default_context)

    def context_window(self, requested: int | None) -> int:
        """The window a call runs with; raises :class:`ContextLimitError` above the max."""
        window = self.default_context if requested is None else requested
        maximum = self.max_context
        if window > maximum:
            raise ContextLimitError(window, maximum)
        return window

    def ensure_context(self, window: int) -> None:
        """Make the running server's window cover ``window``; it never shrinks.

        A larger window restarts the server with the next power-of-two bucket
        (clamped to :attr:`max_context`) after in-flight calls finish; calls that
        arrive meanwhile wait. If the larger server cannot start, the previous
        window is restored and a ``HostError`` raised. An external server
        (``base_url``) manages its own context and is never restarted.
        """
        maximum = self.max_context
        if window > maximum:
            raise ContextLimitError(window, maximum)
        with self._lifecycle:
            if window <= self.context or self.base_url is not None:
                return
            model = self._model
            if model is None:
                raise HostError("no text model loaded")
            target = context_bucket(window, self.context, maximum)
            self._restarting = True
            try:
                while self._active:
                    self._lifecycle.wait()
                previous = self.context
                self._stop_process()
                self.context = target
                try:
                    self._start_server(model)
                except Exception as exc:
                    self._stop_process()
                    self.context = previous
                    try:
                        self._start_server(model)
                    except BaseException:
                        self.unload()
                        raise
                    raise HostError(
                        f"Strata could not grow its context to {target}: {exc}"
                    ) from exc
                except BaseException:
                    self.unload()
                    raise
            finally:
                self._restarting = False
                self._lifecycle.notify_all()

    @contextmanager
    def _lease(self) -> Iterator[None]:
        """Hold the running server for one call (no context restart meanwhile)."""
        with self._lifecycle:
            while self._restarting:
                self._lifecycle.wait()
            self._active += 1
        try:
            yield
        finally:
            with self._lifecycle:
                self._active -= 1
                self._lifecycle.notify_all()

    def _prepare(self, context_window: int | None) -> None:
        self.ensure_context(self.context_window(context_window))

    def _params(self) -> TextModelParams:
        if self._model is None:
            return TextModelParams(context=self.default_context,
                                   max_context=self.default_context)
        return _parse_params(self._model.descriptor.params)

    def __del__(self) -> None:
        """Safety net: never leave a server holding VRAM."""
        try:
            self.unload()
        except Exception:  # noqa: BLE001 - interpreter shutdown
            pass

    # -- inference ---------------------------------------------------------

    def count_tokens(self, text: str) -> int:
        """Tokens of ``text``; holds the server, which another call may want to restart."""
        with self._lease():
            tokens = self._post("/tokenize", {"content": text}).get("tokens")
        if not isinstance(tokens, list):
            raise HostError("unexpected tokenize payload")
        return len(tokens)

    def _payload(
        self,
        messages: list[dict[str, Any]],
        *,
        max_tokens: int,
        temperature: float | None,
        reasoning: str | None = None,
        stream: bool = False,
        conversation_id: str | None = None,
        reasoning_budget: int | None = None,
    ) -> dict[str, Any]:
        """Build a completion payload from the request and the model's params.

        ``reasoning`` (``None`` = the model's default mode) maps onto the model's
        declared control (template kwargs) and picks its sampling set; an explicit
        ``temperature`` overrides the set's. ``max_tokens`` is the answer's budget:
        a reasoning call gets its mode's thinking allowance on top, and
        the server ends thinking once the allowance is spent
        (``reasoning_budget_tokens``), so thinking never leaves the answer empty.
        ``reasoning_budget`` replaces the mode's allowance (see
        :meth:`reasoning_allowance`).
        """
        params = self._params()
        mode = params.mode(reasoning)
        allowance = self.reasoning_allowance(mode, reasoning_budget)
        payload: dict[str, Any] = {
            "model": self._model_name(),
            "messages": messages,
            "max_tokens": max_tokens + allowance,
            **params.sampling(mode, temperature),
            "stream": stream,
        }
        if allowance:
            payload["reasoning_budget_tokens"] = allowance
        template_kwargs = params.template_kwargs(mode)
        if template_kwargs:
            payload["chat_template_kwargs"] = template_kwargs
        return payload

    def chat(
        self,
        messages: list[dict[str, str]],
        *,
        json_schema: dict[str, Any] | None = None,
        max_tokens: int = 512,
        temperature: float | None = None,
        reasoning: str | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
        reasoning_budget: int | None = None,
    ) -> str:
        """One non-streaming completion. Returns the assistant text (no reasoning)."""
        converted, _ = self._messages(messages)
        self._prepare(context_window)
        payload = self._payload(
            converted, max_tokens=max_tokens, temperature=temperature, reasoning=reasoning,
            conversation_id=conversation_id, reasoning_budget=reasoning_budget,
        )
        if json_schema is not None:
            payload["response_format"] = {
                "type": "json_schema",
                "json_schema": {"name": "response", "schema": json_schema, "strict": True},
            }
        with self._lease():
            data = self._post("/v1/chat/completions", payload)
        try:
            return data["choices"][0]["message"].get("content") or ""
        except (KeyError, IndexError, TypeError, AttributeError) as exc:
            raise HostError(f"unexpected completion payload: {data!r}") from exc

    def chat_with_tools(
        self,
        messages: list[dict[str, str]],
        registry: Any,
        *,
        max_tokens: int = 512,
        temperature: float | None = None,
        max_rounds: int = 4,
        reasoning: str | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
        reasoning_budget: int | None = None,
    ) -> tuple[str, list[Any]]:
        """Run a completion, executing any tool calls the model requests.

        Returns ``(final_text, calls)``. The loop is bounded by ``max_rounds``
        so a model that keeps calling tools cannot spin forever. Assistant
        tool-call messages go back to the model with their role, content,
        tool calls and any ``reasoning_content``, so thinking survives across
        tool rounds without ever reaching the returned text.

        A tool returns images with a top-level ``images`` list of image parts in
        its result object; they reach the model as image parts of the tool message
        (see :func:`orchestrator.images.tool_message`).
        """
        converted, used = self._messages(messages)  # Validate before a context restart.
        self._prepare(context_window)
        with self._lease():
            return self._chat_with_tools(
                converted, registry, max_tokens=max_tokens, temperature=temperature,
                max_rounds=max_rounds, reasoning=reasoning, images=used,
                conversation_id=conversation_id, reasoning_budget=reasoning_budget,
            )

    def _chat_with_tools(
        self,
        messages: list[dict[str, Any]],
        registry: Any,
        *,
        max_tokens: int,
        temperature: float | None,
        max_rounds: int,
        reasoning: str | None,
        images: int,
        conversation_id: str | None,
        reasoning_budget: int | None,
    ) -> tuple[str, list[Any]]:
        from orchestrator.tools import ToolCall  # noqa: PLC0415

        conversation: list[dict[str, Any]] = list(messages)
        budget = [IMAGES_LIMIT - images]
        calls: list[ToolCall] = []
        tools = registry.specs()

        for _ in range(max_rounds):
            payload = self._payload(
                conversation, max_tokens=max_tokens, temperature=temperature,
                reasoning=reasoning, conversation_id=conversation_id,
                reasoning_budget=reasoning_budget,
            )
            if tools:
                payload["tools"] = tools
                payload["tool_choice"] = "auto"

            data = self._post("/v1/chat/completions", payload)
            try:
                message = data["choices"][0]["message"]
            except (KeyError, IndexError, TypeError) as exc:
                raise HostError(f"unexpected completion payload: {data!r}") from exc

            requested = message.get("tool_calls") or []
            if not requested:
                return message.get("content") or "", calls

            # Only chat-message fields go back; reasoning stays in the history only.
            conversation.append({key: message[key] for key in (
                "role", "content", "reasoning_content", "tool_calls") if key in message})
            for raw in requested:
                function = raw.get("function") or {}
                name = function.get("name", "")
                try:
                    arguments = json.loads(function.get("arguments") or "{}")
                except json.JSONDecodeError:
                    arguments = {}
                result = registry.invoke(name, arguments)
                call = ToolCall(id=raw.get("id", ""), name=name, arguments=arguments, result=result)
                calls.append(call)
                conversation.append(tool_message(call.id, result, vision=self.vision,
                                                 budget=budget))

        # Out of rounds: ask once more without tools so we always get text.
        payload = self._payload(
            conversation, max_tokens=max_tokens, temperature=temperature, reasoning=reasoning,
            conversation_id=conversation_id, reasoning_budget=reasoning_budget,
        )
        data = self._post("/v1/chat/completions", payload)
        try:
            return data["choices"][0]["message"].get("content") or "", calls
        except (KeyError, IndexError, TypeError) as exc:
            raise HostError(f"unexpected completion payload: {data!r}") from exc

    def chat_round(
        self,
        messages: list[dict[str, Any]],
        tools: list[dict[str, Any]],
        *,
        max_tokens: int = 512,
        temperature: float | None = None,
        reasoning: str | None = None,
        reasoning_budget: int | None = None,
        parallel_tool_calls: bool | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
        on_text: Callable[[str], None] | None = None,
        should_stop: Callable[[], bool] | None = None,
    ) -> dict[str, Any]:
        """ONE model round of a caller's own agent loop; tool calls are returned,
        never executed.

        ``messages`` is the whole history, as the caller keeps it: earlier rounds
        come back as assistant messages with their ``tool_calls`` (``arguments``
        exactly as returned) and ``reasoning_content``, followed by one ``tool``
        message per call (``tool_call_id``; content text or text and image parts).
        The server still holds the history, so only the new messages are processed.

        Returns ``{"text", "reasoning", "tool_calls": [{"id", "name",
        "arguments"}], "finish_reason", "timings"}``; ``arguments`` is the
        model's JSON text, which the caller parses (and sends back unchanged).
        ``reasoning_budget`` replaces the mode's thinking allowance;
        ``parallel_tool_calls`` lets the model request several calls in a round.
        ``should_stop`` abandons the round (the result holds what arrived).
        """
        converted, _ = self._messages(messages)
        self._prepare(context_window)
        payload = self._payload(
            converted, max_tokens=max_tokens, temperature=temperature, reasoning=reasoning,
            stream=True, conversation_id=conversation_id, reasoning_budget=reasoning_budget,
        )
        if tools:
            payload["tools"] = tools
            payload["tool_choice"] = "auto"
            if parallel_tool_calls is not None:
                payload["parallel_tool_calls"] = parallel_tool_calls
        text: list[str] = []
        thought: list[str] = []
        calls: dict[int, dict[str, str]] = {}
        finish: str | None = None
        timings: dict[str, Any] | None = None
        with self._lease():
            stream = (self._sse_chunks(payload, should_stop=should_stop)
                      if should_stop is not None else self._sse_chunks(payload))
            with closing(stream):
                try:
                    for chunk in stream:
                        if should_stop is not None and should_stop():
                            break
                        if isinstance(chunk.get("timings"), dict):
                            timings = chunk["timings"]
                        try:
                            choice = chunk["choices"][0]
                        except (KeyError, IndexError, TypeError):
                            continue
                        finish = choice.get("finish_reason") or finish
                        delta = choice.get("delta") or {}
                        content = delta.get("content")
                        if isinstance(content, str) and content:
                            text.append(content)
                            if on_text is not None:
                                on_text(content)
                        reasoning_delta = delta.get("reasoning_content")
                        if isinstance(reasoning_delta, str) and reasoning_delta:
                            thought.append(reasoning_delta)
                        for raw in delta.get("tool_calls") or []:
                            call = calls.setdefault(raw.get("index", 0),
                                                    {"id": "", "name": "", "arguments": ""})
                            if raw.get("id"):
                                call["id"] = raw["id"]
                            function = raw.get("function") or {}
                            if function.get("name"):
                                call["name"] = function["name"]
                            if function.get("arguments"):
                                call["arguments"] += function["arguments"]
                except (HostError, OSError, http.client.HTTPException, ValueError):
                    if should_stop is None or not should_stop():
                        raise
        return {"text": "".join(text), "reasoning": "".join(thought),
                "tool_calls": [calls[index] for index in sorted(calls)],
                "finish_reason": finish, "timings": timings}

    def stream_chat(
        self,
        messages: list[dict[str, str]],
        *,
        max_tokens: int = 512,
        temperature: float | None = None,
        json_schema: dict[str, Any] | None = None,
        should_stop: Callable[[], bool] | None = None,
        reasoning: str | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
        reasoning_budget: int | None = None,
    ) -> Iterator[str]:
        """Stream plain or schema-constrained text, with interruptible body reads.

        Only answer ``content`` deltas are yielded; ``reasoning_content`` is dropped.
        """
        converted, _ = self._messages(messages)
        self._prepare(context_window)
        payload = self._payload(
            converted, max_tokens=max_tokens, temperature=temperature, reasoning=reasoning,
            stream=True, conversation_id=conversation_id, reasoning_budget=reasoning_budget,
        )
        if json_schema is not None:
            payload["response_format"] = {
                "type": "json_schema",
                "json_schema": {"name": "response", "schema": json_schema, "strict": True},
            }
        with self._lease():
            yield from self._stream_content(payload, should_stop)

    def _stream_content(
        self, payload: dict[str, Any], should_stop: Callable[[], bool] | None,
    ) -> Iterator[str]:
        stream = (self._sse_chunks(payload, should_stop=should_stop)
                  if should_stop is not None else self._sse_chunks(payload))
        with closing(stream):
            for chunk in stream:
                if should_stop is not None and should_stop():
                    return
                try:
                    delta = chunk["choices"][0]["delta"].get("content")
                except (KeyError, IndexError, TypeError):
                    continue
                if delta:
                    yield delta

    def stream_chat_with_tools(
        self,
        messages: list[dict[str, str]],
        registry: Any,
        *,
        max_tokens: int = 512,
        temperature: float | None = None,
        max_rounds: int = 4,
        on_text: Any = None,
        should_stop: Callable[[], bool] | None = None,
        reasoning: str | None = None,
        context_window: int | None = None,
        conversation_id: str | None = None,
        reasoning_budget: int | None = None,
    ) -> tuple[str, list[Any]]:
        """Stream a completion, executing tool calls, reporting text as it arrives.

        ``on_text(chunk)`` is called for every text delta, so the caller can
        speak while the model is still writing. ``should_stop()`` is polled
        between deltas and by a transport watcher while reads stall; when it
        returns True the stream is abandoned and the
        text received so far is returned. That is what makes barge-in possible:
        the caller stops generation the moment the player speaks.

        The stop callback must be thread-safe and non-blocking. Cancellation
        interrupts response-body reads, not urllib's connection/header setup
        or a tool invocation already in progress.

        Tool calls arrive as deltas too (``function.arguments`` is a partial
        string), so they are accumulated per index and executed once the round
        finishes. Returns ``(full_text, calls)``.

        ``reasoning_content`` deltas never reach ``on_text`` or the returned
        text; a tool round's reasoning is sent back with its assistant message.
        Tool-returned images work as in :meth:`chat_with_tools`.
        """
        converted, used = self._messages(messages)
        self._prepare(context_window)
        with self._lease():
            return self._stream_chat_with_tools(
                converted, registry, max_tokens=max_tokens, temperature=temperature,
                max_rounds=max_rounds, on_text=on_text, should_stop=should_stop,
                reasoning=reasoning, images=used, conversation_id=conversation_id,
                reasoning_budget=reasoning_budget,
            )

    def _stream_chat_with_tools(
        self,
        messages: list[dict[str, Any]],
        registry: Any,
        *,
        max_tokens: int,
        temperature: float | None,
        max_rounds: int,
        on_text: Any,
        should_stop: Callable[[], bool] | None,
        reasoning: str | None,
        images: int,
        conversation_id: str | None,
        reasoning_budget: int | None,
    ) -> tuple[str, list[Any]]:
        from orchestrator.tools import ToolCall  # noqa: PLC0415

        conversation: list[dict[str, Any]] = list(messages)
        budget = [IMAGES_LIMIT - images]
        calls: list[ToolCall] = []
        tools = registry.specs()
        full_text = ""
        stopped = threading.Event()

        def stop_requested() -> bool:
            if not stopped.is_set() and should_stop is not None and should_stop():
                stopped.set()
            return stopped.is_set()

        def chunks(payload: dict[str, Any]) -> Iterator[dict[str, Any]]:
            if stop_requested():
                return
            # Keep the one-argument fake/override interface when no stop callback is used.
            stream = (
                self._sse_chunks(payload, should_stop=stop_requested)
                if should_stop is not None else self._sse_chunks(payload)
            )
            with closing(stream):
                try:
                    acknowledged = False
                    for chunk in stream:
                        # Invocation/registry receipt is not model delivery. A
                        # continuation response is evidence its results reached
                        # the model endpoint, even if cancellation follows.
                        if not acknowledged and calls:
                            delivered = getattr(registry, "results_delivered", None)
                            if delivered is not None:
                                delivered(calls)
                            acknowledged = True
                        yield chunk
                except (HostError, OSError, http.client.HTTPException, ValueError):
                    if not stop_requested():
                        raise

        for _ in range(max_rounds):
            if stop_requested():
                return full_text, calls
            payload = self._payload(
                conversation, max_tokens=max_tokens, temperature=temperature,
                reasoning=reasoning, stream=True, conversation_id=conversation_id,
                reasoning_budget=reasoning_budget,
            )
            if tools:
                payload["tools"] = tools
                payload["tool_choice"] = "auto"

            text_parts: list[str] = []
            thought_parts: list[str] = []
            tool_buf: dict[int, dict[str, str]] = {}
            with closing(chunks(payload)) as stream:
                for chunk in stream:
                    if stop_requested():
                        break
                    try:
                        delta = chunk["choices"][0].get("delta") or {}
                    except (KeyError, IndexError, TypeError):
                        continue
                    content = delta.get("content")
                    if content:
                        text_parts.append(content)
                        if on_text is not None:
                            on_text(content)
                    thought = delta.get("reasoning_content")
                    if isinstance(thought, str) and thought:
                        thought_parts.append(thought)
                    for raw in delta.get("tool_calls") or []:
                        index = raw.get("index", 0)
                        slot = tool_buf.setdefault(
                            index, {"id": "", "name": "", "arguments": ""}
                        )
                        if raw.get("id"):
                            slot["id"] = raw["id"]
                        function = raw.get("function") or {}
                        if function.get("name"):
                            slot["name"] = function["name"]
                        if function.get("arguments"):
                            slot["arguments"] += function["arguments"]

            text = "".join(text_parts)
            full_text += text
            if stop_requested() or not tool_buf:
                return full_text, calls

            # Execute the round's tool calls, then let the model continue. The
            # round's reasoning goes back with it (the server round-trips
            # reasoning_content into the template); it never joins the text.
            assistant: dict[str, Any] = {
                "role": "assistant",
                "content": text or None,
                "tool_calls": [
                    {
                        "id": tool_buf[i]["id"],
                        "type": "function",
                        "function": {
                            "name": tool_buf[i]["name"],
                            "arguments": tool_buf[i]["arguments"],
                        },
                    }
                    for i in sorted(tool_buf)
                ],
            }
            if thought_parts:
                assistant["reasoning_content"] = "".join(thought_parts)
            conversation.append(assistant)
            for index in sorted(tool_buf):
                slot = tool_buf[index]
                try:
                    arguments = json.loads(slot["arguments"] or "{}")
                except json.JSONDecodeError:
                    arguments = {}
                if stop_requested():
                    return full_text, calls
                result = registry.invoke(slot["name"], arguments)
                call = ToolCall(
                    id=slot["id"], name=slot["name"], arguments=arguments, result=result
                )
                calls.append(call)
                conversation.append(tool_message(call.id, result, vision=self.vision,
                                                 budget=budget))

        # Out of rounds: ask once more without tools so we always get text.
        if stop_requested():
            return full_text, calls
        payload = self._payload(
            conversation, max_tokens=max_tokens, temperature=temperature,
            reasoning=reasoning, stream=True, conversation_id=conversation_id,
            reasoning_budget=reasoning_budget,
        )
        with closing(chunks(payload)) as stream:
            for chunk in stream:
                if stop_requested():
                    break
                try:
                    delta = chunk["choices"][0].get("delta") or {}
                except (KeyError, IndexError, TypeError):
                    continue
                content = delta.get("content")
                if content:
                    full_text += content
                    if on_text is not None:
                        on_text(content)
        return full_text, calls

    def _sse_chunks(
        self,
        payload: dict[str, Any],
        should_stop: Callable[[], bool] | None = None,
    ) -> Iterator[dict[str, Any]]:
        """Yield SSE chunks, interrupting stalled body reads on cancellation.

        CPython urllib exposes the response socket through ``fp.raw._sock``.
        The watcher shuts that socket down: closing a buffered response
        on the watcher can deadlock on the reader's lock. The reader owns close
        and always signals/joins the watcher, including on generator.close().
        Windows also requires CPython's socket._real_close() to wake recv;
        socket.close() defers handle closure while the response owns a makefile.
        """
        if should_stop is not None and should_stop():
            return
        request = urllib.request.Request(
            f"{self._base()}/v1/chat/completions",
            data=json.dumps(payload).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        cancelled = threading.Event()
        try:
            with urllib.request.urlopen(request, timeout=300) as response:
                finished = threading.Event()
                watcher: threading.Thread | None = None
                watcher_errors: list[Exception] = []
                if should_stop is not None:
                    transport_socket = response.fp.raw._sock

                    def watch() -> None:
                        while not finished.is_set():
                            try:
                                stop = should_stop()
                            except Exception as exc:
                                watcher_errors.append(exc)
                                stop = True
                            if stop:
                                cancelled.set()
                                try:
                                    transport_socket.shutdown(socket.SHUT_RDWR)
                                except OSError:
                                    pass  # EOF/close may have won the race.
                                if sys.platform == "win32":
                                    transport_socket._real_close()
                                return
                            if finished.wait(0.02):
                                return

                    watcher = threading.Thread(target=watch, name="text-sse-cancel")
                    watcher.start()
                try:
                    for raw in response:
                        if cancelled.is_set() or (should_stop is not None and should_stop()):
                            cancelled.set()
                            break
                        line = raw.decode("utf-8").strip()
                        if not line.startswith("data:"):
                            continue
                        body = line[5:].strip()
                        if body == "[DONE]":
                            break
                        try:
                            chunk = json.loads(body)
                        except json.JSONDecodeError:
                            continue
                        if isinstance(chunk, dict) and chunk.get("error"):
                            raise HostError(f"text model failed: {chunk['error']}")
                        yield chunk
                finally:
                    finished.set()
                    if watcher is not None:
                        watcher.join()
                    if watcher_errors:
                        raise watcher_errors[0]
        except (OSError, http.client.HTTPException, ValueError) as exc:
            if cancelled.is_set() or (should_stop is not None and should_stop()):
                return
            if isinstance(exc, ValueError):
                raise
            raise HostError(f"stream failed: {exc}") from exc

    def run(self, spec: dict[str, Any]) -> str:
        """Host contract entry point: ``spec`` carries ``messages``."""
        temperature = spec.get("temperature")
        return self.chat(
            spec["messages"],
            json_schema=spec.get("json_schema"),
            max_tokens=int(spec.get("max_tokens", 512)),
            temperature=float(temperature) if temperature is not None else None,
            reasoning=spec.get("reasoning"),
            context_window=spec.get("context_window"),
            conversation_id=spec.get("conversation_id"),
        )

    # -- internals ---------------------------------------------------------

    def _base(self) -> str:
        return self.base_url or f"http://127.0.0.1:{self.port}"

    def _model_name(self) -> str:
        if self._model is None:
            raise HostError("no text model loaded")
        return self._model.descriptor.id

    def _post(self, path: str, payload: dict[str, Any]) -> dict[str, Any]:
        request = urllib.request.Request(
            f"{self._base()}{path}",
            data=json.dumps(payload).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        try:
            with urllib.request.urlopen(request, timeout=300) as response:
                return json.loads(response.read().decode("utf-8"))
        except urllib.error.HTTPError as exc:
            detail = exc.read().decode("utf-8", errors="replace")
            raise HostError(f"HTTP {exc.code} from {path}: {detail}") from exc
        except urllib.error.URLError as exc:
            raise HostError(f"cannot reach {self._base()}: {exc}") from exc

    def resize_vram(self, gib: float, free_gib: float) -> float:
        """Grow (or, negative, shrink) the expert cache by ``gib``; ``free_gib`` is free now.

        Works between requests (< 0.1 s to shrink, ~0.5 s to grow) and never grows past the
        cache the server started with. Returns the VRAM budget the model uses from now on.
        """
        assert self.placement is not None and self.vram_budget_gib is not None
        plan = self.placement.plan(self.vram_budget_gib,
                                   max(0, self.context - self.default_context))
        wanted = max(0.0, plan.expert_cache_gib + gib)
        cache, free = self._keep_vram_free(free_gib - gib)
        if cache - wanted > 1 / 1024:  # More than a rounded MiB.
            # The engine takes "free" from CUDA, which can miss other programs' memory on
            # Windows (1.8 GiB too much beside the picture model: nothing was given back,
            # exp. 0124). Ask again in its own numbers.
            cache, _ = self._keep_vram_free(free + cache - wanted)
        time.sleep(0.2)  # The driver reports the freed memory a moment later.
        self.vram_budget_gib = plan.vram_gib - plan.expert_cache_gib + cache
        return self.vram_budget_gib

    def _keep_vram_free(self, gib: float) -> tuple[float, float]:
        """The engine resizes until it sees ``gib`` free; returns its (cache, free) in GiB."""
        request = urllib.request.Request(
            f"{self._base()}/v1/vram", headers={"Content-Type": "application/json"},
            data=json.dumps({"reserve_mib": math.ceil(round(max(0.0, gib) * 1024, 3))}).encode())
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                answer = json.load(response)
            return int(answer["expert_cache_mib"]) / 1024, int(answer["vram_free_mib"]) / 1024
        except (OSError, ValueError, KeyError, TypeError) as exc:
            raise HostError(f"The text server did not resize its VRAM: {exc}") from exc

    def _start_server(self, model: InstalledModel) -> None:
        engine, script = self._runtime_file("strata.exe"), self._runtime_file("serve/server.py")
        control = script.parents[1]
        shard, table = model.role_file(FileRole.MODEL), model.role_file(FileRole.PART)
        for path in (shard, table):
            if path is None or not path.is_file():
                raise HostError(f"GGUF not found for {model.descriptor.id}: {path}")
        dense, pack = self._prepare_model(control, shard)
        config = pack / "server.json"
        config.write_text(json.dumps(self._server_config(
            model, engine, control, table, dense, pack), indent=1), encoding="utf-8")
        home = pack / "home"
        home.mkdir(exist_ok=True)
        output = _debug_log()
        try:
            self._process = subprocess.Popen(
                [str(control / "python/python.exe"), str(script), "--engine", "strata",
                 "--config", str(config), "--host", "127.0.0.1", "--port", str(self.port),
                 "--offline", "--no-api-key"],
                cwd=str(control),
                env={**os.environ, "STRATA_HOME": str(home), "STRATA_DATA_DIR": str(home),
                     "STRATA_OFFLINE": "1", "PYTHONUTF8": "1", "PYTHONNOUSERSITE": "1"},
                stdout=output if output is not None else subprocess.DEVNULL,
                stderr=subprocess.STDOUT)
        finally:
            if output is not None:
                output.close()  # The child holds its own handle.
        self._wait_for_health()

    def _runtime_file(self, name: str) -> Path:
        found = next(self.binary_dir.rglob(name), None) if self.binary_dir else None
        if found is None:
            raise HostError(f"Managed text runtime is not ready: {name} is missing")
        return found

    def _prepare_model(self, control: Path, shard: Path) -> tuple[Path, Path]:
        """The engine's view of the model, made once (~30 s, 3.5 GB) beside the shard."""
        dense, pack = shard.with_name("strata-dense.gguf"), shard.with_name("strata-pack")
        # The last file the preparation writes: an interrupted one starts over.
        if not (pack / "native_experts.txt").is_file():
            result = subprocess.run(
                [str(control / "python/python.exe"), "-I",
                 str(Path(__file__).with_name("strata_prepare.py")),
                 str(control), str(shard), str(dense), str(pack)],
                capture_output=True, text=True, encoding="utf-8", errors="replace", check=False)
            if result.returncode:
                raise HostError("Strata could not prepare the model: "
                                f"{(result.stdout + result.stderr)[-600:]}")
        return dense, pack

    def _server_config(self, model: InstalledModel, engine: Path, control: Path, table: Path,
                       dense: Path, pack: Path) -> dict[str, Any]:
        if self.placement is None or self.vram_budget_gib is None:
            raise HostError("The text model needs a placement profile and the resolved "
                            "VRAM budget")
        # The same pure plan the resolver costed and admission reserved; a window grown
        # past the default keeps the budget and shrinks the expert cache instead.
        plan = self.placement.plan(self.vram_budget_gib,
                                   max(0, self.context - self.default_context))
        if not plan.fits_vram:
            raise HostError(f"Text model needs {plan.vram_gib:.2f} GiB VRAM; "
                            f"budget is {self.vram_budget_gib:.2f} GiB")
        config: dict[str, Any] = {
            "exe": str(engine), "cwd": str(control), "tokenizer": str(pack / "tokenizer"),
            "model_name": model.descriptor.id, "arch": "qwen4exp",
            "log": str(pack / "home" / "engine.log"), "lib_dirs": [], "port": self.port,
            "drafting": "off", "parallel": TEXT_SLOTS,
            "gpu": self.main_gpu or 0, "gpus_asked": True,
            "open_browser": False, "vram_elastic": True, "engine_silence_s": ENGINE_SILENCE_S, "env": ENGINE_ENV,
            "args": ["--pack", str(pack), "--native", str(dense),
                     "--native-dense-gguf", str(dense), "--ple-gguf", str(table),
                     "--expert-profile", str(pack / "expert-profile.bin"),
                     "--expert-cache", str(self.placement.cached_experts(plan)),
                     "--prefill", "4096", "--kv", "int8", "--spec", "2",
                     "--conversation-cache-mib", str(CONVERSATION_CACHE_MIB),
                     "--max-context", str(self.context)]}
        if _sees_images(model):
            projector = model.role_file(FileRole.MMPROJ)
            if projector is None or not projector.is_file():
                raise HostError(f"vision projector not found for {model.descriptor.id}: "
                                f"{projector}")
            vision = _parse_params(model.descriptor.params).vision
            assert vision is not None  # The catalog requires params.vision with an mmproj.
            config["args"].append("--vision")
            # On the CPU: 9 s for a picture, but no VRAM taken from the game. "elastic": it
            # starts with a picture and stops 120 s after the last one (1 GiB of RAM).
            config["vision"] = {
                "exe": str(engine.with_name("strata-vision.exe")), "mmproj": str(projector),
                "model": str(dense), "gpu": False, "elastic": True,
                "max_tokens": vision.max_image_tokens,
                "threads": 4}
        return config

    def _wait_for_health(self) -> None:
        deadline = time.monotonic() + self.startup_timeout_s
        while time.monotonic() < deadline:
            if self._process is not None and self._process.poll() is not None:
                raise HostError(f"Strata exited with code {self._process.returncode}")
            try:
                with urllib.request.urlopen(f"{self._base()}/health", timeout=2) as r:
                    if r.status == 200:
                        return
            except (urllib.error.URLError, OSError):
                time.sleep(0.5)
        raise HostError(f"Strata was not ready within {self.startup_timeout_s:.0f} s")


def _sees_images(model: InstalledModel) -> bool:
    """Only a real catalog descriptor with an mmproj download sees images."""
    return getattr(model.descriptor, "vision", False) is True


def _parse_params(params: dict[str, Any]) -> TextModelParams:
    try:
        return TextModelParams.parse(params)
    except ValueError as exc:
        raise HostError(f"invalid text model params: {exc}") from exc


#: Directory for the server's log (opt-in, like ``ECHOCRADLE_VISUAL_DEBUG_DIR``).
DEBUG_DIR_ENV = "ECHOCRADLE_TEXT_DEBUG_DIR"


def _debug_log() -> Any:
    """An append handle on ``$ECHOCRADLE_TEXT_DEBUG_DIR/strata-server.log``, or ``None``."""
    root = os.environ.get(DEBUG_DIR_ENV)
    if not root:
        return None
    path = Path(root).resolve()
    path.mkdir(parents=True, exist_ok=True)
    return (path / "strata-server.log").open("ab")
