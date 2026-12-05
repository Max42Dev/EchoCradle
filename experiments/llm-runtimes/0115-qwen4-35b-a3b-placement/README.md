# 0115 — Qwen4-35B-A3B placement on the L4 (measured)

**Status:** done
**Date:** 2026-12-05
**Author:** agent

## Question

What are the real VRAM/RAM costs of Unsloth Qwen4-35B-A3B UD-Q4_K_XL under
llama.cpp b13007 when its routed experts are split between the L4 and system
RAM, so the catalog `placement` estimates can be replaced — and does the model
work for the orchestrator's request shapes (reasoning off/high, tools,
JSON schema, images)?

## Hypothesis

The catalog estimates (gpu_base 4.5 GiB, 0.51 GiB/expert layer, 1.5 GiB host,
1.0 GiB n-gram working set, 0.03 GiB KV per 1k tokens) are conservative; the
split chosen for a 15.38 GiB budget (N=19) loads and runs at interactive speed.

## Setup

- **OS:** Windows Server 2022 Datacenter (20348), WDDM driver 596.86
- **Hardware:** NVIDIA L4 23 034 MiB (~0.7 GiB used by the desktop), AMD EPYC
  7R13 4 cores / 8 threads, 31.5 GiB RAM (~25.6 GiB available), 14 GiB pagefile
- **Runtime:** llama.cpp b13007 (commit 8f50b1db9, CUDA 12.4 build),
  `%LOCALAPPDATA%\EchoCradle\models\runtime-llama.cpp-b13007-win-cuda-12.4-x64`.
  llama-server picked 4 threads (physical cores) and Flash Attention `auto` -> on.
- **Model:** `qwen4-35b-a3b-ud-q4kxl` (Unsloth UD-Q4_K_XL, Apache-2.0),
  split 1 24.72 GB, split 2 11.52 GB (n-gram table only), `mmproj-F16.gguf` 0.90 GB.
- **Regression model:** `granite-4.2-8b-q4km` (single GGUF).
- Python: repo venv, stdlib only (urllib, ctypes).

## How to run

From this folder (`experiments/llm-runtimes/0115-qwen4-35b-a3b-placement`);
results land in `results/` (not committed). Every script kills its llama-server
on exit, including on errors.

```powershell
$py = "..\..\..\.venv\Scripts\python.exe"
$d  = "$env:LOCALAPPDATA\EchoCradle\models\qwen4-35b-a3b-ud-q4kxl\UD-Q4_K_XL"
# 1. GGUF tensor table -> exact bytes per expert layer
& $py src\gguf_tensors.py "$d\Qwen4-35B-A3B-UD-Q4_K_XL-00001-of-00002.gguf" --json results\split1_tensors.json
& $py src\gguf_tensors.py "$d\Qwen4-35B-A3B-UD-Q4_K_XL-00002-of-00002.gguf" --tensors
# 2./3. every expert on the CPU at 16k / 64k / 128k / 256k context (+ reasoning-control probe)
& $py src\run_config.py --name base_n40_c16k --ncmoe 40 --ctx 16384 --probe
& $py src\run_config.py --name base_n40_c131072 --ncmoe 40 --ctx 131072
# 4. orchestrator split + neighbours; functional checks
& $py src\run_config.py --name split_n18 --ncmoe 18 --bench --checks
& $py src\run_config.py --name split_n18_trim --ncmoe 18 --bench --trim --json2
& $py src\run_config.py --name split_n14 --ncmoe 14 --bench --trim -- --cache-ram 1024 --ctx-checkpoints 8
& $py src\run_config.py --name split_n22 --ncmoe 22 --bench --trim -- --cache-ram 1024 --ctx-checkpoints 8
& $py src\run_config.py --name split_n18_loadnone2 --ncmoe 18 --bench -- --load-mode none --cache-ram 1024 --ctx-checkpoints 8
& $py src\ple_ws.py --ncmoe 18                     # resident pages per backing file vs tokens
& $py src\run_config.py --name vision_n18 --ncmoe 18 --mmproj --vision
& $py src\run_config.py --name mtp_n18 --ncmoe 18 --bench --mtp -- --spec-type draft-mtp --spec-draft-n-max 3
# 6. Granite regression (full GPU, --load-mode none)
& $py src\run_config.py --name granite_b13007 --model granite --ctx 8192 --granite --bench
# planner check with the measured numbers (run from orchestrator/)
cd ..\..\..\orchestrator; ..\.venv\Scripts\python.exe ..\experiments\llm-runtimes\0115-qwen4-35b-a3b-placement\src\plan.py 3.21 2.0
```

`run_config.py` launches exactly the orchestrator command line
(`-ngl 99 -c <ctx> -np 1 --reasoning-format deepseek --host 127.0.0.1 --jinja --fit off
--n-cpu-moe N --override-tensor per_layer_token_embd=CPU`) plus `-lv 4` so the
buffer sizes are logged. VRAM = `nvidia-smi memory.used` minus the idle value
(per-process VRAM is not reported under WDDM). RAM = drop of
`GlobalMemoryStatusEx.ullAvailPhys` (= `\Memory\Available MBytes`), process
private bytes / working set (GetProcessMemoryInfo), and — in `ple_ws.py` — the
working set split per backing file (QueryWorkingSet + VirtualQueryEx +
GetMappedFileNameW, `src/ws_breakdown.py`).

## Results

### 1. GGUF tensor bytes (exact, from the tensor table)

`block_count` is **41**: blocks 0–39 are the model, block 40 is the MTP
(next-token) head, which llama.cpp skips (`model has unused tensor blk.40.* --
ignoring`) unless `--spec-type draft-mtp` is used.

| Layers | gate / up / down types | Routed-expert bytes per layer |
| --- | --- | --- |
| 0–15 | Q4_K / Q4_K / Q5_K | 486 539 264 B = **0.4531 GiB** |
| 16–23 | Q4_K / Q4_K / Q6_K | 522 190 848 B = **0.4863 GiB** |
| 24–39 | Q5_K / Q5_K / Q6_K | 589 299 712 B = **0.5488 GiB** |
| 40 (MTP) | Q5_K ×3 | 553 648 128 B = 0.5156 GiB (unused without MTP) |

- Experts of layers 0–39: 21 390 950 400 B = **19.92 GiB** (llama.cpp:
  `CPU_Mapped model buffer size = 20400.00 MiB` at N=40). No separate
  `gate_up` merged tensors; no CPU repack buffer is created.
- Non-expert tensors in split 1: 2.574 GiB, of which `token_embd` 0.266 GiB
  (stays on the CPU, `CPU_Mapped 272.81 MiB`) and `output.weight` 0.389 GiB.
  GPU part at N=40: `CUDA0 model buffer size = 2324.32 MiB`.
- Split 2: one tensor, `per_layer_token_embd.weight` IQ4_NL [128, 160 003 584]
  = 11 520 258 048 B = **10.73 GiB**; logged as `lazy read enabled` (b13007
  `--lazy-mode auto` = on for tensors > 4 GiB).

### 2. gpu_base (every routed expert in RAM, n_ctx 16384)

| Buffer (log) | MiB |
| --- | --- |
| CUDA0 model | 2324.32 |
| CUDA0 KV (10 full-attention layers, f16) | 320.00 |
| CUDA0 KV (sparse-attention indexer) | 80.00 |
| CUDA0 RS (linear-attention state, 40 layers) | 63.09 |
| CUDA0 compute | 284.89 |
| **sum** | **3072** |
| **nvidia-smi delta** | **3283 (3.21 GiB)** — CUDA context ≈ 0.21 GiB |

Prediction check (`3.21 + experts of layers N..39`) against nvidia-smi:
N=22 12.96 vs **12.965**; N=18 14.91 vs **14.903**; N=14 16.79 vs **16.75**
measured. The model is linear in the per-layer list to ±0.04 GiB.

### 3. KV cost per context (N=40)

| n_ctx | KV + idx KV | compute | nvidia-smi delta |
| --- | --- | --- | --- |
| 16 384 | 400 MiB | 285 MiB | 3.206 GiB |
| 65 536 | 1600 MiB | 446 MiB | 4.530 GiB |
| 131 072 | 3200 MiB | 463 MiB | 6.117 GiB |
| 262 144 | 6400 MiB | 672 MiB | 9.452 GiB |

KV alone is 25 MiB per 1k tokens (only 10 of 40 layers have a KV cache, 2 KV
heads × 256 dims, plus the indexer); with compute-buffer growth the measured
slope is **0.026–0.028 GiB per 1k tokens** (0.0276 for 16k→64k, 0.0260 for
16k→128k and 128k→256k). 256k loads and answers fine.

### 4. Host RAM — what is real

- **Private bytes are not RAM here.** Under WDDM, device allocations are charged
  to the process commit: private bytes ≈ VRAM delta + 1.2 GiB in every run
  (N=40: 4.40 vs 3.21; N=18: 16.12 vs 14.90; Granite: 7.02 vs 6.32), but the
  resident private memory after load is only **0.33 GiB** (+0.21 GiB DLL
  images) per `ws_breakdown`. It does count against the commit limit
  (RAM + pagefile ≈ 45 GiB).
- **mmap "double-up":** with the default mmap load the GPU-copied weights stay
  in the working set as clean file pages: N=18 after load WS 15.16 GiB =
  14.62 GiB of split 1 + 0.33 private + 0.21 images; Available dropped by
  15.2 GiB. One `EmptyWorkingSet` call brings the Available drop to **0.43 GiB**;
  in the untrimmed run Available fell to **0.47 GiB** during the checks
  (Windows only trims under pressure). Nothing failed, but the game would see
  a full RAM.
- **CPU experts:** all touched within the first few thousand tokens (split-1
  resident 8.04 GiB after 13k tokens, 8.23 GiB at 103k for N=18 = the 8.22 GiB
  of layers 0–17), so charging them in full is right.
- **Prompt cache:** `--cache-ram` defaults to **8192 MiB** and fills: resident
  private memory grew ~1.3 GiB per 12k prompt tokens and plateaued at
  **8.47 GiB** after ~80k tokens. With `--cache-ram 1024 --ctx-checkpoints 8`
  growth was 1.55 GiB over the bench. Each saved state is 63–128 MiB here
  (the 63 MiB recurrent state per checkpoint).
- **n-gram table working set** (split-2 resident pages, N=18, varied text from
  `docs/` + `ideas/`): 0.56 GiB @13k tokens, 1.00 @23.5k, 1.38 @34k,
  1.79 @46k, 2.16 @58.5k, 2.55 @72k, 2.86 @82k, 3.14 @92k, **3.41 GiB @103k**
  — ~33 MiB per 1k new tokens, not yet saturating. These are clean,
  reclaimable file pages (lazy reads), so they are cache, not a hard cost.
- **`--load-mode none`** (N=18): CPU experts + token_embd go to **pinned**
  `CUDA_Host model buffer size = 8692.81 MiB`; the n-gram table is still
  `CPU_Mapped` + `lazy read enabled` (+ "enabling prefetch"), so the lazy read
  does **not** require the default mmap load. Available drop 9.05 GiB after
  load (peak 9.26), no double-up; with `--cache-ram 1024 --ctx-checkpoints 8`
  it stayed at a 10.64 GiB drop after the bench. VRAM 14.59 / 14.91 GiB in two
  runs (same as mmap). Cost: load **141 s and 185 s** (tensor read ~2–3 min,
  vs 12–44 s mmap). See the speed table for the gain.

### 5. Split chosen for the 15.38 GiB budget and speed slope

With the measured numbers the orchestrator planner picks **N = 18**
(VRAM 14.91 GiB predicted, 14.90–14.91 measured, **0.47 GiB headroom** to
the budget; N = 17 would need 15.39). Speed, warm page cache, reasoning off,
`cache_prompt=false`, 2149-token prompt, 256 generated tokens (`ignore_eos`):

| N (CPU layers) | VRAM delta | PP tok/s | Gen tok/s | Load (warm) |
| --- | --- | --- | --- | --- |
| 14 | 16.75 GiB | 503 / 574 | 31.7 | 17 s |
| 18 (mmap) | 14.90 GiB | 395 / 460 | 28.6 | 12 s (44 s first, 101 s cold + mmproj) |
| 18 (`--load-mode none`) | 14.59–14.91 GiB | **690 / 806–810** | 28.9–29.1 | **141–185 s** |
| 22 | 12.97 GiB | 319 / 374 | 26.0 | 11 s |
| 40 | 3.21 GiB | — | ~10–14 (short answers only) | 4–20 s |

PP pairs are first/second prompt. Generation loses ~0.7 tok/s per expert layer
moved to the CPU. The very first request after a cold load (pages not yet in
the file cache) ran at 1.8 tok/s at N=40 and 154 tok/s PP at N=18.
Long varied prompts (`ple_ws.py`, ~3k tokens each) ran at 210–340 tok/s PP
while RAM was filling with the prompt cache.

### 6. Functional checks (N=18, orchestrator flags)

| Check | Result |
| --- | --- |
| `chat_template_kwargs: {"reasoning_effort": "off"}` | **FAIL — HTTP 500**: `Conflicting thinking settings: enable_thinking=true with reasoning_effort=off` (llama-server passes `enable_thinking=true`; the template raises) |
| `{"reasoning_effort": "off", "enable_thinking": false}` | pass: content only, `reasoning_content` empty |
| `{"enable_thinking": false}` alone / top-level `"reasoning_effort": "off"` | pass, both turn thinking off |
| `low` / `high` | pass: `reasoning_content` populated, content clean. Arithmetic prompt: low 115 tok 5.2 s, high 198 tok 7.8 s; off answered in 3 tokens 1.5 s **but wrong** (15 instead of 38) |
| Tool round trip, off | pass: `get_weather({"city":"Lisbon"})`, follow-up uses the result ("19°C, light rain") |
| Tool round trip, high (reasoning_content sent back) | pass; step-2 reasoning was 1.2k chars and briefly confused about the turn order, final answer correct |
| `response_format` json_schema, off | pass: valid, schema-conformant, 60 tokens 3.2 s |
| json_schema, high, max_tokens 2048 | **fail (length)**: 8.2k chars of thinking, no JSON before the cap |
| json_schema, low / high, max_tokens 12288 | pass: valid JSON after thinking (low 1345 tok 49 s, high 2194 tok 76 s). Thinking still happens; the grammar only constrains the answer |
| Image (`--mmproj`, default offload), 96×96 red square with black X as `image_url` data URI | pass off and high: "a red square with a black cross (X)". mmproj VRAM **+1.09 GiB** (weights ~0.84 + `mtmd CUDA0 compute 248.10 MiB`); image = 9 tokens, encoded in 100–150 ms. Log: `Qwen-VL models require at minimum 1024 image tokens ... grounding tasks` (warning only) |
| MTP `--spec-type draft-mtp --spec-draft-n-max 3` | **slower**: gen 14.3–14.9 tok/s (`ignore_eos`) and 9.5–10.1 tok/s (natural) vs 28.6; acceptance 0.26–0.29, mean length 1.9; +0.76 GiB VRAM (MTP block on GPU + draft context) |

### 7. Granite 4.2 8B Q4_K_M regression on b13007

`-ngl 99 -c 8192 --load-mode none`, `enable_thinking: false`: loads (41 s cold),
VRAM **6.32 GiB** (model 4876 MiB + KV 1280 + compute 115), plain chat OK
("Warrior, Mage, Rogue"), tool round trip pass, **43.0 tok/s** generation,
2 614–2 665 tok/s PP on 2142 tokens.

### Log warnings seen

- `tensor overrides to CPU are used with mmap enabled - consider using --load-mode none for better performance` (true: PP +75%).
- `model has unused tensor blk.40.* -- ignoring` (MTP head, expected).
- `chat template supports preserving reasoning, it is enabled by default` (`--no-reasoning-preserve` to disable).
- `prompt cache is enabled, size limit: 8192 MiB`; `context checkpoints enabled, max = 32`.
- mmproj: `Qwen-VL models require at minimum 1024 image tokens` (grounding only).

## Measured placement (ready for the catalog)

```json
"placement": {
    "gpu_base_vram_gib": 3.3,
    "moe_layers": 40,
    "expert_gib_per_layer": [0.4532, 0.4532, 0.4532, 0.4532, 0.4532, 0.4532, 0.4532, 0.4532,
                             0.4532, 0.4532, 0.4532, 0.4532, 0.4532, 0.4532, 0.4532, 0.4532,
                             0.4864, 0.4864, 0.4864, 0.4864, 0.4864, 0.4864, 0.4864, 0.4864,
                             0.5489, 0.5489, 0.5489, 0.5489, 0.5489, 0.5489, 0.5489, 0.5489,
                             0.5489, 0.5489, 0.5489, 0.5489, 0.5489, 0.5489, 0.5489, 0.5489],
    "host_ram_gib": 2.0,
    "host_tensors": [{"pattern": "per_layer_token_embd", "size_gib": 10.73, "ram_gib": 1.5}],
    "kv_gib_per_1k_tokens": 0.027
}
```

- `gpu_base_vram_gib` 3.21 measured; 3.3 keeps ~0.09 GiB slack (planner then
  still picks N=18 at 15.38 GiB: 15.00 GiB). Add **1.1 GiB** when `--mmproj`
  is loaded on the GPU.
- `expert_gib_per_layer`: exact bytes, rounded up.
- `host_ram_gib` 2.0 assumes `--cache-ram 1024 --ctx-checkpoints 8` (0.55 GiB
  resident runtime + 1 GiB prompt cache + checkpoints). With today's default
  flags it must be ~9 (8 GiB prompt cache).
- `host_tensors.ram_gib` 1.5 is a planning figure, not a bound: the n-gram
  working set grows ~33 MiB per 1k processed tokens (3.4 GiB after 103k) but is
  reclaimable cache.

## Conclusion

`promising`. The estimates were pessimistic on VRAM (3.21 vs 4.5 GiB base,
19.92 vs 20.4 GiB experts, 0.026 vs 0.03 GiB/1k) and optimistic on host RAM
(prompt cache, mmap working set). On the L4 the 15.38 GiB budget gives N=18 at
~29 tok/s generation and 400–800 tok/s prompt processing. Tools, JSON schema,
vision and reasoning work, but `reasoning_effort: "off"` must be sent together
with `enable_thinking: false` (or as top-level `reasoning_effort`), and
schema-constrained requests with reasoning on need a large `max_tokens`.

## Next steps

- [ ] Orchestrator: send `enable_thinking: false` with `reasoning_effort: "off"`.
- [ ] Orchestrator: add `--cache-ram 1024 --ctx-checkpoints 8` (or similar) and charge it.
- [ ] Decide mmap + `EmptyWorkingSet` after load vs `--load-mode none` (PP +75%, honest RAM, +2–3 min load).
- [ ] Leave MTP off for hybrid splits; re-test on a GPU that fits the whole model.
- [ ] Measure a cold first-load on a fresh boot (file cache empty).

## Links

- Related: `../../../orchestrator/orchestrator/placement.py`, catalog entry `qwen4-35b-a3b-ud-q4kxl`
- Previous runtime spike: `../0101-text-runtime-selection/`
