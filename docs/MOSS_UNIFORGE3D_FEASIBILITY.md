# MOSS-Image → UniForge3D feasibility

**Checked:** 2026-10-24, against the publishers' current repositories and model metadata.
**Decision:** Technically plausible as a research experiment, but **not eligible for EchoCradle's commercial, EU-compatible, anonymously downloadable product pipeline** as released.

No models were downloaded or installed. Download-access checks used anonymous HTTP HEAD requests, not checkpoint downloads. No inference or quality benchmark was run.

## 1. Does the idea work technically?

The proposed interface is compatible:

1. Describe one character and define four nonoverlapping regions in a single MOSS layout JSON.
2. Ask for the same character from front, rear, left, and right, with a consistent neutral A-pose, scale, clothing, lighting, and plain background.
3. Generate **one four-panel sheet**, then crop it into four separate images. Do not send the whole sheet to the reconstruction model as one image.
4. Supply those four images to UniForge3D, which explicitly accepts sparse, unposed multiview inputs in a per-object folder.
5. Inspect the reconstructed geometry and texture, then separately run rigging, skinning, animation retargeting, and export.

MOSS-Image supports object placement through bounding-box layout prompts. A small drawing interface could translate four rectangles into that JSON; it would be an input authoring tool, not a new trained capability.

**The important limitation:** bounding boxes control composition, not 3D identity or camera calibration. The released MOSS text/layout interface is not documented as a dedicated, geometry-consistent multiview generator. Its user guide describes reference-based generation as a capability enabled by further post-training, rather than a guarantee of the current text-to-image release.

Generating all views together is a sensible consistency hypothesis, not proof that the views agree. Four independent generations are riskier; using the same seed does not lock identity across changed camera prompts. Expect mismatched accessories, left/right swaps, different body proportions, or invented back details. UniForge3D can infer missing information, but cannot make contradictory evidence reliably correct.

For the first test, use simple symmetric clothing and no weapons, cape, translucent surfaces, or fine ornaments. Keep hands and legs separated. Require visual approval of all four crops before reconstruction. Pure side views can be difficult; front/rear plus oblique views are worth comparing rather than assuming cardinal views are optimal.

## 2. Licensing and automatic download checks

| Component | Published terms / access | Assessment |
|---|---|---|
| MOSS-Image-SFT code and official model release | Apache-2.0; model repository is ungated. Anonymous HEAD returned HTTP 200 for a diffusion shard, text-encoder shard, and VAE. | Suitable candidate for commercial/EU use under the published release terms, with applicable notices and redistribution obligations. No EU exclusion found in those terms. |
| MOSS included components | Official configuration identifies a Qwen3.5 encoder and FLUX.2-style VAE. The complete MOSS checkpoint is published as Apache-2.0. Qwen3.5-9B is also Apache-2.0. | Use the exact released bundle; a component architecture name alone does not establish the license of arbitrary replacement weights. |
| UniForge3D original source | MIT. | Source license alone is **not** permission to use its weights commercially. |
| UniForge3D released weights | Model card: **CC BY-NC 4.0**. Repository explicitly states its VGGT-derived checkpoints retain VGGT's noncommercial terms. Main repository ungated; tested checkpoint returned HTTP 200 anonymously. | **Commercial blocker**, including a development experiment undertaken for a commercial product. Do not assume unpublished outputs or local execution exempt that use. Obtain appropriate permission or different weights. |
| Required DINOv3 `facebook/dinov3-vitl16-pretrain-lvd1689m` | Explicitly referenced in UniForge3D's default configuration. Hugging Face reports manual gating; anonymous checkpoint HEAD returned **HTTP 401 / GatedRepo**. Custom license. | **Automatic-download blocker** under the project's no-account/no-approval rule. Not resolved by the developer obtaining access personally. |
| Default background remover `briaai/RMBG-2.0` | Gated; anonymous checkpoint HEAD returned **HTTP 401 / GatedRepo**. UniForge3D's README says commercial use requires separate authorization. | Additional access and commercial-license blocker. Replacing this alone does not fix the VGGT-derived weights or DINOv3. |
| TRELLIS components | Referenced TRELLIS model repositories advertise MIT. | Their permissive license does not override the restrictions of the complete UniForge stack. |

The NC restriction is not an EU-specific exclusion: it blocks the intended commercial use generally. DINOv3 gating is independently disqualifying even if noncommercial use were acceptable. No offshore inference or manual acceptance workaround is proposed.

Because the stack already fails mandatory eligibility checks, it has **not** been cleared transitively for deployment. CUDA/native dependencies, all third-party notices, and the rigging/motion stack would still need exact-version review if the principal blockers were ever resolved. This is technical license screening, not a legal opinion.

## 3. Model download sizes

Sizes below are **decimal GB of published files**, not VRAM requirements. These are selected inference artifacts, not whole-repository downloads with duplicate formats.

| Model / component | Approximate download |
|---|---:|
| Official MOSS-Image-SFT diffusion transformer, approximately 5B backbone | 10.16 GB |
| Included MOSS text-encoder shards | 16.79 GB |
| Included MOSS VAE | 0.25 GB |
| **Official MOSS-Image-SFT complete repository** | **27.23 GB** |
| Comfy-Org MOSS SFT INT8 diffusion model | 5.41 GB |
| Comfy-Org INT8 Qwen3.5 text encoder | 9.75 GB |
| Comfy-Org small FLUX.2 VAE | 0.25 GB |
| **Selected Comfy INT8 combination** | **15.41 GB** |
| **UniForge3D published repository** | **26.96 GB** |
| Additional referenced TRELLIS structure flow, shape/texture decoders, and older TRELLIS structure decoder | 4.63 GB |
| Required DINOv3 checkpoint | 1.21 GB |
| Default RMBG checkpoint, one safetensors copy | 0.88 GB |
| **Approximate default UniForge model stack** | **33.68 GB** |

The UniForge repository already includes VGGT-derived checkpoints; adding a separate complete VGGT repository to this total would double-count an unnecessary download. Its repository includes both shape512 and shape1024 denoisers, adapters, texture weights, and two VGGT-related files. The additional TRELLIS decoder files are counted once despite repeated references in the configuration.

**Combined selected model footprint:** approximately **60.9 GB** with official MOSS, or **49.1 GB** with the Comfy INT8 combination, before Python environments, PyTorch/CUDA libraries, native builds, caches, generated meshes, textures, and debug renders. The 15.41 GB INT8 combination is a published option, not a locally validated quality/performance result. Other quantized encoders exist, but require a separate compatibility and quality check.

### GPU and Windows implications

- MOSS offers component CPU offload and slower sequential offload. Its 27.23 GB download does not imply a 27.23 GB minimum GPU; conversely, fitting weights is not enough to account for activations and working buffers.
- UniForge defaults to a low-VRAM mode in its inference script. Its public README does not supply a validated minimum VRAM figure. Do not treat the minimum for TRELLIS alone as a measured minimum for four-view UniForge.
- Run the image and 3D stages sequentially and release GPU allocations between stages.
- UniForge's published installation is Bash/Conda/CUDA with compiled FlashAttention, nvdiffrast, CuMesh, FlexGEMM, and o-voxel dependencies. Native Windows support is not established by that recipe; Linux/WSL2 would be a more realistic initial engineering target, not a promise of turnkey support.
- A 2×2 sheet at 1024×1024 provides roughly 512×512 per view before margins. Higher sheet resolution improves per-view detail but increases image-stage memory and time. Upscaling cannot recover true geometric evidence that was never generated.

## 4. How an experiment would preserve the existing review workflow

The existing `0110-text-to-animated-character` experiment already has the relevant pattern: DreamShaper → TripoSR → SkinTokens → Blender, with numbered debug outputs and animation checks. A future eligible multiview variant could retain the downstream checks and add:

1. Layout preview, prompt JSON, seeds, versions, and four-panel image.
2. Four cropped views and masks; approve identity, pose, silhouette, and left/right consistency.
3. Raw mesh turntable, including untextured geometry to avoid hiding defects under texture.
4. Textured turntable and UV inspection.
5. Rig and skin-weight inspection.
6. Existing animation/deformation checks and final Unity-oriented export.

UniForge creates a 3D asset; it does **not** replace rigging or generate the requested animation clips. A visually better static reconstruction can still have fused limbs or unsuitable topology for animation.

To measure the benefit of extra views rather than a change of character, compare UniForge using one crop against the same model using all four crops, with fixed settings and recorded seeds. Compare the resulting asset against the existing TripoSR baseline separately. This experimental design is conditional on resolving licensing/access first.

## 5. Opinion and recommendation

**The idea is worth investigating; the exact proposed stack is not worth provisioning for EchoCradle under current terms.**

MOSS layout-controlled character sheets are a useful, separable experiment. The first question should be whether its four views actually describe the same reconstructable character. Test that before investing in a large 3D stack. A successful sheet would not by itself validate UniForge or animation readiness.

UniForge is well matched to sparse multiview reconstruction technically, but its noncommercial weights, gated DINOv3, and gated/default commercially restricted background remover conflict with mandatory project requirements. Keep it out of the production candidate list unless all of those are resolved. Replacing only background removal or relying on the MIT source license is insufficient.

**Recommended next step:** a small MOSS-only four-view consistency experiment, retaining numbered visual checkpoints. Select an alternative multiview reconstruction backend only after verifying its complete commercial/EU license and anonymous-download dependency chain. No new 3D backend is asserted to be cleared by this report.

## Primary sources

- MOSS code, layout interface, offload options: https://github.com/OpenMOSS/MOSS-Image
- MOSS user guide: https://github.com/OpenMOSS/MOSS-Image/blob/main/USERGUIDE.md
- Official MOSS model and Apache license: https://huggingface.co/OpenMOSS-Team/MOSS-Image-SFT
- Comfy-format and quantized files: https://huggingface.co/Comfy-Org/MOSS-Image/tree/main
- UniForge source, installation, and explicit license distinctions: https://github.com/xibushu/UniForge3D
- UniForge weights and noncommercial model card: https://huggingface.co/xibushu/UniForge3D
- Exact dependency configuration: https://github.com/xibushu/UniForge3D/blob/main/uniforge3d/configs/pipeline.json
- DINOv3 dependency: https://huggingface.co/facebook/dinov3-vitl16-pretrain-lvd1689m
- Background remover: https://huggingface.co/briaai/RMBG-2.0
- VGGT upstream: https://huggingface.co/facebook/VGGT-1B
- TRELLIS.2 weights: https://huggingface.co/microsoft/TRELLIS.2-4B
- TRELLIS structure decoder source: https://huggingface.co/microsoft/TRELLIS-image-large