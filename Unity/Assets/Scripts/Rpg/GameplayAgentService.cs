using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Scoped AI Agent Services:
    /// 1. NPC Agent (scoped to its own memory, personality, inventory, and relationship tools).
    /// 2. Freeform Player Action & Director/Narrator Service (interprets creative text/voice actions
    ///    into authoritative engine checks/effects and reacts to durable world events).
    /// </summary>
    public sealed class GameplayAgentService
    {
        /// <summary>
        /// Deadline for every in-game LLM call. The agentic model (Qwen4) reasons at its
        /// default effort ("low"), which may think for up to 2048 tokens before answering
        /// (~73 s at 28 tok/s on an L4) and may first need a reload after visual jobs.
        /// </summary>
        public const int LlmDeadlineMs = 120000;

        /// <summary>
        /// Conversation ID for the orchestrator's prompt cache: calls with the same key reuse
        /// the cached prompt prefix and are not evicted by one-shot calls (director, world
        /// generation). Characters outside <c>[A-Za-z0-9_.:-]</c> become <c>_</c> and the key is
        /// cut to 64 characters; a collision only costs a cache miss.
        /// </summary>
        public static string ConversationKey(string scope, string id)
        {
            string raw = string.IsNullOrEmpty(id) ? scope : scope + "." + id;
            int length = Math.Min(raw.Length, 64);
            var key = new char[length];
            for (int i = 0; i < length; i++)
            {
                char c = raw[i];
                bool allowed = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                               c == '_' || c == '.' || c == ':' || c == '-';
                key[i] = allowed ? c : '_';
            }
            return new string(key);
        }

        private readonly OrchestratorClient _client;

        public GameplayAgentService(OrchestratorClient client)
        {
            _client = client;
        }

        public async Task<(string reply, List<string> effects)> ConverseWithNpcAsync(
            WorldRepository repo,
            string npcId,
            string playerUtterance,
            Action<string> onDelta = null,
            CancellationToken token = default)
        {
            var effects = new List<string>();
            CharacterRecord npc;
            CharacterRecord player;
            lock (repo.SyncRoot)
            {
                if (!repo.Characters.TryGetValue(npcId, out npc) || npc.IsDefeated)
                    return ("...", effects);
                player = repo.Player;
            }

            string cleanInput = (playerUtterance ?? "").Trim();
            if (_client == null)
            {
                string fallback = BuildFallbackNpcReply(repo, npc, player, cleanInput, effects);
                onDelta?.Invoke(fallback);
                return (fallback, effects);
            }

            try
            {
                JObject view = repo.BuildCharacterAuthorizedView(npc.Id);
                var tools = new JArray
                {
                    ToolDefBuilder.Function("update_my_attitude", "Adjust your trust/mood toward the player and record what you remember.",
                        ("mood", ToolDefBuilder.Str("Your updated mood word", 2, 32), true),
                        ("trust_delta", ToolDefBuilder.Int("Trust change -2..+2", -2, 2), true),
                        ("memory_note", ToolDefBuilder.Str("Subjective recollection of what happened", 4, 160), true)),
                    ToolDefBuilder.Function("resolve_parley", "Resolve a consequential negotiation, persuasion, or request via the game's 2d6 social check.",
                        ("approach", ToolDefBuilder.Str("What the player is asking or proposing", 3, 80), true),
                        ("difficulty", ToolDefBuilder.Int("Target 7 (easy), 10 (standard), or 13 (hard)", 7, 16), true)),
                    ToolDefBuilder.Function("give_item_to_player", "Hand one of YOUR inventory items to the player if genuinely convinced.",
                        ("item_id", ToolDefBuilder.Str("ID of item in your inventory", 2, 64), true)),
                    ToolDefBuilder.Function("teach_skill", "Spend 2 world-hours instructing the player in a skill if friendly/willing.",
                        ("skill_name", ToolDefBuilder.Str("Skill name or ID to teach", 2, 48), true))
                };

                Func<string, JObject, JObject> handler = (name, args) =>
                {
                    if (name == "update_my_attitude")
                    {
                        lock (repo.SyncRoot)
                        {
                            npc.Mood = (string)args["mood"] ?? npc.Mood;
                            int td = Math.Max(-2, Math.Min(2, (int?)args["trust_delta"] ?? 0));
                            string note = (string)args["memory_note"] ?? "";
                            RpgSimulation.AdjustRelationship(npc, player.Id, td, 0, note);
                            repo.AppendKnowledge(npc.Id, "", "conversation", $"{player.Name} said '{cleanInput}' -> {note}", isBelief: true);
                            effects.Add($"{npc.Name} mood: {npc.Mood} (trust {(td >= 0 ? "+" : "")}{td})");
                            return new JObject { ["ok"] = true, ["mood"] = npc.Mood };
                        }
                    }
                    if (name == "resolve_parley")
                    {
                        SimulationResult res = RpgSimulation.ResolveSocialCheck(
                            repo, player.Id, npc.Id, (string)args["approach"] ?? "parley", (int?)args["difficulty"] ?? 10);
                        effects.Add(res.Message);
                        return new JObject
                        {
                            ["ok"] = res.Ok,
                            ["band"] = res.Check?.Band.ToString() ?? "None",
                            ["summary"] = res.Message
                        };
                    }
                    if (name == "give_item_to_player")
                    {
                        SimulationResult res = RpgSimulation.TransferItem(repo, npc.Id, player.Id, (string)args["item_id"] ?? "");
                        if (res.Ok) effects.Add(res.Message);
                        return new JObject { ["ok"] = res.Ok, ["message"] = res.Message };
                    }
                    if (name == "teach_skill")
                    {
                        SimulationResult res = RpgSimulation.TrainWithMentor(repo, player.Id, npc.Id, (string)args["skill_name"] ?? "");
                        if (res.Ok) effects.Add(res.Message);
                        return new JObject { ["ok"] = res.Ok, ["message"] = res.Message };
                    }
                    return new JObject { ["ok"] = false, ["error"] = "forbidden_tool" };
                };

                await _client.ResetSessionAsync(tools, handler, token).ConfigureAwait(false);
                var messages = new JArray
                {
                    new JObject
                    {
                        ["role"] = "system",
                        ["content"] = $"Roleplay ONLY as {npc.Name} ({npc.Role}) in a {repo.Campaign.WorldTheme} world. Speak in first person (2-4 concise sentences, no stage directions in asterisks). You only know your authorized view: {view.ToString(Formatting.None)}. If the player tries to persuade/bargain for something consequential, call resolve_parley first and react to the check result. Always call update_my_attitude when your impression changes."
                    },
                    new JObject
                    {
                        ["role"] = "user",
                        ["content"] = $"{player.Name}: {cleanInput}"
                    }
                };

                OrchestratorJob job = await _client.TextAsync(messages, 256, 0.7f, LlmDeadlineMs, onDelta, token,
                    conversationId: ConversationKey("npc", npc.Id)).ConfigureAwait(false);
                string text = WorldRepository.SanitizeAssistantProse(job.Text);
                if (string.IsNullOrEmpty(text))
                    text = BuildFallbackNpcReply(repo, npc, player, cleanInput, effects);

                repo.RecordEvent("dialogue.exchange", $"{player.Name} spoke with {npc.Name}: \"{Truncate(cleanInput, 60)}\" -> \"{Truncate(text, 80)}\"", player.Id, npc.Id);
                repo.SaveToDisk();
                return (text, effects);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                string fallback = BuildFallbackNpcReply(repo, npc, player, cleanInput, effects);
                onDelta?.Invoke(fallback);
                repo.SaveToDisk();
                return (fallback, effects);
            }
        }

        public async Task<(string narration, List<string> effects)> ResolveFreeformPlayerIntentAsync(
            WorldRepository repo,
            string playerIntentText,
            Action<string> onDelta = null,
            CancellationToken token = default)
        {
            var effects = new List<string>();
            string intent = (playerIntentText ?? "").Trim();
            if (string.IsNullOrEmpty(intent))
                return ("Specify what you want to do.", effects);

            if (_client == null)
            {
                string fb = ResolveDeterministicFreeform(repo, intent, effects);
                onDelta?.Invoke(fb);
                repo.SaveToDisk();
                return (fb, effects);
            }

            try
            {
                JObject revealable = repo.BuildRevealableNarratorView(6);
                RegionRecord reg = repo.CurrentRegion;
                var propIds = reg != null ? string.Join(", ", reg.Props.Take(8).Select(p => $"{p.Id} ({p.Label})")) : "none";
                var charIds = reg != null
                    ? string.Join(", ", repo.Characters.Values
                        .Where(c => c.Id != repo.Campaign.PlayerEntityId && c.RegionId == reg.Id)
                        .Take(8)
                        .Select(c => $"{c.Id} ({c.Name}, hostile={c.IsHostile})"))
                    : "none";
                var itemIds = reg != null
                    ? string.Join(", ", repo.Items.Values
                        .Where(i => i.RegionId == reg.Id || i.OwnerEntityId == repo.Campaign.PlayerEntityId)
                        .Take(10)
                        .Select(i => $"{i.Id} ({i.Name}, owned={i.OwnerEntityId == repo.Campaign.PlayerEntityId})"))
                    : "none";
                var skillNames = string.Join(", ", repo.Manifest.Skills.Take(8).Select(s => $"{s.Id} ({s.Name})"));

                var tools = new JArray
                {
                    ToolDefBuilder.Function("perform_skill_check", "Roll an authoritative 2d6 + attribute + skill check for an uncertain player action.",
                        ("skill_id", ToolDefBuilder.Str("Applicable skill ID or name", 2, 48), true),
                        ("difficulty", ToolDefBuilder.Int("Target 7, 10, 13, or 16", 7, 19), true),
                        ("action_label", ToolDefBuilder.Str("Short description of the attempted action", 3, 80), true)),
                    ToolDefBuilder.Function("interact_prop", "Attempt an action on a prop in the current area.",
                        ("prop_id", ToolDefBuilder.Str("Prop ID in current region", 2, 64), true)),
                    ToolDefBuilder.Function("pickup_item", "Pick up an unowned item in the current area.",
                        ("item_id", ToolDefBuilder.Str("Item ID in current region", 2, 64), true)),
                    ToolDefBuilder.Function("attack_target", "Execute a tactical combat exchange against a character/monster.",
                        ("target_id", ToolDefBuilder.Str("Target character/monster ID", 2, 64), true)),
                    ToolDefBuilder.Function("rest_camp", "Take a 30-minute rest or 8-hour full rest when the area is safe.",
                        ("full_rest", ToolDefBuilder.Bool("True for 8h full rest, false for 30m short rest"), true))
                };

                Func<string, JObject, JObject> handler = (name, args) =>
                {
                    CharacterRecord player = repo.Player;
                    if (name == "perform_skill_check")
                    {
                        string sk = (string)args["skill_id"] ?? "";
                        int diff = (int?)args["difficulty"] ?? 10;
                        string label = (string)args["action_label"] ?? intent;
                        lock (repo.SyncRoot)
                        {
                            SkillDefinition def = repo.Manifest.Skills.FirstOrDefault(s =>
                                string.Equals(s.Id, sk, StringComparison.OrdinalIgnoreCase) ||
                                s.Name.IndexOf(sk, StringComparison.OrdinalIgnoreCase) >= 0)
                                ?? repo.Manifest.Skills.First();
                            SituationRecord activeSit = repo.Situations.Values.FirstOrDefault(s =>
                                (s.Status == SituationStatus.Active || s.Status == SituationStatus.Changed) &&
                                string.Equals(s.RegionId, reg?.Id, StringComparison.OrdinalIgnoreCase));
                            string fp = activeSit != null
                                ? $"{reg?.Id}::sit::{activeSit.Id}::{def.Id}"
                                : $"{reg?.Id}::skill::{def.Id}";
                            EpisodeRecord ep = repo.EnsureActiveEpisode(activeSit?.Id ?? ("sit.freeform." + reg?.Id), label, fp);
                            ep.Contributors.Add(player.Id);
                            ActionCheckResult chk = ProgressionKernel.RollCheck(player, repo.Manifest, repo.Rng, def.GoverningAttributeId, def.Id, diff, 0, ep.Id);
                            repo.AdvanceTime(5);
                            int xp = 0;
                            if (chk.Band != CheckOutcomeBand.Miss)
                                xp = repo.CloseEpisodeAndAward(ep.Id, objectiveCompleted: chk.Band == CheckOutcomeBand.CleanSuccess, discoveryMade: true, player.Id);
                            string msg = $"{label}: {chk.Summary}" + (xp > 0 ? $" (+{xp} XP)" : "");
                            repo.RecordEvent("action.check", msg, player.Id);
                            effects.Add(msg);
                            return new JObject { ["ok"] = true, ["band"] = chk.Band.ToString(), ["summary"] = msg };
                        }
                    }
                    if (name == "interact_prop")
                    {
                        SimulationResult r = RpgSimulation.PerformPropTask(repo, player.Id, (string)args["prop_id"] ?? "");
                        effects.Add(r.Message);
                        return new JObject { ["ok"] = r.Ok, ["summary"] = r.Message };
                    }
                    if (name == "pickup_item")
                    {
                        SimulationResult r = RpgSimulation.PickupItem(repo, player.Id, (string)args["item_id"] ?? "");
                        effects.Add(r.Message);
                        return new JObject { ["ok"] = r.Ok, ["summary"] = r.Message };
                    }
                    if (name == "attack_target")
                    {
                        SimulationResult r = RpgSimulation.ResolveAttack(repo, player.Id, (string)args["target_id"] ?? "");
                        effects.Add(r.Message);
                        return new JObject { ["ok"] = r.Ok, ["summary"] = r.Message };
                    }
                    if (name == "rest_camp")
                    {
                        SimulationResult r = RpgSimulation.Rest(repo, player.Id, (bool?)args["full_rest"] ?? false);
                        effects.Add(r.Message);
                        return new JObject { ["ok"] = r.Ok, ["summary"] = r.Message };
                    }
                    return new JObject { ["ok"] = false };
                };

                await _client.ResetSessionAsync(tools, handler, token).ConfigureAwait(false);
                var messages = new JArray
                {
                    new JObject
                    {
                        ["role"] = "system",
                        ["content"] = $"You are {repo.Campaign.CompanionName}, the grounded RPG Narrator. Translate the player's declared action into supported engine tools first, then narrate ONLY the committed outcome in 2-4 vivid sentences. Never invent outcomes that contradict tool results. Context: {revealable.ToString(Formatting.None)}. Props: [{propIds}]. Characters: [{charIds}]. Items: [{itemIds}]. Skills: [{skillNames}]."
                    },
                    new JObject
                    {
                        ["role"] = "user",
                        ["content"] = intent
                    }
                };

                OrchestratorJob job = await _client.TextAsync(messages, 256, 0.65f, LlmDeadlineMs, onDelta, token,
                    conversationId: ConversationKey("narrator", null)).ConfigureAwait(false);
                string narration = WorldRepository.SanitizeAssistantProse(job.Text);
                if (string.IsNullOrEmpty(narration))
                    narration = effects.Count > 0 ? string.Join(" ", effects) : ResolveDeterministicFreeform(repo, intent, effects);
                repo.SaveToDisk();
                return (narration, effects);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                string fb = ResolveDeterministicFreeform(repo, intent, effects);
                onDelta?.Invoke(fb);
                repo.SaveToDisk();
                return (fb, effects);
            }
        }

        /// <summary>
        /// Director journal consumer: reviews unread committed gameplay events and evolves
        /// world situations, consequences, or emergent opportunities based on player behavior.
        /// </summary>
        public async Task<string> RunDirectorBeatIfDueAsync(WorldRepository repo, CancellationToken token = default)
        {
            List<DurableEvent> unread;
            lock (repo.SyncRoot)
            {
                if (repo.Events.Count - repo.Campaign.DirectorEventCursor < 3)
                    return null;
                int skip = Math.Max(repo.Campaign.DirectorEventCursor, repo.Events.Count - 8);
                unread = repo.Events.Skip(skip).ToList();
                repo.Campaign.DirectorEventCursor = repo.Events.Count;
            }

            string digest = string.Join(" | ", unread.Select(e => Truncate(e.Summary, 110)));
            RegionRecord reg = repo.CurrentRegion;
            if (reg == null) return null;

            if (_client == null)
            {
                return ApplyDeterministicDirectorBeat(repo, reg, unread);
            }

            string directorSummary = null;
            try
            {
                var tools = new JArray
                {
                    ToolDefBuilder.Function("evolve_situation", "Update an existing situation or introduce a grounded consequence of recent player actions (never erase player successes).",
                        ("title", ToolDefBuilder.Str("Situation title", 3, 56), true),
                        ("description", ToolDefBuilder.Str("How the world reacts to what the player did", 8, 200), true),
                        ("status", ToolDefBuilder.Str("New lifecycle state", 4, 16, "Active", "Changed", "Resolved"), true)),
                    ToolDefBuilder.Function("spawn_opportunity_prop", "Place a new interactive discovery or complication box in the current area.",
                        ("label", ToolDefBuilder.Str("Visible box label", 3, 40), true),
                        ("description", ToolDefBuilder.Str("Description of what appeared", 6, 140), true),
                        ("interaction_hint", ToolDefBuilder.Str("How the player can interact with it", 4, 80), true))
                };

                Func<string, JObject, JObject> handler = (name, args) =>
                {
                    lock (repo.SyncRoot)
                    {
                        if (name == "evolve_situation")
                        {
                            string title = (string)args["title"] ?? "Shifting Tides";
                            string desc = (string)args["description"] ?? "";
                            Enum.TryParse((string)args["status"], true, out SituationStatus st);
                            SituationRecord existing = repo.DiscoveredSituations().FirstOrDefault(s =>
                                s.Title.IndexOf(title, StringComparison.OrdinalIgnoreCase) >= 0)
                                ?? repo.Situations.Values.FirstOrDefault(s => s.RegionId == reg.Id && s.Status != SituationStatus.Resolved);
                            if (existing != null)
                            {
                                existing.Description = desc;
                                existing.Status = st;
                            }
                            else
                            {
                                string id = WorldRepository.SlugId("sit", title, repo.Situations.Count + 1);
                                repo.Situations[id] = new SituationRecord
                                {
                                    Id = id,
                                    Title = title,
                                    Description = desc,
                                    RegionId = reg.Id,
                                    Status = st
                                };
                            }
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true };
                        }
                        if (name == "spawn_opportunity_prop" && reg.Props.Count < 8)
                        {
                            string lbl = (string)args["label"] ?? "Emergent Lead";
                            var prop = new PropRecord
                            {
                                Id = WorldRepository.SlugId("prop.dir", lbl, reg.Props.Count + 1),
                                Label = lbl,
                                Description = (string)args["description"] ?? "",
                                InteractionHint = (string)args["interaction_hint"] ?? "Investigate",
                                Difficulty = 10,
                                LinkedSkillId = repo.Manifest.Skills[0].Id,
                                Scale = new Vec3Data(1.4f, 1.4f, 1.4f),
                                Color = WorldRepository.SeededColor(lbl, reg.Seed + (uint)reg.Props.Count)
                            };
                            reg.Props.Add(prop);
                            RpgSimulation.LayoutRegionDeterministically(reg, null, null);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["id"] = prop.Id };
                        }
                        return new JObject { ["ok"] = false };
                    }
                };

                await _client.ResetSessionAsync(tools, handler, token).ConfigureAwait(false);
                var messages = new JArray
                {
                    new JObject
                    {
                        ["role"] = "system",
                        ["content"] = $"You are the Game Director for a {repo.Campaign.WorldTheme} RPG (campaign premise: {repo.Campaign.Premise}). Based on the player's committed actions, call evolve_situation (and optionally spawn_opportunity_prop) using names and props strictly authentic to this setting so the world meaningfully adapts to their behavior—violent, diplomatic, curious, or cautious. Never negate resolved successes. Conclude with a 1-2 sentence atmospheric narrator observation."
                    },
                    new JObject
                    {
                        ["role"] = "user",
                        ["content"] = $"Committed events in {reg.Name}: {digest}"
                    }
                };

                OrchestratorJob job = await _client.TextAsync(messages, 200, 0.65f, LlmDeadlineMs, null, token).ConfigureAwait(false);
                directorSummary = WorldRepository.SanitizeAssistantProse(job.Text);
                if (!string.IsNullOrEmpty(directorSummary))
                {
                    repo.RecordEvent("director.beat", directorSummary, "director", reg.Id);
                    repo.Campaign.DirectorEventCursor = repo.Events.Count;
                    repo.SaveToDisk();
                }
                return directorSummary;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                return ApplyDeterministicDirectorBeat(repo, reg, unread);
            }
        }

        private static string ApplyDeterministicDirectorBeat(WorldRepository repo, RegionRecord reg, List<DurableEvent> unread)
        {
            lock (repo.SyncRoot)
            {
                int combatCount = unread.Count(e => e.Kind.StartsWith("combat", StringComparison.OrdinalIgnoreCase));
                int socialCount = unread.Count(e => e.Kind.StartsWith("social", StringComparison.OrdinalIgnoreCase) || e.Kind.StartsWith("dialogue", StringComparison.OrdinalIgnoreCase));
                string note = combatCount > socialCount
                    ? $"Word of forceful clashes in {reg.Name} spreads; locals grow wary and fortify nearby routes."
                    : $"Your dealings in {reg.Name} stir fresh rumors and open new cooperative possibilities.";
                repo.RecordEvent("director.beat", note, "director", reg.Id);
                repo.Campaign.DirectorEventCursor = repo.Events.Count;
                repo.SaveToDisk();
                return note;
            }
        }

        private static string BuildFallbackNpcReply(WorldRepository repo, CharacterRecord npc, CharacterRecord player, string input, List<string> effects)
        {
            string lower = input.ToLowerInvariant();
            if (lower.Contains("help") || lower.Contains("agree") || lower.Contains("deal") || lower.Contains("please") || lower.Contains("persuade"))
            {
                SimulationResult res = RpgSimulation.ResolveSocialCheck(repo, player.Id, npc.Id, "proposal", 10);
                effects.Add(res.Message);
                return $"{npc.Name} ({npc.Mood}): \"Let's see if your words hold weight around {repo.CurrentRegion?.Name}.\" ({res.Check?.Band})";
            }
            if (lower.Contains("teach") || lower.Contains("train") || lower.Contains("learn"))
            {
                SimulationResult res = RpgSimulation.TrainWithMentor(repo, player.Id, npc.Id, repo.Manifest.Skills[0].Id);
                if (res.Ok) effects.Add(res.Message);
                return $"{npc.Name}: \"Watch closely—survival in this {repo.Campaign.WorldTheme} demands discipline.\"";
            }
            string goal = npc.Goals.FirstOrDefault() ?? "keep things running";
            return $"{npc.Name} ({npc.Role}, {npc.Mood}): \"Greetings, {player?.Name}. Right now my priority is simple: {goal}.\"";
        }

        private static string ResolveDeterministicFreeform(WorldRepository repo, string intent, List<string> effects)
        {
            CharacterRecord player = repo.Player;
            RegionRecord reg = repo.CurrentRegion;
            string lower = intent.ToLowerInvariant();

            if (lower.Contains("rest") || lower.Contains("sleep") || lower.Contains("camp"))
            {
                SimulationResult r = RpgSimulation.Rest(repo, player.Id, lower.Contains("full") || lower.Contains("sleep"));
                effects.Add(r.Message);
                return r.Message;
            }

            if (reg != null)
            {
                foreach (ItemRecord it in repo.Items.Values.Where(i => i.RegionId == reg.Id).ToList())
                {
                    if (lower.Contains("take") || lower.Contains("pick") || lower.Contains(it.Name.ToLowerInvariant()))
                    {
                        SimulationResult r = RpgSimulation.PickupItem(repo, player.Id, it.Id);
                        effects.Add(r.Message);
                        return r.Message;
                    }
                }
                foreach (PropRecord prop in reg.Props)
                {
                    if (lower.Contains(prop.Label.ToLowerInvariant()) || lower.Contains("inspect") || lower.Contains("use") || lower.Contains("repair"))
                    {
                        SimulationResult r = RpgSimulation.PerformPropTask(repo, player.Id, prop.Id);
                        effects.Add(r.Message);
                        return r.Message;
                    }
                }
            }

            lock (repo.SyncRoot)
            {
                SkillDefinition sk = repo.Manifest.Skills.Last();
                EpisodeRecord ep = repo.EnsureActiveEpisode("sit.survey." + reg?.Id, intent, reg?.Id + "::" + lower);
                ep.Contributors.Add(player.Id);
                ActionCheckResult chk = ProgressionKernel.RollCheck(player, repo.Manifest, repo.Rng, sk.GoverningAttributeId, sk.Id, 10, 0, ep.Id);
                repo.AdvanceTime(5);
                int xp = chk.Band != CheckOutcomeBand.Miss
                    ? repo.CloseEpisodeAndAward(ep.Id, objectiveCompleted: false, discoveryMade: true, player.Id)
                    : 0;
                string msg = $"You attempt '{intent}' ({chk.Summary})" + (xp > 0 ? $" [+{xp} XP]" : "");
                repo.RecordEvent("action.freeform", msg, player.Id);
                effects.Add(msg);
                return msg;
            }
        }

        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max) + "…";
    }
}
