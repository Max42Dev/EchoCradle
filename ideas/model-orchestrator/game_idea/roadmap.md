# Level 4 — Delivery Plan and Acceptance Gates

**Summary:** Prove the smallest consequential AI-driven interaction before expanding to many agents or expensive generated worlds.

**Status:** exploring — acceptance thresholds below are proposed targets, not measured performance.

## Milestones

| Stage | Deliverable | Exit gate |
| --- | --- | --- |
| 0 — Contracts and eligibility | Campaign, generated rules manifest, character, event, action, region, and asset schemas; verified capability report | Offline fixtures validate; actual complete-stack eligibility is known; blocked capabilities remain blocked |
| 1 — Rules playground | Proxy space, inventory, generated attributes/skills, deterministic checks, XP/learning, journal, save/load | Point/rank/XP invariants hold for player/NPC/monster; no double award/transfer, unauthorized mutation, or loss of committed state across crash/reload tests |
| 2 — One meaningful conversation | Confirmed brief reaches one persistent NPC interaction | Fixture gate: text correction, validated action and memory after reload. Live AI gate: eligible provisioned text stack and recorded end-to-end inference. Voice requires a separately eligible complete speech stack and microphone/playback deployment evidence |
| 3 — Living starting area | One compact setting-appropriate area, roughly five named NPCs, schedules, one creature type, two situations | At least three materially different resolutions; refusing both situations remains playable |
| 4 — Responsive director | Director consumes event batches and proposes grounded consequences | No missed durable events; no fixed required ending; NPC knowledge remains scoped |
| 5 — World frontier | One additional generated region reached from the starting area | Layout validation, travel, unloading, return, and persistence work without regenerating established facts |
| 6 — Asset enhancement | One eligible modality at a time, beginning with low-risk portraits or props | Fixture gate: publish verified staged bytes and complete dependency manifest, commit then safely activate; cancellation/failure preserves proxy. Live gate: audited eligible modality, retrievable output, and measured storage within budget |
| 7 — Extended campaign | Larger population and multi-session pressures | Measured sustained play, bounded memory/disk growth, no cascading agent loops |

Stages 1–2 can begin with deterministic local fixtures, including a fixture-fed brief rather than claiming the current interview is a supported live handoff. That proves software contracts, **not** live AI quality. Do not mark a stage live-AI complete until an eligible, automatically obtainable EU/commercial complete stack is provisioned and exercised end-to-end. Default text and speech stacks currently fail eligibility; public visuals are unavailable. Experimental visuals do not unblock a public unsupported capability automatically.

For any proposed no-download session, first implement an explicit setup/download mode and a separate installed offline-play mode at the service boundary. The latter must reject network provisioning, verify the exact selected stack's dependencies and hashes, and pass a full session test with external networking blocked; service health or an installed primary checkpoint alone is insufficient. Voice, images, mesh, motion, and audio each require their own complete-stack and client-dependency gate before being promised.

## First vertical slice: a consequential local situation

**Scope:** a small proxy environment, a few inhabitants with independent motives, usable items, reachable locations, and a situation that supports several approaches. Its setting and conflict come from the campaign brief, not a mandatory repair quest.

1. A fixture supplies a confirmed campaign brief and validated rules manifest for contract tests; a live interview handoff is a separate text/voice eligibility and integration gate.
2. Seeded layout and validated configs produce a playable starting area.
3. Player discovers a situation through conversation, exploration, or observation.
4. Player tries an available approach, discovers a relevant skill, or declines involvement.
5. Resolve actions and checks; update resources, relationships, and evidence-backed learning.
6. Award deduplicated episode XP; use training and earned points to purchase a legal rank when eligible.
7. Witnesses react only to what they observed or were told; the director proposes grounded consequences.
8. Save, quit, and reload: location, inventory, memory, progression, and situation outcome agree.

**Not required:** unique generated character meshes, generated music, a continent, a separate model per character, or a universal natural-language action engine.

[example-scenario.md](example-scenario.md) supplies one optional fixture. Also validate a contrasting setting with different generated attribute/skill names so that passing the fixture does not hardcode its genre, occupations, or activities into the game.

## Proposed performance objectives

First define at least one real reference hardware profile: CPU, RAM, GPU/VRAM, available storage, pipeline versions, and graphics settings. Measure cold-start separately from warm-session behavior.

| Metric | Initial objective |
| --- | --- |
| Input acknowledgement | Under 100 ms for supported controls/UI; independent of inference |
| Warm dialogue first visible response | p95 under 3 seconds on the declared reference profile |
| Long request transparency | Show a busy indicator promptly; after 10 seconds offer continue-waiting/cancel/fallback |
| Frame responsiveness | No synchronous model/network wait on Unity's main thread; measure frame-time percentiles |
| Background reasoning | Explicit concurrent-job, token, and per-world-time turn limits; zero unbounded queues |
| Save recovery | All acknowledged committed transactions survive forced-restart tests |
| Asset latency | Measure each modality; no instant-generation promise; required region work uses explicit loading |

These are hypotheses to test, not reasons to relax correctness when a machine is slower. Adjust supported scope and published requirements from evidence.

## Test matrix

- **Rules:** illegal action, insufficient resources, conflicting transfers, seeded action replay, pause and turn boundaries.
- **Progression:** generated manifest validity, point conservation, exact XP boundaries, discovery versus learning, rank/level gates, untrained actions, duplicate rewards, new definitions without free points, resource recovery, and advanced-start player/NPC/monster parity.
- **Tools/security:** prompt injection in dialogue and memories; spoofed caller IDs; path traversal; unknown tool; unauthorized field; oversized request.
- **Service/game authority:** owner versus game-client credentials, per-role queue fairness, model-supplied priority escalation, stable action-key replay after lost reply/service restart, and conflicting request digests.
- **Consistency:** old revision, duplicate idempotency key, delayed inference, missing references, cancellation after generation but before publication.
- **Memory:** false rumor stays a belief; hidden fact never reaches an unknowing NPC or player narration; summaries retain source links.
- **Director:** refusal, failed negotiation, removed participant, player abandoning the current area, unexpected supported action; no invented event solely to negate a resolved choice.
- **Assets:** corrupt file, wrong rig, missing clip, excess bounds, failed worker, stale replacement, partial staging output.
- **Asset handoff:** succeeded job with expired/missing artifact, wrong hash or undeclared dependency; no region activation before game-owned bytes and manifest commit; safe replacement only after acceptance.
- **Speech delivery:** synthesis success versus playback and actually delivered text; interruption must not record unheard words as heard or undo committed actions.
- **Persistence:** crash during multi-file transaction; reload after interrupted voice; restore without the original model process; missing/corrupt required artifact produces an explicit error, not silent regeneration.
- **Locality:** block external networking after setup and run a full session with every required dependency already installed.
- **Resources:** memory pressure, disk full during staging/save, repeated model switching, maximum active NPC count, long-session queue and cache growth.

Additional acceptance gates: reject character calls to director tools; attest memory observation sources; test secret-free narrator contexts; crash between event consumption and cursor commitment; race cancellation against publication; invalidate old jobs after save switching/rewind; detect post-validation asset substitution and undeclared dependencies. Verify that hardware-dependent inference duration does not alter fictional time or tactical outcomes.

## Evidence to retain

For each slice, store schema versions, fixture seeds, accepted state snapshots, event trace, tool outcomes, capability/eligibility report, latency/resource measurements, and review notes. Keep raw voice and full conversations only with explicit consent; diagnostic retention must be bounded and deletable.

## Decisions still needed

1. Reference hardware and minimum supported experience.
2. Playtest the fixed progression baseline and set supported capability templates; changes require an explicit design revision, not narrator improvisation.
3. Atomic save implementation; whether Git-backed saves are worth their binary-storage cost.
4. Supported natural-language actions for the first slice.
5. Exact eligible text/speech stack and later visual pipelines.
6. Privacy defaults and player-facing correction/rewind behavior.

No new model download or production code change is implied by approving this design folder.