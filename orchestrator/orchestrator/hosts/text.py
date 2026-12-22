"""Text host: drives an OpenAI-compatible chat endpoint.

The design doc standardises on **llama.cpp ``llama-server``** (router mode) and
keeps Ollama as an optional convenience front-end (exp. 0101). Both speak the
same ``/v1/chat/completions`` API, so this host is written against that
interface and does not care which one is behind it.

The host owns the server process lifecycle: it downloads the llama.cpp binary
and the GGUF on demand, starts ``llama-server``, waits for ``/health``, and
stops it on unload. Structured output uses ``response_format`` with a JSON
schema, because LLM output is untrusted (Golden Rule 5).

Every call names its reasoning mode and, optionally, the context window it
needs (see :mod:`orchestrator.text_params`). n_ctx (per slot) only grows: a
call needing more than the running n_ctx restarts the server with a larger
power-of-two bucket (bounded by the model's ``max_context``) once in-flight
calls have finished.

Prompt caching is tied to conversations (exp. 0118). The server runs ``slots``
slots (``resources.text_slots``, default 5) over ONE unified KV pool of n_ctx
tokens (no extra KV VRAM; a hybrid model adds its small recurrent state per
slot). Slot 0 runs one-shot calls. A call that names a ``conversation_id`` runs
in that conversation's own slot, whose KV cache still holds it, so a turn
processes only its new tokens (~1 s instead of ~30 s for a 9.5k-token history on
the L4). Conversations get slots 1..slots-1; when all are taken, the least
recently used conversation gives up its slot. When the slots together exceed
the pool, llama-server drops idle slots' KV (the call still succeeds). A slot
whose content is replaced is saved to the host-RAM prompt cache and restored
from it when its prompt returns.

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
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
import zipfile
from collections import OrderedDict
from contextlib import closing, contextmanager
from dataclasses import replace
from pathlib import Path
from typing import Any, Callable, Iterator

from orchestrator.catalog import FileRole, ModelDescriptor
from orchestrator.hosts.base import HostError
from orchestrator.images import (IMAGES_LIMIT, ImageError, ImageInput, estimate_tokens,
                                 openai_messages, tool_message)
from orchestrator.paths import model_store_dir
from orchestrator.placement import TextPlacement
from orchestrator.runtimes import RuntimeCatalog, RuntimeDescriptor
from orchestrator.store import InstalledModel
from orchestrator.text_params import TextModelParams, context_bucket

log = logging.getLogger(__name__)

#: llama-server slot of one-shot calls; conversations use the slots after it.
ONE_SHOT_SLOT = 0
#: Slots when the caller names none (``resources.text_slots``).
DEFAULT_SLOTS = 5
#: Host-RAM prompt cache cap (MiB). Qwen4 entries with 2 checkpoints: ~0.45 GiB per
#: 9.5k-token conversation, ~0.2 GiB per one-shot; 2 GiB kept two alternating NPC
#: conversations and four one-shots restorable (exp. 0118). Placement
#: ``host_ram_gib`` includes it.
PROMPT_CACHE_MIB = 2048
#: Context checkpoints per slot: a hybrid (recurrent) model reuses a prefix only
#: from a checkpoint, and a conversation turn needs only the latest one (at the end
#: of the previous prompt). Each costs the ~63 MiB recurrent state in every saved
#: prompt-cache entry, so 8 made one conversation fill a 1 GiB cache (exp. 0118).
CONTEXT_CHECKPOINTS = 2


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
    """Runs a GGUF chat model behind ``llama-server``."""

    modality = "text"

    def __init__(
        self,
        *,
        port: int = 8080,
        base_url: str | None = None,
        n_gpu_layers: int = 99,
        context: int = 4096,
        max_context: int | None = None,
        startup_timeout_s: float = 180.0,
        binary_dir: Path | None = None,
        runtime: RuntimeDescriptor | None = None,
        provision_on_load: bool = True,
        main_gpu: int | None = None,
        placement: TextPlacement | None = None,
        vram_budget_gib: float | None = None,
        slots: int = DEFAULT_SLOTS,
    ) -> None:
        if type(slots) is not int or slots < 2:
            raise ValueError("slots must be an integer of at least 2")
        #: When ``base_url`` is set the host talks to an *external* server
        #: (e.g. a running Ollama) and never spawns a process.
        self.base_url = base_url.rstrip("/") if base_url else None
        self.port = port
        self.n_gpu_layers = n_gpu_layers
        #: The window of a call that names none, and n_ctx at load.
        self.default_context = context
        #: n_ctx of the running server (grows on demand, reset on load).
        self.context = context
        #: Optional external bound on the model's ``max_context`` (placement/memory).
        self.context_bound = max_context
        self.startup_timeout_s = startup_timeout_s
        self.runtime = runtime if runtime is not None else RuntimeCatalog.default().get("llama.cpp")
        self.provision_on_load = provision_on_load
        self.main_gpu = main_gpu
        #: VRAM/RAM split profile (costing this host's slots) and the resolved
        #: device VRAM it may use.
        self.placement = replace(placement, slots=slots) if placement else None
        self.vram_budget_gib = vram_budget_gib
        self.binary_dir = binary_dir or self.runtime.cache_dir(model_store_dir())
        #: llama-server ``-np``: slot 0 for one-shots, the rest one conversation each.
        self.slots = slots
        #: conversation_id -> slot, least recently used first.
        self._conversations: OrderedDict[str, int] = OrderedDict()
        self._slot_lock = threading.Lock()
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
    def vision(self) -> bool:
        """True when the loaded model sees images (its catalog entry ships an mmproj)."""
        return self._model is not None and _sees_images(self._model)

    def slot(self, conversation_id: str | None) -> int | None:
        """The slot a call runs in (``id_slot``); ``None`` for an external server.

        One-shots use :data:`ONE_SHOT_SLOT`. A conversation keeps its slot while
        it is among the ``slots - 1`` most recently used; a new conversation takes
        a free slot, else the least recently used conversation's (whose cache then
        waits in the RAM prompt cache).
        """
        if self.base_url is not None:
            return None
        if conversation_id is None:
            return ONE_SHOT_SLOT
        with self._slot_lock:
            slot = self._conversations.get(conversation_id)
            if slot is not None:
                self._conversations.move_to_end(conversation_id)
                return slot
            taken = set(self._conversations.values())
            free = [n for n in range(1, self.slots) if n not in taken]
            if free:
                slot = free[0]
            else:
                _, slot = self._conversations.popitem(last=False)
            self._conversations[conversation_id] = slot
            return slot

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
        """Caller messages as llama-server messages; returns them and the image count.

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

    def ram_used_gib(self) -> float | None:
        """RAM the loaded server holds now: a split's experts are file pages that enter
        RAM as requests first touch them, long after the load (None: unknown)."""
        process = self._process
        counters = _memory_counters(process.pid) if process is not None else None
        return counters[0] / 2 ** 30 if counters is not None else None

    def _stop_process(self) -> None:
        if self._process is not None:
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
        """Make the running server's n_ctx cover ``window``; it never shrinks.

        A larger window restarts llama-server with the next power-of-two bucket
        (clamped to :attr:`max_context`) after in-flight calls finish; calls that
        arrive meanwhile wait. If the larger server cannot start, the previous
        n_ctx is restored and a ``HostError`` raised. An external server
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
                        f"llama-server could not grow its context to {target}: {exc}"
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
        """Safety net: never leave a llama-server holding VRAM."""
        try:
            self.unload()
        except Exception:  # noqa: BLE001 - interpreter shutdown
            pass

    # -- inference ---------------------------------------------------------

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
        llama-server ends thinking once the allowance is spent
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
        slot = self.slot(conversation_id)
        if slot is not None:
            payload["id_slot"] = slot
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
        With the same ``conversation_id`` every round, the conversation's slot
        still holds the history and only the new messages are processed.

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
            # round's reasoning goes back with it (llama-server round-trips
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
                            yield json.loads(body)
                        except json.JSONDecodeError:
                            continue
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

    def _start_server(self, model: InstalledModel) -> None:
        exe = self._ensure_binary()
        # Split GGUFs: -m gets the first split; llama.cpp finds the rest beside it.
        gguf = model.role_file(FileRole.MODEL)
        if gguf is None or not gguf.is_file():
            raise HostError(f"GGUF not found for {model.descriptor.id}: {gguf}")

        cmd = [
            str(exe),
            "-m",
            str(gguf),
            "--port",
            str(self.port),
            "-ngl",
            str(self.n_gpu_layers),
            "-c",
            str(self.context),
            # A one-shot slot and conversation slots sharing ONE KV pool of n_ctx
            # tokens: any may use the whole window, the KV VRAM stays that of one
            # slot (+0.07 GiB recurrent state per slot on Qwen4). Idle slots stay
            # in the pool (default would save and clear them on every new task).
            "-np",
            str(self.slots),
            "--kv-unified",
            "--no-cache-idle-slots",
            # Thinking always goes to reasoning_content, never into content.
            "--reasoning-format",
            "deepseek",
            # Bound host RAM: llama-server's prompt cache defaults to 8 GiB and
            # fills it within ~80k tokens (exp. 0115); placement host_ram_gib
            # includes this cap.
            "--cache-ram",
            str(PROMPT_CACHE_MIB),
            "--ctx-checkpoints",
            str(CONTEXT_CHECKPOINTS),
            "--host",
            "127.0.0.1",
            # --jinja enables the model's own chat template, which is required
            # for native tool calling and for reasoning models to behave.
            "--jinja",
        ]
        placement_flags = self._placement_flags()
        cmd.extend(placement_flags)
        cmd.extend(self._vision_flags(model))
        if self.main_gpu is not None:
            # A resolved portfolio belongs to ONE device, never pooled GPUs.
            cmd.extend(["--split-mode", "none", "--main-gpu", str(self.main_gpu)])
        log = _debug_log()
        if log is not None:
            # Timestamped load/request log (diagnosing slow reloads, exp. 0119).
            cmd.append("--log-timestamps")
            log.write(f"# {time.strftime('%Y-%m-%dT%H:%M:%S')} {subprocess.list2cmdline(cmd)}\n"
                      .encode())
            log.flush()
        try:
            self._process = subprocess.Popen(
                cmd,
                cwd=str(exe.parent),
                stdout=log if log is not None else subprocess.DEVNULL,
                stderr=subprocess.STDOUT if log is not None else subprocess.DEVNULL,
            )
        finally:
            if log is not None:
                log.close()  # The child holds its own handle.
        self._wait_for_health()
        if "--load-mode" not in placement_flags:
            # mmap loading keeps the file pages of weights already copied to VRAM
            # resident (~15 GiB at a 18/40 split, exp. 0115). Trim them to the
            # standby list: RAM is available again, reloads stay fast.
            _trim_working_set(self._process.pid)

    def _vision_flags(self, model: InstalledModel) -> list[str]:
        """The vision projector of a model that ships one (catalog ``mmproj``).

        On the GPU whenever the model is: on the L4 a 1024x768 image took 3.2 s of
        prompt processing with the projector on the GPU and 26 s on the CPU
        (exp. 0117); its VRAM is the catalog ``vision_vram_gib`` (placement) or part
        of ``vram_gb``. ``--image-max-tokens`` caps each image's tokens (larger
        images are downscaled), which bounds the image token estimate and the
        projector's compute buffer.
        """
        if not _sees_images(model):
            return []
        projector = model.role_file(FileRole.MMPROJ)
        if projector is None or not projector.is_file():
            raise HostError(f"vision projector not found for {model.descriptor.id}: {projector}")
        vision = _parse_params(model.descriptor.params).vision
        assert vision is not None  # The catalog requires params.vision with an mmproj.
        return ["--mmproj", str(projector),
                "--mmproj-offload" if self.n_gpu_layers > 0 else "--no-mmproj-offload",
                "--image-max-tokens", str(vision.max_image_tokens)]

    def _placement_flags(self) -> list[str]:
        """Where weights live: VRAM, or split with system RAM for placement profiles."""
        if self.n_gpu_layers <= 0:
            return []
        if self.placement is None:
            # Full GPU offload copies weights to VRAM; skip redundant RAM mmap pages.
            return ["--load-mode", "none"]
        if self.vram_budget_gib is None:
            raise HostError("Placement-aware text model needs the resolved VRAM budget")
        # Same pure split the resolver costed and admission reserved; a context
        # grown past the default keeps the budget and moves more experts to RAM.
        plan = self.placement.plan(self.vram_budget_gib,
                                   max(0, self.context - self.default_context))
        if not plan.fits_vram:
            raise HostError(f"Text model needs {plan.vram_gib:.2f} GiB VRAM even with every "
                            f"expert in RAM; budget is {self.vram_budget_gib:.2f} GiB")
        return plan.server_args()

    def _wait_for_health(self) -> None:
        """Wait until the server answers. A cold model reads for minutes from a slow or
        shared disk, so only a load without any progress for ``startup_timeout_s`` fails."""
        progress: tuple[int, int] | None = None
        deadline = time.monotonic() + self.startup_timeout_s
        while time.monotonic() < deadline:
            counters = _memory_counters(self._process.pid) if self._process is not None else None
            if counters is not None and counters != progress:
                progress, deadline = counters, time.monotonic() + self.startup_timeout_s
            if self._process is not None and self._process.poll() is not None:
                raise HostError(
                    f"llama-server exited with code {self._process.returncode}"
                )
            try:
                with urllib.request.urlopen(f"{self._base()}/health", timeout=2) as r:
                    if r.status == 200:
                        return
            except (urllib.error.URLError, OSError):
                time.sleep(0.5)
        raise HostError(f"llama-server made no progress for {self.startup_timeout_s}s while loading")

    def _ensure_binary(self) -> Path:
        """Download and extract llama-server if it is not already present."""
        cached = next((path for path in self.binary_dir.rglob(self.runtime.executable)
                       if path.is_file() and path.stat().st_size > 0), None)
        if cached is not None:
            return cached
        if not self.provision_on_load:
            raise HostError("Managed text runtime is not ready; provisioning must finish first")
        # Publish only after *all* archives succeed. An executable extracted
        # before a failed CUDA dependency download must not count as installed.
        self.binary_dir.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(
            prefix=".runtime-", dir=self.binary_dir.parent,
        ) as temporary:
            staged = Path(temporary) / "payload"
            staged.mkdir()
            for url in self.runtime.archives:
                archive = Path(temporary) / Path(url).name
                _download(url, archive)
                with zipfile.ZipFile(archive) as zf:
                    zf.extractall(staged)
                archive.unlink()
            found = next((path for path in staged.rglob(self.runtime.executable)
                          if path.is_file() and path.stat().st_size > 0), None)
            if found is None:
                raise HostError(f"{self.runtime.executable} not found after extraction")
            relative = found.relative_to(staged)
            if self.binary_dir.is_dir():
                shutil.rmtree(self.binary_dir)
            staged.replace(self.binary_dir)
        return self.binary_dir / relative


def _sees_images(model: InstalledModel) -> bool:
    """Only a real catalog descriptor with an mmproj download sees images."""
    return getattr(model.descriptor, "vision", False) is True


def _parse_params(params: dict[str, Any]) -> TextModelParams:
    try:
        return TextModelParams.parse(params)
    except ValueError as exc:
        raise HostError(f"invalid text model params: {exc}") from exc


#: Directory for llama-server logs (opt-in, like ``ECHOCRADLE_VISUAL_DEBUG_DIR``).
DEBUG_DIR_ENV = "ECHOCRADLE_TEXT_DEBUG_DIR"


def _debug_log() -> Any:
    """An append handle on ``$ECHOCRADLE_TEXT_DEBUG_DIR/llama-server.log``, or ``None``."""
    root = os.environ.get(DEBUG_DIR_ENV)
    if not root:
        return None
    path = Path(root).resolve()
    path.mkdir(parents=True, exist_ok=True)
    return (path / "llama-server.log").open("ab")


def _memory_counters(pid: int) -> tuple[int, int] | None:
    """(RAM bytes process ``pid`` holds now, mapped file pages included; its page faults
    so far, which rise while it reads mapped weights), or None when unknown."""
    if sys.platform != "win32" or type(pid) is not int:
        return None
    import ctypes
    from ctypes import wintypes

    class Counters(ctypes.Structure):
        _fields_ = [("cb", wintypes.DWORD), ("faults", wintypes.DWORD),
                    *((name, ctypes.c_size_t) for name in (
                        "peak_working_set", "working_set", "peak_paged", "paged",
                        "peak_nonpaged", "nonpaged", "pagefile", "peak_pagefile"))]

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel32.K32GetProcessMemoryInfo.argtypes = (wintypes.HANDLE, ctypes.c_void_p,
                                                 wintypes.DWORD)
    kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)
    process_query_limited_information = 0x1000
    handle = kernel32.OpenProcess(process_query_limited_information, False, pid)
    if not handle:
        return None
    try:
        counters = Counters(cb=ctypes.sizeof(Counters))
        if not kernel32.K32GetProcessMemoryInfo(handle, ctypes.byref(counters), counters.cb):
            return None
        return counters.working_set, counters.faults
    finally:
        kernel32.CloseHandle(handle)


def _trim_working_set(pid: int) -> None:
    """Best effort: move a process's resident pages to the OS standby list."""
    if sys.platform != "win32" or type(pid) is not int:
        return
    import ctypes
    from ctypes import wintypes

    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel32.SetProcessWorkingSetSize.argtypes = (wintypes.HANDLE, ctypes.c_size_t,
                                                  ctypes.c_size_t)
    kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)
    process_set_quota, process_query_information = 0x0100, 0x0400
    handle = kernel32.OpenProcess(process_set_quota | process_query_information, False, pid)
    if not handle:
        log.warning("cannot open llama-server %s to trim its working set", pid)
        return
    try:
        unlimited = ctypes.c_size_t(-1).value
        if not kernel32.SetProcessWorkingSetSize(handle, unlimited, unlimited):
            log.warning("trimming llama-server %s working set failed: %s",
                        pid, ctypes.get_last_error())
    finally:
        kernel32.CloseHandle(handle)


def _download(url: str, dest: Path) -> None:
    part = dest.with_suffix(dest.suffix + ".part")
    try:
        with urllib.request.urlopen(url, timeout=120) as response, part.open("wb") as out:
            length = response.headers.get("Content-Length")
            shutil.copyfileobj(response, out, length=1 << 20)
            done = out.tell()
            if done == 0 or (length is not None and done != int(length)):
                raise HostError(f"empty or incomplete download for {url}")
        part.replace(dest)
    except (OSError, ValueError, urllib.error.URLError) as exc:
        raise HostError(f"download failed for {url}: {exc}") from exc
    finally:
        part.unlink(missing_ok=True)
