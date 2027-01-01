using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace EchoCradle.Rpg
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum CheckOutcomeBand
    {
        Miss,
        SuccessWithCost,
        CleanSuccess
    }

    public sealed class ActionCheckResult
    {
        public int Die1 { get; set; }
        public int Die2 { get; set; }
        public int AttributeRating { get; set; }
        public int SkillRank { get; set; }
        public int SituationalModifier { get; set; }
        public int Total { get; set; }
        public int Target { get; set; }
        public string AttributeId { get; set; } = "";
        public string SkillId { get; set; } = "";
        public CheckOutcomeBand Band { get; set; }
        public string Summary { get; set; } = "";
    }

    public sealed class DeterministicRng
    {
        private uint _state;

        public DeterministicRng(uint seed)
        {
            _state = seed == 0 ? 0x6D2B79F5u : seed;
        }

        public uint State => _state;

        public uint NextUInt()
        {
            uint x = _state;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _state = x == 0 ? 0x9E3779B9u : x;
            return _state;
        }

        public int NextRange(int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive) return minInclusive;
            uint span = (uint)(maxExclusive - minInclusive);
            return minInclusive + (int)(NextUInt() % span);
        }

        public float NextFloat() => (NextUInt() & 0x00FFFFFFu) / (float)0x01000000u;

        public int RollD6() => NextRange(1, 7);
    }

    /// <summary>
    /// Authoritative, setting-agnostic RPG progression and check engine implementing
    /// ideas/model-orchestrator/game_idea/skills-and-progression.md.
    /// </summary>
    public static class ProgressionKernel
    {
        public const int MaxLevel = 20;
        public const int MaxAttributeRating = 5;
        public const int MaxSkillRank = 5;

        public static int XpThresholdForLevel(int level)
        {
            int clamped = Math.Max(1, Math.Min(MaxLevel, level));
            return 50 * clamped * (clamped - 1);
        }

        public static int MinLevelForSkillRank(int desiredRank)
        {
            switch (desiredRank)
            {
                case 1: return 1;
                case 2: return 2;
                case 3: return 4;
                case 4: return 7;
                case 5: return 11;
                default: throw new ArgumentOutOfRangeException(nameof(desiredRank));
            }
        }

        /// <summary>
        /// Kilograms somebody can just push over the ground, from their rating in the world's strength attribute:
        /// 1 = 59, 2 (average) = 80, 3 = 109, 4 = 148, 5 = 201. Average in a world without such an attribute.
        /// </summary>
        public static float PushStrength(CharacterRecord person, RulesManifest manifest)
        {
            int rating = 2;
            if (!string.IsNullOrEmpty(manifest?.StrengthAttributeId) && person != null &&
                person.Progression.Attributes.TryGetValue(manifest.StrengthAttributeId, out int own)) rating = Math.Max(0, Math.Min(MaxAttributeRating, own));
            return 80f * (float)Math.Pow(1.36, rating - 2);
        }

        public static int CalculateResourceMax(int governingAttributeRating)
        {
            int clamped = Math.Max(0, Math.Min(MaxAttributeRating, governingAttributeRating));
            return 6 + 2 * clamped;
        }

        public static void ValidateManifest(RulesManifest manifest)
        {
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            if (manifest.Attributes == null || manifest.Attributes.Count < 3 || manifest.Attributes.Count > 6)
                throw new InvalidOperationException("Manifest must define between 3 and 6 core attributes.");

            var attrIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (AttributeDefinition attr in manifest.Attributes)
            {
                if (string.IsNullOrWhiteSpace(attr.Id) || string.IsNullOrWhiteSpace(attr.Name))
                    throw new InvalidOperationException("Attribute definition requires non-empty Id and Name.");
                if (!attrIds.Add(attr.Id))
                    throw new InvalidOperationException("Duplicate attribute ID: " + attr.Id);
            }

            if (manifest.Resources == null || manifest.Resources.Count == 0)
                throw new InvalidOperationException("Manifest must define at least one integrity resource.");

            int integrityCount = 0;
            var resIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ResourceDefinition res in manifest.Resources)
            {
                if (string.IsNullOrWhiteSpace(res.Id) || string.IsNullOrWhiteSpace(res.Name))
                    throw new InvalidOperationException("Resource definition requires non-empty Id and Name.");
                if (!resIds.Add(res.Id))
                    throw new InvalidOperationException("Duplicate resource ID: " + res.Id);
                if (!attrIds.Contains(res.GoverningAttributeId))
                    throw new InvalidOperationException("Resource " + res.Id + " references unknown attribute " + res.GoverningAttributeId);
                if (res.IsIntegrity) integrityCount++;
            }
            if (integrityCount != 1)
                throw new InvalidOperationException("Manifest must designate exactly one integrity resource.");

            if (manifest.Skills == null || manifest.Skills.Count == 0)
                throw new InvalidOperationException("Manifest must define at least one skill.");

            var skillIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SkillDefinition skill in manifest.Skills)
            {
                if (string.IsNullOrWhiteSpace(skill.Id) || string.IsNullOrWhiteSpace(skill.Name))
                    throw new InvalidOperationException("Skill definition requires non-empty Id and Name.");
                if (!skillIds.Add(skill.Id))
                    throw new InvalidOperationException("Duplicate skill ID: " + skill.Id);
                if (!attrIds.Contains(skill.GoverningAttributeId))
                    throw new InvalidOperationException("Skill " + skill.Id + " references unknown attribute " + skill.GoverningAttributeId);
            }
        }

        public static void InitializeEntityProgression(
            CharacterRecord entity,
            RulesManifest manifest,
            int level = 1,
            IDictionary<string, int> preferredAttributes = null,
            IEnumerable<string> backgroundSkills = null)
        {
            ValidateManifest(manifest);
            level = Math.Max(1, Math.Min(MaxLevel, level));
            int n = manifest.Attributes.Count;
            int creationBudget = 2 * n;

            var ratings = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (AttributeDefinition attr in manifest.Attributes)
                ratings[attr.Id] = 2;

            if (preferredAttributes != null && preferredAttributes.Count > 0)
            {
                int sum = 0;
                bool valid = true;
                var candidate = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (AttributeDefinition attr in manifest.Attributes)
                {
                    int val = preferredAttributes.TryGetValue(attr.Id, out int v) ? v : 2;
                    if (val < 1 || val > 3) valid = false;
                    candidate[attr.Id] = Math.Max(1, Math.Min(3, val));
                    sum += candidate[attr.Id];
                }
                if (valid && sum == creationBudget)
                {
                    ratings = candidate;
                }
                else
                {
                    // Normalize deterministically into exact 2N budget with each rating in [1..3].
                    ratings = candidate;
                    foreach (AttributeDefinition attr in manifest.Attributes)
                    {
                        while (sum > creationBudget && ratings[attr.Id] > 1)
                        {
                            ratings[attr.Id]--;
                            sum--;
                        }
                        while (sum < creationBudget && ratings[attr.Id] < 3)
                        {
                            ratings[attr.Id]++;
                            sum++;
                        }
                    }
                }
            }

            var prog = new ProgressionState
            {
                Level = level,
                Xp = XpThresholdForLevel(level),
                AttributePoints = level / 2,
                LearningPoints = 4 + 2 * (level - 1),
                Attributes = ratings
            };

            foreach (SkillDefinition skill in manifest.Skills)
            {
                prog.Skills[skill.Id] = new SkillState
                {
                    Discovered = false,
                    Available = false,
                    Rank = 0,
                    Usable = true
                };
            }

            if (backgroundSkills != null)
            {
                foreach (string rawId in backgroundSkills)
                {
                    string skillId = ResolveSkillId(manifest, rawId);
                    if (skillId == null || !prog.Skills.TryGetValue(skillId, out SkillState state))
                        continue;
                    state.Discovered = true;
                    state.Available = true;
                    state.AccessEvidence = "background";
                    if (prog.LearningPoints >= 1 && state.Rank == 0)
                    {
                        state.Rank = 1;
                        prog.LearningPoints -= 1;
                    }
                }
            }

            foreach (ResourceDefinition res in manifest.Resources)
            {
                int gov = prog.Attributes.TryGetValue(res.GoverningAttributeId, out int r) ? r : 2;
                int max = CalculateResourceMax(gov);
                prog.Resources[res.Id] = new ResourcePoolState
                {
                    Current = max,
                    Maximum = max,
                    LastShortRestMinute = -10000,
                    LastFullRestMinute = -10000
                };
            }

            entity.Progression = prog;
            entity.IsDefeated = false;
        }

        public static string ResolveAttributeId(RulesManifest manifest, string nameOrId)
        {
            if (string.IsNullOrWhiteSpace(nameOrId) || manifest == null) return null;
            string key = nameOrId.Trim();
            foreach (AttributeDefinition attr in manifest.Attributes)
                if (string.Equals(attr.Id, key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(attr.Name, key, StringComparison.OrdinalIgnoreCase))
                    return attr.Id;
            if (manifest.Aliases != null && manifest.Aliases.TryGetValue(key, out string mapped))
            {
                foreach (AttributeDefinition attr in manifest.Attributes)
                    if (string.Equals(attr.Id, mapped, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(attr.Name, mapped, StringComparison.OrdinalIgnoreCase))
                        return attr.Id;
            }
            return null;
        }

        public static string ResolveSkillId(RulesManifest manifest, string nameOrId)
        {
            if (string.IsNullOrWhiteSpace(nameOrId) || manifest == null) return null;
            string key = nameOrId.Trim();
            foreach (SkillDefinition skill in manifest.Skills)
                if (string.Equals(skill.Id, key, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(skill.Name, key, StringComparison.OrdinalIgnoreCase))
                    return skill.Id;
            if (manifest.Aliases != null && manifest.Aliases.TryGetValue(key, out string mapped))
            {
                foreach (SkillDefinition skill in manifest.Skills)
                    if (string.Equals(skill.Id, mapped, StringComparison.OrdinalIgnoreCase))
                        return skill.Id;
            }
            return null;
        }

        public static string GetIntegrityResourceId(RulesManifest manifest)
        {
            foreach (ResourceDefinition res in manifest.Resources)
                if (res.IsIntegrity) return res.Id;
            return manifest.Resources[0].Id;
        }

        public static ActionCheckResult RollCheck(
            CharacterRecord actor,
            RulesManifest manifest,
            DeterministicRng rng,
            string attributeId,
            string skillId,
            int targetDifficulty,
            int situationalModifier = 0,
            string episodeId = null)
        {
            if (actor == null) throw new ArgumentNullException(nameof(actor));
            if (manifest == null) throw new ArgumentNullException(nameof(manifest));
            if (rng == null) throw new ArgumentNullException(nameof(rng));

            string resolvedAttr = ResolveAttributeId(manifest, attributeId) ?? manifest.Attributes[0].Id;
            string resolvedSkill = ResolveSkillId(manifest, skillId);

            int attrRating = actor.Progression.Attributes.TryGetValue(resolvedAttr, out int a) ? a : 0;
            int skillRank = 0;
            if (resolvedSkill != null)
            {
                SkillDefinition def = manifest.Skills.First(s => string.Equals(s.Id, resolvedSkill, StringComparison.OrdinalIgnoreCase));
                if (!actor.Progression.Skills.TryGetValue(resolvedSkill, out SkillState state))
                {
                    state = new SkillState();
                    actor.Progression.Skills[resolvedSkill] = state;
                }
                state.Discovered = true;
                if (!def.AllowUntrained && state.Rank < 1)
                    throw new InvalidOperationException("Skill " + def.Name + " cannot be attempted untrained.");
                if (state.Usable)
                    skillRank = state.Rank;

                if (!string.IsNullOrWhiteSpace(episodeId))
                {
                    state.PracticeAttempts += 1;
                    if (!state.PracticeEpisodes.Contains(episodeId, StringComparer.OrdinalIgnoreCase))
                        state.PracticeEpisodes.Add(episodeId);
                    // Spec §5: 3 meaningful relevant attempts across >= 2 distinct challenge episodes
                    if (!state.Available && state.PracticeAttempts >= 3 && state.PracticeEpisodes.Count >= 2)
                    {
                        state.Available = true;
                        state.AccessEvidence = "practice";
                    }
                }
            }

            int clampedMod = Math.Max(-2, Math.Min(2, situationalModifier));
            int d1 = rng.RollD6();
            int d2 = rng.RollD6();
            int total = d1 + d2 + attrRating + skillRank + clampedMod;

            CheckOutcomeBand band;
            if (total < targetDifficulty)
                band = CheckOutcomeBand.Miss;
            else if (total < targetDifficulty + 3)
                band = CheckOutcomeBand.SuccessWithCost;
            else
                band = CheckOutcomeBand.CleanSuccess;

            return new ActionCheckResult
            {
                Die1 = d1,
                Die2 = d2,
                AttributeId = resolvedAttr,
                SkillId = resolvedSkill ?? "",
                AttributeRating = attrRating,
                SkillRank = skillRank,
                SituationalModifier = clampedMod,
                Total = total,
                Target = targetDifficulty,
                Band = band,
                Summary = $"2d6({d1}+{d2}) + {attrRating} + {skillRank} + ({clampedMod}) = {total} vs {targetDifficulty} [{band}]"
            };
        }

        public static int ComputeOpposedTarget(CharacterRecord defender, RulesManifest manifest, string defenseAttributeId, string defenseSkillId)
        {
            string attrId = ResolveAttributeId(manifest, defenseAttributeId) ?? manifest.Attributes[0].Id;
            int attr = defender.Progression.Attributes.TryGetValue(attrId, out int a) ? a : 0;
            string skillId = ResolveSkillId(manifest, defenseSkillId);
            int skill = 0;
            if (skillId != null && defender.Progression.Skills.TryGetValue(skillId, out SkillState st) && st.Usable)
                skill = st.Rank;
            return 7 + attr + skill;
        }

        public static int AwardEpisodeXp(
            CharacterRecord entity,
            EpisodeRecord episode,
            HashSet<string> awardLedger,
            Dictionary<string, long> challengeCooldowns)
        {
            if (entity == null || episode == null || !episode.IsClosed) return 0;
            if (!episode.Contributors.Contains(entity.Id)) return 0;

            string dedupKey = entity.Id + "::" + episode.Id;
            if (!awardLedger.Add(dedupKey)) return 0;

            if (!string.IsNullOrWhiteSpace(episode.Fingerprint))
            {
                string fpKey = entity.Id + "::fp::" + episode.Fingerprint;
                if (challengeCooldowns.TryGetValue(fpKey, out long lastMinute) &&
                    episode.ClosedMinute - lastMinute < 24 * 60)
                    return 0;
                challengeCooldowns[fpKey] = episode.ClosedMinute;
            }

            int award = 20;
            if (episode.ObjectiveContributors.Contains(entity.Id)) award += 10;
            if (episode.DiscoveryContributors.Contains(entity.Id)) award += 10;
            award = Math.Min(40, award);

            ApplyXp(entity, award);
            return award;
        }

        public static void ApplyXp(CharacterRecord entity, int earnedXp)
        {
            if (earnedXp <= 0) return;
            ProgressionState prog = entity.Progression;
            prog.Xp += earnedXp;
            while (prog.Level < MaxLevel && prog.Xp >= XpThresholdForLevel(prog.Level + 1))
            {
                prog.Level += 1;
                prog.LearningPoints += 2;
                if (prog.Level % 2 == 0)
                    prog.AttributePoints += 1;
            }
        }

        public static bool SpendAttributePoint(CharacterRecord entity, RulesManifest manifest, string attributeId, out string error)
        {
            error = null;
            ProgressionState prog = entity.Progression;
            if (prog.AttributePoints < 1)
            {
                error = "No attribute points available.";
                return false;
            }
            string resolved = ResolveAttributeId(manifest, attributeId);
            if (resolved == null)
            {
                error = "Unknown attribute.";
                return false;
            }
            int current = prog.Attributes.TryGetValue(resolved, out int val) ? val : 0;
            if (current >= MaxAttributeRating)
            {
                error = "Attribute is already at maximum rating (5).";
                return false;
            }
            prog.Attributes[resolved] = current + 1;
            prog.AttributePoints -= 1;

            // Recalculate governed resource caps WITHOUT refilling current values (spec §7).
            foreach (ResourceDefinition res in manifest.Resources)
            {
                if (string.Equals(res.GoverningAttributeId, resolved, StringComparison.OrdinalIgnoreCase) &&
                    prog.Resources.TryGetValue(res.Id, out ResourcePoolState pool))
                {
                    pool.Maximum = CalculateResourceMax(prog.Attributes[resolved]);
                    if (pool.Current > pool.Maximum) pool.Current = pool.Maximum;
                }
            }
            return true;
        }

        public static void GrantSkillInstruction(CharacterRecord entity, RulesManifest manifest, string skillId, int hours = 2)
        {
            string resolved = ResolveSkillId(manifest, skillId);
            if (resolved == null) return;
            if (!entity.Progression.Skills.TryGetValue(resolved, out SkillState state))
            {
                state = new SkillState();
                entity.Progression.Skills[resolved] = state;
            }
            state.Discovered = true;
            state.InstructionHoursSinceRank += Math.Max(0, hours);
            if (state.InstructionHoursSinceRank >= 2)
            {
                state.Available = true;
                if (string.IsNullOrEmpty(state.AccessEvidence))
                    state.AccessEvidence = "instruction";
            }
        }

        public static bool PurchaseSkillRank(CharacterRecord entity, RulesManifest manifest, string skillId, out string error)
        {
            error = null;
            string resolved = ResolveSkillId(manifest, skillId);
            if (resolved == null)
            {
                error = "Unknown skill.";
                return false;
            }
            ProgressionState prog = entity.Progression;
            if (!prog.Skills.TryGetValue(resolved, out SkillState state) || !state.Discovered || !state.Available)
            {
                error = "Skill has not been unlocked through background, practice, instruction, or milestone.";
                return false;
            }
            if (state.Rank >= MaxSkillRank)
            {
                error = "Skill is already at maximum rank (5).";
                return false;
            }
            int desiredRank = state.Rank + 1;
            int minLevel = MinLevelForSkillRank(desiredRank);
            if (prog.Level < minLevel)
            {
                error = $"Requires character level {minLevel} for rank {desiredRank}.";
                return false;
            }
            if (prog.LearningPoints < desiredRank)
            {
                error = $"Requires {desiredRank} LP (have {prog.LearningPoints}).";
                return false;
            }
            if (desiredRank > 1)
            {
                bool hasEvidence = state.PracticeEpisodes.Count >= 2 ||
                                   state.InstructionHoursSinceRank >= 2 ||
                                   state.MilestoneSinceRank;
                if (!hasEvidence)
                {
                    error = "Higher rank requires fresh practice in 2 episodes, 2h instruction, or a milestone.";
                    return false;
                }
            }
            prog.LearningPoints -= desiredRank;
            state.Rank = desiredRank;
            state.PracticeAttempts = 0;
            state.PracticeEpisodes.Clear();
            state.InstructionHoursSinceRank = 0;
            state.MilestoneSinceRank = false;
            return true;
        }

        public static int ModifyResource(CharacterRecord entity, RulesManifest manifest, string resourceId, int delta)
        {
            if (!entity.Progression.Resources.TryGetValue(resourceId, out ResourcePoolState pool))
                return 0;
            int before = pool.Current;
            pool.Current = Math.Max(0, Math.Min(pool.Maximum, pool.Current + delta));
            string integrityId = GetIntegrityResourceId(manifest);
            if (string.Equals(resourceId, integrityId, StringComparison.OrdinalIgnoreCase))
                entity.IsDefeated = pool.Current <= 0;
            return pool.Current - before;
        }

        public static bool ApplyRest(CharacterRecord entity, RulesManifest manifest, long currentMinute, bool fullRest, out int totalRecovered, out string message)
        {
            totalRecovered = 0;
            bool anyEligible = false;
            foreach (ResourceDefinition def in manifest.Resources)
            {
                if (def.Recovery != RecoveryProfile.Rest) continue;
                if (!entity.Progression.Resources.TryGetValue(def.Id, out ResourcePoolState pool)) continue;

                if (fullRest)
                {
                    if (currentMinute - pool.LastFullRestMinute < 24 * 60) continue;
                    anyEligible = true;
                    int gain = pool.Maximum - pool.Current;
                    pool.Current = pool.Maximum;
                    pool.LastFullRestMinute = currentMinute;
                    pool.LastShortRestMinute = currentMinute;
                    totalRecovered += gain;
                }
                else
                {
                    if (currentMinute - pool.LastShortRestMinute < 4 * 60) continue;
                    anyEligible = true;
                    int quarter = (pool.Maximum + 3) / 4;
                    int gain = Math.Min(quarter, pool.Maximum - pool.Current);
                    pool.Current += gain;
                    pool.LastShortRestMinute = currentMinute;
                    totalRecovered += gain;
                }
            }

            string integrityId = GetIntegrityResourceId(manifest);
            if (entity.Progression.Resources.TryGetValue(integrityId, out ResourcePoolState integrity) && integrity.Current > 0)
                entity.IsDefeated = false;

            if (!anyEligible)
            {
                message = fullRest
                    ? "Full rest is on cooldown (once per 24 world-hours)."
                    : "Short rest is on cooldown (requires 4 world-hours between rests).";
                return false;
            }
            message = fullRest
                ? $"Completed an 8-hour full rest (+{totalRecovered} restored)."
                : $"Completed a 30-minute rest (+{totalRecovered} restored).";
            return true;
        }
    }
}
