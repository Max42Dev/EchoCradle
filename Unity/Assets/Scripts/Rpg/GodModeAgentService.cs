using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Unrestricted Agentic God / Cheat Mode: gives an agentic LLM (plus deterministic
    /// fallback parser) full tool access to inspect, fix, spawn, move, resize, recolor,
    /// unlock, heal, grant progression, or construct regions/items/NPCs/props on demand.
    /// </summary>
    public sealed class GodModeAgentService
    {
        private readonly OrchestratorClient _client;
        private readonly WorldGenerationCoordinator _worldArchitect;
        private readonly PromptLibrary _prompts = PromptLibrary.Game;

        public GodModeAgentService(OrchestratorClient client, WorldGenerationCoordinator worldArchitect)
        {
            _client = client;
            _worldArchitect = worldArchitect;
        }

        public JObject ExecuteGodTool(WorldRepository repo, string toolName, JObject args, List<string> auditLog)
        {
            lock (repo.SyncRoot)
            {
                RegionRecord reg = repo.CurrentRegion;
                CharacterRecord player = repo.Player;

                switch (toolName)
                {
                    case "god_inspect_world":
                    {
                        var entities = new JArray(repo.Characters.Values
                            .Where(c => reg == null || c.RegionId == reg.Id || c.Id == "player.main")
                            .Take(10)
                            .Select(c => new JObject
                            {
                                ["id"] = c.Id, ["name"] = c.Name, ["kind"] = c.Kind.ToString(),
                                ["hostile"] = c.IsHostile, ["humanoid"] = c.Body == BodyShape.Humanoid, ["defeated"] = c.IsDefeated,
                                ["pos"] = $"{c.Position.X:F1},{c.Position.Y:F1},{c.Position.Z:F1}"
                            }));
                        var props = new JArray((reg?.Props ?? new List<PropRecord>()).Take(10).Select(p => new JObject
                        {
                            ["id"] = p.Id, ["label"] = p.Label, ["solid"] = p.IsSolid,
                            ["pos"] = $"{p.Position.X:F1},{p.Position.Y:F1},{p.Position.Z:F1}"
                        }));
                        var items = new JArray(repo.Items.Values
                            .Where(i => reg == null || i.RegionId == reg.Id || i.OwnerEntityId == "player.main")
                            .Take(12)
                            .Select(i => new JObject
                            {
                                ["id"] = i.Id, ["name"] = i.Name, ["owner"] = i.OwnerEntityId, ["region"] = i.RegionId
                            }));
                        var exits = new JArray((reg?.Exits ?? new List<RegionExit>()).Take(6).Select(e => new JObject
                        {
                            ["id"] = e.ExitId, ["label"] = e.Label, ["locked"] = e.IsLocked,
                            // A region authored ahead of time stays unknown (its id is a name slug).
                            ["target"] = repo.IsRegionDiscovered(e.TargetRegionId) ? e.TargetRegionId : ""
                        }));
                        var sits = new JArray(repo.DiscoveredSituations()
                            .Where(s => reg == null || s.RegionId == reg.Id || s.Status != SituationStatus.Resolved)
                            .Take(8)
                            .Select(s => new JObject
                            {
                                ["id"] = s.Id, ["title"] = s.Title, ["status"] = s.Status.ToString()
                            }));
                        return new JObject
                        {
                            ["ok"] = true,
                            ["theme"] = repo.Campaign.WorldTheme,
                            ["region"] = reg?.Id ?? "",
                            ["regionName"] = reg?.Name ?? "",
                            ["entities"] = entities,
                            ["props"] = props,
                            ["items"] = items,
                            ["exits"] = exits,
                            ["situations"] = sits,
                            ["regionsAvailable"] = new JArray(repo.DiscoveredRegions().Select(r => r.Id).Take(12))
                        };
                    }

                    case "god_move_or_resize":
                    {
                        string target = (string)args["target_id"] ?? "";
                        float x = (float?)args["x"] ?? 0f;
                        float y = Math.Max(0f, (float?)args["y"] ?? 0f);
                        float z = (float?)args["z"] ?? 0f;
                        float scale = Math.Max(0.2f, Math.Min(10f, (float?)args["scale"] ?? 1f));

                        CharacterRecord ch = FindCharacterFuzzy(repo, target);
                        if (ch != null)
                        {
                            ch.Position = new Vec3Data(x, y, z);
                            if (Math.Abs(scale - 1f) > 0.01f)
                                ch.Scale = new Vec3Data(ch.Scale.X * scale, ch.Scale.Y * scale, ch.Scale.Z * scale);
                            string msg = $"[GOD] Moved {ch.Name} ({ch.Id}) to ({x:F1}, {y:F1}, {z:F1}).";
                            auditLog.Add(msg);
                            repo.RecordEvent("god.move", msg, "god", ch.Id);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }

                        PropRecord prop = FindPropFuzzy(reg, target);
                        if (prop != null)
                        {
                            prop.Position = new Vec3Data(x, y, z);
                            if (Math.Abs(scale - 1f) > 0.01f)
                                prop.Scale = new Vec3Data(prop.Scale.X * scale, prop.Scale.Y * scale, prop.Scale.Z * scale);
                            string msg = $"[GOD] Moved/resized prop '{prop.Label}' ({prop.Id}) to ({x:F1}, {y:F1}, {z:F1}).";
                            auditLog.Add(msg);
                            repo.RecordEvent("god.move", msg, "god", prop.Id);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }

                        ItemRecord item = FindItemFuzzy(repo, target);
                        if (item != null)
                        {
                            item.Position = new Vec3Data(x, y, z);
                            string msg = $"[GOD] Moved item '{item.Name}' to ({x:F1}, {y:F1}, {z:F1}).";
                            auditLog.Add(msg);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }
                        return new JObject { ["ok"] = false, ["error"] = "target_not_found" };
                    }

                    case "god_recolor_or_relabel":
                    {
                        string target = (string)args["target_id"] ?? "";
                        string label = (string)args["new_label"] ?? "";
                        var col = new ColorRgbData(
                            Clamp01((float?)args["r"] ?? 0.5f),
                            Clamp01((float?)args["g"] ?? 0.6f),
                            Clamp01((float?)args["b"] ?? 0.8f));

                        CharacterRecord ch = FindCharacterFuzzy(repo, target);
                        if (ch != null)
                        {
                            if (!string.IsNullOrWhiteSpace(label)) ch.Name = label;
                            ch.Color = col;
                            string msg = $"[GOD] Updated character '{ch.Name}' appearance.";
                            auditLog.Add(msg);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }

                        PropRecord prop = FindPropFuzzy(reg, target);
                        if (prop != null)
                        {
                            if (!string.IsNullOrWhiteSpace(label)) prop.Label = label;
                            prop.Color = col;
                            string msg = $"[GOD] Relabeled/recolored prop '{prop.Label}'.";
                            auditLog.Add(msg);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }

                        ItemRecord item = FindItemFuzzy(repo, target);
                        if (item != null)
                        {
                            if (!string.IsNullOrWhiteSpace(label)) item.Name = label;
                            item.Color = col;
                            string msg = $"[GOD] Updated item '{item.Name}'.";
                            auditLog.Add(msg);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }
                        return new JObject { ["ok"] = false, ["error"] = "target_not_found" };
                    }

                    case "god_spawn_item":
                    {
                        string name = (string)args["name"] ?? "Manifested Relic";
                        string desc = (string)args["description"] ?? "Created by God Mode.";
                        bool toPlayer = (bool?)args["give_to_player"] ?? true;
                        string tag = (string)args["tag"] ?? "key";
                        int power = Math.Max(0, (int?)args["bonus_or_heal"] ?? 2);
                        bool isHeal = string.Equals(tag, "supply", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(tag, "heal", StringComparison.OrdinalIgnoreCase);

                        string id = WorldRepository.SlugId("item.god", name, repo.Items.Count + 1);
                        while (repo.Items.ContainsKey(id)) id += "-x";

                        var item = new ItemRecord
                        {
                            Id = id,
                            Name = name,
                            Description = desc,
                            Tags = isHeal
                                ? new List<string> { "supply", tag }
                                : new List<string> { tag, "key", "tool", "weapon" },
                            Consumable = isHeal,
                            RestoreAmount = isHeal ? Math.Max(4, power) : 0,
                            RestoreResourceId = isHeal ? ProgressionKernel.GetIntegrityResourceId(repo.Manifest) : "",
                            CheckModifier = isHeal ? 0 : Math.Min(2, Math.Max(1, power)),
                            OwnerEntityId = toPlayer && player != null ? player.Id : "",
                            RegionId = toPlayer ? "" : (reg?.Id ?? ""),
                            Position = player != null
                                ? new Vec3Data(player.Position.X + 1.5f, 0f, player.Position.Z + 1.5f)
                                : new Vec3Data(0f, 0f, 0f),
                            Color = new ColorRgbData(0.95f, 0.82f, 0.22f)
                        };
                        repo.Items[item.Id] = item;
                        if (toPlayer && player != null)
                            player.InventoryItemIds.Add(item.Id);

                        string msg = toPlayer
                            ? $"[GOD] Granted item '{item.Name}' ({item.Id}) directly to {player?.Name}."
                            : $"[GOD] Spawned item '{item.Name}' ({item.Id}) in {reg?.Name}.";
                        auditLog.Add(msg);
                        repo.RecordEvent("god.spawn_item", msg, "god", item.Id);
                        repo.BumpSceneVersion();
                        return new JObject { ["ok"] = true, ["item_id"] = item.Id, ["message"] = msg };
                    }

                    case "god_spawn_character":
                    {
                        string name = (string)args["name"] ?? "Summoned Envoy";
                        string role = (string)args["role"] ?? "Specialist";
                        string goal = (string)args["goal"] ?? "Assist the traveler";
                        bool hostile = (bool?)args["hostile"] ?? false;
                        string id = WorldRepository.SlugId(hostile ? "mob.god" : "npc.god", name, repo.Characters.Count + 1);
                        while (repo.Characters.ContainsKey(id)) id += "-x";

                        var ch = new CharacterRecord
                        {
                            Id = id,
                            Kind = hostile ? EntityKind.Monster : EntityKind.Npc,
                            Body = WorldGenerationCoordinator.ParseBody(args["humanoid"]),
                            Name = name,
                            Role = role,
                            Description = $"{name} ({role})",
                            Personality = new List<string> { "vivid", "decisive" },
                            Goals = new List<string> { goal },
                            Mood = hostile ? "hostile" : "helpful",
                            IsHostile = hostile,
                            RegionId = reg?.Id ?? "",
                            Position = player != null
                                ? new Vec3Data(player.Position.X + 2.5f, 0f, player.Position.Z + 2.0f)
                                : new Vec3Data(2f, 0f, 2f),
                            Scale = hostile ? new Vec3Data(1.2f, 1.6f, 1.2f) : new Vec3Data(0.85f, 1.8f, 0.7f),
                            Color = hostile ? new ColorRgbData(0.9f, 0.2f, 0.2f) : WorldRepository.SeededColor(name, repo.Campaign.Seed)
                        };
                        ProgressionKernel.InitializeEntityProgression(ch, repo.Manifest, level: 2,
                            backgroundSkills: repo.Manifest.Skills.Take(2).Select(s => s.Id));
                        repo.Characters[ch.Id] = ch;
                        string msg = $"[GOD] Spawned {(hostile ? "hostile" : "friendly")} '{ch.Name}' ({ch.Id}) in {reg?.Name}.";
                        auditLog.Add(msg);
                        repo.RecordEvent("god.spawn_character", msg, "god", ch.Id);
                        repo.BumpSceneVersion();
                        return new JObject { ["ok"] = true, ["character_id"] = ch.Id, ["message"] = msg };
                    }

                    case "god_spawn_prop":
                    {
                        if (reg == null) return new JObject { ["ok"] = false, ["error"] = "no_region" };
                        string label = (string)args["label"] ?? "Constructed Block";
                        string desc = (string)args["description"] ?? "Created by God Mode.";
                        bool solid = (bool?)args["solid"] ?? true;
                        var prop = new PropRecord
                        {
                            Id = WorldRepository.SlugId("prop.god", label, reg.Props.Count + 1),
                            Label = label,
                            Description = desc,
                            InteractionHint = "Inspect or interact",
                            IsSolid = solid,
                            Difficulty = 7,
                            LinkedSkillId = repo.Manifest.Skills[0].Id,
                            Position = player != null
                                ? new Vec3Data(player.Position.X, 0f, player.Position.Z + 3f)
                                : new Vec3Data(0f, 0f, 3f),
                            Scale = new Vec3Data(1.6f, 1.5f, 1.6f),
                            Color = WorldRepository.SeededColor(label, reg.Seed + 19u)
                        };
                        reg.Props.Add(prop);
                        string msg = $"[GOD] Spawned prop '{prop.Label}' (solid={solid}) in {reg.Name}.";
                        auditLog.Add(msg);
                        repo.RecordEvent("god.spawn_prop", msg, "god", prop.Id);
                        repo.BumpSceneVersion();
                        return new JObject { ["ok"] = true, ["prop_id"] = prop.Id, ["message"] = msg };
                    }

                    case "god_delete_object":
                    {
                        string target = (string)args["target_id"] ?? "";
                        PropRecord prop = FindPropFuzzy(reg, target);
                        if (prop != null && reg != null)
                        {
                            repo.KeepRemoved("prop", prop);
                            reg.Props.Remove(prop);
                            string msg = $"[GOD] Removed prop '{prop.Label}' ({prop.Id}).";
                            auditLog.Add(msg);
                            repo.RecordEvent("god.delete", msg, "god", prop.Id);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }
                        CharacterRecord ch = FindCharacterFuzzy(repo, target);
                        if (ch != null && ch.Kind != EntityKind.Player)
                        {
                            repo.KeepRemoved("character", ch);
                            repo.Characters.Remove(ch.Id);
                            string msg = $"[GOD] Removed character '{ch.Name}' ({ch.Id}).";
                            auditLog.Add(msg);
                            repo.RecordEvent("god.delete", msg, "god", ch.Id);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }
                        ItemRecord item = FindItemFuzzy(repo, target);
                        if (item != null)
                        {
                            foreach (CharacterRecord owner in repo.Characters.Values)
                                owner.InventoryItemIds.RemoveAll(id => string.Equals(id, item.Id, StringComparison.OrdinalIgnoreCase));
                            repo.KeepRemoved("item", item);
                            repo.Items.Remove(item.Id);
                            string msg = $"[GOD] Removed item '{item.Name}' ({item.Id}).";
                            auditLog.Add(msg);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }
                        return new JObject { ["ok"] = false, ["error"] = "target_not_found" };
                    }

                    case "god_edit_character":
                    {
                        string target = (string)args["character_id"] ?? "player.main";
                        CharacterRecord ch = FindCharacterFuzzy(repo, target) ?? player;
                        if (ch == null) return new JObject { ["ok"] = false, ["error"] = "character_not_found" };

                        bool heal = (bool?)args["full_heal"] ?? false;
                        bool hostile = (bool?)args["hostile"] ?? ch.IsHostile;
                        int xp = Math.Max(0, (int?)args["grant_xp"] ?? 0);
                        int lp = Math.Max(0, (int?)args["grant_lp"] ?? 0);

                        if (heal)
                        {
                            foreach (ResourcePoolState pool in ch.Progression.Resources.Values)
                                pool.Current = pool.Maximum;
                            ch.IsDefeated = false;
                        }
                        if (ch.Kind != EntityKind.Player)
                            ch.IsHostile = hostile;
                        if (xp > 0)
                            ProgressionKernel.ApplyXp(ch, xp);
                        if (lp > 0)
                        {
                            ch.Progression.LearningPoints += lp;
                            foreach (SkillState sk in ch.Progression.Skills.Values)
                            {
                                sk.Discovered = true;
                                sk.Available = true;
                                sk.MilestoneSinceRank = true;
                                if (string.IsNullOrEmpty(sk.AccessEvidence)) sk.AccessEvidence = "god_grant";
                            }
                        }
                        string msg = $"[GOD] Updated {ch.Name}: Lv.{ch.Progression.Level}, XP={ch.Progression.Xp}, LP={ch.Progression.LearningPoints}, Hostile={ch.IsHostile}.";
                        auditLog.Add(msg);
                        repo.RecordEvent("god.edit_character", msg, "god", ch.Id);
                        repo.BumpSceneVersion();
                        return new JObject { ["ok"] = true, ["message"] = msg };
                    }

                    case "god_edit_situation":
                    {
                        string query = (string)args["title_or_id"] ?? "Situation";
                        Enum.TryParse((string)args["status"] ?? "Resolved", true, out SituationStatus st);
                        string note = (string)args["note"] ?? "Adjusted via God Mode.";

                        SituationRecord sit = repo.DiscoveredSituations().FirstOrDefault(s =>
                            string.Equals(s.Id, query, StringComparison.OrdinalIgnoreCase) ||
                            s.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (sit == null)
                        {
                            string id = WorldRepository.SlugId("sit.god", query, repo.Situations.Count + 1);
                            sit = new SituationRecord
                            {
                                Id = id,
                                Title = query,
                                Description = note,
                                RegionId = reg?.Id ?? "",
                                Status = st
                            };
                            repo.Situations[id] = sit;
                        }
                        else
                        {
                            sit.Change(note, st, repo.Campaign.WorldMinutes);
                            sit.ResolutionSummary = note;
                        }
                        string msg = $"[GOD] Situation '{sit.Title}' -> {sit.Status}: {note}";
                        auditLog.Add(msg);
                        repo.RecordEvent("god.situation", msg, "god", sit.Id);
                        repo.BumpSceneVersion();
                        return new JObject { ["ok"] = true, ["message"] = msg };
                    }

                    case "god_unlock_or_add_exit":
                    {
                        if (reg == null) return new JObject { ["ok"] = false, ["error"] = "no_region" };
                        string lbl = (string)args["label"] ?? "unlock_all";
                        if (lbl.IndexOf("unlock", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            foreach (RegionExit ex in reg.Exits) ex.IsLocked = false;
                            string msg = $"[GOD] Unlocked all exits in {reg.Name}.";
                            auditLog.Add(msg);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }
                        string dir = (string)args["direction"] ?? "north";
                        string concept = (string)args["target_concept"] ?? lbl;
                        var newExit = new RegionExit
                        {
                            ExitId = WorldRepository.SlugId(reg.Id + ".exit.god", lbl, reg.Exits.Count + 1),
                            Label = lbl,
                            Direction = dir,
                            IsLocked = false,
                            TargetRegionId = "",
                            TargetConcept = concept,
                            Position = new Vec3Data(0f, 0f, reg.Depth * 0.5f - 1.5f)
                        };
                        reg.Exits.Add(newExit);
                        RpgSimulation.LayoutRegionDeterministically(reg, null, null);
                        string addMsg = $"[GOD] Added unlocked frontier route '{lbl}' ({dir}) in {reg.Name}.";
                        auditLog.Add(addMsg);
                        repo.RecordEvent("god.exit", addMsg, "god", newExit.ExitId);
                        repo.BumpSceneVersion();
                        return new JObject { ["ok"] = true, ["exit_id"] = newExit.ExitId, ["message"] = addMsg };
                    }

                    case "god_teleport_region":
                    {
                        string target = (string)args["region_id_or_spawn"] ?? "spawn";
                        if (string.Equals(target, "spawn", StringComparison.OrdinalIgnoreCase) && reg != null && player != null)
                        {
                            player.Position = new Vec3Data(reg.SpawnPoint.X, 0f, reg.SpawnPoint.Z);
                            // Also push overlapping props away from spawn so player cannot stay clipped!
                            foreach (PropRecord prop in reg.Props)
                            {
                                float dx = prop.Position.X - player.Position.X;
                                float dz = prop.Position.Z - player.Position.Z;
                                if (dx * dx + dz * dz < 9f)
                                    prop.Position = new Vec3Data(prop.Position.X + 4f, prop.Position.Y, prop.Position.Z + 4f);
                            }
                            string msg = $"[GOD] Unstuck {player.Name} at {reg.Name} spawn and cleared nearby clipping.";
                            auditLog.Add(msg);
                            repo.BumpSceneVersion();
                            return new JObject { ["ok"] = true, ["message"] = msg };
                        }
                        // Only visited places: regions authored ahead of time stay unknown.
                        RegionRecord dest = repo.DiscoveredRegions().FirstOrDefault(r =>
                            string.Equals(r.Id, target, StringComparison.OrdinalIgnoreCase) ||
                            r.Name.IndexOf(target, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (dest != null)
                        {
                            SimulationResult tr = RpgSimulation.TravelToRegion(repo, dest.Id);
                            auditLog.Add("[GOD] " + tr.Message);
                            return new JObject { ["ok"] = tr.Ok, ["message"] = tr.Message };
                        }
                        return new JObject { ["ok"] = false, ["error"] = "region_not_found" };
                    }

                    case "god_alter_world_theme":
                    {
                        string newTheme = (string)args["new_theme"] ?? "";
                        int mins = Math.Max(0, (int?)args["advance_minutes"] ?? 0);
                        if (!string.IsNullOrWhiteSpace(newTheme))
                        {
                            repo.RecordEvent("god.old_theme", $"Until now the world was: {repo.Campaign.WorldTheme}", "god", revealableToPlayer: false,
                                detail: $"Until now the world was: {repo.Campaign.WorldTheme}. {repo.Campaign.WorldStyleShort}. {repo.Campaign.WorldStyleLong}");
                            repo.Campaign.WorldTheme = newTheme.Trim();
                            repo.Campaign.WorldStyleShort = repo.Campaign.WorldStyleLong = ""; // They described the old theme.
                            if (reg != null)
                            {
                                reg.BiomeStyle = repo.Campaign.WorldTheme;
                                reg.GroundColor = WorldRepository.SeededColor(newTheme + ":ground", repo.Campaign.Seed, 0.22f, 0.36f);
                                reg.SkyColor = WorldRepository.SeededColor(newTheme + ":sky", repo.Campaign.Seed, 0.12f, 0.28f);
                            }
                        }
                        if (mins > 0) repo.AdvanceTime(mins);
                        string msg = $"[GOD] World theme='{repo.Campaign.WorldTheme}', time={WorldRepository.FormatWorldTime(repo.Campaign.WorldMinutes)}.";
                        auditLog.Add(msg);
                        repo.RecordEvent("god.theme", msg, "god");
                        repo.BumpSceneVersion();
                        return new JObject { ["ok"] = true, ["message"] = msg };
                    }

                    default:
                        return new JObject { ["ok"] = false, ["error"] = "unknown_god_tool" };
                }
            }
        }

        public async Task<(string response, List<string> appliedMutations)> ExecuteGodCommandAsync(
            WorldRepository repo,
            string playerRequest,
            Action<string> onDelta = null,
            CancellationToken token = default)
        {
            var auditLog = new List<string>();
            string request = (playerRequest ?? "").Trim();
            if (string.IsNullOrEmpty(request))
                return ("Enter any world edit, fix, spawn, or progression request.", auditLog);

            // Handle instant generation of a brand-new frontier region if explicitly requested
            if (_worldArchitect != null &&
                (request.IndexOf("generate new area", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 request.IndexOf("create new region", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 request.IndexOf("new area:", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                var tempExit = new RegionExit
                {
                    ExitId = "god.portal." + (repo.Regions.Count + 1),
                    Label = "Architect Portal",
                    Direction = "north",
                    TargetConcept = request
                };
                repo.CurrentRegion?.Exits.Add(tempExit);
                RegionRecord created = await _worldArchitect.GenerateFrontierRegionAsync(repo, tempExit, null, token).ConfigureAwait(false);
                RpgSimulation.TravelToRegion(repo, created.Id);
                repo.SaveToDisk();
                string msg = $"[GOD] Generated and teleported to new area '{created.Name}'.";
                auditLog.Add(msg);
                onDelta?.Invoke(msg);
                return (msg, auditLog);
            }

            ConversationTurn asked = repo.Say(true, request);
            if (_client == null)
            {
                string fb = ExecuteDeterministicGodFallback(repo, request, auditLog);
                onDelta?.Invoke(fb);
                repo.AppendExchange(ConversationRecord.GodId, asked, fb);
                repo.SaveToDisk();
                return (fb, auditLog);
            }

            try
            {
                JObject snapshot = ExecuteGodTool(repo, "god_inspect_world", new JObject { ["filter"] = "all" }, new List<string>());
                Func<string, JObject, JObject> handler = (name, args) => ExecuteGodTool(repo, name, args, auditLog);

                JArray messages = _prompts.Load("god/command").Render(new PromptValues()
                    .Set("god.world", snapshot.ToString(Formatting.None)).Set("input", request));
                await _client.ResetSessionAsync(_prompts.Json<JArray>("god/command.tools"), handler, token).ConfigureAwait(false);

                OrchestratorJob job = await _client.TextAsync(messages, 300, 0.3f, GameplayAgentService.LlmDeadlineMs, onDelta, token).ConfigureAwait(false);
                if (auditLog.Count == 0 && IsActionOrientedRequest(request))
                {
                    ExecuteDeterministicGodFallback(repo, request, auditLog);
                }
                string reply = WorldRepository.SanitizeAssistantProse(job.Text);
                if (string.IsNullOrEmpty(reply))
                    reply = auditLog.Count > 0 ? string.Join(" ", auditLog) : "World inspected; ready for edits.";
                repo.AppendExchange(ConversationRecord.GodId, asked, reply);
                repo.SaveToDisk();
                return (reply, auditLog);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                UnityEngine.Debug.LogWarning("Scripted God Mode answer instead of the model's: " + error.Message);
                string fb = ExecuteDeterministicGodFallback(repo, request, auditLog);
                onDelta?.Invoke(fb);
                repo.AppendExchange(ConversationRecord.GodId, asked, fb);
                repo.SaveToDisk();
                return (fb, auditLog);
            }
        }

        private string ExecuteDeterministicGodFallback(WorldRepository repo, string request, List<string> auditLog)
        {
            string lower = request.ToLowerInvariant();
            if (lower.Contains("stuck") || lower.Contains("clip") || lower.Contains("unstuck") || lower.Contains("spawn point"))
            {
                ExecuteGodTool(repo, "god_teleport_region", new JObject { ["region_id_or_spawn"] = "spawn" }, auditLog);
            }
            if (lower.Contains("heal") || lower.Contains("revive") || lower.Contains("health") || lower.Contains("god"))
            {
                ExecuteGodTool(repo, "god_edit_character", new JObject
                {
                    ["character_id"] = "player.main", ["full_heal"] = true, ["hostile"] = false,
                    ["grant_xp"] = lower.Contains("xp") || lower.Contains("level") ? 300 : 0,
                    ["grant_lp"] = lower.Contains("lp") || lower.Contains("skill") || lower.Contains("level") ? 5 : 0
                }, auditLog);
            }
            else if (lower.Contains("xp") || lower.Contains("level") || lower.Contains("lp") || lower.Contains("skill"))
            {
                ExecuteGodTool(repo, "god_edit_character", new JObject
                {
                    ["character_id"] = "player.main", ["full_heal"] = true, ["hostile"] = false,
                    ["grant_xp"] = 300, ["grant_lp"] = 5
                }, auditLog);
            }
            if (lower.Contains("unlock") || lower.Contains("door") || lower.Contains("exit") || lower.Contains("gate"))
            {
                ExecuteGodTool(repo, "god_unlock_or_add_exit", new JObject
                {
                    ["label"] = "unlock_all", ["direction"] = "north", ["target_concept"] = "unlocked"
                }, auditLog);
            }
            if (lower.Contains("item") || lower.Contains("key") || lower.Contains("give") || lower.Contains("spawn"))
            {
                string itemName = ExtractQuotedOrTail(request, "Skeleton Key");
                ExecuteGodTool(repo, "god_spawn_item", new JObject
                {
                    ["name"] = itemName,
                    ["description"] = "Manifested directly by God Mode to resolve progression.",
                    ["give_to_player"] = true,
                    ["tag"] = "key",
                    ["bonus_or_heal"] = 2
                }, auditLog);
            }
            if (lower.Contains("resolve") || lower.Contains("complete") || lower.Contains("quest") || lower.Contains("situation"))
            {
                string sitTitle = repo.DiscoveredSituations().FirstOrDefault()?.Title ?? "Local Situation";
                ExecuteGodTool(repo, "god_edit_situation", new JObject
                {
                    ["title_or_id"] = sitTitle, ["status"] = "Resolved", ["note"] = "Resolved by God Mode."
                }, auditLog);
            }
            if (auditLog.Count == 0)
            {
                ExecuteGodTool(repo, "god_spawn_prop", new JObject
                {
                    ["label"] = TruncateLabel(request),
                    ["description"] = "Created by God Mode: " + request,
                    ["solid"] = false
                }, auditLog);
            }
            return string.Join(" ", auditLog);
        }

        private static bool IsActionOrientedRequest(string req)
        {
            string l = req.ToLowerInvariant();
            return l.Contains("fix") || l.Contains("spawn") || l.Contains("give") || l.Contains("heal") ||
                   l.Contains("move") || l.Contains("clip") || l.Contains("stuck") || l.Contains("unlock") ||
                   l.Contains("level") || l.Contains("xp") || l.Contains("delete") || l.Contains("remove") ||
                   l.Contains("resolve") || l.Contains("add") || l.Contains("create");
        }

        private static CharacterRecord FindCharacterFuzzy(WorldRepository repo, string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            if (repo.Characters.TryGetValue(query, out CharacterRecord exact) && repo.IsRegionDiscovered(exact.RegionId)) return exact;
            if (string.Equals(query, "player", StringComparison.OrdinalIgnoreCase)) return repo.Player;
            return repo.Characters.Values.FirstOrDefault(c => repo.IsRegionDiscovered(c.RegionId) && (
                c.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                c.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
        }

        private static PropRecord FindPropFuzzy(RegionRecord reg, string query)
        {
            if (reg == null || string.IsNullOrWhiteSpace(query)) return null;
            return reg.Props.FirstOrDefault(p =>
                string.Equals(p.Id, query, StringComparison.OrdinalIgnoreCase) ||
                p.Label.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                p.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static ItemRecord FindItemFuzzy(WorldRepository repo, string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            bool Known(ItemRecord i) => repo.IsRegionDiscovered(
                string.IsNullOrEmpty(i.OwnerEntityId) ? i.RegionId
                    : repo.Characters.TryGetValue(i.OwnerEntityId, out CharacterRecord owner) ? owner.RegionId : "");
            if (repo.Items.TryGetValue(query, out ItemRecord exact) && Known(exact)) return exact;
            return repo.Items.Values.FirstOrDefault(i => Known(i) && (
                i.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                i.Id.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));
        }

        private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

        private static string ExtractQuotedOrTail(string text, string fallback)
        {
            int q1 = text.IndexOf('"');
            int q2 = q1 >= 0 ? text.IndexOf('"', q1 + 1) : -1;
            if (q1 >= 0 && q2 > q1 + 1)
                return text.Substring(q1 + 1, q2 - q1 - 1).Trim();
            string cleaned = text.Replace("spawn", "", StringComparison.OrdinalIgnoreCase)
                                 .Replace("give me", "", StringComparison.OrdinalIgnoreCase)
                                 .Replace("give", "", StringComparison.OrdinalIgnoreCase)
                                 .Replace("item", "", StringComparison.OrdinalIgnoreCase)
                                 .Trim(' ', '.', '!', ':');
            return string.IsNullOrWhiteSpace(cleaned) ? fallback : TruncateLabel(cleaned);
        }

        private static string TruncateLabel(string s) =>
            s.Length <= 36 ? s : s.Substring(0, 36).Trim();
    }
}
