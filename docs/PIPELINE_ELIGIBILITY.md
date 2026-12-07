# Existing text/speech pipeline eligibility audit

Reviewed **2026-10-25**. Scope: the exact inventory in
`orchestrator/orchestrator/catalog.json`, `runtimes.json`, `hosts/text.py`,
`hosts/speech.py`, `vad.py`, and the speech extra in `pyproject.toml`.

## Operational vs distribution eligibility

Since `0753f45` (2026-11-11), selection uses two separate gates on
`PipelineDescriptor`. This audit drives the second one only.

| Property | Meaning | Default inventory |
| --- | --- | --- |
| `eligible` | Operational: adapter available, no hard exclusion, resource cost known | Every shipped text, speech, cached visual-worker and CPU placeholder pipeline |
| `distribution_eligible` | `eligible` **and** this complete-stack audit cleared (`audit_reasons` empty) | None |

Resolution selects among operationally eligible pipelines. Audit findings do
not exclude a pipeline; they are carried into the resolved configuration as
warnings. Consequences:

- `{}`, blank or missing/default configuration **resolves** when the hardware
  fits. On a 22.5 GiB NVIDIA L4 (2026-11-28) it selected Granite 4.2 8B (CUDA),
  Kokoro, SenseVoice, DreamShaper-8, `placeholder-box:cpu` and
  `placeholder-motion:cpu`. Failures are resource or capability errors
  (`INSUFFICIENT_RESOURCES`, `UNSUPPORTED_CAPABILITY`); `NO_ELIGIBLE_PIPELINE`
  appears only when every candidate has an operational blocker.
- If no portfolio fits, resolution returns the one with the smallest normalized
  VRAM/RAM overrun plus an explicit warning; runtime admission still rechecks memory.
  Shared system memory is never credited as dedicated VRAM.
- Cached visual workers are selectable and rank above the placeholders. A missing
  visual deployment file only adds a warning, so `auto` can select a worker that
  then fails provisioning; pin `placeholder-*` pipelines (as
  `Unity/Assets/Data/OrchestratorGame.json` does) for a guaranteed CPU path.
- This is a **development posture**. The findings below are unchanged: no default
  stack is cleared for distribution, and no modality may be advertised as a
  cleared, shippable live capability until `distribution_eligible` is true.

## Project goal and models flagged for removal

Goal: every model the finished game uses is **open weight** (published weights
anyone may download and use) and freely available; the code need not be open
source. Models whose **own** licence fails that carry a `removal_flag` in
`orchestrator/catalog.json`. They stay selectable during development, and their
pipelines show a `Flagged for removal` warning. Remove each once the game
supports its alternative (all alternatives already exist in the catalog).
The Piper voice flags are provisional and still under review.

| Model | Problem | Alternative |
| --- | --- | --- |
| `piper-en-amy-low` | Voice data grant/provenance unproven (MIT covers only the engine) | `kokoro-en-v0_19` (Apache-2.0) |
| `piper-en-lessac-medium` | Voice derived from a research-only dataset | `kokoro-en-v0_19` (Apache-2.0) |


`qwen2.5-3b-instruct-q4km` is not flagged: its weights are public, and its
non-commercial Qwen Research License is acceptable while the game may be free.
Revisit it if the game ever earns money (ads, paid extras, store sales);
`granite-4.2-3b-q4km` (Apache-2.0) is the same-size alternative.

`sensevoice-small` is not flagged: its custom FunASR licence publishes the weights
and permits use, copying, modification and sharing with attribution, which meets
the open-weight goal. Other models declare Apache-2.0/MIT weights. The remaining audit items for them
(native runtime notices, CUDA DLL terms, GPL eSpeak source obligations, provenance
details) are distribution paperwork, not reasons to replace the model.

## Decision

**No complete existing product pipeline can be honestly cleared for distribution
by this audit.**
Several *primary weights* are cleared for EU/commercial use and were anonymously
accessible, but their actual deployed dependency stacks are not fully cleared or
fully bound to reviewed artifacts across every dependency. Text artifact binding
is now implemented; that does not complete the stack audit. This is not a statement that all these models
are unsuitable, nor that GPL or NVIDIA software cannot be used commercially.
No account, approval, or token should become a product setup requirement.

`pipeline_evidence.json` records the findings independently of the legacy
`shippable` flag. `PipelineCatalog.default()` attaches matching component evidence
and specific exclusions. Findings are bound to a SHA-256 of the inventory ID,
URL, required files, single-file flag and adapter parameters; changing any of
those inputs discards the inherited evidence. The catalog remains offline.
Even an approved primary component cannot clear `stack_complete` or missing
runtime/auxiliary evidence. Unknown or incomplete evidence fails closed.

### Primary models

All eight exact GGUF revision URLs and all existing speech download URLs returned
**anonymous HEAD 200** (following redirects). None of their payload bodies were
downloaded. Full revision URLs, observed sizes, API sources, publisher SHA-256s
where available, and explicit caveats are in the evidence JSON.

| Inventory entry | Finding | Complete pipeline |
|---|---|---|
| Qwen2.5 1.5B, 7B, 14B Q4_K_M | Original Apache-2.0 license texts reviewed; quantizer metadata declares same license | Excluded: deployment/runtime closure |
| **Qwen2.5 3B Q4_K_M** | **Inventory Apache-2.0 label is wrong. Qwen Research License 2(a): noncommercial only; 2(b): request commercial license** | Excluded: substantive license restriction, plus deployment blockers |
| Granite 4.2 3B / 8B Q4_K_M | Official original/GGUF cards declare Apache-2.0; original explicitly permits commercial use and links the license text | Excluded: deployment/runtime closure |
| Qwen3 8B Q4_K_M | Original Apache-2.0 license text and GGUF license metadata reviewed | Excluded: deployment/runtime closure |
| K2 Horizon 7B Q4_K_M | Official cards declare Apache-2.0; base/provenance and full attribution review not completed | Excluded: incomplete evidence, not a demonstrated EU ban |
| Whisper base.en, full precision | Upstream explicitly releases code **and weights** MIT; sherpa conversion source exists; exact published archive ID known | Excluded: shared runtime, VAD provenance, artifact binding |
| Kokoro English v0.19 | Current upstream weights Apache-2.0; existing cached archive has Apache license; exact v0.19 voice bank/data not completely traced | Excluded: voice/data provenance and linked runtime obligations |
| Piper Amy low | Card says dataset license “See URL”, points to mimic3, and says fine-tuned from Ryan | Excluded: no demonstrated exact voice grant/provenance; MIT engine label insufficient |
| Piper Lessac medium | Card links Blizzard/Lessac research dataset license with manual approval/password | Excluded: derived voice rights unresolved; public ONNX availability does not settle these rights |
| SenseVoice small | Current upstream declares custom FunASR model terms, not Apache-2.0; exact export applicability not established | Excluded: custom terms/provenance and shared runtime |
| Zipformer / 20M | Checkpoint anonymous access verified, not checkpoint-specific license provenance | Excluded: audit incomplete |
| Silero VAD helper | Upstream MIT; renamed sherpa artifact has an enforced publisher digest/size, but exact upstream model revision not established | Excluded as dependency until provenance and complete runtime evidence are established |

`eu_commercial: false` in an incomplete evidence record means **not cleared**,
not necessarily a prohibition. Training data is not automatically a required
runtime download. Lessac's dataset terms are a provenance warning, not a claim
that every player must obtain the dataset or that trained-model rights have
already been legally adjudicated. SenseVoice's current custom terms permit
use/copy/modify/share with attribution and include conduct-based termination;
this audit does not incorrectly call those current terms noncommercial.

## Text: actual llama.cpp binary dependency chain

`TextHost` uses local loopback HTTP and starts `llama-server` with `--jinja`.
`n_gpu_layers` defaults to **99** in the host. The unified orchestrator passes
**0** for CPU selections, the CUDA adapter's layer count otherwise, and the
selected pipeline's context limit (4096 or 8192). Direct host callers must supply
their own matching settings; the host does not resolve pipeline metadata itself.

A text model may declare a catalog `placement` profile (`orchestrator/placement.py`)
so that it can share VRAM and system RAM: non-expert weights, KV and compute
buffers stay on the GPU, and the routed MoE experts of the first `N` layers go
to RAM. Models without a profile stay fully on the GPU, as before. The model
gets one adaptive `:cuda` pipeline. Resolution reprices the selected row for
the device's AI VRAM budget: in staged mode that is the whole budget, in
resident mode it is what the other selections leave. Resolution also checks
the RAM that the split needs. The split is planned 0.5 GiB below that budget
(`PLACEMENT_HEADROOM_GIB`): the live budget drifts by MiBs, and exp. 0120 saw a
split planned for exactly 15.242 GiB never load again beside 15.235 GiB free.
Admission re-plans at every load: the resolved split is the upper bound; when
evicting idle models cannot make it fit, the load gets the VRAM free now (more
expert layers in RAM, slower) if RAM allows it, instead of waiting. `TextHost`
gets the budget admission chose (`vram_budget_gib`, initially
`adapter_options.vram_budget_gib`) and computes the same `N`. It launches with
`--fit off --n-cpu-moe N` and `--override-tensor <pattern>=CPU` for the
host-only tensors. It uses `--load-mode none` only when everything is on the
GPU; otherwise it keeps the default mmap, which lazily read host tables need.
These flags were verified against b11471 and are unchanged in b13007.

Both CPU and CUDA variants currently provision **the same** two archives:

| b13007 artifact | GitHub asset ID | Observed bytes |
|---|---:|---:|
| `llama-b13007-bin-win-cuda-12.4-x64.zip` | 836640705 | 375814085 |
| `cudart-llama-bin-win-cuda-12.4-x64.zip` | 836635920 | 391443627 |

The Git tag resolves to **`8f50b1db9a53059029f35bb6ae0084c01cee7b0b`** (2026-12-05;
Qwen4 support and its MTP fixes). The cudart archive is byte-identical to the one
audited for b11471, so its component findings carry over; the llama.cpp/LLVM
OpenMP closure findings were carried over from the b11471 audit, not re-derived.
Both archive API entries publish SHA-256 values (recorded verbatim in JSON),
and both anonymous HEADs returned 200. Those are publisher hashes, not locally
verified payloads. No download was performed to independently hash archives.

Reviewed source/license chain:

- [llama.cpp MIT license](https://raw.githubusercontent.com/ggml-org/llama.cpp/42b021b4dc42be573f1e1463528532fc8294c650/LICENSE).
- [Release build](https://raw.githubusercontent.com/ggml-org/llama.cpp/42b021b4dc42be573f1e1463528532fc8294c650/.github/workflows/release.yml)
  copies `cudart64_*.dll`, `cublas64_*.dll`, `cublasLt64_*.dll` into the CUDA archive.
- [Windows CUDA setup](https://raw.githubusercontent.com/ggml-org/llama.cpp/42b021b4dc42be573f1e1463528532fc8294c650/.github/actions/windows-setup-cuda/action.yml)
  pins CUDA runtime **12.4.127**, cuBLAS **12.4.5.8**. Compiler/toolkit build inputs
  are not thereby additional runtime downloads.
- [NVIDIA CUDA 12.4.1 EULA](https://docs.nvidia.com/cuda/archive/12.4.1/eula/index.html),
  distribution requirements and attachment A, lists runtime/BLAS redistribution
  rights **subject to conditions**. These DLLs are not MIT/Apache. Application
  functionality, license consistency and other distribution obligations need
  implementation/review; anonymous access does not waive them. This audit found
  no basis to call CUDA inherently EU-ineligible or to require a player account.
- [ggml build metadata](https://raw.githubusercontent.com/ggml-org/llama.cpp/42b021b4dc42be573f1e1463528532fc8294c650/ggml/src/CMakeLists.txt)
  identifies LLVM OpenMP **20.1.8**, whose
  [license](https://raw.githubusercontent.com/llvm/llvm-project/llvmorg-20.1.8/LICENSE.TXT)
  is Apache-2.0 with LLVM exceptions. Existing cached deployment includes
  `libomp.dll` and `LICENSE-LLVM-OpenMP`. Cache observation alone is not verified
  correspondence to the two publisher archive hashes.
- [Server link inputs](https://raw.githubusercontent.com/ggml-org/llama.cpp/42b021b4dc42be573f1e1463528532fc8294c650/tools/server/CMakeLists.txt)
  include cpp-httplib and embedded UI;
  [UI build](https://raw.githubusercontent.com/ggml-org/llama.cpp/42b021b4dc42be573f1e1463528532fc8294c650/tools/ui/CMakeLists.txt)
  can obtain prebuilt UI assets. The full bundled UI/vendor license and exact
  Windows PE-import closure was **not** completed here. Do not invent an SBOM.

### Implemented artifact binding (final integration, 2026-10-25)

All eight text descriptors in `catalog.json` now use the audited immutable Hugging
Face revision URLs, with `revision`, publisher `sha256` and exact published
`size_bytes`. `ModelStore` streams SHA-256 and byte-count checks before publication;
a supplied size/digest mismatch rejects the download and removes its partial file.
Exact byte counts, not rounded `size_gb` estimates, drive download accounting.

`runtimes.json` supplies aligned `archive_sha256` and `archive_size_bytes` for both
b13007 ZIPs. `RuntimeAssets` passes each pair to the same verifying downloader and
publishes the managed runtime only after both archives and required executable
checks succeed. Optional installed-size metadata is also enforced when supplied.
Speech descriptors carry published sizes and available hashes, but several older
STT archives still have no publisher digest; do not treat size checking as a hash.

These fixes remove the floating-text-URL and absent-downloader-enforcement claims
for the packaged text/runtime artifacts. They are not a full binary audit, proof
that historical extracted caches match publisher archives, or universal digest
coverage. Archived source payloads are discarded after extraction, so readiness
cannot rehash those archives; single-file model readiness checks supplied hashes.
CPU mode still uses the CUDA deployment and does not remove its license obligations.
A separately audited CPU deployment would be a different stack.

## Speech: sherpa is not a blanket Apache-only dependency

The speech extra is `sherpa-onnx>=1.13.8`, `numpy>=1.26`,
`sounddevice>=0.5`. It is neither an exact lock nor an orchestrator runtime
installer. `_require_sherpa()` asks for an external pip install if missing.
Existing hosts select CPU providers. The reviewed environment has sherpa 1.13.8,
but that does not pin what future product installs will receive.

[PyPI metadata](https://pypi.org/pypi/sherpa-onnx/1.13.8/json) says sherpa 1.13.8
requires **`sherpa-onnx-core==1.13.8`**. Both CPython 3.13 Windows x64 wrapper and
core wheel anonymous HEADs returned 200. Published SHA-256s are in JSON. No
wheel was downloaded or installed. The existing installed core RECORD identifies
`onnxruntime.dll`, `sherpa-onnx-c-api.dll`, `sherpa-onnx-cxx-api.dll`; the observed
core dist-info did not provide a full transitive license bundle.

Source tag v1.13.8 resolves to
**`11afbd009a7f8c08f4bcf2fc1b265d0df4670fbf`**:

1. [Windows wheel workflow](https://raw.githubusercontent.com/k2-fsa/sherpa-onnx/11afbd009a7f8c08f4bcf2fc1b265d0df4670fbf/.github/workflows/build-wheels-win-x64.yaml)
   explicitly builds `SHERPA_ONNX_ENABLE_TTS=ON`.
2. [eSpeak recipe](https://raw.githubusercontent.com/k2-fsa/sherpa-onnx/11afbd009a7f8c08f4bcf2fc1b265d0df4670fbf/cmake/espeak-ng-for-piper.cmake)
   pins fork revision **`ed530aa113046142eb5115cf2fc9157854d0ffe1`**, forces
   shared-library building off for this dependency.
3. That fork's [COPYING](https://raw.githubusercontent.com/csukuangfj/espeak-ng/ed530aa113046142eb5115cf2fc9157854d0ffe1/COPYING)
   is GPLv3; its [README](https://raw.githubusercontent.com/csukuangfj/espeak-ng/ed530aa113046142eb5115cf2fc9157854d0ffe1/README.md)
   specifies **GPL-3.0-or-later**.
4. [Piper-phonemize recipe](https://raw.githubusercontent.com/k2-fsa/sherpa-onnx/11afbd009a7f8c08f4bcf2fc1b265d0df4670fbf/cmake/piper-phonemize.cmake)
   pins **`f3ff95afc03640bc1399e113e83361192a2fafb4`**, also builds it static.
   Root `LICENSE` request returned 404: no blanket MIT inference for this fork.
5. [Core linking](https://raw.githubusercontent.com/k2-fsa/sherpa-onnx/11afbd009a7f8c08f4bcf2fc1b265d0df4670fbf/sherpa-onnx/csrc/CMakeLists.txt)
   links `piper_phonemize` when TTS is enabled. This is **not** merely invoking
   a separately distributed eSpeak executable. `TtsHost` uses a linked Python
   library and model `espeak-ng-data` directly.
6. [Windows ONNX Runtime recipe](https://raw.githubusercontent.com/k2-fsa/sherpa-onnx/11afbd009a7f8c08f4bcf2fc1b265d0df4670fbf/cmake/onnxruntime-win-x64.cmake)
   references 1.28.2 custom runtime archives. Recipe metadata is not proof that
   an installed wheel contains those exact bytes or a full vendored license SBOM.

**GPL permits EU and commercial distribution.** It requires compliance, including
applicable corresponding source, notices and rights for recipients. A genuinely
separate process/binary can provide a different distribution boundary, but calling
something a “separate binary” does not erase statically linked code or establish
that the present proprietary game/Python combination is cleared. Decide and
implement that boundary and source delivery before setting stack approval.
Whisper-only selection uses the same TTS-enabled runtime, so it cannot simply
inherit an “Apache runtime + MIT weights” approval. A speech worker or separately
audited TTS-disabled STT build would be a new deployment to audit, not proof for
the current one.

Remaining exact speech closure includes NumPy's native libraries, sounddevice and
PortAudio, CFFI/libffi/pycparser, pybind11, kaldi-native-fbank,
kaldi-decoder/OpenFST, simple-sentencepiece and other actual linked inputs. Their
exact selected revisions, binary correspondence and notices were not all verified.
Kokoro/Piper also need voice bank, token and eSpeak data provenance; no existing
configured TTS entry is a demonstrated non-eSpeak route.

## Reproduction and evidence interpretation

- Hugging Face revision lookup: `https://huggingface.co/api/models/{owner}/{repo}`.
  The `sha` field supplies the exact revision; `gated: false` is only preliminary
  metadata, not access proof. Anonymous HEAD the exact revision resolve URL too.
- File hash/size lookup:
  `https://huggingface.co/api/models/{owner}/{repo}/tree/{sha}`. Recorded
  `lfs.oid` values are published SHA-256s; no weight body was fetched.
- GitHub runtime lookup:
  [b13007 release](https://api.github.com/repos/ggml-org/llama.cpp/releases/tags/b13007)
  and [tag ref](https://api.github.com/repos/ggml-org/llama.cpp/git/ref/tags/b13007).
- Speech artifact lookup:
  [ASR release](https://api.github.com/repos/k2-fsa/sherpa-onnx/releases/tags/asr-models),
  [TTS release](https://api.github.com/repos/k2-fsa/sherpa-onnx/releases/tags/tts-models),
  or `/repos/k2-fsa/sherpa-onnx/releases/assets/{id}`. Release tags such as
  `asr-models` are mutable inventories. An asset ID is a recorded identity, not
  automatically a cryptographic pin. Older assets have `digest: null`; this
  audit deliberately does not fabricate a hash for them.
- License requests were GETs to small raw license/card/build files. Links in
  `pipeline_evidence.json` identify the exact reviewed revisions. Standard
  [Apache license text](https://www.apache.org/licenses/LICENSE-2.0.txt) was also
  retrieved for card declarations. Anonymous artifact access is a dated
  observation, not a guarantee of future availability.
- Existing cache license/RECORD files were read locally; no inference library
  was imported. No weights, wheels, model archives, SDKs or packages were
  downloaded, installed or executed for the audit. All inference remains local.
- Observed SenseVoice archive size is **1,047,870,769 bytes**, substantially
  above the inventory's 0.229 GiB estimate. Whisper's observed archive size is
  **208,576,005 bytes**. Download sizes are not RAM or VRAM peaks.

## What is needed for functioning eligible defaults

1. For text, retain the implemented immutable URL, publisher digest and exact-size
  enforcement; finish native/vendor/UI notice/import closure and deliver required
  notices and CUDA terms. Artifact binding alone does not approve the deployment.
2. For speech, select an exact automatically provisionable runtime stack and
   implement an approved GPL/source distribution boundary (or an audited build
   without that dependency for STT). Finish auxiliary/voice-data provenance.
3. Preserve honest resource metadata: current legacy peaks remain explicitly
   provisional; unknown resident costs remain `None`. Do not invent a measured
   resident profile or stage peaks. Product-license evidence is separate from
   resource measurement and functional validation.
4. Preserve unified text placement/context wiring and audit runtime/config
  overrides as new stacks. Operator metadata is not an eligibility bypass.
5. Keep the evidence in distributions: `pyproject.toml` now packages
  `pipeline_evidence.json` alongside `catalog.json` and `runtimes.json`. Missing
  evidence deliberately fails closed.

Every default descriptor still has `stack_complete=False` and concrete audit
reasons, so none is `distribution_eligible`. Default resolution runs these stacks
for development (see [operational vs distribution eligibility](#operational-vs-distribution-eligibility))
but must not report them as cleared until the remaining blockers are resolved.