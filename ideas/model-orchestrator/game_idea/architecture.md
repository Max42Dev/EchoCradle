# Level 2 — System Architecture

**Summary:** Separate adventure direction, character agency, authoritative simulation, and hardware scheduling so local AI can enrich the game without owning unchecked execution.

**Status:** exploring — interfaces below are proposed, not existing APIs.

The **Model Orchestrator** is the existing local Python service, not the narrator or another game-management layer. It provides agentic language/tool execution as well as speech and asset-generation capabilities. The game director and character agents are application roles consuming it. See [identity and role](model-orchestrator-role.md) and the [proposed API](model-orchestrator-api.md).

## Responsibilities

| System | Owns | Does not own |
| --- | --- | --- |
| Unity client | Controls, presentation, navigation, animation, interaction UI | Persistent truth hidden only in scene objects |
| Game simulation | Rules, world clock, action resolution, durable events | Inventing dialogue or arbitrary lore |
| Progression service | Manifest validation, episode XP, level thresholds, point ledgers, skill unlock/rank transactions | Inventing vocabulary or granting arbitrary agent-authored bonuses |
| Game director | Campaign context, pacing, situations, generation requests | GPU residency, silent changes to resolved outcomes |
| Character agents | Personality, subjective memory, goals, proposed actions | Other characters' private knowledge or arbitrary save access |
| World/asset workers | Bounded structured generation tasks | Activating their own output in the live world |
| Model Orchestrator | Eligible local pipelines, bounded agent/tool execution, speech/assets, resource admission and lifecycle | Story authority, durable character memory, or canonical gameplay outcomes |
| State repository | Validated JSON, revisions, event journal, asset identities | Running model-generated programs |

The narrator is the player-facing voice of the director, not a second source of truth. Several logical roles can use the same resident text model with separate contexts.

The narrator runs with a separately constructed, revealable context; it never receives the director's private planning transcript. A trusted disclosure service selects narratable facts **from committed events**. The director's trusted journal consumer receives the full durable stream; the player-facing model does not. Do not rely on a prose instruction to prevent a model with secrets in context from revealing them.

```mermaid
flowchart TD
    P[Player: controls / voice / text] --> I[Intent and interaction layer]
    I --> G[Authoritative game simulation]
    G --> S[Validated state and event journal]
    S --> D[Director and narrator]
    S --> K[Perception and knowledge filters]
    K --> A[Character agents]
    D --> T[Scoped tool gateway]
    A --> T
    T --> G
    D --> J[Generation job coordinator]
    J --> O[Local Model Orchestrator]
    A --> O
    D --> O
    O --> W[Local model and asset workers]
    W --> V[Staging and validation]
    V --> G
    G --> U[Unity world and presentation]
```

## End-to-end action

1. Interpret a proposed item transfer against visible context.
2. Resolve ambiguity and request confirmation if needed.
3. Validate the player's ownership, reachability, and the recipient's response.
4. Commit the transfer and resulting events atomically, or reject it without partial changes.
5. Update observers' permitted knowledge and enqueue character reactions.
6. Give the narrator committed facts to describe; speech is not the transaction.

For a skill-dependent action, freeze the approved attribute/skill mapping, difficulty, resource costs, and outcome stakes before resolution. Progression tools propose manifest definitions, skill discovery, training, and point purchases; they cannot directly set XP, rank, level, or numeric bonuses. The progression service applies [fixed rules](skills-and-progression.md) to all entity types. A worked narrative interaction lives in [example-scenario.md](example-scenario.md), not the engine contract.

Read-only descriptive text may stream early. Claims of completed consequential actions must wait for commitment. UI text, audible delivery, conversation history, and canonical outcomes are separate records; interruption does not undo a resolved action.

## MCP and tool use

MCP provides a useful local protocol boundary, but does not itself supply sandboxing, permission checks, or correctness. The game exposes a narrow local gateway; it does not expose the developer workstation's full MCP tool inventory to characters.

Proposed tools include:

- `world.read_view`: an authorized state projection, not a whole-save dump.
- `character.propose_action`: ask to execute an allowed action.
- `character.update_intent`: adjust the caller's goals or mood within its scope.
- `memory.record`: store a sourced subjective recollection.
- `director.propose_situation`: submit a bounded situation for validation.
- `world.request_region`: request generation within an approved frontier.
- `assets.request`: submit a modality, asset brief, and budget.

Every mutating request carries save/timeline identity, expected revision, and a durable action key; the gateway derives caller identity and scope from its trusted game session, not model arguments or a shared service bearer token. Derive the action key from the save ID, timeline epoch, initiating intent ID, and action ordinal. Persist the normalized request digest and committed result (or authoritative rejection) with the same game transaction. On timeout, disconnect, or service restart, consult that ledger before redispatch; conflicting reuse is rejected. Validate schemas, authorization, references, rules, and budgets before committing. Return structured success/rejection results and the new revision.

No raw filesystem, shell, Python, arbitrary Blender script, unrestricted URL, or generated C# execution is available to a gameplay agent. Trusted worker code may operate Blender or other tools through validated templates inside constrained worker processes.

Authorization is deny-by-default: characters can read their authorized views, propose their own supported actions, and update their own permitted intent/memories; only the director can propose situations and frontier generation. Workers can submit outputs only for assigned jobs. Delegation cannot widen the initiating scope, and neither prompts nor generated configs can grant permissions. The game—not the model—attests observation evidence and disclosure scopes. Test both forbidden tools and forbidden target entities.

## Two schedulers, two responsibilities

- **Game scheduler:** decides which character should think, which narration is urgent, and which future location is worth preparing.
- **Model Orchestrator:** schedules eligible execution, runs bounded tool-capable LLM turns and modality jobs, checks actual RAM/VRAM, and manages runtime/model residency. This is the existing Python service, not a second director.

Suggested priority: player-facing action interpretation → active dialogue → current-area preparation → director reflection → distant NPC reasoning → cosmetic upgrades.

Use bounded queues, deadlines, cancellation, maximum reasoning turns, and per-world-time action budgets. Only the trusted game coordinator may request urgency; a model or NPC label cannot raise its own priority. Cap per-role queued/in-flight work, admit urgent requests within a fixed budget, and age waiting work without letting it outrank player-facing actions indefinitely. The service enforces per-principal limits independently of game priorities. An interrupted or stale request cannot mutate the world merely because its inference eventually completed.

The game requests capabilities and constraints, not hardcoded model brands. Reuse resident text capacity; batch background work and defer heavy visuals during conversation to avoid model-switch thrashing. Do not assume CPU speech or any other modality is eligible until runtime capability checks succeed.

World-time action budgets and wall-clock inference limits are separate. Every inference has a deadline, token cap, and bounded retry count even while simulation is paused. Pause suspends new character/director reasoning; in-flight results may be buffered but must be revalidated on resume. Only approved asset jobs continue freely. Dormant catch-up uses bounded coarse simulation, not a backlog of one LLM call per missed activity.

Bind all jobs to a save ID and timeline epoch as well as entity revisions. Loading another save or rewinding advances the epoch and invalidates old work. Cancellation and commitment are serialized: cancellation accepted before commitment prevents publication; after commitment, return the committed result rather than claiming the action was undone. This applies to world activation and asset swaps as well as character actions.

## Failure contract

| Failure | Response |
| --- | --- |
| Invalid structured output | Return a compact validation error; allow a bounded repair attempt; then fallback |
| Timeout or unavailable model | Continue deterministic actions, queued plans, concise fallback text, or pause generation explicitly |
| Memory admission rejection | Defer/retry within budget or use deterministic fallback; never force-load. Current fixed pipeline selections change through explicit configuration and restart, not per-request reselection |
| Character response becomes stale | Re-read authorized context and replan; do not apply an obsolete patch |
| Worker crash | Discard unpublished output, retain prior assets, retry only within budget |
| No eligible text pipeline at startup | Explain the blocker; permit diagnostic fixture play, not a falsely advertised AI session |

The initial fallback is a narrow authored behavior/response set. It keeps the supported game loop running, not an illusion of unrestricted generative intelligence.