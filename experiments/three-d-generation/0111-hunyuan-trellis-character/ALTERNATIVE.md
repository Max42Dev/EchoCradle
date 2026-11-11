# Alternative mesh path: measured feasibility

## Research and source pins — 2026-10-11

[FishWoWater/hunyuan_trellis_fast](https://github.com/FishWoWater/hunyuan_trellis_fast),
`master` commit `a893cd54a721878c2abdb3134edcf864b028dda9`.
Hunyuan submodule: `1d0ee2f09fadda3bb7d56ec1c7adf26e9f82e3ca`.
**FishWoWater TRELLIS fork**, not stock upstream:
`b4f76ff4ed755c0f3ead437d4ac82c32b6277e5a` (implements skip_models).
Nested FlexiCubes: `f97beb0dd3c6c68f3ab5696b6dcaf9af69f0514e`.

Upstream 8-second/8-GB image-to-3D figures are publisher claims, **not L4 measurements**.
Our configured path uses mini-turbo geometry, Hunyuan mesh, TRELLIS Gaussian
appearance, fast bake and no hole filling. This replaces reconstruction/appearance,
not the reference generator or rig/motion models. The native texture original and
vertex-colour bridge are both available in the full debug folder when inference runs.

## Current provisioning status — 2026-10-11

The disk was expanded to 160 GiB; initial free space was 78.53 GiB. Administrator
token verification passed. Installed without elevation prompts or reboot:

- Visual Studio 2022 Build Tools at `C:/BuildTools`, MSVC 14.39.33519 (compiler
  19.39.33523), and Windows SDKs 22621/26100.
- CUDA 12.8 Update 1 compiler/runtime/development headers, `nvcc` 12.8.93.
  Existing NVIDIA driver was not replaced.
- Separate `cache/0111-workers/venv` using Python 3.11.16. A `.pth` exposes the
  baseline environment's packages read-only; new packages override them only in
  the hybrid environment. This environment depends on retaining the baseline.
- Torch 2.7.0+cu128 / torchvision 0.22.0+cu128 reused; NumPy pinned to 1.26.4.
- spconv-cu126 2.3.8 / cumm-cu126 0.7.11, Kaolin 0.18.0 matching Torch/cu128.
- Built DISO 0.1.4 and mip Gaussian rasterizer on Windows; nvdiffrast 0.3.3
  JIT compilation succeeded. Ninja, CMake and mesh-processing dependencies installed.
- Gradio 6.1.0 / gradio-client 2.0.1 installed only in the hybrid environment to
  resolve inherited hf-gradio constraints. `pip check`: no broken requirements.

Actual CUDA smoke tests passed: FlashAttention forward, spconv sparse convolution,
Kaolin mesh indexing, DISO dual marching cubes (266 vertices / 528 faces),
nvdiffrast triangle rasterization (32 covered pixels), and mip Gaussian rendering
(16x16, positive finite image, radius 4). This is not full model inference.
Free disk after installation: **60.94 GiB**. No existing models/results deleted.

Additional source pins, under the shared cache:

| Source | Revision |
| --- | --- |
| NVlabs/nvdiffrast | `729261dc64c4241ea36efda84fbf532cc8b425b8` |
| SarahWeiii/diso | `9792ad928ccb09bdec938779651ee03e395758a6` |
| autonomousvision/mip-splatting | `dda02ab5ecf45d6edb8c540d9bb65c7e451345a9` |
| EasternJournalist/utils3d | `9a4eb15e4021b67b12c460c7057d642626897ec8` |
| facebookresearch/dinov2 | `9c7e3245797cf7be5b5729445a4af1272bd610df` |

**Remaining license gate:** Hunyuan community terms exclude EU, UK and South Korea;
the user's eligibility has not been confirmed. DISO and mip rasterization are
non-commercial/research restricted. Root hybrid glue has no declared license;
do not execute it without permission. An independently implemented adapter over
licensed components is the proposed alternative. No weights were downloaded and
no restricted model inference was performed. Configuration approval flags remain false.

## Earlier machine blockers — superseded by provisioning above

- C: is the only mounted disk, 80 GiB total, **~5.6 GiB free after copying**.
  User reports more available disk; it is not yet visible in the mounted filesystem.
- NVIDIA L4 ~23 GiB VRAM, ~22 GiB free; GPU capacity looks plausible but unbenchmarked.
- Python 3.11 worker: Torch 2.7.0+cu128 and working FlashAttention 2.8.3.
- No installed MSVC C++ build tools, CUDA development toolkit (`nvcc`), cmake or ninja.
- hy3dgen, TRELLIS, spconv, nvdiffrast, kaolin, diso and rasterization extensions absent.
- WSL features disabled; current EC2 g6.xlarge is not on AWS's supported nested
  virtualization list. WSL2 is not an established route on this host; WSL1 lacks CUDA.

Native Windows is conditional, not proven: matching spconv and Kaolin Windows wheels
exist, but nvdiffrast/diso/mip-splatting extension compilation/kernel tests are required.
MSVC/Windows SDK and CUDA development-toolkit setup require user/admin intervention.
No elevation, model deletion or large downloads were attempted.

## Selective weights and disk planning

Required minimum weights (excluding sources/builds/environment): **6.355 GiB**:

| Weight | Bytes |
| --- | ---: |
| Mini-turbo checkpoint | 3,822,959,288 |
| Mini VAE checkpoint | 407,480,196 |
| TRELLIS Gaussian decoder | 171,450,952 |
| TRELLIS SLAT flow | 1,203,755,136 |
| DINOv2 vitl14_reg | 1,217,607,321 |

Pinned Hunyuan loader can download both ckpt and safetensors formats when unstaged:
avoid that duplicate ~10.295-GiB path by explicitly staging selected files.
Weights must stay in the shared EchoCradle model store; do not duplicate them here.
Plan ~20–25 GiB free for toolkit/build/model staging (allowance, not measured install).
Do not delete DreamShaper/SkinTokens/MoMask: this branch retains them. Deleting old
TripoSR alone frees ~1.56 GiB, insufficient for the backend plus build tools.

## Honest execution contract

`automatic.local.json` leaves new paths unset; preflight records blockers and exits
before model inference. Do not set platform/license approval booleans merely to
bypass checks. Hunyuan model/code terms, TRELLIS terms and the root repository's
unestablished license must be reviewed before shipping. Research-only until cleared.

The worker has seeded calls and local paths, but has **not** executed against the
hybrid backend. Axis mapping, textures, DINOv2 offline checkpoint availability,
triangle budget and SkinTokens anatomy compatibility require a real run. Existing
offline tests validate orchestration contracts, not hybrid quality or kernel support.

Next: establish eligibility/permission for the selected model terms and replace
unlicensed glue (or obtain its license). Then selectively provision weights,
validate the local loaders and run the **whole pipeline with numbered debug capture**.