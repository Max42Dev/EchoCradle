# Local AI scene assets: audit and implementation plan

**Checked:** 2026-11-28. **Status:** selection unblocked under the revised
policy below; pair awaiting user confirmation; implementation not started.

## Revised policy (2026-11-28): free game, open weights

The user relaxed the gate: the game may be free, so **non-commercial licences
are acceptable for now** (revisit if it earns money). Still required: local
only, weights downloadable anonymously (no account, token or "accept terms"
gate), and no territorial exclusion (the game must be usable in the EU). The
audit below was written against the stricter commercial gate; this section
supersedes its verdicts.

Live Hugging Face check on 2026-11-28 (`gated` / declared licence):

| Model | Gated | Licence | Verdict under revised policy |
| --- | --- | --- | --- |
| `microsoft/TRELLIS-image-large` (TRELLIS v1) | no | MIT | **Usable.** Earlier blockers (nvdiffrast, Inria Gaussian rasterizer: non-commercial) no longer block. Uses DINOv2 (Apache, ungated). Textured GLB. ~16 GB VRAM reported; fits the 23 GB L4. |
| `VAST-AI/TripoSG` | no | MIT | **Usable.** Best open single-image geometry, ~8 GB. Geometry only (needs a texturing step). Default RMBG-1.4 is non-commercial but ungated; BiRefNet (MIT) is an alternative. |
| `stabilityai/TripoSR` | no | MIT | **Usable**, already working locally in experiment 0110. ~6 GB, fast, coarse, vertex colours. |
| Hi3D v1.0 | no | custom (thresholds) | Usable for a free game, but only *refines* an existing mesh; heavy (Linux, very large GPU validated). Later option. |
| Marigold | no | RAIL++ | Usable, but depth/normal maps, not whole objects. |
| Solv3R | no | non-commercial | Licence now fine; output is point clouds, not game assets. |
| `microsoft/TRELLIS.2-4B` | no | MIT | **Still blocked:** needs DINOv3, whose official weights are gated (`manual`). |
| UniForge3D, IDOL, Budget3D, CoLa3D, Pixal3D | — | — | **Still blocked:** all need gated DINOv3 (and/or gated BRIA RMBG-2.0). LucidLyra code is unreleased. |
| Hunyuan3D 2.x | no | Tencent custom | **Still blocked:** licence excludes the EU, UK and South Korea. |
| Stable Fast 3D / SPAR3D | yes | Stability community | **Still blocked:** gated. |
| Kaiju Tamagotchi workflow | — | — | Not a local model (Tripo/Higgsfield cloud). |

**Chosen pair (user, 2026-11-28): TRELLIS v1 + TripoSG.** TripoSR stays as the
existing smallest fallback (character creation uses it). A third, later route
for buildings/furniture/terrain: the agentic LLM fills validated parameters for
trusted Blender scripts, textured by local image generation.

## Implementation plan (chosen pair)

**Machine facts that shape it.** NVIDIA L4 23 GB, CUDA 12.8 toolkit, MSVC at
`C:\BuildTools`, ~62 GB free on C:. The experiment 0111 venv
(`%LOCALAPPDATA%/EchoCradle/cache/0111-workers/venv`, torch 2.7.0+cu128)
already has the Windows-built TRELLIS native stack: spconv-cu126, flash_attn,
diff_gaussian_rasterization, kaolin, nvdiffrast, diso, utils3d, pymeshlab,
xatlas. That venv is reused as the shared 3D worker interpreter; only missing
pure-Python packages get added. No torch upgrade.
*Superseded 2026-12-21:* that venv was hand-built and lost. The worker interpreter is
now rebuilt by `python -m orchestrator.worker_setup` from downloads only (see
[ORCHESTRATOR_CONFIGURATION.md](ORCHESTRATOR_CONFIGURATION.md#visual-worker-setup));
the compiled TRELLIS stack is not part of it, so TRELLIS is unavailable.

**Shared contract (one interface, three backends).**
- Pipelines for `image_to_3d`: `triposg:cuda`, `trellis-image-large:cuda`, plus
  the existing `triposr:cuda` and `placeholder` box. Same
  `Orchestrator.generate_3d(image, output, seed, should_stop)`; same service
  route and Unity client. Selection by `auto` (best quality that fits the VRAM
  budget) or explicit config, like every other stage.
- Input: one RGBA/RGB PNG of a single object. Background removal inside the
  worker (BiRefNet, MIT, ungated; fallback the existing u2netp).
- Output: one self-contained GLB passing `validate_visual` (≤32 MiB, embedded
  textures), **Y-up, metres, centred on X/Z, base at y=0, longest side 1.0**
  (Unity scales per entity), ≤30k triangles, a baseColor texture (TRELLIS:
  native bake; TripoSG: geometry + albedo projected from the reference image
  and baked to a UV texture). Provenance (backend, model revision, seed,
  settings) in glTF `asset.extras`.
- Workers live in the packaged `orchestrator/orchestrator/visual_workers/`,
  run as isolated subprocesses through the existing launcher (cancellation,
  timeout, seed, Windows job object, atomic publication).
- Deployment JSON gains per-backend keys (checkout + pinned revision, model
  directory, optional interpreter). Missing keys make only that backend
  unavailable; the others keep working.
- Resource profiles start from measured peaks on this machine (not checkpoint
  size), recorded in the descriptor.

**Order of work.** (1) TripoSG backend, with the shared normalisation/
provenance helper. (2) Review + tests + real run on a prop image. (3) TRELLIS
backend reusing that helper. (4) Review + tests + real run. (5) Unity: each
world entity gets an appearance prompt → image → mesh, cached by content hash
and stored with the save; the box stays as collider/interaction root and the
GLB replaces only its visual child; NPCs reuse the character pipeline. (6)
Play-test in `Game.unity`.

## Goal and decision gate

Replace the RPG's labelled boxes with locally generated mesh assets. Use one
ModelOrchestrator interface for two reconstruction backends selected through
configuration and resource budgets. Generate NPC appearances through the shared
character pipeline, without changing their gameplay identity.

Mandatory conditions: commercially usable in the EU; appropriately licensed
source, weights, and native/transitive dependencies; anonymous automatic
downloads without accounts, tokens, access requests, or manual license gates.
Higgsfield and other cloud generation services are excluded.

**The nine proposed methods do not currently yield two approved full-mesh
pipelines.** Do not choose two merely to fill the implementation slots. A public
repository, successful checkpoint HEAD request, or existing local cache does not
clear the full stack. This is technical license screening, not legal advice.

Research used official source/configuration/license/model pages and anonymous
checkpoint HEAD requests. No weights were downloaded, no dependencies installed,
and no inference or Unity validation was performed for this audit. Resource
figures below are publisher reports unless explicitly identified as local.

## Candidate audit

| Requested method | Verified identity and output | Decision / blockers |
| --- | --- | --- |
| Marigold | [Marigold](https://github.com/prs-eth/Marigold), depth/normals v1-1. Per-pixel depth or camera-space normals, not full objects. | Source Apache-2.0; weights CreativeML Open RAIL++-M, **not Apache**. Anonymous inference components accessible. Commercial use is not categorically prohibited, but use restrictions apply and publisher license references need clarification. Not a full-mesh backend. |
| Stefan3Dai Kaiju Tamagotchi | [Stefan 3D AI's video](https://www.youtube.com/watch?v=cJH4UgCWrT8) and [creator's breakdown](https://x.com/Stefan_3D_AI/status/2105722741467070768). Game-building/prompt workflow. | Demonstrated assets use Tripo and Higgsfield; other cloud services provide audio. Not a released local reconstruction model. Exact prompt archive and backend versions unverified. Do not confuse the Tripo service with TripoSR/TripoSG. |
| High3D v1.0 | Best matching identity: [Hi3D v1.0](https://github.com/hi3d-official/Hi3Dv1.0), released code/weights. Refines a supplied coarse mesh using a reference image; geometry GLB. | Custom Hi3D license, not blanket MIT/Apache: integration branding and discretionary licensing above MAU/revenue thresholds. Optional Hunyuan3D-2mini coarse-mesh path is EU-ineligible. Not an unrestricted full image-to-textured-mesh solution. Confirm intended spelling if different. |
| UniForge3D | [UniForge3D](https://github.com/xibushu/UniForge3D), sparse multiview input to textured/PBR mesh. | Source MIT, released VGGT-derived **weights CC BY-NC 4.0**. Required official DINOv3 and default BRIA RMBG-2.0 both gated. Pinned nvdiffrast v0.4.0 is noncommercial/research-restricted. Blocked. |
| Idol | [Sperid Labs IDOL SDK](https://github.com/speridlabs/idol-sdk), image to Gaussian-splat PLY. | SDK and IDOL weights Apache-2.0, but required DINOv3 H+ official weights gated. Default FLUX.2-dev VAE endpoint gated; ungated Klein VAE alternative does not solve DINOv3. Not a conventional mesh/rig backend. |
| LuicLyra | Strongest match: [LucidLyra](https://research.nvidia.com/labs/sil/projects/lucidlyra/), semantic Gaussian scenes. Identity remains conditional. | Official page says **Code coming soon**; no verified released implementation/weights/license. Demonstrated textured object extraction uses separate Pixal3D, whose multiview configuration requires gated DINOv3 and BRIA. Not deployable as released. |
| Cola3D | [CoLa3D](https://github.com/Master-cai/CoLa3D), scene to separate object GLBs, optional UV/PBR texture generation. | Source MIT is not evidence for its own checkpoint license, which is unresolved. Default path uses gated DINOv3 and **CC BY-NC Utonia weights**. Pinned nvdiffrast/nvdiffrec are restricted. Closest scene-mesh feature match, but blocked. |
| Solv3R | [Solv3R](https://github.com/ubc-vision/solv3r), multiview camera/depth/point-cloud reconstruction. | Code Apache-2.0; weights expressly **noncommercial research/evaluation only**. Not finished UV-textured scene assets. Blocked. |
| Budget3D | [Budget3D](https://github.com/BudgetAny/Budget3D), community IDOL acceleration with released Idol/Idol-Turbo checkpoints; Gaussian PLY. | Source MIT and own weights Apache-2.0. Current code uses an anonymously accessible DINOv3 mirror, **not just the official gated endpoint**; Meta's custom terms still apply and mirror licensing/provenance is unresolved. Klein VAE is ungated. No approved complete mesh pipeline. |

### Important distinctions

- Marigold cannot infer a complete object's unseen sides/topology from normals.
  Its depth is scale/shift ambiguous; its normals are camera-space, not a ready
  Unity tangent-space texture. A relief mesh is not a full object replacement.
- Gaussian-splat PLY, point-cloud PLY, and polygon meshes are different outputs.
  IDOL/Budget3D need a separate audited Unity renderer and collision solution,
  or separately validated mesh reconstruction. Renaming/exporting a file is not
  enough. None of the listed methods supplies an approved complete skinned
  character pipeline.
- FLUX.2's **VAE is Apache-2.0**; do not incorrectly apply the full diffusion
  model's noncommercial terms to that component. Its default download gate is
  an independent problem. [Publisher evidence](https://github.com/black-forest-labs/flux2#flux2-autoencoder).
- DINOv3 is not universally noncommercial or EU-excluded. Its custom license,
  official access gate, and mirror provenance are separate questions. An
  unofficial mirror does not relicense the weights.
- GPL dependencies can permit commercial use with distribution obligations;
  GPL is not automatically a commercial ban. Budget3D pins GPLv3+ `plyfile`.
- CoLa3D's inherited config mentions BRIA, but the inspected demo does not
  instantiate that remover; it is not counted as a proven mandatory blocker.
- Released code/weights were found for Hi3D, Budget3D, CoLa3D, and Solv3R.
  Their rejection is **not** a claim that these releases do not exist.

### Selected primary license/configuration evidence

- Marigold [code license](https://github.com/prs-eth/Marigold/blob/2bfbdeae5d10a50b71f1ba20c865d46e480f6010/LICENSE.txt), [model license](https://github.com/prs-eth/Marigold/blob/2bfbdeae5d10a50b71f1ba20c865d46e480f6010/LICENSE-MODEL.txt), [depth card](https://huggingface.co/prs-eth/marigold-depth-v1-1/blob/9571e7123e258cf052b4e54241f17971c290e9a8/README.md), [normals card](https://huggingface.co/prs-eth/marigold-normals-v1-1/blob/09cfdd258cb281fa006cf1afcd2284376d16687d/README.md). Repository model-license text includes unfinished placeholders; cards reference a Stable Diffusion 2 license endpoint that returned 401. RAIL++ is not an unrestricted open-source license.
- Hi3D [custom license](https://github.com/hi3d-official/Hi3Dv1.0/blob/main/LICENSE), [third-party schedule](https://github.com/hi3d-official/Hi3Dv1.0/blob/main/THIRD_PARTY_LICENSES.md). Thresholds include exceeding 200,000 MAU or reaching $1m monthly revenue. DINOv2/CLIP are permissive, not gated DINOv3. [Hunyuan3D-2mini license](https://huggingface.co/tencent/Hunyuan3D-2mini/blob/main/LICENSE) excludes EU/UK/South Korea and restricts output use.
- UniForge [weight card](https://huggingface.co/xibushu/UniForge3D), [pipeline configuration](https://github.com/xibushu/UniForge3D/blob/main/uniforge3d/configs/pipeline.json), [setup](https://github.com/xibushu/UniForge3D/blob/main/setup.sh), [nvdiffrast v0.4.0 license](https://github.com/NVlabs/nvdiffrast/blob/v0.4.0/LICENSE.txt).
- IDOL [exact model configuration](https://huggingface.co/speridlabs/idol/blob/2731c2291fc65a797c5cb627a5e5526fc1490902/config.json), [model card](https://huggingface.co/speridlabs/idol), [DINOv3 terms](https://github.com/facebookresearch/dinov3/blob/main/LICENSE.md).
- LucidLyra [paper](https://arxiv.org/html/2610.40495v1), [Pixal3D multiview configuration](https://huggingface.co/TencentARC/Pixal3D/blob/b0cb2e1b794cab9aa0ac38a95d794a4d9337437f/pipeline_mv.json). Paper publication licenses do not license unreleased weights/software.
- CoLa3D [inference config](https://github.com/Master-cai/CoLa3D/blob/869c7c0a516f6eb315984d53a147807539dd5799/configs/inference/q8.json), [setup](https://github.com/Master-cai/CoLa3D/blob/869c7c0a516f6eb315984d53a147807539dd5799/setup.sh), [Utonia license statement](https://github.com/Pointcept/Utonia/tree/6113b827341c1e025068c1f3a2601f5de6d7637f#license), [pinned nvdiffrec license](https://github.com/JeffreyXiang/nvdiffrec/blob/b296927cc7fd01c2ac1087c8065c4d7248f72da4/LICENSE.txt).
- Solv3R [weight license, section 3.3](https://huggingface.co/jgkwak/solv3r/blob/994c4de5008241dab7839c5d3c3b0c5a61918038/LICENSE).
- Budget3D [actual encoders](https://github.com/BudgetAny/Budget3D/blob/9f78f302f25cc3107c6107d22d5dc83979a51471/budget3d/models/encoders.py), [DINO conversion source](https://github.com/BudgetAny/Budget3D/blob/9f78f302f25cc3107c6107d22d5dc83979a51471/scripts/convert_dinov3_to_hf.py), [Idol weights](https://huggingface.co/BudgetAny/Budget3D-Idol), [Turbo weights](https://huggingface.co/BudgetAny/Budget3D-Idol-Turbo).
- Stefan's [announcement](https://x.com/Stefan_3D_AI/status/2105722739185385745) and [build-kit page](https://www.patreon.com/Stefan3DAI/posts/kaiju-tamagotchi-171142359). Build-kit access was not verified; do not claim its exact prompts were inspected.

### Representative anonymous download checks

HTTP 200 establishes current reachability, **not** legal permission, verified
file integrity, successful installation, or inference quality. No checkpoint
bodies were downloaded.

| Revision-pinned artifact | Anonymous HEAD |
| --- | --- |
| [Hi3D transformer 512](https://huggingface.co/hi3d-official/Hi3Dv1.0/resolve/23d1bace196f618265b4b0b9c90d95fa9a9b1df5/transformer_512/model.safetensors) | 200 |
| [UniForge VGGT conditioner](https://huggingface.co/xibushu/UniForge3D/resolve/a084333f2aae0213e85b9a4541752d1221d618db/uniforge3d/vggt/uniforge3d_shape_texture_vggt_conditioner.pt) | 200; noncommercial |
| [Official DINOv3 L](https://huggingface.co/facebook/dinov3-vitl16-pretrain-lvd1689m/resolve/ea8dc2863c51be0a264bab82070e3e8836b02d51/model.safetensors) | 401 GatedRepo |
| [Official DINOv3 H+](https://huggingface.co/facebook/dinov3-vith16plus-pretrain-lvd1689m/resolve/c807c9eeea853df70aec4069e6f56b28ddc82acc/model.safetensors) | 401 GatedRepo |
| [BRIA RMBG-2.0](https://huggingface.co/briaai/RMBG-2.0/resolve/6a88d6a65119856a743be87ec1e6bee6f08e1f93/model.safetensors) | 401 GatedRepo |
| [IDOL denoiser](https://huggingface.co/speridlabs/idol/resolve/2731c2291fc65a797c5cb627a5e5526fc1490902/denoiser.safetensors) | 200 |
| [Default FLUX.2-dev VAE](https://huggingface.co/black-forest-labs/FLUX.2-dev/resolve/e8af80c9dd820ab07ee4171d024f03e5c4b3024b/vae/diffusion_pytorch_model.safetensors) | 401 GatedRepo |
| [Alternative Klein 4B VAE](https://huggingface.co/black-forest-labs/FLUX.2-klein-4B/resolve/e7b7dc27f91deacad38e78976d1f2b499d76a294/vae/diffusion_pytorch_model.safetensors) | 200 |
| [Budget3D Idol](https://huggingface.co/BudgetAny/Budget3D-Idol/resolve/2dd6d83c57e7853234dbbb24c54b78edc842d074/budget3d_idol.safetensors) | 200 |
| [Budget3D Turbo](https://huggingface.co/BudgetAny/Budget3D-Idol-Turbo/resolve/ba76450efdc888310741659665ec72b8c7d0ebc0/budget3d_idol_turbo.safetensors) | 200 |
| [DINOv3 mirror selected by Budget3D](https://huggingface.co/Fanqi-Lin-IR/dinov3_vith16plus/resolve/3f9b37a5cbbab96c84bbabb5ca60e766a6b7c296/dinov3_vith16plus_pretrain_lvd1689m-7c1da9a5.pth) | 200; mirror license/provenance unresolved |
| [CoLa3D free-q8](https://huggingface.co/mastercai/CoLa3D/resolve/470083aafd36b64c79c78c8f0565aef5fc2dbf9c/cola3d_free_q8.pt) | 200; checkpoint license unresolved |
| [Utonia](https://huggingface.co/Pointcept/Utonia/resolve/9457f025e36c7001ee962a542f0d27a5b600e1e7/utonia.pth) | 200; noncommercial |
| [Solv3R](https://huggingface.co/jgkwak/solv3r/resolve/994c4de5008241dab7839c5d3c3b0c5a61918038/solv3r.safetensors) | 200; noncommercial |

For Marigold, all three FP16 weights and nine configuration/tokenizer files per
model returned 200 at depth revision `9571e7123e258cf052b4e54241f17971c290e9a8`
and normals revision `09cfdd258cb281fa006cf1afcd2284376d16687d`.

### Hardware and representation constraints

| Method | Published evidence; not local validation |
| --- | --- |
| Marigold | Diffusers local inference; upstream recommends WSL2 on Windows. No validated local VRAM threshold. |
| Hi3D | Linux, Ampere+ CUDA GPU; highest resolution validated on 96 GB H20. That is not a proven minimum. Separate coarse mesh and texturing needed. |
| UniForge | Linux-oriented compiled CUDA installation, low-VRAM mode; no established minimum or native-Windows support. |
| IDOL | Publisher peak 7.2 GB VRAM and about 54.6 seconds on L4 at default settings; Gaussian output, not a mesh. |
| Budget3D | Published batch-eight peaks: Idol 7.8–9.9 GB; Turbo 6–8 GB. These are workload-specific, not consumer-card minima. |
| LucidLyra | Paper uses A100 80 GB; no released deployable package/minimum. Reported reconstruction timings exclude generating video latents. |
| CoLa3D | Linux/CUDA 12.8; paper machine L40S 48 GB, 64 GB RAM. Machine specs are not minimums; texture work excluded from timings. |
| Solv3R | Reported 1.38 GiB for one 128-view block-wise solve, 4.39 GiB joint; not an all-workload minimum. Geometry observations only. |

Local inspection found an NVIDIA L4 with 23,034 MiB total / 21,802 MiB free at
the time of the query, and about 63.3 GiB free on C:. These snapshots do not
establish that any new pipeline fits. No model/runtime downloads were initiated.

## Existing integration: reusable pieces and gaps

### ModelOrchestrator

- `orchestrator/orchestrator/orchestrator.py`: `generate_image`, `generate_3d`,
  `animate_3d`, `_visual_call` already expose the common stage interface.
- `service.py::_Runtime._infer_visual`, `service_protocol.py::JobSpec.parse`,
  Python `client.py`, and Unity `OrchestratorClient.Visual.cs` already support
  async jobs, cancellation, input artifacts, and GLB results. A second backend
  does not require a new REST route.
- `visual.py::VisualBackend` wraps experiment 0110 workers; reconstruction is
  hardwired to `triposr_worker.py`. Preserve subprocess isolation, cancellation,
  seed handling, atomic publication, and resource validation while separating
  reconstruction adapters.
- `visual_deployment.py::VisualHost.asset_adapter` only checks cached deployment;
  it does **not** automatically provision the visual dependency stack.
- `pipelines.py`, `resolution.py`, `admission.py`, and `configuration.py` provide
  pipeline IDs, automatic/configured selection, staged/resident accounting, and
  runtime admission. Current visual resource estimates are provisional.
- Distribution approval is separate from operational eligibility in current
  code. A cached operational pipeline must not automatically become a permitted
  product pipeline. Add explicit enforcement at the approved-product boundary
  before downloads or execution; do not silently reinterpret an existing mode.
- The resolver can return a best-effort over-budget portfolio with warnings;
  runtime admission is the final fit check. Bind worker GPU selection to the
  admitted device instead of hardcoded default CUDA device selection.

### Unity RPG versus existing character preview

- `Unity/Assets/Scripts/Rpg/EchoCradleGameController.cs::Rebuild3DRegionScene`
  creates boxes directly. Changing the Orchestrator backend alone will not
  replace these visuals.
- `LabeledBoxFactory` attaches interaction identity, collider, and label.
  Preserve these on entity roots; replace only the visual child.
- `RpgModels.cs::CharacterRecord` has no generated-asset reference/provenance.
  `WorldRepository` does not currently persist generated appearances.
- `InterviewController.CreateCharacterAsync`, `CharacterCreationState`, and
  `SaveGame.SaveAppearanceAsync` implement a separate image → mesh → animated
  character review/save flow. Reuse the orchestration and content-addressed
  persistence concepts; do not confuse that flow with RPG integration.
- `PlayerCharacterPreview` imports GLB through glTFast and an embedded-only
  download provider, but renders offscreen. Extract import/lifetime handling;
  it is not a drop-in world-renderer component.
- Both `Assets/Data/OrchestratorGame.json` and the controller's fallback config
  pin placeholder visual stages. **Placeholder animation replaces the input
  mesh with a new box.** A real-mesh/placeholder-animation combination must not
  be allowed to report a generated character successfully.
- The 0110 animation implementation is SkinTokens + MoMask + Blender despite
  its pipeline ID being `unirig-retarget:cuda`. Audit exact implementations,
  correct provenance, and independently clear character dependencies before use.

## Implementation plan after the selection gate

1. **Expand the shortlist if authorized.** Audit the existing TripoSR stack and
   a candidate such as TripoSG, including background removal, image generation,
   exporters, native extensions, and optional rigging/motion. Neither complete
   pipeline is newly approved by this document. Do not download first and audit
   later. If two cannot qualify, report that rather than substitute mocks.
2. **Define the shared contract.** Keep the existing service/client calls.
   Reconstruction returns validated self-contained GLB plus backend/model
   provenance, seed, settings, canonical axes/units/pivot, geometry counts, and
   appearance/rig capabilities. Preserve the 32 MiB resource boundary unless
   deliberately changed and tested. A splat is not a mesh under this contract.
3. **First implementation subagent.** Implement the approved lower-resource
   backend and packaged worker/deployment manifest. Add adapter contract,
   cancellation, integrity, offline-after-provisioning, and no-cloud tests.
   Review and validate before starting the next implementation agent.
4. **Second implementation subagent, sequentially.** Implement the approved
   quality-oriented backend against the same contract. Reuse the first
   implementation's infrastructure; do not duplicate service APIs. Review and
   validate it separately.
5. **Selection and provisioning.** Use existing storage leases, download
   integrity, staging, cleanup, and resource admission. Pin exact complete
   dependency identities. Measure VRAM/RAM/scratch per workload; do not derive
   budgets from checkpoint sizes. Keep provenance and placeholder status visible.
6. **Persistent scene asset requests.** Add plain-C# appearance specifications
   and content-addressed artifact references. Generate after stable entity IDs
   exist, outside repository locks. Cover new worlds, frontier regions, and
   God Mode spawns; do not generate on every scene rebuild. Cache with model
   revisions, prompts, seeds, and processing settings in the key.
7. **Replace visuals safely.** Import asynchronously, retain gameplay colliders
   and identity, normalize scale/pivot, and reject stale completions after scene
   changes/deletions. Show explicit pending/error fallbacks; never claim those
   boxes are successful AI output. Reuse the approved character pipeline for
   humanoid NPCs/player; do not force nonhumanoid monsters onto humanoid rigs.
8. **Validate actual output before enabling defaults.** Generate a modest prop
   and humanoid with each backend using controlled inputs. Preserve timestamped
   numbered debug artifacts, prompts/seeds/revisions, resource measurements,
   turntables, UV/texture checks, and rig/animation checks. Import into the real
   RPG, inspect visuals and movement, verify colliders/interactions and save/reload,
   and test repeated region loads/cancellation. Structural GLB checks alone do
   not prove visual quality or replacement in the game.

### Multiview images

Reuse existing image generation for reference art. A region-controlled 2×2
sheet must be cropped into separate views for a backend that explicitly supports
multiview input. Regions and identical seeds do not guarantee consistent object
identity, camera poses, or clothing. Review the views first; do not feed four
contradictory images to reconstruction or claim multiview support for a
single-image model. See [the previous feasibility report](MOSS_UNIFORGE3D_FEASIBILITY.md).

### Validation entry points

- Python: `test_restored_visual.py`, `test_visual_backend.py`,
  `test_service_visual.py`, `test_client_visual.py`, `test_resolution.py`,
  `test_provisioning.py`, `test_asset_integrity.py`, `test_pipeline_evidence.py`,
  and `test_configuration_facade.py` under `orchestrator/tests`.
- Unity: `VisualTransportTests`, `CharacterCreationFlowTests`, `RpgSystemsTests`,
  and `PlayerCharacterPreviewTests`.
- Add tests for distinct backend dispatch, approval-before-download,
  device routing, incompatible placeholder-stage combinations, persistent asset
  references, save-history retention, stale imports, collider preservation, and
  GPU/process cleanup.
- Existing `visual_smoke.py` unconditionally records `real_inference: true`;
  correct that before accepting it as evidence. `RpgSmokeDriver` currently checks
  visual calls/byte counts, not actual imported scene replacement.

## Current work status

**2026-11-29:** steps (1)–(4) of the implementation plan are done in the
orchestrator. `triposg:cuda` and `trellis-image-large:cuda` are packaged workers
with real L4 runs, renders and a comparison in
`experiments/three-d-generation/0113-scene-asset-backends/README.md`.

**2026-11-29, Unity integration (step 5) and play-test (step 6):** done for the
static case. `Game.unity` shows no boxes any more. Before a region is shown, every
appearance it needs (player, NPCs/monsters, props, ground items, exits) is
generated (DreamShaper → TripoSG via `auto`), validated, stored content-addressed
in `<save slot>/assets/scene/` and imported behind a loading screen. Code:
`Unity/Assets/Scripts/Rpg/{SceneAppearance,RegionAppearancePlan,RegionAssetPreparer,SceneAssetStore,SceneMeshValidator,SceneAssetFit,SceneAssetLibrary}.cs`.
Built-player evidence is in
`experiments/three-d-generation/0113-scene-asset-backends/results/unity-20261129T161422Z/`.
A new starting region needed 9 unique models, about 251 s each (37.7 min in
total); reloading took 1.4 s with no regeneration. The paragraph below is the
original audit status.

**2026-12-01, animated characters in the game:** `animate_3d` now accepts
scene-contract character meshes. `orchestrator/visual_workers/character_bridge.py`
(Blender) samples the TripoSG texture into vertex colours and writes the geometry
Z-up, so the proven 0110 chain (SkinTokens rig → bake → MoMask → retarget) runs
unchanged; texture detail can be lost in the re-bake. The retarget looks through
zero-length hub bones and ignores extra branches (tails, coat tails). Auto
resolution selects `unirig-retarget:cuda` only when its cached deployment is
complete, else the placeholder (then characters stay static). In `Game.unity`
animation is part of region preparation: `RegionAssetPreparer` submits picture →
3D model → animation per character in the region's job graph (blocking behind the
loading screen, background for the areas behind the exits), animates an already
stored static mesh alone, stores the animated GLB next to the static one
(`AnimatedSha256` in the index) and shows the region only when everything is
ready. A body the rig cannot map is shown static after two animation seeds.
Characters carry a body shape (`CharacterRecord.Body`, set by the world-building
LLM and god mode): humanoid NPCs, monsters and the player take the character
toolchain (standing-figure prompt, rig, animation); non-humanoid NPCs and monsters
are `Creature` appearances (own prompt, object fit, static). Learned rigs are mapped
structurally (`visual_workers/humanoid.py`: spines of two or more bones, offset hip
bones, fingers, extra branches such as straps). Since 2026-12-21 the rig worker checks
that mapping itself and samples again with the next seed, up to 8 times on the once
loaded model (~15 s a sample), each sample capped at 512 tokens: a runaway sample used
to run 4.5 min before it was refused. One motion run makes all five clips.
Play-test 2026-12-01 on a saved world: 3 characters animated behind the loading
screen in about 20 min (~290 s each), reload afterwards 2.5 s with no generation.
`CharacterMotion` plays Idle, and Walk/Run while the player moves. The old `Start.unity` character
creation (interview → image → mesh → animation review) and its preview were
removed; the section "Unity RPG versus existing character preview" above
describes that removed code.

**2026-12-22, characters that can be rigged:** the rig model refused characters whose
picture showed a stand, held props, a long robe or several figures. Character pictures
now use `pose: "standing"` (DreamShaper repaints a drawn mannequin at strength 0.85) and
matching wording. Eight new characters: 16 of 16 rig samples accepted; one refused mesh
made from an old picture had 2 of 16. Limit: characters stand alike, with empty hands and
no long robes. The rig and motion models stay loaded in one resident worker
(`visual_workers/animation_worker.py`), so their load (54 s for the rig model) is paid
once, not per character. Cancelling a job no longer stops a worker other jobs still use.
The retarget now turns each arm and leg bone's rest to the source's T-pose direction
first; before, every clip bent the arms behind the body, because characters rest with
their arms down. It fails a clip whose limbs are more than 5 degrees off the motion.
Built-player run (new world, 9 models, 3 animated): region ready in 664 s including one
repeated object, then travel to a newly written neighbour.

**2026-11-29, speed-ups 1 and 2 below (resident workers, job graphs):** done.
DreamShaper, TripoSG and TRELLIS run as resident workers (weights loaded once,
killed on cancel/timeout, reloaded for the next job); TripoSR stays per-job. Jobs carry priorities and dependencies (`input_job`), batches run as one
graph, and `orchestrator/scheduler.py` decides parallelism through admission
(policy in `docs/ORCHESTRATOR_SERVICE.md`). The game submits one graph per region
at blocking priority. Built-player smoke, new world seed 7777: 8 models in 969.7 s
(121 s each, against 251 s before), pictures 3 s and meshes 71-118 s once warm;
evidence in `experiments/three-d-generation/0113-scene-asset-backends/results/unity-20261129T220202Z/`
and the `orchestration-*` runs there.

**2026-12-26, places instead of regions with exits:** exits, frontier regions and
`NearbyAreaPreparation` are gone. The player walks over borders; one loop
(`EchoCradleGameController.Places.cs`) prepares the 8 squares around the player at background
priority. See `ideas/world-generation.md`. The next entry describes the replaced version; its rules
for the language model (never evicted by background work, no authoring during a talk) still hold.

**2026-11-30, item 3 (prepare the next area while the player plays):** done.
On every region entry (new world, load, travel, God Mode teleport) the game plans
the unlocked exits, nearest to the player first (`Rpg/NearbyAreaPreparation.cs`),
and works through them one area at a time at background priority: a frontier exit's
region is authored by the world director first (stored exactly like a travelled-to
region, the exit is linked and saved, but the region is `Unvisited` and hidden from
the journal, narrator view, prompts' "Already visited locales", God Mode and exit
labels until entered), then its pictures and 3D models are generated into the normal
store. Existing regions without models get only the assets. Travel uses the result:
a prepared area is entered without a loading screen; work still running for the
destination is taken over and raised to blocking priority (`POST /v1/batches/{id}/priority`),
its remaining progress shown on the loading screen; nothing is generated twice
(`AppearanceClaims` shared by the loading-screen and background preparers). Entering
another region cancels work for areas no longer adjacent; menu, load and quit cancel
everything; stored results stay and a load resumes from them. Background
work never evicts the LLM (2026-12-07, exp. 0120: reloads after 3D jobs made NPC chats
time out); only loading-screen (blocking) work may. The director never starts authoring
during a conversation.
Interactive replies are never abandoned client-side while queued (deadlines count from
job start). Semantic change: a frontier region now reflects events up to the moment
the player *entered* the neighbouring region, not the moment of travel. Its seed is
derived from (campaign seed, source region, exit), so ahead-of-time and on-travel
authoring use the same seed and no longer draw from the gameplay RNG.
Built-player evidence (three runs, `experiments/three-d-generation/0113-scene-asset-backends/results/unity-nextarea-*`):
authoring ahead 40-76 s, then 8-9 models in 969-1431 s in the background; travel through the
prepared exit 0.26-2.3 s, no loading screen, 0 generation calls. That run let a
background mesh evict the LLM after 120 s idle; an NPC reply asked while such a mesh
ran waited for it plus an LLM reload (258.6 s; 21.7-54 s while only the director was
authoring). Since 2026-12-07 the LLM stays loaded during play: on a machine where TripoSG
does not fit beside it, background 3D work waits and runs behind the loading screen when
the player travels there. Things added to the shown region during play (director beats,
God Mode) no longer open a loading screen: they stay hidden (never a box) and are prepared
in the background first, appearing once ready or behind the loading screen on the next
visit. A loading screen that generated anything ends only after the LLM has answered a
tiny warm-up request, so the first conversation afterwards does not wait for the reload.

Research and architecture inspection complete. **No pair selected or approved;
no backend implementation, game changes, generated assets, or test results.**
Only this audit/plan document was added. Existing user changes and experimental
result directories were left untouched.
## Game-side rules and speed ideas (user, 2026-11-29)

**Rules.**
- No lazy loading. Every asset a region needs is generated, saved and imported
  before the region is rendered, behind a loading screen that shows progress
  ("Generating 3 of 11: wooden treasure chest" plus elapsed time). Waiting is
  acceptable; hardware and models will get faster.
- No boxes. Every prop, item, exit, NPC and the player has a generated model.
  Entities keep their invisible collider and selection component.
- Generation must not fail from the player's point of view. Model inference is
  deterministic for a given input and seed. What actually goes wrong is the
  input or the environment, not chance:
  - An unusable reference image (background removal finds no object, or the
    mesh breaks the contract): regenerate with a deterministically derived next
    seed (key + attempt index), so the same world always takes the same path.
  - Not enough free VRAM/RAM because something else is using it: wait and
    retry, or fall back TRELLIS → TripoSG → TripoSR for that asset (the index
    records which one).
  - A genuine environment fault (no GPU, disk full, missing deployment): a clear
    blocking error. The game is not playable then anyway.
  - CUDA itself is only bit-for-bit nondeterministic in tiny ways (±10
    triangles between identical runs), never in whether it succeeds.

**Background preparation of next areas (idea; implemented only if easy).**
Once a region is shown, prepare assets for the regions reachable through its
exits that already exist, so travelling there needs no wait. Frontier regions
that the LLM creates on travel cannot be prepared yet. The next step would be
to let the world director generate the next region's content (and then its
assets) ahead of time while the player explores.

**Parallel generation: not useful on this machine.** One GPU does the work.
TRELLIS (~16 GiB) plus TripoSG (~12 GiB) exceed the 23 GB L4, and two workers
(~7.7 GiB host RAM each) exceed the 15 GB of host RAM. Two jobs would mostly
take turns on the GPU anyway. Better speed-ups:
1. **Visual models must be resident like every other model (orchestrator
   task, next).** The orchestrator's admission already keeps models loaded and
   evicts only under memory pressure (`admission.py::RuntimeAdmission`). Visual
   stages bypass this: `VisualHost` is only a "virtual" host, and each job
   starts a fresh worker subprocess that loads ~4 GB of weights and exits
   (~34 s warm, ~90 s cold, out of ~100–220 s per TRELLIS asset). Fix:
   `VisualHost.load()` starts a long-lived worker that loads the weights once
   and serves jobs over a pipe; `unload()` stops it; admission measures its
   resident VRAM/RAM and evicts it only when another model needs the space.
   Cancellation and timeouts must still be able to kill a stuck job, after
   which the worker is restarted.
2. **Job graphs with dependencies; the orchestrator decides parallelism
   (orchestrator task, next).** This is generic orchestration, not a
   picture/3D special case, and must not depend on which models are configured.
   - **Caller's job:** submit a set of jobs (one queue or batch, e.g. "all
     assets of region X") and declare dependencies: "this `image_to_3d` job uses
     the output of that `image` job"; "this `animation` job uses that mesh".
     The caller never decides what runs in parallel.
   - **Orchestrator's job:** run every job whose dependencies are done, as soon
     as runtime admission says its model fits next to what is already running
     (VRAM/RAM budget, resident models, eviction of idle ones). If it fits, it
     runs in parallel; if not, it waits its turn. Ready jobs start in submission
     order (optionally a caller priority); one stage never runs two jobs on the
     same model instance at once.
   - **Failure and cancel** propagate along dependencies: cancelling or failing
     a job cancels its dependents, and cancelling the batch cancels all of it.
     Progress events report per job and per batch, so the game's loading screen
     can show "3 of 11".
   - **Today's gaps** to remove:
     - A job can only take an already-finished artifact (`input_artifact_id`),
       so the client must wait for A before it can submit B.
     - All visual stages share one `visual` queue with a single executor
       (`service.py`).
     - `_release_text_for_visual` always unloads the LLM before any visual job,
       even when both would fit. That should become an ordinary admission
       decision.
   - **Resulting behaviour on this machine:** the next reference picture
     (~4–6 GB) is drawn while the current mesh is built whenever both fit.
     TripoSG + image fits in 23 GB; TRELLIS + image must be measured, not
     assumed.
   - **Unity side:** the scene-asset preparation submits one graph per region
     (image → mesh per appearance) instead of awaiting jobs one by one.
   - **Priorities (user, 2026-11-29).** Every job carries a priority set by the
     caller. Among ready jobs, the highest priority is scheduled next; within a
     priority, longest remaining chain first (critical path, 2026-12-21), then
     submission order. No job is ever skipped, dropped or interrupted:
     a running job always finishes, and a waiting low-priority job runs as soon
     as nothing more important is waiting. Suggested levels, highest first:
     1. Interactive: speech recognition, speech output, chat and agents
        triggered by what the player is doing right now.
     2. Blocking preparation: assets the loading screen is waiting for.
     3. Background: pictures and 3D for areas the player has not entered yet.
   - **Consequence of "no interruption":** a 1–3 minute background 3D job
     already running on the GPU could make an urgent chat reply wait. To
     prevent this, admission keeps memory reserved for the interactive models
     (LLM, TTS, STT stay resident) and never evicts them for background work.
     Background jobs only start if they fit beside them. A low-priority job
     that never fits beside the reserved models waits until the player is idle;
     it is still never dropped.

3. **Prepare the next area as soon as the player enters one (user,
   2026-11-29).** On entering an area, the game queues the next area(s) in the
   background at background priority: first their content (the world director
   creates the regions behind the exits, including frontier regions that today
   are only created on travel), then their pictures and 3D models. Travelling
   there then needs no wait, or only for what is left, still shown on the
   loading screen. The world must stay deterministic: content generated ahead
   of time is stored like content generated on travel, keyed to the same seed.
3. Deduplicate identical appearances (already planned).
