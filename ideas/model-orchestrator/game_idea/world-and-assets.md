# Level 3 — World and Asset Production

**Summary:** Expand a persistent world in validated local chunks, using modular construction immediately and bespoke generated assets only when they are ready.

**Status:** exploring — quality and latency of runtime visual generation remain unproven.

## World creation pipeline

1. **Campaign brief:** confirm player preferences, character, generated attribute/skill/resource manifest, fixed progression rules, and boundaries.
2. **World sketch:** establish broad geography, factions, technology/supernatural limits, naming rules, and visual direction.
3. **Starting-area specification:** one compact setting-appropriate place, connected routes, several inhabitants, resources, and two or three unresolved situations. No settlement or particular kind of conflict is required.
4. **Playable layout:** seeded procedural geometry and authored modular pieces; validate connectivity and traversability.
5. **Population:** create character/item configs, schedules, knowledge, ownership, and plausible relationships.
6. **Proxy presentation:** bind approved reusable models, rigs, materials, sounds, and animation sets.
7. **Activation:** atomically publish the validated region bundle and enter play.
8. **Progressive enhancement:** generate optional higher-quality assets in the background and publish compatible replacements safely.

Treat the world sketch as a hierarchy of certainty: **established fact**, **provisional distant plan**, and **in-world rumor**. Only uncommitted plans may be freely regenerated. A published map, witnessed landmark, or promised destination creates constraints on later expansion.

## Region lifecycle

**Unplanned → sketched → queued → generated in staging → validated → ready → active → persisted/unloaded**.

- Prefetch plausible exits from observed travel direction and explicit player intent.
- A destination is not advertised as immediately reachable until a playable bundle is ready.
- If preparation falls behind, offer an honest loading boundary, remain in the current area, or use an approved generic route—not an invented event solely to disguise every delay.
- Cancelling a trip can cancel unpublished work. It cannot delete committed consequences or locations already discovered.
- Revisiting reloads the same location and its accumulated changes.

Service reachable, dependencies installed, pipeline eligible, model loaded/warm, job successful, and game bundle ready are distinct states. Temporary service artifact IDs are not save asset IDs: copy completed outputs into durable game-owned storage, validate bytes and dependency hashes, and publish the manifest before declaring a region ready. The experimental visual API documents expiring service artifacts; a successful job with an expired artifact is a failed game handoff, not a usable asset.

## LLM ideas versus procedural realization

The LLM proposes semantic constraints: functional locations, meaningful connections, access requirements, and points of interest. A tested generator chooses dimensions, placement, paths, collision, and navigation. Scenario-specific geometry and occupations appear only in the [optional example](example-scenario.md).

Validate required entrances and exits, connected paths, spawn clearance, structural limits, scale, placement, and resource bounds before activation. If layout generation fails, retry a bounded number of times and use a known-valid template. Do not ask a text model to invent an unrestricted Unity scene or runnable generator.

## Asset contract

Every generated asset has an immutable ID and manifest entry containing:

- Semantic brief, style reference IDs, accepted prompt/output identity, seed where supported.
- Exact pipeline/model/runtime versions and relevant license/provenance evidence.
- Output hash, byte size, file format, dimensions or bounds, and dependencies.
- Validation result, quality tier, fallback asset ID, and publication status.

Generated content's provenance is not proof of legal clearance. For each modality audit exact weights, voices, auxiliary checkpoints, native dependencies and bundled libraries, license/notice obligations, EU/commercial use, and anonymous automatic downloads with pinned hashes before product use. Gated or geographically restricted experimental checkpoints cannot be substituted as defaults. Avoid prompts requesting protected settings, recognizable commercial characters, or unlicensed voice imitation. Validate output content as well as the pipeline.

| Modality | Immediate playable solution | Optional generated upgrade | Required checks |
| --- | --- | --- | --- |
| Text | Bounded templates and accepted configs | Local descriptions and dialogue | Schema, grounding, content boundaries |
| Portraits/icons | Approved local set | Local image generation | Decode, dimensions, size, content/style review |
| Characters | Compatible reusable body and rig | Generated mesh, texture, rig | Bounds, triangle budget, skeleton, skin weights, materials |
| Animation | Licensed/authored retargetable clips | Pipeline-supported generated or retargeted clips | Rig compatibility, root motion, locomotion/contact sanity |
| Environments | Modular terrain/buildings/props | Unique landmark or prop meshes | Collision, scale, navigation, material budget |
| Speech | Text/subtitles and approved local voice | Local synthesis | Eligibility, supported language, intelligibility, interruption |
| Sound/music | Approved ambience and effects | Local audio generation | Decode, duration, loudness, loop suitability, provenance |

“Animation generation” is a capability goal, not a requirement to generate new motion with a model. Auto-rigging and retargeting a vetted motion library may be the practical implementation.

## Safe publication

- Staging outputs are never active asset references.
- Validate binaries in constrained workers with file-size/time limits; reject scripts, unsafe paths, and unexpected external resources.
- Publish a region manifest only after required configs and dependencies pass validation.
- Publish immutable, hash-bound bytes and a complete approved local dependency closure. Activation loads exactly that bundle, verifies identity, and rejects post-validation substitution, undeclared dependencies, executable extensions, or remote resource retrieval.
- Keep existing assets if an upgrade fails. Switch at unload/reload or another safe presentation boundary; do not change collision or skeleton underneath an active encounter.
- Cosmetic replacement cannot alter combat reach, inventory, identity, or discovered geometry.
- Missing optional art uses an explicit fallback. Missing required layout or state prevents region activation.

## Local resource policy

- Maintain separate bounded budgets for models, active-region assets, generated caches, and staging files.
- Reserve peak temporary space before admitting generation; use actual measured RAM/VRAM admission.
- Pin everything referenced by active saves. Evict only unreferenced/rebuildable cache entries; require explicit player approval to delete saves or their assets.
- Clear abandoned staging files and failed job intermediates. Deduplicate immutable binaries by content hash where practical.
- Prepare and verify model packages during explicit setup. Installed-session play uses no remote AI, downloads, or silent network fallback.
- This requires a proposed game-side offline-session preparation gate: verify intended dependencies and actual eligibility before entering a generative session, and prevent network provisioning during it. The existing service can provision in the background or on demand; service readiness alone does not implement this gate. Pending optional capabilities may use declared fallbacks, but missing required session dependencies block AI-session entry.
- If a required package is absent, explain the setup requirement and offer only genuinely supported offline fallbacks.

## Reproducibility boundary

Seeded layout and rule resolution can be reproducible for fixed versions and action ordering. LLM sampling, GPU kernels, and generated meshes may not be bitwise reproducible. Persist actual accepted outputs and artifacts; reproducibility means restoring the recorded world, not promising an identical fresh generation on every machine.