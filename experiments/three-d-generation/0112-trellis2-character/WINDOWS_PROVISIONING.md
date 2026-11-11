# Windows provisioning — 2026-10-11

Dedicated environment: `%LOCALAPPDATA%/EchoCradle/cache/0112-workers/venv`.
It reuses 0111/0110 packages through a read-only `.pth`; retain those environments.
Torch 2.7.0+cu128, MSVC 14.39, CUDA 12.8.93, L4 architecture 8.9; build jobs limited to 2.
Installed Windows Triton candidate: `triton-windows==3.3.1.post21`.

Pinned sources:

| Source | Revision |
| --- | --- |
| microsoft/TRELLIS.2 | `75fbf0183001ed9876c8dbb35de6b68552ee08bd` |
| JeffreyXiang/CuMesh | `12289e1062f0603f2f0d0771b02e1395d247f26f` |
| JeffreyXiang/FlexGEMM | `6dd94a859c26ee8246888502eada3dd8ad85532e` |

Initial build: CuMesh wheel built, FlexGEMM/O-Voxel failed. Separate
`FlexGEMM-windows` and `o-voxel-windows` build copies preserve official checkout
cleanliness. Narrow adaptations (not changes to model generation algorithms):

- FlexGEMM `sparse_neighbor_map.cu`: change the dependent call
  `expanded_keys.data_ptr<T>()` to `expanded_keys.template data_ptr<T>()`.
- O-Voxel `flexible_dual_grid.cpp`: replace nonstandard double literal suffixes
  `1e-6d` / `0.0d` with standard double literals `1e-6` / `0.0`.
- O-Voxel setup: Windows C++ flags `/O2 /std:c++17 /EHsc`, retain CUDA flags.
- O-Voxel `filter_neighbor.cpp` and `filter_parent.cpp`: explicitly convert
  unsigned `size_t` tensor dimensions to `int64_t` in `torch::zeros` calls,
  fixing MSVC's rejected narrowing conversions.

CuMesh and adapted FlexGEMM wheels built successfully. O-Voxel encountered the
additional dimension errors above; the adapted rebuild is in progress. No
platform verification flag has been enabled.

Build success/import success is not native kernel validation. Keep
`trellis2_platform_verified=false` until actual attention, FlexGEMM, CuMesh,
O-Voxel and texture rasterization operations pass in this environment.

## External access blocker

The exact required DINOv3 model is
`facebook/dinov3-vitl16-pretrain-lvd1689m`, revision
`ea8dc2863c51be0a264bab82070e3e8836b02d51`.
An unauthenticated request for its pinned config returned **HTTP 401**.
Request access and accept terms at:
https://huggingface.co/facebook/dinov3-vitl16-pretrain-lvd1689m

Authenticate directly using the account approved for this repository, or stage
legally obtained `config.json`, `model.safetensors`, license and provenance in
the configured shared `models/dinov3-character` directory. Never paste tokens
into chat or put them in experiment configuration. Approval remains unconfirmed;
do not set `dinov3_terms_accepted` merely to bypass this gate.

No new model weights downloaded. Planned 512-only weights are about 10.255 GiB
including DINOv3 and external sparse decoder, not environment/build disk space.
No generated TRELLIS.2 mesh or whole character debug run exists yet.