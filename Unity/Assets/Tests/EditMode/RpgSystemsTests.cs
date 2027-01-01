using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using EchoCradle.Rpg;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    public sealed class RpgSystemsTests
    {
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "EchoCradleRpgTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, true); }
                catch (Exception) { }
            }
        }

        [Test]
        public void ProgressionKernel_Thresholds_Budgets_RankGates_And_ResourceCapWithoutRefill()
        {
            Assert.That(ProgressionKernel.XpThresholdForLevel(1), Is.EqualTo(0));
            Assert.That(ProgressionKernel.XpThresholdForLevel(2), Is.EqualTo(100));
            Assert.That(ProgressionKernel.XpThresholdForLevel(3), Is.EqualTo(300));
            Assert.That(ProgressionKernel.XpThresholdForLevel(4), Is.EqualTo(600));
            Assert.That(ProgressionKernel.XpThresholdForLevel(20), Is.EqualTo(19000));

            RulesManifest manifest = WorldGenerationCoordinator.BuildFallbackManifest("Cyber-Feudal Citadel", 77u);
            var player = new CharacterRecord { Id = "player.main", Name = "Kael", Kind = EntityKind.Player };
            ProgressionKernel.InitializeEntityProgression(player, manifest, level: 1, backgroundSkills: new[] { manifest.Skills[0].Id });

            // 4 attributes * 2 = 8 total attribute points at creation, 4 LP minus 1 spent = 3 LP
            Assert.That(player.Progression.Attributes.Values.Sum(), Is.EqualTo(8));
            Assert.That(player.Progression.LearningPoints, Is.EqualTo(3));
            Assert.That(player.Progression.Skills[manifest.Skills[0].Id].Rank, Is.EqualTo(1));

            // Rank 2 requires level 2
            Assert.That(ProgressionKernel.PurchaseSkillRank(player, manifest, manifest.Skills[0].Id, out string rankGateErr), Is.False);
            Assert.That(rankGateErr, Does.Contain("level 2"));

            // Damage integrity pool before increasing governing attribute: cap increases without refilling!
            string integrityId = ProgressionKernel.GetIntegrityResourceId(manifest);
            ProgressionKernel.ModifyResource(player, manifest, integrityId, -3);
            int curBefore = player.Progression.Resources[integrityId].Current;
            int maxBefore = player.Progression.Resources[integrityId].Maximum;

            // Reach level 2 (grants +2 LP, +1 AP on even level)
            ProgressionKernel.ApplyXp(player, 100);
            Assert.That(player.Progression.Level, Is.EqualTo(2));
            Assert.That(player.Progression.AttributePoints, Is.EqualTo(1));
            Assert.That(player.Progression.LearningPoints, Is.EqualTo(5));

            ResourceDefinition integrityDef = manifest.Resources.First(r => r.IsIntegrity);
            Assert.That(ProgressionKernel.SpendAttributePoint(player, manifest, integrityDef.GoverningAttributeId, out _), Is.True);
            Assert.That(player.Progression.Resources[integrityId].Maximum, Is.EqualTo(maxBefore + 2));
            Assert.That(player.Progression.Resources[integrityId].Current, Is.EqualTo(curBefore));

            // Rank 2 still requires fresh learning evidence since rank 1!
            Assert.That(ProgressionKernel.PurchaseSkillRank(player, manifest, manifest.Skills[0].Id, out string evErr), Is.False);
            Assert.That(evErr, Does.Contain("fresh practice"));

            ProgressionKernel.GrantSkillInstruction(player, manifest, manifest.Skills[0].Id, hours: 2);
            Assert.That(ProgressionKernel.PurchaseSkillRank(player, manifest, manifest.Skills[0].Id, out _), Is.True);
            Assert.That(player.Progression.Skills[manifest.Skills[0].Id].Rank, Is.EqualTo(2));
            Assert.That(player.Progression.LearningPoints, Is.EqualTo(3));
        }

        [Test]
        public void EpisodeXp_Deduplicates_And_Enforces24HourChallengeFingerprintCooldown()
        {
            RulesManifest manifest = WorldGenerationCoordinator.BuildFallbackManifest("Solar Desert", 12u);
            var repo = new WorldRepository();
            repo.InitializeNew(new CampaignData { SaveId = "s1", Seed = 12u, WorldTheme = "Solar Desert" }, manifest, _tempDir);
            var player = new CharacterRecord { Id = "player.main", Name = "Zia", Kind = EntityKind.Player };
            ProgressionKernel.InitializeEntityProgression(player, manifest);
            repo.Characters[player.Id] = player;

            EpisodeRecord ep1 = repo.EnsureActiveEpisode("sit.1", "Fix Solar Concentrator", "fp.concentrator");
            int xp1 = repo.CloseEpisodeAndAward(ep1.Id, objectiveCompleted: true, discoveryMade: true, player.Id);
            Assert.That(xp1, Is.EqualTo(40));
            Assert.That(player.Progression.Xp, Is.EqualTo(40));

            // Duplicate close returns 0
            Assert.That(repo.CloseEpisodeAndAward(ep1.Id, true, true, player.Id), Is.EqualTo(0));

            // Equivalent challenge fingerprint within 24 world-hours grants 0 XP
            EpisodeRecord ep2 = repo.EnsureActiveEpisode("sit.2", "Repeat Concentrator", "fp.concentrator");
            int xpSameDay = repo.CloseEpisodeAndAward(ep2.Id, true, false, player.Id);
            Assert.That(xpSameDay, Is.EqualTo(0));

            // After 25 world-hours, new stakes with same fingerprint can award again
            repo.AdvanceTime(25 * 60);
            EpisodeRecord ep3 = repo.EnsureActiveEpisode("sit.3", "New Day Concentrator", "fp.concentrator");
            int xpNextDay = repo.CloseEpisodeAndAward(ep3.Id, true, false, player.Id);
            Assert.That(xpNextDay, Is.EqualTo(30));
        }

        [Test]
        public async Task ContrastingThemes_GenerateValidWorlds_ScopedKnowledge_NextPlace_And_AtomicSaveReload()
        {
            var architect = new WorldGenerationCoordinator(null); // deterministic offline path
            string slotA = Path.Combine(_tempDir, "slot-scifi-medieval");
            string slotB = Path.Combine(_tempDir, "slot-biopunk");

            WorldRepository sciMed = await architect.BuildCampaignWorldAsync(
                "Aldric", "Sci-Fi Medieval Star-Feudalism", "Vesper", "Orbital Knight", "epic", 101u, slotA);
            WorldRepository bio = await architect.BuildCampaignWorldAsync(
                "Nia", "Subterranean Mycelium Noir", "Spore", "Fungal Investigator", "mystery", 202u, slotB);

            Assert.That(sciMed.Manifest.Skills[0].Name, Is.Not.EqualTo(bio.Manifest.Skills[0].Name));
            Assert.That(sciMed.CurrentRegion.Props.Count, Is.GreaterThanOrEqualTo(2));
            Assert.That(sciMed.Characters.Values.Count(c => c.Kind == EntityKind.Npc), Is.GreaterThanOrEqualTo(2));
            Assert.That(sciMed.Characters.Values.Count(c => c.Kind == EntityKind.Monster), Is.GreaterThanOrEqualTo(1));

            // Hidden non-revealable events must NOT leak to player narrator view or NPC views!
            sciMed.RecordEvent("director.secret", "SECRET_FACTION_AMBUSH_PLAN", "director", "", revealableToPlayer: false, explicitWitnesses: Array.Empty<string>());
            sciMed.Story.Hidden = "SECRET_TRUE_VILLAIN";
            CharacterRecord anyNpc = sciMed.Characters.Values.First(c => c.Kind == EntityKind.Npc);
            PromptValues playerFacing = new GameStore(sciMed).Values(PromptAudience.PlayerFacing, anyNpc.Id);
            Assert.That(playerFacing.Names, Has.None.EqualTo("story.hidden"));
            foreach (string name in playerFacing.Names)
            {
                playerFacing.TryGet(name, out string value);
                Assert.That(value, Does.Not.Contain("SECRET_"), name);
            }
            new GameStore(sciMed).Values(PromptAudience.Author).TryGet("story.hidden", out string hidden);
            Assert.That(hidden, Does.Contain("SECRET_FACTION_AMBUSH_PLAN").And.Contain("SECRET_TRUE_VILLAIN"));

            // Write another place and go there
            RegionRecord frontier = await WorldPlaceTests.PeopledPlaceAsync(architect, sciMed);
            SimulationResult travel = RpgSimulation.EnterPlace(sciMed, frontier.Id);
            Assert.That(travel.Ok, Is.True);
            Assert.That(sciMed.CurrentRegion.Id, Is.EqualTo(frontier.Id));

            // Atomic save and reload
            sciMed.SaveToDisk();
            WorldRepository reloaded = WorldRepository.LoadFromDisk(slotA);
            Assert.That(reloaded.Regions.Count, Is.EqualTo(2));
            Assert.That(reloaded.Campaign.CurrentRegionId, Is.EqualTo(frontier.Id));
            Assert.That(reloaded.Campaign.WorldTheme, Is.EqualTo("Sci-Fi Medieval Star-Feudalism"));
        }

        [Test]
        public async Task GodMode_SchemasPassStrictWireValidator_And_ToolsFixClippingItemsAndQuests()
        {
            // Verify all 11 God Mode tool declarations pass OrchestratorSession / OrchestratorToolSchema!
            JArray godTools = PromptLibrary.Game.Json<JArray>("god/command.tools");
            Assert.That(godTools.Count, Is.EqualTo(11));
            MethodInfo validate = typeof(OrchestratorClient).Assembly
                .GetType("EchoCradle.Orchestration.OrchestratorToolSchema")
                .GetMethod("ValidateSchema", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            foreach (JObject tool in godTools)
            {
                JObject schema = (JObject)tool["function"]["parameters"];
                validate.Invoke(null, new object[] { schema });
            }

            var architect = new WorldGenerationCoordinator(null);
            WorldRepository repo = await architect.BuildCampaignWorldAsync(
                "Tester", "Clockwork Astralpunk", "Cog", "Artificer", "adventurous", 555u, Path.Combine(_tempDir, "god-slot"));

            // Put a prop right on top of the player's spawn point
            RegionRecord reg = repo.CurrentRegion;
            reg.Props[0].Position = new Vec3Data(reg.SpawnPoint.X, 0f, reg.SpawnPoint.Z);

            var god = new GodModeAgentService(new ScriptedModel(tool =>
            {
                tool("god_move_or_resize", new JObject { ["target_id"] = reg.Props[0].Id, ["x"] = reg.SpawnPoint.X + 5f, ["y"] = 0f, ["z"] = reg.SpawnPoint.Z, ["scale"] = 1f });
                tool("god_spawn_item", new JObject
                {
                    ["name"] = "Astral Skeleton Key", ["description"] = "Opens everything.", ["give_to_player"] = true, ["tag"] = "key",
                    ["bonus_or_heal"] = 1, ["size"] = "tiny", ["weight"] = "light"
                });
                tool("god_edit_character", new JObject { ["character_id"] = "player", ["grant_xp"] = 300, ["grant_lp"] = 4 });
                return "Done.";
            }));
            (_, List<string> mutations) = await god.ExecuteGodCommandAsync(repo, "Unstuck me, give me a key, and grant 300 XP and 4 LP.");
            Assert.That(mutations.Count, Is.GreaterThanOrEqualTo(3));
            Assert.That(repo.Player.Progression.Level, Is.GreaterThanOrEqualTo(3));
            Assert.That(repo.Player.InventoryItemIds.Count, Is.GreaterThanOrEqualTo(1));
            float distSq = (reg.Props[0].Position.X - reg.SpawnPoint.X) * (reg.Props[0].Position.X - reg.SpawnPoint.X)
                         + (reg.Props[0].Position.Z - reg.SpawnPoint.Z) * (reg.Props[0].Position.Z - reg.SpawnPoint.Z);
            Assert.That(distSq, Is.GreaterThan(4f), "Clipping prop was pushed clear of spawn.");
        }

        [Test]
        public void WorldSceneFactory_CreatesInvisibleColliderEntity_WithoutBoxRenderer_And_PlaceholderTone()
        {
            var parent = new GameObject("TestRoot");
            try
            {
                GameObject entity = WorldSceneFactory.CreateEntity(
                    parent.transform, "prop.reactor", WorldObjectKind.Prop, "Plasma Reactor", "Humming core",
                    Vector3.zero, new Bounds(new Vector3(0f, 1f, 0f), new Vector3(1.5f, 2f, 1.5f)), solidCollider: true);
                WorldObjectView view = entity.GetComponent<WorldObjectView>();
                Assert.That(view, Is.Not.Null);
                Assert.That(view.DisplayLabel, Is.EqualTo("Plasma Reactor"));
                Assert.That(entity.GetComponentsInChildren<Renderer>(true), Is.Empty, "No box or label texture may be rendered.");
                BoxCollider col = entity.GetComponentInChildren<BoxCollider>();
                Assert.That(col.isTrigger, Is.False);
                Assert.That(col.GetComponent<WorldObjectView>().EntityId, Is.EqualTo("prop.reactor"));

                WorldSceneFactory.FitCollider(entity, new Bounds(new Vector3(0f, 0.4f, 0f), new Vector3(1f, 0.8f, 0.6f)));
                Assert.That(col.size.y, Is.EqualTo(0.8f).Within(1e-5f));
                Assert.That(view.LabelHeight, Is.EqualTo(1.15f).Within(1e-5f));

                AudioClip tone = WorldSceneFactory.CreatePlaceholderTone("beep", 440f, 0.08f);
                Assert.That(tone.samples, Is.GreaterThan(100));
                UnityEngine.Object.DestroyImmediate(tone);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(parent);
            }
        }

        [Test]
        public void ReviewHardening_ProseSanitizer_PracticeSpec_UnknownAttribute_And_Consumable()
        {
            // 1. Raw <tool_call> and <think> stripping
            string dirty = "<think>internal</think>The coral hums.\n<tool_call>\n<function=evolve_situation>\n</function>\n</tool_call>";
            Assert.That(WorldRepository.SanitizeAssistantProse(dirty), Is.EqualTo("The coral hums."));
            Assert.That(WorldRepository.SanitizeAssistantProse("<tool_call><function=foo>"), Is.EqualTo(""));

            // 2. Hyphenated theme tokenization ("Sci-Fi Medieval" -> "Sci-Fi", NOT "Sci")
            RulesManifest sciFiManifest = WorldGenerationCoordinator.BuildFallbackManifest("Sci-Fi Medieval Star-Feudalism", 1u);
            Assert.That(sciFiManifest.Skills[0].Name, Does.StartWith("Sci-Fi"));

            // 3. Unknown attribute ID fails SpendAttributePoint instead of silently spending on Attributes[0]
            var player = new CharacterRecord { Id = "player.main", Name = "Rowan", Kind = EntityKind.Player };
            ProgressionKernel.InitializeEntityProgression(player, sciFiManifest, level: 2);
            Assert.That(ProgressionKernel.SpendAttributePoint(player, sciFiManifest, "attr.nonexistent", out string badAttrErr), Is.False);
            Assert.That(badAttrErr, Does.Contain("Unknown attribute"));

            // 4. Spec §5: Practice unlock requires 3 attempts across >= 2 distinct episodes
            string unlearnedSkill = sciFiManifest.Skills[2].Id;
            var rng = new DeterministicRng(99u);
            ProgressionKernel.RollCheck(player, sciFiManifest, rng, "attr.finesse", unlearnedSkill, 10, 0, "ep.A");
            ProgressionKernel.RollCheck(player, sciFiManifest, rng, "attr.finesse", unlearnedSkill, 10, 0, "ep.B");
            Assert.That(player.Progression.Skills[unlearnedSkill].Available, Is.False, "2 attempts should not yet unlock practice availability.");
            ProgressionKernel.RollCheck(player, sciFiManifest, rng, "attr.finesse", unlearnedSkill, 10, 0, "ep.B");
            Assert.That(player.Progression.Skills[unlearnedSkill].Available, Is.True, "3rd attempt across 2 distinct episodes unlocks skill.");

            // 5. A consumable heals the player
            var repo = new WorldRepository();
            repo.InitializeNew(new CampaignData { SaveId = "s2", Seed = 7u, WorldTheme = "Sci-Fi" }, sciFiManifest, Path.Combine(_tempDir, "consume-test"));
            repo.Characters[player.Id] = player;
            var reg = new RegionRecord { Id = "region.01", Name = "Dock" };
            repo.Regions[reg.Id] = reg;
            repo.Campaign.CurrentRegionId = reg.Id;
            player.RegionId = reg.Id;

            string integrityId = ProgressionKernel.GetIntegrityResourceId(sciFiManifest);
            ProgressionKernel.ModifyResource(player, sciFiManifest, integrityId, -4);
            int hpDamaged = player.Progression.Resources[integrityId].Current;

            var medkit = new ItemRecord
            {
                Id = "item.medkit", Name = "Medkit", Consumable = true, RestoreAmount = 4,
                RestoreResourceId = integrityId, OwnerEntityId = player.Id, Tags = new List<string> { "supply" }
            };
            repo.Items[medkit.Id] = medkit;
            player.InventoryItemIds.Add(medkit.Id);

            SimulationResult useRes = RpgSimulation.UseConsumableOrItem(repo, player.Id, medkit.Id);
            Assert.That(useRes.Ok, Is.True);
            Assert.That(player.Progression.Resources[integrityId].Current, Is.EqualTo(hpDamaged + 4));
        }

        [Test]
        public async Task AiStructuredCampaignAndRegionAuthoring_UsesPureModelContent_WithoutStaticSciFiTemplates()
        {
            string[] forbiddenSciFiPlaceholders =
            {
                "Control Node",
                "Weathered Supply Cache",
                "Field Kit",
                "Recovery Pack",
                "Sentinel",
                "Rigging"
            };

            // 1. Offline deterministic seed for a medieval dragon setting must also be completely free of sci-fi nouns
            var offlineArchitect = new WorldGenerationCoordinator(null);
            WorldRepository offlineDragon = await offlineArchitect.BuildCampaignWorldAsync(
                "Max", "Medieval Dragonwilds", "Ember", "Wyrm-rider", "mythic", 404u, Path.Combine(_tempDir, "offline-dragon"));
            foreach (string banned in forbiddenSciFiPlaceholders)
            {
                Assert.That(offlineDragon.CurrentRegion.Props.Select(p => p.Label), Has.None.Contains(banned));
                Assert.That(offlineDragon.Items.Values.Select(i => i.Name), Has.None.Contains(banned));
                Assert.That(offlineDragon.Characters.Values.Select(c => c.Name), Has.None.Contains(banned));
                Assert.That(offlineDragon.Manifest.Skills.Select(s => s.Name), Has.None.Contains(banned));
            }

            // 2. Connected OrchestratorClient StructuredJsonAsync path: AI-authored plot, rules, props, items, NPCs, threat, and the next place
            using (var fake = new FakeStructuredAiServer())
            using (OrchestratorClient client = await OrchestratorClient.ConnectAsync(fake.Url, "test-token"))
            {
                var aiArchitect = new WorldGenerationCoordinator(client);
                string slotDir = Path.Combine(_tempDir, "ai-dragon-slot");
                WorldRepository world = await aiArchitect.BuildCampaignWorldAsync(
                    "Max",
                    "medieval world with dragons and clockwork",
                    "Cinder",
                    "Elven Wyrm-warden",
                    "epic adventure",
                    808u,
                    slotDir);

                Assert.That(fake.SchemaCalls, Is.EqualTo(2), "Expected 1 foundation schema call + 1 starting region schema call.");
                Assert.That(world.Campaign.Premise, Does.Contain("Elder Wyrm"));
                Assert.That(world.Manifest.Resources.First(r => r.IsIntegrity).Name, Is.EqualTo("Hearthblood"));
                Assert.That(world.Manifest.Attributes.Select(a => a.Name), Is.EquivalentTo(new[] { "Brawn", "Grace", "Lorecraft", "Sovereignty" }));
                Assert.That(world.Manifest.Skills.Select(s => s.Name), Does.Contain("Wyrmlance"));
                Assert.That(world.CurrentRegion.Name, Is.EqualTo("Cindervault Bastion"));
                Assert.That(world.CurrentRegion.Props.Select(p => p.Label), Is.EquivalentTo(new[] { "Runed Dragon Brazier", "Brass Pressure Loom" }));
                Assert.That(world.Items.Values.Select(i => i.Name), Is.EquivalentTo(new[] { "Drakebone Hook", "Emberleaf Draught" }));
                ItemRecord hook = world.Items.Values.Single(i => i.Name == "Drakebone Hook"), draught = world.Items.Values.Single(i => i.Name == "Emberleaf Draught");
                Assert.That((hook.Size, hook.Weight), Is.EqualTo((ItemSize.Rod, ItemWeight.Heavy)));
                Assert.That((draught.Size, draught.Weight), Is.EqualTo((ItemSize.Unknown, ItemWeight.Light)), "an unknown size word is not taken");
                Assert.That(world.Characters.Values.Where(c => c.Kind == EntityKind.Npc).Select(c => c.Name),
                    Is.EquivalentTo(new[] { "Bram Ironbellow", "Sylva Ashweaver" }));
                Assert.That(world.Characters.Values.Single(c => c.Kind == EntityKind.Monster).Name, Is.EqualTo("Ashen Wyvern"));
                // The authored body shape picks the toolchain: a wyvern is a creature, the guildfolk humanoid.
                Assert.That(world.Characters.Values.Single(c => c.Kind == EntityKind.Monster).Body, Is.EqualTo(BodyShape.Creature));
                Assert.That(world.Characters.Values.Where(c => c.Kind == EntityKind.Npc).All(c => c.Body == BodyShape.Humanoid));
                Assert.That(world.Characters.Values.Single(c => c.Kind == EntityKind.Player).Body, Is.EqualTo(BodyShape.Humanoid));
                Assert.That(world.Situations.Values.Single().Title, Is.EqualTo("Pact of the Smoldering Roost"));

                foreach (string banned in forbiddenSciFiPlaceholders)
                {
                    Assert.That(world.CurrentRegion.Props.Select(p => p.Label), Has.None.Contains(banned));
                    Assert.That(world.Items.Values.Select(i => i.Name), Has.None.Contains(banned));
                    Assert.That(world.Characters.Values.Select(c => c.Name), Has.None.Contains(banned));
                }

                // Another place where people live is authored the same way
                RegionRecord frontier = await WorldPlaceTests.PeopledPlaceAsync(aiArchitect, world);
                Assert.That(fake.SchemaCalls, Is.EqualTo(3));
                Assert.That(frontier.Name, Is.EqualTo("Obsidian Eyrie"));
                Assert.That(world.Atlas.World, Is.Not.Null, "Unreadable maps are replaced by neutral ones.");

                // Verify SaveSlot deletion only removes targeted slot
                Assert.That(Directory.Exists(slotDir), Is.True);
                Assert.That(WorldRepository.DeleteSaveSlot(slotDir), Is.True);
                Assert.That(Directory.Exists(slotDir), Is.False);
            }
        }

        [Test]
        public async Task PlayerFacing_SurvivesSaveAndLoad()
        {
            var architect = new WorldGenerationCoordinator(null);
            WorldRepository world = await architect.BuildCampaignWorldAsync(
                "Ren", "Misty Fen", "Wisp", "Lantern-bearer", "calm", 271u, Path.Combine(_tempDir, "facing-slot"));
            Assert.That(world.Player.FacingYaw, Is.EqualTo(0f), "A new character faces north (+Z).");

            world.Player.FacingYaw = 135.5f;
            world.SaveToDisk();
            WorldRepository reloaded = WorldRepository.LoadFromDisk(world.SaveFolder);

            Assert.That(reloaded.Player.FacingYaw, Is.EqualTo(135.5f));
        }

        [Test]
        public async Task SaveSlotHistory_MaintainsOneSlotPerStory_AllowsRewindingOlderSnapshots_And_PreservesSlotOnResave()
        {
            string savesRoot = Path.Combine(_tempDir, "RpgSaves");
            Directory.CreateDirectory(savesRoot);

            var architect = new WorldGenerationCoordinator(null);
            string storySlotFolder = Path.Combine(savesRoot, "story-alpha");
            WorldRepository world = await architect.BuildCampaignWorldAsync(
                "Kira", "Sunlit Sky-Islands", "Zephyr", "Cloud-Sailor", "bright", 314u, storySlotFolder);

            string startRegionId = world.CurrentRegion.Id;
            long startMinutes = world.Campaign.WorldMinutes;

            // Advance time and go to a newly written place, creating additional saves in the same story
            world.AdvanceTime(45);
            world.SaveToDisk(restorePoint: true);
            long midMinutes = world.Campaign.WorldMinutes;

            RegionRecord frontier = await WorldPlaceTests.PeopledPlaceAsync(architect, world);
            RpgSimulation.EnterPlace(world, frontier.Id);
            world.AdvanceTime(90);
            world.SaveToDisk();
            long latestMinutes = world.Campaign.WorldMinutes;

            // ListSaveSlots must return exactly ONE slot for this story, containing newest-first history entries
            List<SaveSlotSummary> slots = WorldRepository.ListSaveSlots(_tempDir);
            Assert.That(slots.Count, Is.EqualTo(1), "Expected 1 save slot per story.");
            SaveSlotSummary slot = slots[0];
            Assert.That(slot.PlayerName, Is.EqualTo("Kira"));
            Assert.That(slot.History.Count, Is.GreaterThanOrEqualTo(3), "Expected initial + intermediate + arrival snapshots.");
            Assert.That(slot.History[0].IsLatest, Is.True);
            Assert.That(slot.History[0].WorldMinutes, Is.EqualTo(latestMinutes));
            Assert.That(slot.History.Last().WorldMinutes, Is.EqualTo(startMinutes));

            // Load the oldest snapshot from the dropdown history and verify it restores the earlier state AND keeps SaveFolder at the story slot root
            SaveHistoryEntry oldest = slot.History.Last();
            WorldRepository rewound = WorldRepository.LoadFromDisk(oldest.FolderPath);
            Assert.That(rewound.Campaign.CurrentRegionId, Is.EqualTo(startRegionId));
            Assert.That(rewound.Campaign.WorldMinutes, Is.EqualTo(startMinutes));
            Assert.That(rewound.Regions.Count, Is.EqualTo(1));
            Assert.That(Path.GetFullPath(rewound.SaveFolder), Is.EqualTo(Path.GetFullPath(storySlotFolder)));

            // Saving again after rewinding keeps a single slot for the story and appends the new save to the top of its history
            rewound.AdvanceTime(15);
            rewound.SaveToDisk();
            List<SaveSlotSummary> slotsAfterRewindSave = WorldRepository.ListSaveSlots(_tempDir);
            Assert.That(slotsAfterRewindSave.Count, Is.EqualTo(1));
            Assert.That(slotsAfterRewindSave[0].WorldMinutes, Is.EqualTo(startMinutes + 15));
            Assert.That(slotsAfterRewindSave[0].History.Any(h => h.WorldMinutes == midMinutes), Is.True);
            Assert.That(slotsAfterRewindSave[0].History.Any(h => h.WorldMinutes == latestMinutes), Is.True);

            // Deleting via an older snapshot path or SaveSlotSummary deletes the whole story slot cleanly
            Assert.That(WorldRepository.DeleteSaveSlot(slotsAfterRewindSave[0]), Is.True);
            Assert.That(Directory.Exists(storySlotFolder), Is.False);
        }

        [Test]
        public void MainMenuController_HasNoInstantLaunchPresets_ExposesFullscreenAndExit_And_RespectsSaveRootOverride()
        {
            // Ensure StartQuickCustomWorldAsync and hardcoded preset strings are absent from EchoCradleGameController
            MethodInfo removedPresetMethod = typeof(EchoCradleGameController).GetMethod(
                "StartQuickCustomWorldAsync", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(removedPresetMethod, Is.Null, "Quick-launch preset API must not remain on EchoCradleGameController.");

            Assert.That(typeof(EchoCradleGameController).GetMethod("SetFullscreen", BindingFlags.Public | BindingFlags.Instance), Is.Not.Null);
            Assert.That(typeof(EchoCradleGameController).GetMethod("ExitGame", BindingFlags.Public | BindingFlags.Instance), Is.Not.Null);

            string controllerSourcePath = Path.GetFullPath(Path.Combine(
                Application.dataPath, "Scripts", "Rpg", "EchoCradleGameController.cs"));
            string controllerSource = File.ReadAllText(controllerSourcePath);
            Assert.That(controllerSource, Does.Not.Contain("instant-launch"));
            Assert.That(controllerSource, Does.Not.Contain("Dragonwilds"));
            Assert.That(controllerSource, Does.Not.Contain("Biopunk Archipelago"));
            Assert.That(controllerSource, Does.Not.Contain("Clockwork Noir"));
            Assert.That(controllerSource, Does.Contain("Fullscreen"));
            Assert.That(controllerSource, Does.Contain("Exit Game"));
        }

        private sealed class FakeStructuredAiServer : IDisposable
        {
            private readonly System.Net.Sockets.TcpListener _listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            private readonly System.Threading.CancellationTokenSource _cts = new System.Threading.CancellationTokenSource();
            private readonly string _instanceId = Guid.NewGuid().ToString("D");
            private readonly Dictionary<string, JObject> _jobs = new Dictionary<string, JObject>();
            public string Url { get; }
            public int SchemaCalls { get; private set; }

            public FakeStructuredAiServer()
            {
                _listener.Start();
                Url = "http://127.0.0.1:" + ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
                _ = Task.Run(LoopAsync);
            }

            private async Task LoopAsync()
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        using (System.Net.Sockets.TcpClient tcp = await _listener.AcceptTcpClientAsync())
                        using (System.Net.Sockets.NetworkStream stream = tcp.GetStream())
                        {
                            var headerBuf = new List<byte>();
                            var one = new byte[1];
                            while (headerBuf.Count < 16384)
                            {
                                if (await stream.ReadAsync(one, 0, 1) == 0) break;
                                headerBuf.Add(one[0]);
                                int n = headerBuf.Count;
                                if (n >= 4 && headerBuf[n - 4] == 13 && headerBuf[n - 3] == 10 &&
                                    headerBuf[n - 2] == 13 && headerBuf[n - 1] == 10)
                                    break;
                            }
                            if (headerBuf.Count == 0) continue;
                            string[] headerLines = System.Text.Encoding.ASCII.GetString(headerBuf.ToArray())
                                .Split(new[] { "\r\n" }, StringSplitOptions.None);
                            string[] parts = headerLines[0].Split(' ');
                            string method = parts[0];
                            string path = parts[1];
                            int contentLength = 0;
                            bool expectContinue = false;
                            foreach (string h in headerLines)
                            {
                                if (h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                    int.TryParse(h.Substring(15).Trim(), out contentLength);
                                else if (h.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase) &&
                                         h.IndexOf("100-continue", StringComparison.OrdinalIgnoreCase) >= 0)
                                    expectContinue = true;
                            }
                            if (expectContinue)
                            {
                                byte[] cont = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
                                await stream.WriteAsync(cont, 0, cont.Length);
                                await stream.FlushAsync();
                            }
                            byte[] bodyBytes = new byte[contentLength];
                            int read = 0;
                            while (read < contentLength)
                            {
                                int r = await stream.ReadAsync(bodyBytes, read, contentLength - read);
                                if (r == 0) break;
                                read += r;
                            }
                            string reqBody = System.Text.Encoding.UTF8.GetString(bodyBytes, 0, read);

                            JObject resp = new JObject
                            {
                                ["protocol_version"] = 1,
                                ["service_instance_id"] = _instanceId
                            };
                            int status = 200;

                            if (path == "/v1/health/live")
                            {
                                resp["live"] = true;
                                resp["state"] = "ready";
                            }
                            else if (path == "/v1/capabilities")
                            {
                                resp["state"] = "ready";
                                resp["kinds"] = new JObject();
                                resp["probe"] = new JObject();
                            }
                            else if (path == "/v1/jobs" && method == "POST")
                            {
                                status = 202;
                                JObject spec = JObject.Parse(reqBody);
                                // Maps are free text; this server cannot draw.
                                bool isMap = spec["json_schema"] == null || spec["json_schema"].Type == JTokenType.Null;
                                Assert.That((bool?)spec["streaming"] ?? false, Is.False);
                                if (!isMap) SchemaCalls++;

                                JObject payloadJson = isMap ? new JObject { ["map"] = "none" } : BuildMockStructuredPayload(SchemaCalls);
                                string jobId = Guid.NewGuid().ToString("D");
                                JObject snap = new JObject
                                {
                                    ["v"] = 1,
                                    ["protocol_version"] = 1,
                                    ["service_instance_id"] = _instanceId,
                                    ["job_id"] = jobId,
                                    ["session_id"] = JValue.CreateNull(),
                                    ["turn_id"] = JValue.CreateNull(),
                                    ["kind"] = "text",
                                    ["state"] = "succeeded",
                                    ["phase"] = "succeeded",
                                    ["revision"] = 2,
                                    ["host_pending"] = false,
                                    ["priority"] = "interactive", ["wait"] = JValue.CreateNull(), ["batch_id"] = JValue.CreateNull(), ["ref"] = JValue.CreateNull(), ["timing"] = new JObject { ["queued_ms"] = 0, ["started_ms"] = JValue.CreateNull(), ["ready_ms"] = 0, ["finished_ms"] = JValue.CreateNull() },
                                    ["selected_model"] = JValue.CreateNull(),
                                    ["error"] = JValue.CreateNull(),
                                    ["result"] = new JObject
                                    {
                                        ["text"] = payloadJson.ToString(Newtonsoft.Json.Formatting.None),
                                        ["calls"] = new JArray()
                                    }
                                };
                                lock (_jobs) _jobs[jobId] = snap;
                                resp = snap;
                            }
                            else if (path.StartsWith("/v1/jobs/"))
                            {
                                string jid = path.Substring("/v1/jobs/".Length);
                                lock (_jobs) resp = _jobs[jid];
                            }

                            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(resp.ToString(Newtonsoft.Json.Formatting.None));
                            string header = $"HTTP/1.1 {status} OK\r\nContent-Type: application/json\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
                            byte[] headerBytes = System.Text.Encoding.ASCII.GetBytes(header);
                            await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
                            await stream.WriteAsync(bytes, 0, bytes.Length);
                            await stream.FlushAsync();
                        }
                    }
                }
                catch (Exception) when (_cts.IsCancellationRequested) { }
            }

            private static JObject BuildMockStructuredPayload(int callNumber)
            {
                if (callNumber == 1)
                {
                    return new JObject
                    {
                        ["premise"] = "An Elder Wyrm has awakened beneath the brass guild-citadels, threatening to shatter the ancient dragon-forged truce.",
                        ["opening_area_brief"] = "A soot-streaked dragonforge stronghold perched on volcanic cliffs",
                        ["integrity_resource_name"] = "Hearthblood",
                        ["attributes"] = new JArray
                        {
                            new JObject { ["name"] = "Brawn", ["description"] = "Might of arm and endurance under dragonfire." },
                            new JObject { ["name"] = "Grace", ["description"] = "Sure-footed balance and swiftness." },
                            new JObject { ["name"] = "Lorecraft", ["description"] = "Knowledge of wyrm-tongues and brasswork." },
                            new JObject { ["name"] = "Sovereignty", ["description"] = "Commanding presence among guilds and drakes." }
                        },
                        ["skills"] = new JArray
                        {
                            new JObject { ["name"] = "Wyrmlance", ["category"] = "combat", ["attribute_index"] = 0, ["description"] = "Martial combat against beasts and knights." },
                            new JObject { ["name"] = "Guildcraft", ["category"] = "craft", ["attribute_index"] = 2, ["description"] = "Working brass valves, runes, and dragonscale." },
                            new JObject { ["name"] = "Oathspeech", ["category"] = "social", ["attribute_index"] = 3, ["description"] = "Binding parley with lords and wyrm-kin." },
                            new JObject { ["name"] = "Ash-Tracking", ["category"] = "investigate", ["attribute_index"] = 1, ["description"] = "Reading thermal vents, tracks, and ancient signs." }
                        }
                    };
                }

                bool isStart = callNumber == 2;
                return new JObject
                {
                    ["name"] = isStart ? "Cindervault Bastion" : "Obsidian Eyrie",
                    ["summary"] = isStart
                        ? "Great basalt arches ring with hammer-blows while tethered steam-bellows feed dragonfire furnaces."
                        : "Wind-scoured obsidian crags overlook nesting ledges warm with sulfur vents.",
                    ["npcs"] = new JArray
                    {
                        new JObject
                        {
                            ["name"] = isStart ? "Bram Ironbellow" : "Lyra Windscale",
                            ["role"] = isStart ? "Master Furnace-Wright" : "Eyrie Herald",
                            ["personality"] = "gruff, honorable",
                            ["goal"] = "Keep the great bellows from bursting before the wyrm parley",
                            ["humanoid"] = true
                        },
                        new JObject
                        {
                            ["name"] = isStart ? "Sylva Ashweaver" : "Oren Flint",
                            ["role"] = isStart ? "Dragon-Oath Chronicler" : "Cliff Scout",
                            ["personality"] = "shrewd, patient",
                            ["goal"] = "Decipher the scorched treaty tablets",
                            ["humanoid"] = true
                        }
                    },
                    ["threat"] = new JObject
                    {
                        ["name"] = isStart ? "Ashen Wyvern" : "Cinder Drake",
                        ["role"] = "Feral Cliff Predator",
                        ["goal"] = "Seize warmforge coal and drive travelers from the ledge",
                        ["humanoid"] = false
                    },
                    ["props"] = new JArray
                    {
                        new JObject
                        {
                            ["label"] = isStart ? "Runed Dragon Brazier" : "Scorched Oath Stele",
                            ["description"] = "Carved basalt stonework glowing with dormant draconic runes.",
                            ["interaction_hint"] = "Decipher the draconic runes",
                            ["difficulty"] = 10
                        },
                        new JObject
                        {
                            ["label"] = isStart ? "Brass Pressure Loom" : "Collapsed Chain Winch",
                            ["description"] = "Heavy riveted brass gearing straining under volcanic steam.",
                            ["interaction_hint"] = "Vent excess steam and mend the gears",
                            ["difficulty"] = 10
                        }
                    },
                    ["items"] = new JArray
                    {
                        new JObject
                        {
                            ["name"] = "Drakebone Hook",
                            ["description"] = "Heat-proofed drakebone tool granting leverage on forge and cliff work.",
                            ["consumable_heal"] = false,
                            ["size"] = "rod",
                            ["weight"] = "heavy"
                        },
                        new JObject
                        {
                            ["name"] = "Emberleaf Draught",
                            ["description"] = "Warm herbal infusion brewed over furnace coals to restore strength.",
                            ["consumable_heal"] = true,
                            ["size"] = "enormous",
                            ["weight"] = "light"
                        }
                    },
                    ["situation"] = new JObject
                    {
                        ["title"] = isStart ? "Pact of the Smoldering Roost" : "Wings Over the Eyrie",
                        ["description"] = "An Ashen Wyvern circles the straining furnaces while guildfolk argue whether to parley or strike.",
                        ["stakes"] = "If the furnaces fail or the roost erupts, the bastion loses its ancient pact."
                    }
                };
            }

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Stop();
            }
        }
    }
}
