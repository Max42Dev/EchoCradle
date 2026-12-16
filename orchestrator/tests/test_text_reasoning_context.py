"""Per-call context windows and the single reasoning interface, without native models.

Covers protocol validation, catalog params, reasoning/sampling mapping per control,
the service's context budget, llama-server restarts on a larger window (fake
process), and that reasoning text never leaks into text, deltas or JSON output.
"""

from __future__ import annotations

import threading
from pathlib import Path
from types import SimpleNamespace
from typing import Any, Iterator
from unittest.mock import Mock
from uuid import uuid4

import pytest

from orchestrator.catalog import Catalog, Modality
from orchestrator.client import ServiceClient
from orchestrator.conversation import Conversation
from orchestrator.hosts.base import HostError
from orchestrator.hosts.text import ContextLimitError, TextHost
from orchestrator.service import ServiceConfig, _Job, _Runtime
from orchestrator.service_protocol import (
    DEFAULT_MAX_ROUNDS, DEFAULT_TOOL_TIMEOUT_MS, MAX_TOKENS_LIMIT, TEXT_DEADLINE_LIMIT_MS, JobSpec,
    ServiceError,
)
from orchestrator.store import InstalledModel
from orchestrator.text_params import DEFAULT_TEMPERATURE, TextModelParams, context_bucket
from orchestrator.tools import ToolRegistry, ToolSpec
from service_fakes import context_window, facade, reasoning_allowance

#: The ready-to-paste shape for a reasoning_effort model (Qwen4-35B-A3B card values).
QWEN4_PARAMS = {
    "context": 16384,
    "max_context": 131072,
    "reasoning": {"control": "reasoning_effort"},
    "sampling": {
        "off": {"temperature": 0.7, "top_p": 0.8, "top_k": 20, "min_p": 0,
                "presence_penalty": 1.5},
        "on": {"temperature": 1.0, "top_p": 0.95, "top_k": 20, "min_p": 0,
               "presence_penalty": 0},
    },
}
TEXT = {"kind": "text", "priority": "interactive", "text": "hi"}


# -- protocol --------------------------------------------------------------


def test_text_jobs_default_to_the_model_defaults() -> None:
    spec = JobSpec.parse(dict(TEXT))
    assert (spec.reasoning, spec.context_window, spec.temperature) == (None, None, None)
    assert JobSpec.parse({**TEXT, "reasoning": None}).reasoning is None


@pytest.mark.parametrize("reasoning", ["off", "low", "high"])
def test_reasoning_modes_are_accepted(reasoning: str) -> None:
    assert JobSpec.parse({**TEXT, "reasoning": reasoning}).reasoning == reasoning


@pytest.mark.parametrize("fields", [
    {"reasoning": "xhigh"}, {"reasoning": True}, {"reasoning": ""},
    {"context_window": 511}, {"context_window": (1 << 20) + 1}, {"context_window": 8192.0},
    {"context_window": True}, {"max_tokens": MAX_TOKENS_LIMIT + 1}, {"temperature": "0.7"},
    {"deadline_ms": TEXT_DEADLINE_LIMIT_MS + 1}, {"max_rounds": 0}, {"max_rounds": True},
    {"max_rounds": 4.0}, {"tool_timeout_ms": 0}, {"tool_timeout_ms": "5000"},
    {"tool_timeout_ms": TEXT_DEADLINE_LIMIT_MS + 1},
])
def test_invalid_text_options_are_rejected(fields: dict) -> None:
    with pytest.raises(ServiceError) as caught:
        JobSpec.parse({**TEXT, **fields})
    assert caught.value.code == "INVALID_SPEC"


def test_tool_turn_rounds_and_tool_timeout_are_the_callers_choice() -> None:
    spec = JobSpec.parse(dict(TEXT))
    assert (spec.max_rounds, spec.tool_timeout_ms) == (DEFAULT_MAX_ROUNDS, DEFAULT_TOOL_TIMEOUT_MS)
    spec = JobSpec.parse({**TEXT, "max_rounds": 60, "tool_timeout_ms": 120_000})
    assert (spec.max_rounds, spec.tool_timeout_ms) == (60, 120_000)


@pytest.mark.parametrize("fields", [{"max_rounds": 8}, {"tool_timeout_ms": 9000}])
def test_tool_turn_options_require_a_text_job(fields: dict) -> None:
    with pytest.raises(ServiceError) as caught:
        JobSpec.parse({"kind": "tts", "priority": "interactive", "text": "hi", **fields})
    assert caught.value.code == "INVALID_SPEC"


def test_large_reasoning_budgets_are_bounded_but_allowed() -> None:
    spec = JobSpec.parse({**TEXT, "reasoning": "high", "context_window": 1 << 20,
                          "max_tokens": MAX_TOKENS_LIMIT, "temperature": None,
                          "deadline_ms": 600_000})
    assert (spec.context_window, spec.max_tokens, spec.deadline_ms) == (
        1 << 20, MAX_TOKENS_LIMIT, 600_000)


@pytest.mark.parametrize("fields", [{"reasoning": "off"}, {"context_window": 4096},
                                    {"deadline_ms": 120_001}])
def test_speech_jobs_reject_text_options(fields: dict) -> None:
    with pytest.raises(ServiceError):
        JobSpec.parse({"kind": "tts", "priority": "interactive", "text": "Hello.", **fields})


def test_batch_text_jobs_carry_the_same_options() -> None:
    from orchestrator.service_protocol import BatchSpec

    batch = BatchSpec.parse({"jobs": [{**TEXT, "ref": "a", "reasoning": "low",
                                       "context_window": 32768}]})
    assert (batch.jobs[0].reasoning, batch.jobs[0].context_window) == ("low", 32768)


# -- catalog params ----------------------------------------------------------


def test_every_catalog_text_model_declares_the_new_shape() -> None:
    controls = {}
    for model in Catalog.default().by_modality(Modality.TEXT):
        params = TextModelParams.parse(model.params)
        # Small dense models stay bounded; Qwen4's hybrid attention has a small KV cache.
        bound = 262144 if model.id == "qwen4-35b-a3b-ud-q4kxl" else 16384
        assert params.context <= params.max_context <= bound
        assert "enable_thinking" not in model.params
        controls[model.id] = params.reasoning_control
    assert {controls[i] for i in ("granite-4.2-8b-q4km", "granite-4.2-3b-q4km",
                                  "k2-horizon-7b-q4km", "qwen3-8b-q4km")} == {"enable_thinking"}
    assert {c for i, c in controls.items() if i.startswith("qwen2.5")} == {"none"}
    assert controls["qwen4-35b-a3b-ud-q4kxl"] == "reasoning_effort"


def test_qwen4_example_params_parse() -> None:
    params = TextModelParams.parse(QWEN4_PARAMS)
    assert (params.context, params.max_context, params.reasoning_control) == (
        16384, 131072, "reasoning_effort")


@pytest.mark.parametrize("params", [
    {"enable_thinking": False},
    {"chat_template_kwargs": {"enable_thinking": False}},
    {"chat_template_kwargs": {"reasoning_effort": "high"}},
    {"context": 8192, "max_context": 4096},
    {"context": 100},
    {"reasoning": {"control": "budget"}},
    {"reasoning": "enable_thinking"},
    {"reasoning": {"control": "none"}, "sampling": {"on": {"temperature": 1.0}}},
    {"sampling": {"off": {"seed": 1}}},
    {"sampling": {"off": {"top_k": 2.5}}},
    {"sampling": {"thinking": {}}},
])
def test_malformed_text_params_are_rejected(params: dict) -> None:
    with pytest.raises(ValueError):
        TextModelParams.parse(params)


def test_load_rejects_old_ad_hoc_params(tmp_path: Path) -> None:
    from dataclasses import replace

    descriptor = replace(Catalog.default().get("granite-4.2-8b-q4km"),
                         params={"context": 8192, "enable_thinking": False})
    host = TextHost(base_url="http://fake")
    with pytest.raises(HostError, match="invalid text model params"):
        host.load(InstalledModel(descriptor, tmp_path))
    assert host.loaded_model_id is None


def test_pipelines_expose_max_context_for_placement() -> None:
    from orchestrator.pipelines import PipelineCatalog

    rows = PipelineCatalog.default(Catalog.default()).candidates("agentic")
    assert rows
    for row in rows:
        assert row.workload_limits["max_context"] >= row.workload_limits["context"]


# -- reasoning and sampling mapping -------------------------------------------


def _host(params: dict) -> TextHost:
    host = TextHost(base_url="http://fake", context=params.get("context", 4096))
    host._model = SimpleNamespace(descriptor=SimpleNamespace(id="fake", params=params))
    return host


@pytest.mark.parametrize("reasoning,expected", [
    ("off", "off"), ("low", "low"), ("high", "high"),
])
def test_reasoning_effort_control_passes_the_mode(reasoning: str, expected: str) -> None:
    payload = _host(QWEN4_PARAMS)._payload([], max_tokens=8, temperature=None,
                                           reasoning=reasoning)
    assert payload["chat_template_kwargs"] == {"reasoning_effort": expected,
                                               "enable_thinking": expected != "off"}


@pytest.mark.parametrize("reasoning,enabled", [("off", False), ("low", True), ("high", True)])
def test_enable_thinking_control_maps_to_a_switch(reasoning: str, enabled: bool) -> None:
    model = Catalog.default().get("k2-horizon-7b-q4km")
    payload = _host(model.params)._payload([], max_tokens=8, temperature=None,
                                           reasoning=reasoning)
    assert payload["chat_template_kwargs"] == {
        "enable_thinking": enabled, "tool_presentation_format": "json",
        "tool_call_format": "json",
    }
    assert "enable_thinking" not in model.params["chat_template_kwargs"]


@pytest.mark.parametrize("reasoning", ["off", "low", "high"])
def test_models_without_reasoning_ignore_the_mode(reasoning: str) -> None:
    model = Catalog.default().get("qwen2.5-7b-instruct-q4km")
    payload = _host(model.params)._payload([], max_tokens=8, temperature=None,
                                           reasoning=reasoning)
    assert "chat_template_kwargs" not in payload
    assert payload["temperature"] == DEFAULT_TEMPERATURE


def test_sampling_follows_the_reasoning_mode() -> None:
    host = _host(QWEN4_PARAMS)
    off = host._payload([], max_tokens=8, temperature=None, reasoning="off")
    on = host._payload([], max_tokens=8, temperature=None, reasoning="high")
    assert {k: off[k] for k in QWEN4_PARAMS["sampling"]["off"]} == QWEN4_PARAMS["sampling"]["off"]
    assert {k: on[k] for k in QWEN4_PARAMS["sampling"]["on"]} == QWEN4_PARAMS["sampling"]["on"]


def test_explicit_temperature_overrides_only_the_temperature() -> None:
    payload = _host(QWEN4_PARAMS)._payload([], max_tokens=8, temperature=0.2, reasoning="low")
    assert payload["temperature"] == 0.2
    assert payload["top_p"] == 0.95 and payload["presence_penalty"] == 0


def test_missing_on_set_falls_back_to_off_set() -> None:
    params = {"reasoning": {"control": "enable_thinking"},
              "sampling": {"off": {"temperature": 0.5, "top_k": 40}}}
    payload = _host(params)._payload([], max_tokens=8, temperature=None, reasoning="high")
    assert (payload["temperature"], payload["top_k"]) == (0.5, 40)


# -- default mode and thinking allowance ----------------------------------------


def test_catalog_reasoning_defaults() -> None:
    defaults = {model.id: TextModelParams.parse(model.params).reasoning_default
                for model in Catalog.default().by_modality(Modality.TEXT)}
    low = {"qwen4-35b-a3b-ud-q4kxl", "qwen3-8b-q4km"}
    assert {i for i, mode in defaults.items() if mode == "low"} == low
    assert all(mode == "off" for i, mode in defaults.items() if i not in low)


@pytest.mark.parametrize("reasoning", [
    {"control": "none", "default": "low"},
    {"control": "reasoning_effort", "default": "xhigh"},
    {"control": "enable_thinking", "default": None},
    {"control": "enable_thinking", "default": "low", "budget": 10},
])
def test_malformed_reasoning_defaults_are_rejected(reasoning: dict) -> None:
    with pytest.raises(ValueError):
        TextModelParams.parse({"reasoning": reasoning})


def test_omitted_reasoning_uses_the_model_default() -> None:
    params = {**QWEN4_PARAMS, "reasoning": {"control": "reasoning_effort", "default": "low"}}
    payload = _host(params)._payload([], max_tokens=64, temperature=None, reasoning=None)
    assert payload["chat_template_kwargs"] == {"reasoning_effort": "low",
                                               "enable_thinking": True}
    assert payload["max_tokens"] == 64 + 2048 and payload["reasoning_budget_tokens"] == 2048
    assert payload["top_p"] == QWEN4_PARAMS["sampling"]["on"]["top_p"]


def test_explicit_off_beats_the_model_default() -> None:
    params = {**QWEN4_PARAMS, "reasoning": {"control": "reasoning_effort", "default": "low"}}
    payload = _host(params)._payload([], max_tokens=64, temperature=None, reasoning="off")
    assert payload["chat_template_kwargs"] == {"reasoning_effort": "off",
                                               "enable_thinking": False}
    assert payload["max_tokens"] == 64 and "reasoning_budget_tokens" not in payload


def test_high_gets_the_largest_allowance() -> None:
    payload = _host(QWEN4_PARAMS)._payload([], max_tokens=64, temperature=None,
                                           reasoning="high")
    assert payload["max_tokens"] == 64 + 8192 and payload["reasoning_budget_tokens"] == 8192


def test_models_without_reasoning_get_no_allowance() -> None:
    host = _host(Catalog.default().get("qwen2.5-7b-instruct-q4km").params)
    payload = host._payload([], max_tokens=64, temperature=None, reasoning="high")
    assert payload["max_tokens"] == 64 and "reasoning_budget_tokens" not in payload
    assert host.reasoning_allowance("high") == 0


def test_default_off_models_think_only_when_asked() -> None:
    host = _host(Catalog.default().get("k2-horizon-7b-q4km").params)
    assert host.reasoning_allowance(None) == 0
    assert host.reasoning_allowance("low") == 2048


# -- service context budget ----------------------------------------------------


def _schema_runtime(text: Any) -> _Runtime:
    runtime = object.__new__(_Runtime)
    runtime.sessions = {}
    runtime.facade = SimpleNamespace(text=text)
    return runtime


def _job(**fields: Any) -> SimpleNamespace:
    return SimpleNamespace(spec=JobSpec.parse({**TEXT, "json_schema": {"type": "string"},
                                               **fields}),
                           should_stop=lambda: False)


def _budget_host(tokens: int, seen: list[dict]) -> SimpleNamespace:
    def stream_chat(messages: list, **kwargs: Any) -> Iterator[str]:
        seen.append(kwargs)
        yield '"ok"'

    return SimpleNamespace(context_window=context_window,
                           reasoning_allowance=reasoning_allowance, stream_chat=stream_chat,
                           _post=lambda *args: {"tokens": [0] * tokens})


def test_budget_uses_the_default_window() -> None:
    seen: list[dict] = []
    runtime = _schema_runtime(_budget_host(4096 - 512 - 256, seen))
    assert runtime._infer(_job())["text"] == '"ok"'
    assert seen[0]["context_window"] == 4096 and seen[0]["reasoning"] is None
    with pytest.raises(ServiceError) as caught:
        _schema_runtime(_budget_host(4096 - 512 - 255, [])).\
            _infer(_job())
    assert caught.value.code == "CONTEXT_LIMIT"


@pytest.mark.parametrize("tokens, fits", [(4096 - 512 - 256 - 2048, True),
                                          (4096 - 512 - 256 - 2047, False)])
def test_budget_counts_the_reasoning_allowance(tokens: int, fits: bool) -> None:
    seen: list[dict] = []
    host = _budget_host(tokens, seen)
    host.reasoning_allowance = lambda reasoning, budget=None: 2048 if reasoning != "off" else 0
    if fits:
        assert _schema_runtime(host)._infer(_job())["text"] == '"ok"'
        assert seen[0]["reasoning"] is None and seen[0]["max_tokens"] == 512
        return
    with pytest.raises(ServiceError) as caught:
        _schema_runtime(host)._infer(_job())
    assert caught.value.code == "CONTEXT_LIMIT" and "2048" in caught.value.message
    # An explicit off has no allowance, so the same prompt fits.
    assert _schema_runtime(host)._infer(_job(reasoning="off"))["text"] == '"ok"'


def test_budget_uses_the_requested_window_and_forwards_options() -> None:
    seen: list[dict] = []
    runtime = _schema_runtime(_budget_host(20_000, seen))
    job = _job(context_window=32768, max_tokens=8192, reasoning="high")
    assert runtime._infer(job)["text"] == '"ok"'
    assert seen[0] == {"max_tokens": 8192, "temperature": None, "reasoning": "high",
                       "context_window": 32768, "conversation_id": None, "reasoning_budget": None,
                       "json_schema": {"type": "string"}, "should_stop": job.should_stop}


def test_window_above_the_model_maximum_is_a_context_limit() -> None:
    def limited(requested: int | None) -> int:
        raise ContextLimitError(requested or 0, 16384)

    host = SimpleNamespace(context_window=limited,
                           _post=Mock(side_effect=AssertionError("no tokenize")))
    with pytest.raises(ServiceError) as caught:
        _schema_runtime(host)._infer(_job(context_window=65536))
    assert caught.value.code == "CONTEXT_LIMIT" and "16384" in caught.value.message


def test_tool_path_forwards_reasoning_and_window() -> None:
    service = _Runtime(ServiceConfig(), None, None)
    service.state = "ready"
    captured: dict = {}

    def chat(messages: list, registry: Any, **kwargs: Any) -> tuple:
        captured.update(kwargs)
        return "answer", []

    service.facade = facade(text=SimpleNamespace(
        context_window=context_window, reasoning_allowance=reasoning_allowance,
        _post=lambda *args: {"tokens": [1]},
        stream_chat_with_tools=chat,
    ))
    job = _Job(str(uuid4()), JobSpec.parse({**TEXT, "reasoning": "low",
                                            "context_window": 8192}), "offline", float("inf"))
    try:
        assert service._infer(job)["text"] == "answer"
    finally:
        for executor in service.executors.values():
            executor.shutdown(wait=True)
    assert (captured["reasoning"], captured["context_window"], captured["temperature"]) == (
        "low", 8192, None)


# -- llama-server restart on a larger window -------------------------------------


@pytest.fixture
def served(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> tuple[TextHost, list[int]]:
    """A host whose server start only records the n_ctx it was started with."""
    path = tmp_path / "model.gguf"
    path.touch()
    model = InstalledModel(Catalog.default().get("granite-4.2-8b-q4km"), path)
    host = TextHost(binary_dir=tmp_path, context=8192)
    starts: list[int] = []

    def start(candidate: InstalledModel) -> None:
        starts.append(host.context)
        host._process = Mock()

    monkeypatch.setattr(host, "_start_server", start)
    host.load(model)
    return host, starts


def test_context_buckets_grow_in_powers_of_two_and_clamp() -> None:
    assert context_bucket(5000, 8192, 16384) == 8192
    assert context_bucket(8193, 8192, 65536) == 16384
    assert context_bucket(16385, 8192, 65536) == 32768
    assert context_bucket(40000, 8192, 49152) == 49152
    assert context_bucket(9000, 16384, 65536) == 16384


def test_larger_window_restarts_once_and_never_shrinks(served) -> None:
    host, starts = served
    assert host.max_context == 16384
    host.ensure_context(host.context_window(None))
    host.ensure_context(8000)
    assert starts == [8192]
    host.ensure_context(host.context_window(12000))
    assert starts == [8192, 16384] and host.context == 16384
    host.ensure_context(9000)
    host.ensure_context(16384)
    assert starts == [8192, 16384]
    with pytest.raises(ContextLimitError):
        host.context_window(16385)
    with pytest.raises(ContextLimitError):
        host.ensure_context(20000)
    assert host.loaded_model_id == "granite-4.2-8b-q4km"


def test_reload_starts_again_at_the_default_context(served) -> None:
    host, starts = served
    host.ensure_context(12000)
    model = host._model
    host.unload()
    host.load(model)
    assert starts == [8192, 16384, 8192]


def test_placement_bound_lowers_the_model_maximum(served) -> None:
    host, _ = served
    host.context_bound = 12288
    assert host.max_context == 12288
    host.ensure_context(10000)
    assert host.context == 12288


def test_restart_waits_for_in_flight_calls(served) -> None:
    host, starts = served
    release = threading.Event()
    holding = threading.Event()

    def in_flight() -> None:
        with host._lease():
            holding.set()
            release.wait(5)

    holder = threading.Thread(target=in_flight)
    holder.start()
    assert holding.wait(5)
    grower = threading.Thread(target=host.ensure_context, args=(12000,))
    grower.start()
    grower.join(0.2)
    assert grower.is_alive() and starts == [8192]
    release.set()
    grower.join(5)
    holder.join(5)
    assert starts == [8192, 16384]
    with host._lease():
        assert host._active == 1
    assert host._active == 0 and not host._restarting


def test_failed_growth_restores_the_previous_context(served, monkeypatch) -> None:
    host, starts = served

    def start(candidate: InstalledModel) -> None:
        starts.append(host.context)
        if host.context > 8192:
            raise HostError("out of memory")
        host._process = Mock()

    monkeypatch.setattr(host, "_start_server", start)
    with pytest.raises(HostError, match="could not grow its context to 16384"):
        host.ensure_context(12000)
    assert starts == [8192, 16384, 8192]
    assert host.context == 8192 and host.loaded_model_id == "granite-4.2-8b-q4km"
    assert not host._restarting


def test_failed_restore_unloads(served, monkeypatch) -> None:
    host, _ = served
    monkeypatch.setattr(host, "_start_server", Mock(side_effect=HostError("gone")))
    with pytest.raises(HostError, match="gone"):
        host.ensure_context(12000)
    assert host.loaded_model_id is None and host._process is None


def test_external_server_is_never_restarted() -> None:
    host = _host({"context": 4096, "max_context": 8192})
    host._start_server = Mock(side_effect=AssertionError("external"))  # type: ignore[method-assign]
    host.ensure_context(8192)
    with pytest.raises(ContextLimitError):
        host.ensure_context(8193)


def test_server_runs_two_pooled_slots_with_extracted_reasoning(tmp_path: Path,
                                                              monkeypatch) -> None:
    path = tmp_path / "model.gguf"
    path.touch()
    host = TextHost(binary_dir=tmp_path, context=8192)
    monkeypatch.setattr(host, "_ensure_binary", Mock(return_value=tmp_path / "llama-server.exe"))
    monkeypatch.setattr(host, "_wait_for_health", Mock())
    spawn = Mock(return_value=Mock())
    monkeypatch.setattr("orchestrator.hosts.text.subprocess.Popen", spawn)
    host.load(InstalledModel(Catalog.default().get("granite-4.2-8b-q4km"), path))
    host.ensure_context(9000)
    first, second = (call.args[0] for call in spawn.call_args_list)
    for cmd, n_ctx in ((first, "8192"), (second, "16384")):
        assert cmd[cmd.index("-c") + 1] == n_ctx
        assert cmd[cmd.index("-np") + 1] == "5" and "--kv-unified" in cmd
        assert cmd[cmd.index("--reasoning-format") + 1] == "deepseek"
    host.unload()


# -- no reasoning leakage ----------------------------------------------------------


def _delta(**delta: Any) -> dict:
    return {"choices": [{"delta": delta}]}


class _Echo:
    spec = ToolSpec(name="echo", description="echo",
                    parameters={"type": "object", "properties": {"v": {"type": "string"}}})

    def invoke(self, arguments: dict) -> dict:
        return {"echoed": arguments.get("v", "")}


def _streaming_host(rounds: list[list[dict]], payloads: list[dict]) -> TextHost:
    host = _host(QWEN4_PARAMS)

    def chunks(payload: dict, should_stop: Any = None) -> Iterator[dict]:
        payloads.append(payload)
        yield from rounds.pop(0)

    host._sse_chunks = chunks  # type: ignore[method-assign]
    return host


def test_stream_chat_drops_reasoning_deltas() -> None:
    payloads: list[dict] = []
    host = _streaming_host([[_delta(reasoning_content="Let me think"),
                             _delta(reasoning_content=" more."), _delta(content='{"a":'),
                             _delta(content="1}")]], payloads)
    assert list(host.stream_chat([], reasoning="high", json_schema={"type": "object"},
                                 context_window=16384)) == ['{"a":', "1}"]
    assert payloads[0]["chat_template_kwargs"] == {"reasoning_effort": "high",
                                                   "enable_thinking": True}
    assert payloads[0]["response_format"]["type"] == "json_schema"
    assert host._active == 0


def test_tool_rounds_keep_reasoning_in_history_only() -> None:
    payloads: list[dict] = []
    rounds = [
        [_delta(reasoning_content="I should call echo."),
         _delta(tool_calls=[{"index": 0, "id": "c1",
                             "function": {"name": "echo", "arguments": '{"v":"x"}'}}])],
        [_delta(reasoning_content="Now answer."), _delta(content="Done.")],
    ]
    host = _streaming_host(rounds, payloads)
    registry = ToolRegistry()
    registry.register(_Echo())
    seen: list[str] = []
    text, calls = host.stream_chat_with_tools([{"role": "user", "content": "hi"}], registry,
                                              on_text=seen.append, reasoning="low")
    assert (text, seen) == ("Done.", ["Done."])
    assert calls[0].result == {"echoed": "x"}
    assistant = payloads[1]["messages"][1]
    assert assistant["role"] == "assistant" and assistant["content"] is None
    assert assistant["reasoning_content"] == "I should call echo."
    assert payloads[1]["messages"][2]["role"] == "tool"
    assert all(p["chat_template_kwargs"] == {"reasoning_effort": "low", "enable_thinking": True}
               for p in payloads)


def test_reasoning_off_sends_no_reasoning_history() -> None:
    payloads: list[dict] = []
    rounds = [[_delta(tool_calls=[{"index": 0, "id": "c1",
                                   "function": {"name": "echo", "arguments": "{}"}}])],
              [_delta(content="ok")]]
    host = _streaming_host(rounds, payloads)
    registry = ToolRegistry()
    registry.register(_Echo())
    host.stream_chat_with_tools([], registry)
    assert "reasoning_content" not in payloads[1]["messages"][0]


def test_non_streaming_calls_return_content_only() -> None:
    host = _host(QWEN4_PARAMS)
    tool_calls = [{"id": "c1", "type": "function",
                   "function": {"name": "echo", "arguments": "{}"}}]
    responses = [
        {"choices": [{"message": {"role": "assistant", "content": None,
                                  "reasoning_content": "hmm", "tool_calls": tool_calls,
                                  "timings": {"n": 1}}}]},
        {"choices": [{"message": {"role": "assistant", "content": "Done.",
                                  "reasoning_content": "so"}}]},
        {"choices": [{"message": {"role": "assistant", "content": None,
                                  "reasoning_content": "ran out of tokens"}}]},
    ]
    sent: list[dict] = []
    host._post = lambda path, payload: sent.append(payload) or responses.pop(0)  # type: ignore
    registry = ToolRegistry()
    registry.register(_Echo())
    text, _ = host.chat_with_tools([], registry, reasoning="high")
    assert text == "Done."
    # Only chat-message fields go back (no server timings); reasoning stays in history.
    assert sent[1]["messages"][0] == {
        "role": "assistant", "content": None, "reasoning_content": "hmm",
        "tool_calls": tool_calls,
    }
    assert host.chat([], reasoning="high") == ""


# -- client and conversation ----------------------------------------------------------


def test_client_sends_reasoning_window_and_long_deadline() -> None:
    client = object.__new__(ServiceClient)
    submitted: list[dict] = []
    final = {"job_id": str(uuid4()), "turn_id": None, "state": "succeeded",
             "result": {"text": "ok", "calls": []}}
    client._submit = lambda spec, **kwargs: submitted.append(spec) or final
    client._poll = lambda job, **kwargs: final
    client.chat([{"role": "user", "content": "hi"}], reasoning="high",
                context_window=32768, max_tokens=16384, timeout=600)
    assert submitted[0]["reasoning"] == "high"
    assert submitted[0]["context_window"] == 32768
    assert submitted[0]["deadline_ms"] == 600_000
    assert submitted[0]["temperature"] is None
    client.chat([{"role": "user", "content": "hi"}])
    assert "context_window" not in submitted[1] and "reasoning" not in submitted[1]
    client.chat([{"role": "user", "content": "hi"}], reasoning="off")
    assert submitted[2]["reasoning"] == "off"
    JobSpec.parse({**submitted[0], "priority": "interactive"})


def test_conversation_forwards_reasoning_options() -> None:
    orchestrator = Mock()
    orchestrator.chat.return_value = "reply"
    convo = Conversation(orchestrator, "SYS", reasoning="low", context_window=16384)
    convo.say("hi", reasoning="high")
    kwargs = orchestrator.chat.call_args.kwargs
    assert kwargs == {"max_tokens": 512, "temperature": None, "reasoning": "high",
                      "context_window": 16384, "conversation_id": convo.conversation_id}
