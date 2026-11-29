# 0113 — Scene-asset image-to-3D backends

Goal: replace the RPG's labelled boxes with locally generated, textured props.
Two reconstruction backends sit behind the one `image_to_3d` stage
(`ModelOrchestrator.generate_3d`) next to the existing `triposr:cuda`:

| Pipeline | Status | Quality rank |
| --- | --- | --- |
| `triposr:cuda` | existing (0110), character creation uses it | 1 |
| `triposg:cuda` | **implemented here** | 2 |
| `trellis-image-large:cuda` | **implemented here** | 3 |

`auto` picks the highest quality that fits the VRAM/RAM budget: TRELLIS (18 GiB
VRAM, 10 GiB RAM), then TripoSG (14 / 8.5), then TripoSR, then the placeholder box.

Spec and licence policy: `docs/LOCAL_3D_ASSET_PLAN.md` (revised policy, chosen pair).
Results folders are not committed.

## Output contract (shared by every packaged backend)

`orchestrator/orchestrator/visual_workers/mesh_contract.py`: one self-contained GLB,
glTF Y-up in metres, centred on X/Z, base at y = 0, longest side 1.0, ≤ 30 000
triangles, POSITION/NORMAL/TEXCOORD_0, one embedded PNG baseColor texture,
provenance in `asset.extras` (`contract`, `backend`, `pipeline_id`,
`model_revision`, `source_revision`, `seed`, `settings`). The orchestrator checks
every result with `validate_visual` and then `mesh_contract.check_glb`. It never
publishes a GLB that fails either check.

## TripoSG worker

`orchestrator/orchestrator/visual_workers/triposg_worker.py` (isolated subprocess,
network guarded, cancellable via the job object):

1. Foreground: BiRefNet (`ZhengPeng7/BiRefNet`, MIT). Its pinned `trust_remote_code`
   module was read before use. A valid input alpha is reused instead.
2. Conditioning image prepared like upstream `scripts/image_process.py`.
3. TripoSG official pipeline from the pinned checkout, fp16, flash decoder,
   octree depth 9, 50 steps, CFG 7.
4. pymeshlab cleanup + quadric decimation to ≤ 30k triangles; contract normalisation.
5. xatlas UV unwrap, then `projection_bake.py`:
   * TripoSG returns a **canonical** mesh (front +Z, up +Y), not one aligned to the
     camera (observed on a three-quarter reference). The reference view is
     recovered by a silhouette search (orthographic yaw within ±90°, pitch −15..45°).
   * Texels that the fitted camera sees take the reference colour. Hidden texels
     whose X-mirror is visible take the mirrored colour (props are near-symmetric).
     The rest (back, bottom, cavities) take a strongly blurred reference colour at
     the same projected position, so front details are not duplicated. MVP choice:
     lighting stays baked in, and the back is plausible but blurry.

## Deployment keys (`automatic.local.json`)

`three_d_python` (required by every packaged backend; the 0110 `python` venv lacks
their native stack), `triposg_checkout`,
`triposg_revision` (git, 40-hex, checked clean), `triposg_model`,
`triposg_model_revision`, `birefnet_model`, `birefnet_revision`. Model folders
must come from `huggingface_hub.snapshot_download(local_dir=..., revision=<sha>)`:
the deployment check reads each file's `.cache/huggingface/download/*.metadata`
and requires the pinned commit. A missing or mismatched key excludes only that
pipeline (catalog exclusion), so it never outranks the placeholder box.

Provisioned on 2026-11-28 (anonymous, no token):

| Item | Pin | Size |
| --- | --- | --- |
| `VAST-AI/TripoSG` checkout | `fc5c40990181e2a756c4e0b1c2f4d6b5202faf8c` | 34 MB |
| `VAST-AI/TripoSG` weights (no README) | `2c1c516d22d58db486a058d98d31bb6177344e06` | 7.5 GB |
| `ZhengPeng7/BiRefNet` (code + `model.safetensors`) | `e2bf8e4460fc8fa32bba5ea4d94b3233d367b0e4` | 424 MB |
| 0111 venv additions | jaxtyping 0.3.11, typeguard 4.6.1, timm 1.0.31, kornia 0.9.2, kornia_rs 0.2.0, wadler_lindig 0.1.8 | — |

## Run

From `orchestrator/` (the real `ModelOrchestrator.generate_3d` path, `image_to_3d` only):

    ../.venv/Scripts/python.exe ../experiments/three-d-generation/0113-scene-asset-backends/src/run_backend.py \
        --pipeline triposg:cuda --image <reference.png> --seed 11 --name treasure_chest

`src/render_views.py` renders the Blender Workbench turntable (8 azimuths + top).

## Results (NVIDIA L4 23 GB, 2026-11-28)

| Prop (DreamShaper reference) | Wall | GPU peak over baseline | torch reserved | Worker RAM | Raw → final tris | GLB |
| --- | --- | --- | --- | --- | --- | --- |
| Treasure chest, three-quarter view, seed 11 | 142.5 s | 12.2 GiB | 8.7 GiB | 6.8 GiB | 2.58 M → 30 000 | 1.48 MB |
| Oil lantern, front view, seed 3 | 85.9 s | 8.7 GiB | 8.5 GiB | 6.8 GiB | 0.99 M → 30 000 | 1.42 MB |

After the code review, the chest was re-run with padded xatlas packing (4-texel
gutter at the texture resolution) and outward-winding enforcement: 148.9 s, the same
torch peaks, the same renders. Another process's `llama-server` was sharing the GPU
then, so that run used `--no-game-reserve`, and its nvidia-smi delta is not a valid
measurement. Runtime admission refused the default config (14 GiB needed, 7.8 GiB
admissible), which is the intended behaviour.

The time goes mostly to TripoSG inference (36–55 s) and decimating the dense
octree mesh (20–55 s). The VRAM peak comes from flash-decoder extraction and
depends on the object. The descriptor profile is 14 GiB VRAM and 8.5 GiB RAM.

Verdict: both props are clearly recognisable from every angle. The chest keeps
its open lid, straps, lock and corner brackets. The lantern keeps its handle,
frame, candle and base. The front is sharp, the mirrored side is convincing, and
the back and bottom are a soft, correctly coloured fill without detail.

Known limits: lighting is baked in; one reference view means no real back detail;
a strongly asymmetric prop will get wrong mirrored sides; thin see-through parts
(lantern glass) become open frames.

## TRELLIS worker

`orchestrator/orchestrator/visual_workers/trellis_worker.py` (same isolation, network
guard, job object and contract checks as TripoSG):

1. Foreground: the shared `foreground.py` helper (BiRefNet or input alpha, the same
   code TripoSG uses). The cut-out gets a transparent margin, so upstream
   `preprocess_image` always takes its alpha path. Its crop is 1.2x square at 518 px,
   on black.
2. Official TRELLIS v1 from the pinned `microsoft/TRELLIS` checkout, with
   `microsoft/TRELLIS-image-large` weights (fp16 as shipped). Samplers use the
   upstream `app.py` defaults: sparse structure 12 steps at CFG 7.5, SLat 12 steps at
   CFG 3. Decoders run for Gaussians and mesh; the radiance-field decoder is not
   downloaded or loaded.
3. Native textured mesh: upstream `postprocessing_utils.to_glb`.
   * Decimation: `simplify` is chosen to spend about 85 % of the 30k budget,
     instead of upstream's fixed 0.95.
   * Mincut hole filling.
   * xatlas UVs.
   * A 1024² texture optimised for 2500 steps against 100 Gaussian renders.
4. Contract: `to_glb` is already Y-up. UV v is flipped for glTF, the same as trimesh's
   own exporter. Then normalisation, outward winding, seam-welded smooth normals,
   and `mesh_contract.write_glb`. The front faces +Z, as with TripoSG.

Runtime adaptations, applied in the worker (the checkouts stay clean for the pin
check):

| Upstream behaviour | Worker |
| --- | --- |
| `torch.hub.load('facebookresearch/dinov2')` (GitHub lookup, download) | Redirected to the pinned local checkout (`source='local'`), only for `dinov2_vitl14_reg`. Weights come from `TORCH_HOME/hub/checkpoints` with `weights_only=True`, after a SHA-256 check. |
| `Pipeline.from_pretrained` loads `slat_dec_rf` and falls back to the Hub when a file is absent | Own loader for the five needed checkpoints. It refuses a missing file and unexpected paths, pipeline names or samplers. |
| `rembg` u2net session (downloads) | Never reached; the session is a sentinel that raises. |
| nvdiffrast 0.3.3 JIT-compiles its plugin on every run (needs `cl.exe`) | The prebuilt `nvdiffrast_plugin.pyd` is preloaded into `ops._cached_plugin`. Its hash is checked in the orchestrator and again in the worker, and the version must be 0.3.3. |
| `SPCONV_ALGO=auto` benchmarks each run; backends come from the environment | `SPCONV_ALGO=native`, spconv + flash_attn pinned; debug variables dropped. |

Deployment keys:
* `trellis_checkout`, `trellis_revision`: git, including the FlexiCubes submodule.
  `git submodule status` must show it initialised at its recorded commit.
* `trellis_model`, `trellis_model_revision`: snapshot metadata pin.
* `dinov2_hub`, `dinov2_revision`: a TORCH_HOME with
  `hub/facebookresearch_dinov2_main` (a git checkout, pinned and checked clean) and
  `hub/checkpoints/dinov2_vitl14_reg4_pretrain.pth` (exact size checked; SHA-256 in
  the registry, verified by the worker). The worker runs with `TORCH_HOME` set to it.
* `nvdiffrast_plugin`, `nvdiffrast_plugin_sha256`.
* Plus the shared `birefnet_*` and `three_d_python`.

A missing or broken TRELLIS-only key excludes only TRELLIS. BiRefNet and
`three_d_python` are shared, so losing them excludes both packaged backends, and
TripoSR stays available.

Provisioned on 2026-11-28 (anonymous, no token; no packages installed, and `pip
freeze` of the shared venv is unchanged):

| Item | Pin | Size |
| --- | --- | --- |
| `microsoft/TRELLIS` shallow checkout + FlexiCubes submodule | `193e0502b5cb3eb5997ec457d5340e95d09b158e` / `815e075a2a400d06c48d94c347674344ed6ae5c5` | 83 MB |
| `microsoft/TRELLIS-image-large` (MIT, ungated): `pipeline.json` + ss_flow, ss_dec, slat_flow, slat_dec_gs, slat_dec_mesh | `25e0d31ffbebe4b5a97464dd851910efc3002d96` | 2.7 GB |
| `facebookresearch/dinov2` shallow checkout (Apache-2.0) | `7764ea0f912e53c92e82eb78a2a1631e92725fc8` | 7 MB |
| `dinov2_vitl14_reg4_pretrain.pth` (dl.fbaipublicfiles.com) | sha256 `36e4deff…92551b51`, 1 217 607 321 B | 1.2 GB |
| `nvdiffrast_plugin.pyd`: copy of the 0111 JIT build (nvdiffrast 0.3.3 `729261dc`, torch 2.7.0+cu128) | sha256 `f336810b…1536a3fa` | 3.7 MB |

Run: `src/run_backend.py --pipeline trellis-image-large:cuda ...`. Results land in
`results/trellis-<UTC>`. `--no-game-reserve` now zeroes both the game VRAM and the
game RAM reserve.

## TRELLIS vs TripoSG (NVIDIA L4 23 GB, same reference images and seeds)

GPU = nvidia-smi peak over the idle baseline (about 0.7 GiB, no other GPU process).
"Warm" means the model files were in the OS file cache. "Cold" was after a reboot,
or after the other backend's run had evicted the cache. The machine has 16 GB RAM.

| Run | Wall | Load / inference / mesh+texture | GPU peak | torch reserved | Worker RAM | Raw → final tris | GLB |
| --- | --- | --- | --- | --- | --- | --- | --- |
| TRELLIS chest s11, warm (`trellis-20261128T172423Z`) | 103.4 s | 34 / 14 / 39 s | 16.0 GiB | 15.8 GiB | 7.7 GiB | 1.24 M → 21 583 | 1.54 MB |
| TRELLIS chest s11, cold, final code (`trellis-20261129T111757Z`) | 218.6 s | 95 / 15 / 42 s | 15.9 GiB | 15.8 GiB | 7.7 GiB | 1.24 M → 21 578 | 1.53 MB |
| TripoSG chest s11 (`triposg-20261128T164121Z`) | 142.5 s | 6 / 55 / 67 s | 12.2 GiB | 8.7 GiB | 6.8 GiB | 2.58 M → 30 000 | 1.48 MB |
| TRELLIS lantern s3, warm (`trellis-20261128T173413Z`) | 86.8 s | 34 / 8 / 28 s | 12.3 GiB | 12.1 GiB | 7.7 GiB | 0.36 M → 16 300 | 1.60 MB |
| TRELLIS lantern s3, cold, final code (`trellis-20261129T112818Z`) | 158.7 s | 89 / 9 / 30 s | 12.3 GiB | 12.1 GiB | 7.7 GiB | 0.36 M → 16 292 | 1.60 MB |
| TripoSG lantern s3 (`triposg-20261128T164555Z`) | 85.9 s | 6 / 36 / 30 s | 8.7 GiB | 8.5 GiB | 6.8 GiB | 0.99 M → 30 000 | 1.42 MB |
| TripoSG lantern s3, cold, refactor regression check (`triposg-20261129T112502Z`) | 187.0 s | 97 / 36 / 32 s | 8.7 GiB | 8.5 GiB | 6.8 GiB | 0.99 M → 30 000 | 1.37 MB |

The TRELLIS VRAM peak is in the mesh decoder (FlexiCubes). It grows with the
sparse structure: 1.24 M raw faces reached 16.0 GiB. The descriptor profile is
18 GiB VRAM and 10 GiB RAM. On this L4 that is admitted only with no game reserve:
with the default reserve the budget is about 14.6 GiB, so `auto` and admission
choose TripoSG. Every job reloads about 4 GB of weights. On this disk a cold load
takes about 90 s against about 34 s warm, so the first job after a reboot is
roughly twice as slow. Repeated seeded runs are equal up to CUDA non-determinism
(±10 triangles).

Visual verdict (Workbench turntables in `results/*/views`, sheet `views_sheet.png`):

* **Shape.** TRELLIS gives cleaner, more "modelled" geometry: crisp planar boxes,
  straight straps, a symmetric lantern frame, and a thin handle and wire stays.
  TripoSG has more surface detail but is lumpier (wavy lid edges, uneven frame bars).
  Both keep the open lid and the internal dividers.
* **Texture, front.** TripoSG wins. It projects the reference photo, so wood
  grain, rust and the brass lock are sharp and true to the reference colours.
  TRELLIS's baked texture is softer and clearly darker. A diagnostic showed the bake
  reproduces TRELLIS's own Gaussian renders (mean colour within a few levels), so
  the darkening and baked shading come from the model, not the export.
* **Back and sides.** TRELLIS wins. It generates a coherent, structured back
  (straps and corner brackets continue around the chest; the lantern is consistent
  from every azimuth). TripoSG's back is a blurred fill. TRELLIS's guess is not
  always plausible, though: the chest's lid exterior and back came out near-black
  and grey, with the inner diamond repeated on the outside of the lid.
* **Overall.** TRELLIS is the better 3D asset (all-round consistency, cleaner
  topology for 16–22k triangles), and TripoSG is the better front-facing likeness.
  For props seen from all sides in the RPG, TRELLIS ranks first, as planned. A
  later improvement could keep TRELLIS geometry and blend TripoSG-style front
  projection into its texture.

Known limits: TRELLIS appearance is darker than the reference and has shading
baked in. The flame and glass are opaque. A mesh above about 5 M raw faces cannot
meet the budget and fails before baking. The VRAM peak depends on the object, so a
large dense prop may exceed 18 GiB.

## Orchestration: resident workers and job graphs (NVIDIA L4 23 GB, 2026-11-29)

`src/orchestration_run.py` starts the owned service with a copy of the game's
`OrchestratorGame.json` (4 GiB game reserve, so `auto` picks TripoSG), submits one
batch of four prop pairs (DreamShaper picture -> TripoSG mesh via `input_job`,
`blocking` priority) and an `interactive` chat while the second mesh runs, and
samples GPU/RAM every second. Evidence: `results/orchestration-<UTC>/`
(`summary.json`, `events.jsonl`, `job-snapshots.json`, `resources.csv`, `outputs/`,
`visual-debug/` manifests and resident worker logs).

Resident sizes measured on this machine (nvidia-smi over baseline, worker working
set): DreamShaper 2.2 GiB VRAM / 1.6 GiB RAM resident, 3.4 GiB job peak, load 30-34 s
warm (71 s cold); TripoSG + BiRefNet 4.8 GiB / 2.1 GiB, 9.9 GiB job peak, load
~117-121 s; TRELLIS + DINOv2 + BiRefNet 6.3 GiB / 2.7 GiB, 17.4 GiB job peak, load
~115 s; granite-4.2-8b q4km (llama.cpp, ctx 4096) 6.3 GiB resident and +2 MiB during
a chat (resident = peak). A resident job gives the same bytes as a fresh process for
DreamShaper and TripoSG; TRELLIS varies equally in fresh processes (CUDA, raw faces
1,020,800-1,020,940 of ~1 M).

| Run | Total (4 assets) | Picture (warm) | Mesh (warm) | Loads | Chat |
| --- | --- | --- | --- | --- | --- |
| `orchestration-20261129T210155Z` (cold disk) | 686 s | 3 s | 80-142 s | DreamShaper 1, TripoSG 1 | sent during the first (cold-loading) mesh; never admitted, client gave up at 120 s |
| `orchestration-20261129T213329Z` (before the keep rule) | 798 s | 3 s | 79-141 s | DreamShaper 1, TripoSG **2** | waited 79 s for the running mesh, LLM load 41 s, client gave up at 120 s; a picture job then evicted TripoSG (reload, 210 s mesh) |
| `orchestration-20261129T214938Z` (final) | **666 s** | 3 s | 79-141 s | DreamShaper 1, TripoSG 1 | as above (79 s wait + 41 s LLM load, cancelled at 120 s); TripoSG kept |
| Game before (9 assets, `unity-20261129T161422Z`) | 251 s per asset | 35-79 s | 170-260 s | one per job | — |

Per warm asset the final run takes about 3 s + 80-140 s (mean of the three warm
meshes 102 s) against 251 s before; the first asset carries the one-time 34 s
DreamShaper and 117 s TripoSG loads. Pictures and meshes never overlapped: with the
4 GiB game reserve and 10 % margin the budget is 15.5 GiB at idle, and a running
TripoSG job's remaining workspace (12 - 4.8 GiB) plus a picture job's (4.0 - 2.3 GiB)
needs 8.9 GiB beside the 7.1 GiB the two resident workers hold, against 8.5 GiB
admissible. Peak GPU use was 14.9 GiB; available host RAM fell to 3.8 GiB (both
workers resident, TripoSG decimating), so a resident TRELLIS or a second 3D worker
beside Unity would not fit in RAM.

### Picture and mesh overlap (2026-11-29, `results/orchestration-20261129T223502Z`)

DreamShaper's descriptor now uses its measured VRAM (3.4 GiB peak, 2.2 GiB resident)
instead of measured-plus-headroom; admission applies the configured safety margin
once. TripoSG keeps 12 GiB, its worst measured case (12.2 GiB, chest). Result with the
same 4-pair batch: `image_mesh_overlap: true`. The lantern, potion and barrel pictures
ran while the chest mesh (including the 116 s TripoSG load) was running. Total 630.7 s
(157.7 s per asset) vs 666 s before. Once both workers are warm a picture takes ~3 s,
so overlap mainly saves the first picture's load time and helps more when pictures are
slow. The interactive chat again hit the Python client's 120 s limit (78 s waiting for
the running mesh, 42 s loading the LLM): still open.
