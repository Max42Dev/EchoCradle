using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    public sealed class SimulationResult
    {
        public bool Ok { get; set; }
        public string Code { get; set; } = "";
        public string Message { get; set; } = "";
        public ActionCheckResult Check { get; set; }
        public int XpAwarded { get; set; }
        public string EventId { get; set; } = "";
        public JObject Data { get; set; } = new JObject();

        public static SimulationResult Fail(string code, string message) =>
            new SimulationResult { Ok = false, Code = code, Message = message };

        public static SimulationResult Success(string message, ActionCheckResult check = null, int xp = 0, string eventId = "") =>
            new SimulationResult { Ok = true, Code = "OK", Message = message, Check = check, XpAwarded = xp, EventId = eventId };
    }

    /// <summary>
    /// Authoritative simulation, interaction resolution, deterministic region layout
    /// builder, and multi-entity atomic game transactions.
    /// </summary>
    public static class RpgSimulation
    {
        public static SimulationResult PickupItem(WorldRepository repo, string actorId, string itemId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor) || actor.IsDefeated)
                    return SimulationResult.Fail("INVALID_ACTOR", "Actor cannot pick up items.");
                if (!repo.Items.TryGetValue(itemId, out ItemRecord item))
                    return SimulationResult.Fail("UNKNOWN_ITEM", "Item does not exist.");
                if (!string.IsNullOrEmpty(item.OwnerEntityId))
                    return SimulationResult.Fail("ALREADY_OWNED", $"{item.Name} is already carried by someone.");
                if (!string.Equals(item.RegionId, actor.RegionId, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("NOT_IN_REGION", $"{item.Name} is not in this area.");

                item.OwnerEntityId = actor.Id;
                item.RegionId = "";
                if (!actor.InventoryItemIds.Contains(item.Id, StringComparer.OrdinalIgnoreCase))
                    actor.InventoryItemIds.Add(item.Id);

                repo.AdvanceTime(1);
                DurableEvent ev = repo.RecordEvent("item.pickup", $"{actor.Name} picked up {item.Name}.", actor.Id, item.Id);
                repo.BumpSceneVersion();
                return SimulationResult.Success($"Picked up {item.Name}.", eventId: ev.Id);
            }
        }

        public static SimulationResult TransferItem(WorldRepository repo, string fromEntityId, string toEntityId, string itemId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(fromEntityId, out CharacterRecord sender) || sender.IsDefeated)
                    return SimulationResult.Fail("INVALID_SENDER", "Sender cannot transfer items.");
                if (!repo.Characters.TryGetValue(toEntityId, out CharacterRecord receiver) || receiver.IsDefeated)
                    return SimulationResult.Fail("INVALID_RECEIVER", "Recipient cannot receive items.");
                if (!string.Equals(sender.RegionId, receiver.RegionId, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("OUT_OF_RANGE", "Both characters must be in the same area.");
                if (!repo.Items.TryGetValue(itemId, out ItemRecord item) ||
                    !string.Equals(item.OwnerEntityId, sender.Id, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("NOT_OWNED", $"{sender.Name} does not possess that item.");

                sender.InventoryItemIds.RemoveAll(id => string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase));
                if (!receiver.InventoryItemIds.Contains(item.Id, StringComparer.OrdinalIgnoreCase))
                    receiver.InventoryItemIds.Add(item.Id);
                item.OwnerEntityId = receiver.Id;

                AdjustRelationship(receiver, sender.Id, trustDelta: 1, fearDelta: 0, note: $"Received {item.Name}");
                repo.AdvanceTime(2);
                DurableEvent ev = repo.RecordEvent("item.transfer", $"{sender.Name} gave {item.Name} to {receiver.Name}.", sender.Id, receiver.Id);
                repo.BumpSceneVersion();
                return SimulationResult.Success($"{sender.Name} transferred {item.Name} to {receiver.Name}.", eventId: ev.Id);
            }
        }

        public static SimulationResult UseConsumableOrItem(WorldRepository repo, string actorId, string itemId, string targetId = null)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor) || actor.IsDefeated)
                    return SimulationResult.Fail("INVALID_ACTOR", "Actor cannot use items right now.");
                if (!repo.Items.TryGetValue(itemId, out ItemRecord item) ||
                    !string.Equals(item.OwnerEntityId, actor.Id, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("NOT_OWNED", "You do not have that item.");

                //Consumables restore pools first unless explicitly targeting a locked exit
                RegionRecord reg = repo.CurrentRegion;
                bool explicitExitTarget = reg != null && !string.IsNullOrEmpty(targetId) &&
                    reg.Exits.Any(e => string.Equals(e.ExitId, targetId, StringComparison.OrdinalIgnoreCase));

                if (!explicitExitTarget && item.Consumable && item.RestoreAmount > 0)
                {
                    string resId = string.IsNullOrWhiteSpace(item.RestoreResourceId)
                        ? ProgressionKernel.GetIntegrityResourceId(repo.Manifest)
                        : item.RestoreResourceId;
                    int gained = ProgressionKernel.ModifyResource(actor, repo.Manifest, resId, item.RestoreAmount);
                    actor.InventoryItemIds.RemoveAll(id => string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase));
                    repo.KeepRemoved("item", item);
                    repo.Items.Remove(item.Id);
                    repo.AdvanceTime(1);
                    DurableEvent healEv = repo.RecordEvent("item.consume", $"{actor.Name} used {item.Name} (+{gained} restored).", actor.Id, item.Id);
                    repo.BumpSceneVersion();
                    return SimulationResult.Success($"Used {item.Name} (+{gained} restored).", eventId: healEv.Id);
                }

                // Check if used on a locked exit in the current region
                if (reg != null)
                {
                    RegionExit lockedExit = reg.Exits.FirstOrDefault(e =>
                        e.IsLocked &&
                        (string.Equals(e.ExitId, targetId, StringComparison.OrdinalIgnoreCase) ||
                         string.IsNullOrEmpty(targetId)) &&
                        (string.IsNullOrEmpty(e.UnlockTagOrItemId) ||
                         string.Equals(e.UnlockTagOrItemId, item.Id, StringComparison.OrdinalIgnoreCase) ||
                         item.Tags.Any(t => string.Equals(t, e.UnlockTagOrItemId, StringComparison.OrdinalIgnoreCase))));
                    if (lockedExit != null)
                    {
                        lockedExit.IsLocked = false;
                        repo.AdvanceTime(2);
                        DurableEvent unlockEv = repo.RecordEvent(
                            "exit.unlock",
                            $"{actor.Name} unlocked route '{lockedExit.Label}' using {item.Name}.",
                            actor.Id, lockedExit.ExitId);
                        repo.BumpSceneVersion();
                        return SimulationResult.Success($"Unlocked '{lockedExit.Label}' with {item.Name}!", eventId: unlockEv.Id);
                    }
                }

                return SimulationResult.Success($"Readied {item.Name}: {item.Description}");
            }
        }

        public static SimulationResult PerformPropTask(WorldRepository repo, string actorId, string propId, string requestedSkillId = null)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor) || actor.IsDefeated)
                    return SimulationResult.Fail("INVALID_ACTOR", "Actor cannot act right now.");
                RegionRecord reg = repo.CurrentRegion;
                PropRecord prop = reg?.Props.FirstOrDefault(p => string.Equals(p.Id, propId, StringComparison.OrdinalIgnoreCase));
                if (prop == null)
                    return SimulationResult.Fail("UNKNOWN_PROP", "Object not found in this area.");

                if (prop.IsResolved)
                    return SimulationResult.Success($"{prop.Label}: {prop.Description} (Already resolved.)");

                string skillId = !string.IsNullOrWhiteSpace(requestedSkillId) ? requestedSkillId : prop.LinkedSkillId;
                SkillDefinition skillDef = null;
                if (!string.IsNullOrWhiteSpace(skillId))
                {
                    string resolved = ProgressionKernel.ResolveSkillId(repo.Manifest, skillId);
                    if (resolved != null)
                        skillDef = repo.Manifest.Skills.FirstOrDefault(s => string.Equals(s.Id, resolved, StringComparison.OrdinalIgnoreCase));
                }
                if (skillDef == null && repo.Manifest.Skills.Count > 0)
                    skillDef = repo.Manifest.Skills[0];

                string attrId = skillDef != null ? skillDef.GoverningAttributeId : repo.Manifest.Attributes[0].Id;
                int equipBonus = BestEquipmentModifier(repo, actor, skillDef?.ActionTags);

                SituationRecord linkedSit = repo.Situations.Values.FirstOrDefault(s =>
                    (s.Status == SituationStatus.Active || s.Status == SituationStatus.Changed) &&
                    string.Equals(s.RegionId, reg.Id, StringComparison.OrdinalIgnoreCase));

                EpisodeRecord ep = repo.EnsureActiveEpisode(
                    linkedSit?.Id ?? ("sit.prop." + prop.Id),
                    prop.Label,
                    reg.Id + "::prop::" + prop.Id);
                ep.Contributors.Add(actor.Id);

                ActionCheckResult check;
                try
                {
                    check = ProgressionKernel.RollCheck(
                        actor, repo.Manifest, repo.Rng, attrId, skillDef?.Id,
                        Math.Max(7, prop.Difficulty), equipBonus, ep.Id);
                }
                catch (InvalidOperationException ex)
                {
                    return SimulationResult.Fail("SKILL_REQUIRED", ex.Message);
                }

                repo.AdvanceTime(10);
                int xp = 0;
                string plain, numbers; // What people remember; dice and points for the player.
                if (check.Band == CheckOutcomeBand.Miss)
                {
                    repo.AdvanceTime(10); // extra complication time cost rather than automatic damage (spec §7)
                    plain = $"{actor.Name} attempted '{prop.InteractionHint}' on {prop.Label} and came up short";
                    numbers = $"{check.Summary}; +10m delay";
                }
                else if (check.Band == CheckOutcomeBand.SuccessWithCost)
                {
                    prop.IsResolved = true;
                    repo.AdvanceTime(10); // extra time cost
                    string integrity = ProgressionKernel.GetIntegrityResourceId(repo.Manifest);
                    ProgressionKernel.ModifyResource(actor, repo.Manifest, integrity, -1);
                    xp = repo.CloseEpisodeAndAward(ep.Id, objectiveCompleted: true, discoveryMade: true, actor.Id);
                    AdvanceSituationOnProgress(linkedSit, $"{actor.Name} overcame {prop.Label} at some personal strain.");
                    plain = $"{actor.Name} succeeded with cost on {prop.Label}";
                    numbers = $"{check.Summary}; -1 integrity, +10m, +{xp} XP";
                }
                else
                {
                    prop.IsResolved = true;
                    xp = repo.CloseEpisodeAndAward(ep.Id, objectiveCompleted: true, discoveryMade: true, actor.Id);
                    AdvanceSituationOnProgress(linkedSit, $"{actor.Name} cleanly mastered {prop.Label}.");
                    plain = $"{actor.Name} achieved a clean success on {prop.Label}";
                    numbers = $"{check.Summary}; +{xp} XP";
                }

                string outcomeMsg = $"{plain} ({numbers}).";
                DurableEvent ev = repo.RecordEvent("task.prop", plain + ".", actor.Id, prop.Id, detail: outcomeMsg);
                repo.BumpSceneVersion();
                return SimulationResult.Success(outcomeMsg, check, xp, ev.Id);
            }
        }

        public static SimulationResult ResolveAttack(WorldRepository repo, string attackerId, string defenderId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(attackerId, out CharacterRecord attacker) || attacker.IsDefeated)
                    return SimulationResult.Fail("INVALID_ATTACKER", "Attacker cannot act.");
                if (!repo.Characters.TryGetValue(defenderId, out CharacterRecord defender) || defender.IsDefeated)
                    return SimulationResult.Fail("INVALID_TARGET", "Target is already incapacitated.");
                if (!string.Equals(attacker.RegionId, defender.RegionId, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("OUT_OF_RANGE", "Target is not in the same area.");

                SkillDefinition combatSkill = FindSkillByTag(repo.Manifest, "combat", "attack", "fight", "tactics")
                    ?? repo.Manifest.Skills.FirstOrDefault();
                string attrId = combatSkill != null ? combatSkill.GoverningAttributeId : repo.Manifest.Attributes[0].Id;
                int target = ProgressionKernel.ComputeOpposedTarget(defender, repo.Manifest, attrId, combatSkill?.Id);
                int equipBonus = BestEquipmentModifier(repo, attacker, new[] { "weapon", "combat" });

                EpisodeRecord ep = repo.EnsureActiveEpisode(
                    "sit.combat." + defender.RegionId,
                    "Skirmish with " + defender.Name,
                    defender.RegionId + "::combat::" + defender.Id);
                ep.Contributors.Add(attacker.Id);
                ep.Contributors.Add(defender.Id);

                ActionCheckResult check = ProgressionKernel.RollCheck(
                    attacker, repo.Manifest, repo.Rng, attrId, combatSkill?.Id, target, equipBonus, ep.Id);

                string integrityId = ProgressionKernel.GetIntegrityResourceId(repo.Manifest);
                repo.AdvanceTime(2);
                defender.IsHostile = true;
                AdjustRelationship(defender, attacker.Id, trustDelta: -3, fearDelta: 1, note: "Attacked in combat");

                var msgParts = new List<string>();
                int damage = 1 + check.SkillRank; // Spec §7: 1 + governing skill rank (gear applies to check modifier M)
                if (check.Band == CheckOutcomeBand.Miss)
                {
                    int counter = 1 + GetBestCombatRank(defender, repo.Manifest);
                    ProgressionKernel.ModifyResource(attacker, repo.Manifest, integrityId, -counter);
                    msgParts.Add($"{attacker.Name} missed {defender.Name} ({check.Summary}); {defender.Name} countered for {counter}!");
                }
                else if (check.Band == CheckOutcomeBand.SuccessWithCost)
                {
                    ProgressionKernel.ModifyResource(defender, repo.Manifest, integrityId, -damage);
                    if (!defender.IsDefeated)
                    {
                        ProgressionKernel.ModifyResource(attacker, repo.Manifest, integrityId, -1);
                        msgParts.Add($"{attacker.Name} struck {defender.Name} for {damage} ({check.Summary}), taking 1 glancing blow in return.");
                    }
                    else
                    {
                        msgParts.Add($"{attacker.Name} struck {defender.Name} down for {damage} ({check.Summary}).");
                    }
                }
                else
                {
                    ProgressionKernel.ModifyResource(defender, repo.Manifest, integrityId, -damage);
                    msgParts.Add($"{attacker.Name} landed a clean hit on {defender.Name} for {damage}! ({check.Summary})");
                }

                // Enemy turn if still standing and player initiated
                if (!defender.IsDefeated && attacker.Kind == EntityKind.Player && check.Band != CheckOutcomeBand.Miss)
                {
                    int defTarget = ProgressionKernel.ComputeOpposedTarget(attacker, repo.Manifest, attrId, combatSkill?.Id);
                    ActionCheckResult counterCheck = ProgressionKernel.RollCheck(
                        defender, repo.Manifest, repo.Rng, attrId, combatSkill?.Id, defTarget, 0, ep.Id);
                    if (counterCheck.Band != CheckOutcomeBand.Miss)
                    {
                        int retDmg = 1 + counterCheck.SkillRank;
                        ProgressionKernel.ModifyResource(attacker, repo.Manifest, integrityId, -retDmg);
                        msgParts.Add($"{defender.Name} retaliated for {retDmg}.");
                    }
                    else
                    {
                        msgParts.Add($"{defender.Name}'s retaliation missed.");
                    }
                }

                int xp = 0;
                if (defender.IsDefeated || attacker.IsDefeated)
                {
                    if (defender.IsDefeated) defender.Mood = "defeated";
                    if (attacker.IsDefeated && attacker.Kind != EntityKind.Player) attacker.Mood = "defeated";
                    bool won = defender.IsDefeated && !attacker.IsDefeated;
                    xp = repo.CloseEpisodeAndAward(ep.Id, objectiveCompleted: won, discoveryMade: false, attacker.Id, defender.Id);
                    if (defender.IsDefeated)
                    {
                        msgParts.Add($"{defender.Name} is incapacitated! (+{xp} XP)");
                        SituationRecord sit = repo.Situations.Values.FirstOrDefault(s =>
                            s.ParticipantIds.Contains(defender.Id, StringComparer.OrdinalIgnoreCase) &&
                            (s.Status == SituationStatus.Active || s.Status == SituationStatus.Changed));
                        AdvanceSituationOnProgress(sit, $"{defender.Name} was defeated in an encounter.");
                    }
                }

                // Player incapacitation recovery policy: never hard-lock; wake up battered after time loss.
                if (attacker.Kind == EntityKind.Player && attacker.IsDefeated)
                {
                    if (attacker.Progression.Resources.TryGetValue(integrityId, out ResourcePoolState pool))
                        pool.Current = Math.Max(1, pool.Maximum / 3);
                    attacker.IsDefeated = false;
                    repo.AdvanceTime(60);
                    msgParts.Add($"{attacker.Name} was knocked out, losing an hour before staggering back up.");
                }

                string fullSummary = string.Join(" ", msgParts);
                DurableEvent ev = repo.RecordEvent("combat.exchange",
                    fullSummary.Replace($" ({check.Summary})", "").Replace($" (+{xp} XP)", ""), attacker.Id, defender.Id, detail: fullSummary);
                repo.BumpSceneVersion();
                return SimulationResult.Success(fullSummary, check, xp, ev.Id);
            }
        }

        /// <summary>The result of a check in plain words.</summary>
        public static string InWords(CheckOutcomeBand band) =>
            band == CheckOutcomeBand.Miss ? "failed" : band == CheckOutcomeBand.SuccessWithCost ? "succeeded at a cost" : "succeeded";

        public static SimulationResult ResolveSocialCheck(
            WorldRepository repo,
            string actorId,
            string npcId,
            string approach,
            int difficulty = 10)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor) ||
                    !repo.Characters.TryGetValue(npcId, out CharacterRecord npc))
                    return SimulationResult.Fail("UNKNOWN_CHARACTER", "Character not found.");

                SkillDefinition socialSkill = FindSkillByTag(repo.Manifest, "social", "persuade", "negotiate", "insight", "talk")
                    ?? repo.Manifest.Skills.FirstOrDefault();
                string attrId = socialSkill != null ? socialSkill.GoverningAttributeId : repo.Manifest.Attributes[0].Id;

                SituationRecord linkedSit = repo.Situations.Values.FirstOrDefault(s =>
                    (s.Status == SituationStatus.Active || s.Status == SituationStatus.Changed) &&
                    (s.ParticipantIds.Contains(npc.Id, StringComparer.OrdinalIgnoreCase) ||
                     string.Equals(s.RegionId, npc.RegionId, StringComparison.OrdinalIgnoreCase)));

                EpisodeRecord ep = repo.EnsureActiveEpisode(
                    linkedSit?.Id ?? ("sit.social." + npc.Id),
                    "Negotiation with " + npc.Name,
                    npc.RegionId + "::social::" + npc.Id + "::" + (approach ?? "parley"));
                ep.Contributors.Add(actor.Id);

                RelationshipState rel = GetOrCreateRelationship(npc, actor.Id);
                int relMod = Math.Max(-2, Math.Min(2, rel.Trust / 2));
                ActionCheckResult check = ProgressionKernel.RollCheck(
                    actor, repo.Manifest, repo.Rng, attrId, socialSkill?.Id, Math.Max(7, difficulty), relMod, ep.Id);

                repo.AdvanceTime(5);
                int xp = 0;
                string plain, numbers;
                if (check.Band == CheckOutcomeBand.Miss)
                {
                    AdjustRelationship(npc, actor.Id, trustDelta: -1, fearDelta: 0, note: $"Unconvincing {approach}");
                    plain = $"{actor.Name}'s {approach} with {npc.Name} fell flat";
                    numbers = check.Summary;
                }
                else if (check.Band == CheckOutcomeBand.SuccessWithCost)
                {
                    AdjustRelationship(npc, actor.Id, trustDelta: 1, fearDelta: 0, note: $"Tentative {approach}");
                    npc.IsHostile = false;
                    xp = repo.CloseEpisodeAndAward(ep.Id, objectiveCompleted: true, discoveryMade: true, actor.Id);
                    AdvanceSituationOnProgress(linkedSit, $"{actor.Name} reached a costly compromise with {npc.Name}.");
                    plain = $"{npc.Name} reluctantly agreed to {actor.Name}'s {approach}, expecting a favor in return";
                    numbers = $"{check.Summary}; +{xp} XP";
                }
                else
                {
                    AdjustRelationship(npc, actor.Id, trustDelta: 2, fearDelta: 0, note: $"Persuaded via {approach}");
                    npc.IsHostile = false;
                    npc.Mood = "cooperative";
                    xp = repo.CloseEpisodeAndAward(ep.Id, objectiveCompleted: true, discoveryMade: true, actor.Id);
                    AdvanceSituationOnProgress(linkedSit, $"{actor.Name} won {npc.Name}'s cooperation.");
                    plain = $"{npc.Name} was genuinely convinced by {actor.Name}'s {approach}";
                    numbers = $"{check.Summary}; +{xp} XP";
                }

                string summary = $"{plain} ({numbers}).";
                DurableEvent ev = repo.RecordEvent("social.check", plain + ".", actor.Id, npc.Id, detail: summary);
                repo.BumpSceneVersion();
                return SimulationResult.Success(summary, check, xp, ev.Id);
            }
        }

        public static SimulationResult TrainWithMentor(WorldRepository repo, string studentId, string mentorId, string skillId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(studentId, out CharacterRecord student) ||
                    !repo.Characters.TryGetValue(mentorId, out CharacterRecord mentor))
                    return SimulationResult.Fail("UNKNOWN_CHARACTER", "Character not found.");
                if (!string.Equals(student.RegionId, mentor.RegionId, StringComparison.OrdinalIgnoreCase))
                    return SimulationResult.Fail("OUT_OF_RANGE", $"{mentor.Name} is not in the same area.");
                if (mentor.IsHostile || mentor.IsDefeated)
                    return SimulationResult.Fail("MENTOR_UNAVAILABLE", $"{mentor.Name} is not willing or able to teach right now.");

                string resolved = ProgressionKernel.ResolveSkillId(repo.Manifest, skillId)
                    ?? mentor.Progression.Skills.Where(kv => kv.Value.Rank >= 1).Select(kv => kv.Key).FirstOrDefault()
                    ?? repo.Manifest.Skills.FirstOrDefault()?.Id;
                if (resolved == null)
                    return SimulationResult.Fail("UNKNOWN_SKILL", "Unknown skill.");

                int desiredRank = student.Progression.Skills.TryGetValue(resolved, out SkillState studentSt) ? studentSt.Rank + 1 : 1;
                int mentorRank = mentor.Progression.Skills.TryGetValue(resolved, out SkillState mentorSt) ? mentorSt.Rank : 0;
                if (mentorRank < Math.Max(1, desiredRank))
                {
                    // Friendly NPC specialists have at least rank 1 in their primary trade if teaching rank 1
                    if (desiredRank == 1 && mentor.Progression.Skills.Values.Any(s => s.Rank >= 1))
                        mentorRank = 1;
                    else
                        return SimulationResult.Fail("MENTOR_UNQUALIFIED", $"{mentor.Name} does not hold Rank {desiredRank} in that skill.");
                }

                ProgressionKernel.GrantSkillInstruction(student, repo.Manifest, resolved, hours: 2);
                repo.AdvanceTime(120);
                SkillDefinition def = repo.Manifest.Skills.First(s => string.Equals(s.Id, resolved, StringComparison.OrdinalIgnoreCase));
                DurableEvent ev = repo.RecordEvent("skill.train", $"{mentor.Name} instructed {student.Name} in {def.Name} for 2 hours.", student.Id, mentor.Id);
                repo.BumpSceneVersion();
                return SimulationResult.Success($"Trained in {def.Name} with {mentor.Name} (2 world-hours; skill unlocked for LP purchase).", eventId: ev.Id);
            }
        }

        public static SimulationResult StudySkillRank(WorldRepository repo, string actorId, string skillId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor) || actor.IsDefeated)
                    return SimulationResult.Fail("INVALID_ACTOR", "Actor cannot train right now.");
                bool activeCombat = repo.Characters.Values.Any(c =>
                    c.IsHostile && !c.IsDefeated &&
                    string.Equals(c.RegionId, actor.RegionId, StringComparison.OrdinalIgnoreCase) &&
                    c.Relationships.TryGetValue(actor.Id, out RelationshipState rel) && rel.Trust < 0);
                if (activeCombat)
                    return SimulationResult.Fail("IN_COMBAT", "Resolve active combat before spending a 10-minute learning interval.");

                if (!ProgressionKernel.PurchaseSkillRank(actor, repo.Manifest, skillId, out string err))
                    return SimulationResult.Fail("SKILL_LOCKED", err);

                repo.AdvanceTime(10); // Spec §5: explicit safe 10-minute learning interval
                string resolved = ProgressionKernel.ResolveSkillId(repo.Manifest, skillId);
                SkillDefinition def = repo.Manifest.Skills.First(s => string.Equals(s.Id, resolved, StringComparison.OrdinalIgnoreCase));
                int newRank = actor.Progression.Skills[resolved].Rank;
                DurableEvent ev = repo.RecordEvent("skill.learn", $"{actor.Name} advanced {def.Name} to Rank {newRank} (+10m).", actor.Id, resolved);
                repo.BumpSceneVersion();
                return SimulationResult.Success($"Learned {def.Name} Rank {newRank}! (+10m)", eventId: ev.Id);
            }
        }

        public static SimulationResult Rest(WorldRepository repo, string actorId, bool fullRest)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(actorId, out CharacterRecord actor))
                    return SimulationResult.Fail("UNKNOWN_ACTOR", "Actor not found.");
                bool anyHostileNearby = repo.Characters.Values.Any(c =>
                    c.IsHostile && !c.IsDefeated && string.Equals(c.RegionId, actor.RegionId, StringComparison.OrdinalIgnoreCase));
                if (anyHostileNearby)
                    return SimulationResult.Fail("UNSAFE_AREA", "Cannot rest while hostile threats are active in this area!");

                int duration = fullRest ? 480 : 30;
                repo.AdvanceTime(duration);
                if (!ProgressionKernel.ApplyRest(actor, repo.Manifest, repo.Campaign.WorldMinutes, fullRest, out _, out string msg))
                    return SimulationResult.Fail("REST_COOLDOWN", msg);

                DurableEvent ev = repo.RecordEvent("character.rest", $"{actor.Name}: {msg}", actor.Id);
                repo.MarkRestorePoint();
                repo.BumpSceneVersion();
                return SimulationResult.Success(msg, eventId: ev.Id);
            }
        }

        public static SimulationResult TravelToRegion(WorldRepository repo, string targetRegionId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Regions.TryGetValue(targetRegionId, out RegionRecord dest))
                    return SimulationResult.Fail("REGION_NOT_READY", "Destination region is not generated yet.");
                CharacterRecord player = repo.Player;
                if (player == null)
                    return SimulationResult.Fail("NO_PLAYER", "Player missing.");

                repo.Campaign.CurrentRegionId = dest.Id;
                dest.Unvisited = false; // discovered now (it may have been authored ahead of time)
                player.RegionId = dest.Id;
                player.Position = new Vec3Data(dest.SpawnPoint.X, dest.SpawnPoint.Y, dest.SpawnPoint.Z);
                repo.AdvanceTime(15);
                DurableEvent ev = repo.RecordEvent("world.travel", $"{player.Name} traveled to {dest.Name}.", player.Id, dest.Id);
                repo.MarkRestorePoint();
                repo.BumpSceneVersion();
                return SimulationResult.Success($"Arrived at {dest.Name}.", eventId: ev.Id);
            }
        }

        public static RelationshipState GetOrCreateRelationship(CharacterRecord owner, string targetId)
        {
            if (!owner.Relationships.TryGetValue(targetId, out RelationshipState rel))
            {
                rel = new RelationshipState();
                owner.Relationships[targetId] = rel;
            }
            return rel;
        }

        public static void AdjustRelationship(CharacterRecord owner, string targetId, int trustDelta, int fearDelta, string note)
        {
            RelationshipState rel = GetOrCreateRelationship(owner, targetId);
            rel.Trust = Math.Max(-10, Math.Min(10, rel.Trust + trustDelta));
            rel.Fear = Math.Max(0, Math.Min(10, rel.Fear + fearDelta));
            if (!string.IsNullOrWhiteSpace(note))
                rel.Note = note;
        }

        /// <summary>
        /// Deterministic non-overlapping coordinate layout for any generated region so
        /// LLM-proposed entities/props/exits are always navigable and reachable.
        /// </summary>
        public static void LayoutRegionDeterministically(
            RegionRecord region,
            IList<CharacterRecord> regionCharacters,
            IList<ItemRecord> groundItems)
        {
            float halfW = Math.Max(12f, region.Width * 0.5f);
            float halfD = Math.Max(12f, region.Depth * 0.5f);
            region.Width = halfW * 2f;
            region.Depth = halfD * 2f;
            region.SpawnPoint = new Vec3Data(0f, 0f, -halfD + 4f);

            var rng = new DeterministicRng(region.Seed == 0 ? 1337u : region.Seed);
            var occupied = new List<Vec3Data> { region.SpawnPoint };

            // Place exits cleanly on perimeter walls
            string[] dirs = { "north", "east", "west", "south" };
            for (int i = 0; i < region.Exits.Count; i++)
            {
                RegionExit exit = region.Exits[i];
                string d = string.IsNullOrWhiteSpace(exit.Direction) ? dirs[i % dirs.Length] : exit.Direction.ToLowerInvariant();
                exit.Direction = d;
                if (d.Contains("north")) exit.Position = new Vec3Data(0f, 0f, halfD - 1.5f);
                else if (d.Contains("east")) exit.Position = new Vec3Data(halfW - 1.5f, 0f, 0f);
                else if (d.Contains("west")) exit.Position = new Vec3Data(-halfW + 1.5f, 0f, 0f);
                else exit.Position = new Vec3Data(4f, 0f, -halfD + 1.5f);
                occupied.Add(exit.Position);
            }

            // Place props in clear spots
            foreach (PropRecord prop in region.Props)
            {
                if (IsZero(prop.Position))
                    prop.Position = PickClearSpot(rng, halfW - 4f, halfD - 4f, occupied, 3.5f);
                else
                    occupied.Add(prop.Position);
                if (prop.Scale == null || prop.Scale.Y <= 0.1f)
                    prop.Scale = new Vec3Data(1.6f, 1.4f, 1.6f);
            }

            // Place NPCs/monsters in clear spots
            if (regionCharacters != null)
            {
                foreach (CharacterRecord ch in regionCharacters)
                {
                    if (ch.Kind == EntityKind.Player)
                    {
                        ch.Position = new Vec3Data(region.SpawnPoint.X, 0f, region.SpawnPoint.Z);
                        continue;
                    }
                    if (IsZero(ch.Position))
                        ch.Position = PickClearSpot(rng, halfW - 5f, halfD - 5f, occupied, 3.0f);
                    else
                        occupied.Add(ch.Position);
                }
            }

            // Place ground items in clear spots
            if (groundItems != null)
            {
                foreach (ItemRecord it in groundItems)
                {
                    if (!string.IsNullOrEmpty(it.OwnerEntityId)) continue;
                    if (IsZero(it.Position))
                        it.Position = PickClearSpot(rng, halfW - 4.5f, halfD - 4.5f, occupied, 2.2f);
                    else
                        occupied.Add(it.Position);
                }
            }
        }

        private static bool IsZero(Vec3Data v) =>
            v == null || (Math.Abs(v.X) < 0.01f && Math.Abs(v.Y) < 0.01f && Math.Abs(v.Z) < 0.01f);

        private static Vec3Data PickClearSpot(DeterministicRng rng, float maxAbsX, float maxAbsZ, List<Vec3Data> occupied, float minDist)
        {
            float safeMaxX = Math.Max(2f, maxAbsX);
            float safeMaxZ = Math.Max(2f, maxAbsZ);
            for (int attempt = 0; attempt < 48; attempt++)
            {
                float x = (rng.NextFloat() * 2f - 1f) * safeMaxX;
                float z = (rng.NextFloat() * 2f - 1f) * safeMaxZ;
                bool ok = true;
                foreach (Vec3Data o in occupied)
                {
                    float dx = o.X - x;
                    float dz = o.Z - z;
                    if (dx * dx + dz * dz < minDist * minDist)
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok)
                {
                    var chosen = new Vec3Data((float)Math.Round(x, 1), 0f, (float)Math.Round(z, 1));
                    occupied.Add(chosen);
                    return chosen;
                }
            }
            int idx = occupied.Count;
            var fallback = new Vec3Data(((idx * 2.7f) % (safeMaxX * 2f)) - safeMaxX, 0f, (((idx / 4) * 2.7f) % (safeMaxZ * 2f)) - safeMaxZ);
            occupied.Add(fallback);
            return fallback;
        }

        private static SkillDefinition FindSkillByTag(RulesManifest manifest, params string[] tags)
        {
            foreach (SkillDefinition skill in manifest.Skills)
            {
                if (skill.ActionTags != null && skill.ActionTags.Any(t => tags.Any(q => t.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)))
                    return skill;
                if (tags.Any(q => skill.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  skill.Description.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                    return skill;
            }
            return null;
        }

        private static int GetBestCombatRank(CharacterRecord entity, RulesManifest manifest)
        {
            SkillDefinition combat = FindSkillByTag(manifest, "combat", "attack", "fight", "tactics");
            if (combat != null && entity.Progression.Skills.TryGetValue(combat.Id, out SkillState st) && st.Usable)
                return st.Rank;
            return 0;
        }

        private static int BestEquipmentModifier(WorldRepository repo, CharacterRecord actor, IEnumerable<string> desiredTags)
        {
            int best = 0;
            foreach (string itemId in actor.InventoryItemIds)
            {
                if (!repo.Items.TryGetValue(itemId, out ItemRecord item) || item.CheckModifier == 0)
                    continue;
                if (desiredTags == null || item.Tags == null || item.Tags.Count == 0 ||
                    item.Tags.Any(t => desiredTags.Any(d => string.Equals(t, d, StringComparison.OrdinalIgnoreCase))))
                {
                    if (Math.Abs(item.CheckModifier) > Math.Abs(best))
                        best = item.CheckModifier;
                }
            }
            return Math.Max(-2, Math.Min(2, best));
        }

        private static void AdvanceSituationOnProgress(SituationRecord sit, string note)
        {
            if (sit == null) return;
            if (sit.Status == SituationStatus.Active)
            {
                sit.Status = SituationStatus.Changed;
                sit.ResolutionSummary = note;
            }
            else if (sit.Status == SituationStatus.Changed)
            {
                sit.Status = SituationStatus.Resolved;
                sit.ResolutionSummary = note;
            }
        }
    }
}
