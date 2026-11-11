# Model Orchestrator — Identity and Role

**Summary:** The existing local Python Model Orchestrator is the game's shared AI execution service: tool-capable LLMs, speech, generated images, 3D assets, animation, and future sound/music capabilities behind one resource-aware boundary.

**Status:** exploring — clarified target role for an existing incomplete service, not a claim that all capabilities work today.

## 1. Which orchestrator?

**Model Orchestrator** means the existing service under [`orchestrator/`](../../../orchestrator/README.md). It is not another name for the narrator, game director, or world simulation. Do not introduce a second competing model service.

| Name | Identity | Responsibility |
| --- | --- | --- |
| Model Orchestrator | Local Python service and its runtime/worker processes | Provide AI capabilities, execute bounded requests, manage models and resources |
| Game director | Game-side application role, using a tool-capable LLM through that service | Develop situations, choose narrative goals, react to world events |
| Narrator | Player-facing agent role of the director | Describe revealable facts and communicate with the player |
| Character agent | Persistent game-side identity and reasoning context | Pursue an inhabitant's goals using authorized knowledge and actions |
| Game job coordinator | Ordinary game subsystem, not another AI service | Coordinate gameplay deadlines, world-building dependencies, validation and activation |

Use the full name **Model Orchestrator** in the design. “Agent orchestration” means a bounded inference/tool loop unless explicitly discussing the game director's planning. The service is a capability provider, not the world's all-powerful author.

## 2. Product contract

The game should be able to ask:

- “Run a reasoning turn with this authorized context and these tools.”
- “Transcribe this speech” or “speak this text using an available voice.”
- “Generate an image from this brief.”
- “Generate a mesh from this image or description, if supported.”
- “Rig this asset, retarget this motion, or generate compatible animation.”
- “Generate this sound effect, ambience, or music segment.”

The game requests a capability and supported constraints, not a model executable or arbitrary file path. The service reports whether it can actually provide that capability, what limits apply, and why it is unavailable otherwise. Text-to-3D may be a declared image-then-mesh pipeline rather than one neural model.

The Model Orchestrator is engine-neutral. Unity is its primary client, but experiments and other local tools can use the same service without recreating inference hosts.

## 3. What the service owns

1. **Capability discovery:** supported inputs/outputs, schemas, limits, eligibility, dependency readiness, and loaded/warm state.
2. **Pipeline selection:** resolve an eligible model/runtime/auxiliary stack under trusted startup configuration. Current selections are fixed until restart; this is not a promise of per-request model shopping.
3. **Provisioning:** permitted setup downloads, verification, installation, shared storage ownership, and safe cleanup. Downloads are not remote inference, but must respect the selected network policy.
4. **Scheduling:** bounded queues, deadlines, fairness, host serialization, RAM/VRAM admission, model residency, and work leases through native completion.
5. **Execution:** local text/speech/image/mesh/motion/audio adapters and trusted composite pipelines where dependencies are explicit.
6. **Agentic execution:** bounded LLM → validated tool request → correlated tool result → LLM loops. A logical agent does not require a dedicated model process.
7. **Transient results:** bounded artifacts, streaming events where supported, provenance, expiry, errors, cancellation and resource cleanup.
8. **Diagnostics:** actual pipeline identity, timing, resource observations, failures, and evidence needed to reproduce or investigate an accepted result.

Target worker-process isolation should contain native crashes; the current speech worker lanes do not yet provide that guarantee. The service must not describe logical cancellation as proof that native computation has stopped.

## 4. What stays in the game

- Authoritative state, saves, rules, world time, XP, skill manifests, inventories, and resolved actions.
- Narrator/character personalities, goals, durable memory, knowledge filtering, and campaign planning.
- Decisions about who should think next and whether a generated location is useful.
- Permission to act, gameplay transactions, tool-side deduplication, and timeline/revision validation.
- Microphone capture, playback, actual audible-delivery evidence, and user interruption.
- Region connectivity, collision/navigation requirements, simulation balance, and final activation.
- Durable ownership of accepted asset bytes and manifests after service artifacts expire.

Service sessions may hold disposable inference context, but never become the sole store of an NPC's memory. Restarting the service must not erase game history. Client-side microphone/VAD dependencies also need deployment planning; a speech API alone does not install the complete voice experience.

## 5. Agentic LLM and MCP boundary

An agent is an application role plus state, tools, and an inference loop—not a special model assigned permanently to a character. One local model can serve the narrator and many inhabitants in separate bounded sessions.

The game constructs each authorized context and allowlisted tool declaration set. The Model Orchestrator runs inference and routes tool requests. The registered tool host checks caller scope, current state, expected revision, and idempotency before executing. Results return to the same pending call. A model's argument claiming an identity or permission does not grant it.

**Default transport:** tools execute in the client/game gateway, matching the existing service's remote-function boundary. An MCP adapter can translate allowlisted MCP tools into this boundary; the existing JSON WebSocket tool protocol is not itself an MCP implementation.

**Optional trusted worker tools:** the service may expose narrow operations such as mesh conversion or rigging through packaged adapters. Configure these outside prompts. Never allow a gameplay agent to register an arbitrary MCP server, shell command, Python script, Blender script, filesystem root, or network endpoint.

Unity Editor MCP is development/editor automation, not a runtime world engine for a packaged game. Runtime tools must target a deliberately implemented player-side gateway. Blender may be an installed, isolated worker for supported asset operations, without requiring a development Unity Editor.

## 6. Capability map

| Family | Target operations | Main contract |
| --- | --- | --- |
| Language | Completion, validated JSON, tool-capable agent turns | Bounded context, output schema or tools, reasoning/tool budgets |
| Speech recognition | Utterance transcription; optional true streaming later | Explicit audio format, language support, final versus partial distinction |
| Speech synthesis | Text-to-speech; optional chunked synthesis | Approved voice identity, format, interruptibility, delivery stays client-owned |
| Images | Prompt-to-image and optional image editing | Dimensions, style references, input formats, output/provenance |
| 3D | Image-to-mesh; optional composite text-to-mesh | Scale, geometry/material budget, self-contained format, rig compatibility |
| Motion | Rigging, retargeting, optional neural motion generation | Skeleton, clip semantics, root motion and compatibility metadata |
| Audio | Sound effects, ambience, music | Duration, channels/sample rate, loop metadata and provenance |
| Additional models | For example optional embeddings or specialized inference | A registered typed capability, not a generic arbitrary-code escape hatch |

Neural generation and deterministic post-processing can coexist in a pipeline. Report what actually happened: retargeted library motion must not be labelled newly neural-generated motion. Method, asset rights, rig quality, and supported creature/body types matter independently of a successful job status.

## 7. Does 3D world generation belong here?

**Decision: world planning and activation belong to the game; bounded world-related inference or asset production belongs to the Model Orchestrator.** Do not make an unrestricted `generate_entire_world` endpoint the foundation.

Recommended pipeline:

1. The game director uses an agentic LLM to propose a region specification: functions, atmosphere, inhabitants, connections, constraints.
2. Game validators accept a bounded specification consistent with established geography and history.
3. A procedural region builder constructs reproducible layout, terrain, paths, and modular placement.
4. The Model Orchestrator supplies needed textures, props, meshes, animation, and ambience through typed jobs. Blender workers can build constrained procedural geometry or prepare assets.
5. Unity assembles the staged bundle, validates collision, scale, entrances, navigation, dependencies, and performance, then commits activation.

The agent can coordinate these steps through tools without owning their implementation. A dedicated local neural scene/terrain generator may later appear as an optional capability if it has an eligible pipeline and a bounded scene/terrain format. Its output still needs the same game validation; visually plausible geometry is not necessarily navigable or mechanically usable.

This hybrid avoids requiring a heavy world model, does not confuse scene editing with neural generation, and preserves persistence and testable constraints. A scene produced in Blender is not a complete game world until the game supplies rules, interactions, characters, and durable state.

## 8. Locality, readiness, and failure

- Inference never uses cloud APIs or remote fallback.
- Setup may fetch audited packages under trusted operator policy. A proposed offline-session mode must disable all network provisioning at the service boundary and verify the exact chosen pipeline's full dependency closure before entry; the current service can still install on startup or on demand. Test installed play with external networking blocked. Local inference alone does not imply an offline-ready session.
- Liveness, resolved configuration, eligible capability, installed dependencies, loaded model, successful inference, and activated game content are different facts.
- Entering the game need not wait for AI: use pending/error UI or deterministic fallback. Beginning an explicitly generative offline session requires its intended dependencies; optional capabilities can remain unavailable.
- Memory or disk pressure produces typed rejection/defer/failure, never silent overcommit, unsafe deletion, or a license-gate bypass.
- Artifacts are transient service-owned outputs until copied, hash-verified, and accepted into game-owned storage.

For each claimed modality, audit exact weights, voices and auxiliary models, native wheels/executables, bundled libraries, license notices and redistribution obligations, immutable downloads/hashes, and anonymous automatic acquisition under EU/commercial use. The present eligibility report clears **no complete default stack**: in particular the catalog's Qwen2.5-3B Apache label is incorrect (Qwen Research License), and the TTS-capable sherpa-onnx wheel links eSpeak GPL code affecting the shipped speech boundary. Public visual capabilities are unavailable; an experimental 3D run or an apparently open primary checkpoint is not product clearance.

## 9. Existing baseline and unfinished scope

Checked against current source and implementation documents, not older conceptual examples:

| Area | Current documented baseline | Target additions |
| --- | --- | --- |
| Service | Authenticated loopback Python service; Python and Unity clients | Capability-complete, robust execution layer |
| Language/tools | Text jobs, schema output, bounded client-executed function calls | Richer explicit agent-run controls and scoped execution contracts |
| Speech | Complete-utterance STT and bounded TTS PCM artifacts | Optional negotiated streaming; complete deployable voice stack |
| Visuals | Protocol/helpers/research workers; public startup unavailable | Audited portable image/mesh/animation adapters and provisioning |
| Music/SFX | Design/experiments, not implemented product capabilities | Independently eligible typed adapters |
| Selection/resources | Unified startup selection and runtime admission | Measured profiles and further validated scheduling features |
| Eligibility | Documentation reports all default stacks blocked | Clear complete-stack gates before claiming live product inference |

Source/doc inconsistencies exist: usage text still mentions disabling roles while the current configuration schema states there is no disabled pipeline selector. This role document does not resolve that through invented flags. Use the actual configuration parser and audited supported contract; the API sketch introduces no bypass.

The older [Model Orchestrator concept](../modelorchestrator.md) contains historical proposals such as task routes, shared file paths, deterministic asset claims, and dynamic selection. For implemented behavior, consult [service usage](../../../docs/SERVICE_USAGE.md), [configuration](../../../docs/ORCHESTRATOR_CONFIGURATION.md), [visual status](../../../docs/VISUAL_GENERATION_API.md), and [eligibility](../../../docs/PIPELINE_ELIGIBILITY.md). For the proposed target contract, continue to [model-orchestrator-api.md](model-orchestrator-api.md).