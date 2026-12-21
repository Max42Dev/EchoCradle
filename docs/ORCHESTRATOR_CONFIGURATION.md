# Orchestrator startup configuration

Implemented contract, **2026-10-25**. Service, owned Python clients, Unity and
`ModelOrchestrator` share one strict startup policy. Selections remain fixed until
restart; there are no profiles or per-model startup selectors.

**Eligibility:** selection uses *operational* eligibility; the complete-stack audit
is reported separately as `distribution_eligible`, which no default pipeline has
([details](PIPELINE_ELIGIBILITY.md#operational-vs-distribution-eligibility)).
`{}`, blank input and a missing default file parse as defaults and **resolve** when
the hardware fits; audit findings become resolution warnings. Text model/runtime
artifact identities are pinned and enforced by the downloader. Running inference
still requires successful provisioning and runtime admission.

## Location and persistence

Precedence, highest first:

1. Explicit Python `config_path` / service `--config-path`. Unity passes
   `--orchestrator-config` or `service.configPath` to its owned service.
2. Inherited `ECHOCRADLE_CONFIG`.
3. `%LOCALAPPDATA%\EchoCradle\orchestrator.json` on Windows.

`ECHOCRADLE_HOME` replaces the application root, including `models/`. Other
platforms use `XDG_DATA_HOME/EchoCradle` or `~/.local/share/EchoCradle`.
Prefer absolute paths; Unity resolves explicit relative settings against its
project directory. An explicit/environment-selected missing file fails; only a
missing default file means defaults. Blank/whitespace files and `{}` mean defaults.
Unknown/duplicate fields, malformed JSON, unsupported versions, non-finite/negative
costs and invalid choices fail rather than silently migrate or revert.

Successful resolution atomically writes a sibling `<config-stem>.resolved.json`
(normally `orchestrator.resolved.json`): hardware, catalog revision, selections,
accounting, exclusions and reasons. User input is not overwritten. This report is
diagnostics, not startup input or permanent cache protection. Restart after saving;
auto choices resolve again next startup.

## Schema

Default resource/provisioning/storage values. **This example still fails today's
text/speech eligibility gate.**

```json
{
  "schema_version": 1,
  "resources": {
    "game_vram_reserve_gib": 5.0,
    "vram_safety_margin_fraction": 0.10,
    "game_ram_reserve_gib": 4.0,
    "device": "auto",
    "residency": "resident",
    "vram_caps": {},
    "text_slots": 5
  },
  "pipelines": {},
  "provisioning": {
    "startup_prefetch": true,
    "priority": ["agentic", "tts", "stt", "image", "object_3d", "image_to_3d", "animation"]
  },
  "storage": {"min_free_gib": 2.0, "evict_unselected": true}
}
```

- A missing pipeline entry means automatic selection. An entry must name an exact,
  eligible pipeline ID; there is no disabled option. Every supported capability is
  resolved automatically unless pinned. Unsupported capabilities are skipped when
  absent; an explicit `auto` or pin for an unsupported role fails
  `UNSUPPORTED_CAPABILITY`.
- Exact **pipeline IDs**, not model IDs, are pins. Wrong-role, unknown or
  operationally ineligible pins fail; never silently substitute or disable a
  capability. A portfolio that fits no budget resolves as an explicit
  smallest-overrun fallback with a warning; runtime admission still decides.
- Eligibility covers the complete runtime/model/auxiliary/native dependency stack:
  EU/commercial suitability and anonymous automatic downloads without accounts,
  tokens, approval or manual license acceptance. Unknown evidence fails closed;
  no config switch bypasses it.
- `device`: `auto`, `cpu`, or an identified GPU such as `cuda:0`. Devices are not
  pooled; Windows shared GPU memory is not extra dedicated VRAM.
- `residency` accepts only `resident` (default) or `staged`. Resident accounting sums
  all selected models, including automatically selected ones, with only explicitly
  verified shared allocations deduplicated. Over-budget selections remain visible
  with warnings and negative remaining memory; runtime admission may reject them.
  Staged accounting reports independent per-capability on-demand VRAM/RAM peaks,
  not fixed coexistence groups or a promise that simultaneous requests will fit.
  Its scheduled peak is the largest independent load in each memory dimension.
  Quality is balanced across roles with deterministic resource/ID tie-breaks;
  free disk does not downgrade selection.
- `vram_caps` (optional, GiB per capability, e.g. `{"agentic": 12.0}`) limits how much
  VRAM a placement-aware model (the MoE text model) may take. Without a cap it takes
  all VRAM the budget leaves it; with one, the rest of its weights go to system RAM
  (slower, needs that RAM free) and the freed VRAM stays for other models or the game.
  Unknown capabilities and negative or non-numeric values are rejected. Measured on a
  22.5 GiB L4 (exp. 0121): `agentic` 12.0 loads Qwen4 at ~11.7 GiB (29 of 40 layers'
  experts in RAM) and DreamShaper loads beside it (14.0 GiB total), no eviction.
- `text_slots` (default 5, 2..32) is the number of llama-server slots the text model
  starts with: slot 0 runs one-shot calls, each other slot keeps one conversation
  (`conversation_id`) cached, the least recently used giving its slot to a new one.
  The slots share one KV pool, so unused slots cost no KV memory; a hybrid model's
  per-slot state is costed by its catalog placement (`slot_state_vram_gib`, Qwen4
  ~0.07 GiB per slot above two). It takes effect when the orchestrator starts.
- Both modes reuse resident models. Before loading or inference, admission rechecks
  live memory and reserves active request workspaces. Under memory pressure it
  unloads inactive models oldest-loaded-first, rechecking after each unload, and
  retries. A load raising `MemoryError` is cleaned up and retried after inactive
  eviction; unrelated failures are not retried. Active models are never unloaded.
  Host serialization and the shared GPU lane are concurrency constraints, separate
  from residency accounting. The visual worker's text-server release remains a
  backend-specific constraint, not a staged capability grouping.
- Reserves: **5 GiB game VRAM**, separately **10% of selected GPU total dedicated
  capacity** safety, **4 GiB available RAM** headroom and **2 GiB post-install disk
  floor**. Without reliable game attribution, the full game VRAM reserve is
  conservatively subtracted from sampled free memory. These are estimates, not
  allocations; runtime admission rechecks pressure. Current costs are provisional.

For a **control-plane-only diagnostic**, disable `agentic`, `tts`, `stt` and omit
or disable visuals. This can resolve without inference; it is not a working game
or interview configuration.

## Background startup and readiness

Complete resolution precedes provisioning. Default prefetch order is agentic →
TTS → STT → image → image-to-3D → animation. Dependencies precede parents and
shared assets are deduplicated. One installer runs at a time. Demand promotes
queued dependencies, not an already-running download. `startup_prefetch: false`
uses the same queue on demand.

| Signal | Meaning |
|---|---|
| `/v1/health/live` | Control plane responds, including starting/failed states |
| `/v1/health/ready` | Configuration resolved/coordinator started; **not installed or warm** |
| `/v1/capabilities` | Config/resolved/provisioning snapshots and separate `loaded`/`warm` flags |
| Capability `ready` | Dependencies installed/verified by adapters; not loaded weights or proof of inference |

Provisioning reports `queued`, `downloading`, `installing`, `ready`, `failed`, byte
progress, blocking asset and typed errors. Snapshot reads do not trigger downloads.
Both clients connect at liveness, not installation/configuration completion. Check
readiness/errors explicitly. Actual requests can wait on workers for dependencies,
subject to deadlines and resource admission.

**No AI capability is required before entering the game.** Downloads, installation
and warmup must not block the game loop. Use pending/error UI or scripted fallbacks.
Today's inference-dependent prototype can still fail; this is not a claim of a
completed fallback game experience.

## Standalone GUI

Run `python -m orchestrator.configuration_gui` or installed `echocradle-config`;
both accept `--config <existing-file>` and otherwise use the path precedence above.
Python needs Tcl/Tk. No Unity, running service, inference or downloads are needed.

The GUI delegates to `ConfigurationFacade` for load/probe, Automatic/eligible
pipeline pins, exclusion reasons, VRAM reserve/residency and resource previews.
Automatic means no pin is configured; choosing a real eligible pipeline ID pins it.
Auto configure replaces manual pins with the currently resolved concrete choices
and retains other settings. Save requires a current feasible preview and checks file revisions;
reload/repreview after external edits. Changes apply next startup. Today's defaults
produce exclusions/infeasibility, not usable automatic inference. Other settings
can be edited in JSON; the facade also supports validated exact-pin export.

**Delete unused models** is operational with the facade's lazy default managed
cleanup backend; no injected backend or running service is required. It is enabled
only after a current valid draft resolves successfully. It protects the unsaved
draft's selections and dependencies, previews owned assets/paths, actual reclaimable
bytes and skipped/protected entries, then requires explicit confirmation.
Today's defaults cannot resolve, so cleanup is unavailable until the eligibility
gate is cleared; an empty portfolio is not a selectable configuration.

Constructing the facade, loading/describing/probing, configuration preview, Auto
configure and saving do not instantiate `ModelStore` or open `ManagedStorage`.
The default backend opens short-lived managed storage handles only for explicit
cleanup preview/execution. Invalid or unresolved selections disable the button;
ordinary configuration operations never delete assets or provision models.

## Safe storage and cleanup

Installation reserves download, extraction, retained archive and temporary bytes
plus the disk floor. Automatic eviction considers only unselected, unleased,
**orchestrator-owned** assets in LRU order. Live selections, transitive dependencies,
jobs and loaded hosts hold leases through actual completion. Explicit cleanup
requires preview, confirmation and revalidation; changed drafts/stores/leases can
invalidate the proposal. Old resolved reports do not pin assets forever.

**Existing caches are never automatically adopted.** Readable cached models or
runtimes are not permission to delete them; managed publication establishes
ownership. Experiment directories, generated game assets, external models and user
files are not cleanup candidates. Unsafe links/junctions/hard links are refused.
Insufficient safe space reports `INSUFFICIENT_DISK_SPACE` with required/free/
reclaimable bytes, without deleting selected assets or choosing smaller models.

## Limits

Visual `image`, `object_3d` (objects: Dust), `image_to_3d` (living subjects) and
`animation` resolve to cached visual workers (weights on disk), with CPU
`placeholder-*` pipelines as fallbacks. A pipeline's `workload_limits.parallel_jobs`
(default 1; Dust 5) is how many jobs of its role run at once on the one loaded
instance; its peak VRAM covers all of them. The Dust deployment keys are
`llama_server`, `dust_model` + `dust_model_sha256`, `dust_mmproj` +
`dust_mmproj_sha256`, `dust_model_revision`, `sand3d_lib` and `sand3d_revision`
(GGUF hashes are checked once per file version when the worker loads). Worker deployment metadata comes from
`ECHOCRADLE_VISUAL_CONFIG` or the application's `visual.json`; a missing file
only warns.

### Visual worker setup

The visual workers (pictures, TripoSR, TripoSG, rigging, motion) run in one Python
3.11 interpreter that the orchestrator builds from downloads only; nothing is
compiled. From `orchestrator/`:

```powershell
..\.venv\Scripts\python.exe -m orchestrator.worker_setup
```

It needs `uv`, `git`, Blender and the model weights under
`%LOCALAPPDATA%\EchoCradle\models`, and then:

- syncs `%LOCALAPPDATA%\EchoCradle\visual-workers\env` exactly to
  `visual_workers/environment/requirements.lock` (PyPI plus the PyTorch CUDA 12.8
  index; `--lock` re-resolves it from `requirements.in`);
- fetches the pinned TripoSR, SkinTokens, MoMask and TripoSG checkouts into
  `visual-workers\src` and commits each one's patch from
  `visual_workers/environment/patches` on top (fixed identity and date, so the
  result is the pinned `<key>_revision`), links SkinTokens to its weights, and
  installs sand3d (Dust's Blender library) into `visual-workers\sand3d-lib`;
- renders `visual_workers/environment/deployment.json` (paths as `{workers}`,
  `{models}`, `{blender}` placeholders; every revision and hash pinned) to
  `%LOCALAPPDATA%\EchoCradle\visual.json`.

Rerunning keeps finished steps, so after deleting the folder one command restores
it. The orchestrator itself never installs it: missing parts only make the
affected pipelines unavailable. The research code expects CUDA extensions that
only have Linux builds or must be compiled; the patches make each one optional
with a fallback that ships with the interpreter: SkinTokens uses PyTorch's
built-in attention when FlashAttention is absent, TripoSG and TripoSR extract
surfaces with scikit-image when DISO or torchmcubes is absent. The rigging
worker calls the SkinTokens library directly (not its gradio demo). TRELLIS needs compiled extensions
(nvdiffrast, a Gaussian rasteriser) with no Windows release, so it is not set up
and reports unavailable; living subjects use TripoSG. Protocol helpers/research workers do not provide automatic complete
visual provisioning or a functioning character-generation player. Deployment metadata overrides require
matching complete-stack audits, not just changed URLs. See
[usage](SERVICE_USAGE.md), [visual status](VISUAL_GENERATION_API.md) and
[audit blockers](PIPELINE_ELIGIBILITY.md).