# Unity character creation flow

**Current availability (2026-10-25): controller/review implementation, not working
default inference.** All current default stacks are ineligible under
[the audit](PIPELINE_ELIGIBILITY.md); `{}` fails resolution. Visual roles are
unsupported/unavailable through unified startup. Cached experiment workers cannot
be selected there; no complete automatic visual installer exists. The full
character smoke path cannot currently complete through public startup.

Final integration pins packaged text URLs and enforces supplied model/runtime
SHA-256s and exact published download sizes; it does not clear complete-stack
eligibility or enable visuals. The standalone configuration GUI's lazy managed
cleanup works on a valid resolvable draft with preview/confirmation; non-cleanup
configuration operations do not open managed storage. Neither feature requires
Unity, nor makes this character flow currently runnable.

The existing interview scene/settings asset is the entry point. No scene edits are
required: `InterviewController` adds `PlayerCharacterPreview` when absent. Use the
Built-in Render Pipeline required by that preview component.

## Player controls

1. **New game** starts the existing configuration conversation (username, world,
   companion name). Voice mode retains microphone/VAD, speech recognition,
   synthesized speech and barge-in. **Send text** also submits an answer while
   listening.
2. Configuration is saved as a **draft**, not ready. A **new service session** and
   new `InterviewState` ask for the player character's appearance, using
   `Assets/Data/PlayerDescription.json`. No configuration history is reused.
3. Generate an image using the recorded description and a fresh cryptographic
   uint seed. **Approve image** starts static 3D generation. **Reject / describe
   again** starts another empty appearance conversation: no silent image retry.
4. The static model is imported and displayed. At least one rendered frame must
   pass before **Continue: generate animations** can start animation generation.
5. Each returned clip is played in order. **Reviewed: Next / Finish** acknowledges
   the current clip; the last acknowledgement completes the save. An empty or
   invalid clip list fails instead of marking ready.
6. The final preview stays visible. Completion does **not** quit the application.
   Cancel/error leaves an incomplete save. Normal application shutdown still closes
   the owned service; attaching to a service never takes shutdown ownership.

The IMGUI draws `PreviewTexture` explicitly and does not paint a full-screen black
overlay over the model.

## Startup options

- `--text-only`, or `textOnly: true` in `Interview.json`: text interaction,
  with no microphone, VAD construction, STT or TTS calls. Text is submitted through
  the same controller/conversation/tool path as voice transcripts.
- `--orchestrator-config <file>` overrides JSON `service.configPath` for owned
  startup. If absent, service uses `ECHOCRADLE_CONFIG`, then application-home
  `orchestrator.json` (`%LOCALAPPDATA%\EchoCradle`, or `ECHOCRADLE_HOME`). Explicit
  paths must exist. See [configuration](ORCHESTRATOR_CONFIGURATION.md).
  Text-only interaction does **not** disable speech selection/prefetch; disable
  unwanted roles explicitly. No cached-worker override or experiment discovery remains.
- `--orchestrator-python <exe>` and `--orchestrator-root <directory>` override
  developer startup defaults. The root contains the Python `orchestrator` package.
- Relative option/settings paths resolve against the Unity project directory
  (`Application.dataPath/..`). For a standalone build, supply explicit paths when
  it is not beside the repository. No machine-specific drive/user path is embedded.
- `ECHOCRADLE_SERVICE_URL` / `ECHOCRADLE_SERVICE_TOKEN` attachment remains supported.
  Do not pass an explicit startup config while attaching; the external service
  owns policy. Attachment cannot enable unavailable visual roles.

Clients connect at liveness, not installation/warmup. `/v1/health/ready` means
configuration resolved; inspect per-capability provisioning and loaded/warm flags.
No AI download, installation or warmup may gate game entry or block the main
thread. Use pending/error UI or scripted fallbacks; this inference-dependent
prototype is not proof of a completed fallback game experience. Restart to apply
config changes.

`InterviewSettings.asset` serializes both the initial configuration and the new
appearance TextAsset, so the default scene does not depend on runtime asset lookup.

## Save contract

`persistentDataPath/Saves/<id>/` contains `config.json`, `session.json`, and
`appearance/appearance.json` plus hash-named PNG/GLB files. Provenance includes each
request's random uint seed, exact image/negative prompt, description-session index,
input/output SHA-256, artifact ID, file name, image approval/rejection and ordered
clip/review count. Rejected images remain available for traceability. Binary files
are flushed before the appearance manifest is replaced. Before publishing ready,
the save verifies every referenced output hash; `session.status=ready` is the last
atomic commit marker. Runtime save/state classes contain no Unity objects.

## Real smoke procedure (currently blocked)

Once eligible deployments exist, build/run the existing interview scene with
graphics enabled. Do **not** use `-nographics` (the
test intentionally renders models and captures screenshots), `-quit`, or an editor
test runner as a replacement for running the scene.

The driver uses `--text-only --character-smoke`, plus Python/root overrides for
builds outside the repository. This is **not a successful runnable inference
smoke today**: eligible automatic visual deployments are missing. A cached
experiment path cannot enable it. A future audited deployment must be selected
through `--orchestrator-config`, not worker paths.

Optional arguments:

- `--character-smoke-transcript <file>`: JSON matching
  `Unity/Assets/Data/CharacterSmokeTranscript.json`. Defaults are embedded in code
  for a build with no external transcript. `configuration` and `descriptions` are
  arrays of literal player responses; the last response repeats on clarification.
  Every response goes through **production `SubmitText`**; tools/results are never
  injected or faked. Set `rejectImages: 1` to exercise the NEW description session
  and additional fresh image request. The same explicit description may be reused
  by that rejection test, but its session and seed are new.
- `--character-smoke-output <directory>`: numbered stage/review PNG screenshots,
  copied transcript and `result.json`; otherwise use
  `persistentDataPath/CharacterSmoke/<timestamp>/`.
- Transcript `reviewSeconds` defaults to 2; `timeoutSeconds` defaults to 5400.

The driver uses `BeginNewGame`, `SubmitText`, `ApproveImage`/`RejectImage`,
`ContinueToAnimation`, and `NextAnimation`. It waits for rendered-review eligibility
and shows every clip before advancing. Monitor `CHARACTER_SMOKE_STAGE`,
`CHARACTER_READY`, and `CHARACTER_SMOKE_PASSED`/`CHARACTER_SMOKE_FAILED` in the player
log. Success requires `result.json.success=true`, final ready session, and every
clip's screenshot/review. The application remains open; close it explicitly after review.
These are real model calls, not a deterministic fixed-seed runtime test.

## Tests and current validation

Run EditMode filter `CharacterCreationFlowTests` using Unity Test Runner, or a
command-line test runner with `-runTests -testPlatform EditMode
-testFilter CharacterCreationFlowTests -testResults <file>` against `Unity/`.

New tests cover review gates, rejection/new description sessions, unique seeds,
input/output provenance, independent bounded description schemas, portable options,
draft persistence, final-clip gating, hash integrity and atomic cleanup.

An isolated C# 9 compile of all Interview and orchestration sources and the new test
file succeeded using the installed Unity assemblies. Since glTF dependencies had
not been imported by Unity yet, that diagnostic compile used an explicitly stubbed
preview **API surface only**; it does not validate preview rendering/import.
The real NUnit pure-state gate/rejection tests and an independent pure C#
schema/options/persistence harness passed. These historical diagnostic results do
not establish current Unity rendered-flow or full GPU/player smoke success.