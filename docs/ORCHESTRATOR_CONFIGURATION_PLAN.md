# ModelOrchestrator startup configuration plan

Status: proposed — 2026-10-25. Implementation plan only; no runtime changes.

## Goal

Choose one backend/model pipeline for every enabled capability when the
orchestrator starts. Load user choices from a local JSON file; automatically
resolve unspecified choices against hardware and product constraints. Keep the
resolved choices stable for that process. Provision missing assets automatically,
with prioritized background startup downloads and demand-driven promotion.

Provide a **very small, independent configuration GUI**, runnable without Unity
or a running game. It loads, automatically configures, manually edits, and saves
the same configuration through ModelOrchestrator functionality. The orchestrator
is the sole source of hardware information, available choices, resource estimates,
validation, automatic selection, and configuration persistence; the GUI only
presents these operations.

The requested default game VRAM reserve is **5 GiB**, configurable. Use GiB
consistently in new configuration and diagnostics; verify the units of existing
`*_gb` measurements before integrating them.

## Current implementation and reuse

- `orchestrator/orchestrator/catalog.py`: model descriptors already include peak
  `vram_gb`, RAM, quality, download size, modality, and a `shippable` flag.
  Modalities currently cover text, TTS, and STT.
- `planner.py`: selects a fitting model independently for each request, using
  catalog preferences before quality ranking. It does not select or admit a
  combined portfolio.
- `probe.py`: currently reserves 3 GB with additional 12% headroom; sums free
  VRAM across devices and uses total system RAM. These are insufficient for
  placement-aware combined planning.
- `orchestrator.py`: in-process calls lazily select/provision/load models;
  `start()` warms text. Startup and service readiness semantics differ.
- `service.py`: constructor/CLI configuration supports profiles and selected
  text/speech IDs, not one unified policy file. Startup runs off the event loop,
  holds the store writer lock, and provisions profile components sequentially.
- `store.py`: automatic model downloads and staged publication exist, but there
  is no automatic disk-space preflight or eviction.
- `visual.py`: uses a separate experimental, cached-only deployment configuration
  with fixed workers. Text is unloaded during visual work and reloaded lazily.
  This is useful scheduling behavior, not a generic backend-selection system.
- `runtimes.py`: pinned native deployment metadata can be reused rather than
  introducing a second runtime installer.

## 1. One startup configuration contract

Introduce a strictly validated `OrchestratorConfig`, shared by service and
in-process construction. The constructor primarily takes a config path; support
an already-validated object for tests/embedding, not another parallel set of
model-selection keyword arguments.

Recommended file location: `%LOCALAPPDATA%/EchoCradle/orchestrator.json`, respecting
the existing application-home override through `paths.py`. Resolve config path
from explicit argument, then a documented environment override, then this path.

Recommended fields:

| Field | Meaning/default |
|---|---|
| `schema_version` | Current schema; reject unsupported versions, no migration layer |
| `resources.game_vram_reserve_gib` | 5.0 |
| `resources.vram_safety_margin_fraction` | 0.10 of selected GPU total dedicated capacity; configurable |
| `resources.game_ram_reserve_gib` | 4.0 of available system RAM for game/OS headroom; configurable |
| `resources.device` | Auto or one identified GPU; do not pool unrelated GPUs |
| `resources.residency` | `auto` by default: resident-first, staged fallback; explicit `resident` or `staged` allowed |
| `pipelines` | Optional capability -> exact pipeline ID pin; omission means automatic |
| `provisioning.startup_prefetch` | True: enqueue all selected assets asynchronously |
| `provisioning.priority` | Agentic, TTS, STT, image, image-to-3D, animation, remaining capabilities |
| `storage.min_free_gib` | 2.0 free-space floor after installation; configurable |
| `storage.evict_unselected` | True; only orchestrator-owned cache assets |

Rules:

- Missing file, blank/whitespace file, and `{}` mean automatic defaults. A supplied
  but missing explicit path should instead fail as a likely typo.
- Missing capability entries mean automatic selection. Entries must name a real
  exact pipeline ID; there is no disabled state or sentinel value.
- Resolve every supported capability automatically unless explicitly pinned. Do not
  invent pipelines for unimplemented capabilities; report unsupported/no-eligible
  pipelines clearly.
- Explicit selections are pins, not preferences. Manual portfolios may exceed
  the combined resident budget and use staged unloading/reloading under `auto`
  residency. Reject ineligible pins or a task that cannot fit even with staging;
  never silently substitute another model. Explicit `resident` requires joint fit.
- Reject unknown fields/IDs, wrong capability assignments, negative/non-finite
  costs, incompatible settings, and malformed JSON before downloads start.
- Remove superseded model-selection flags/paths once entrypoints use this contract;
  do not retain compatibility shims. Deployment details belong in catalog/adapter
  metadata, not player-specific experiment paths.
- Do not overwrite user input with generated selections. Atomically save a separate
  `orchestrator.resolved.json` for inspection, containing hardware, catalog revision,
  selections, estimates, and reasons. Re-resolve auto entries on next startup;
  deliberate persistent pinning uses an exported config.

## 2. Select pipelines, not just checkpoints

Extend the catalog to describe capability pipelines: backend adapter, model IDs,
exact revisions/quantization, runtime deployment, auxiliary dependencies, supported
devices, quality rank, and resource profiles. Keep installation assets separate
from pipeline identity so shared dependencies are downloaded/accounted for once.

Initial capability keys: `agentic`, `tts`, `stt`, `image`, `image_to_3d`, `animation`.
Map agentic calls to the selected tool-capable text pipeline. Add other text/audio
roles only when implemented. STT includes recognizer/endpointing dependencies;
animation may be a rigging/retargeting algorithm plus clips rather than a neural
model. Model-free CPU pipelines can legitimately have zero VRAM cost.

Every pipeline has a floating-point **peak VRAM cost in GiB** as requested. Also
record resident VRAM, peak RAM, artifact sizes, stage peaks, and relevant workload
limits (LLM context/KV cache, image size/batch, mesh resolution). Estimate the full
pipeline, not merely checkpoint file size. Unknown cost is not zero.

Hard eligibility gate before selection/provisioning: the exact complete stack must
be EU/commercially suitable and anonymously downloadable without accounts, tokens,
manual license acceptance, or publisher approval. Check auxiliary encoders,
background removal, VAD, native libraries, and motion assets as well as primary
weights. A `shippable` boolean or HTTP 200 for one checkpoint is not sufficient.
Unverified pipelines remain ineligible for product selection; configuration cannot
bypass this requirement. Completing visual eligibility and automatic provisioning
is a real implementation dependency, not already solved by current workers.

## 3. Resolve a resource-feasible portfolio

Selection is a constrained quality optimization, not “smallest model wins.”
VRAM cost determines feasibility; a quality/preference rank determines which
feasible portfolio is best. Prioritize **balanced quality across capabilities**,
using equally weighted normalized per-capability quality ranks initially. Define
normalization and deterministic tie-breaks explicitly, so one large agentic choice
cannot greedily starve all other roles. Latency/workload limits need measured
catalog profiles; there are no additional hard response-time targets yet.

1. Probe supported devices, sampled free VRAM, available RAM, and the actual store
   volume. Filter candidates by complete-stack eligibility, adapter availability,
   device support, and workload requirements.
2. Apply pins first. Construct feasible combinations for remaining enabled roles
   using bounded enumeration/branch-and-bound for the small curated catalog.
3. Enforce VRAM/RAM constraints, deduplicate actual shared resident assets, and
   maximize weighted quality. Break ties deterministically by lower resource cost
   then stable pipeline ID. Disk/cache state must not override hardware/quality
   selection; eviction addresses disk pressure instead.
4. With `auto` residency, search complete resident portfolios first. Only if none
  fits, search staged portfolios and clearly report the swapping fallback. Manual
  pins remain fixed in both searches. Record every selection/rejection reason and
  final accounting; fail before provisioning if neither policy can fit the tasks.

### Residency policy — confirmed

**Automatic selection is resident-first.** Choose a complete portfolio that fits
together alongside the game, even if a staged portfolio could use larger models.
Conservatively require the sum of selected peak costs to fit the AI budget, or use
verified resident plus simultaneous-workspace accounting where available.

**Staged fallback is automatic if no complete resident set fits**, even with the
smallest eligible alternatives. Manual configurations may also select a larger
combined portfolio: unload/reload models as needed without replacing the pins.
Always warn and expose effective residency in diagnostics and the GUI. An explicit
`resident` policy disables this fallback; explicit `staged` requests swapping.

During staging, keep latency-critical speech resident where feasible, but do not
assume it is mandatory. Account for each permitted concurrency group and pipeline
stage; the maximum scheduled peak, not the sum of all installed pipelines, must
fit. Swapping adds load delays and can pause inference. A task that cannot fit on
its own after unloading others still fails; staging cannot manufacture memory.

Startup selection alone cannot enforce safety: runtime admission must use the same
residency/concurrency contract, with leases for loaded assets and exclusive GPU
stages where needed. Recheck memory before loading; queue/unload/retry safely on
pressure, and return a structured resource error rather than silently reselecting.

### Reserve accounting

The initial defaults are 5 GiB game VRAM, a separate GPU safety margin of **10% of
the selected device's total dedicated VRAM**, 4 GiB game/OS RAM headroom, and a
2 GiB post-install disk floor. All are configurable estimates requiring hardware
validation. Replace the old 12% headroom formula rather than stacking both margins.

If probing before the game allocates memory, subtract the game reservation and
safety margin from free GPU memory, clamping the AI budget at zero. If the game is already running, subtract
only the unconsumed part of that reservation when reliable attribution exists;
otherwise use a conservative documented policy. Do not unintentionally subtract
the full game reserve twice. Startup is still an estimate, not a GPU reservation.

Windows shared GPU memory is spillover into system RAM, **not** extra equivalent
dedicated VRAM. Independently attached GPUs are not one additive VRAM pool. CPU
fallbacks must meet available-RAM and latency requirements, not merely report zero
VRAM. Try automatic staging before reporting hardware insufficiency. If even a
staged complete portfolio cannot fit, report the limitation and require an explicit
configuration change; never silently disable a capability.

## 4. Provision asynchronously, in likely-use order

Resolve and validate the complete portfolio first, then start a single prioritized
provisioning queue. Downloading is distinct from loading weights into VRAM.

Default roots: **agentic -> TTS -> STT -> image -> image-to-3D -> animation -> rest**.
Schedule shared/runtime/auxiliary dependencies before their parent pipeline, with
their parent's priority. A requested capability promotes its missing dependencies
ahead of speculative prefetch. Deduplicate concurrent requests for the same asset;
default to one download/install at a time to limit staging space and contention.

This reconciles “download on demand” and “download at startup”: startup performs
background prefetch; demand uses that same queue with higher priority. Setting
startup prefetch false makes it strictly demand-driven. A blocking full-install
startup mode is not the recommended default.

Expose separate service-live, configuration-resolved, and per-capability states:
`queued`, `downloading`, `installing`, `ready`, `failed`. Here `ready` means all
dependencies are installed/verified; report loaded/warm status separately.
**No AI capability is required to be ready before the game starts.** The game
does not wait for model downloads, installation, or warmup. An actual AI request
may wait asynchronously for its dependencies; expose that wait without blocking
the game loop. The game should display pending/error states or scripted fallback
behavior rather than assume immediate AI availability. Surface bytes/progress, retryable errors,
cancellation, and the capability blocking a request. Keep all I/O off Unity and
service event-loop threads. Centralize ownership/cleanup across both entrypoints.

Use pinned manifests and verified hashes where published/provided; never fabricate
hashes. Validate sizes and required files, stage on the destination volume, then
publish atomically. Retain useful partials for resumable downloads only when safe
and bounded; clean abandoned staging on recovery. Pin runtime/environment assets
too: model weights alone do not make a backend usable.

## 5. Evict only safe, unselected cache assets

Maintain a store manifest with asset ownership, actual bytes, last use,
complete/partial status, dependency references, and active download/job/load leases.
The protected set is the transitive closure of current selections plus active
leases and explicitly pinned assets. Old resolved-report files do not protect
assets indefinitely; live processes/configurations do.

Before each installation calculate additional download bytes, retained archive,
extracted bytes, temporary conversion/build space, and the free-space floor on
each relevant volume. Account for existing resumable data and already-cached
dependencies. Reserve capacity under the store lock so installers cannot race.

If short on space, remove stale abandoned staging, then evict unselected,
unleased, orchestrator-owned assets in LRU order until sufficient space exists.
Shared dependencies are removable only with no protected references. Recheck
actual free space after deletions and handle concurrent external disk use and
failed/locked-file deletion. Never delete arbitrary external model directories,
experiment results, user data, generated game assets, or files outside the store.
Do not follow symlinks/junctions out of managed directories.

If the selected portfolio plus installation overhead cannot fit even after every
eligible eviction, stop with `INSUFFICIENT_DISK_SPACE`, required/free/reclaimable
bytes, and affected capability. Do not loop, delete selected models, or silently
downgrade quality. Full startup prefetch necessarily requires disk capacity for
the whole selection. Dropping the old “keep one old model per category” design
rule is intentional: current selections/dependencies, not historical categories,
define protection under this proposal.

## 6. Small independent configuration GUI

### Scope and layout

Ship a lightweight standalone desktop configuration utility, not a Unity scene,
model-management dashboard, or bundled browser/Electron application. Prefer a
minimal native toolkit available with the chosen distribution (for example,
Tkinter if Tcl/Tk is included); confirm packaging availability before choosing.
It must open before any model is installed and must not start inference hosts.

- **System summary:** selected GPU/device, total dedicated VRAM, sampled free
  VRAM, game reserve (default 5 GiB), safety margin, and resulting AI budget.
  Distinguish hardware capacity, currently free memory, and estimated consumption.
  Provide hardware refresh through the orchestrator; do not silently change pins.
- **Capability rows:** selection menus for agentic/text, TTS, STT, image,
  image-to-3D, animation, and other capabilities advertised by the orchestrator.
  Labels may say “3D” and “Speech recognition (STT)” while retaining canonical
  capability keys in configuration.
- **Choice labels:** backend/model name, actual size/quantization variant, and
  estimated peak VRAM in GiB. Agentic models are GPU-only. Show only real catalog
  alternatives—one available option is expected for many capabilities initially.
  Include an `Automatic` choice and concrete eligible pipeline choices only.
  Unsupported/no-eligible-choice rows explain why; do not invent size tiers or
  treat an unavailable pipeline as implemented. Catalog-provided exclusion reasons
  can be shown as disabled choices or contextual details.
- **Budget preview:** update after each selection or resource-setting change.
  Display estimated selected AI usage versus available AI budget, plus game reserve
  and safety headroom. Include per-capability costs and remaining/over-budget
  amount. In staged mode, clearly label scheduled peak versus summed selection
  costs; all shared-dependency/concurrency arithmetic comes from the orchestrator.
  Unknown costs appear as unknown, never zero; estimates are not live allocations.
- **Actions:** `Load configuration`, `Auto configure`, and `Save configuration`.
  Display the target path, unsaved-change state, validation errors, and a clear
  success/failure result. Expose game reserve and residency in a compact settings
  area; preserve other valid settings when editing or saving.
- **Cleanup button:** `Delete unused models` explicitly removes all safely
  removable model assets not needed by the currently selected configuration,
  rather than only freeing enough space for a download. Use the current GUI draft
  (including unsaved choices), resolving any `Auto` entries through the orchestrator
  before computing the protected dependency closure. Disable cleanup when the
  selection is invalid or cannot be resolved. Preview the models and reclaimable
  bytes, identify the configuration being protected, and require confirmation.
  Shared required dependencies, active leases, live-process selections, and
  explicitly pinned cache assets remain protected; show any skipped assets and
  reasons. Never delete external models or generated game assets. Cleanup does
  not save the draft, change a running configuration, or download missing models.

### Orchestrator-owned configuration operations

Add a configuration-only facade to ModelOrchestrator, backed by the same code used
at runtime. It must be callable without constructing GPU hosts, acquiring a
long-lived inference-store writer lock, downloading assets, or loading models.
The standalone GUI can call this local facade directly; a running inference
service must not be required. Any service exposure is an adapter over the same
operations, not a second implementation.

Proposed operations (names are illustrative):

1. `describe_configuration_options`: return capabilities, pipeline IDs, labels,
   variants, eligibility reasons, costs/workload limits, and config schema/defaults.
2. `probe_configuration_hardware`: return per-device memory and the budget inputs
   used by the planner, including probe timestamp and accounting assumptions.
3. `load_configuration(path)`: parse/validate user input without provisioning;
   retain missing/auto semantics and report unresolved obsolete/unknown IDs.
4. `preview_configuration(draft, hardware_snapshot)`: validate pins, resolve auto
   entries, and return selections, per-role and portfolio resource accounting,
   warnings/errors, and feasibility. An invalid draft remains editable.
5. `auto_configure(draft, hardware_snapshot)`: explicitly recompute all enabled
   capability selections, replacing manual model pins in the draft while preserving
  selected capabilities, resource policy, and unrelated settings. Return concrete
   selected IDs and reasons; the UI makes this replacement behavior clear.
6. `save_configuration(path, draft)`: revalidate and atomically write the canonical
   startup config. Save concrete selections from Auto configure as pins, or retain
   `Auto` for rows the user deliberately leaves automatic. Preserve the separate
   resolved-report contract; saving never starts provisioning or applies a live
   runtime configuration change.
7. `preview_cleanup(draft, hardware_snapshot)`: resolve the current selection and
  return an immutable deletion proposal with model IDs, owned asset paths, actual
  reclaimable bytes, protected/skipped assets, and configuration/store revision
  tokens. Reuse the store's dependency/lease protection rules, not GUI logic.
8. `cleanup_unused_models(proposal)`: after explicit confirmation, acquire store
  coordination locks, recheck configuration identity, ownership, dependencies, and
  active leases, then delete all eligible unselected model assets. If the draft
  changed, require a new preview/confirmation. Newly protected assets are skipped,
  never forcibly deleted. Return actual reclaimed bytes and per-asset outcomes,
  including locked-file errors; avoid inference startup and provisioning.

Use structured responses, not UI parsing of log messages. Catalog/hardware revision
tokens identify the preview inputs; refresh/revalidate before save if they change
and show any changed result rather than silently replacing a user's choices.
Syntactic/eligibility errors or a selection infeasible even with allowed staging
block normal save, with actionable diagnostics. A combined resident-budget excess
is a swapping warning, not a save error, under `auto`/`staged` residency. A missing installed checkpoint alone is not an error:
valid uncached selections are saved for subsequent automatic provisioning.

### Interaction and lifecycle

- On opening, load the default or chosen file through the facade, obtain options
  and hardware, and preview the selection. An empty config previews automatic
  choices without modifying the file until Save is pressed.
- Manual changes only update an in-memory draft and its preview. Auto configure
  also updates only that draft; neither action writes files, downloads, or evicts.
- Cleanup is the explicit destructive exception: run only after its own preview
  and confirmation, off the GUI thread. Coordinate with downloads and live jobs;
  report partial completion/errors without relaxing protection rules. Repeated
  cleanup is safe when no further eligible assets remain.
- Keep probing/planning/file I/O off the GUI event thread. Ignore outdated preview
  responses if the draft has changed; show pending state and keep controls usable.
- Save uses the orchestrator's validated atomic writer; surface permission/path
  errors and detect an externally changed target before overwriting it. Prompt
  before discarding unsaved changes on Load or exit.
- If an orchestrator/game is already running, show that saved changes apply on its
  next startup. Never hot-swap models, stop the game, or trigger startup prefetch
  merely because a user opened or saved in the utility.

## 7. Implementation sequence

1. **Config and catalog contracts:** add validated startup config, capability and
   pipeline descriptors, dependency manifests, and one shared resolution path.
   Inventory existing product-eligible backends; explicitly list unresolved ones.
2. **Resource planner:** update probing/reserves; implement deterministic joint
   selection, pins, residency groups, workload limits, and resolved diagnostics.
3. **Safe storage:** add manifest/leases, disk preflight, transactional capacity
   reservations, dependency-aware LRU eviction, recovery, and deletion boundaries.
4. **Provisioning coordinator:** prioritized deduplicated queue, demand promotion,
   per-capability readiness, cancellation/retry, and staged verified publication.
5. **Adapters and integration:** route all requests through startup selections;
   bring visual adapters/dependencies into the same catalog/provisioning contract.
   Replace existing profile/model-selection configuration instead of retaining
   parallel legacy paths. Preserve cached-only worker execution after provisioning.
6. **Admission and clients:** enforce runtime residency, update service status and
   owned-client startup configuration, expose progress to Unity without blocking.
7. **Configuration facade and GUI:** expose side-effect-free options, probe,
  load/preview/auto-configure and explicit atomic save operations. Build the small
  standalone utility as a thin client; add confirmed cleanup preview/execution
  using shared store protections. Verify packaging without Unity or models.
8. **Validation/documentation:** examples, failure diagnostics, mocked integration
   tests, then opt-in hardware verification using already cached eligible assets.
   No large downloads are needed to validate the configuration/planner/store work.

## 8. Tests and acceptance criteria

- Extend `test_catalog.py`, `test_orchestrator_defaults.py`, and new config tests:
  empty/missing/partial files, precedence, pins, automatic selection, invalid/non-finite
  values, unknown fields, complete-stack eligibility, and entrypoint parity.
- Extend `test_probe.py` / `test_planner.py`: 5 GiB default and overrides, CPU-only,
  low-VRAM/no-solution machines, multi-GPU non-pooling, workload limits, shared
  dependencies, joint rather than greedy selection, deterministic ties, and
  resident-first selection, automatic staged fallback, manually oversized combined
  selections, and individually impossible tasks. Include game-already-running
  accounting, 10% safety margin, and the 4 GiB RAM/2 GiB disk defaults.
- Extend `test_store.py`: fake disk capacities, staging overhead, LRU order,
  selected/shared/active protections, stale partial recovery, locked files,
  interrupted installs, out-of-store paths, and competing requests/processes.
- Extend service provisioning/lifecycle tests: no download before complete
  validation, exact priority/dependency order, request promotion, deduplication,
  partial readiness, game startup without any ready AI capability, cancellation,
  restart recovery, and store lock ownership.
- Extend visual/service/client contracts: requests use only resolved pipelines;
  status identifies pending/failed capability; no event-loop blocking; resource
  admission actually enforces the advertised plan.
- Add configuration-facade and GUI tests: options mirror the catalog, single-choice
  and unsupported rows, manual budget updates, CPU/unknown-cost display, auto
  replacement semantics, exact-choice persistence, automatic resolution,
  invalid saves, staged over-budget warnings versus individually infeasible saves,
  load/save round trips, external file conflicts, stale preview rejection, and
  responsive error handling. Assert opening, previewing, auto-configuring, and
  saving never download/evict assets, start inference hosts, or alter a live plan.
- Test explicit GUI cleanup: current unsaved selection protection, resolved `Auto`
  dependencies, removal of all eligible unused models, confirmation/cancel,
  invalid selection rejection, stale proposal rejection, new active leases,
  shared/pinned/live-process protections, external-path rejection, locked-file
  partial failures, accurate reclaimed bytes, and safe repeated cleanup.
- New automated tests use fake probes, local fixtures, and fake downloaders; no
  network/GPU/model downloads. Hardware tests are separate and opt-in.

Acceptance: `{}` resolves reproducibly on fixed hardware/catalog; every enabled
role has exactly one eligible selection or an explicit resolution error; resident
costs fit the configured game reserve; provisioning follows priority and promotes
demand; only unselected/unleased owned assets can be evicted; disk exhaustion
terminates clearly; configuration changes take effect on restart, not mid-request.

GUI acceptance: without Unity, a running inference service, or installed weights,
the utility displays system VRAM and catalog-provided choices, loads a config,
previews manual/automatic selections against the same budget as runtime, and saves
a valid configuration usable unchanged at the next ModelOrchestrator startup.
No selection, budget, validation, or persistence rules are duplicated in the GUI.
The cleanup button removes all safely removable models outside the selected
configuration through orchestrator-owned preview/confirmation/execution, and
clearly reports assets retained for shared dependencies or active use.

## Confirmed decisions — 2026-10-25

1. Auto configuration first chooses models that fit **together**. Use automatic
  unloading/reloading only if no complete resident set fits. Warn about fallback.
2. Manual selections may exceed the combined resident budget and use swapping.
  Individual tasks must still fit; impossible tasks need configuration changes.
3. Download missing selected assets **in the background**, in the planned order,
  promoting dependencies when a request needs them.
4. **No AI features block game startup.** Requests wait asynchronously as needed.
5. Initial configurable reserves: **5 GiB game VRAM**, **10% of total selected-GPU
  VRAM** extra safety headroom, **4 GiB system RAM**, **2 GiB free disk** after
  installation. Calibrate these estimates through hardware tests.
6. Auto configuration prioritizes **balanced quality across features** rather than
  maximizing one large text model or prioritizing speed above everything else.
7. GUI **Auto configure + Save stores the exact displayed model choices**. Startup
  does not reselect these pins; explicitly automatic rows remain automatic.

## Remaining engineering inputs

The principal missing inputs are trustworthy full-pipeline resource profiles,
quality ranks and acceptable latency limits, and verified distributable complete
visual stacks. A single float per checkpoint cannot supply these by itself.
These require measurement/eligibility work, not further user policy decisions.