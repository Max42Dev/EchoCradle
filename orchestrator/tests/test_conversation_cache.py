"""A text call may name the conversation it continues: wire field, client, conversation."""

from __future__ import annotations

from types import SimpleNamespace
from typing import Any, Iterator
from unittest.mock import Mock
from uuid import uuid4

import pytest

from orchestrator.client import ServiceClient
from orchestrator.conversation import Conversation
from orchestrator.service import _Runtime
from orchestrator.service_protocol import BatchSpec, JobSpec, ServiceError
from orchestrator.tools import ToolRegistry
from service_fakes import context_window, reasoning_allowance

TEXT = {"kind": "text", "priority": "interactive", "text": "hi"}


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
