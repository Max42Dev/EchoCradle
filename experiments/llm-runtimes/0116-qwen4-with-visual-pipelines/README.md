# 0116 — Qwen4-35B-A3B with DreamShaper + TripoSG through the service

**Status:** done
**Date:** 2026-12-05
**Author:** agent

## Question

On this machine (NVIDIA L4 22.5 GiB, 31 GB RAM / ~26 GiB available, 8 vCPU,
~9.3 GiB free disk), does the orchestrator service work end to end with the
agentic pipeline `qwen4-35b-a3b-ud-q4kxl:cuda` selected beside the image
pipeline `dreamshaper-8:cuda` and the image-to-3D pipeline the resolver offers,
under `staged` residency? Correctness, timings, memory headroom, eviction and
reload costs.

## Hypothesis

The resolver accepts the portfolio (staged: each capability costed alone), text
jobs behave as in 0115, and visual jobs evict the LLM and reload it afterwards
at warm-load speed (~15–20 s).

## Setup

- Windows Server 2022, WDDM driver 596.86, llama.cpp b13007 (managed runtime),
  repo `.venv`. Idle: 0.36 GiB VRAM used, 25.97 GiB RAM available, 37.4 GiB commit available.
- Config: `results/orchestrator.qwen4.json` = committed
  `Unity/Assets/Data/OrchestratorGame.json` with only `agentic` replaced
  (tts `kokoro-en-v0_19:cpu`, stt `sensevoice-small:cpu`, image `dreamshaper-8:cuda`;
  `image_to_3d`/`animation` left on auto). Passed via `ServiceClient.start_owned(config_path=...)`
  (= service `--config-path`); the resolved report lands beside it in `results/`, so
  `OrchestratorGame.resolved.json` is not touched.
- Visual workers: cached deployment
  `experiments/three-d-generation/0110-text-to-animated-character/automatic.local.json`
  (development-checkout discovery). Nothing downloaded (`src/preflight.py`: every
  selected asset `is_ready`; disk free 9.28 GiB before and after).

## How to run

From `orchestrator/` (the repo-root folder shadows the package):

```powershell
$py = "..\.venv\Scripts\python.exe"
$x  = "..\experiments\llm-runtimes\0116-qwen4-with-visual-pipelines\src"
& $py "$x\resolve.py" --write-config                         # step 1, writes results/orchestrator.qwen4.json
& $py "$x\resolve.py" --pin image_to_3d=trellis-image-large:cuda --tag trellis
& $py "$x\preflight.py"                                      # all assets installed? (no fetch)
& $py "$x\run_service.py"                                    # step 2, ~16 min
```

`run_service.py` samples `nvidia-smi memory.used`, `GlobalMemoryStatusEx`
available RAM/commit, llama-server/worker working sets (tasklist) and the
service's `/v1/capabilities` residency at ~1 Hz into `results/run-*/samples.jsonl`;
`run.json` has every step, its window peaks and the llama-server command lines.

## Results

### 1. Resolution (live probe: free VRAM 22.13 GiB)

| | |
| --- | --- |
| AI VRAM budget | 22.13 free − 4.0 game reserve − 2.25 margin (10 %) = **15.88 GiB** |
| AI RAM budget | 26.06 GiB (game RAM reserve 0) |
| Residency | staged; scheduled peak = max single capability = Qwen4 |

| Role | Pipeline | Peak VRAM | Resident VRAM | Peak RAM | Notes |
| --- | --- | --- | --- | --- | --- |
| agentic | qwen4-35b-a3b-ud-q4kxl:cuda | 15.45 | 15.45 | 11.72 | exact pin; placement `hybrid: 18/40 MoE layers' experts in RAM`, `vram_budget_gib` 15.884, context 32768, max 262144 |
| tts | kokoro-en-v0_19:cpu | 0 | – | 0.8 | pin |
| stt | sensevoice-small:cpu | 0 | – | 1.2 | pin |
| image | dreamshaper-8:cuda | 3.4 | 2.2 | 3.0 | pin |
| image_to_3d | **triposg:cuda** | 12.0 | 4.8 | 8.5 | auto, "joint normalized-quality optimum" |
| animation | unirig-retarget:cuda | 10.0 | 0 | 6.0 | auto (not exercised) |

Summed peaks 40.85 GiB VRAM / 31.2 GiB RAM (not a coexistence claim). Warnings:
the usual audit warnings, "Staged residency: independent on-demand peaks",
"Unknown resident VRAM/RAM: runtime admission must conservatively reserve full peaks".

- TRELLIS (`trellis-image-large:cuda`) is excluded on auto: "VRAM peak 19.00 GiB
  exceeds AI budget 15.88 GiB". **Pinning it is not rejected**: the resolver returns
  the "smallest normalized overrun" portfolio with a warning ("No complete portfolio
  fits ... Runtime admission may still reject it"). Not run.
- TripoSR (`triposr:cuda`, provisional 6.0/4.0 GiB) resolves when pinned. Not run.

### 2. Service run (`results/run-20261205-153849/`)

Startup: bootstrap 1.4 s, `ready` 0.8 s after spawn; preload (order stt, tts,
agentic, image, image_to_3d, animation) loaded STT 1.8 s, TTS 2.1 s, **Qwen4 13.3 s**;
image/image_to_3d/animation `skipped: INSUFFICIENT_RESOURCES` (preload never evicts).
llama-server: `-c 32768 ... --cache-ram 1024 --ctx-checkpoints 8 --fit off --n-cpu-moe 18
--override-tensor per_layer_token_embd=CPU --split-mode none --main-gpu 0`.

| Step (t = s since driver start) | Wall | Result | VRAM used peak | RAM avail min |
| --- | --- | --- | --- | --- |
| preload (1.6–19.7) | 18.1 s | pass | 15.83 | 10.8 (before working-set trim) |
| a1 text, reasoning off | 1.6 s | pass, "38" | 15.83 | 21.7 |
| a2 text, reasoning high (max_tokens 4096) | 2.1 s | pass, "38" | 15.83 | 20.7 |
| a3 tool chat | 4.6 s | pass: `get_weather({"city":"Lisbon"})`, outcome completed, delivered; "19°C with light rain" | 15.84 | 17.6 |
| a4 JSON schema, off | 2.9 s | pass, schema-valid NPC | 15.84 | 17.3 |
| a5 context_window 65536 | **15.8 s** | pass; restart to `-c 65536 --n-cpu-moe 19` | **16.13** (= 15.77 over idle; plan 15.83, budget 15.88) | 11.4 (during reload) |
| a6 text after growth | 0.9 s | pass | 16.13 | 21.2 |
| b image (DreamShaper, blocking) | **78.1 s** | pass, 512² PNG 355 KB | 2.88 | 21.2 |
| c image→3D (TripoSG, blocking) | **229.5 s** | pass, GLB 1.6 MB | 10.16 | 10.8 (Qwen restore) / 19.9 (TripoSG load) |
| d text after visuals (stream) | **126.3 s, TTFT 118.4 s** | pass | 15.83 | 10.2 |
| e background 3D + interactive text | 442.7 s | both pass; text waited (see below) | 15.83 | 10.2 |
| f settle 30 s | – | Qwen/STT/TTS resident | 15.83 | 21.7 |
| g text final (stream) | 12.2 s, TTFT 5.0 s | pass | 15.83 | 20.6 |
| shutdown | 1.4 s | no llama-server/worker left; VRAM back to 0.36 GiB | | |

Run peaks: VRAM used **16.13 GiB** (a5), RAM available min **10.16 GiB**
(during Qwen loads, before the post-load working-set trim), commit available min
**19.0 GiB**.

#### Where the time goes (from residency samples + worker logs)

- **b image, 78 s:** admission evicted STT, TTS and Qwen4 (eviction list
  `["stt","tts","agentic"]`), DreamShaper worker start→loaded 70 s (worker log
  `[dreamshaper] load: 17.0s`; the rest is process/torch start), job 5.8 s
  (CUDA peak reserved 3.2 GiB). DreamShaper alone: 2.9 GiB VRAM used, worker WS 2.4 GiB.
- **Between b and c the scheduler restored the interactive models** (STT, TTS,
  Qwen4 warm reload 17 s, t 127–144) because no non-interactive job was queued
  at that instant, then c evicted them again (`image`, then `stt`, `tts`, `agentic`).
- **c TripoSG:** resident worker load 104 s (log `[triposg] load: 87.6s`; peak WS
  6.1 GiB, VRAM 5.1 GiB), job 103.8 s (foreground 2.2, inference 44.3, decimate
  45.8, UV 2.7, bake 8.8; torch peak allocated 6.8 GiB, VRAM used peak 10.16 GiB,
  RAM available ≥ 19.9 GiB).
- **d Qwen4 cold reload:** llama-server spawned at t 357, VRAM allocated at 381,
  weights streamed at ~0.2 GiB/s until 453 (96 s total), then the first request
  page-faulted CPU experts / n-gram pages from disk for another ~20 s
  (llama-server WS 0 → 3.8 GiB). The 3D worker (7.5 GB of weights + 6 GiB WS)
  pushed Qwen4's 25 GB file out of the standby cache; the earlier reload with a
  warm cache took 17 s.
- **e background mesh + interactive text:**
  - mesh (priority background) submitted at 0 s: `waiting_resources` vram
    required 12.0 / available 0.41 GiB; it ran at **122.8 s** — the scheduler's
    120 s interactive idle timer expired, then it evicted STT, TTS, Qwen4.
  - text (interactive) submitted at 127.7 s (TripoSG loading):
    `waiting_resources` vram **required 27.45** (Qwen4 15.45 + TripoSG's active
    12.0 workspace) vs available 15.88 → 12.2 GiB as TripoSG allocated. A running
    job is never interrupted, so the text waited for the whole mesh job.
  - mesh: load 86 s (`load: 64.8s`), job 106 s; succeeded at 316.6 s.
  - text started 316.6 s (wait **188.8 s**), Qwen4 cold reload ~99 s, finished
    442.7 s → **315 s from submit to answer** ("Kobold warrior"). With the Python
    client's default text timeout (120 s) a `chat()` call would have failed with a
    deadline error.

### Errors / tracebacks

None in the service, driver or worker logs. A first attempt was aborted by my own
download guard (the provisioning snapshot reports `state: "downloading"` with 0/0 bytes
while it merely verifies installed assets — a misleading state name); the guard now
checks transferred bytes.

## Conclusion

`works, but slow around visual jobs`. All functional checks pass and VRAM stays
inside the 15.88 GiB AI budget (Qwen4 15.47 GiB measured at 32k, 15.77 at 64k vs
plan 15.45 / 15.83). The costs are in residency: any DreamShaper/TripoSG job evicts
Qwen4 (and, needlessly, the CPU-only STT/TTS), the scheduler reloads the interactive
models between back-to-back visual jobs, and a reload after TripoSG is cold
(~96 s + ~20 s first-request paging) because RAM cannot cache both. An interactive
text request that lands during a 3D job waits for it (≈3 min here) plus the cold reload.

## Next steps (suggestions, not facts)

- Eviction order: `_check_with_eviction` (`orchestrator/orchestrator/admission.py:215-231`)
  evicts `victims[0]` in load order without checking that the victim frees the short
  resource; on a VRAM shortage it unloads CPU-only STT/TTS (0 VRAM) first. Prefer
  victims with a non-zero share of the failing resource.
- Restore churn: delay `_restore_interactive` (`scheduler.py:399`) by a few seconds, or
  skip it while the same client/batch is likely to submit the next visual stage;
  better, submit image→3D as one batch (`input_job`) so no gap exists.
- Keep DreamShaper beside Qwen4: physically 15.5 + 2.9 GiB fits in 22.5 GiB; it is the
  4 GiB game reserve + 2.25 GiB margin that forces eviction. Either a smaller Qwen4
  split when visuals are expected (e.g. budget ~12 GiB → more experts in RAM, ~0.7 tok/s
  per layer slower) or a lower margin for staged visual work.
- Cold reload: consider `--load-mode none` for Qwen4 only if the 141–185 s load (0115)
  is acceptable — it is not faster on a cold cache. More useful: prefetch (read) the
  GGUF into the standby list in the background after a 3D job ends, or keep the CPU-expert
  part resident (`--mlock` on the CPU buffer) so only the GPU copy is re-read.
- Interactive callers: use timeouts ≥ 600 s (or a pending UI) when visual jobs can run;
  call `hold_interactive` during conversations so background 3D does not start.
- TRELLIS pin resolves with an overrun warning instead of failing; decide whether an
  exact pin that exceeds the budget should be rejected at resolution.
- Measure TripoSR (provisional 6 GiB) as the 3D choice that could run beside a smaller
  Qwen4 split.

## Links

- Previous: `../0115-qwen4-35b-a3b-placement/` (placement measurements)
- Visual workers: `../../three-d-generation/0110-text-to-animated-character/`
