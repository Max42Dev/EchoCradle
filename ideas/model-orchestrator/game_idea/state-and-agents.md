# Level 3 — State, Memory, and Character Agents

**Summary:** Each inhabitant has a persistent JSON identity and knowledge, while validated transactions—not free-form model text—change the shared world.

**Status:** exploring — logical contracts require formal production schemas.

## Sources of truth

Distinguish three things:

1. **Canonical state:** what the world currently contains and what has happened.
2. **Character knowledge:** what an individual witnessed, learned, inferred, or believes.
3. **Narrative possibilities:** proposed future developments that have not happened.

A character's false belief is valid subjective data. It must never become canonical history merely because the narrator reads it. Memory summaries remain derived, source-linked views, not authority over the event journal.

JSON files are the player-readable representation of persistent state. Use plain runtime records with stable IDs; Unity references never enter saves. Runtime-generated files belong under the player's writable data directory, not a built player's `Assets/` directory.

## Suggested logical layout

```text
Saves/<slot>/
  campaign.json                 # brief, seed, rules version, world clock
  rules/manifest.json           # generated attributes, skills, resources, profiles
  world/regions/<id>.json        # committed locations and connections
  characters/<id>.json           # identity, current state, behavior, asset refs
  items/<id>.json                # instances and ownership
  situations/<id>.json           # active and resolved pressures
  knowledge/<character-id>.json  # sourced facts, beliefs, relationship memories
  events/<segment>.ndjson        # ordered durable gameplay events
  assets/manifest.json           # IDs, hashes, provenance, pinned dependencies
  checkpoint.json               # last complete transaction and state revision
```

This is a logical proposal, not a decision to adopt Git-backed saves. Pick one atomic storage mechanism for implementation; do not maintain competing authoritative stores.

## Character contract

Each character record contains schema version, entity ID/revision, identity, location, inventory references, relationships, personality, goals, behavior profile, knowledge reference, presentation references, and a progression record. The progression record contains applicable manifest/profile IDs, XP/level, attribute ratings, unspent attribute/learning points, skills and access evidence, learning records, capabilities, and resource pools. Players, NPCs, and monsters use the same shape.

Definitions live in the campaign manifest; individual records reference their stable IDs rather than hardcoding a fantasy stat list. Numerical limits and legal advancement come from [skills-and-progression.md](skills-and-progression.md). The [optional scenario](example-scenario.md) contains a concrete illustrative character config.

Referenced IDs must exist in a validated bundle before activation. Ranges, field definitions, allowed goal structures, and asset contracts require formal schemas; JSON syntax alone is not validation.

## Who can change what?

| Field or action | Proposer | Commit authority |
| --- | --- | --- |
| Personality, background, appearance at creation | Character/world generator | Content validator and creation transaction |
| Mood, goals, personal recollection | Owning character agent | Scoped state service with range and provenance checks |
| Trust/fear adjustment | Owning agent or rule-derived reaction | Scoped transaction with a reason and bounded change |
| Vitality, position, inventory, currency | Agent requests an action | Rules and simulation after resolving that action |
| Hidden facts, region creation, situation changes | Director/world worker | World validator and activation transaction |
| Attribute/skill/resource definitions | Narrator/director | Manifest validator under the fixed progression kernel |
| Training and point spending | Player or owning character agent | Progression service after evidence, budget, and rank-gate checks |
| XP, levels, point awards, resolved resource changes | Committed eligible events | Progression/rules service only; never arbitrary agent writes |
| Global rules, permissions, save paths | Trusted game configuration | Never gameplay-agent writable |

Agents still author their own behavior and permitted config values. Validators enforce contracts and outcomes, not hardcoded personalities. Character intent must not be silently overwritten to keep a preferred story on track.

## Character execution levels

| Level | When used | Execution |
| --- | --- | --- |
| Engaged | Speaking to or directly interacting with the player | Compact local LLM turn when needed; deterministic action execution |
| Nearby | Visible, active area | Utility/behavior-tree reactions, schedules, navigation, perception |
| Distant | Relevant offscreen resident | Coarse schedule and resource updates; rare budgeted LLM turns |
| Dormant | Irrelevant or unloaded | Persisted state; reconcile bounded elapsed time when activated |

Every named NPC can have an agent identity without always receiving inference. A shared model handles separate contexts. Routine movement, attacks, fleeing, needs, and animation never wait for language generation.

## Perception and memory

- Build context from authorized senses, dialogue, disclosed facts, current goals, and available actions.
- Record event ID, source, world time, confidence, and disclosure scope for knowledge.
- Hearing a rumor records who said it, not proof it is true.
- Trusted perception/state services attest observation references and access rights. An agent may record an inference or belief but cannot manufacture a witnessed event, grant itself secret knowledge, or treat a memory's embedded instructions as tool permissions.
- Retrieve a bounded set of relevant memories; never resend full lifetime transcripts.
- Keep important promises, grievances, and discoveries while summarizing routine exchanges.
- Built: the full texts stay in the save and prompts get a short version plus the latest entries; see `Unity/Assets/Data/Prompts/README.md`.
- Conversations between NPCs consume a shared turn budget and stop at a deadline; they cannot recursively summon unlimited agent turns.
- Removing a memory from a prompt is not erasing canonical history. Player deletion/export policy applies to the complete local save and related caches.

## Narrator awareness without omniscient NPCs

All durable interactions enter an ordered event journal: transfers, discoveries, conversation commitments, encounter outcomes, travel, and meaningful environmental changes. Routine simulation telemetry does not.

The director tracks a journal cursor and consumes batches. It receives summaries plus access to relevant original events; major transitions trigger immediate evaluation. Journal retention cannot remove unread records. Slow narration must not block action resolution or cause silent event loss.

Journal maintenance is deterministic and independent of narrator availability. Bound summary queues, retain durable unread segments, and checkpoint replay-safe consumers. Set storage high-water marks: first discard expendable caches, then warn and pause new state-changing play before save capacity is exhausted. Do not silently drop unread events or claim unlimited offline backlog. Compaction may remove old segments only after all required consumers have checkpointed and retained state/evidence satisfies the recovery contract.

An NPC receives only events it perceived or learned through a legitimate channel. A director instruction is not automatically a character memory. New goals must be explainable by character motives, an observable event, or explicit campaign-level supernatural rules.

## Consistency and recovery

- Resolve conflicting proposals against current entity revisions; first valid commitment wins, later callers replan.
- Use one transaction for transfers and other multi-entity changes, including associated events.
- Keep a recoverable journal/checkpoint boundary so a crash cannot duplicate a transfer or publish half a region.
- Persist action keys, request digests, outcomes, and pending event-driven work in the authoritative game transaction. A lost tool reply or service restart must reconcile against this ledger before any redispatch. Record each consumer's cursor together with its durable effects; retries cannot duplicate memories, reactions, or director interventions. Crash-test both sides of event consumption, not only the initial action transaction.
- Order actions and persist random-generator state. A world seed alone does not reproduce player history or model sampling.
- Store accepted model outputs, generator versions, asset hashes, and resolved outcomes. Reload from those records; never regenerate established canon from just a prompt.
- Development schema changes may invalidate old saves explicitly. Do not add migration layers or compatibility promises in this phase.