# 0119 — Eviction, restore, preemption and page-cache warming around visual jobs

**Status:** done
**Date:** 2026-12-06
**Author:** agent

## Question

Exp. 0116 showed that Qwen4-35B-A3B beside DreamShaper + TripoSG works but is slow
around visual jobs: CPU-only STT/TTS evicted for VRAM, the LLM restored between an
image job and the 3D job made from it, cold LLM reloads (~96 s + ~20 s paging) after
TripoSG, and an interactive text that waited 189 s behind a background mesh job that
had only just started loading. Do the new orchestrator policies remove those costs on
the same machine and config?

## Policies under test (orchestrator commits on this branch)

1. **Victim selection** (`admission.py` `_victims`): only idle models that hold the
   short resource; tiers idle workers → retained interactive models → models queued
   work needs; one model that covers the shortfall alone first, then cheapest reload
   (measured load seconds), then least recently used.
2. **Restore** (`scheduler.py` `_restore_blocked`): interactive models come back once
   no queued/running job would evict them again, plus a 5 s debounce after the last
   preparation job unless the player is engaged (interactive job or hold); meanwhile
   work that may not evict them waits (`wait.reason = restore`).
3. **Preemption** (`scheduler.py` `_preempt_loading`, `admission.py` `Ticket.preempt`,
   `service.py` `_preempt`/`run_job`): an interactive job short of memory (or a hold
   with interactive models away) aborts the model *load* of running background jobs;
   they are requeued in place. Loaded jobs are never interrupted.
4. **Page-cache warming** (`page_cache.py`, wired in `orchestrator.py`): while the LLM
   is evicted and no model is loading, a low-priority thread reads its GGUF ranges
   (minus lazily read host tensors) in file order, within available RAM − 2 GiB −
   running jobs' remaining RAM workspace, skipped below plan RAM + 2 GiB; a new pass
   after every eviction or other model load.

## Setup

Same machine and config as 0116: Windows Server 2022, NVIDIA L4 (22.5 GiB), 31 GB RAM,
8 vCPU, llama.cpp b13007. Config = committed `Unity/Assets/Data/OrchestratorGame.json`
(Qwen4 `qwen4-35b-a3b-ud-q4kxl:cuda`, Kokoro/SenseVoice on CPU, DreamShaper; TripoSG
resolved on auto), copied to `results/orchestrator.qwen4.json` so the service writes
its resolved report and log there. Nothing downloaded (`src/preflight.py`).

**Disk:** the model store's volume reads at a hard cap of **~0.13 GiB/s** (unbuffered
16 MiB sequential reads 0.13 GiB/s; 4 or 8 parallel streams 0.12–0.14 GiB/s). The
Qwen4 load set (split 1, 23.0 GiB; split 2 is the lazily read
`per_layer_token_embd`, warmed as its 192-byte header only) therefore takes ≥ 170 s
from a cold cache; reading in parallel with llama.cpp's own load cannot be faster.
That is why warming runs only while no model loads (visual inference, gaps).

## How to run

From `orchestrator/` of this checkout (PowerShell):

```powershell
$env:PYTHONPATH = (Get-Location).Path   # else the venv's editable install (another checkout) runs
$py = "..\.venv\Scripts\python.exe"     # or the main checkout's venv
& $py ..\experiments\llm-runtimes\0119-eviction-and-reload\src\preflight.py
& $py ..\experiments\llm-runtimes\0119-eviction-and-reload\src\run_service.py   # ~20 min
```

Diagnostics used alongside (read-only on the model store):
`src/cached_fraction.py <gguf>...` (share of a file in the page cache, by read
latency), `src/standby_priority.py <file>` (standby-list priority of pages read with
each open variant; admin) and `src/ticker.py <seconds>` (prints system stalls > 1 s).

Steps: startup + preload, a1 text, b image (blocking), c image→3D submitted right
after b, d streamed text right after c, e background 3D + interactive text submitted
5 s after the mesh starts running, f settle 30 s, g final streamed text.

## Results

Three runs on 2026-12-06 after a machine restart (cold page cache). Results under
`results/` (gitignored): `run-aborted-d-stall/` (run 1), `run-20261206-084805/`
(run 2, first full run: Qwen4 file mostly cold), `run-20261206-091322/` (run 3,
warm start, warmer without `O_SEQUENTIAL`). No other GPU process ran (checked with
nvidia-smi/tasklist before each run); no leftover processes after runs 2 and 3.

### Run 1: interactive text never admitted (bug, fixed in 4e34df1)

After c, idle DreamShaper + TripoSG were co-resident and held 7.53 GiB of VRAM
against 7.0 GiB of resident estimates (2.2 + 4.8). Qwen4's shortfall exceeded the
estimate, so `_check_with_eviction` judged eviction hopeless and never unloaded
anything: d waited forever. Feasibility is now judged by max(resident, peak) per
victim (`admission.py` `_bound`); after each unload admission measures again, so the
upper bound never makes it unload more. Regression test:
`test_workers_holding_more_than_estimated_are_still_evicted_for_the_llm`.

### Before/after (t in s; 0116 = `0116-qwen4-with-visual-pipelines` run)

| Step | 0116 | 0119 run 2 (cold file) | 0119 run 3 (warm start) |
| --- | --- | --- | --- |
| preload (Qwen4 load) | 18.1 (13.3) | 147.6 (141.0, cold) | 20.1 (~13) |
| a1 text | 1.6 | 27.3 (first-request paging) | 7.4 |
| b image: evictions | stt, tts, agentic | agentic | agentic |
| b image wall | 78.1 | 38.6 | 61.6 |
| restore between b and c | yes (Qwen4 reload 17 s, then evicted again) | none | none |
| c image→3D wall | 229.5 | 215.8 | 202.1 |
| d text after visuals | 126.3, TTFT 118.4 | `SOCKET_LOST` at 42.3 s (see below); load 171 s | 128.4, TTFT 125.2 (load 115 s) |
| e: interactive text wait | **188.8** | **0.5** | **0.5** |
| e: text submit → answer | **315** | **48.5** | **26.8** |
| e: mesh load preempted / requeued | – | yes, ~5 s into its load | yes, ~5 s into its load |
| e: mesh started / finished (s after submit) | 122.8 / 316.6 | 250.8 → requeued, 425.7 / 676.4 | 121.7 → requeued, 274.6 / 560.1 |
| g final text TTFT | 5.0 | 130.8 | 91.6 |
| VRAM used peak / RAM avail min | 16.13 / 10.16 | 16.07 / 11.16 | 16.04 / 11.15 |

What changed, by policy:

- **Victim selection:** the image job evicts only Qwen4 (CPU-only STT/TTS stay;
  0116 also unloaded them for nothing). d evicts TripoSG first (covers the shortfall
  alone), then DreamShaper.
- **Restore:** no LLM reload between b and c (c is queued right behind b and would
  evict it again); 0116 paid a 17 s reload plus a second eviction there.
- **Preemption:** the interactive text during a background mesh job now waits 0.5 s
  instead of 189 s (submit → answer 27–49 s instead of 315 s). Cost: the mesh job
  is requeued; it restarts after the 120 s interactive idle timer and reloads
  TripoSG (~100 s), so it finishes ~4 min later than in 0116 (background priority).
- **Ordering side effect (g):** in 0116 the text ran after the mesh, so Qwen4 was
  resident for g. Now the mesh runs last and the LLM is restored after it (5 s
  debounce); g, submitted 30 s after the mesh finished, waited for that reload
  (TTFT 92–131 s). Player-facing waits e + g: 0116 315 + 12 s; run 3 27 + 93 s.

### Page-cache warming: works mechanically, does not shorten post-visual reloads

- **First version was self-defeating** (fixed in fb27ecd). `src/standby_priority.py`
  shows Windows puts pages read through an `O_SEQUENTIAL`
  (`FILE_FLAG_SEQUENTIAL_SCAN`) handle on the standby list at priority 2, below all
  ordinary cached pages (5). With no free memory each chunk repurposed the warmer's
  own earlier chunks (1 GiB read → +0.04 GiB kept at priority 2). Plain reads with
  the low I/O hint land at priority 5.
- **After the fix** (run 3) the warmer read 13.8 GiB during the image job, 14.2 GiB
  (budget) while TripoSG computed, and 15.6 GiB during the e mesh job.
  `src/cached_fraction.py` (read-latency sampling, every 15 s from d to the end of
  the run) shows split 1 at **96–100 % cached the whole time**, including right
  before the post-mesh restore; split 2 (`per_layer_token_embd`, read lazily) stays
  0 % cached even while Qwen4 runs, and the mmproj is cached.
- **The reloads after a TripoSG job still take 112–115 s** (d and the post-mesh
  restore in run 3), against **~15 s** for the reload in e, which happened 5 s
  after the mesh load was preempted, from the same cache. Samples for the slow
  loads: CUDA context ~9 s, then llama-server's working set grows to 14 GiB at only
  ~0.3 GiB/s with GPU util < 15 %, then a **~47 s plateau** (working set, VRAM and
  RAM flat, GPU ~0 %) before the server is ready. The fast e reload grows at
  ~2 GiB/s with no plateau. So on this VM the post-visual reload is **not** bound
  by disk reads of the GGUF, which contradicts 0116's explanation; the warmer
  cannot help with it. The cause is open (candidates: memory-manager state after
  the TripoSG worker frees its large allocations; CPU-side work in llama.cpp; it
  needs llama-server's own load log, which the text host discards).
- The warmer's reads are cheap for the system: they only run while no model loads
  and stop within 64 MiB when a load starts (`stopped` passes of 0.06–0.19 GiB).

### Run 2: d failed with `SOCKET_LOST`

The stream's WebSocket was closed 42 s into d while Qwen4 loaded (the load itself
finished; the job was cancelled). The driver's sampler shows gaps of 17 s and 23 s at
that moment (nvidia-smi blocks while llama-server creates its CUDA context; 0116
shows 14 s gaps at the same point). The session socket closes after 15 s without a
client message (`idle_timeout_ms` 15000, ping every 5 s), so a stall of either the
driver process or the service event loop for > 15 s ends the turn. A separate
stall-detector process (`ticker`, 50 ms sleeps) saw no system-wide stall > 1 s during
run 3 (d passed there). Not reproduced; recorded as a risk for the client/service
owners, not caused by the admission changes.

## Conclusion

The admission/scheduler policies do what was asked: CPU-only models are no longer
evicted for VRAM, the LLM is not restored between dependent visual jobs, and an
interactive request no longer waits behind a background mesh job (189 s → 0.5 s).
A real bug was found live: eviction feasibility judged by resident estimates
refused the only unload that would have helped (fixed). Page-cache warming keeps
the LLM file cached through visual jobs but does not shorten the ~110 s reload
after a TripoSG job, because that reload is not disk-bound here.

## Next steps (suggestions, not facts)

- Capture llama-server's load log (`--log-file`, verbose timings) for a reload right
  after a TripoSG job vs. right after a preempted TripoSG load, to attribute the
  ~47 s plateau and the slow page-in. Until then the warmer could be switched off
  (`page_cache_warming=False`) to save RAM churn; it costs nothing measurable.
- The mesh job's 120 s idle wait after a preempted load is the scheduler's existing
  interactive idle timer; a shorter timer after preemption would finish background
  work sooner at the cost of evicting the LLM again sooner.
- Consider restoring the LLM *before* the background mesh job resumes when a player
  is engaged, or delaying the post-mesh restore decision to the next interactive
  request, depending on which wait the game prefers (e vs g above).
