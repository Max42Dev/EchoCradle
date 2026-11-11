# Model Orchestrator — API Sketch

**Summary:** A proposed engine-neutral local API for bounded agent runs, speech, image/mesh/motion/audio generation, capability discovery, transient artifacts, and observable execution.

**Status:** exploring — design sketch only; these routes and fields are not implemented by creating this document.

## 1. Contract position

Read [identity and responsibilities](model-orchestrator-role.md) first. The existing Python service is the implementation starting point, not something to replace with a second service.

**Existing API:** protocol 1, `/v1`, documented in [SERVICE_USAGE.md](../../../docs/SERVICE_USAGE.md) and implemented by [`service_protocol.py`](../../../orchestrator/orchestrator/service_protocol.py). It currently uses flat `JobSpec` fields, tools-only session creation, client-side remote-function execution, and separate text/TTS/STT jobs. Public visual startup is unavailable and documented default pipelines fail eligibility.

**Proposed API:** `/v2` below denotes a future replacement contract during development, not routes accepted today or a compatibility promise. If adopted, update service and clients together and remove superseded paths; do not build translation shims. All example IDs are explanatory placeholders, not runnable credentials or a final schema.

## 2. Transport, identity, and authority

- Authenticated HTTP on loopback for control, JSON, and bounded binary transfers; WebSocket for ordered events and tool results.
- Bind instance identity to the owned process bootstrap. Use bearer headers and private bootstrap/environment delivery, never tokens in URLs or logs.
- Proposed owner-only management credential is distinct from ordinary client-session authority. Current v1 uses one service token for shutdown when enabled; this distinction is new work. The game gateway accepts tool calls only on a trusted, authenticated game-client channel with a server-side binding to save, timeline, role, and allowed tool set; never derive authority from a label, correlation payload, or model-supplied character ID. The service enforces per-client quotas, but the game remains the authority on entity scope.
- A session is disposable execution context, not a character save. A job is one bounded generation task; an agent run is a text job with tools and bounded continuation rounds.
- Service principal/session identity is trusted; game entity IDs and timeline markers are correlation metadata. Only the game can attest character permissions and canonical revisions.
- Configuration, model/pipeline pins, provisioning policy, worker executables, and MCP adapter allowlists are trusted operator input. They are never model-authored job parameters.

Reject unknown fields, duplicate JSON keys, non-finite numbers, unsafe schema references, unbounded payloads, and unsupported parameter combinations. Negotiate concrete limits through capabilities, not arbitrary unbounded JSON dictionaries.

## 3. Capability discovery

| Method/path | Purpose |
| --- | --- |
| `GET /v2/health/live` | Control-plane liveness and service instance/protocol identity |
| `GET /v2/health/ready` | Configuration/coordinator state, not universal capability availability |
| `GET /v2/capabilities` | Typed capabilities, readiness facts, supported formats/methods, limits and blocking reasons |
| `GET /v2/status` | Sanitized queue/resource/provisioning snapshots; no paths, secrets, or hidden prompts |

Illustrative capability entry:

```json
{
  "id": "mesh.generate",
  "supported": false,
  "eligible": false,
  "dependencies": "unavailable",
  "loaded": false,
  "warm": false,
  "accepting_jobs": false,
  "reason": {"code": "UNSUPPORTED_CAPABILITY", "retryable": false},
  "input_formats": [],
  "output_formats": [],
  "methods": [],
  "limits": {}
}
```

`unsupported` differs from implemented-but-ineligible, installing, failed, and eligible-but-temporarily-busy. `accepting_jobs` is a snapshot, not a reservation. Capability reads have no download/inference side effect. An available pipeline advertises exact accepted options/schema, not just a model name.

Target capability IDs:

| ID | Input | Output | Notes |
| --- | --- | --- | --- |
| `language.generate` | Bounded messages, optional response schema | Text or validated structured value | No tool execution in schema-only mode |
| `language.agent` | Messages, permitted session tools, execution budget | Text, tool-attempt ledger, stop reason | Several logical roles may share one model |
| `speech.transcribe` | Audio artifact and supported language option | Final transcript; partials only if separately advertised | Complete utterance is the first contract |
| `speech.synthesize` | Text and approved voice ID | PCM/audio artifact; streaming only if advertised | Service completion is not audible delivery |
| `image.generate` | Prompt, optional reference artifact, supported image constraints | Image artifact | Editing is an optional advertised method |
| `mesh.generate` | Image artifact or text if supported | Self-contained mesh/material artifact | Report direct versus composite generation |
| `motion.rig` | Mesh and rig profile | Rigged asset | Independent from generating motion |
| `motion.retarget` | Rigged asset and approved source clip | Compatible animation artifact | Library provenance retained |
| `motion.generate` | Rigged asset, motion brief, clip constraints | Compatible animation artifact | No implied support for every skeleton |
| `audio.generate` | Brief, category `sfx`/`ambience`/`music`, duration | Audio artifact | Each category may have different eligibility |

Names describe the target contract, not currently available features. Additional capabilities require registered schemas and adapters. No arbitrary `run_model`/`execute_code` endpoint exists.

## 4. Sessions and tool execution

| Method/path | Purpose |
| --- | --- |
| `POST /v2/sessions` | Create a bounded execution context with immutable tool declarations and negotiated limits |
| `GET /v2/sessions/{session_id}` | Session state and negotiated limits |
| `GET /v2/sessions/{session_id}/events` | WebSocket upgrade; authenticate and negotiate event sequence |
| `DELETE /v2/sessions/{session_id}` | Cancel/close owned work and expire context, without deleting game saves |

Session request fields: `client_label`, `tools`, requested execution limits. A tool declaration contains `name`, `description`, `parameters`, and a server-configured execution binding. Client-dispatched bindings carry no executable callback over the wire. Trusted worker/MCP bindings must refer to an existing allowlisted registration; callers cannot supply a command, URL, filesystem path, or new server definition.

The response returns `session_id`, `service_instance_id`, `events_path`, and actual negotiated limits. Requested limits may be reduced, never raised above policy. The game keeps role/personality/history and supplies authorized messages for each job; a session label is not an authorization claim.

### Tool round trip

1. Open the session event socket and complete the handshake.
2. Submit `language.agent` with the session ID.
3. Service validates a model-produced call against the permitted declaration and emits `tool.call` with `dispatch_id`, tool name, arguments, deadline, and run correlation.
4. Client gateway verifies actual authority/revision/timeline, executes or rejects the action, and replies with a correlated `tool.result`.
5. Service records the attempt and continues within the tool-round/token/deadline budget.

Game tools must maintain durable idempotency records for side effects. The gateway assigns a stable action key from save ID, timeline epoch, initiating intent ID, and action ordinal (not the ephemeral service dispatch ID); it persists the normalized request digest and outcome atomically with the game mutation. On a retried reasoning turn, resolve the same initiating intent/ordinal through the ledger first; a different digest is a conflict, not a new action. A timeout after dispatch can mean **unknown execution outcome**, not safe failure. Never automatically repeat a non-idempotent action merely because the reply was lost. A fresh service instance does not recover the old dispatch ID.

MCP is an optional adapter behind this binding. The game tool gateway and Model Orchestrator event protocol are not renamed MCP servers by assumption. Authoring-only Blender/Unity Editor tools are not exposed wholesale to runtime characters.

## 5. Common generation job

| Method/path | Purpose |
| --- | --- |
| `POST /v2/jobs` | Validate and enqueue bounded work; return 202 with canonical snapshot |
| `GET /v2/jobs/{job_id}` | Canonical state, output/artifact metadata, progress, provenance and errors |
| `POST /v2/jobs/{job_id}/cancel` | Idempotent logical cancellation; report whether native work remains |

Illustrative image request:

```json
{
  "capability": "image.generate",
  "session_id": null,
  "input": {"prompt": "An original windswept observatory, painterly style"},
  "options": {
    "seed": 412,
    "width": 512,
    "height": 512,
    "output_format": "image/png"
  },
  "execution": {
    "priority": "background",
    "deadline_ms": 120000,
    "idempotency_key": "region-observatory-image-1"
  },
  "correlation": {
    "request_id": "request-example",
    "save_id": "save-example",
    "timeline_epoch": 4
  }
}
```

- `input` and `options` are strict per-capability tagged schemas, never unrestricted execution dictionaries.
- `execution` contains server-capped priority, total deadline including queue/dependency waits, and idempotency key. Output/token/tool/work limits are explicit in capability-specific schemas.
- `session_id` is required for client-tool agent jobs and session event streams; standalone batch jobs may omit it.
- `correlation` is bounded opaque metadata returned unchanged. It does not authorize a write or make the service the owner of saves.
- `model_id`, model paths, alternate pipeline selection, arbitrary download URLs, and commands are forbidden. Diagnose the actual pipeline through result provenance.
- Seeds are accepted only where advertised. Unsupported options fail explicitly. A seed is not a guarantee of bitwise cross-machine output.

For agent jobs, `input.messages` contains the bounded authorized transcript. `options` includes `max_output_tokens`, `max_total_tokens`, `max_tool_rounds`, and `max_tool_calls`. Tools plus a final response schema are mutually exclusive in this baseline, matching the existing limitation; supporting both later requires a separately specified mode.

## 6. Modality-specific request sketches

| Capability | Required core input | Representative negotiated options |
| --- | --- | --- |
| Language | `messages` | Temperature, output tokens, response schema **or** agent tool budgets |
| STT | `audio_artifact_id` | Supported language; final/streaming mode only as advertised |
| TTS | `text`, `voice_id` | Supported PCM format, language, rate controls if supported |
| Image | `prompt` | Seed, dimensions, negative prompt, reference image if supported |
| Mesh | Exactly one supported source: image artifact or text brief | Seed, format, target geometry budget; hard output validation limits remain server-owned |
| Rig | `mesh_artifact_id`, `rig_profile_id` | Supported target skeleton/body type |
| Retarget | `rigged_asset_id`, `source_clip_id` | Root-motion mode and supported clip constraints |
| Motion generation | `rigged_asset_id`, `prompt` | Seed, duration, supported motion constraints |
| Audio | `prompt`, `category` | Seed if supported, duration, format, loop intent |

Requested quality, vertex count, clip duration, or loopability can be hard constraints or best-effort hints only if the capability schema says which. Results disclose measured properties and validation status; “job succeeded” must not imply a quality certification that was never performed.

## 7. Job lifecycle and result

Lifecycle: **queued → waiting_dependencies → running → waiting_tool (agent only) → running → succeeded/failed/cancelled**. Intermediate states can be skipped, and tool waits may repeat within budget. Terminal logical state is immutable.

Every snapshot includes service instance, session/job identity, capability, revision, state, `host_pending`, correlation, stage progress, result/error, and sanitized execution provenance. `host_pending: true` after logical cancellation means leases/input ownership remain held until native completion or confirmed termination.

Results are capability-specific:

- Text: generated text **or** decoded validated structured output, output usage and stop reason.
- Agent: text, stop reason, bounded tool-attempt ledger, dispatch identities, execution/delivery status. A reported tool result is not proof of a game transaction unless the game ledger attests it.
- STT: final text, language if known, optional supported segments; do not invent confidence estimates.
- TTS: audio artifact metadata and format; no assertion that the player heard it.
- Assets: artifact metadata, actual method, dependencies, seed when applicable, measured media/geometry/motion properties, pipeline versions and validation results.

On restart, the service instance ID changes. This sketch promises no durable job/session recovery: old jobs and artifact IDs are unavailable. A succeeded job may outlive its transient artifact; the snapshot must then report output metadata together with explicit unavailability rather than advertise a working download link. The game owns accepted outputs and reconciles any dispatched action against its ledger before retrying. New instance-local idempotency cannot erase an already committed gameplay side effect.

## 8. Artifact ownership

| Method/path | Purpose |
| --- | --- |
| `POST /v2/artifacts` | Upload bounded binary input of an advertised media type; no arbitrary file paths/URLs |
| `GET /v2/artifacts/{artifact_id}/metadata` | Size, SHA-256, type, format details, expiry, dependency manifest |
| `GET /v2/artifacts/{artifact_id}` | Download validated bytes; range support only if advertised |
| `DELETE /v2/artifacts/{artifact_id}` | Release caller-owned transient artifact; in-flight jobs retain their leases |

Artifact metadata contains `artifact_id`, `media_type`, `byte_length`, `sha256`, `expires_at`, format-specific properties, and provenance reference. Admission takes an input lease or job-owned copy so expiry/deletion cannot invalidate running work. Large transfers have bounded storage reservations and must not be base64 JSON blobs.

Service artifacts are not durable game asset identities. Download, verify length/hash/dependency closure, store immutable game-owned bytes, and commit an asset manifest before using an output in a save. An expired/missing artifact after job success is an explicit failed handoff; regenerate or use a fallback, never silently activate it. Region activation is not an endpoint of this service.

## 9. Events, streaming, and cancellation

Proposed event envelope fields: protocol version, service/session identity, sequence, event ID, job ID, type, payload. Each direction has its own increasing sequence. Types include `hello`, `hello.accepted`, `job.state`, `job.progress`, `text.delta`, `tool.call`, `tool.result`, `artifact.ready`, and `error`.

Ordered delivery applies within one connected socket; no durable replay is promised here. A sequence gap/disconnect requires authoritative job polling and reconciliation. Pending tool calls fail closed/unknown as appropriate; reconnect does not authorize blind redispatch. A delta is provisional display output, not proof of a committed game action.

The baseline keeps audio in artifacts. True streaming STT/TTS would need separately negotiated audio framing, timestamps, bounded flow control, cancellation and discontinuity rules. Do not advertise binary audio, STT partials, or audible-delivery reconciliation simply because the WebSocket exists.

Cancel immediately stops publishing new output/tool requests once accepted, but may not stop native work immediately. Resources release only after actual completion. Cancellation does not roll back a dispatched game action; the client reconciles against the game ledger. The game also invalidates callbacks from old save/timeline epochs.

## 10. Errors, quotas, and idempotency

Errors contain stable `code`, safe `message`, `retryable`, `request_id`, optional `job_id`, and structured safe details. Never include tokens, prompts, private state, native tracebacks, or filesystem paths by default.

| Code | Meaning / caller response |
| --- | --- |
| `INVALID_SPEC` / `UNSUPPORTED_OPTION` | Fix request; do not retry unchanged |
| `UNSUPPORTED_CAPABILITY` | Adapter absent; offer a genuine fallback |
| `NO_ELIGIBLE_PIPELINE` | Audited stack unavailable; no bypass or invented alternate |
| `DEPENDENCY_UNAVAILABLE` | Required setup missing or failed under current policy |
| `RESOURCE_BUSY` / `QUEUE_FULL` | Defer within bounded retry/deadline policy |
| `RESOURCE_EXHAUSTED` / `STORAGE_FULL` | Reduce admitted work or free approved unused storage |
| `ARTIFACT_EXPIRED` | Restore from game-owned bytes or report unavailable input |
| `TOOL_REJECTED` / `TOOL_OUTCOME_UNKNOWN` | Respect rejection or reconcile actual side effect; never assume rollback |
| `DEADLINE_EXCEEDED` / `WORKER_FAILED` | Fail visibly; keep previous accepted content |
| `IDEMPOTENCY_CONFLICT` | Same key used with a different normalized request |

HTTP validation/auth failures occur before admission; accepted jobs report execution failures in canonical state. Quotas bound active/queued jobs, per-client fairness, aggregate artifact bytes, native workers, token/tool rounds, and transfer limits. Priority is a trusted client hint subject to service policy, not a model's right to starve other work.

Idempotency keys are scoped to authenticated principal/session/service instance and normalized request digest. Keep results for at least the negotiated retention window; advertise expiry. Retries after expiry or restart are not exactly-once guarantees. Side-effecting game tools require a separate durable action key and authority ledger. Priority is selected by an authenticated game coordinator, with bounded per-principal in-flight and queued limits, capped urgent capacity, and aging for admitted background work; models cannot request priority through tool arguments.

## 11. Setup and administration

Trusted operator configuration selects capability portfolios and network policy before startup; current fixed selections change through restart. Future owner-only routes may expose `POST /v2/preparations`, `GET /v2/preparations/{id}`, and `POST /v2/control/shutdown` for explicit setup/readiness/draining. These are proposed, not existing v1 provisioning routes.

A preparation request names already configured capabilities, never new model URLs or eligibility overrides. Its result reports eligibility, verified installation, and remaining blockers. Health readiness cannot substitute for this report. An offline-session policy prevents downloads after preparation; this needs implementation and tests before being promised. Closing an attached client must not stop a shared service.

## 12. World generation and API composition

No unrestricted `world.generate` or Unity scene-editing endpoint is included. The game combines:

1. `language.generate` with a region-spec schema, **or** `language.agent` with authorized planning/build tools.
2. Its procedural builder and game-side staged region record.
3. Image/mesh/motion/audio jobs, copying and verifying their outputs between stages.
4. Game-owned navigation, collision, consistency, and activation checks.

The initial client awaits each producer and submits the next job with actual leased artifacts; arbitrary dependency-graph submission is not assumed. Trusted composite adapters can expose their declared stages as one bounded capability later. They must not deadlock by holding a model/GPU lease while synchronously waiting for another job that needs the same lease. Release resources between stages and re-admit honestly.

If a dedicated neural terrain/scene model becomes viable, add a typed capability for a bounded region artifact with advertised formats and limits. It still cannot commit gameplay state or bypass region validation.

## 13. Implementation checkpoints

1. Agree on this target scope and make strict request/result/error schemas; do not treat examples as complete OpenAPI. `/v2` examples are not valid `/v1` payloads.
2. Replace strict service routes/protocol, capability discovery, Python and Unity clients, and usage documentation together; remove superseded contracts instead of adding shims. Preserve the existing service's admission, authentication, leases, and tool-outcome safeguards. Test authenticated game/owner credential separation and gateway authority independently.
3. Implement language/speech against real eligible stacks before claiming working inference; fake-backed contract tests are insufficient.
4. Add image, mesh, rigging/retargeting, motion, and audio separately as complete audited adapters become available.
5. Test cross-client quotas, restart identity, uncertain tool outcomes, stale epochs, disconnects, artifact expiry, cancellation/native completion, disk pressure, and network-blocked installed sessions.
6. Update Python/Unity clients and actual usage docs together. This proposal does not change service code or authorize downloads.