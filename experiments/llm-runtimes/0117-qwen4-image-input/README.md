# 0117 — Image input for Qwen4-35B-A3B (llama.cpp b13007)

**Status:** done
**Date:** 2026-12-05
**Author:** agent

## Question

Can the agentic model (`qwen4-35b-a3b-ud-q4kxl`, catalog `mmproj-F16.gguf`) take
images through the orchestrator on this machine (NVIDIA L4 22.5 GiB, 8 vCPU) with
the resolved ~15.9 GiB text budget? Specifically:

1. Where should the vision projector run (GPU vs CPU), and what does it cost in VRAM?
2. How many prompt tokens does an image cost, per size, so the service's
   CONTEXT_LIMIT check can count images conservatively?
3. Which formats does b13007 decode?
4. Can a tool result return an image (a render), and in which message shape?
5. Does b13007 bound thinking per request, so a reasoning call can never spend its
   whole `max_tokens` on thinking? (Part of the per-model reasoning default.)
6. End to end through `TextHost`: image description, a tool round with a returned
   PNG, an NPC line and a JSON card. Reasoning omitted (model default), `off` and
   `high`: latency, VRAM, correctness.

## Setup

- Windows Server 2022, L4 (0.54 GiB used at idle), llama.cpp b13007 CUDA 12.4 (managed
  runtime under `%LOCALAPPDATA%\EchoCradle\models`, used read-only), repo `.venv`.
- Server flags as the orchestrator builds them: `-ngl 99 -c 32768 -np 1 --jinja
  --reasoning-format deepseek --cache-ram 1024 --ctx-checkpoints 8 --fit off
  --n-cpu-moe N --override-tensor per_layer_token_embd=CPU`, plus `--mmproj …
  --mmproj-offload|--no-mmproj-offload --image-max-tokens 2048` for vision.
- Test images are drawn with the standard library (`src/test_images.py`): a scene (red square,
  blue circle, yellow triangle, the text "ECHO CRADLE") and a "render" (green cube
  on a grey floor, caption "RENDER 27"). JPEG/WebP variants come from Pillow in the
  cached 0110 worker venv (`src/make_formats.py`, read-only).

## How to run

From this folder (raw server probes, one llama-server each, always killed):

```
python src/probe.py --name none --projector none --ncmoe 20
python src/probe.py --name cpu --projector cpu --ncmoe 20 --sizes
python src/probe.py --name gpu_cap2048 --projector gpu --ncmoe 20 --sizes --tools -- --image-max-tokens 2048
python src/budget_probe.py
```

From `orchestrator/` (the repo-root folder shadows the package):

```
PYTHONPATH=. ../.venv/Scripts/python.exe ../experiments/llm-runtimes/0117-qwen4-image-input/src/live_check.py
```

Results land in `results/` (gitignored).

## Results

### Projector placement and VRAM (N = 20 MoE layers in RAM, ctx 32768)

| Projector | VRAM after load | Δ vs none | 1024×768 prompt | 1920×1080 | 2048² |
| --- | --- | --- | --- | --- | --- |
| none | 14.473 GiB | — | — | — | — |
| CPU (`--no-mmproj-offload`) | 14.474 | +0.00 | 26.2 s | 98.1 s | 303 s (4098 tok, uncapped) |
| GPU (`--mmproj-offload`) | 15.547 | +1.07 | 3.2 s | 7.1 s | 6.8 s (capped at 2048) |

The GPU projector peaks at +1.23 GiB after images with the 2048-token cap, and at
+1.52 GiB uncapped after a 4096-token image. The CPU projector is 8–45× slower,
so the decision is the GPU projector, with the catalog `placement.vision_vram_gib = 1.25`.
JPEG (baseline and progressive) costs the same as PNG.

### Image tokens (b13007, patch 32 px, cap 2048)

Image tokens ≈ `round(w/32)·round(h/32) + 2`, with a minimum of 11:

| Size | 32²/64² | 256² | 512² | 1024×768 | 1280×720 | 1920×1080 | 2048² | 4096×256 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Tokens | 11 | 66 | 258 | 770 | 882 | 2042 | 2027 (4098 uncapped) | 1026 |

The service estimates `min(ceil(w/32)·ceil(h/32), 2048) + 16` per image. That is never
below the measured count.

### Formats

PNG and JPEG work. WebP (lossy VP8, lossless VP8L, extended VP8X) fails with HTTP 400
"Failed to load image or audio file" (`failed to decode webp buffer`). The
orchestrator therefore accepts only PNG and JPEG, checked by content.

### Tool-result images

Two message shapes were tested:

- **A:** image parts inside the `tool` message.
- **B:** the tool's JSON text, followed by a user message carrying the image.

Both work: the model named the green cube and "RENDER 27" at `off` and at `high`.
Qwen4's template renders image parts within the tool response, so the orchestrator
uses shape A: the tool's JSON (with `"images": ["image i of n follows"]`) followed
by the image parts.

### Per-request thinking budget (`src/budget_probe.py`, hard counting prompt, `max_tokens` 1500)

| Mode | Budget field | Finish | Completion tokens | Answer | Wall |
| --- | --- | --- | --- | --- | --- |
| off | — | stop | 855 | long derivation | 36.8 s |
| low | none | **length** | 1500 | **empty** | 53.2 s |
| low | `thinking_budget_tokens` 256 | stop | 260 | "39" | 9.0 s |
| low | `reasoning_budget_tokens` 256 | stop | 262 | "**39**" | 9.0 s |
| high | none | **length** | 1500 | **empty** | 52.1 s |
| high | `reasoning_budget_tokens` 256 | stop | 401 | "**39**" + explanation | 13.9 s |

The table shows the failure the coordinator asked about: without a budget, thinking ate
the whole `max_tokens` and the answer was empty. b13007 honours the per-request
`reasoning_budget_tokens` (and its alias `thinking_budget_tokens`) without a
server flag. It ends thinking there and the model still answers. The
orchestrator therefore sends `max_tokens = answer budget + allowance` and
`reasoning_budget_tokens = allowance`, with the allowance set by mode: low 2048, high 8192.

### Live check through TextHost (`src/live_check.py`, real budget 15.884 GiB)

- **Placement:** the catalog placement with `vision_vram_gib` plans N = 20 (was
  18 without vision), for a planned 15.728 GiB VRAM.
- **Load:** warm, 14.4 s.
- **VRAM:** 16.03 GiB used after load (0.54 at idle, so the server uses 15.49 GiB).
  The peak over all calls was 16.14 GiB (15.60 GiB server), under the budget.
- `TextHost.vision` is True.

Wall times (s) per call. "Default" omits reasoning, so the model default `low`
applies. In the tool rows, a + b is round 1 (tool call) + round 2 (answer
after the image).

| Case | default (low) | off | high |
| --- | --- | --- | --- |
| NPC line (max_tokens 96) | 2.9 (51 tok, 89 thinking chars) | 2.7 (44 tok) | 3.1 (58 tok, 147 chars) |
| Describe 1024×768 PNG (200) | 8.4 (136 tok) | 4.8 (41 tok) | 7.9 (135 tok) |
| Tool round, render PNG returned (200) | 12.4 (6.0 + 6.4) | 7.6 (3.2 + 4.3) | 12.8 (6.4 + 6.3) |
| JSON-schema NPC card (300) | 5.8 (128 tok) | 5.9 (128 tok) | 28.8 (792 tok, 2571 chars) |

- **Correctness:** all 12 calls were right.
  - Every description named the red square, blue circle and yellow triangle, and quoted "ECHO CRADLE".
  - Every tool round called `render_preview(prop="crate_27")`. Each answer named a green box, crate or cube and "RENDER 27".
  - Every JSON card validated.
  - The script's first check wanted the word "cube" and so flagged two right
    answers ("green box", "green crate"); the check now accepts all three words.
- **Decode speed:** about 28 tok/s. An image adds about 3.3 s of prompt processing (812 prompt tokens).
- **Thinking is cheap on short tasks:** `low` and `high` thought only 14–423 chars
  per round here. Only the high-effort JSON card thought long (~650 tokens, +23 s).

## Conclusion

- The GPU projector is the default. It costs about 1.25 GiB of VRAM, and the
  catalog accounts for it (`vision_vram_gib`, full-GPU `vram_gb` 24.9). On the L4
  that moves two more MoE layers to RAM (N 18 → 20), at no measurable latency cost.
- Image tokens follow a 32 px grid with a 2048-token cap. The service's
  conservative estimate covers them.
- PNG and JPEG only: b13007 cannot decode WebP.
- Tools can return images; the orchestrator sends them inside the tool message.
- `reasoning_budget_tokens` makes the per-model default `low` safe. A thinking call
  can no longer return an empty answer. Under this placement, `low` adds about 0–4 s to
  short NPC, vision and tool calls compared with `off`.

## Open points

- llama.cpp warns that Qwen-VL needs at least 1024 image tokens for grounding
  tasks. Small images (< ~1024×1024) are below that. This does not matter for
  description, but bounding-box style prompts would need upscaling.
- Images returned by a tool are not in the service's pre-call CONTEXT_LIMIT
  estimate (they are unknown before the call). They are bounded by the 8-image
  request limit and the 2048-token cap.
- The service's remote-tool result timeout is 5 s. A real Blender render tool would
  need a longer, tool-specific bound.
