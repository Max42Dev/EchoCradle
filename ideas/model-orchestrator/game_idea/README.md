# EchoCradle — Local AI RPG Design

**Summary:** A persistent, original, setting-flexible RPG in which a local AI narrator develops adventures around player choices, while local character agents and generation tools bring the world to life.

**Status:** exploring — proposed design, not an implementation claim.

## The idea, clarified

The player describes the kind of world and character they want through voice or text. A local narrator develops a small, playable starting area, its people, and several unresolved situations. The player explores and acts freely. Characters pursue their own goals, remember what they experience, and respond to the player. The narrator follows the resulting events and introduces opportunities, complications, and new places without following a fixed plot.

Local models produce dialogue, descriptions, images, and, where supported, models, animation assets, and audio. The **existing Python Model Orchestrator supplies local AI capabilities, including bounded agentic LLM/tool execution**; a **game-side director role coordinates the adventure using that service**, not a second model service. Unity presents and simulates the playable world. Validated JSON records preserve its people, places, assets, and history.

> The AI proposes what could happen. The game resolves what actually happens. The narrator tells the story of those consequences.

## Read by level

“Levels” here mean increasing design detail, not character progression levels.

| Level | Document | Question answered |
| --- | --- | --- |
| 0 — Vision | [vision.md](vision.md) | What experience are we making? |
| 1 — Game | [gameplay.md](gameplay.md) | What does the player do, and what makes it a game? |
| 2 — Systems | [architecture.md](architecture.md) | How do the narrator, agents, tools, and engine cooperate? |
| 2 — AI service | [model-orchestrator-role.md](model-orchestrator-role.md) | What is the existing Model Orchestrator, and what belongs inside it? |
| 3 — AI API | [model-orchestrator-api.md](model-orchestrator-api.md) | What could its unified capability API look like? |
| 3 — Contracts | [state-and-agents.md](state-and-agents.md) | What is stored, who may change it, and what can agents know? |
| 3 — Progression | [skills-and-progression.md](skills-and-progression.md) | How do generated stats and skills obey fixed, shared advancement rules? |
| 3 — Production | [world-and-assets.md](world-and-assets.md) | How does an idea become a playable place? |
| 4 — Delivery | [roadmap.md](roadmap.md) | What should be built and measured first? |
| Optional example | [example-scenario.md](example-scenario.md) | How might these systems combine in one possible adventure? |

## Principal design decisions

- **No fixed narration does not mean no rules.** Original rules, world constraints, and consequences remain stable.
- **Generated vocabulary, fixed progression.** The narrator invents setting-appropriate attributes, skills, and resources; the same check, unlock, XP, level, and point rules govern players, NPCs, and monsters.
- **One identity per agent, not one model per agent.** NPCs share local inference capacity and receive time-sliced turns.
- **The trusted director journal consumer receives all durable gameplay events**, not every frame, physics contact, or animation update. Player-facing narration receives only disclosure-filtered, committed facts.
- **NPC autonomy is real but bounded.** The director can offer goals and opportunities; ordinary characters may refuse according to their motives.
- **Agents own their authored intent and permitted character data.** They request changes through typed tools; they never edit arbitrary files or award themselves outcomes.
- **Generate a local frontier, not an entire planet.** Establish distant lore provisionally and expand playable space as needed.
- **Playability precedes bespoke assets.** A consistent proxy starting area is preferable to waiting for unique meshes before starting.
- **All gameplay inference stays on the device.** No cloud AI or remote inference fallback. A no-download installed session is a target that requires an explicit preparation gate and disabled network provisioning; the current service does not guarantee it.

## Current foundation versus proposal

| Area | Existing evidence | What this plan adds |
| --- | --- | --- |
| Interview | Voice/text interview experiments and Unity character-flow work | Confirmed campaign brief and playable-world handoff |
| Local inference | Orchestrator service, clients, configuration, resource admission | Game-level agent scheduling and narrative priorities |
| Visual generation | Character/image/3D/animation experiments | Reliable runtime asset publication and world assembly |
| Simulation | Unity project and integration work | Authoritative RPG actions, encounters, agents, and persistence |
| Distribution readiness | Eligibility and provisioning audits exist | Verified, redistributable, fully local product pipelines |

An experimental result is not proof that a capability is available through the public game service. The current documentation reports default pipelines, including text/speech, as runnable for development but **none cleared for distribution**; public visuals are placeholders or cached workers, not an audited stack. Fixture play is possible as a contract test; it is not a live AI demo. Require an audited, anonymously automatically obtainable, EU/commercially usable *complete* dependency stack before advertising any live modality. Do not bypass the gates for a demo.

## Relationship to existing plans

- [Configuration](../../configuration.md): use its proposed typed JSON source-of-truth direction here; Unity objects are disposable views, with ScriptableObjects only as optional authoring adapters.
- [Git-backed state](../../git-state.md): remains an exploration, not a dependency of the first playable slice.
- [Earlier Model Orchestrator design](../modelorchestrator.md): historical service concept. The [role clarification](model-orchestrator-role.md) distinguishes current implementation from target scope; the [API sketch](model-orchestrator-api.md) is proposed, not today's wire contract.
- [Unity character flow](../../../docs/UNITY_CHARACTER_FLOW.md), [service](../../../docs/ORCHESTRATOR_SERVICE.md), [pipeline eligibility](../../../docs/PIPELINE_ELIGIBILITY.md), and [visual API status](../../../docs/VISUAL_GENERATION_API.md): implementation evidence and constraints.

This folder is a proposal and does not silently replace global project instructions or declare the existing configuration/save explorations accepted.

No example setting, occupation, conflict, or asset list restricts the game. The optional scenario is a test fixture, not a required campaign or plot.