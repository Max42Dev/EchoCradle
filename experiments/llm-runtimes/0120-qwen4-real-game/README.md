# 0120 — Qwen4-35B-A3B in the real game (built player, next-area smoke)

**Status:** done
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
