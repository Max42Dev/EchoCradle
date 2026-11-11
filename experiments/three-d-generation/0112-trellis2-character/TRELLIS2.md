# TRELLIS.2 local backend contract

**No inference/full character run is claimed.** Improved geometry/appearance is a
hypothesis until an actual run and visual comparison. Low-VRAM mode does not
certify memory fit on this machine. Upstream documents Linux / ≥24 GB NVIDIA GPU;
native Windows support is unverified.

## Official API implementation

Pinned checkout: `75fbf0183001ed9876c8dbb35de6b68552ee08bd`.
Read APIs: `trellis2/pipelines/base.py`, `trellis2_image_to_3d.py`,
`trellis2/models/__init__.py`, `modules/image_feature_extractor.py`, official
`example.py` and `o-voxel/o_voxel/postprocess.py`.

The worker constructs six local models through official `models.from_pretrained`,
three official samplers from manifest args/params, both normalizations, and
`DinoV3FeatureExtractor` with its `model_name` replaced through ordinary config
by the local DINOv3 directory. The official pipeline constructor receives
`rembg_model=None`, `low_vram=True`, `default_pipeline_type="512"`. No pipeline
`from_pretrained`, monkeypatch, RMBG initialization, pinned-source edit or download.

Supplied RGBA requires nonempty alpha **>204**, fully transparent pixels and a
nondegenerate bbox, including after any downsampling. Save the actual official
preprocessed RGB image (black premultiplied background), then run exactly one
sample and seed with `pipeline_type="512", preprocess_image=False`.

Official `o_voxel.postprocess.to_glb` receives `vertices`, `faces`, `attrs` as
`attr_volume`, `coords`, `layout` as `attr_layout`, `voxel_size`, canonical AABB,
`decimation_target=30000`, `texture_size=1024`, `remesh=False`. Preserve native
`textured_mesh.glb` even if the rig gate fails. Finite vertices, valid indices,
nondegenerate faces and **1..30000 actual triangles** are enforced: upstream's
simplification target is not a guaranteed triangle count.

## Coordinates / texture bridge

Pinned postprocess explicitly maps source `(x,y,z)` to GLB `(x,z,-y)` for vertices
and normals and flips UV V. Native Y-up PBR GLB remains unchanged. Only the
SkinTokens copy applies the inverse `(x,y,z) → (x,-z,y)` to restore source Z-up,
and samples native textures to vertex colours. Later albedo baking is not
preservation of native PBR/metallic/roughness. Fine texture detail can be lost.
Blender's generic GLB import uses the existing -90° X correction for the Z-up rig
copy (`trellis2-z`), not native GLB (`gltf-y`). Synthetic coordinate tests do not
replace actual generated-character orientation/quality review.

## Provisioning contract

`automatic.local.json` uses future `cache/0112-workers/venv/Scripts/python.exe`,
`cache/0112-workers/TRELLIS.2`, shared `models/trellis2-character` and
`models/dinov3-character`. Paths can remain absent; preflight must stay blocked.
Keys: `trellis2_python`, `trellis2_checkout`, `trellis2_revision`, `trellis2_model`,
`dinov3_model`. No old backend license flags.

Local `pipeline.json` uses official `name` / `args` schema but exactly six local
`args.models` entries: `sparse_structure_flow_model`, `sparse_structure_decoder`,
`shape_slat_decoder`, `shape_slat_flow_model_512`, `tex_slat_decoder`,
`tex_slat_flow_model_512`. Values are checkpoint prefixes under that store, with
`.json` and `.safetensors` siblings, not remote names. Localize the official external
decoder `microsoft/TRELLIS-image-large/ckpts/ss_dec_conv3d_16l8_fp16` into this root.
Omit both 1024 flow entries. Retain official sampler args/params and 32-channel
normalization arrays. Extractor name is `DinoV3FeatureExtractor`; the worker overrides
only its local `model_name`. The manifest's unused RMBG entry is never instantiated.

DINOv3 requires legally obtained official ViT-L/16 `config.json` (`dinov3_vit`,
1024 hidden features), plus `model.safetensors` or every shard named in
`model.safetensors.index.json`. Safetensors payload extents detect truncated files
without loading huge weights; completeness checks are not provenance authentication.
User approval of gated terms is separate: set `dinov3_terms_accepted=true` only
after accepting them. No authentication bypass or credentials in config.

HEAD, tracked cleanliness and recursive submodule revision/cleanliness are checked.
`trellis2_platform_verified` stays false until actual CUDA operations execute.
Module discovery/imports do not prove native kernels. A separately generated
`trellis2_kernel_proof` JSON records `status: "passed"`, exact `revision`, absolute
`python`, `cuda_device`, `torch_version`, nonempty actual `commands`, and `kernels`
with `attention`, `flex_gemm`, `cumesh`, `nvdiffrast`, `o_voxel` all `"passed"`.
This is operator evidence, not cryptographic attestation. Do not copy test fixtures
or label imports as operations. Re-prove after environment/native/GPU/driver changes.

Mandatory `research_only=true`. TRELLIS.2 code/weights are MIT and replace the
region-restricted backend. DINOv3 has separate custom gated terms. Native NVIDIA
research components and other dependencies need exact-version license review.
Commercial clearance, including SkinTokens/MoMask, is **not established**.

## Run contract

`src/automatic_pipeline.py` accepts `--config automatic.local.json`,
`--spec character.pilot.json`, `--output` for a fresh directory. Both CLI and
direct `execute` preflight before stages, recording a blocked manifest and report.
Exit 2: provisioning blocked; 1: later failure; 0: structural candidate pass only.
Isolated `src/trellis2_preflight.py` accepts `--config` / `--output`. No path installs
packages or downloads models. Full successful runs retain numbered debug evidence;
blocked provisioning does not fabricate images or generated character stages.

## References

- [Pinned source](https://github.com/microsoft/TRELLIS.2/tree/75fbf0183001ed9876c8dbb35de6b68552ee08bd)
- [TRELLIS.2 model card / MIT](https://huggingface.co/microsoft/TRELLIS.2-4B)
- [Official manifest](https://huggingface.co/microsoft/TRELLIS.2-4B/blob/main/pipeline.json)
- [DINOv3 access / terms](https://huggingface.co/facebook/dinov3-vitl16-pretrain-lvd1689m)