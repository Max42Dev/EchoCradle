# 0124 — Speeding up Qwen4 for the game

**Status:** done
**Date:** 2026-12-22
**Author:** agent

## Question

What makes the orchestrator's Qwen4 (`qwen4-35b-a3b-ud-q4kxl`) faster on the game's own calls,
without changing the weights?

## Setup

- **OS:** Windows Server 2022, **GPU:** NVIDIA L4 23 GB, **CPU:** EPYC 7R13 4 cores / 8
  threads, **RAM:** 31.5 GiB
- **Runtime:** llama.cpp b13007 (before) and b13603, win-cuda-12.4-x64
- **Flags:** those of `TextHost` at commit 2945bc6 (5 slots, 32k context, vision projector on
  the GPU); `src/bench.py` measures llama.cpp only

`src/game_prompts.py` holds the game's real prompts, tools and schemas: NPC chat, narrator,
region JSON, a Blender script edit, long prompts and a 10-question quiz. `src/bench.py`
starts one server, runs them and always stops it. The weights are read once before each run,
so every setup starts with the same files in memory.

## How to run

```powershell
$py = "..\..\..\.venv\Scripts\python.exe"
& $py src\bench.py --name baseline                       # game suite, ~6 min
& $py src\bench.py --sweep --name x --ncmoe 36 -- --moe-cache-mib 2150   # ~2 min
& $py src\bench.py --name crash --stress 3               # adds three 22k prompts
& $py src\compare.py                                     # table of all results
```

## Results

One change per step; each is compared with the step before it.

### 1. llama.cpp b13007 -> b13603, same flags: kept

| | b13007 | b13603 |
| --- | --- | --- |
| Reading prompts, chat (tok/s) | 148.6 | 153.1 |
| Writing, chat (tok/s) | 21.4 | 21.4 |
| Writing, region JSON / script (tok/s) | 19.1 / 20.1 | 19.3 / 20.6 |
| Reading a 9k prompt (tok/s) | 148.7 | 186.0 |
| VRAM peak (MiB) | 9224 | 9159 |

No faster at writing by itself, but every later step was measured on it (expert cache that is filled
at load). The Windows crash reported for ~20k prompts (llama.cpp #33871, about half of the
tries on b13024) did not appear in four 22k prompts.

### 2. Strata 0.1.89 instead of llama.cpp: kept, llama.cpp removed for text

Same GGUF, one request at a time, all 20 GiB of experts locked in RAM, spare VRAM as their
cache. `orchestrator/hosts/strata_prepare.py` makes the 3.5 GB of extra files Strata needs
(its own setup would write 27 GB).

| | llama.cpp b13603 (33 layers) | Strata |
| --- | --- | --- |
| VRAM peak, side test | 9.2 GB | 10.7 GB uncapped, 9.1 GB after a live shrink |
| Writing, chat / script edit | 21.4 / 20.6 tok/s | 52 / 85-102 tok/s |
| Reading, chat | 153 tok/s | 480-500 tok/s |
| Reading 9k / 22k tokens | 186 / 183 tok/s | 224 cold, 1253 repeated / 423 tok/s |
| Quiz | 9-10 of 10 | 9 of 10 |
| Load | 9-14 s warm, 1-3.5 min cold | 180-215 s always (disk: 125 MB/s) |
| RAM left free, no game running | 5.8 GiB | 3.4-4.3 GiB, 2.4 beside the picture model |
| Region JSON fits the game's schema | enforced | 1 of 6 |

- Live VRAM (`POST /v1/vram`): shrinks in < 0.1 s, grows in 0.5 s, 39-45 tok/s at the smallest cache.
- Three requests at once: 50 tok/s together, but a single chat drops to 29-45 tok/s.
- Images work with the reader on the CPU (8.8 s for the first).
- `--mmap-experts` (experts in Windows' file cache): 25-28 tok/s, so the locked RAM is the gain.
- Prompts over 4096 tokens crash the engine and it then hangs, unless
  `STRATA_PREFILL_LAYER_MAJOR=0` is set (Strata #10724; solved in 0.1.100, section 4).
- `src/in_orchestrator.py` (real orchestrator, game settings): 48-51 tok/s; Qwen4 stayed loaded
  beside a DreamShaper picture and a Dust object.

Real game (`0120-qwen4-real-game/src/run_quick.sh`, one saved world, one missing 3D object
on entering and one on travelling):

| | first run | with the two fixes |
| --- | --- | --- |
| Entering the world | 434 s | 307 s, 204 s of it waiting for Qwen4 to load |
| Travel, one new object | 317 s (Qwen4 thrown out, reloaded) | 102 s (Qwen4 stayed) |
| NPC answers | 9 s | 10.2 / 6.8 / 5.0 s |
| Lowest free RAM | 0.9 GiB | 1.6 GiB while loading, 2.8 GiB in play |

Fixes: the picture reader runs only while pictures are read (1 GiB of RAM), and loading a 3D
model ahead of its job never evicts the text model.

Costs of the change: every load takes 200-300 s; Windows grew its swap file from 12 to
20 GB; TripoSG and the animation models need more RAM than is left (8.5 and 7 GiB), so new
characters still evict Qwen4 behind a loading screen on a 32 GB PC.

### 3. Dynamic VRAM instead of a fixed 10 GiB cap: kept

Qwen4 loads with all VRAM the budget leaves it (15.3 GiB), gives some back when another
model needs it, and takes it back when nothing runs (`RuntimeAdmission`). One load, resized
live with `src/vram_steps.py`; three NPC answers and one script edit per size:

| Qwen4's VRAM | Expert cache | Writing, chat | Reading, chat | Writing, script |
| --- | --- | --- | --- | --- |
| 7.3 GiB | 1.0 GiB | 36-40 tok/s | 384-390 tok/s | 66 tok/s |
| 9.8 GiB (the old cap) | 3.5 GiB | 36-47 tok/s | 632-654 tok/s | 90 tok/s |
| 15.3 GiB | 9.0 GiB | 45-54 tok/s | 882-928 tok/s | 117-123 tok/s |

Shrinking took 0.25 s and growing back 1.3 s, both including the 0.2 s wait for the driver.

Real game, same saved world and steps as above:

| | fixed 10 GiB cap | dynamic, no commit check | dynamic, final |
| --- | --- | --- | --- |
| Entering the world | 307 s | 333 s | 333 s, 190 s of it waiting for Qwen4 to load |
| Travel, one new object | 102 s | 216 s (Blender crashed, built twice) | 144 s |
| NPC answers | 10.2 / 6.8 / 5.0 s | 8.5 / 5.5 / 7.3 s | 9.1 / 13.7 / 10.4 s (the last one twice as long) |
| Highest VRAM use | 15.7 GB | 17.2 GB | 16.6 GB |
| Lowest free RAM | 1.6 GiB | 1.9 GiB | 2.7 GiB |

One run each, so differences of a few seconds mean nothing. Travel is slower than with the
cap: the bigger Qwen4 evicts the picture model at load, which needs ~50 s to come back.

- **Allocatable memory is a third limit.** Windows charges RAM and VRAM of every program
  against RAM plus swap file. With RAM and VRAM free, 1.8 GiB of it were left and Blender
  crashed at start. Admission now checks it; shrinking Qwen4 frees it 1:1.
- **Keeping the picture model during Qwen4's load: dropped.** Travel 144 s, and in the next
  run memory got so tight that a 0.8 GiB voice job evicted Qwen4. Such jobs now wait while
  another model works.
- **The engine can count too much memory as free** (8.2 GiB, nvidia-smi 6.4, picture model
  loaded): it gave nothing back. The request is repeated in the engine's own numbers.

### 4. Two requests at once (2026-12-31), with Strata 0.1.100

**Garbled answers with 0.1.89, solved by the update to 0.1.100 (release 0.2.48).** In a long game, answers of
two joined requests turned into nonsense: an endless `<tool_call>`, "in on on in", or an end after one
character. Requests sent alone to the same engine were fine.

**Cause: a fault in Strata 0.1.89, in its fast word choice (`STRATA_VHEAD_BITPLANE`, on by default for this
GPU family).** The engine keeps one note per step size: "this step still has to calculate the scores of all
words". Single and joined requests share that note. When a single sampled request runs its first two-token
step, it clears the note for joined steps too, and these then pick words from old scores. The same fault is
reported for another trigger as Strata issue 10774; since release 0.2.39 each plan has its own note.

Test on a fresh engine: a joined pair, a single request with accepted-word guesses, then four joined pairs.
Version 0.1.89: 4 of 4 pairs broke, 0 of 4 with `STRATA_VHEAD_BITPLANE=0`. Version 0.1.100 with its normal
settings: 0 of 4, also none after the graphics memory was shrunk and grown again. It also read a 16,000-token
prompt correctly without `STRATA_PREFILL_LAYER_MAJOR=0`, at 2358 tok/s, so that setting is gone.

In the real game with 0.1.100: 4 joined pairs through the service were fine while the game ran and the
expert cache was at its smallest (1.3 GiB). Free RAM with the engine alone: 2.4 GiB, before 1.9 GiB.

The table below was measured with 0.1.89.

With `TEXT_SLOTS = 2` the scheduler keeps the last slot for interactive jobs. One run of
`src/two_slots.py` through the service, 9.8 GiB expert cache, no game running:

| | Writing | Reading |
| --- | --- | --- |
| Chat alone | 60-62 tok/s (54 after the busy phase) | 948-965 tok/s |
| Script alone | 118 tok/s | 1114 tok/s |
| Chat beside a long region text | 41-43 tok/s, answer in 3.7-4.4 s | 939-955 tok/s |
| That region text | 41.5 tok/s | 801 tok/s |

- One slot was not measured again on this PC. Section 3 has 45-54 tok/s (chat) and
  117-123 tok/s (script) on another rented PC, so the comparison is only approximate.
- The two slots take 0.85 GiB at 32k tokens. Peak 16.5 GiB with a 9.8 GiB cache, so the base
  is 6.7 GiB instead of 6.3.
- `STRATA_SLOT_KV_ELASTIC=1` (slot memory on demand) stays off beside `vram_elastic`.
