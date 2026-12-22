# EchoCradle

An RPG where **local AI models** generate the content: narrative, images, 3D assets,
levels, and NPC/monster AI. Built with **Unity** on **Windows**, driven by local
MCP servers and agent skills.

## Vision

| Content type | Local AI stack |
|--------------|----------------|
| Lore, dialogue, quests, item text | Ollama (local LLM) |
| Character art, textures, icons | ComfyUI (Stable Diffusion) |
| 3D models, props, environments | Blender + Blender MCP |
| Levels & dungeons | Procedural generators (C#) + LLM design |
| NPC / monster AI | Behavior trees + local LLM for dialogue/intent |

Everything runs **locally** — no cloud APIs required.

## Repository Layout

```
.github/
  skills/                 # Agent skills (Unity, Blender, AI, review, testing, git)
  copilot-instructions.md # Always-on project guidance
.vscode/
  mcp.json                # Local MCP server configuration
docs/
  SETUP.md                # Full environment setup guide
Unity/                    # Unity 6000.6.3f1 game (Game.unity)
```

## Getting Started

See **[docs/SETUP.md](docs/SETUP.md)** for the complete setup guide, including
installing Unity, Blender, Ollama, ComfyUI, and wiring up the MCP servers.

The Unity game lives in `Unity/`. `Game.unity` (its only scene) is the main
menu and RPG runtime: new world, loading per-story save slots including older
snapshots, fullscreen/voice toggles. Every entity is a generated 3D model;
characters are rigged and animated in the background. Default configuration **resolves and runs locally** on hardware that fits:
pipelines are operationally eligible, while **none is cleared for distribution**
under the [complete-stack audit](docs/PIPELINE_ELIGIBILITY.md#operational-vs-distribution-eligibility);
audit findings surface as resolution warnings.

The runtime uses Strata (text), llama.cpp (Dust 3D objects) and sherpa-onnx, not the vision table's Ollama authoring
stack. One [startup configuration](docs/ORCHESTRATOR_CONFIGURATION.md) controls
pipeline selection, resource reserves, background provisioning and managed cache
policy. Run `python -m orchestrator.configuration_gui` (or installed
`echocradle-config`) to inspect/edit it without Unity or inference startup.
Its lazy managed cleanup backend makes **Delete unused models** available on a
valid resolvable draft, with preview and confirmation; ordinary configuration
operations do not open managed storage. Packaged text URLs are revision-pinned,
and model/runtime downloads enforce supplied SHA-256s and exact published sizes.
That artifact binding does **not** clear the remaining complete-stack audit.
See [package overview](orchestrator/README.md) and
[service usage](docs/SERVICE_USAGE.md).

Python applications use `ServiceClient.start_owned(config_path=...)` or `attach(...)`
off the UI thread. Unity's `--orchestrator-config` supplies the same file;
`--text-only` changes interaction, not pipeline selection. Service liveness,
configuration readiness and installed/loaded models are distinct. AI downloads or
warmup must not gate entering the game; requests need pending/error UI or scripted
fallbacks. Visual roles resolve to CPU `placeholder-*` pipelines (labelled boxes,
placeholder images and motion) or to cached visual workers when present. Automatic
visual-stack provisioning and real generated character assets are not claimed.

## Skills

Agent skills live in `.github/skills/` and load on demand:

- `unity-csharp-development` — gameplay code conventions
- `unity-mcp-editor-control` — drive the Unity Editor via MCP
- `blender-mcp-asset-pipeline` — 3D asset creation & export
- `local-llm-content-generation` — narrative/content via Ollama
- `local-image-generation-comfyui` — game art via ComfyUI
- `procedural-level-generation` — dungeon/terrain generators
- `npc-monster-ai` — behavior trees, perception, LLM agents
- `csharp-code-review` — review checklist
- `unity-testing` — EditMode/PlayMode tests
- `git-workflow` — commits, LFS, branching

## MCP Servers

Configured in `.vscode/mcp.json` (all local):

| Server | Purpose |
|--------|---------|
| `blender` | 3D modeling & export |
| `unity` | Unity Editor control |
| `comfyui` | Local image generation |
| `ollama` | Local LLM inference |
| `filesystem` | Scoped file access |
| `git` | Repository operations |
| `memory` | Persistent knowledge graph |
| `sequential-thinking` | Structured reasoning |
| `fetch` | Web content retrieval |

## License

See [LICENSE](LICENSE).
