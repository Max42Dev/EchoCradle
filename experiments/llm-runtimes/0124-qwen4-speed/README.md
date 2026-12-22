# 0124 — Speeding up Qwen4 for the game

**Status:** running
**Date:** 2026-12-22
**Author:** agent

## Question

Which llama.cpp settings make the orchestrator's Qwen4 (`qwen4-35b-a3b-ud-q4kxl`) faster on
the game's own calls, inside the same 10 GiB VRAM cap and without changing the weights?

## Setup

- **OS:** Windows Server 2022, **GPU:** NVIDIA L4 23 GB, **CPU:** EPYC 7R13 4 cores / 8
  threads, **RAM:** 31.5 GiB
- **Runtime:** llama.cpp b13007 (before) and b13603, win-cuda-12.4-x64
- **Flags:** those of `TextHost` (5 slots, 32k context, vision projector on the GPU)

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
