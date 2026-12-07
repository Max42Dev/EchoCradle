# 0120 — Qwen4-35B-A3B in the real game (built player, next-area smoke)

**Status:** done (part 2: 2026-12-07)
**Date:** 2026-12-06
**Author:** agent

## Question

Qwen4-35B-A3B (UD-Q4_K_XL, VRAM+RAM placement) is now the configured agentic model,
with session prompt caching (0118), the eviction/reload policies (0119), reasoning
`low` by default and a 120 s in-game LLM deadline. How does the real game behave on
this machine compared with the Granite baselines of exp. 0113?

## Setup

- Built player `Unity/Builds/Windows/EchoCradle.exe` from main 721f3e9 (contains
  `ConversationKey`), committed `OrchestratorGame.json` (Qwen4 `:cuda`, DreamShaper,
  TripoSG, UniRig retarget animation, Kokoro/SenseVoice on CPU).
- Machine: Windows Server 2022, NVIDIA L4 22.5 GiB, 31 GB RAM, 8 vCPU, VM disk
  capped at ~0.13 GiB/s.
- `src/run_nextarea.sh new <out>`: `--scene-asset-smoke --scene-asset-smoke-nextarea`
  on a new world (theme "Overgrown clockwork marsh kingdom", seed 4242), samples GPU
  memory and free RAM every 10 s, and captures llama-server's timestamped log through
  `ECHOCRADLE_TEXT_DEBUG_DIR`.
- The smoke: create the world → prepare all region assets behind the loading screen →
  chat with an NPC while the frontier region is being authored → chat again while a
  background mesh is built → wait until the frontier region is prepared → travel.
- Results (gitignored): `results/nextarea-new-world/` (scene-asset-smoke.json,
  player.log, llama-server.log, resources.csv, screenshots). A first load-mode run
  (`results/nextarea-run1/`) stopped early: the copied save had no unlocked frontier exit.

## Results

| Step | Qwen4 (this run) | Granite baseline (0113, 2026-11-30) |
| --- | --- | --- |
| World authoring (2 calls) | 82 s + 76 s (1.5k/1.6k tokens, 22–25 tok/s) | – |
| Enter world (all assets ready) | 2559 s, 9 entities, 11 generation calls | 1168–1171 s, 8–9 models, **no animation yet** |
| Chat during frontier authoring | **236.5 s, timed out → scripted fallback** | 21.7–54 s |
| Frontier authoring | 353.7 s (incl. reload + chat) | 40–76 s |
| Chat during background mesh | **122.9 s, timed out → scripted fallback** | 258.6 s (answered) |
| Frontier region prepared (9 models) | 1943 s, waited 1742 s | 969–1431 s, waited 843–1167 s |
| Travel through prepared exit | 0.3 s, no loading screen, 0 generation calls | 0.26–2.3 s |
| Animation | 1 of 4 characters animated (289.8 s); 3 static after 2 attempts each, `HOST_FAILED (inference)` | (animation added 2026-12-01: 3/3 animated, ~290 s each) |

The animation failures are a rig-retarget limit, not an LLM effect (follow-up 3).
Peak GPU 16.3 GiB (LLM resident), minimum free RAM 11.2 GiB. The smoke reports
`success=false` only because the second chat returned the same (fallback) reply.

### Why the chats timed out: the first prompt after a reload runs at ~6 tok/s

llama-server.log shows four server starts. After the first (cold) start the LLM was
evicted for the visual workers (as designed: TripoSG does not fit beside it) and
restored twice for the chats:

| Start | Load | First request | Later requests |
| --- | --- | --- | --- |
| 09:44 (game start) | 11 s | prompt 159 tok at **12 tok/s** | prompt 380 tok at 64 tok/s, gen 23 tok/s |
| 10:27 (chat 1) | **114 s** (weights 58 s, mmproj 49 s) | prompt 706 tok at **6.4 tok/s** → cancelled at the 120 s deadline before the first token | frontier authoring: prompt 576 tok at 67 tok/s, gen 26 tok/s (2680 tokens, 112 s) |
| 10:34 (chat 2) | **88 s** | cancelled at the deadline after 30 s of prompt processing | – |

So the 120 s deadline is spent on the reload plus a first prompt that is 10× slower
than the next one. The slow part is not generation and not thinking: the request is
still in prompt processing when it is cancelled. The CPU-side tensors are mmapped;
the per-layer token-embedding ("engram") table (`per_layer_token_embd`, 11.5 GB,
`-ot ...=CPU`) is read row by row per prompt token, and with the GGUF pushed out of the
page cache by the visual workers each row is a random page fault on a 0.13 GiB/s disk.
The page-cache warmer (0119) deliberately skips exactly these lazily read tensors,
which matches its "no measured gain". llama.cpp itself warns: "tensor overrides to CPU
are used with mmap enabled - consider using --load-mode none".

### Language drift in authored text

Qwen4 at `low` leaked Chinese tokens into 3 of the 4 authored records:
`"blooming reeds in the死死死"` (campaign premise, copied into the player character),
`"winding a绳"` (situation) and `"reveals the miscount's周期"` (region interaction
hint). These passed schema validation and are shown in the game log. Granite never did
this in 0113.

### What worked

- Travel through the prepared exit stays instant (0.3 s, no loading screen, no
  generation), the frontier region was authored ahead and all its models prepared.
- Authored content is rich and on-theme (screenshots 09–15); generation with the LLM
  warm runs at 22–26 tok/s, prompt processing at 64–67 tok/s.
- Conversation routing works: chats used slot 0, one-shot authoring slot 1.

## Conclusion

On this 31 GB / L4 machine, Qwen4 makes the game **worse** than Granite for anything
interactive: every LLM call that follows a 3D job pays a 88–114 s reload plus a
cold first prompt, so NPC chats during world preparation always hit the 120 s deadline
and fall back to scripted lines. Asset preparation and travel are unaffected by the
LLM change (their slowdown vs. 0113 is the animation stage added on 2026-12-01).

## Follow-ups (not done here)

1. **Cold first prompt**: measure `--load-mode none` (read CPU tensors sequentially
   at load instead of faulting them per token) and/or warming the engram rows of
   frequent tokens; compare reload + first-prompt time after a TripoSG job.
2. **Language drift**: reject records containing CJK (or any script outside the
   game language) in validation and retry, and/or ban those tokens via the request
   grammar/logit bias; check Qwen's recommended `presence_penalty` for quantised models.
3. **Animation failures**: rerunning Aldric's stored mesh alone through the service
   (`ECHOCRADLE_VISUAL_DEBUG_DIR`, `results/anim-repro/`) fails the same way after
   225 s: UniRig rigs it, but `retarget_motion.py` raises "Cannot distinguish spine and
   two legs from rest positions". A retarget/topology limit on these meshes (Aldric
   stands inside a ring of vines), not the LLM change, but 3 of 4 characters static
   costs ~2 × 2 failed attempts of the prep time.
4. Consider keeping Granite (or a smaller dense model) as the interactive NPC model
   on this machine and Qwen4 for heavier agentic work, or a bigger machine
   (≥ 64 GB RAM) where the GGUF stays cached.

## Part 2 (2026-12-07): the LLM stays loaded during play

User requirement: the LLM is not unloaded during play, only in the "waiting room" (the
loading screen before an area); 3D work runs during play only if it fits beside the LLM.
Scheduler change (d8a7287): background work never evicts interactive models; only
`blocking` work (behind a loading screen) may, and only while no interactive job waits.

### Two long runs exposed a deadlock

| Run | What happened |
| --- | --- |
| `results/resident-llm-1` (new world, 93 min) | During play the LLM stayed loaded: background 3D waited ("needs 3.4 GiB, 0.1 GiB free"), chat 2 answered in **11.9 s** (chat 1: 168.7 s, queued behind the background frontier authoring on the same model). Travel prepared the frontier behind the loading screen (1722 s). After arrival the chat waited the full 600 s queue limit: the LLM never loaded again although the GPU was nearly empty. |
| `results/resident-llm-2` (same save, killed after 47 min) | With `ECHOCRADLE_SERVICE_LOG` the cause showed: the LLM needed **15.242 GiB**, the live budget was **15.235–15.239 GiB** — every chat and the frontier authoring waited for 7 MiB, forever. |

Cause: the VRAM/RAM split of a placement-aware model was planned once, at startup, for
exactly the measured budget; the budget then drifts by MiBs (game, drivers, idle CUDA
contexts), and the split never fits again after an eviction. Run 1 also showed that a
director beat adding a prop mid-play opened a "New things appeared" loading screen,
which evicted the LLM during play.

### Fixes

- Orchestrator: the split is planned 0.5 GiB below the budget (`PLACEMENT_HEADROOM_GIB`),
  and admission re-plans it at every load: the resolved split is the upper bound; if
  evicting idle models cannot make it fit, the load takes the VRAM free now (more expert
  layers in RAM) instead of waiting. A role that needs none of a resource skips that
  check (CPU-only TTS had waited a minute "for VRAM" while the LLM loaded).
  The service log records admissions (evictions, planned split) and interactive waits.
- Game: a loading screen that generated anything (and always the first one) ends only
  after the LLM answered a warm-up request with ~1000 tokens of the region's text (10 min
  deadline, one-shot structured call; the conversation session is not open yet on the
  first screen). Things added mid-play stay hidden (never a box) and are prepared in the
  background first; no mid-play loading screen.
- Tests: `src/run_quick.sh <save> <out>` (`--scene-asset-smoke-quick`, ~13 min): no
  background preparation; chat; travel to a prepared neighbour with one model dropped
  (one generation behind the loading screen); chat twice. Both run scripts now start the
  player windowed (1280×720).

### Quick runs (same save, `results/quick-*`)

| Step | quick-1 (no entry warm-up) | quick-3 (warm-up failed: no session) | quick-4 (all fixes) |
| --- | --- | --- | --- |
| Enter (incl. warm-up) | 2 s (nothing generated) | 250 s, warm-up `NO_SESSION` | 517 s, warm-up **287 s** |
| Chat before travel | 268.2 s (startup load + cold prompt) | 120.8 s (deadline, fallback) | **71.1 s** |
| Travel, 1 generation | 403 s, warm-up hit its 120 s deadline | 328 s, warm-up cancelled | 393 s, warm-up **142 s** |
| Chat after travel | 40.7 s | 154.9 s (waited for the reload) | **24.6 s** |
| Chat again | 10.4 s | 12.6 s | **11.5 s** |

In quick-4 the LLM was evicted exactly once, by the travel's blocking image job inside
the loading screen, and was loaded for every chat.

### What still costs time: cold weights after a reload

After every reload the first prompt is slow because the expert weights in RAM come back
from the VM disk (~0.13 GiB/s) page by page: the warm-up's 435 prompt tokens ran at
**3.5 tok/s** (123 s), the next chat's 1694 tokens at 29 tok/s, later prompts at
55–230 tok/s; decode stays ~22 tok/s. The warm-up moves most of this behind the loading
screen but does not finish it. On this 31 GB machine the 3D workers push the GGUF's pages
out of the file cache, so every waiting-room reload pays it again.

### Follow-ups

1. Cold weights: compare `--load-mode none` (sequential read at load), skipping
   `_trim_working_set`, and a longer warm-up, measured with `run_quick.sh`.
2. A chat waits for background LLM work (frontier authoring) on the same model
   (chat 1 of run 1: 168.7 s). llama-server already runs 2 slots; the scheduler could run
   an interactive text job beside a background one.
3. The player character of this world ("Aldric") cannot be animated: UniRig rigs it, but
   the retarget fails ("Cannot distinguish spine and two legs from rest positions"), so it
   stays static after two attempts. A mesh regeneration with another seed when rigging
   fails would likely fix it.
