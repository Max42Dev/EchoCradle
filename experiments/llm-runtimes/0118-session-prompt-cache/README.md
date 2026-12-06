# 0118 — Session-tied prompt caching (Qwen4 on the L4)

**Status:** done
**Date:** 2026-12-05/06
**Author:** agent

## Question

Some LLM calls of the game are one-shots (item text, world generation), others go
back and forth (NPC conversations, agent loops). With TextHost's llama-server
(one slot, `--cache-ram 1024 --ctx-checkpoints 8`), what does a one-shot in the
middle of a long conversation cost the conversation's next turn, and which
llama.cpp b13007 setup keeps conversations cached without costing VRAM?

The KV cache *inside* a request cannot be switched off and is not the issue; the
question is whether a request's cached prefix is **kept** for the next request.

## Hypothesis

A one-shot replaces the only slot's KV, so the next turn re-processes the whole
history (~25 s for 10k tokens at ~400 tok/s) unless the host-RAM prompt cache
restores it. A second slot reserved for one-shots (routed with `id_slot`) keeps
the conversation in VRAM; Qwen4's KV is small (0.027 GiB per 1k tokens).

## Setup

- **Hardware:** NVIDIA L4 (23 GiB, WDDM, ~0.5 GiB desktop), EPYC 7R13 4C/8T, 31.5 GiB RAM.
- **Runtime:** llama.cpp b13007 CUDA 12.4 (`runtime-llama.cpp-b13007-win-cuda-12.4-x64`).
- **Model:** `qwen4-35b-a3b-ud-q4kxl` + `mmproj-F16.gguf`, TextHost's flags:
  `-ngl 99 -c 32768 --reasoning-format deepseek --jinja --fit off --n-cpu-moe 20
  --override-tensor per_layer_token_embd=CPU --mmproj … --mmproj-offload
  --image-max-tokens 2048`, plus each configuration's slot/cache flags. Working set
  trimmed after load as TextHost does. Reasoning off (`reasoning_effort: off` +
  `enable_thinking: false`), seed 7.
- **Workload (`src/cache_bench.py`):** NPC "Ilse": system prompt + 6 document turns
  (~9.3k tokens), then short turns (+53 tokens each; the stored assistant reply
  differs from the generated token, so the cached sequence diverges at the end of
  the previous prompt — the realistic case, needs a context checkpoint on this
  hybrid model). One-shots: different system prompt, ~1.2k tokens, 24 tokens out.
  A second NPC "Brann" (~6k tokens) alternates with Ilse at the end. Each call
  measures wall time with `max_tokens` 1 (= time to first token: queue + cache
  restore + prompt processing) and `timings.prompt_n` (tokens re-processed).

## How to run

```bash
# from this folder; refuses to start while a llama-server holds the GPU
PY=../../../.venv/Scripts/python.exe bash src/run_all.sh
# the implemented path (TextHost, conversation_id), from orchestrator/:
../.venv/Scripts/python.exe ../experiments/llm-runtimes/0118-session-prompt-cache/src/live_host.py
```

## Results

TTFT in seconds (tokens re-processed). Warm page cache except the first cold
prefill; VRAM = `nvidia-smi` used minus idle after load.

| Config | VRAM GiB | turn (no one-shot) | one-shot | turn after 1 one-shot | turn after 3 one-shots | NPC B cold | Ilse after B | B again |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| (a) today: `-np 1`, cram 1024, ckpt 8 | 15.55 | 1.0 (53) | 6.5 | **28.9 (9511)** | 28.7 (9617) | 29.1 | 28.8 (9670) | 18.1 (6006) |
| (b) (a) + one-shots `cache_prompt: false` | 15.55 | 0.9 (53) | 5.6 | 1.1 (53) | 31.1 (9630) | 31.0 | 31.0 (9683) | 20.0 (6019) |
| (c1) `-np 2 -c 65536`, `id_slot` routing | 16.40 | 0.9 (53) | 7.4 | 1.1 (53) | 1.0 (53) | 31.1 | 31.0 (9683) | 19.9 (6019) |
| (c2) `-np 2 -c 65536`, server picks slot | 16.40 | 0.9 (53) | 8.1 | 1.2 (53) | 30.4 (9630) | 29.0 | 1.1 (53) | 1.0 (53) |
| (c3) `-np 2 -c 32768 --kv-unified --no-cache-idle-slots`, routing | 15.62 | 1.0 (53) | 6.7 | 1.0 (53) | 1.1 (53) | 32.1 | 32.1 (9683) | 20.4 (6019) |
| (d) `-np 1`, cram 2048, ckpt 2 | 15.50 | 1.0 (53) | 8.0 | 1.2 (53) | 1.1 (53) | 30.8 | 1.1 (53) | 1.1 (53) |
| (e) (c3) with a 10k pool (overflow) | 14.92 | 0.9 (53) | 7.2 | 29.0 (9511) | 30.5 (9630) | 30.5 | 30.7 (9683) | 19.4 (6019) |
| **(f) (c3) + cram 2048, ckpt 2** | **15.62** | 0.9 (53) | 7.3 | **0.9 (53)** | **1.0 (53)** | 30.8 | **1.1 (53)** | **1.1 (53)** |

Observations:

- **(a) today:** every one-shot costs the conversation a full re-prefill (29 s).
  The RAM prompt cache works with `--mmproj` loaded, but each saved state carries
  its 8 checkpoints (~63 MiB recurrent state each): the 9.5k conversation's entry
  is **736–740 MiB**, so the 1 GiB cache evicts it for the next one-shot's entry
  (`making room for prompt cache entry, removing oldest entry (size = 736.415 MiB)`).
  Without the post-load working-set trim, saving that entry also stalled the
  one-shot by 15 s (RAM pressure; `a_today_untrimmed`).
- **(b)** survives one one-shot by luck of the LRU, not three.
- **(c1)** fixes one-shots but costs a full second KV (+0.85 GiB, measured; the
  planner predicts +0.86 = 32k × 0.027) — on the 15.38 GiB budget that moves 2 more
  expert layers to RAM (N 21 → 23).
- **(c2)** the server's similarity selection keeps two *conversations* apart, but
  LRU hands a conversation's slot to the 2nd one-shot in a row.
- **(c3) unified pool:** two slots over one 32k KV pool: same protection as (c1)
  for **+0.07 GiB** (the second slot's recurrent state). With `--cache-idle-slots`
  (default) the idle conversation would be saved and cleared on every new task.
- **(d)** two checkpoints shrink entries to ~0.45 GiB; with a 2 GiB cache both
  NPCs and four one-shots stay restorable (restore ≈ 0.1 s). Still LRU: a burst
  of one-shots would evict conversations.
- **(e) overflow** (conversation 9.5k + one-shot 1.1k > 10k pool): no error; the
  one-shot succeeds and llama-server drops the idle conversation (next turn
  re-processes). Graceful.
- **(f)** combines both: conversations stay in VRAM next to any number of
  one-shots, and a second NPC conversation is swapped through the RAM cache in
  ~1 s. Checkpoint reuse is unaffected by 2 checkpoints (turns re-process 53
  tokens); `--checkpoint-min-step` (default 8192) did not prevent the
  end-of-prompt checkpoint.
- Small-batch prompt processing with CPU experts: ~55 tok/s for a 53-token turn
  (0.95 s), vs 300–400 tok/s for long prompts; turn TTFT is ~1 s floor here.

### Implemented path (TextHost, `conversation_id`)

`src/live_host.py`: TextHost from this checkout with the L4's resolved budget
(15.38 GiB → planner N = 21, predicted 15.24 GiB VRAM), Qwen4 + mmproj, calls via
`TextHost.chat(..., conversation_id=...)`. Load 11.8 s (warm), VRAM **15.12 GiB**
after load, **15.24 GiB** at the end (= the plan); `/slots` reports two slots of
32768 over one pool.

| Step | TTFT s |
| --- | --- |
| conversation cold (9.3k tokens) | 38.4 |
| turns 1–3 | 0.96 / 1.01 / 0.96 |
| one-shot (1.2k tokens, 24 out) | 6.0 |
| **turn after 1 one-shot** | **0.97** |
| one-shots 2–4 | 7.2 / 7.6 / 7.0 |
| **turn after 3 one-shots** | **1.00** |
| NPC B cold (6k) | 31.4 |
| **Ilse after B** / B again | **1.11** / 1.16 |

Functional checks in both slots: a streaming tool turn with reasoning `low` in the
conversation slot called `get_weather` and answered with its result (40.6 s
incl. thinking and 200 answer tokens; `reasoning_content` stayed out of the
text); a JSON-schema one-shot returned schema-valid JSON (2.8 s); an image
one-shot described the image (1.2 s); the next conversation turn after them
took 1.9 s (its history differed from the tool turn's).

## Conclusion

`promising` → implemented. TextHost runs **two slots over one unified KV pool**
(`-np 2 --kv-unified --no-cache-idle-slots`, `-c` = the window) with
`--ctx-checkpoints 2 --cache-ram 2048`; a text call that names a
`conversation_id` runs in slot 0, one-shots in slot 1 (`id_slot`). No extra KV
VRAM (+0.07 GiB recurrent state, inside the catalog base's measured slack);
`host_ram_gib` +1 GiB for the larger prompt cache.

## Next steps

- [ ] More than two NPCs alternating: entries ~0.45 GiB per 10k tokens; 2 GiB
      holds ~3 conversations plus one-shots. A third slot would keep a second
      conversation in VRAM for +0.07 GiB if needed.
- [ ] Non-placement models (Granite etc.) also run two slots; their catalog
      `ram_gb` does not model the prompt cache (pre-existing).

## Links

- Placement and prompt-cache RAM: `../0115-qwen4-35b-a3b-placement/`
- Wire field: `docs/SERVICE_USAGE.md` (`conversation_id`)
