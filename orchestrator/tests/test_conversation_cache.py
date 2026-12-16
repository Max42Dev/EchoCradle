"""Session-tied prompt caching (exp. 0118), without native models.

A text call that names a ``conversation_id`` continues that conversation: the
host runs it in llama-server's conversation slot, whose KV cache still holds the
conversation's prefix. A call without one is a one-shot and runs in its own
slot, so it never evicts a conversation. Covers the wire field, the client and
conversation plumbing, slot routing for every call shape and the server
layout (two slots over one KV pool, so admission's split is unchanged).
"""

from __future__ import annotations

import subprocess
from pathlib import Path
from types import SimpleNamespace
from typing import Any, Iterator
from unittest.mock import Mock
from uuid import uuid4

import pytest

from orchestrator.catalog import Catalog
from orchestrator.client import ServiceClient
from orchestrator.conversation import Conversation
from orchestrator.hosts.text import (CONTEXT_CHECKPOINTS, DEFAULT_SLOTS, ONE_SHOT_SLOT,
                                     PROMPT_CACHE_MIB, TextHost)
from orchestrator.service import _Runtime
from orchestrator.service_protocol import BatchSpec, JobSpec, ServiceError
from orchestrator.store import InstalledModel
from orchestrator.tools import ToolRegistry, ToolSpec
from service_fakes import context_window, reasoning_allowance
from test_image_input import png

TEXT = {"kind": "text", "priority": "interactive", "text": "hi"}
QWEN4 = "qwen4-35b-a3b-ud-q4kxl"


# -- wire field ------------------------------------------------------------------


@pytest.mark.parametrize("value", ["npc.ilse", "a", "x" * 64, str(uuid4()), "agent:god-mode_2"])
def test_conversation_ids_are_accepted(value: str) -> None:
    assert JobSpec.parse({**TEXT, "conversation_id": value}).conversation_id == value


def test_calls_without_a_conversation_are_one_shots() -> None:
    assert JobSpec.parse(dict(TEXT)).conversation_id is None
    assert JobSpec.parse({**TEXT, "conversation_id": None}).conversation_id is None


@pytest.mark.parametrize("value", ["", "x" * 65, "npc ilse", "npc/ilse", "é", 7, True, [],
                                   {"id": "a"}])
def test_malformed_conversation_ids_are_rejected(value: Any) -> None:
    with pytest.raises(ServiceError) as caught:
        JobSpec.parse({**TEXT, "conversation_id": value})
    assert caught.value.code == "INVALID_SPEC"


def test_conversations_require_a_text_job() -> None:
    with pytest.raises(ServiceError):
        JobSpec.parse({"kind": "tts", "priority": "interactive", "text": "Hello.",
                       "conversation_id": "npc.ilse"})


def test_batch_text_jobs_may_continue_a_conversation() -> None:
    batch = BatchSpec.parse({"jobs": [{**TEXT, "ref": "a", "conversation_id": "quest.7"}]})
    assert batch.jobs[0].conversation_id == "quest.7"


# -- service, client and conversation plumbing ---------------------------------------


def _schema_runtime(text: Any) -> _Runtime:
    runtime = object.__new__(_Runtime)
    runtime.sessions = {}
    runtime.facade = SimpleNamespace(text=text)
    return runtime


@pytest.mark.parametrize("conversation", [None, "npc.ilse"])
def test_service_forwards_the_conversation_to_the_host(conversation: str | None) -> None:
    seen: list[dict] = []

    def stream_chat(messages: list, **kwargs: Any) -> Iterator[str]:
        seen.append(kwargs)
        yield '"ok"'

    host = SimpleNamespace(context_window=context_window,
                           reasoning_allowance=reasoning_allowance, stream_chat=stream_chat,
                           _post=lambda *args: {"tokens": [0]})
    spec = JobSpec.parse({**TEXT, "json_schema": {"type": "string"},
                          "conversation_id": conversation})
    job = SimpleNamespace(spec=spec, should_stop=lambda: False)
    assert _schema_runtime(host)._infer(job)["text"] == '"ok"'
    assert seen[0]["conversation_id"] == conversation


def test_client_sends_the_conversation_only_when_named() -> None:
    client = object.__new__(ServiceClient)
    submitted: list[dict] = []
    final = {"job_id": str(uuid4()), "turn_id": None, "state": "succeeded",
             "result": {"text": "ok", "calls": []}}
    client._submit = lambda spec, **kwargs: submitted.append(spec) or final
    client._poll = lambda job, **kwargs: final
    client.chat([{"role": "user", "content": "hi"}], conversation_id="npc.ilse")
    client.chat([{"role": "user", "content": "hi"}])
    assert submitted[0]["conversation_id"] == "npc.ilse"
    assert "conversation_id" not in submitted[1]
    JobSpec.parse({**submitted[0], "priority": "interactive"})


def test_a_conversation_names_itself_on_every_call() -> None:
    orchestrator = Mock()
    orchestrator.chat.return_value = "reply"
    orchestrator.chat_with_tools.return_value = ("reply", [])
    convo = Conversation(orchestrator, "SYS")
    convo.say("hi")
    convo.say_with_tools("and?", ToolRegistry())
    first = orchestrator.chat.call_args.kwargs["conversation_id"]
    assert first == convo.conversation_id
    assert orchestrator.chat_with_tools.call_args.kwargs["conversation_id"] == first
    JobSpec.parse({**TEXT, "conversation_id": first})
    assert Conversation(orchestrator, "SYS").conversation_id != first
    assert Conversation(orchestrator, "SYS", conversation_id="npc.ilse").conversation_id == (
        "npc.ilse")


# -- host routing ---------------------------------------------------------------------


@pytest.fixture
def qwen4(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> tuple[TextHost, Mock]:
    """A managed Qwen4 host (placement split) whose llama-server is a recorded fake."""
    model = InstalledModel(Catalog.default().get(QWEN4), tmp_path)
    monkeypatch.setattr(InstalledModel, "role_file",
                        lambda self, role: tmp_path / f"{role.value}.gguf")
    for name in ("model", "mmproj"):
        (tmp_path / f"{name}.gguf").touch()
    host = TextHost(binary_dir=tmp_path, context=32768, max_context=65536,
                    placement=model.descriptor.placement, vram_budget_gib=15.38)
    monkeypatch.setattr(host, "_ensure_binary", Mock(return_value=tmp_path / "llama-server.exe"))
    monkeypatch.setattr(host, "_wait_for_health", Mock())
    monkeypatch.setattr("orchestrator.hosts.text._trim_working_set", Mock())
    spawn = Mock(return_value=Mock())
    monkeypatch.setattr("orchestrator.hosts.text.subprocess.Popen", spawn)
    host.load(model)
    return host, spawn


def _flag(cmd: list[str], name: str) -> str:
    return cmd[cmd.index(name) + 1]


def test_slots_route_conversations_and_one_shots(qwen4) -> None:
    """Each conversation keeps its own slot; the least recently used gives its slot up."""
    host, _ = qwen4
    assert host.slots == DEFAULT_SLOTS == 5 and host.slot(None) == ONE_SHOT_SLOT == 0
    names = ["npc.a", "npc.b", "npc.c", "npc.d"]
    assert [host.slot(name) for name in names] == [1, 2, 3, 4]
    assert host.slot("npc.a") == 1  # Cached: a is now the most recently used.
    assert host.slot("npc.e") == 2  # b was the least recently used.
    assert host.slot("npc.b") == 3  # b returns and displaces c.
    assert [host.slot(name) for name in ("npc.a", "npc.d", "npc.e")] == [1, 4, 2]
    assert host.slot(None) == 0


def test_slot_count_is_the_hosts_choice() -> None:
    host = TextHost(context=4096, slots=2)
    assert host.slot("a") == host.slot("b") == 1 and host.slot(None) == 0
    with pytest.raises(ValueError):
        TextHost(slots=1)


def test_slots_share_one_kv_pool_with_the_admitted_split(qwen4) -> None:
    """Extra slots add no KV: -c stays the window, the split is admission's."""
    host, spawn = qwen4
    host.ensure_context(40000)
    for call, n_ctx, extra in zip(spawn.call_args_list, ("32768", "65536"), (0, 32768)):
        cmd = call.args[0]
        assert (_flag(cmd, "-c"), _flag(cmd, "-np")) == (n_ctx, str(DEFAULT_SLOTS))
        assert {"--kv-unified", "--no-cache-idle-slots"} <= set(cmd)
        assert _flag(cmd, "--ctx-checkpoints") == str(CONTEXT_CHECKPOINTS)
        assert _flag(cmd, "--cache-ram") == str(PROMPT_CACHE_MIB)
        plan = host.placement.plan(15.38, extra)
        assert _flag(cmd, "--n-cpu-moe") == str(plan.cpu_moe_layers)


def test_qwen4_host_ram_includes_the_prompt_cache() -> None:
    placement = Catalog.default().get(QWEN4).placement
    assert placement.host_ram_gib >= PROMPT_CACHE_MIB / 1024


def test_external_servers_get_no_slot() -> None:
    host = TextHost(base_url="http://fake", context=4096)
    host._model = SimpleNamespace(descriptor=SimpleNamespace(id="fake", params={}))
    assert host.slot("npc.ilse") is None and host.slot(None) is None
    assert "id_slot" not in host._payload([], max_tokens=8, temperature=None,
                                          conversation_id="npc.ilse")


class _Echo:
    spec = ToolSpec(name="echo", description="echo",
                    parameters={"type": "object", "properties": {"v": {"type": "string"}}})

    def invoke(self, arguments: dict) -> dict:
        return {"echoed": arguments.get("v", "")}


def _tool_round() -> dict:
    return {"choices": [{"message": {
        "role": "assistant", "content": None, "reasoning_content": "call it",
        "tool_calls": [{"id": "c1", "type": "function",
                        "function": {"name": "echo", "arguments": '{"v": "x"}'}}]}}]}


def _answer(text: str) -> dict:
    return {"choices": [{"message": {"role": "assistant", "content": text}}]}


def _delta(**delta: Any) -> dict:
    return {"choices": [{"delta": delta}]}


@pytest.mark.parametrize("conversation, slot", [("npc.ilse", 1), (None, ONE_SHOT_SLOT)])
def test_every_call_shape_runs_in_its_slot(qwen4, conversation, slot) -> None:
    """Plain, JSON-schema, image, tool and streaming calls, every tool round included."""
    host, _ = qwen4
    sent: list[dict] = []
    replies = [_answer('{"a": 1}'), _tool_round(), _answer("Done.")]
    host._post = lambda path, payload: sent.append(payload) or replies.pop(0)  # type: ignore
    streamed = [[_delta(reasoning_content="hm"), _delta(content="Hi.")],
                [_delta(tool_calls=[{"index": 0, "id": "c2",
                                     "function": {"name": "echo", "arguments": "{}"}}])],
                [_delta(content="Ok.")]]

    def chunks(payload: dict, should_stop: Any = None) -> Iterator[dict]:
        sent.append(payload)
        yield from streamed.pop(0)

    host._sse_chunks = chunks  # type: ignore[method-assign]
    registry = ToolRegistry()
    registry.register(_Echo())
    image = [{"role": "user", "content": [{"type": "text", "text": "what is this?"},
                                          {"type": "image", "data": png()}]}]
    assert host.chat(image, json_schema={"type": "object"},
                     conversation_id=conversation) == '{"a": 1}'
    assert host.chat_with_tools([], registry, conversation_id=conversation)[0] == "Done."
    assert list(host.stream_chat([], conversation_id=conversation)) == ["Hi."]
    text, calls = host.stream_chat_with_tools([], registry, conversation_id=conversation)
    assert (text, len(calls)) == ("Ok.", 1)
    assert len(sent) == 6 and all(payload["id_slot"] == slot for payload in sent)
    # Reasoning stays in the tool-round history only; the schema still constrains output.
    assert sent[0]["response_format"]["type"] == "json_schema"
    assert sent[2]["messages"][-2]["reasoning_content"] == "call it"


def test_run_entry_point_forwards_the_conversation(qwen4) -> None:
    host, _ = qwen4
    sent: list[dict] = []
    host._post = lambda path, payload: sent.append(payload) or _answer("x")  # type: ignore
    host.run({"messages": [], "conversation_id": "npc.ilse"})
    host.run({"messages": []})
    assert [p["id_slot"] for p in sent] == [1, ONE_SHOT_SLOT]


def test_llama_server_log_is_opt_in(qwen4, tmp_path: Path,
                                    monkeypatch: pytest.MonkeyPatch) -> None:
    """Default: no log. With ECHOCRADLE_TEXT_DEBUG_DIR: timestamped log, command line first."""
    host, spawn = qwen4
    first = spawn.call_args_list[0]
    assert "--log-timestamps" not in first.args[0]
    assert first.kwargs["stdout"] is subprocess.DEVNULL
    debug = tmp_path / "debug"
    monkeypatch.setenv("ECHOCRADLE_TEXT_DEBUG_DIR", str(debug))
    host.ensure_context(40000)  # Restarts the server.
    second = spawn.call_args_list[-1]
    assert "--log-timestamps" in second.args[0]
    assert second.kwargs["stderr"] is subprocess.STDOUT
    assert second.kwargs["stdout"].closed  # The parent's handle is released.
    text = (debug / "llama-server.log").read_text(encoding="utf-8")
    assert text.startswith("# ") and "--n-cpu-moe" in text
