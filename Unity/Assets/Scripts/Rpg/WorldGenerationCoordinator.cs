using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Setting-agnostic World, Plot & Rules Architect.
    /// When the local AI orchestrator is connected, campaign premise, custom RPG vocabulary
    /// (attributes, skills, survival pool), regions, inhabitants, creatures, landmarks/props,
    /// items, situations, and frontier leads are authored directly via strict grammar-constrained
    /// JSON schemas with zero genre-polluting template injection.
    /// Offline deterministic mode remains available purely for headless unit tests (`client == null`).
    /// </summary>
    public sealed class WorldGenerationCoordinator
    {
        private readonly OrchestratorClient _client;
        private readonly PromptLibrary _prompts = PromptLibrary.Game;

        /// <summary>
        /// World texts may use their whole allowance (2048 tokens of thinking plus up to 1536 of
        /// JSON), which takes about 210 s at the 17 tokens/s Qwen4 reaches on an L4.
        /// </summary>
        private const int AuthoringDeadlineMs = 5 * 60 * 1000;

        public WorldGenerationCoordinator(OrchestratorClient client)
        {
            _client = client;
        }

        public async Task<WorldRepository> BuildCampaignWorldAsync(
            string playerName,
            string worldTheme,
            string companionName,
            string playerConcept,
            string tone,
            uint seed,
            string saveFolder,
            Action<string> onProgress = null,
            CancellationToken token = default)
        {
            string cleanPlayer = string.IsNullOrWhiteSpace(playerName) ? "Traveler" : playerName.Trim();
            string cleanCompanion = string.IsNullOrWhiteSpace(companionName) ? "Echo" : companionName.Trim();
            string cleanTheme = string.IsNullOrWhiteSpace(worldTheme) ? "Uncharted Frontier" : worldTheme.Trim();
            string cleanConcept = string.IsNullOrWhiteSpace(playerConcept) ? "Resourceful newcomer" : playerConcept.Trim();
            string cleanTone = string.IsNullOrWhiteSpace(tone) ? "grounded adventure" : tone.Trim();

            onProgress?.Invoke("Authoring campaign plot, custom attributes, skills, and survival pool…");
            CampaignFoundation foundation = await AuthorCampaignFoundationAsync(cleanTheme, cleanPlayer, cleanConcept, cleanTone, seed, token);
            RulesManifest manifest = foundation.Manifest;

            var campaign = new CampaignData
            {
                SaveId = Guid.NewGuid().ToString("N"),
                Seed = seed,
                PlayerName = cleanPlayer,
                CompanionName = cleanCompanion,
                WorldTheme = cleanTheme,
                PlayerConcept = cleanConcept,
                Tone = cleanTone,
                Premise = foundation.Premise,
                PlayerStory = foundation.PlayerStory,
                WorldStyleShort = foundation.StyleShort,
                WorldStyleLong = foundation.StyleLong
            };

            var repo = new WorldRepository();
            repo.InitializeNew(campaign, manifest, saveFolder);
            repo.Story.Hidden = foundation.HiddenStory;

            var player = new CharacterRecord
            {
                Id = "player.main",
                Kind = EntityKind.Player,
                Name = campaign.PlayerName,
                Role = campaign.PlayerConcept,
                Description = $"{campaign.PlayerName}, {campaign.PlayerConcept} ({campaign.Premise})",
                Color = new ColorRgbData(0.22f, 0.72f, 0.92f),
                Scale = new Vec3Data(0.85f, 1.8f, 0.7f)
            };
            List<string> bgSkills = manifest.Skills.Take(2).Select(s => s.Id).ToList();
            ProgressionKernel.InitializeEntityProgression(player, manifest, level: 1, backgroundSkills: bgSkills);
            repo.Characters[player.Id] = player;

            onProgress?.Invoke("Authoring starting locale, inhabitants, landmarks, items, and plot situation…");
            RegionRecord startRegion = await AuthorRegionBundleAsync(
                repo,
                regionConcept: foundation.OpeningBrief,
                arrivalDirection: "south",
                returnRegionId: "",
                returnLabel: "",
                isStartingArea: true,
                token: token);

            repo.Campaign.CurrentRegionId = startRegion.Id;
            player.RegionId = startRegion.Id;
            player.Position = new Vec3Data(startRegion.SpawnPoint.X, 0f, startRegion.SpawnPoint.Z);

            repo.RecordEvent(
                "campaign.start",
                $"{player.Name} ({player.Role}) arrived in {startRegion.Name}.",
                player.Id,
                startRegion.Id);
            repo.SaveToDisk(restorePoint: true);
            return repo;
        }

        /// <summary>
        /// Authors the region behind <paramref name="fromExit"/> and links the exit to it.
        /// It stays <see cref="RegionRecord.Unvisited"/> (hidden) until the player arrives, and does not
        /// change the current scene, so it can also be written ahead of time while the player is still in
        /// <paramref name="sourceRegion"/>. Its content reflects events up to now, not travel time.
        /// </summary>
        public async Task<RegionRecord> GenerateFrontierRegionAsync(
            WorldRepository repo,
            RegionExit fromExit,
            Action<string> onProgress = null,
            CancellationToken token = default,
            OrchestratorPriority priority = OrchestratorPriority.Blocking,
            RegionRecord sourceRegion = null)
        {
            onProgress?.Invoke($"Authoring uncharted region beyond '{fromExit.Label}'…");
            RegionRecord current = sourceRegion ?? repo.CurrentRegion;

            string opposite = OppositeDirection(fromExit.Direction);
            string concept = string.IsNullOrWhiteSpace(fromExit.TargetConcept) ? fromExit.Label : fromExit.TargetConcept;

            // The region seed depends only on where the exit is (campaign seed, source region, exit),
            // never on when it is authored: ahead of time and on travel give the same seed, and the
            // shared gameplay RNG stream (skill checks, combat) is not consumed at a timing-dependent moment.
            uint regionSeed = SceneAppearance.DeriveSeed(repo.Campaign.Seed,
                "frontier-region|" + (current?.Id ?? "") + "|" + (fromExit.ExitId ?? ""));
            RegionRecord generated = await AuthorRegionBundleAsync(
                repo,
                regionConcept: concept,
                fromExit: fromExit,
                arrivalDirection: opposite,
                returnRegionId: current?.Id ?? "",
                returnLabel: current != null ? "Return to " + current.Name : "Back",
                isStartingArea: false,
                token: token,
                priority: priority,
                seed: regionSeed);

            lock (repo.SyncRoot)
            {
                fromExit.TargetRegionId = generated.Id;
                repo.SaveToDisk();
            }
            return generated;
        }

        // ---------------- Campaign Foundation & Rules Authoring ----------------

        private async Task<CampaignFoundation> AuthorCampaignFoundationAsync(
            string worldTheme,
            string playerName,
            string playerConcept,
            string tone,
            uint seed,
            CancellationToken token)
        {
            if (_client == null)
            {
                RulesManifest offlineManifest = BuildFallbackManifest(worldTheme, seed);
                string offlinePremise = $"Tensions rise across the {worldTheme} realm as rival powers contest ancient secrets and scarce lifelines.";
                string offlineOpening = $"A crossroads settlement in {worldTheme} where a {playerConcept} first steps into local intrigue";
                return new CampaignFoundation
                {
                    Manifest = offlineManifest, Premise = offlinePremise, OpeningBrief = offlineOpening
                };
            }

            JObject schema = _prompts.Json<JObject>("world/foundation.schema");
            Exception lastError = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    JArray messages = _prompts.Load("world/foundation").Render(new PromptValues()
                        .Set("world.style", worldTheme).Set("player.name", playerName)
                        .Set("player.concept", playerConcept).Set("world.tone", tone)
                        .Set("retry", RetryText("world/foundation_retry", attempt)));

                    JObject data = await _client.StructuredJsonAsync(
                        messages, schema, maxTokens: 1536, temperature: attempt == 1 ? 0.65f : 0.45f, deadlineMs: AuthoringDeadlineMs, cancellationToken: token,
                        priority: OrchestratorPriority.Blocking)
                        .ConfigureAwait(false);
                    return ParseCampaignFoundationJson(data, worldTheme, seed);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Debug.LogWarning($"[WorldGenerationCoordinator] Foundation authoring attempt {attempt} failed: {ex.Message}");
                }
            }

            throw new InvalidOperationException(
                $"The local AI model could not finish authoring the campaign rules and premise ({lastError?.Message ?? "unknown error"}). Please try again.",
                lastError);
        }

        /// <summary>The extra line of a second attempt; empty for the first.</summary>
        private string RetryText(string promptId, int attempt) =>
            attempt == 1 ? "" : _prompts.Load(promptId).RenderText("text", new PromptValues());

        public static CampaignFoundation ParseCampaignFoundationJson(
            JObject data,
            string worldTheme,
            uint seed)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            string premise = CleanLine((string)data["premise"], $"A volatile chapter unfolds across {worldTheme}.");
            string openingBrief = CleanLine((string)data["opening_area_brief"], $"Entry point into {worldTheme}");
            string integrityName = CleanLine((string)data["integrity_resource_name"], "Resolve");

            var manifest = new RulesManifest { ManifestId = "manifest.campaign" };

            if (data["attributes"] is JArray attrArr)
            {
                foreach (JObject a in attrArr.OfType<JObject>())
                {
                    string name = CleanLine((string)a["name"], "");
                    if (string.IsNullOrEmpty(name)) continue;
                    string id = WorldRepository.UniqueSlugId(
                        "attr", name, manifest.Attributes.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase), manifest.Attributes.Count + 1);
                    manifest.Attributes.Add(new AttributeDefinition
                    {
                        Id = id,
                        Name = name,
                        Description = CleanLine((string)a["description"], name)
                    });
                }
            }

            RulesManifest safetyFallback = BuildFallbackManifest(worldTheme, seed);
            while (manifest.Attributes.Count < 3)
            {
                AttributeDefinition fb = safetyFallback.Attributes[manifest.Attributes.Count];
                if (manifest.Attributes.All(a => !string.Equals(a.Id, fb.Id, StringComparison.OrdinalIgnoreCase)))
                    manifest.Attributes.Add(fb);
                else break;
            }

            manifest.Resources.Add(new ResourceDefinition
            {
                Id = WorldRepository.SlugId("res", integrityName, 1),
                Name = integrityName,
                Description = "Primary survival and endurance pool.",
                GoverningAttributeId = manifest.Attributes[0].Id,
                IsIntegrity = true,
                Recovery = RecoveryProfile.Rest
            });

            if (data["skills"] is JArray skillArr)
            {
                foreach (JObject s in skillArr.OfType<JObject>())
                {
                    string name = CleanLine((string)s["name"], "");
                    if (string.IsNullOrEmpty(name)) continue;
                    string cat = CleanLine((string)s["category"], "explore").ToLowerInvariant();
                    int attrIdx = Math.Max(0, Math.Min(manifest.Attributes.Count - 1, (int?)s["attribute_index"] ?? 0));
                    string id = WorldRepository.UniqueSlugId(
                        "skill", name, manifest.Skills.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase), manifest.Skills.Count + 1);

                    manifest.Skills.Add(new SkillDefinition
                    {
                        Id = id,
                        Name = name,
                        Description = CleanLine((string)s["description"], name),
                        GoverningAttributeId = manifest.Attributes[attrIdx].Id,
                        ActionTags = ExpandCategoryActionTags(cat),
                        AllowUntrained = true
                    });
                }
            }

            if (manifest.Skills.Count == 0)
            {
                foreach (SkillDefinition fbSkill in safetyFallback.Skills)
                {
                    fbSkill.GoverningAttributeId = manifest.Attributes[manifest.Skills.Count % manifest.Attributes.Count].Id;
                    manifest.Skills.Add(fbSkill);
                }
            }

            ProgressionKernel.ValidateManifest(manifest);
            return new CampaignFoundation
            {
                Manifest = manifest,
                Premise = premise,
                PlayerStory = CleanLine((string)data["player_story"], ""),
                OpeningBrief = openingBrief,
                StyleShort = CleanLine((string)data["style_short"], ""),
                StyleLong = CleanLine((string)data["style_long"], ""),
                HiddenStory = CleanLine((string)data["hidden_story"], "")
            };
        }

        // ---------------- Region, Plot, Inhabitants, Props & Items Authoring ----------------

        /// <summary>Missing answers keep the default (humanoid).</summary>
        public static BodyShape ParseBody(JToken humanoid) =>
            humanoid != null && humanoid.Type == JTokenType.Boolean && !(bool)humanoid ? BodyShape.Creature : BodyShape.Humanoid;

        private async Task<RegionRecord> AuthorRegionBundleAsync(
            WorldRepository repo,
            string regionConcept,
            string arrivalDirection,
            string returnRegionId,
            string returnLabel,
            bool isStartingArea,
            CancellationToken token,
            OrchestratorPriority priority = OrchestratorPriority.Blocking,
            uint? seed = null,
            RegionExit fromExit = null)
        {
            uint regSeed;
            int regionNumber;
            lock (repo.SyncRoot)
            {
                regSeed = seed ?? repo.Rng.NextUInt();
                regionNumber = repo.Regions.Count + 1;
            }

            var region = new RegionRecord
            {
                Id = "region." + regionNumber.ToString("D2"),
                Seed = regSeed,
                Name = isStartingArea ? "Crossroads" : "Uncharted Reach " + regionNumber,
                Summary = regionConcept,
                BiomeStyle = repo.Campaign.WorldTheme,
                Width = 34f,
                Depth = 34f,
                GroundColor = WorldRepository.SeededColor(repo.Campaign.WorldTheme + ":ground:" + regSeed, regSeed, 0.22f, 0.36f),
                SkyColor = WorldRepository.SeededColor(repo.Campaign.WorldTheme + ":sky:" + regSeed, regSeed, 0.12f, 0.28f),
                Unvisited = !isStartingArea
            };

            var createdChars = new List<CharacterRecord>();
            var createdItems = new List<ItemRecord>();
            var createdSits = new List<SituationRecord>();

            if (!string.IsNullOrEmpty(returnRegionId))
            {
                region.Exits.Add(new RegionExit
                {
                    ExitId = region.Id + ".exit.back",
                    Label = returnLabel,
                    Direction = arrivalDirection,
                    TargetRegionId = returnRegionId,
                    TargetConcept = returnLabel
                });
            }

            if (_client != null)
            {
                // No ConfigureAwait(false): the commit below runs on the caller's context (Unity's main
                // thread), so authoring ahead of time never mutates the world under main-thread readers.
                JObject blueprint = await RequestLlmRegionBlueprintAsync(repo, regionConcept, returnRegionId, fromExit, token, priority);
                ApplyRegionBlueprint(repo, region, blueprint, createdChars, createdItems, createdSits);
            }
            else
            {
                PopulateOfflineDeterministicRegion(repo, region, regionConcept, isStartingArea, createdChars, createdItems, createdSits);
            }

            lock (repo.SyncRoot)
            {
                // Cancelled (left the area, menu, load, quit) after the model answered: commit nothing.
                token.ThrowIfCancellationRequested();
                region.Id = WorldRepository.UniqueSlugId("region", region.Name, repo.Regions, repo.Regions.Count + 1);

                foreach (CharacterRecord ch in createdChars)
                {
                    ch.Id = WorldRepository.UniqueSlugId(ch.IsHostile ? "mob" : "npc", ch.Name, repo.Characters, repo.Characters.Count + 1);
                    ch.RegionId = region.Id;
                    repo.Characters[ch.Id] = ch;
                }
                foreach (ItemRecord it in createdItems)
                {
                    it.Id = WorldRepository.UniqueSlugId("item", it.Name, repo.Items, repo.Items.Count + 1);
                    if (string.IsNullOrEmpty(it.OwnerEntityId)) it.RegionId = region.Id;
                    repo.Items[it.Id] = it;
                }
                foreach (SituationRecord sit in createdSits)
                {
                    sit.Id = WorldRepository.UniqueSlugId("sit", sit.Title, repo.Situations, repo.Situations.Count + 1);
                    sit.RegionId = region.Id;
                    sit.ParticipantIds = createdChars.Select(c => c.Id).ToList();
                    repo.Situations[sit.Id] = sit;
                }

                // Re-key exit IDs cleanly under the finalized region slug
                for (int i = 0; i < region.Exits.Count; i++)
                {
                    RegionExit ex = region.Exits[i];
                    ex.ExitId = string.IsNullOrEmpty(ex.TargetRegionId)
                        ? WorldRepository.SlugId(region.Id + ".exit", ex.Label, i + 1)
                        : region.Id + ".exit.back";
                }

                var allRegionChars = new List<CharacterRecord>(createdChars);
                if (isStartingArea && repo.Player != null)
                    allRegionChars.Add(repo.Player);

                RpgSimulation.LayoutRegionDeterministically(
                    region,
                    allRegionChars,
                    createdItems.Where(i => string.IsNullOrEmpty(i.OwnerEntityId)).ToList());
                repo.Regions[region.Id] = region;
                // A new frontier region changes nothing the player sees before arriving there.
                if (isStartingArea) repo.BumpSceneVersion();
            }

            return region;
        }

        private async Task<JObject> RequestLlmRegionBlueprintAsync(
            WorldRepository repo,
            string regionConcept,
            string sourceRegionId,
            RegionExit fromExit,
            CancellationToken token,
            OrchestratorPriority priority)
        {
            JObject schema = _prompts.Json<JObject>("world/region.schema");
            string sourceName = repo.Regions.TryGetValue(sourceRegionId ?? "", out RegionRecord source) ? source.Name : "";

            Exception lastError = null;
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                try
                {
                    JArray messages = _prompts.Load("world/region").Render(new GameStore(repo).Values(PromptAudience.Author)
                        .Set("area.opening", fromExit == null ? regionConcept : "")
                        .Set("area.frontier", fromExit == null ? "" : regionConcept)
                        .Set("area.direction", fromExit?.Direction).Set("area.from", sourceName)
                        .Set("retry", RetryText("world/region_retry", attempt)));

                    return await _client.StructuredJsonAsync(
                        messages, schema, maxTokens: 1536, temperature: attempt == 1 ? 0.7f : 0.45f, deadlineMs: AuthoringDeadlineMs, cancellationToken: token,
                        priority: priority)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Debug.LogWarning($"[WorldGenerationCoordinator] Region blueprint attempt {attempt} failed: {ex.Message}");
                }
            }

            throw new InvalidOperationException(
                $"The local AI model could not finish authoring the region ({lastError?.Message ?? "unknown error"}). Please try again.",
                lastError);
        }

        public static void ApplyRegionBlueprint(
            WorldRepository repo,
            RegionRecord region,
            JObject blueprint,
            List<CharacterRecord> chars,
            List<ItemRecord> items,
            List<SituationRecord> sits)
        {
            if (blueprint == null) throw new ArgumentNullException(nameof(blueprint));

            region.Name = CleanLine((string)blueprint["name"], region.Name);
            region.Summary = CleanLine((string)blueprint["summary"], region.Summary);

            if (blueprint["npcs"] is JArray npcArr)
            {
                int npcIdx = 0;
                foreach (JObject n in npcArr.OfType<JObject>())
                {
                    string name = CleanLine((string)n["name"], "");
                    if (string.IsNullOrEmpty(name)) continue;
                    string role = CleanLine((string)n["role"], "Local Inhabitant");
                    string goal = CleanLine((string)n["goal"], $"Navigate events in {region.Name}");
                    List<string> traits = ((string)n["personality"] ?? "observant, grounded")
                        .Split(',')
                        .Select(s => s.Trim())
                        .Where(s => s.Length > 0)
                        .ToList();
                    if (traits.Count == 0) traits.Add("observant");

                    var npc = new CharacterRecord
                    {
                        Id = "npc.draft-" + (++npcIdx),
                        Kind = EntityKind.Npc,
                        Body = ParseBody(n["humanoid"]),
                        Name = name,
                        Role = role,
                        Description = $"{name} ({role})",
                        Personality = traits,
                        Goals = new List<string> { goal },
                        Mood = traits[0],
                        IsHostile = false,
                        RegionId = region.Id,
                        Scale = new Vec3Data(0.85f, 1.8f, 0.7f),
                        Color = WorldRepository.SeededColor(name + ":" + role, region.Seed + (uint)npcIdx, 0.45f, 0.85f)
                    };
                    IEnumerable<string> mentorSkills = repo.Manifest.Skills
                        .Skip(npcIdx % repo.Manifest.Skills.Count)
                        .Take(2)
                        .Select(s => s.Id);
                    ProgressionKernel.InitializeEntityProgression(npc, repo.Manifest, level: 2, backgroundSkills: mentorSkills);
                    chars.Add(npc);
                }
            }

            if (blueprint["threat"] is JObject threatObj)
            {
                string tName = CleanLine((string)threatObj["name"], "");
                if (!string.IsNullOrEmpty(tName))
                {
                    string tRole = CleanLine((string)threatObj["role"], "Threat");
                    string tGoal = CleanLine((string)threatObj["goal"], "Hold territory");
                    var mob = new CharacterRecord
                    {
                        Id = "mob.draft-1",
                        Kind = EntityKind.Monster,
                        Body = ParseBody(threatObj["humanoid"]),
                        Name = tName,
                        Role = tRole,
                        Description = $"{tName} ({tRole})",
                        Personality = new List<string> { "dangerous", "territorial" },
                        Goals = new List<string> { tGoal },
                        Mood = "hostile",
                        IsHostile = true,
                        RegionId = region.Id,
                        Scale = new Vec3Data(1.15f, 1.55f, 1.15f),
                        Color = new ColorRgbData(0.86f, 0.24f, 0.24f)
                    };
                    ProgressionKernel.InitializeEntityProgression(
                        mob, repo.Manifest, level: 1, backgroundSkills: repo.Manifest.Skills.Take(1).Select(s => s.Id));
                    chars.Add(mob);
                }
            }

            if (blueprint["props"] is JArray propArr)
            {
                int propIdx = 0;
                foreach (JObject p in propArr.OfType<JObject>())
                {
                    string label = CleanLine((string)p["label"], "");
                    if (string.IsNullOrEmpty(label)) continue;
                    string hint = CleanLine((string)p["interaction_hint"], "Examine closely");
                    int diff = Math.Max(7, Math.Min(15, (int?)p["difficulty"] ?? 10));
                    string linkedSkill = MatchSkillForHint(repo.Manifest, hint, label, propIdx);

                    region.Props.Add(new PropRecord
                    {
                        Id = WorldRepository.SlugId("prop", label, ++propIdx),
                        Label = label,
                        Description = CleanLine((string)p["description"], label),
                        InteractionHint = hint,
                        Difficulty = diff,
                        LinkedSkillId = linkedSkill,
                        Scale = new Vec3Data(1.7f, 1.5f, 1.7f),
                        Color = WorldRepository.SeededColor(label, region.Seed + (uint)(propIdx * 5), 0.38f, 0.72f)
                    });
                }
            }

            if (blueprint["items"] is JArray itemArr)
            {
                int itemIdx = 0;
                foreach (JObject it in itemArr.OfType<JObject>())
                {
                    string itemName = CleanLine((string)it["name"], "");
                    if (string.IsNullOrEmpty(itemName)) continue;
                    bool heal = (bool?)it["consumable_heal"] ?? false;
                    items.Add(new ItemRecord
                    {
                        Id = "item.draft-" + (++itemIdx),
                        Name = itemName,
                        Description = CleanLine((string)it["description"], itemName),
                        Consumable = heal,
                        RestoreAmount = heal ? 4 : 0,
                        RestoreResourceId = heal ? ProgressionKernel.GetIntegrityResourceId(repo.Manifest) : "",
                        CheckModifier = heal ? 0 : 1,
                        Tags = heal
                            ? new List<string> { "supply" }
                            : new List<string> { "tool", "weapon", "craft", "combat", "investigate" },
                        RegionId = region.Id,
                        Color = heal ? new ColorRgbData(0.30f, 0.88f, 0.45f) : new ColorRgbData(0.92f, 0.76f, 0.24f)
                    });
                }
            }

            if (blueprint["situation"] is JObject sitObj)
            {
                string title = CleanLine((string)sitObj["title"], $"Tensions in {region.Name}");
                var clues = new List<string>();
                CharacterRecord firstNpc = chars.FirstOrDefault(c => !c.IsHostile);
                if (firstNpc != null) clues.Add($"Speak with {firstNpc.Name}");
                if (region.Props.Count > 0) clues.Add($"{region.Props[0].InteractionHint} ({region.Props[0].Label})");

                sits.Add(new SituationRecord
                {
                    Id = "sit.draft-1",
                    Title = title,
                    Description = CleanLine((string)sitObj["description"], title),
                    Stakes = CleanLine((string)sitObj["stakes"], $"The fate of {region.Name} hangs in the balance."),
                    RegionId = region.Id,
                    Status = SituationStatus.Active,
                    Clues = clues
                });
            }

            if (blueprint["frontier_exit"] is JObject exitObj)
            {
                string dir = CleanLine((string)exitObj["direction"], "north").ToLowerInvariant();
                if (region.Exits.Any(e => string.Equals(e.Direction, dir, StringComparison.OrdinalIgnoreCase)))
                    dir = region.Exits.All(e => e.Direction != "north") ? "north"
                        : (region.Exits.All(e => e.Direction != "east") ? "east" : "west");

                string label = CleanLine((string)exitObj["label"], $"Passage {dir}");
                string targetConcept = CleanLine((string)exitObj["target_concept"], label);
                region.Exits.Add(new RegionExit
                {
                    ExitId = region.Id + ".exit.frontier",
                    Label = label,
                    Direction = dir,
                    TargetRegionId = "",
                    TargetConcept = targetConcept
                });
            }
        }

        /// <summary>
        /// Genre-neutral offline seed generator used ONLY when <c>OrchestratorClient</c> is null
        /// (e.g. headless EditMode unit tests or explicit <c>--offline-fallback</c> flag).
        /// Contains zero sci-fi or genre-specific nouns like 'Control Node' or 'Medkit'.
        /// </summary>
        private static void PopulateOfflineDeterministicRegion(
            WorldRepository repo,
            RegionRecord region,
            string regionConcept,
            bool isStartingArea,
            List<CharacterRecord> chars,
            List<ItemRecord> items,
            List<SituationRecord> sits)
        {
            string motif = ShortThemeWord(repo.Campaign.WorldTheme);
            region.Name = isStartingArea ? $"{motif} Haven" : $"{motif} Outlands {repo.Regions.Count + 1}";
            region.Summary = $"An offline-seeded {repo.Campaign.WorldTheme} locale ({regionConcept}).";

            var guide = new CharacterRecord
            {
                Id = "npc.guide-" + (repo.Characters.Count + 1),
                Kind = EntityKind.Npc,
                Name = "Maren",
                Role = $"{motif} Chronicler",
                Description = $"A seasoned local chronicler keeping watch over {region.Name}.",
                Personality = new List<string> { "perceptive", "candid" },
                Goals = new List<string> { $"Uncover what threatens {region.Name}" },
                Mood = "attentive",
                IsHostile = false,
                RegionId = region.Id,
                Color = WorldRepository.SeededColor("Maren:" + region.Id, region.Seed)
            };
            ProgressionKernel.InitializeEntityProgression(
                guide, repo.Manifest, level: 2, backgroundSkills: repo.Manifest.Skills.Take(2).Select(s => s.Id));
            chars.Add(guide);

            var artisan = new CharacterRecord
            {
                Id = "npc.artisan-" + (repo.Characters.Count + 2),
                Kind = EntityKind.Npc,
                Name = "Torin",
                Role = $"{motif} Artisan",
                Description = $"A skilled craftsperson plying their trade in {region.Name}.",
                Personality = new List<string> { "practical", "guarded" },
                Goals = new List<string> { "Protect local stores and craft reliable gear" },
                Mood = "focused",
                IsHostile = false,
                RegionId = region.Id,
                Color = WorldRepository.SeededColor("Torin:" + region.Id, region.Seed + 7u)
            };
            ProgressionKernel.InitializeEntityProgression(
                artisan, repo.Manifest, level: 2, backgroundSkills: repo.Manifest.Skills.Skip(1).Take(2).Select(s => s.Id));
            chars.Add(artisan);

            var threat = new CharacterRecord
            {
                Id = "mob.prowler-" + (repo.Characters.Count + 3),
                Kind = EntityKind.Monster,
                Name = $"{motif} Prowler",
                Role = "Wandering Threat",
                Description = $"A hostile threat stalking the borders of {region.Name}.",
                Personality = new List<string> { "fierce", "territorial" },
                Goals = new List<string> { $"Drive intruders back from {region.Name}" },
                Mood = "aggressive",
                IsHostile = true,
                RegionId = region.Id,
                Scale = new Vec3Data(1.15f, 1.55f, 1.15f),
                Color = new ColorRgbData(0.86f, 0.24f, 0.24f)
            };
            ProgressionKernel.InitializeEntityProgression(
                threat, repo.Manifest, level: 1, backgroundSkills: repo.Manifest.Skills.Take(1).Select(s => s.Id));
            chars.Add(threat);

            region.Props.Add(new PropRecord
            {
                Id = region.Id + ".prop.landmark",
                Label = $"{motif} Landmark",
                Description = $"A focal point of activity in {region.Name} bearing signs of recent disturbance.",
                InteractionHint = "Examine and address the disturbance",
                Difficulty = 10,
                LinkedSkillId = repo.Manifest.Skills[Math.Min(2, repo.Manifest.Skills.Count - 1)].Id,
                Scale = new Vec3Data(1.8f, 1.6f, 1.8f),
                Color = WorldRepository.SeededColor("landmark:" + region.Id, region.Seed, 0.4f, 0.7f)
            });
            region.Props.Add(new PropRecord
            {
                Id = region.Id + ".prop.trove",
                Label = "Abandoned Strongbox",
                Description = "A weathered chest left behind amid the local turmoil.",
                InteractionHint = "Search for clues and remnants",
                Difficulty = 7,
                LinkedSkillId = repo.Manifest.Skills[Math.Min(3, repo.Manifest.Skills.Count - 1)].Id,
                Scale = new Vec3Data(1.5f, 1.1f, 1.3f),
                Color = WorldRepository.SeededColor("trove:" + region.Id, region.Seed + 3u, 0.4f, 0.7f)
            });

            items.Add(new ItemRecord
            {
                Id = "item.gear-" + (repo.Items.Count + 1),
                Name = $"Traveler's {motif} Implement",
                Description = "Well-balanced gear granting +1 on practical and combat checks.",
                CheckModifier = 1,
                Tags = new List<string> { "tool", "weapon", "craft", "combat", "investigate" },
                RegionId = region.Id,
                Color = new ColorRgbData(0.92f, 0.76f, 0.24f)
            });
            items.Add(new ItemRecord
            {
                Id = "item.remedy-" + (repo.Items.Count + 2),
                Name = "Restorative Draught",
                Description = "Restores +4 to your survival pool when used.",
                Consumable = true,
                RestoreAmount = 4,
                RestoreResourceId = ProgressionKernel.GetIntegrityResourceId(repo.Manifest),
                Tags = new List<string> { "supply" },
                RegionId = region.Id,
                Color = new ColorRgbData(0.28f, 0.88f, 0.46f)
            });

            sits.Add(new SituationRecord
            {
                Id = "sit." + region.Id + ".trouble",
                Title = $"Turmoil in {region.Name}",
                Description = $"{guide.Name} and {artisan.Name} are divided over the disturbed {region.Props[0].Label} while the {threat.Name} lurks nearby.",
                Stakes = $"Whether {region.Name} endures or falls into disorder.",
                RegionId = region.Id,
                Status = SituationStatus.Active,
                Clues = new List<string> { $"Speak with {guide.Name}", $"Inspect {region.Props[0].Label}" }
            });

            string dir = region.Exits.All(e => e.Direction != "north") ? "north" : "east";
            region.Exits.Add(new RegionExit
            {
                ExitId = region.Id + ".exit.frontier",
                Label = $"Way Beyond {region.Name}",
                Direction = dir,
                TargetRegionId = "",
                TargetConcept = $"Unexplored {repo.Campaign.WorldTheme} territory beyond {region.Name}"
            });
        }

        public static RulesManifest BuildFallbackManifest(string worldTheme, uint seed)
        {
            _ = seed;
            string prefix = ShortThemeWord(worldTheme);
            return new RulesManifest
            {
                ManifestId = "manifest.campaign",
                Attributes = new List<AttributeDefinition>
                {
                    new AttributeDefinition { Id = "attr.physique", Name = "Vigor", Description = $"Physical strength and endurance in {worldTheme}." },
                    new AttributeDefinition { Id = "attr.finesse", Name = "Finesse", Description = "Agility, precision, and deft coordination." },
                    new AttributeDefinition { Id = "attr.acumen", Name = "Acumen", Description = $"Perception, wit, and {prefix} lore." },
                    new AttributeDefinition { Id = "attr.presence", Name = "Presence", Description = "Force of personality, resolve, and persuasion." }
                },
                Resources = new List<ResourceDefinition>
                {
                    new ResourceDefinition
                    {
                        Id = "res.resolve",
                        Name = "Vitality",
                        Description = "Core survival and physical endurance.",
                        GoverningAttributeId = "attr.physique",
                        IsIntegrity = true,
                        Recovery = RecoveryProfile.Rest
                    },
                    new ResourceDefinition
                    {
                        Id = "res.focus",
                        Name = "Focus",
                        Description = "Mental composure and readiness.",
                        GoverningAttributeId = "attr.acumen",
                        IsIntegrity = false,
                        Recovery = RecoveryProfile.Rest
                    }
                },
                Skills = new List<SkillDefinition>
                {
                    new SkillDefinition
                    {
                        Id = "skill.skirmish",
                        Name = $"{prefix} Combat",
                        Description = "Direct fighting, defense, and tactical positioning.",
                        GoverningAttributeId = "attr.physique",
                        ActionTags = new List<string> { "combat", "attack", "fight" },
                        AllowUntrained = true
                    },
                    new SkillDefinition
                    {
                        Id = "skill.parley",
                        Name = "Parley",
                        Description = "Negotiation, persuasion, reading motives, and diplomacy.",
                        GoverningAttributeId = "attr.presence",
                        ActionTags = new List<string> { "social", "persuade", "negotiate", "talk" },
                        AllowUntrained = true
                    },
                    new SkillDefinition
                    {
                        Id = "skill.craft",
                        Name = $"{prefix} Craft",
                        Description = "Shaping, mending, unlocking, or working with setting tools and works.",
                        GoverningAttributeId = "attr.finesse",
                        ActionTags = new List<string> { "craft", "repair", "unlock" },
                        AllowUntrained = true
                    },
                    new SkillDefinition
                    {
                        Id = "skill.survey",
                        Name = "Lore & Scouting",
                        Description = "Investigation, tracking, reading signs, and uncovering secrets.",
                        GoverningAttributeId = "attr.acumen",
                        ActionTags = new List<string> { "investigate", "explore", "scout" },
                        AllowUntrained = true
                    }
                }
            };
        }

        // ---------------- Helpers ----------------

        private static List<string> ExpandCategoryActionTags(string category)
        {
            switch (category)
            {
                case "combat": return new List<string> { "combat", "attack", "fight" };
                case "social": return new List<string> { "social", "persuade", "negotiate", "talk" };
                case "craft": return new List<string> { "craft", "repair", "unlock" };
                case "investigate": return new List<string> { "investigate", "explore", "scout" };
                default: return new List<string> { "explore", "investigate", "scout" };
            }
        }

        private static string MatchSkillForHint(RulesManifest manifest, string hint, string label, int fallbackIndex)
        {
            if (manifest.Skills.Count == 0) return "";
            string combined = ((hint ?? "") + " " + (label ?? "")).ToLowerInvariant();
            string desiredTag = null;
            if (combined.Contains("search") || combined.Contains("read") || combined.Contains("study") ||
                combined.Contains("inspect") || combined.Contains("decipher") || combined.Contains("track") ||
                combined.Contains("examine"))
            {
                desiredTag = "investigate";
            }
            else if (combined.Contains("forge") || combined.Contains("mend") || combined.Contains("repair") ||
                     combined.Contains("unlock") || combined.Contains("open") || combined.Contains("craft") ||
                     combined.Contains("attune") || combined.Contains("seal") || combined.Contains("valve"))
            {
                desiredTag = "craft";
            }
            else if (combined.Contains("pray") || combined.Contains("plead") || combined.Contains("rally") ||
                     combined.Contains("commune"))
            {
                desiredTag = "social";
            }
            else if (combined.Contains("break") || combined.Contains("smash") || combined.Contains("force") ||
                     combined.Contains("strike"))
            {
                desiredTag = "combat";
            }

            if (desiredTag != null)
            {
                SkillDefinition match = manifest.Skills.FirstOrDefault(s =>
                    s.ActionTags != null && s.ActionTags.Any(t => string.Equals(t, desiredTag, StringComparison.OrdinalIgnoreCase)));
                if (match != null) return match.Id;
            }
            return manifest.Skills[fallbackIndex % manifest.Skills.Count].Id;
        }

        private static string CleanLine(string raw, string fallback)
        {
            string clean = WorldRepository.SanitizeAssistantProse(raw ?? "");
            if (string.IsNullOrWhiteSpace(clean)) return fallback;
            return clean.Replace("\n", " ").Trim();
        }

        private static string ShortThemeWord(string theme)
        {
            if (string.IsNullOrWhiteSpace(theme)) return "Frontier";
            string[] stopWords = { "the", "and", "for", "with", "into", "world", "setting", "theme", "style", "dark", "deep", "high", "low", "new", "old", "post", "sunken", "some", "elements" };
            string[] tokens = theme.Split(new[] { ' ', ',', '/', ';', ':' }, StringSplitOptions.RemoveEmptyEntries);
            string firstValid = null;
            foreach (string raw in tokens)
            {
                string trimmed = raw.Trim('-', '\'', '"', '(', ')');
                if (trimmed.Length < 3) continue;
                var sb = new StringBuilder(trimmed.Length);
                bool capNext = true;
                foreach (char c in trimmed)
                {
                    if (char.IsLetterOrDigit(c))
                    {
                        sb.Append(capNext ? char.ToUpperInvariant(c) : c);
                        capNext = false;
                    }
                    else if (c == '-' && sb.Length > 0 && sb[sb.Length - 1] != '-')
                    {
                        sb.Append('-');
                        capNext = true;
                    }
                }
                string candidate = sb.ToString().Trim('-');
                if (candidate.Length < 3) continue;
                if (candidate.Length > 14)
                {
                    int hy = candidate.IndexOf('-');
                    candidate = hy >= 3 ? candidate.Substring(0, hy) : candidate.Substring(0, 12);
                }
                if (firstValid == null) firstValid = candidate;
                if (!stopWords.Any(sw => string.Equals(sw, candidate, StringComparison.OrdinalIgnoreCase)))
                    return candidate;
            }
            return firstValid ?? "Frontier";
        }

        private static string OppositeDirection(string dir)
        {
            string d = (dir ?? "north").ToLowerInvariant();
            if (d.Contains("north")) return "south";
            if (d.Contains("south")) return "north";
            if (d.Contains("east")) return "west";
            if (d.Contains("west")) return "east";
            return "south";
        }
    }
}
