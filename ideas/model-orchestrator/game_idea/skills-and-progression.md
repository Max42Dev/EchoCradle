# Level 3 — Generated Skills, Fixed Progression

**Summary:** The narrator designs each world's vocabulary of attributes, skills, and resources. A fixed numerical kernel governs checks, learning, unlocking, experience, and progression for every player, NPC, and monster.

**Status:** exploring — complete proposed baseline rules; balance requires playtesting, not ad hoc narrator changes during play.

## 1. Separate mechanics from vocabulary

There are no built-in named attributes, professions, skill trees, or spell lists. The narrator creates a campaign rules manifest during the interview handoff. Strength, dexterity, mana, analytical ability, piloting, and technical knowledge are possible content, not engine requirements.

The fixed engine recognizes these kinds:

| Kind | Meaning | Fixed numerical form |
| --- | --- | --- |
| Attribute | Broad underlying aptitude | Integer rating 0–5 |
| Skill | Learned or instinctive application | Rank 0–5 with learning prerequisites |
| Resource | Consumable capacity, not an aptitude bonus | Current value and bounded maximum |
| Capability | Permission to perform an action | Validated prerequisite and supported effect definition |
| Level | Overall development | Integer 1–20 |

The narrator decides whether a setting's “mana” means magical aptitude (attribute) or expendable energy (resource), and explains the distinction. One name cannot silently mean both. A skill such as flight control does not create wings, atmosphere, or a spacecraft; capability and equipment requirements are checked separately.

## 2. Campaign manifest and validation

At creation, generate **3–6 core attributes**, a small initial skill catalogue, optional resources, and entity profiles describing which definitions apply to each kind of being. The catalogue can grow; it is not an exhaustive list of every possible action.

Each definition has a stable ID, display name, description, applicability, engine-registered action/effect tags, and introduction event. Skill definitions also contain permitted attribute mappings, prerequisites, machine-checkable acquisition-route predicates, and any capability grants at particular ranks. Resources contain a governing attribute and recovery profile. The game owns a campaign alias-to-ID registry and a finite set of action tags; model-written prose is never the executable definition of a route or effect.

The player confirms the manifest's terminology and scope before play. Validators enforce:

- Ratings, costs, rank gates, XP formulas, and effect limits come from this document, not generated prose.
- References exist, prerequisites form an acyclic graph, and at least one acquisition route has a satisfiable engine-owned predicate for each learnable skill. A route that requires nonexistent mentors, equipment, or events is not feasible.
- Compare declared action-tag coverage and mappings when checking skill scope; one skill cannot cover essentially every action while another covers a single trivial variation. Split broad domains or make narrow variations specialties without another numerical bonus. Ambiguous semantic overlap needs player/author review; JSON schema validation alone cannot prove balance.
- Resolve known synonyms through the campaign alias registry before publication. Flag uncertain synonyms for review rather than automatically treating different prose as distinct skills. Renaming or “rediscovering” a skill does not reset its costs or grant duplicate bonuses.
- One check uses exactly one attribute and at most one skill. Choose an approved action-to-attribute mapping before showing odds; no stacking several overlapping skills.
- Skills/effects use supported engine primitives. A generated capability cannot introduce scripts, new arithmetic, unbounded bonuses, or unsupported physics.

The narrator may propose additions during play when a new culture, technology, species, activity, or player goal justifies them. Publish additions atomically with prerequisites and discovery routes. They do not retroactively change past checks, replace an existing ability, or force everyone to buy a newly invented prerequisite for actions they already possess.

## 3. Character creation and attribute growth

For an entity profile with **N applicable attributes**, allocate exactly **2N attribute points**. Each starting rating is 1–3. Different species may use different sets or a shared set with different allocations; comparison uses the same check scale, not a requirement for identical anatomy or vocabulary.

Freeze each profile's baseline attribute set and creation budget when that profile is first published. Later additions are extension attributes, excluded from N even for subsequently created entities; everyone buys them with earned attribute points. A new profile cannot duplicate an existing one merely to reset this baseline. Cross-profile differences require explicit campaign validation and are not a route to free post-creation reallocations.

Ordinary level-1 creation starts with **4 learning points (LP)** and zero earned XP. The player spends their LP; NPC/monster agents propose allocations under the same rules. At level-1 creation, selected skills must have an approved background, innate, or training source; only rank 1 is permitted initially, costing 1 LP per skill. Unspent LP remain banked. A background is evidence of access, not a free numerical bonus. Experienced characters instead follow the level-gated advanced-start reconstruction in §8, including higher-rank learning records.

Each even-numbered level grants **1 attribute point**. Increasing a rating by 1 costs 1 point, up to rating 5. Points may be banked. There are no automatic attribute increases from a persuasive description or a new skill name.

If a genuinely new applicable attribute is introduced after creation, an existing entity starts **unrated**, not with a free rating. Adopting it costs 1 attribute point for rating 1; later increases cost 1 each. Existing action mappings remain valid. Unrated is not zero: use another valid mapping, or require adoption before attempting an activity that truly depends on the new aptitude. Rating 0 is a mechanically impaired attribute, applied only through supported conditions, not the default for missing data.

## 4. Action checks

For a consequential, possible, uncertain action:

$$R = 2d6 + A + K + M$$

- **A:** applicable attribute rating, 0–5.
- **K:** applicable skill rank, 0–5; zero for an allowed untrained attempt.
- **M:** combined temporary situational/equipment modifier, clamped to −2…+2.
- Roll only after validating capability, equipment, resource cost, and action prerequisites.

| Difficulty | Target T |
| --- | --- |
| Favorable but uncertain | 7 |
| Standard challenge | 10 |
| Demanding | 13 |
| Expert | 16 |
| Exceptional | 19 |
| Extreme | 22 |

Before commitment, disclose the target, relevant ratings, time/resource costs, and stakes. Routine safe actions require no roll. Impossible actions cannot become possible through a high roll.

- **R < T:** miss; apply only previously disclosed failure consequences.
- **T ≤ R < T + 3:** success with the disclosed cost or complication.
- **R ≥ T + 3:** clean success.

If no meaningful additional success cost exists, both success bands are ordinary success; do not invent a surprise penalty. Unavoidable action costs still apply on clean success. Natural dice totals do not automatically override capability or success rules.

For an opposed action, freeze the defender's applicable rating and skill before the attempt and use **T = 7 + defender attribute + defender skill**, with any situational adjustment included once in the acting side's M. No second roll or hidden bonus is added. Identically named attributes are not required: compatible action/defense tags determine the pair. Materially larger or otherwise incomparable entities need explicit capability/scale prerequisites, not invented ratings above the cap.

## 5. Skill availability and learning

Track four independent fields: knowledge (**unknown/discovered**), acquisition access (**unavailable/available**, with evidence), purchased rank (**0–5**), and current usability (**usable/suspended**, with reason). A common path is discovery, access, then rank purchase, but losing temporary access never erases knowledge or purchased ranks. Discovery alone is not acquisition access.

1. **Unknown:** the entity has not encountered the skill; a concealed skill does not appear in its personal list.
2. **Discovered:** a witnessed demonstration, instruction, reliable source, innate profile, or attempted relevant activity reveals it.
3. **Available:** applicability and definition prerequisites hold, plus at least one acquisition route is satisfied:
   - **Background/innate:** a validated creation profile explicitly grants access.
   - **Instruction:** two world-hours with a qualified mentor who has at least rank 1, or a validated instructional source with required equipment.
   - **Practice:** three meaningful relevant attempts across at least two distinct challenge episodes. Success is not required; mere repetition is insufficient.
   - **Milestone:** a previously defined discovery, transformation, or achievement unlock event.
4. **Learned:** spend 1 LP for rank 1 during a safe learning interval; capability grants take effect only after this transaction commits.

Some skills allow untrained attempts; others require rank 1 or a physical/technical capability even to try. This is declared in the definition before use. Losing equipment may prevent an action without making the underlying skill disappear. A transformation affecting applicability suspends affected actions; it does not refund points or silently remove ranks.

To buy a higher rank, satisfy its level gate, spend LP equal to the **new rank**, and provide a fresh learning record since the previous purchase: either two meaningful uses in distinct episodes, two world-hours of instruction from a mentor of at least the desired rank or an appropriate validated advanced source, or a declared rank-specific milestone. Training time is an explicit activity and can be interrupted by world events.

Every purchase, including higher ranks, rechecks applicability, acquisition access, and all declared learning prerequisites. Current action usability is checked separately: missing equipment may suspend use without blocking study if it is not also a learning prerequisite. The engine never interprets a narrative discovery as an automatic rank purchase.

| Desired rank | Minimum entity level | LP cost for this step | Total LP from rank 0 |
| --- | --- | --- | --- |
| 1 | 1 | 1 | 1 |
| 2 | 2 | 2 | 3 |
| 3 | 4 | 3 | 6 |
| 4 | 7 | 4 | 10 |
| 5 | 11 | 5 | 15 |

Purchases occur outside an unresolved encounter, during an explicit safe 10-minute learning interval. Granting a skill does not replay the current check with better numbers. There is no passive rank gain and no arbitrary narrator waiver of costs. Character level does not automatically teach skills.

## 6. Experience and levels

An **episode** is one encounter, negotiation, investigation, journey obstacle, or other coherent challenge with a committed ID and stakes. The engine opens and closes it from authoritative action/situation transitions. The narrator proposes its description, but cannot split repeated actions into new episodes solely to award XP.

Each entity earns, once per episode:

- **20 XP** for a meaningful contribution to a nontrivial challenge, whether the outcome is success or failure.
- **10 additional XP** if that contribution helps complete a declared objective.
- **10 additional XP** for a consequential first discovery or changed understanding supported by evidence.

Maximum **40 XP per entity per episode**. No meaningful contribution means zero, including being nearby. Discussion, care, evasion, diplomacy, and exploration qualify under the same standard as combat; defeating a creature has no automatic kill reward. Each bonus requires the 20-XP contribution award. Finalize one award per entity when the episode closes, using all qualifying events; no early partial award can suppress a later earned component. Awarding is an idempotent rules transaction keyed by entity/episode/component, not a narrator `add_xp` instruction.

Trivial tasks, manufactured danger, repeated safe practice, and repeated solutions to the same unchanged challenge grant no XP or practice credit. A shared challenge fingerprint identifies equivalents; the same entity cannot receive another equivalent challenge award within 24 world-hours, and afterward still requires materially new stakes. One entity's award never consumes another contributor's eligibility. Scheduled training may unlock or advance skills but grants no XP by itself. Entity agents cannot create objectives or danger merely to farm advancement.

Total earned XP required to reach level **L** is:

$$XP(L) = 50L(L-1), \qquad 1 \leq L \leq 20$$

Going from level L to L + 1 therefore requires **100L additional XP**. Examples: level 2 at 100 total XP; level 3 at 300; level 4 at 600; level 5 at 1,000; level 20 at 19,000.

On each level gained, grant **2 LP**; on even levels also grant **1 attribute point**. Crossing several thresholds processes each once. Level-up awards can be recorded immediately, but spending uses the safe learning rule. Level 20 is the cap: retain lifetime XP for history without further mechanical growth. No retroactive refunds, free retraining, or hidden difficulty scaling are part of this baseline.

## 7. Resources and capabilities

An entity has a required integrity resource for its survival/function; the narrator chooses its setting-appropriate name and governing attribute. Additional pools are optional. Every normal pool has:

$$maximum = 6 + 2 \times governing\ attribute$$

Current values are integers between zero and maximum. An increase to maximum does not refill the pool; a decrease clamps current value. Zero integrity incapacitates the entity; the confirmed campaign recovery/death policy determines what follows. Other zero pools block actions requiring their cost. Resource values are never added directly to checks.

Each pool uses one fixed recovery profile: **rest** (recover up to one quarter of maximum, rounded up, after an uninterrupted safe 30-minute rest; another short-rest award requires four world-hours since the previous recovery award), **supply** (approved consumable/service), or **event** (an explicit validated event). Rest pools can instead recover fully after eight uninterrupted safe world-hours, at most once per 24 world-hours. Persist recovery timestamps per entity/pool; a full recovery also resets the short-rest timestamp. A newly created entity's timestamps start at creation time. Recovery intervals cannot overlap for extra awards, and episode boundaries never refresh them. No undeclared regeneration. Recovery costs, safety, and supplies must be satisfied; pause cannot manufacture elapsed rest.

Skills may unlock supported action templates, not arbitrary new code. A capability definition declares rank requirement, target, range category, action duration, pool/item costs, and effect template. Initial numeric effects are bounded: a resolved damage/heal/restore action changes a pool by **1 + governing skill rank**, capped by pool limits; a temporary check modifier is at most ±1 per effect and still subject to the total M cap. Damage is normally a supported hostile success consequence, not an automatic side effect of every failed roll. Existing conditions use declared durations and never stack beyond their schema limits. New movement, sensing, construction, or other effect categories require implemented engine support before activation.

Restorative capabilities require an external consumable, an explicit bounded recovery/event allowance, or pool expenditure whose total units are at least the restored amount. Define each supported effect as typed resource-flow edges with units, source/target pools, and event/consumable provenance. For ordinary conversions, reject any reachable cycle whose output exceeds its input, including across several entities. Recovery/event allowances are finite, ledgered external sources with their own cooldowns and deduplication keys, never a free edge in a conversion cycle. Reject effects whose units or provenance cannot be expressed in this graph; prose and JSON shape alone do not prove conservation. A descriptive spell or technology name cannot waive these rules.

## 8. NPCs, monsters, and advanced creation

The exact same checks, rank gates, learning costs, XP thresholds, and effect limits apply to all entities. Their applicable definitions, motivations, acquisition routes, and spending preferences may differ. Instinct is a validated acquisition source, not exemption from the point budget. A creature without language can still learn through practice and milestones.

To create an experienced inhabitant at level L, assign the exact threshold XP for L and reconstruct its legal budget: **4 + 2(L−1) total LP** and **floor(L/2) earned attribute points** in addition to starting allocation. Account for every spent point and attach validated creation learning records to higher ranks. The same advanced-start procedure is available to players when the campaign permits it. The narrator cannot secretly increase an existing opponent's level to counter player success.

Offscreen advancement requires recorded consequential episodes, not unlimited simulated grinding. Apply ordinary budgets and the same episode validation. An important opponent's threat can come from preparation, allies, terrain, and supported capabilities rather than breaking rating caps.

## 9. Persistence and acceptance checks

Persist manifest IDs/revisions, entity XP and level, banked points, attribute ratings, skill ranks, availability evidence, learning records, capability refs, pool state, episode IDs, and award deduplication keys. Agents propose definitions, build allocations, and choose training; trusted progression services validate and commit them. Never allow direct arbitrary XP/rank writes.

Required tests include threshold boundaries; multi-level awards; point conservation; rank gates; duplicate awards; aliases and overlapping skills; unavailable anatomy/equipment; new-attribute adoption without free points; suspended skills; learning on a miss; trivial-practice rejection; offscreen awards; advanced NPC/player budget parity; resource-cap changes without free refill; restore after crash; and manifest additions without retroactive rule changes.