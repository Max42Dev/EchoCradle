# EchoCradle Model Orchestrator

A local service with an engine-neutral synchronous `ServiceClient`. One
[startup configuration](../docs/ORCHESTRATOR_CONFIGURATION.md) now controls fixed
pipeline selection, resource reserves, background provisioning and admission.
Run Python client calls on workers, not UI/audio threads.

**Eligibility (2026-11-28):** default pipelines are operationally eligible, so
default/missing configuration and `{}` resolve when the hardware fits. None is
cleared for distribution; audit findings are resolution warnings
([audit](../docs/PIPELINE_ELIGIBILITY.md#operational-vs-distribution-eligibility)).
No complete automatic visual pipeline is claimed.

This implements parts of the design in
[`ideas/model-orchestrator/`](../ideas/model-orchestrator/modelorchestrator.md).
The reusable package is **not** an experiment, but the full design is not built.
See [service usage](../docs/SERVICE_USAGE.md) for exact commands and wire fields.

## Status

| Area | State |
|---|---|
| Catalog, probe, joint resolver, managed store | Implemented; resource costs remain provisional |
| Text host (Strata) | Selectable; not distribution-cleared |
| Speech hosts (sherpa-onnx TTS + online/offline STT) | Selectable; not distribution-cleared; final service STT only |
| Remote tools | ✅ arbitrary validated function declarations; implementations stay client-side |
| Image / 3D / animation | CPU placeholders always; cached visual workers when deployed |
| Music / SFX hosts | ⬜ not yet |
| REST jobs/artifacts + JSON WebSocket; Python client | ✅ bounded first slice implemented |
| Unity client / interview prototype | ✅ typed jobs/tool outcomes; offline boundary tests pass |
| Binary WebSocket PCM / credits | ⬜ not yet |
| Text/speech weights + Strata provisioning | Background queue after resolution |
| Visual stack provisioning | Not implemented |
| Server history / delivery reconciliation | ⬜ not yet (delivery ledger exists in Python experiment client) |
| Joint resolution/admission | Resident all-selected or staged independent load estimates, fixed pins, pressure-driven inactive eviction, live memory rechecks and leases |

See [service architecture](../docs/ORCHESTRATOR_SERVICE.md). Audio uses bounded PCM
REST artifacts, not binary WebSocket transport. Serialized lanes keep blocking
native work off the HTTP event loop; native speech crashes can kill the service.

## Experimental character generation

Protocol/helpers and research workers exist for image/3D/animation. Startup can
select cached workers when a deployment exists (a missing one only warns) and
always offers CPU `placeholder-*` pipelines; no complete automatic visual installer exists. See
[visual status](../docs/VISUAL_GENERATION_API.md). Historical experiment results
and offline tests do not certify current player generation or playback.

## Model catalog

Inventory labels/preferences are not product clearance. `PipelineCatalog` joins
inventory to complete-stack audit evidence; no default is distribution-eligible.
See [findings](../docs/PIPELINE_ELIGIBILITY.md), including Qwen2.5-3B's incorrect
Apache label and unresolved native/speech provenance.

Use `auto`, `disabled` or an eligible exact **pipeline ID** in the config, not
model flags. Pins fail rather than substitute. CPU speech still requires RAM and
an audited/provisionable native runtime.

## External model and runtime configuration

Model weights, URLs, preferences and host-specific parameters remain in
`orchestrator/catalog.json` for **all supported modalities**. Native text engine
deployments (version, hardware variant, executable and ZIP URLs) now live in
`orchestrator/runtimes.json`, not `hosts/text.py`.

Set `ECHOCRADLE_MODEL_CATALOG` or `ECHOCRADLE_RUNTIME_CONFIG` to an external JSON
file. The standalone service also accepts `--model-catalog PATH` and
`--runtime-config PATH`; explicit paths take precedence over environment variables,
which take precedence over packaged defaults. Owned clients inherit the environment.
Files are loaded when constructing the facade/host or starting the service;
restart after editing them. Invalid overrides fail rather than silently reverting.

Copy the complete default file before editing; overrides replace it, not merge it.
To update a model, edit its descriptor and obtain matching complete-stack audit
evidence; preferences cannot clear it. To update Strata (or the llama.cpp that Dust uses), edit the pinned
`version`, archive URLs, aligned `archive_sha256` and `archive_size_bytes` together,
plus `variant` if the hardware build changes.
Do not select `latest`: runtime compatibility must be tested before deployment.

The packaged text model URLs identify immutable reviewed revisions and carry
publisher SHA-256s and exact published byte sizes. `ModelStore` enforces supplied
digests/sizes before publication; `RuntimeAssets` applies the aligned runtime
archive metadata through that downloader before publishing the complete runtime.
Speech has exact published sizes and available hashes, not universal digest
coverage. This fixes text/runtime artifact binding, not complete-stack eligibility
or proof that old extracted caches match publisher archives.

Unified startup publishes owned runtime binaries under
`models/runtime-<runtime-id>-<version>-<variant>/`. The text host gets this path from the service.
After eligible resolution, missing deployments including
companion DLL archives are staged and verified before publication.

These files are trusted operator configuration: runtime archives contain native
executables. HTTPS/path validation does not establish publisher trust; only use
verified release sources. Python dependencies such as `sherpa-onnx` remain in
`pyproject.toml` and must be updated through the Python environment, not JSON.
No unimplemented image/3D/audio runtime entries are invented.

## Install

```powershell
cd c:\projects\EchoCradle
python -m pip install -e .\orchestrator          # core, no heavy deps
python -m pip install -e ".\orchestrator[service]" # Python transport + service, no native speech runtime
python -m pip install -e ".\orchestrator[speech]" # + sherpa-onnx, numpy, sounddevice
python -m pip install -e ".\orchestrator[all,dev]" # service + text + speech + tests
```

Installing dependencies does not fetch weights or Strata. After audited
resolution, startup queues installation in the background; no default stack passes
today. Run `python -m orchestrator.configuration_gui` or installed
`echocradle-config` (Tcl/Tk required) without Unity/service/inference/downloads.
The facade supplies a lazy default managed cleanup backend. **Delete unused
models** is operational on a valid resolvable current draft, with owned-asset
preview, explicit confirmation and revalidation. Today's default draft cannot
resolve; an all-disabled control-plane-only draft can. Non-cleanup configuration
operations do not instantiate `ModelStore` or open `ManagedStorage`.

## The inspector

`python -m orchestrator.inspector` (or installed `echocradle-inspector`) opens a window that
shows what the running orchestrator does, refreshed every 5 seconds:

- the queue: running jobs at the bottom, the next one just above them;
- this PC and every PC connected to it, each with its VRAM and RAM to scale, the part the
  orchestrator may use, and the loaded models with what they hold now;
- a line from each job to its model. A dashed line is where a waiting job would run as things
  are now; the scheduler decides only when it can start.

Point at a model to see its jobs. Memory is measured per process (`usage.py`, Windows); a
dashed edge marks an estimate (speech runs inside the service, and a model that still loads).

The window only looks. It finds every orchestrator on this PC, also one the game started, and
waits when none runs. Friends in a multiplayer game see each other's memory sizes, models and
number of jobs, never what the jobs are about.

## The model store

**The store location is a constant and must not change between experiments:**

```
%LOCALAPPDATA%\EchoCradle\
    models\     <- downloaded weights, shared by everything
    cache\      <- content-addressed generated artifacts
    logs\
```

On non-Windows platforms the same layout is used under `XDG_DATA_HOME`. Set
`ECHOCRADLE_HOME` to override the root (tests, CI). Always resolve it through
`orchestrator.paths.model_store_dir()` rather than building a path yourself, so
every experiment reuses the same downloads.

A descriptor has exactly one layout: a single file (`url` + `single_file`), an
archive (`url` + `files` required after extraction), or **multi-file**
(`downloads`: each entry pins `role`, `path`, `url`, `sha256`, `size_bytes`; one
`model` file, at most one `mmproj`, any number of `part`). Hugging Face URLs must
resolve the descriptor's `revision`. Hosts locate files by role
(`InstalledModel.role_file("model")`; split GGUFs keep every split in one folder).

After a hashed download, the store keeps a verification record (sha256, size,
mtime per file) beside its metadata; readiness checks compare sizes and mtimes
and re-hash only when the record is missing or stale. Multi-file weights fetched
out-of-band onto the same volume can be adopted (verified, then moved, never
copied): `python -m orchestrator.store adopt <model-id> <dir>`.

## Service startup

Explicit `config_path` / `--config-path` wins over `ECHOCRADLE_CONFIG`, then
application-home `orchestrator.json`. See [schema and reserves](../docs/ORCHESTRATOR_CONFIGURATION.md).
Clients connect at liveness, not configuration/installation/warmup. Inspect
readiness and capability errors. No AI capability may gate game entry; use pending/
error UI or scripted fallbacks. Attached clients never shut down the service,
although its bearer token authorizes shutdown under `spawned_owner=True` (default).

### Standalone service for many game starts

From this folder, with the game's configuration:

```powershell
../.venv/Scripts/python.exe -m orchestrator.service --standalone --port 5010 --config-path ../Unity/Assets/Data/OrchestratorGame.json
```

Then start the game with `--orchestrator 127.0.0.1:5010`: it uses this service and only
disconnects when it quits, so the models stay loaded. Restart the service when its code or
configuration changed; Ctrl+C stops it. No client can shut it down. The access token is made
at start and kept in `%LOCALAPPDATA%\EchoCradle\service-5010.token`, readable by the current
user only, until the service stops (Python clients: `service_token.read_token(5010)`).
When a client disappears, its session jobs are cancelled with its socket; its other jobs
once nobody has asked about them for a minute.

### Application API

API shape only: this requires an existing config and complete eligible deployments;
today's defaults cannot run it. Check configuration/capability readiness first.

```python
import threading
from pathlib import Path

from orchestrator.client import ServiceClient, ServiceClientError
from orchestrator.client_types import Capabilities, Message, TextResult

messages: list[Message] = [{"role": "user", "content": "Hello"}]
cancellation = threading.Event()  # Another thread may call cancellation.set().
with ServiceClient.start_owned(config_path=Path("orchestrator.json").resolve()) as client:
  capabilities: Capabilities = client.capabilities()
  try:
    result: TextResult = client.stream_chat(
      messages, on_text=lambda delta: print(delta, end="", flush=True),
      cancellation=cancellation, timeout=30,
    )
    if result.state == "succeeded":
      print(result.text)
    else:  # Confirmed cancellation; text is not successful completion.
      print("Cancelled", result.job_id)
  except ServiceClientError as error:
    print(error.code, error.status, error.retryable, error.job_id, error.phase)
```

For an existing service use `ServiceClient.attach("http://127.0.0.1:5010")`;
the token comes from `ECHOCRADLE_SERVICE_TOKEN` (or the explicit `token` argument).
Attachment has no process ownership and does not change deployment policy.
`chat`, `stream_chat`, `chat_with_tools` and `stream_chat_with_tools` return
`TextResult`, not a string, iterator or `(text, calls)` tuple. Streaming delivers
deltas through `on_text`; the blocking method returns the authoritative outcome.
Failed jobs/transport/callbacks raise `ServiceClientError`, optionally carrying
`partial_result`. Confirmed cancelled text returns `state="cancelled"`.

`TextResult.calls` is a tuple of immutable `ToolOutcome` records: model-call and
dispatch IDs, arguments/result, server outcome, model-result delivery and separate
local execution evidence. Cancellation never undoes side effects. User callbacks
and tools run on the caller thread and cannot be forcibly interrupted; keep them
short. See [service usage](../docs/SERVICE_USAGE.md#python-application-client)
for registry contracts, error metadata, deadlines and cleanup limitations.

## In-process host API (model experiments)

`ModelOrchestrator` remains the low-level synchronous host facade used by
in-process diagnostics and benchmarks, **not the voice experiment launch path**.
It uses the same strict configuration/audit gate. Use `ServiceClient` for
application integration. Unity's `--text-only` changes interaction, not pipeline
selection; disable unwanted speech roles explicitly. Snippets describe the API,
not usable default inference. Direct host users must hold `request(capability)`
through full native work/generator lifetime; `ensure_model()` alone is not a lease.

```python
from orchestrator import ModelOrchestrator

with ModelOrchestrator() as mo:    # always releases model subprocesses
  print(mo.capabilities())      # snapshot; start queues background prefetch
  print(mo.chat([{"role": "user", "content": "Hello"}]))
  mo.speak("Hello there.", "out.wav")  # default voice, no ID required
  print(mo.transcribe("out.wav"))

```

### Streaming is synchronous, not async

`stream_chat()` and `speak_stream()` return ordinary iterators; advancing them
performs blocking inference/I/O. Model loading may block before an iterator is
returned. `stream_chat_with_tools()` blocks until the turn finishes and invokes
`on_text` on the calling thread. `speak_streaming()` synthesizes sentence by
sentence and returns a list after completion; it is not a background job.
STT partials require an eligible streaming recognizer; the service exposes final
transcripts only regardless of host support.

```python
with ModelOrchestrator() as mo:
  for delta in mo.stream_chat([{"role": "user", "content": "Hello"}]):
    print(delta, end="", flush=True)
  mo.stream_chat_with_tools(messages, registry, on_text=print)
  for result in mo.speak_stream(iter(["Hello. ", "Welcome back."]), "voice-out"):
    print(result.path)
```

In the tool example, `messages` and `registry` are caller-provided conversation
and tool definitions. The service wraps host inference in three worker lanes;
the interview client separately coordinates generation, sentence TTS and playback.

## How it fits together

```
config + hardware + audited pipelines ──► fixed resolved portfolio
request ──► provisioning queue ──► admission + leases ──► host ──► artifact
```

| Module | Responsibility |
|---|---|
| `catalog.py` + `catalog.json` | the declarative list of open-weight models |
| `probe.py` | VRAM / RAM / disk detection and the tier formula |
| `store.py` | the shared model directory, lazy download, extraction |
| `config.py`, `resolution.py`, `pipelines.py` | strict startup policy, joint selection, audited evidence |
| `provisioning.py`, `admission.py`, `storage.py` | priority installation, resource admission, ownership/leases/cleanup |
| `tools.py` | generic tools the model can call (JSON config read/write) |
| `streaming.py` | the incremental sentence splitter (LLM → TTS bridge) |
| `hosts/text.py` | Strata server lifecycle and chat |
| `hosts/speech.py` | sherpa-onnx TTS, streaming and offline STT |
| `orchestrator.py` | synchronous in-process host facade |
| `service_protocol.py` | exact bounded JobSpec, envelopes and validated tool declarations |
| `service.py` | automatic text/speech/runtime provisioning, auth, REST/JSON WebSocket, jobs and worker lanes |
| `client.py` | synchronous remote API, owned/attached lifecycle and PCM artifacts |
| `client_types.py` | message/capability types, registry protocol, immutable text/tool outcomes |

## Design rules this code follows

- **Local only.** No cloud calls, ever.
- **Complete-stack eligibility.** EU/commercial and anonymous-download evidence
  is mandatory for all dependencies; inventory labels are insufficient.
- **Disk is secondary.** Model choice is driven by VRAM fit and quality, never by
  free disk space. Disk pressure is handled by eviction, not downgrading.
- **Never attribute VRAM per process.** Windows/WDDM returns `[N/A]` for every
  PID, so footprints are measured as deltas of device `used` (exp. 0105).
- **Budget on peaks, not weights.** Unified reserves/runtime rechecks apply;
  estimates are not allocations or OOM guarantees.
- **LLM output is untrusted.** Structured output is schema-constrained *and*
  validated before use.
- **Speech adapters are CPU-only.** Zero VRAM does not establish RAM fit, runtime
  availability or complete-stack eligibility.

## Tests

```powershell
cd orchestrator
python -m pytest -q
```

The offline suite covers catalog/planning, hosts with fakes, strict schema and
wire contracts, rollback/quotas, client lifecycle, HTTP/WebSocket boundaries,
artifact integrity/ownership, typed outcomes and cancellation. It needs no
models, GPU or audio devices. The current Unity EditMode boundary suite also
passes; see [Unity validation](../Unity/README.md#validation). These results do
not certify real-model reliability, live audio or a new player build after the
2026-10-10 contract changes. Historical real-model evidence is not current
complete-stack eligibility or player acceptance evidence.

## Known limitations

- **One model per selected host.** Joint portfolio selection/admission does not
  keep two text models loaded.
- **Default pipelines are not distribution-cleared.** Joint resolution/admission
  runs them but cannot manufacture audit evidence or measured costs. Existing caches are not
  automatically adopted for deletion; eviction requires ownership and no leases.
- **Tool calling needs the right prompt/schema shape.** Instruction competition
  can suppress calls. Splitting extraction/persona was a historical finding;
  the current interview uses one call with short prompts and field meanings — see
  [`experiments/llm-runtimes/introduction-test-tts-sst/README.md`](../experiments/llm-runtimes/introduction-test-tts-sst/README.md).
- **Reasoning defaults per model.** A call without `reasoning` (or `null`) uses the
  model's catalog `reasoning.default`: `low` for the Qwen reasoning models
  (Qwen4-35B-A3B, Qwen3-8B), `off` elsewhere; an explicit `off` always disables
  thinking. `max_tokens` is the answer's budget: a thinking call gets a per-mode
  allowance on top (`low` 2048, `high` 8192 tokens) and the engine ends thinking
  there (per-request `reasoning_budget_tokens`), so thinking never leaves the answer
  empty. The service's context check counts the allowance, so a `high` call needs a
  window with room for it. Each catalog text model declares `reasoning.control`
  (`reasoning_effort`, `enable_thinking` or `none`) and `reasoning.default`, optional
  `sampling.off/on` sets, a default `context` and a `max_context` (see
  `orchestrator/text_params.py`). `max_context` values are conservative estimates,
  not measured memory budgets.
- **Images in, text out.** Only a text model whose catalog entry ships an `mmproj`
  sees images (service capability `kinds.text.vision`); others fail with
  `VISION_UNSUPPORTED`. User messages may carry PNG/JPEG parts (uploaded artifacts or
  earlier `image` jobs) and tool results may return images; see
  `orchestrator/images.py` and exp. 0117.
- **Bounded service, not the full Unity design.** PCM uses REST artifacts; there
  are no binary WebSocket credits, server history/delivery reconciliation,
  or automatic visual provisioning. The shipped Unity client uses the bounded REST/JSON transport;
  remote tools are arbitrary validated declarations, not a `config_set` allowlist.
- **Final-only service STT.** Offline SenseVoice has no partials; this client
  does not expose partials from online recognizers either.
- **Native crash risk.** Text/TTS/STT lanes are serialized threads, not isolated
  supervised hosts; native speech failure can terminate the entire service.
- **JSON answers are checked, not forced.** Strata follows a `json_schema` by prompt and
  prefix only; the service validates every answer.
