# Optional Example Scenario — The Broken Water Lift

**Summary:** One possible campaign fragment demonstrating emergent situations, character configs, creative actions, and generated skills. None of its content is a requirement of the game.

**Status:** exploring — illustrative scenario and test fixture, not a fixed opening adventure.

## Scope and alternatives

This example collects the water-lift, repairer, workshop, merchant, and toolkit material previously scattered through the general design. It is deliberately a **possible gameplay scenario**, not the game's theme or mandatory first quest. A campaign could instead begin on a spacecraft, in an airborne community, in an investigation, or anywhere the supported action/asset systems can represent.

The shared contracts are in [gameplay.md](gameplay.md), [state-and-agents.md](state-and-agents.md), and [skills-and-progression.md](skills-and-progression.md). Changing the scenario never changes their numerical rules.

## Premise, not plot

A riverside community depends on a damaged water lift. Sera, a repairer, wants to restore it. A merchant controls spare components, a watchkeeper worries about public disorder, and a woodland community disputes expansion along the river. No participant must become an antagonist.

Possible starting geometry: a workshop overlooking a canal, a public crossing, competing gathering places, and paths to the surrounding landscape. The layout generator checks reachability and collision before activation.

Potential approaches include repairing the lift, bargaining for parts, negotiating shared access, investigating profiteering, arranging another water source, or leaving. These are leads, not an exhaustive list of valid solutions. The narrator can create consequences justified by resources and elapsed time; it cannot quietly undo the player's success to preserve the repair storyline.

## Example generated rules manifest

For this campaign alone, the narrator proposes:

| Kind | Definitions |
| --- | --- |
| Attributes | Strength, Dexterity, Insight, Presence |
| Resources | Vitality, governed by Strength; optional Focus, governed by Insight |
| Initial skills | Mechanism Repair, Rivercraft, Bargaining, Tracking |
| Supported capabilities | Basic movement, inspection, object use, repairs, dialogue, transfers |

Each skill receives formal applicability, prerequisites, acquisition routes, and approved action/attribute mappings. Mechanism Repair uses Dexterity for hands-on repair and Insight for diagnosis, as selected by the action template before rolling; a single action cannot add both attributes.

In a separate science-fiction campaign the narrator might choose Coordination, Analytical Ability, Resolve, and Spatial Awareness, with skills such as Flight Control and Technical Systems. Those are not aliases forced onto this campaign: they are independent generated definitions using the same ranges, costs, and gates. Flight Control still requires the appropriate vehicle or anatomy and implemented movement capabilities.

## Illustrative character JSON

This record is a compact example, not a substitute for a formal schema or a complete bundle. Referenced profiles, items, skills, assets, knowledge, and learning records must be published with it.

```json
{
  "schemaVersion": 1,
  "id": "npc.sera",
  "revision": 17,
  "identity": {
    "name": "Sera",
    "role": "water-lift repairer",
    "personality": ["practical", "protective", "slow to trust"],
    "factionId": "faction.river-community"
  },
  "state": {
    "locationId": "place.river-workshop",
    "mood": "worried",
    "inventoryIds": ["item.sera-toolkit"],
    "relationships": {
      "player.main": {"trust": 0, "fear": 0}
    }
  },
  "progression": {
    "manifestId": "rules.river-campaign",
    "profileId": "profile.river-human",
    "xp": 100,
    "level": 2,
    "learningPoints": 1,
    "attributePoints": 0,
    "attributes": {
      "attribute.strength": 2,
      "attribute.dexterity": 3,
      "attribute.insight": 2,
      "attribute.presence": 2
    },
    "skills": {
      "skill.mechanism-repair": {
        "rank": 2,
        "knowledge": "discovered",
        "access": "available",
        "usability": "usable",
        "learningRecordIds": ["learning.sera.repair-1", "learning.sera.repair-2"]
      },
      "skill.rivercraft": {
        "rank": 1,
        "knowledge": "discovered",
        "access": "available",
        "usability": "usable",
        "learningRecordIds": ["learning.sera.rivercraft-1"]
      },
      "skill.bargaining": {
        "rank": 1,
        "knowledge": "discovered",
        "access": "available",
        "usability": "usable",
        "learningRecordIds": ["learning.sera.bargaining-1"]
      }
    },
    "resources": {
      "resource.vitality": {"current": 10, "maximum": 10}
    }
  },
  "agent": {
    "behaviorProfileId": "behavior.cautious-craftsperson",
    "goals": [{"id": "goal.restore-lift", "priority": 0.8}],
    "knowledgeId": "knowledge.npc.sera"
  },
  "presentation": {
    "modelAssetId": "asset.sera.proxy",
    "rigProfileId": "rig.humanoid.standard",
    "animationSetId": "animation.humanoid.worker",
    "voiceProfileId": "voice.local.default"
  }
}
```

Budget audit: this is an **advanced-start level-2 character**, not a level-1 creation exception granted by the narrator. Threshold XP is 100 and the reconstructed lifetime budget is 6 LP. Repair rank 1 and rank 2 cost 1 + 2 LP with separate validated creation learning records (`learning.sera.repair-1` and `learning.sera.repair-2`); Rivercraft and Bargaining each cost 1 LP, leaving 1 LP. Four starting attributes receive 8 points, and level 2 grants the ninth. Vitality maximum is 6 + 2 × Strength = 10. All acquisition/access and rank-gate evidence must validate under the advanced-start rules; being an NPC does not waive costs.

## Creative action composition

Player: “Use my rope and the merchant's cart to lift the broken mechanism.”

1. Inspect the damage and check whether this method is supported.
2. Obtain permission or resolve another legitimate way to access the cart.
3. Check ownership, reachability, rope suitability, and required capabilities.
4. Freeze the repair check, duration, risk, and equipment requirements.
5. Resolve the check; commit the outcome, item/resource changes, and events.
6. Let observers update their knowledge and the narrator describe only committed facts.

An unsupported lifting simulation is not silently invented. The game may offer a supported repair method instead.

## Negotiation and consequences

Sera may be willing to lend tools but only within her own acceptable stakes. Before a Bargaining check, establish a deal with a disclosed deposit as the costly-success outcome. On a miss there is no agreement; on costly success the tools are lent against the deposit; on clean success they are lent without it. Ownership/loan records change only through the resolved transaction. A successful agreement cannot be negated by the agent immediately refusing again.

The player might also offer a spare lantern to the watchkeeper. Validate the player's ownership, the recipient's acceptance, and the transfer before narrating that the gift was received. A promise to offer it is not a completed transfer.

## Skill discovery and progression

A level-1 player who watches Sera diagnose the lift discovers Mechanism Repair but does not immediately gain rank 1. If she agrees to two world-hours of instruction, the player meets an instruction route. In a safe 10-minute learning interval, spending 1 available LP grants rank 1. No XP is granted simply for the instruction.

For a demanding repair, suppose Dexterity is 2, Repair is rank 1, the approved equipment modifier is +1, and T = 13. Dice totaling 9 give R = 13: success with a disclosed cost. Dice totaling 12 give R = 16: clean success. If the cost band included extra repair supplies, only that predeclared cost applies. No rule turns “better role-playing” into an additional hidden bonus.

A meaningful contribution to the repair episode earns 20 XP. If it helps complete the declared repair objective, add 10; if it also produces a consequential first discovery, add 10, to the 40-XP episode cap. The same episode cannot award again for retelling the event. If a level-1 player goes from 80 to 110 total XP, they reach level 2, gain 2 LP and 1 attribute point, and can later buy rank 2 for 2 LP after satisfying fresh learning evidence. Rank 3 remains gated until level 4.

## Optional end-to-end fixture

Confirm the interview and generated manifest, assemble the proxy area, pursue or refuse the situation, resolve one skill use and one transfer, record witness-specific memories, award lawful XP, save, and reload. Verify all outcomes and point ledgers agree. Also run a different setting fixture: passing this example must not hardcode its village, waterworks, skill names, or resolution into the engine.