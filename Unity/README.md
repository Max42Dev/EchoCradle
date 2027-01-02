# EchoCradle Unity project

Unity **6000.6.3f1**, Windows x64. Open this `Unity` directory in Unity Hub.

**`Assets/Scenes/Game.unity`** is the only scene: main menu with New World,
per-story save slots with older snapshots (load), fullscreen/voice toggles and
Exit, then the RPG runtime (`Assets/Scripts/Rpg`). The voice interview that sets
up a new world runs inside it. It is generated on first import if absent.

The orchestrator starts in the background as soon as the application opens; the menu
shows its status. Each model loads when the game first needs it. Closing the application also shuts
down its owned service.

Every entity is a generated 3D model (DreamShaper → TripoSG), and every humanoid
character is also rigged and animated (`animate_3d`: SkinTokens rig, MoMask
Idle/Walk/Run/Jump/Attack clips, Blender retarget). Each NPC and monster has a
body shape (`CharacterRecord.Body`, answered by the world-building LLM and god
mode): humanoid NPCs, humanoid monsters and the player use the character
toolchain (standing-figure prompt, rig, animations); non-humanoid NPCs and
monsters (beasts, serpents, swarms, slimes...) are a `Creature` appearance with
their own prompt, fitted like an object and static; objects stay objects. Animation is part of region
preparation, exactly like the 3D models: a character's job graph is picture →
3D model → animation, a region is shown only when all its models and animations
are ready (loading screen), and the areas behind its exits are prepared the same
way in the background. A character whose static mesh is already stored only gets
the animation step. A body the humanoid rig cannot map (a serpent, a slime) is
tried with two animation seeds and then shown static rather than blocking the
region. The animated GLB is stored next to the static one in the save slot's
`assets/scene/` folder, so it is generated only once. `CharacterMotion` plays the
clips: Idle by default, Walk (WASD) / Run (Shift) while the player moves, Jump
(Space). Generated clips are not cycles (a walk starts standing and drifts at the
end), so each clip is sampled once on spawn (`CharacterClipAnalysis`): Walk and
Run loop only their steady stretch with a cross-faded seam, and Jump plays its
main burst with the apex lined up with the jump arc. Without a real
animation pipeline (placeholder or missing deployment) characters are static.

Mouse look hides and confines the cursor and recentres it itself instead of
locking it: remote desktops such as DCV send absolute pointer positions, so a
locked cursor stops turning once the viewer's pointer reaches its screen edge.
Such a pointer is detected (it jumps back after a recentre) and holding it at
the left or right edge keeps turning (`MouseLookPointer`).

Esc or Tab frees the cursor; Esc or Tab again, or a left click into the 3D world,
takes the mouse back, and that click selects nothing (`MouseLookMode`). Holding
Alt frees it for as long as it is held, and a click then selects what is under
the cursor. Esc in a text field only leaves the field; with a panel open it
closes the panel and returns to mouse look.

The minimap at the lower left of the view shows the surroundings with north up:
the yellow arrow is the player and where the character looks, blue dots are
people, red dots creatures. **M** opens the large map, and M or Esc closes it. It
shows the player's square and its eight neighbours with names; a square the
player has never entered stays blank, also when it is already built in the
background (`RegionRecord.Unvisited`). `PlaceMapPainter` paints each square once
from its computed ground, on a worker thread. Pictures without any model or game:
`-executeMethod EchoCradle.Editor.MapPreview.Run` (options in `MapPreview.cs`).

The bag (F2) has 10 x 6 squares and a weight limit of 30 kg (`ItemBag`; sizes and
weights in `ItemMeasures`). Drag an item to move it, onto a person near by to give
it, or out into the world to put it down; R turns it while dragging, Shift takes one
of a pile, a right click uses it. Above 30 kg the player cannot run, above 33 kg not
walk or jump. The pictures are photos the game takes of the items' own 3D models
(`ItemPictures`). `EchoCradle.Editor.BagPreview.Run` draws the bag over a saved world
without AI models.

## Local prerequisites

- Activate a Unity Editor license in Unity Hub.
- Use the existing Python environment with the orchestrator's voice dependencies.
- Text, TTS, STT, llama.cpp and Silero must already be cached. Startup never
  downloads models. See `../docs/SERVICE_USAGE.md` for provisioning assumptions.
- Close other owned orchestrator experiments first: the model store permits
  only one service owner. Use headphones; acoustic echo cancellation is absent.
- Allow desktop microphone access in Windows and select a mono 16 kHz-capable
  input device. Unity requests 16 kHz; unsupported devices fail rather than
  uploading incorrectly labelled audio.

## Configuration

`Assets/Data/Interview.json` contains the interview's string-field JSON schema,
prompts, generation bounds and voice settings.

### Source-defined tools with the official MCP SDK

`InterviewState.RecordPreference` is the typed tool implementation. Its source
contains the standard `[McpServerTool]` and `[Description]` metadata; argument
names/types come from the method signature. Tool JSON no longer lives in the
interview configuration. Allowed preference fields and value bounds are derived
from the document schema when constructing a session.

`tools/ToolDefinitions` compiles the shared domain source with the pinned official
`ModelContextProtocol.Core` **2.2.0** SDK. `McpServerTool.Create` generates the
declarations, and the utility emits direct typed bindings for Unity. From the
repository root, regenerate after changing the domain source:

`dotnet run --project tools/ToolDefinitions/ToolDefinitions.csproj`

For CI, verify the committed artifact without writing:

`dotnet run --project tools/ToolDefinitions/ToolDefinitions.csproj -- --check`

Requires local .NET 10; NuGet dependencies are pinned in `packages.lock.json`.
Use `dotnet restore tools/ToolDefinitions/ToolDefinitions.csproj --locked-mode`
in CI. Unity Play and player builds reject stale source fingerprints. Commit
the generated `.g.cs` with its source change; never hand-maintain its declaration.
The current generator deliberately supports required string arguments and
synchronous `JObject` results only; unsupported signatures fail generation.

The official SDK runs **only during generation**, not in the Unity player.
Invocation uses direct calls, so no runtime reflection or linker preservation is
needed. The SDK's Unity/IL2CPP runtime compatibility has not been certified here.
Existing active-turn validation, session revocation, thread safety and value
validation remain authoritative; a generated schema is not a security boundary.

This is official-SDK tool-definition integration, **not an MCP network endpoint**.
The game continues using the orchestrator's authenticated REST/WebSocket protocol;
it adapts MCP tool metadata to the existing function-declaration format without
adding a second server or replacing the model/audio transport.

Set `service.pythonExecutable` to an absolute existing Python executable.
`service.packageRoot` must contain `orchestrator/service.py`. The default is an
absolute path to the main checkout's package so both Editor and development builds
use the same code. Relative paths resolve against the Unity project folder in
Editor, or the executable directory in builds. The Python environment is shared
with the main checkout. Adjust paths when moving the checkout.

Silero uses the already installed **Sherpa-ONNX 1.13.8** Windows x64 C API DLL
and its ONNX Runtime dependency, loaded from `vad.nativeDirectory`. The model
path expands environment variables. No second copy of the runtime or model is
stored in this project. This is a development installation, not a standalone
redistributable: adjust these paths on another machine and obtain appropriate
model/runtime licences before shipping.

The game uses a standalone service that is already running (see `orchestrator/README.md`)
and starts its own only when there is none. It finds the service by its token file;
`--orchestrator 127.0.0.1:PORT` looks at one port first; the game still starts its own when none runs. With `--orchestrator-config`, `--orchestrator-python`
or `--orchestrator-root` the game always starts its own. Never place a
token in config, arguments or source. Attached clients never shut down the
service; owned clients request graceful shutdown and contain descendants in a
Windows kill-on-close Job Object.

## Voice and interruption

Unity continuously captures audio into fixed buffers. One bounded background
worker runs Silero with the experiment's VAD-only running gain controls; recorded
PCM remains unchanged. Before the first turn, stay quiet during the 0.6-second
noise-floor calibration. The worker measures median block RMS and prevents gain
boosting below four times that floor, matching the experiment. Calibration audio
is discarded before onset/pre-roll; it is not transcribed. This is not word
detection and does not guarantee rejection of louder breaths. Confirmed speech stops current playback and cancels text
and synthesis delivery. Late native TTS work may finish, but its result is not
played. Cancelled dialogue sessions are deleted and recreated before the next
turn. Client-side `config_set` validates every value; obsolete sessions and
cancelled turns cannot write preferences.

Streamed sentence chunks are handed off immediately; synthesis and playback are
serialized separately from socket consumption. History keeps delivered speech,
using a proportional word estimate for interrupted clips plus private interruption
context. This is **not exact word alignment**, physical-hearing measurement,
server reconciliation, or echo cancellation. Remote desktop audio buffering can
reduce interruption accuracy. Tune VAD durations/gain in config after live tests.

## Validation

### Deterministic PCM replay regression harness

`SpeechCaptureProcessor` is the production microphone worker's endpointing code,
not a parallel simulation. It accepts fixed 16 kHz mono float blocks and an
injectable VAD function; production binds `SileroDetector.Process`. Replay tests
use scripted VAD decisions and known synthetic sample values, including clipped
PCM16 values, wrapped pre-roll and reused input buffers. The same `CaptureHandoff`
publishes ordered onset/PCM events. Queue each block's sample watermark before
processing; only successful processing advances it, after event/state publication.
One worker owns processing and buffers; readers observe state only, checking the
processing watermark before speech state. Polling and event-callback disposal
remain in `MicrophoneCapture` unchanged.

`SpeechCaptureProcessorTests` covers consecutive utterances, onset confirmation
reset, resumed speech resetting silence, maximum-length truncation, input bounds,
and a worker held inside VAD by an explicit gate (no timing-based onset guess).
Two `OrchestrationTransportTests` replay confirmed onset during scripted text and
a stalled TTS artifact read, then cancel the real client's token. They validate
transport cancellation/absence of returned synthesis audio, **not** controller
playback, late native synthesis completion, or physical audible interruption.

These deterministic tests do not load models, record microphone input or validate
recognizer accuracy. Fake service transcripts are protocol controls, not STT
evidence. No saved-WAV real Silero/recognition replay is added in this change:
that remains an opt-in integration task with human-labelled 16 kHz mono WAV
controls and already-cached models/service (no provisioning/downloads). Full
Late TTS/playback suppression, cancellation during callbacks and real
recognition still need integration acceptance. The new tests have not been run as part of this change; the main
assistant must compile and run them in Unity.

### Orchestrator contract (2026-10-10)

`OrchestratorClient.TextAsync` submits `kind: text` and returns `OrchestratorJob`,
not an ordinary string on cancellation. Session creation sends **tools only**;
there is no `dialogue` job kind or `delivery_mode`. `SubmitAsync`, `GetJobAsync`
and `CancelAsync` validate the same canonical version/instance/job snapshot.
Inspect `State`, `Error`, `Revision`, `HostPending` and `SelectedModel`. A terminal
cancelled job can still have native work pending. `Text` is authoritative server
text; `PartialText` is received streaming text, which may not have been spoken.
The interview flushes speech and commits a ready save only on successful turns.

Tool attempts come from the server's final `calls`, including rejected attempts.
`ModelCallId` is model-owned and nullable when interrupted; `DispatchId` is the
nullable dispatch UUID. Socket `tool.call.call_id` is **only** that dispatch UUID.
`Outcome` and `ResultDelivered` are server facts. `LocallyExecuted` and
`LocallyExecutedDispatchIds` record local invocation evidence separately, never
delivery. Cancellation does not undo side effects; already-running synchronous
handlers cannot be forcibly stopped. Late execution after return is not included
in the returned evidence snapshot. Keep handlers short, thread-safe and revocable
(the interview's active-generation guard remains authoritative).

Callbacks and tool handlers run on workers, never on the Unity main thread.
Local tool authority accepts a deliberately narrow schema subset: closed object
roots with required primitive properties, enum, string lengths and numeric bounds.
Unsupported schema keywords fail session creation; socket arguments are validated
before invocation. JSON remains strict, depth/UTF-8/size bounded; IDs, booleans,
states and error metadata are validated. Exceptions retain `Code`, `HttpStatus`,
`Retryable`, `JobId`, `Phase` and optional last `Snapshot`, not remote prose or
inner transport exceptions.

Text's total deadline includes waiting for another turn, admission and reads.
TTS/STT have a 120-second total operation budget including artifact I/O/cleanup;
each request/read is also bounded to five seconds. Cancellation interrupts Mono
streams even when their `ReadAsync` ignores the token. Confirmed cancellation is
returned as a typed terminal snapshot when reconciliation fits the remaining
budget; otherwise cancellation/deadline/transport failure is explicit, never
invented as server completion. Best-effort ambiguous admission recovery uses
the original idempotency key in a detached bounded cleanup task; it does not
extend the caller's operation deadline. Session deletion is an additional safety
net. Advanced `SubmitAsync` only admits: callers own subsequent polling/cancel.

Verified TTS audio survives failed artifact deletion. STT uploads are deleted on
definite admission rejection only (validated 4xx or `503 NOT_READY`), never on an
ambiguous transport/5xx failure. Admitted inputs belong to the service. Cleanup
uses the remaining operation token, so cancellation can leave artifacts for the
service's retention expiry rather than extending the budget.

Offline EditMode boundary tests use a real loopback TCP HTTP/WebSocket fixture,
not private-method transport mocks or model inference. They cover a successful
text/tool/TTS/STT slice, rejected attempts, interrupted tool IDs/delivery,
canonical submit/get/cancel, structured errors, argument rejection, identity
changes, deadline and stalled artifact reads, integrity, and cleanup ownership.
The existing domain tests cover preference validation and atomic ready saves.
Live model reliability, microphone interruption, audible playback, IL2CPP and a
fresh player build still require integration acceptance; the explicit real-model
test is intentionally excluded from offline runs.

Final Unity 6000.6.3f1 batch EditMode verification on 2026-10-10:
**53 passed, 0 failed, 1 explicit real-model test skipped**. Report:
`Logs/orchestration-final-tests.xml` (generated/ignored). The actual Unity editor
compiled the runtime and interview consumers; no external compiler fallback or
model download was needed. `git diff --check` passed.

Verified on 2026-10-07 with Unity 6000.6.3f1:
**40 EditMode tests passed**, **1 PlayMode scene test passed**, and the explicit
**real-model service smoke passed** (native tools, session reset, TTS → STT,
owned shutdown). The **Windows x64 development build succeeded** at
`Builds/Windows/EchoCradle.exe` (generated/ignored, about 153 MB).
No owned orchestrator or llama-server process remained after the real smoke.
Live microphone, playback and interview completion were subsequently confirmed
by the user on 2026-10-10 via the tablet DCV connection. The laptop connection
returned silent input across three Python capture backends and the original
interview too; the tablet delivered measurable audio. Tool-calling reliability
remains model-dependent: the user needed to explicitly encourage tool use.

Player logs include the service's start, detected speech onset, captured utterance
duration and STT result length, but not transcripts or microphone recordings.

Use **Window → General → Test Runner**:

- EditMode: bounded JSON transport, artifacts, cancellation, domain validation,
  stale-session revocation, atomic saves, chunks and cached native Silero silence.
- PlayMode: start-scene camera, settings and idle audio wiring.
- Explicit EditMode `RealOrchestratorTests`: starts cached real voice models,
  exercises native tool calling, session reset, TTS artifact verification and STT.
  This test does not use microphone/speakers or prove live interruption quality.

Desktop acceptance: start a new game, interrupt mid-sentence, correct a name,
provide a world style and companion name; confirm a ready save and orderly exit.
Also test cancel, missing microphone, ending Play Mode during model startup,
and retry after an error. Model/STT quality still affects conversation success.

Build Windows x64 (`EchoCradle.Editor.ProjectSetup.BuildWindows`). Python and
cached runtime paths must remain available to the development build.