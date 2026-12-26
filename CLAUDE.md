# EchoCradle — Claude Code notes

Project rules live in the shared Copilot instructions (kept as the single source):

@.github/copilot-instructions.md
@.github/instructions/csharp.instructions.md
@.github/instructions/python.instructions.md

Domain skills are in `.github/skills/`; `.claude/skills` is a local directory
junction to it (gitignored), so they load as Claude Code skills.

## Commands

Run from the stated directory; the repo-root `orchestrator/` folder shadows the
package, so pytest must run from inside `orchestrator/`.

| Task | Command (cwd) |
| --- | --- |
| Orchestrator tests | `../.venv/Scripts/python.exe -m pytest tests -q` (`orchestrator/`) |
| Config GUI | `.venv/Scripts/python.exe -m orchestrator.configuration_gui` (`orchestrator/`) |
| Models to the rented PC's local SSD (after each start, as administrator) | `powershell -ExecutionPolicy Bypass -File tools/setup_fast_disk.ps1` (root) |
| Timeline of the last game run | `../.venv/Scripts/python.exe -m orchestrator.timeline` (`orchestrator/`) |
| Keep an orchestrator running for many game starts (Ctrl+C stops it; restart it only when it changed) | `../.venv/Scripts/python.exe -m orchestrator.service --standalone --port 5010 --config-path ../Unity/Assets/Data/OrchestratorGame.json` (`orchestrator/`) |
| Start the game against it | `Unity/Builds/Windows/EchoCradle.exe --orchestrator 127.0.0.1:5010` (root) |
| Tool bindings check | `dotnet run --project tools/ToolDefinitions/ToolDefinitions.csproj -- --check` (root) |
| Regenerate bindings | same without `-- --check`; commit the `.g.cs` with its source |
| Unity EditMode tests | `"C:/Program Files/Unity/Hub/Editor/6000.6.3f1/Editor/Unity.exe" -batchmode -nographics -projectPath Unity -executeMethod EchoCradle.Editor.ProjectTests.Run -logFile <scratch>/unity.log` (root; Editor closed). Results in `Unity/Logs/project-nunit-tests.xml`. **Never use `-runTests`**: UTF's prebuild hangs in `PerformanceTesting.TestRunBuilder` (see `Unity/Assets/Tests/Editor/README.md`). |

## Layout

- `Unity/` — Unity 6000.6.3f1 game. One scene, `Game.unity` (menu, save slots,
  voice interview, RPG runtime with generated 3D models and animated characters).
  Code in `Assets/Scripts/{Interview,Orchestration,CharacterPreview,Rpg}`.
  Config JSON in `Assets/Data/` (`OrchestratorGame.json` selects pipelines).
  Every prompt is a file in `Assets/Data/Prompts/` (see its `README.md`), never in C#.
- `orchestrator/` — Python local-model service (Strata, sherpa-onnx, visual
  workers), REST/WebSocket loopback API used by Unity.
- `ideas/` — design docs; start at `ideas/model-orchestrator/game_idea/README.md`.
- `docs/` — implementation status, eligibility audits, setup.
- `experiments/NNNN-*` — numbered feasibility experiments (results not committed).

## Gotchas

- `Unity/Assets/Data/OrchestratorGame.resolved.json` is rewritten by hardware
  probes; don't commit probe-only churn.
- Eligibility gates (EU/commercial, anonymous download, complete stack) are a
  deliberate project constraint — never bypass them for a demo.
