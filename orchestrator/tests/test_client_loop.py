"""Caller-run agent loops: one model round per text job, tool calls returned unexecuted.

The loop and the tools live in the caller (a game system, an experiment). Every round
resends the whole history with the same ``conversation_id``; the text engine recognises
it, so a round processes only its new messages.
"""

from __future__ import annotations

from types import SimpleNamespace
from typing import Any, Iterator
from uuid import uuid4

import pytest

from orchestrator.client import ServiceClient
from orchestrator.client_types import TextRound, ToolCallRequest
from orchestrator.images import openai_messages
from orchestrator.service import _Job, _Runtime
from orchestrator.service_protocol import JobSpec, ServiceError
from service_fakes import context_window, reasoning_allowance
from test_image_input import QWEN4, host_for
from test_image_input import png

TOOLS = [{"type": "function", "function": {
    "name": "run", "description": "Run the script.",
    "parameters": {"type": "object", "properties": {"view": {"type": "string"}}}}}]
ARTIFACT = str(uuid4())
HISTORY = [
    {"role": "system", "content": "Build it."},
    {"role": "user", "content": "A lantern."},
    {"role": "assistant", "content": "", "reasoning": "First the frame.",
     "tool_calls": [{"id": "c1", "name": "run", "arguments": '{"view": "front"}'}]},
    {"role": "tool", "tool_call_id": "c1", "content": [
        {"type": "text", "text": '{"ok": true}'},
        {"type": "image", "artifact_id": ARTIFACT}]},
]


def _round(**fields: Any) -> dict[str, Any]:
    return {"kind": "text", "priority": "interactive", "messages": HISTORY, "tools": TOOLS,
            **fields}


# -- wire contract --------------------------------------------------------------------


def test_a_round_carries_history_tools_and_its_options() -> None:
    spec = JobSpec.parse(_round(conversation_id="agent.1", reasoning_budget=1024,
                                parallel_tool_calls=True))
    assert spec.tools == TOOLS and spec.parallel_tool_calls and spec.reasoning_budget == 1024
    assert [part["artifact_id"] for part in spec.image_parts()] == [ARTIFACT]


@pytest.mark.parametrize("change", [
    {"max_rounds": 3},                       # The caller runs the loop.
    {"tool_timeout_ms": 1000},
    {"json_schema": {"type": "object"}},
    {"tools": [{"type": "function", "function": {"name": "bad name", "parameters": {
        "type": "object"}}}]},
    {"reasoning_budget": -1},
    {"reasoning_budget": 40_000},
])
def test_invalid_rounds_are_rejected(change: dict[str, Any]) -> None:
    with pytest.raises(ServiceError):
        JobSpec.parse(_round(**change))


def test_parallel_tool_calls_needs_tools() -> None:
    with pytest.raises(ServiceError):
        JobSpec.parse({"kind": "text", "priority": "interactive", "text": "hi",
                       "parallel_tool_calls": True})
    assert JobSpec.parse({"kind": "text", "priority": "interactive", "text": "hi",
                          "reasoning_budget": 0}).reasoning_budget == 0


@pytest.mark.parametrize("message", [
    {"role": "assistant", "content": [{"type": "image", "artifact_id": ARTIFACT}]},
    {"role": "tool", "content": "no id"},
    {"role": "assistant", "content": "", "tool_calls": [{"id": "c", "name": "run"}]},
    {"role": "user", "content": "x", "tool_call_id": "c"},
])
def test_malformed_history_messages_are_rejected(message: dict[str, Any]) -> None:
    with pytest.raises(ServiceError):
        JobSpec.parse(_round(messages=[message]))


# -- host -----------------------------------------------------------------------------


def test_agent_loop_messages_become_server_messages() -> None:
    history = [*HISTORY[:3], {**HISTORY[3], "content": [
        {"type": "text", "text": "{}"}, {"type": "image", "data": png()}]}]
    converted, images = openai_messages(history)
    assert len(images) == 1
    assert converted[2] == {"role": "assistant", "content": None,
                            "reasoning_content": "First the frame.",
                            "tool_calls": [{"id": "c1", "type": "function", "function": {
                                "name": "run", "arguments": '{"view": "front"}'}}]}
    assert converted[3]["tool_call_id"] == "c1"
    assert converted[3]["content"][1]["type"] == "image_url"


def _delta(**delta: Any) -> dict[str, Any]:
    return {"choices": [{"delta": delta}]}


def test_a_round_returns_tool_calls_without_running_them(tmp_path) -> None:
    host = host_for(QWEN4, tmp_path)
    sent: list[dict] = []

    def chunks(payload: dict, should_stop: Any = None) -> Iterator[dict]:
        sent.append(payload)
        yield _delta(reasoning_content="Look ")
        yield _delta(reasoning_content="first.", content="Checking.")
        yield _delta(tool_calls=[{"index": 0, "id": "c2",
                                  "function": {"name": "run", "arguments": '{"vi'}}])
        yield _delta(tool_calls=[{"index": 0, "function": {"arguments": 'ew": "top"}'}}])
        yield _delta(tool_calls=[{"index": 1, "id": "c3",
                                  "function": {"name": "run", "arguments": "{}"}}])
        yield {"choices": [{"delta": {}, "finish_reason": "tool_calls"}],
               "timings": {"prompt_n": 12, "predicted_n": 40}}

    host._sse_chunks = chunks  # type: ignore[method-assign]
    history = [*HISTORY[:3], {**HISTORY[3], "content": '{"ok": true}'}]
    result = host.chat_round(history, TOOLS, reasoning="low", reasoning_budget=512,
                             parallel_tool_calls=True, conversation_id="agent.1",
                             max_tokens=100)
    assert result == {"text": "Checking.", "reasoning": "Look first.",
                      "tool_calls": [{"id": "c2", "name": "run", "arguments": '{"view": "top"}'},
                                     {"id": "c3", "name": "run", "arguments": "{}"}],
                      "finish_reason": "tool_calls",
                      "timings": {"prompt_n": 12, "predicted_n": 40}}
    payload = sent[0]
    assert payload["tools"] == TOOLS and payload["parallel_tool_calls"] is True
    assert payload["reasoning_budget_tokens"] == 512 and payload["max_tokens"] == 612
    assert payload["stream"] is True
    assert payload["messages"][2]["tool_calls"][0]["function"]["name"] == "run"
    host.chat_round(history, TOOLS)
    assert "parallel_tool_calls" not in sent[1]


def test_a_budget_never_makes_a_non_thinking_call_think(tmp_path) -> None:
    host = host_for(QWEN4, tmp_path)
    payload = host._payload([], max_tokens=10, temperature=None, reasoning="off",
                            reasoning_budget=4096)
    assert "reasoning_budget_tokens" not in payload and payload["max_tokens"] == 10
    assert host.reasoning_allowance("high", 300) == 300


# -- service and client ---------------------------------------------------------------


def test_the_service_runs_one_round_and_returns_it() -> None:
    seen: list[tuple[list, list, dict]] = []
    answer = {"text": "", "reasoning": "r", "tool_calls": [
        {"id": "c2", "name": "run", "arguments": "{}"}], "finish_reason": "tool_calls",
        "timings": None}

    def chat_round(messages: list, tools: list, **kwargs: Any) -> dict:
        seen.append((messages, tools, kwargs))
        return answer

    host = SimpleNamespace(context_window=context_window,
                           reasoning_allowance=reasoning_allowance, chat_round=chat_round,
                           _post=lambda *args: {"tokens": [0]})
    runtime = object.__new__(_Runtime)
    runtime.sessions = {}
    runtime.facade = SimpleNamespace(text=host)
    runtime.instance_id = str(uuid4())
    runtime.diagnostics = {"actual": {}, "planned": {}}
    history = [*HISTORY[:3], {**HISTORY[3], "content": '{"ok": true}'}]
    spec = JobSpec.parse(_round(messages=history, conversation_id="agent.1",
                                reasoning_budget=256, parallel_tool_calls=False))
    job = _Job(str(uuid4()), spec, "fingerprint")
    assert runtime._infer(job) == answer and job.result == answer
    messages, tools, options = seen[0]
    assert messages == history and tools == TOOLS
    assert options["conversation_id"] == "agent.1" and options["reasoning_budget"] == 256
    assert options["parallel_tool_calls"] is False


def test_the_client_submits_a_round_and_parses_the_tool_calls() -> None:
    client = object.__new__(ServiceClient)
    submitted: list[dict] = []
    identifier = str(uuid4())
    final = {"job_id": identifier, "state": "succeeded", "result": {
        "text": "", "reasoning": "hm", "finish_reason": "tool_calls",
        "timings": {"prompt_n": 3},
        "tool_calls": [{"id": "c2", "name": "run", "arguments": '{"view": "top"}'}]}}
    client._submit = lambda spec, **kwargs: submitted.append(spec) or final
    client._poll = lambda job, **kwargs: final
    result = client.chat_round(HISTORY, TOOLS, conversation_id="agent.1",
                               reasoning_budget=1024, parallel_tool_calls=True)
    assert result == TextRound(identifier, "", "hm",
                               (ToolCallRequest("c2", "run", '{"view": "top"}'),),
                               "tool_calls", {"prompt_n": 3})
    assert result.as_message() == {"role": "assistant", "content": "", "reasoning": "hm",
                                   "tool_calls": [{"id": "c2", "name": "run",
                                                   "arguments": '{"view": "top"}'}]}
    spec = submitted[0]
    assert spec["tools"] == TOOLS and spec["reasoning_budget"] == 1024
    assert spec["parallel_tool_calls"] is True and spec["conversation_id"] == "agent.1"
    # The next round's history (the round's message, then its tool result) is valid.
    JobSpec.parse({**spec, "messages": [*HISTORY, result.as_message(),
                                        {"role": "tool", "tool_call_id": "c2",
                                         "content": "done"}]})
