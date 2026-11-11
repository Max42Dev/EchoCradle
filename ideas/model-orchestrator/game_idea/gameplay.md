# Level 1 — Gameplay and Narrative

**Summary:** Player intent becomes a supported action, the rules resolve it, and local agents and the narrator react to its consequences.

**Status:** exploring — fixed proposed mechanics are defined below and in the progression specification; balance requires playtesting.

## Main loop

1. Observe the area, people, opportunities, and current situation.
2. Act through ordinary controls, text, or voice.
3. Clarify ambiguous or consequential intent before committing it.
4. Resolve the action against world state and stable rules.
5. Show the outcome through simulation, interface, and grounded narration.
6. Let affected characters react, update memories, and pursue goals.
7. Let the director adjust open situations and prepare likely next locations.

Voice and text express intent; neither is an unrestricted command console. Clicking a supported interaction bypasses unnecessary language interpretation. The player always sees when speech has been misrecognized and can correct it before confirmation.

## Original rules foundation

Use an original, setting-independent kernel with narrator-generated vocabulary. The authoritative baseline is [skills-and-progression.md](skills-and-progression.md); the narrator authors its catalogue, not its numerical rules.

| Element | Initial direction |
| --- | --- |
| Character | 3–6 generated core attributes per campaign; applicable entity profiles, learned skills, and descriptive background |
| Resources | Named by the narrator; bounded consumable pools with explicit recovery, plus inventory and equipment |
| Uncertain action | Two six-sided dice + one attribute + at most one skill rank + bounded situational modifier |
| Outcomes | Below target: miss; target through target + 2: success with disclosed cost; target + 3 or more: clean success |
| Advancement | Evidence-backed episode XP, fixed level thresholds, learning points, rank gates, and acquired learning access |
| Equipment | Functional tags and bounded modifiers rather than arbitrary AI-written bonuses |
| Encounters | Turn-based tactical resolution first; movement and attacks are executable engine actions |
| Recovery | Explicit campaign policy; loss changes the situation rather than allowing a narrator to undo it silently |

Routine actions succeed without a roll. The engine chooses applicable rules and records rolls; the narrator explains them. Publish difficulty and meaningful risks before a consequential choice. Player speech alone cannot create abilities or possessions outside the confirmed character contract.

## Time model

- Exploration uses continuous movement with fixed simulation ticks.
- Consequential activities consume explicit world time; dialogue turns advance time only by an established activity rule.
- Tactical encounters use turns, and free speech cannot buy extra combat actions.
- Pause freezes the authoritative world clock. Approved background asset work may continue, but cannot commit world actions.
- Offscreen changes resolve on coarse world-time steps, never by an unbounded chain of agents talking to each other.

Inference duration never consumes fictional time. In the first slice, interpretation, clarification, and consequential dialogue use a decision pause: the scene is visible, but player actions and hostile actions cannot advance until the decision completes or is cancelled. An accepted activity then consumes its declared duration, and scheduled events resolve in stable order. Clarifying grants neither extra actions nor progress. Later real-time dialogue would require a separate, explicit fairness policy.

## Creative intent and social stakes

The first supported action vocabulary is inspect, move, talk, offer, transfer, use an item on a target, perform a trained task, wait, and attack during encounters. Natural language can compose these actions, not introduce executable mechanics.

Creative proposals become compositions of supported actions. Before resolution, show required capabilities/equipment, duration, difficulty, and possible costs. If the simulation cannot represent the proposed effect, explain that and offer supported alternatives; do not invent an invisible result. A worked composition appears only in the [optional scenario](example-scenario.md).

For a negotiation, establish willingness and stakes before rolling. A social check cannot override an inhabitant's fundamental refusal or grant physical capabilities. For an eligible bargain, resolve the three fixed outcome bands against the disclosed agreement and costs. The agent cannot immediately negate a resolved agreement by refusing again. Costs must come from the disclosed set, with explicit player choice where alternatives were offered.

## Situation-driven adventures

A situation contains participants, motives, resources, stakes, clues, unresolved questions, and timed pressures. It may offer several leads, but has no mandatory solution.

Lifecycle: **proposed → validated → active → changed → resolved or abandoned**.

- Validate that involved people and places exist or have an approved creation plan.
- Critical clues need more than one plausible discovery path.
- Time limits must be discoverable and expressed in world time.
- Removing a participant may close a possibility; the director must accept this.
- New situations use established facts and credible causes, not retroactive edits to the player's past.

The director may freely elaborate uncommitted frontier plans. Changes affecting active situations require a causal source, world-time opportunity, and available resources. Creating a replacement supply caravan immediately after the player successfully cuts a faction's only supply route is forbidden if its sole purpose is to cancel that success—even if the new caravan would pass JSON validation. Do not invent counters solely to negate resolved choices; use a bounded intervention policy and review traces to check this constraint.

## Narrator's role

The narrator presents sensory description, recaps consequences, introduces playable opportunities, and manages pacing. It does not decide what the player thinks, choose player actions, invent successful tool results, or guarantee a dramatic victory.

The director may know hidden world facts. Player-facing narration uses only revealable facts. Private character thoughts and unrevealed plans must not leak through recaps or voice output.

## Character interaction

Dialogue can alter trust, promises, suspicions, and goals when justified. It does not automatically transfer items, unlock doors, end an encounter, or change numerical resources. Those require resolved actions. A narrated promise to pay is not payment.

NPC responses reflect personality, knowledge, obligations, fear, and relationships. Persuasion changes incentives within rules; it is not mind control. Monsters use the same agency framework with different senses and goals; speech is optional.

Players, NPCs, and monsters also share the [same progression kernel](skills-and-progression.md). Their attributes and skills need not have identical names or applicability. Discovery reveals a skill; instruction, meaningful practice, innate/background access, or a declared milestone can satisfy its acquisition route. Purchasing ranks still requires applicability, learning evidence, points, and level gates. Knowledge, acquisition access, purchased rank, and current usability are separate state fields.

## Player controls for an imperfect AI

- Visible transcript, optional subtitles, text-only play, and interruptible voice playback.
- “That is not what I meant” before action commitment; afterward use an explicit assisted rewind if enabled.
- A journal separating confirmed events, hearsay, and current objectives.
- A report/correct-inconsistency action that identifies disputed facts; fixes are explicit state transactions.
- Clear busy, fallback, and unavailable indicators; never pretend generation succeeded.