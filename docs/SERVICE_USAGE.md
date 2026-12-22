# Local service usage

**Status:** unified configuration, **2026-10-25**. Source of truth:
[`service.py`](../orchestrator/orchestrator/service.py),
[`client.py`](../orchestrator/orchestrator/client.py) and
[`service_protocol.py`](../orchestrator/orchestrator/service_protocol.py).
The broader [Unity service design](ORCHESTRATOR_SERVICE.md) is a design reference,
not this slice's wire contract. The [Unity client](../Unity/README.md) is
implemented, with typed canonical jobs/tool outcomes and passing offline
EditMode transport tests. Python's application entry is
`orchestrator.client.ServiceClient`; import it explicitly with the `service`
extra installed. Importing `orchestrator` alone does not require client extras.

## Install and prerequisites

From the repository root, using the project's Python environment:

```powershell
cd C:\projects\EchoCradle
python -m pip install -e ".\orchestrator[all,dev]"
```

This installs dependencies, **not weights or llama.cpp**. `{}`, blank input or
missing/default configuration resolves to operationally eligible pipelines when
the hardware fits; **none is cleared for distribution**, and audit findings appear
as resolution warnings ([audit](PIPELINE_ELIGIBILITY.md#operational-vs-distribution-eligibility)).
No automatic visual installer is claimed; visual roles use cached workers from local weights.

After successful resolution, provisioning runs in the background off the HTTP
event loop. Configuration readiness does not wait for installation or warmup.
The shared store is `%LOCALAPPDATA%\EchoCradle\models` (`ECHOCRADLE_HOME` overrides
home); competing services fail with `STORE_BUSY`. No AI capability gates game entry:
use pending/error UI or scripted fallbacks, keeping client calls off game/audio threads.

Use service `--config-path PATH` or owned-client `config_path=Path(...)`. Precedence:
explicit path, `ECHOCRADLE_CONFIG`, application-home `orchestrator.json`. Explicit/
environment-selected missing files fail. See [schema, reserves, exact pins,
background startup and safe cleanup](ORCHESTRATOR_CONFIGURATION.md).

The standalone `python -m orchestrator.configuration_gui` / `echocradle-config`
supplies lazy managed cleanup by default. **Delete unused models** works after a
valid current draft resolves, previews owned/unprotected candidates and actual
bytes, and requires confirmation and revalidation. Defaults currently cannot
resolve; cleanup is available only for a resolvable portfolio. Loading, describing, probing,
configuration preview, Auto configure and saving do not instantiate a model store
or open managed storage; only explicit cleanup opens the cleanup backend.

### External configuration

The service accepts `--runtime-config PATH` for native engine deployments and
`--model-catalog PATH` for model descriptors/preferences across text, TTS and STT.
Alternatively set `ECHOCRADLE_RUNTIME_CONFIG` and `ECHOCRADLE_MODEL_CATALOG`;
owned Python/Unity service processes inherit these environment variables.
Explicit CLI paths override environment paths; otherwise packaged JSON is used.
Configuration is trusted local operator input, never a job field or model output.
Overrides replace the complete file and require a service restart.

The default native runtime is pinned in `orchestrator/runtimes.json` to llama.cpp
`b13603`, variant `win-cuda-12.4-x64`. Unified startup publishes executable and DLLs
to `models/runtime-llama.cpp-b13603-win-cuda-12.4-x64/`; it passes this managed path
to the text host instead of the host's direct-call version/variant lookup.
Old flat version directories are not automatically adopted. Missing deployments
are queued only after eligible resolution, on startup or demand as configured.
See [configuration details](../orchestrator/README.md#external-model-and-runtime-configuration).

Packaged `catalog.json` text URLs now use immutable revisions with publisher
SHA-256s and exact published sizes. `runtimes.json` carries aligned hashes/sizes
for both native archives. The downloader enforces supplied digest and byte-count
checks before publication. Speech sizes and available digests are enforced too,
but some archives lack a published digest. Historical extracted caches are not
thereby verified against their discarded source archives.

Metadata overrides are not pipeline selectors or an audit bypass. Artifact binding
is fixed for the packaged text/runtime downloads; changed deployments still need
matching complete-stack evidence. Native/vendor notices, speech runtime/boundary
and provenance audits, and resource measurements remain unresolved. All default
stacks remain blocked; legacy inventory license labels are not clearance.

## Owned service

Use `ServiceClient.start_owned(config_path=...)` on a worker. It connects at
liveness, not configuration/installation completion. Inspect readiness and
capability states before AI use. No profiles or per-model startup flags remain.
For control-plane-only diagnostics, disable `agentic`, `tts`, `stt` and omit/disable
visuals; this does not provide inference. Unity's `--text-only` changes interaction,
not selection/prefetch: disable unwanted speech roles in the config explicitly.

Windows owner clients contain their service/descendants in a kill-on-close Job
Object. Closing requests graceful shutdown then terminates only the owned tree.
Tokens are generated internally and inherited, never put in arguments.

## Standalone service and attached experiment

In a PowerShell terminal, generate a cryptographically random token into an
environment variable without printing it. No actual secret is shown here:

```powershell
cd C:\projects\EchoCradle
$bytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
$env:ECHOCRADLE_SERVICE_TOKEN = [Convert]::ToBase64String($bytes)
python -m orchestrator.service --port 5010 --config-path C:\path\to\orchestrator.json
```

The service prints one bootstrap JSON line (port, instance ID, protocol version),
then logs to stderr. Bootstrap is not a readiness guarantee. There is one uvicorn
process (`workers=1`), no reload, and four serialized worker lanes (text, TTS,
STT and a retained visual protocol lane; no selectable visual backend).

In another terminal with the **same environment token** supplied through a
trusted local environment/secret mechanism, attach:

```python
from orchestrator.client import ServiceClient

with ServiceClient.attach("http://127.0.0.1:5010") as client:
  print(client.capabilities())
```

A separately opened terminal does not inherit the first terminal's newly set
variable. Arrange the matching environment securely; never put the token in
arguments, URLs, docs, logs or committed files. The client reads
`ECHOCRADLE_SERVICE_TOKEN` and sends bearer headers. An attached client cancels
its own active jobs/closes sockets on exit, but **never shuts down or kills the
standalone service**. Stop that service in its owner terminal.

**Shutdown authorization limitation:** `ServiceConfig.spawned_owner` defaults to
`True`, including this standalone CLI. The **same bearer token grants access to
`POST /v1/control/shutdown`**; there is no separate owner credential. Attached
client behavior is a lifecycle convention, not a token privilege boundary.
Programmatic `spawned_owner=False` denies shutdown, but there is no CLI flag for it.

## Implemented API (protocol version 1)

Image/3D/animation resolve to cached visual workers (weights on disk), with CPU
`placeholder-*` pipelines as fallbacks. See [visual status](VISUAL_GENERATION_API.md); protocol
support is not automatic deployment.

Every REST route and WebSocket upgrade requires `Authorization: Bearer ...`.
Host must match the loopback listener; browser origins are rejected by default.
JSON is UTF-8, capped at 4 MiB, with duplicate keys, non-finite values, excessive
depth and unknown spec fields rejected. No compatibility translation is provided.

| Route | Actual behavior |
| --- | --- |
| `GET /v1/health/live` | Instance/protocol identity; not proof models are ready. |
| `GET /v1/health/ready` | 200 after configuration resolution/coordinator startup; not installation or warmup. Otherwise 503, state and startup error. |
| `GET /v1/capabilities` | Config/resolved/provisioning snapshots, kind states and separate `loaded`/`warm`. Provisioning feature flags are not evidence of eligible stacks or visual support; reads do not trigger downloads. |
| `POST /v1/sessions` | 201; accepts only `tools` (native function declarations, default `[]`). Returns session ID/events path. |
| `DELETE /v1/sessions/{id}` | Cancels session jobs and closes its socket. |
| `POST /v1/jobs` | 202 after validation/quota admission; inference runs in a worker lane. |
| `GET /v1/jobs/{id}` | Canonical snapshot, shared with submit/cancel and `job.state`: version, instance/session/job/turn identity, kind, state, revision, `host_pending`, result/error and `selected_model` diagnostics. |
| `POST /v1/jobs/{id}/cancel` | Same canonical snapshot; logical cancellation, native work may still be pending. |
| `POST /v1/artifacts` | 201; raw PCM16 little-endian mono, `Content-Type: application/octet-stream`, `X-Sample-Rate: 16000`, 1..480,000 samples (30 s / 960,000 bytes). Returns artifact ID. |
| `GET /v1/artifacts/{id}` | Raw PCM, sample rate/count, SHA-256 and ETag headers. Not WAV; no range contract. |
| `DELETE /v1/artifacts/{id}` | Release published PCM storage; repeated deletion returns 404. The client attempts deletion after verifying TTS; failed cleanup does not discard usable audio. |
| `POST /v1/control/shutdown` | 202 drain when configured `spawned_owner=True`; same service bearer token authorizes it. |

### Exact `JobSpec`

Only these fields are accepted; `kind` is required:

| Field | Default / restriction |
| --- | --- |
| `kind` | `text`, `tts`, `stt`; visual protocol kinds exist but are unavailable through public startup. `dialogue` rejected. |
| `session_id`, `turn_id` | Optional UUIDs; a turn requires a session. |
| `messages` | `[]`; at most 256 objects with `role` and `content` (text ≤131,072 characters, or a list of text and image parts). Roles: `system`, `user`, `assistant`, `tool`. In a caller-run agent loop (see `tools`), an `assistant` message may add `tool_calls` (`[{id, name, arguments}]`, at most 16, `arguments` the model's JSON text as returned) and `reasoning` (the round's thinking); a `tool` message needs `tool_call_id`. Images are valid in `user` and `tool` messages. |
| `text` | Optional nonempty string; ≤300 characters for TTS, otherwise ≤16,384. |
| `input_artifact_id` | Optional UUID; required for STT, forbidden for other kinds. |
| `max_tokens` | 512; integer 1..32,768 (reasoning plus answer tokens). Prompt + `max_tokens` + 256 must fit the call's context window (`CONTEXT_LIMIT`). |
| `temperature` | `null` = the model's catalog sampling default for the reasoning mode (0.7 if none); else a finite number 0..2, which overrides it. |
| `reasoning` | `off`; text only. `off`, `low` or `high`, identical for every model: the catalog maps it to the model's control (`reasoning_effort`, `enable_thinking`, or `none` = ignored) and sampling set. Reasoning text never appears in results or deltas. |
| `context_window` | `null` = the model's configured `context`; text only. Integer 512..1,048,576 tokens the call needs; above the model's `max_context` fails `CONTEXT_LIMIT`. A larger window restarts `llama-server` with a bigger power-of-two n_ctx (never shrinks per call). |
| `conversation_id` | `null` = a one-shot call; text only. 1..64 characters `[A-Za-z0-9_.:-]` naming the conversation or agent loop the call continues (an NPC ID, a UUID). Each conversation keeps its own llama-server slot (`resources.text_slots`, default 5: one for one-shots, four for conversations), so the next call with the same ID only processes the new messages. When all conversation slots are taken, the least recently used conversation gives up its slot and waits in the host-RAM prompt cache. All slots share one KV pool: when their histories together exceed it, idle slots lose their cache (the call still succeeds). Not the socket `session_id` (a transport, renewed per tool set). See exp. 0118. |
| `tools` | Optional; text only. At most 16 function declarations (as in a session's tools). Makes the job ONE model round of a caller-run agent loop: the result's `tool_calls` are returned, not executed. Not combinable with `max_rounds`, `tool_timeout_ms` or `json_schema`. |
| `parallel_tool_calls` | Optional boolean of a job with `tools`: whether the model may request several calls in one round. |
| `reasoning_budget` | Optional; text only. Integer 0..32,768: the thinking tokens a call that thinks gets, replacing the reasoning mode's allowance (`low` 2,048). Counts toward the context window like the allowance; a call with `reasoning: off` still does not think. |
| `max_rounds` | 4; text only. Integer ≥1: model rounds a tool turn may take. When they run out, one last round without tools forces a text answer. The caller's choice; long agent loops (exp. 0121, 22 rounds) need more than 4. |
| `tool_timeout_ms` | 5,000; text only. Integer 1..3,600,000: how long the service waits for one remote tool result before the call fails `TOOL_TIMEOUT` (outcome unknown). Raise it for slow tools such as renders. |
| `deadline_ms` | 30,000; integer 1,000..3,600,000 for text (120,000 for TTS/STT), measured from the job's start. |
| `idempotency_key` | Optional nonempty string ≤128 characters, scoped to session/instance. |
| `streaming` | `false`; boolean, only text. Requires a negotiated session socket. |
| `json_schema` | Optional schema object, text jobs only (streaming or not). Valid JSON Schema, ≤16 KiB; references are rejected. Grammar constrains generation; bounded final JSON values (object, array or scalar roots) are validated. Tool-enabled sessions cannot combine it with tools. |

`text` requires messages or text; supplied text is appended as a user
message. There is no automatic STT → text → TTS voice-pipeline job.
TTS requires text, no messages or streaming. STT requires an uploaded
PCM artifact, no text/messages/streaming; submission consumes the input artifact.
TTS/STT require their selected pipelines. Text jobs in a session with permitted tools
also require a negotiated socket, even if `streaming=false`.
`json_schema` with a tool-enabled session fails `INVALID_SPEC` rather than
silently bypassing tools. Request/event envelopes remain JSON objects even when
generated JSON has an array/scalar root; text results contain the serialized
JSON string, not a decoded application value.

Example accepted standalone text submission body:

```json
{"kind":"text","text":"Tell me about this town.","max_tokens":128,"temperature":0.7,"deadline_ms":30000,"streaming":false}
```

There are **no `input`, `output`, `seed`, `model_id` or speaker job fields**,
and session `delivery_mode` is removed. Unknown fields are rejected, not translated.
Text results contain `text` and `calls`; a job with `tools` returns `text`,
`reasoning`, `tool_calls` (`[{id, name, arguments}]`), `finish_reason` and
`timings` (llama-server's `prompt_n`, `prompt_ms`, `predicted_n`, `predicted_ms`, ...)
instead. TTS results contain
`artifact_id`, `sample_rate`, `sample_count`, `sha256`; STT results contain `text`.
Each text call record contains `id` (model-call identity, possibly null),
`dispatch_id` (nullable UUID), `name`, `arguments`, `result`, `outcome`
(`rejected`, `completed`, `unknown`) and `result_delivered`. Result and complete
REST/WebSocket envelope byte budgets are checked before declaring success.

### Caller-run agent loops

A caller that runs its own loop (its own round logic, thinking budget per round,
tool execution, image pruning) submits one text job with `tools` per model round.
The service returns the model's tool calls; the caller runs them and submits the
next round with the whole history: the previous round's assistant message
(`tool_calls` exactly as returned, plus `reasoning`) and one `tool` message per
call. Every round names the same `conversation_id`, so its slot still holds the
history and only the new messages are processed. Tool results may carry images
(`{"type": "image", "artifact_id": ...}` parts in the `tool` message); a request
holds at most 64 images, so a long loop drops or replaces old ones itself.
Rounds of different conversations (a main agent and a sub-agent) keep separate
slots. Jobs of the text model still run one at a time.

```python
history = [{"role": "system", "content": SYSTEM}, {"role": "user", "content": TASK}]
while True:
    step = client.chat_round(history, TOOLS, conversation_id="builder.1",
                              reasoning="low", reasoning_budget=1024, max_tokens=4096)
    history.append(step.as_message())
    if not step.tool_calls:
        break
    for call in step.tool_calls:
        result = run_tool(call.name, json.loads(call.arguments))
        history.append({"role": "tool", "tool_call_id": call.id, "content": result})
```

### JSON WebSocket and remote tools

`/v1/sessions/{id}/events` allows one socket per session. Each direction has its
own contiguous sequence starting at 1. Envelopes carry `v: 1`, `seq`, `type`,
`payload` and identity fields; the server supplies instance/session/job/turn IDs.
First send `hello` with `{}`; wait for `hello.accepted` before submitting streaming
jobs via REST. Client events: `hello`, `ping`, `turn.cancel` (payload `job_id`),
`tool.result` (payload `call_id`, `result`). Server events: `hello.accepted`,
`pong`, `job.state`, `text.delta`, `text.end`, `tool.call`, `error`.
There is no `turn.start`, binary PCM, audio-stream framing, sample credits,
delivery event or STT-partial event. Ping interval is 5 s; idle timeout 15 s.

The client supplies at most 16 native function declarations (name, description,
JSON Schema parameters), bounded to 16 KiB total. Schema references and duplicate
names are rejected. The service validates arguments; the client performs domain
validation and executes only its registered implementation, returning a correlated
result. No executable callbacks are uploaded or executed by the server. One pending
call per session; the job's `max_rounds` (default 4) and `tool_timeout_ms` (default
5 s) bound the turn, with no separate cap on the number of calls; tool
arguments/results ≤1 MiB. Late/duplicate results cannot resume
cancelled work; a timeout after dispatch means the action outcome is unknown.
The client has bounded per-turn call-ID deduplication, not a durable action ledger.
Socket `tool.call.call_id` and `tool.result.call_id` are dispatch UUIDs, **not**
model-call IDs. Final job snapshots include rejected attempts that never reached
the client and interrupted/unknown attempts, not just locally dispatched calls.

### Python application client

Connection ownership is explicit:

This illustrates the client API, not a currently working default inference setup.
The config must exist; inspect configuration and capability errors before use.

```python
import threading
from pathlib import Path

from orchestrator.client import ServiceClient, ServiceClientError
from orchestrator.client_types import Capabilities, Message, TextResult

messages: list[Message] = [{"role": "user", "content": "Tell me about this town."}]
cancellation = threading.Event()
with ServiceClient.start_owned(config_path=Path("orchestrator.json").resolve()) as client:
  capabilities: Capabilities = client.capabilities()
  try:
    result: TextResult = client.stream_chat(
      messages, on_text=lambda delta: print(delta, end="", flush=True),
      cancellation=cancellation, timeout=30,
    )
    if result.state == "succeeded":
      print(result.text)
    else:
      print("Cancelled", result.job_id)
  except ServiceClientError as error:
    print(error.code, error.status, error.retryable, error.job_id, error.phase)
```

Use `ServiceClient.attach("http://127.0.0.1:5010")` to attach with the inherited
environment token; an explicit `token` may instead come from a trusted secret
source. Attachment never acquires process ownership or changes startup policy.
`start_owned(config_path=...)` owns shutdown, connecting at liveness. This API
example is not usable default inference today; inspect configuration errors and
dependency states. Attachment cannot alter startup policy. Unity's `--text-only`
skips speech interaction/devices but does not change the unified pipeline policy.

`chat(messages, ...)`, `stream_chat(messages, on_text=..., ...)`,
`chat_with_tools(messages, registry, ...)` and
`stream_chat_with_tools(messages, registry, on_text=..., ...)` all return
`TextResult`. Streaming methods are blocking callback APIs, **not iterators**.
The result contains terminal `state`, authoritative final or partial `text`,
`job_id`, nullable `turn_id` and immutable tuple `calls`. Successful and confirmed
cancelled text turns return typed outcomes; failed jobs/transport/callbacks raise
`ServiceClientError`, optionally carrying `partial_result`. Never treat partial
text or a cancelled turn as successful completion. No `should_stop` predicate
is accepted by this application API: pass `cancellation=threading.Event()` and
set it from any thread. Direct in-process hosts have a different contract.

Types live in `orchestrator.client_types`: `Message`, `TextResult`, `ToolOutcome`,
`Capabilities`, `KindCapability`, `PcmCapability` and the `ToolRegistry` protocol.
The package root re-exports result/capability types without client imports;
root `ToolRegistry` remains the concrete implementation from `orchestrator.tools`.
The registry protocol requires `specs() -> list[dict[str, Any]]` (native function
declarations) and `invoke(name, arguments) -> Any` (bounded JSON result).
The concrete registry is compatible; applications may supply their own.
Declarations are validated before creating a session; arbitrary validated names
are supported, not just `config_set`. Tool choice is automatic, never required.
Tool turns take `max_rounds` (default 4) and `tool_timeout` in seconds (default 5);
both are the caller's choice, bounded only by the call's `timeout`.
`chat_round(messages, tools, ...)` runs one round of a caller-run loop (see above) and
returns a `TextRound` (`text`, `reasoning`, `tool_calls` of `ToolCallRequest`,
`finish_reason`, `timings`; `as_message()` gives the round's history message).

`ToolOutcome` separates nullable `model_call_id` and `dispatch_id`, immutable
`arguments`/`result`, server `outcome`, `result_delivered` and `executed_locally`.
`completed` means the service received a result, **not successful gameplay**;
`result_delivered` means a response was observed to a model continuation containing
the result, **not registry receipt or a socket send**. Rejected attempts can have
their error result delivered too. Failed/empty continuations conservatively leave
delivery unconfirmed; this flag does not prove the model acted on the result.
Local execution evidence is independent and can be present for an unknown
outcome or a missing final server record. An immediate cancellation snapshot may
lack attempts while native work remains pending; Python merges local calls and
Unity retains `LocallyExecutedDispatchIds` separately. Cancellation/timeout never undo side
effects; keep implementations short, idempotent where appropriate, and revocable.

Exceptions preserve sanitized `code`, nullable HTTP `status`, `retryable`,
nullable `job_id`, `phase` and optional `partial_result`; they do not expose
arbitrary remote prose/transport exceptions. Service application, routing and
unexpected errors share a bounded `error` envelope (`code`, `message`,
`retryable`, `job_id`). Nonapplication HTTP/transport/protocol failures remain
explicit client errors. `ServiceCancelledError` is available for cancellation
errors outside a confirmed typed text result.

Text callbacks and `registry.invoke` run only on the calling thread.
Callbacks must hand off work immediately, not wait for synthesis/playback.
The interview does so with a separate speech worker. Queued text is bounded by
the service's per-turn token/output limits; PCM/playback remain serialized.
Plain `chat` and `stream_chat` remain available, including optional response
schemas for applications that explicitly need structured text. The interview
does not use a response schema or ask for JSON speech.

#### Deadlines, cancellation and artifact ownership

REST defaults to `deadline_ms=30000` including queue time. Python submissions
use 120,000 ms; text methods separately accept `timeout` in `(0, 120]` seconds
(default 120), with one monotonic total budget across session/negotiation,
admission, polling/streaming and ordinary cleanup. Transport waits are bounded
to the remaining budget and at most five seconds, not reset indefinitely by
incoming bytes. Startup/readiness and owner shutdown have separate budgets.
An expired budget or failed cancellation reconciliation raises an explicit
error; the client does not invent confirmed remote cancellation. Best-effort
cancel cleanup can continue on a detached bounded thread after return without
replacing the primary failure or extending the caller's operation wait.

The watcher can revoke/cancel remote work while user code is running, but Python
cannot forcibly interrupt a synchronous callback/tool. Such code may overrun
the total budget and has no hard return-time guarantee. An already-started
side effect can still finish after cancellation; handle revocation in the tool.

`client.tts.synthesize_samples(sentence)` returns `(float32_samples, sample_rate)`
and chunks within a 2,400-character / 120-second combined budget, including
artifact transport and best-effort deletion. `transcribe_samples(samples,
rate=16000)` returns final `str` within its 120-second transport/inference budget;
`transcribe(wav_path)` first validates/downmixes/resamples a bounded PCM16 file.
No service STT partial callback is supported. Verified TTS audio survives failed
deletion. Python and Unity delete unconsumed STT uploads on definite validated 4xx
or `503 NOT_READY` admission rejection (Python also handles local validation
failure), not arbitrary 5xx, malformed errors or ambiguous transport failures;
TTL handles uncertain ownership. Admitted STT
uploads are consumed by the service. Do not retry mutations blindly after an
unknown outcome.

## Bounds, lifecycle and limitations

- At most four sessions, one active job/session, 16 queued/active jobs including
  native-cancel-pending work, 256 retained jobs. Text/TTS/STT each have one worker;
  one lane per kind. Worker lanes are threads, **not crash
  isolation**: a native crash can kill the entire service.
- JSON event queue: 64 messages / 256 KiB, 5 s slow-consumer guard. Prompt budget
  uses conservative serialized-prompt tokenization with a 4,096-token context;
  exact chat-template accounting is not implemented. Generated text ≤1 MiB.
- Server TTS ≤300 chars / 20 s per job. The client can split a sentence into
  ≤300-character whitespace chunks, bounded to 2,400 chars / 120 s total; it
  downloads and integrity-checks completed PCM artifacts, not binary socket audio.
- Artifact/input storage budget: 64 MiB, ≤256 published artifacts. Artifacts and
  completed jobs expire after 600 s; disconnected sessions after 60 s. Jobs,
  sessions, artifacts and idempotency records are **in memory**, lost on restart.
  The client attempts to release verified TTS artifacts immediately; completed job records
  remain subject to the retention quota.
  The shared installed model store persists; generated service PCM does not.
- States: queued/running/waiting_tool → succeeded/failed/cancelled. Logical cancel
  revokes delivery immediately, but `host_pending` stays true until native work
  returns. An in-flight TTS call is not forcibly interruptible; late audio is
  discarded. Do not equate terminal job state with freed host resources.
- The Python client API is synchronous/blocking despite remote worker execution;
  text callbacks/tools run on the calling thread, with independent socket-reader,
  heartbeat and cancellation threads. Do not call it on a UI/audio callback.
- Joint resolution/admission exists with fixed pins and leases; no default is
  distribution-cleared and costs are provisional. No server history/delivery
  reconciliation, automatic visual provisioning, game telemetry or music/SFX.
  Visuals are CPU placeholders or cached workers. Tools are not a durable gameplay ledger.
- STT receives completed audio and returns final text only, including when using
  an online recognizer internally. SenseVoice is offline; recognition partials
  are not exposed by this service/client. Microphone barge-in uses local VAD.

## Real-model smoke and evidence

The 2026-10-10 hardening is covered by offline service/client boundary tests and
the passing Unity EditMode suite documented in [Unity validation](../Unity/README.md#validation).
Final Python integration audit: **369 orchestrator tests passed; 122 interview
tests passed, 1 live-model test deselected**. No C# changes were made in that audit,
so the preceding Unity batch result was not rerun.
No models, audio devices, audible playback or new player build were exercised
for this documentation update. The runs below are **historical 2026-10-06 evidence**, not
a rerun of the changed contracts or proof of current native/audio behavior.

Historical smoke scripts are not a current unified-config launch guide. Do not
treat them as proof that today's audited defaults can launch. No downloads,
inference, player builds or devices were exercised for this documentation update.

Recorded **passed** run on 2026-10-06:
`experiments/llm-runtimes/introduction-test-tts-sst/out/service_smoke_peter/report.json`.
Actual models: Granite 4.2-8B Q4_K_M, Kokoro (speaker 7, 24 kHz), SenseVoice
(16 kHz, `partials=false`). Config: username **Max**, style **medieval with
mountains and ancient castles**, AI name **Peter**. `play_requested=false`,
`speaker_playback_completed=false`, `microphone_tested=false` and
`runtime_voice_validation=false`: a successful real-model offline round trip,
**not** evidence of microphone, speaker or full-duplex voice validation.

The primary `main.py` entrypoint also completed a real streamed text/tool plus
concurrent sentence-TTS run, writing `out/service_main/config.json`. After the
artifact/housekeeping fixes, real TTS → STT returned “The service is ready.”,
text inference succeeded, and the owned service exited with code 0 with no
remaining `llama-server.exe`. Existing regression suites passed: **238
orchestrator tests and 96 experiment tests**, with one live test deselected.

Historical diagnostic scripts (`diagnostic_run.py`, `diagnose_*.py`, speech
benchmarks and hardware tests) are **in-process model/device experiments**, not
the service launch entrypoint. Their direct host paths can have different setup
and download behavior; old experiment selectors may be stale. Use the unified
configuration and service/client entrypoints above, not legacy experiment examples.