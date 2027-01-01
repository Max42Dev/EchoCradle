using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Rpg;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    public sealed class SceneAssetTests
    {
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "EchoCradleSceneAssets-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            try { Directory.Delete(_tempDir, true); }
            catch (Exception) { }
        }

        internal static CampaignData Campaign(uint seed = 77u) =>
            new CampaignData { Seed = seed, WorldTheme = "Clockwork Marsh Kingdom", WorldStyleLong = "Green hills.", ArtStyle = "Cartoon, soft shapes, bright colours" };

        /// <summary>The waiting once went round forever in the main thread, and the host's game stood still.</summary>
        [Test]
        public void AFriendLeaves_WhileTheHostMakesAModel_TheMakingEnds()
        {
            var holder = new GameObject("library");
            try
            {
                var library = holder.AddComponent<SceneAssetLibrary>();
                var generator = new FakeGenerator { Block = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) };
                library.UseHost(generator, animated: false);
                library.BindWorld(WorldRepository.NewCopy("npc.1", _tempDir));
                AppearanceRequest look = SceneAppearance.ForCharacter(
                    new CharacterRecord { Id = "npc.1", Kind = EntityKind.Npc, Name = "Mira", Role = "Lantern Smith" }, Campaign());
                OneThread.Run(async () =>
                {
                    using (var gone = new CancellationTokenSource())
                    {
                        Task making = library.MakeForOthersAsync(new[] { look }, urgent: false, found: entry => { }, token: gone.Token);
                        await OneThread.Until(() => generator.Seeds.Count == 1, "the model is being made");
                        gone.Cancel();
                        await OneThread.Until(() => making.IsCompleted, "the making ended");
                        Assert.That(making.IsCanceled, Is.True, making.Exception?.ToString());
                    }
                });
            }
            finally { UnityEngine.Object.DestroyImmediate(holder); }
        }

        // ---------------- keys, seeds, prompts ----------------

        [Test]
        public void Subjects_SendObjectsToTheObjectPipeline_AndCharactersAndCreaturesAsLiving()
        {
            Assert.That(OrchestratorSceneAssetGenerator.SubjectOf(AppearanceKind.Object), Is.EqualTo(OrchestratorSubject.Object));
            Assert.That(OrchestratorSceneAssetGenerator.SubjectOf(AppearanceKind.Character), Is.EqualTo(OrchestratorSubject.Living));
            Assert.That(OrchestratorSceneAssetGenerator.SubjectOf(AppearanceKind.Creature), Is.EqualTo(OrchestratorSubject.Living));
            Assert.That(SceneAssetLibrary.ObjectMeshPipelines, Does.Contain("dust-research-v1-4b-q4km:cuda"));
            Assert.That(SceneAssetLibrary.LivingMeshPipelines, Does.Not.Contain("dust-research-v1-4b-q4km:cuda"));
        }

        [Test]
        public void Keys_And_Seeds_AreDeterministic_AndIgnoreUnstableFields()
        {
            var npc = new CharacterRecord { Id = "npc.1", Kind = EntityKind.Npc, Name = "Mira", Role = "Lantern Smith", Mood = "calm" };
            AppearanceRequest a = SceneAppearance.ForCharacter(npc, Campaign());
            npc.Mood = "furious";
            npc.Position = new Vec3Data(5f, 0f, 3f);
            AppearanceRequest b = SceneAppearance.ForCharacter(npc, Campaign());
            Assert.That(b.Key, Is.EqualTo(a.Key));
            Assert.That(b.Seed, Is.EqualTo(a.Seed));
            Assert.That(a.Key, Does.Match("^[0-9a-f]{64}$"));
            Assert.That(a.Seed, Is.Not.EqualTo(0u));
            Assert.That(a.Seed, Is.EqualTo(SceneAppearance.DeriveSeed(77u, a.Key)));

            AppearanceRequest otherCampaign = SceneAppearance.ForCharacter(npc, Campaign(78u));
            Assert.That(otherCampaign.Key, Is.Not.EqualTo(a.Key));
            Assert.That(otherCampaign.Seed, Is.Not.EqualTo(a.Seed));

            // Same normalized prompt, different kind => different key.
            Assert.That(SceneAppearance.ComputeKey("x", AppearanceKind.Object, 1u),
                Is.Not.EqualTo(SceneAppearance.ComputeKey("x", AppearanceKind.Character, 1u)));
            // Retry seeds are derived deterministically and differ per attempt.
            Assert.That(RegionAssetPreparer.AttemptSeed(a, 1), Is.EqualTo(a.Seed));
            Assert.That(RegionAssetPreparer.AttemptSeed(a, 2), Is.EqualTo(RegionAssetPreparer.AttemptSeed(a, 2)));
            Assert.That(RegionAssetPreparer.AttemptSeed(a, 2), Is.Not.EqualTo(RegionAssetPreparer.AttemptSeed(a, 3)));
        }

        [Test]
        public void Prompts_UseRecordAndTheme_WithKindSuffixes_AndNormalize()
        {
            var prop = new PropRecord { Id = "prop.chest", Label = "Wooden  Treasure\tChest", Description = "An iron-banded chest. It hums softly." };
            AppearanceRequest p = SceneAppearance.ForProp(prop, Campaign());
            Assert.That(p.Kind, Is.EqualTo(AppearanceKind.Object));
            Assert.That(p.Prompt, Does.StartWith("wooden treasure chest, an iron-banded chest, cartoon, soft shapes, bright colours,"));
            Assert.That(p.Prompt, Does.EndWith("one single wooden treasure chest, centered, plain white background, three-quarter view, game asset"));
            Assert.That(p.Prompt, Does.Not.Contain("hums"), "Only the first clause of the description is used.");
            Assert.That(p.NegativePrompt, Does.Contain("scenery").And.Contain("emblem"));
            Assert.That(p.Prompt, Does.Not.Contain("marsh").And.Not.Contain("hills"), "What exists in the world is not how it is drawn.");

            var monster = new CharacterRecord { Kind = EntityKind.Monster, IsHostile = true, Name = "Ash Wyrm", Role = "Cinder Beast" };
            AppearanceRequest m = SceneAppearance.ForCharacter(monster, Campaign());
            Assert.That(m.Kind, Is.EqualTo(AppearanceKind.Character));
            Assert.That(m.Prompt, Does.StartWith("ash wyrm, cinder beast"));
            Assert.That(m.Prompt, Does.EndWith("empty hands, front view, plain white background"));

            var npc = new CharacterRecord { Kind = EntityKind.Npc, Name = "Mira", Role = "Lantern Smith" };
            Assert.That(SceneAppearance.ForCharacter(npc, Campaign()).Prompt, Does.Not.Contain("mira"));
            npc.Look = "An old woman with grey hair in a blue coat";
            Assert.That(SceneAppearance.ForCharacter(npc, Campaign()).Prompt, Does.StartWith("lantern smith, an old woman with grey hair in a blue coat, cartoon"));
            Assert.That(ArtDirector.StyleOf(new CampaignData { WorldTheme = "Green hills" }), Is.EqualTo("natural colours"), "Never the world instead of the style.");

            AppearanceRequest thing = SceneAppearance.ForThing("Reed Clump ", "", Campaign());
            Assert.That(thing.Kind, Is.EqualTo(AppearanceKind.Object));
            Assert.That(thing.Key, Is.EqualTo(SceneAppearance.ForThing("reed clump", "", Campaign()).Key), "One model per name.");

            var longProp = new PropRecord { Label = "Obelisk", Description = new string('a', 30) + " " + new string('b', 300) };
            Assert.That(SceneAppearance.ForProp(longProp, Campaign()).Prompt.Length, Is.LessThan(400));
            Assert.That(SceneAppearance.NormalizePrompt("  Hello ,  World!  "), Is.EqualTo("hello, world"));
        }

        [Test]
        public void Pictures_AskForTheStandingPose_OnlyForCharactersThatAreRigged()
        {
            var npc = new CharacterRecord { Kind = EntityKind.Npc, Name = "Mira", Role = "Lantern Smith" };
            var beast = new CharacterRecord { Kind = EntityKind.Monster, IsHostile = true, Name = "Eel", Body = BodyShape.Creature };
            string Pose(AppearanceRequest request) =>
                (string)OrchestratorSceneAssetGenerator.PictureSpec(new SceneAssetJob(request, 7u, 1))["pose"];
            Assert.That(Pose(SceneAppearance.ForCharacter(npc, Campaign())), Is.EqualTo("standing"));
            Assert.That(Pose(SceneAppearance.ForCharacter(beast, Campaign())), Is.Null);
            Assert.That(Pose(SceneAppearance.ForProp(new PropRecord { Label = "Anvil" }, Campaign())), Is.Null);
        }

        [Test]
        public void RegionPlan_CoversEveryVisibleEntity_DedupesIdenticalAppearances()
        {
            var repo = new WorldRepository();
            repo.InitializeNew(Campaign(), WorldGenerationCoordinator.BuildFallbackManifest("Clockwork", 77u), _tempDir);
            var region = new RegionRecord { Id = "region.01", Name = "Crossroads" };
            region.Props.Add(new PropRecord { Id = "prop.a", Label = "Anvil" });
            region.Props.Add(new PropRecord { Id = "prop.b", Label = "Anvil" });
            region.Map = new GridMap();
            region.Map.Assets.Add(new MapAsset { Name = "Reed", Placed = 30 });
            region.Map.Assets.Add(new MapAsset { Name = "old well", Placed = 1 });
            region.Map.Assets.Add(new MapAsset { Name = "cart" }); // Never placed.
            region.Map.Assets.Add(new MapAsset { Name = "mill", IsBuilding = true, Placed = 1 }); // Built by code, no model.
            repo.Regions[region.Id] = region;
            repo.Regions["region.02"] = new RegionRecord { Id = "region.02", Props = { new PropRecord { Id = "prop.far", Label = "Far Tower" } } };
            repo.Campaign.CurrentRegionId = region.Id;
            repo.Characters["player.main"] = new CharacterRecord { Id = "player.main", Kind = EntityKind.Player, Role = "Artificer", RegionId = region.Id };
            repo.Characters["npc.1"] = new CharacterRecord { Id = "npc.1", Role = "Guard", RegionId = region.Id };
            repo.Characters["npc.down"] = new CharacterRecord { Id = "npc.down", Role = "Bandit", RegionId = region.Id, IsDefeated = true };
            repo.Characters["npc.away"] = new CharacterRecord { Id = "npc.away", Role = "Hermit", RegionId = "region.02" };
            repo.Items["item.1"] = new ItemRecord { Id = "item.1", Name = "Healing Draught", RegionId = region.Id };
            repo.Items["item.2"] = new ItemRecord { Id = "item.2", Name = "Healing Draught", RegionId = region.Id };
            repo.Items["item.owned"] = new ItemRecord { Id = "item.owned", Name = "Key", RegionId = region.Id, OwnerEntityId = "player.main" };

            RegionAppearancePlan plan = RegionAppearancePlan.Build(repo, region.Id);
            Assert.That(plan.EntityCount, Is.EqualTo(9)); // player, 2 npcs, 2 props, 2 items, 2 things
            Assert.That(plan.Unique.Count, Is.EqualTo(7)); // anvil x2 and draught x2 deduped
            Assert.That(plan.TryGet("npc.down", out _), Is.True, "Defeated characters reuse their mesh; no box.");
            Assert.That(plan.TryGet(RegionAppearancePlan.ThingId("Reed"), out _), Is.True);
            Assert.That(plan.TryGet("npc.away", out _), Is.False);
            Assert.That(plan.TryGet("item.owned", out _), Is.False);
            Assert.That(RegionAppearancePlan.Carried(repo).Unique, Is.Empty);
            repo.Campaign.PlayerEntityId = "player.main";
            repo.Player.InventoryItemIds.Add("item.owned");
            Assert.That(RegionAppearancePlan.Carried(repo).TryGet("item.owned", out _), Is.True, "models of carried things stay loaded");
            plan.TryGet("prop.a", out AppearanceRequest pa);
            plan.TryGet("prop.b", out AppearanceRequest pb);
            Assert.That(pa.Key, Is.EqualTo(pb.Key));
            Assert.That(RegionAppearancePlan.Build(repo, region.Id).Unique.Select(r => r.Key),
                Is.EqualTo(plan.Unique.Select(r => r.Key)), "Plan order is deterministic.");
        }

        // ---------------- store ----------------

        [Test]
        public void Store_RoundTrip_ContentAddressed_SharedBySnapshots_AndHashChecked()
        {
            string slot = Path.Combine(_tempDir, "slot");
            Directory.CreateDirectory(Path.Combine(slot, "snapshots", "20261129-r0002"));
            File.WriteAllText(Path.Combine(slot, "campaign.json"), "{}");
            AppearanceRequest request = SceneAppearance.ForProp(new PropRecord { Label = "Anvil" }, Campaign());
            byte[] glb = ContractGlb(request.Seed);
            var store = new SceneAssetStore(slot);
            store.Load();
            string sha = store.StoreReady(new SceneAssetIndexEntry
            {
                Key = request.Key, Kind = "Object", Prompt = request.Prompt, Seed = request.Seed, MeshPipelineId = "triposg:cuda"
            }, glb, new byte[] { 1, 2, 3 });
            Assert.That(sha, Is.EqualTo(SceneAppearance.Sha256Hex(glb)));
            Assert.That(File.Exists(store.GlbPath(sha)));

            // A snapshot folder resolves to the same per-story asset folder.
            var fromSnapshot = new SceneAssetStore(Path.Combine(slot, "snapshots", "20261129-r0002"));
            Assert.That(fromSnapshot.Folder, Is.EqualTo(store.Folder));
            fromSnapshot.Load();
            Assert.That(fromSnapshot.TryGet(request.Key, out SceneAssetIndexEntry entry), Is.True);
            Assert.That(entry.Status, Is.EqualTo(SceneAssetIndexEntry.StatusReady));
            Assert.That(entry.Sha256, Is.EqualTo(sha));
            Assert.That(entry.MeshPipelineId, Is.EqualTo("triposg:cuda"));
            Assert.That(fromSnapshot.ReadVerifiedGlb(sha), Is.EqualTo(glb));
            string index = File.ReadAllText(store.IndexPath);
            Assert.That(index, Does.Not.Contain("UnityEngine"));

            // Tampered bytes are refused.
            byte[] bad = (byte[])glb.Clone();
            bad[bad.Length - 1] ^= 0x20;
            File.WriteAllBytes(store.GlbPath(sha), bad);
            Assert.Throws<InvalidDataException>(() => fromSnapshot.ReadVerifiedGlb(sha));

            // A failure never overwrites a ready row.
            Assert.That(store.RecordFailure(request, "x"), Is.EqualTo(0));
            Assert.That(store.TryGet(request.Key, out SceneAssetIndexEntry still) && still.Status == SceneAssetIndexEntry.StatusReady);
        }

        [Test]
        public void Store_AnimationBelongsToItsStaticMesh_AndSurvivesReload()
        {
            string slot = Path.Combine(_tempDir, "slot-animation");
            var npc = new CharacterRecord { Name = "Mira", Role = "marsh keeper" };
            AppearanceRequest request = SceneAppearance.ForCharacter(npc, Campaign());
            byte[] glb = ContractGlb(request.Seed);
            byte[] animated = ContractGlb(request.Seed + 1);
            var store = new SceneAssetStore(slot);
            store.Load();
            string sha = store.StoreReady(new SceneAssetIndexEntry
            {
                Key = request.Key, Kind = "Character", Prompt = request.Prompt, Seed = request.Seed
            }, glb, null);

            // A result for a mesh that was regenerated meanwhile is dropped.
            Assert.That(store.StoreAnimation(request.Key, new string('a', 64), animated, "unirig-retarget:cuda", 1), Is.False);
            Assert.That(store.RecordAnimationFailure(request.Key, new string('a', 64), "stale"), Is.EqualTo(0));

            Assert.That(store.RecordAnimationFailure(request.Key, sha, "rig failed"), Is.EqualTo(1));
            Assert.That(store.StoreAnimation(request.Key, sha, animated, "unirig-retarget:cuda", 240), Is.True);
            var reloaded = new SceneAssetStore(slot);
            reloaded.Load();
            Assert.That(reloaded.TryGet(request.Key, out SceneAssetIndexEntry entry), Is.True);
            Assert.That(entry.IsAnimated);
            Assert.That(entry.Sha256, Is.EqualTo(sha), "the static mesh stays the row's mesh");
            Assert.That(entry.AnimatedSha256, Is.EqualTo(SceneAppearance.Sha256Hex(animated)));
            Assert.That(entry.AnimationPipelineId, Is.EqualTo("unirig-retarget:cuda"));
            Assert.That(entry.AnimationAttempts, Is.EqualTo(2));
            Assert.That(entry.AnimationError, Is.Empty);
            Assert.That(reloaded.ReadVerifiedGlb(entry.AnimatedSha256), Is.EqualTo(animated));

            // An animation that no longer imports is dropped; the character stays static.
            reloaded.RecordAnimationFailure(request.Key, sha, "import: broken");
            Assert.That(reloaded.TryGet(request.Key, out SceneAssetIndexEntry dropped) && !dropped.IsAnimated);

            // Regenerating the static mesh starts without an animation.
            store.StoreReady(new SceneAssetIndexEntry { Key = request.Key, Kind = "Character", Seed = request.Seed }, ContractGlb(9u), null);
            Assert.That(store.TryGet(request.Key, out SceneAssetIndexEntry fresh) && !fresh.IsAnimated && fresh.AnimationAttempts == 0);
        }

        // ---------------- validator ----------------

        [Test]
        public void Validator_AcceptsContractMesh_RejectsPlaceholderAndSeedMismatch()
        {
            SceneMeshProvenance prov = SceneMeshValidator.Validate(ContractGlb(5u), 5u);
            Assert.That(prov.PipelineId, Is.EqualTo("triposg:cuda"));
            Assert.Throws<InvalidDataException>(() => SceneMeshValidator.Validate(ContractGlb(5u), 6u));
            Assert.Throws<InvalidDataException>(() => SceneMeshValidator.Validate(Glb(new JObject
            {
                ["asset"] = new JObject { ["version"] = "2.0", ["generator"] = "EchoCradle PlaceholderBox seed=5" },
                ["meshes"] = new JArray(new JObject { ["primitives"] = new JArray() })
            }), null));
            Assert.Throws<InvalidDataException>(() => SceneMeshValidator.Validate(ContractGlb(5u, "placeholder-box:cpu"), 5u));
            byte[] truncated = ContractGlb(5u).Take(30).ToArray();
            Assert.Throws<InvalidDataException>(() => SceneMeshValidator.Validate(truncated, null));
        }

        // ---------------- preparer ----------------

        /// <summary>Runs each graph's jobs in order; Behaviour(n, seed) makes the nth job's result.</summary>
        internal sealed class FakeGenerator : ISceneAssetGenerator
        {
            public readonly List<uint> Seeds = new List<uint>();
            public readonly List<int> RoundSizes = new List<int>();
            public Func<int, uint, GeneratedSceneAsset> Behaviour;
            public Exception GraphError;
            public int Released;
            public TaskCompletionSource<bool> Block;

            /// <summary>When set, used instead of <see cref="Behaviour"/> and sees the whole job.</summary>
            public Func<SceneAssetJob, GeneratedSceneAsset> JobBehaviour;
            public readonly List<SceneAssetJob> Jobs = new List<SceneAssetJob>();

            public async Task GenerateAsync(IReadOnlyList<SceneAssetJob> jobs, Func<SceneAssetOutcome, Task<bool>> onOutcome,
                Action<SceneGraphProgress> onProgress, Func<double> clock, CancellationToken token)
            {
                RoundSizes.Add(jobs.Count);
                if (GraphError != null) throw GraphError;
                foreach (SceneAssetJob job in jobs)
                {
                    Jobs.Add(job);
                    Seeds.Add(job.Seed);
                    if (JobBehaviour != null)
                    {
                        await Task.Yield();
                        GeneratedSceneAsset produced;
                        try { produced = JobBehaviour(job); }
                        catch (Exception error) { if (!await onOutcome(new SceneAssetOutcome(job, null, error))) return; continue; }
                        if (!await onOutcome(new SceneAssetOutcome(job, produced, null))) return;
                        continue;
                    }
                    onProgress(new SceneGraphProgress { Current = job, Step = "3D model", CurrentStartedAt = clock() });
                    if (Block != null)
                    {
                        using (token.Register(() => Block.TrySetCanceled()))
                            await Block.Task;
                    }
                    await Task.Yield();
                    SceneAssetOutcome outcome;
                    try { outcome = new SceneAssetOutcome(job, Behaviour(Seeds.Count, job.Seed), null); }
                    catch (Exception error) { outcome = new SceneAssetOutcome(job, null, error); }
                    if (!await onOutcome(outcome)) return;
                }
            }

            public Task ReleaseAsync(GeneratedSceneAsset asset)
            {
                Released++;
                return Task.CompletedTask;
            }

            public readonly List<OrchestratorPriority> Raised = new List<OrchestratorPriority>();

            public Task RaisePriorityAsync(OrchestratorPriority priority, CancellationToken token)
            {
                lock (Raised) Raised.Add(priority);
                return Task.CompletedTask;
            }
        }

        internal static GeneratedSceneAsset Asset(byte[] glb)
        {
            var a = new GeneratedSceneAsset { Glb = glb, Png = new byte[] { 9 }, ImagePipelineId = "dreamshaper-8:cuda" };
            a.ArtifactIds.Add("a");
            return a;
        }

        private SceneAssetStore NewStore()
        {
            var store = new SceneAssetStore(Path.Combine(_tempDir, "slot-" + Guid.NewGuid().ToString("N")));
            store.Load();
            return store;
        }

        internal static List<AppearanceRequest> Requests(params string[] labels) =>
            labels.Select(l => SceneAppearance.ForProp(new PropRecord { Label = l }, Campaign())).ToList();

        [Test]
        public async Task Preparer_StoredAssetsAreReused_WithoutRegeneration()
        {
            SceneAssetStore store = NewStore();
            List<AppearanceRequest> requests = Requests("Anvil", "Barrel");
            var gen = new FakeGenerator { Behaviour = (n, seed) => Asset(ContractGlb(seed)) };
            var first = new RegionAssetPreparer(store, gen, "");
            PreparationResult r1 = await first.PrepareAsync(requests, CancellationToken.None);
            Assert.That(r1.Ok, Is.True);
            Assert.That(r1.Timings.Count, Is.EqualTo(2));
            Assert.That(gen.Released, Is.EqualTo(2), "Artifacts are released after storing.");

            var reloaded = new SceneAssetStore(Path.GetDirectoryName(Path.GetDirectoryName(store.Folder)));
            reloaded.Load();
            var gen2 = new FakeGenerator { Behaviour = (n, seed) => throw new InvalidOperationException("must not run") };
            var second = new RegionAssetPreparer(reloaded, gen2, "");
            PreparationResult r2 = await second.PrepareAsync(requests, CancellationToken.None);
            Assert.That(r2.Ok, Is.True);
            Assert.That(r2.Cached, Is.EqualTo(2));
            Assert.That(gen2.Seeds, Is.Empty);
            Assert.That(second.GenerationsStarted, Is.EqualTo(0));

            // Offline (no generator) with everything stored still prepares.
            PreparationResult offline = await new RegionAssetPreparer(reloaded, null, "offline").PrepareAsync(requests, CancellationToken.None);
            Assert.That(offline.Ok, Is.True);
        }

        [Test]
        public async Task BodyShape_PicksToolchain_HumanoidsAnimate_CreaturesAndObjectsDoNot()
        {
            CharacterRecord Make(EntityKind kind, BodyShape body, string role) =>
                new CharacterRecord { Kind = kind, Body = body, Name = "N", Role = role, IsHostile = kind == EntityKind.Monster };
            AppearanceRequest humanNpc = SceneAppearance.ForCharacter(Make(EntityKind.Npc, BodyShape.Humanoid, "lantern smith"), Campaign());
            AppearanceRequest humanMonster = SceneAppearance.ForCharacter(Make(EntityKind.Monster, BodyShape.Humanoid, "bandit"), Campaign());
            AppearanceRequest creatureNpc = SceneAppearance.ForCharacter(Make(EntityKind.Npc, BodyShape.Creature, "talking toad"), Campaign());
            AppearanceRequest creatureMonster = SceneAppearance.ForCharacter(Make(EntityKind.Monster, BodyShape.Creature, "rust serpent"), Campaign());
            AppearanceRequest player = SceneAppearance.ForCharacter(Make(EntityKind.Player, BodyShape.Creature, "tinkerer"), Campaign());
            AppearanceRequest prop = Requests("Anvil")[0];

            Assert.That(new[] { humanNpc, humanMonster, player }.All(r => r.Kind == AppearanceKind.Character), "the player is always humanoid");
            Assert.That(new[] { creatureNpc, creatureMonster }.All(r => r.Kind == AppearanceKind.Creature));
            Assert.That(creatureMonster.Prompt, Does.Contain("creature").And.Not.Contain("standing"));
            Assert.That(creatureMonster.NegativePrompt, Does.Contain("humanoid"));
            Assert.That(humanMonster.Prompt, Does.EndWith("empty hands, front view, plain white background"));
            Assert.That(creatureMonster.Key, Is.Not.EqualTo(SceneAppearance.ForCharacter(
                Make(EntityKind.Monster, BodyShape.Humanoid, "rust serpent"), Campaign()).Key), "the body shape is part of the key");

            // Only humanoids get the animation step; creatures and objects are static.
            var gen = new FakeGenerator { JobBehaviour = job => Asset(ContractGlb(job.Seed)) };
            var preparer = new RegionAssetPreparer(NewStore(), gen, "") { AnimateCharacters = true };
            Assert.That(preparer.NeedsAnimation(humanNpc) && preparer.NeedsAnimation(humanMonster));
            Assert.That(preparer.NeedsAnimation(creatureNpc) || preparer.NeedsAnimation(creatureMonster) || preparer.NeedsAnimation(prop), Is.False);
            PreparationResult result = await preparer.PrepareAsync(new[] { creatureMonster, prop }, CancellationToken.None);
            Assert.That(result.Ok && gen.Jobs.All(j => !j.Animate));

            // A creature is fitted into its footprint like an object, not scaled to a standing height.
            var bounds = new Bounds(new Vector3(0f, 0.25f, 0f), new Vector3(2f, 0.5f, 1f));
            var footprint = new Vector3(1.15f, 1.55f, 1.15f);
            SceneAssetPlacement creature = SceneAssetFit.Compute(footprint, bounds, AppearanceKind.Creature, Quaternion.identity);
            Assert.That(creature.FittedBounds.size.x, Is.LessThanOrEqualTo(footprint.x + 1e-4f));
        }

        private static AppearanceRequest CharacterRequest(string role) =>
            SceneAppearance.ForCharacter(new CharacterRecord { Kind = EntityKind.Npc, Name = "Mira", Role = role }, Campaign());

        private static readonly byte[] AnimatedBytes = { 7, 7, 7 };

        [Test]
        public async Task Preparer_CharacterIsReadyOnlyWithItsAnimation_ObjectsNeedNone()
        {
            SceneAssetStore store = NewStore();
            AppearanceRequest character = CharacterRequest("marsh keeper");
            AppearanceRequest prop = Requests("Anvil")[0];
            var gen = new FakeGenerator
            {
                JobBehaviour = job =>
                {
                    GeneratedSceneAsset a = Asset(ContractGlb(job.Seed));
                    if (job.Animate) a.AnimatedGlb = AnimatedBytes;
                    return a;
                }
            };
            var animatedImports = new List<byte[]>();
            var preparer = new RegionAssetPreparer(store, gen, "",
                acceptAnimated: (request, glb, token) => { animatedImports.Add(glb); return Task.CompletedTask; })
            {
                AnimateCharacters = true, AnimationPipelineId = "unirig-retarget:cuda"
            };
            PreparationResult result = await preparer.PrepareAsync(new[] { character, prop }, CancellationToken.None);
            Assert.That(result.Ok, Is.True, result.Failure?.Error);
            Assert.That(gen.Jobs.Count, Is.EqualTo(2), "one graph job per appearance");
            Assert.That(gen.Jobs.Find(j => j.Request == character).Animate, Is.True);
            Assert.That(gen.Jobs.Find(j => j.Request == prop).Animate, Is.False);
            Assert.That(animatedImports.Count, Is.EqualTo(1), "the animated model is trial-imported");
            Assert.That(store.TryGet(character.Key, out SceneAssetIndexEntry entry) && entry.IsAnimated);
            Assert.That(entry.AnimationPipelineId, Is.EqualTo("unirig-retarget:cuda"));
            Assert.That(store.ReadVerifiedGlb(entry.AnimatedSha256), Is.EqualTo(AnimatedBytes));
            Assert.That(store.TryGet(prop.Key, out SceneAssetIndexEntry propEntry) && !propEntry.IsAnimated);
        }

        [Test]
        public async Task Preparer_FailedAnimationRetriesAloneThenStaysStatic()
        {
            SceneAssetStore store = NewStore();
            AppearanceRequest serpent = CharacterRequest("rust serpent");
            var gen = new FakeGenerator
            {
                JobBehaviour = job =>
                {
                    GeneratedSceneAsset a = job.AnimateOnly ? new GeneratedSceneAsset() : Asset(ContractGlb(job.Seed));
                    a.AnimationError = NewOrchestratorException("HOST_FAILED"); // the rig cannot map this body
                    return a;
                }
            };
            var preparer = new RegionAssetPreparer(store, gen, "") { AnimateCharacters = true };
            PreparationResult result = await preparer.PrepareAsync(new[] { serpent }, CancellationToken.None);

            Assert.That(result.Ok, Is.True, "a body that never animates must not block the region");
            Assert.That(gen.Jobs.Count, Is.EqualTo(2));
            Assert.That(gen.Jobs[0].AnimateOnly, Is.False);
            Assert.That(gen.Jobs[1].AnimateOnly, Is.True, "the retry animates the stored mesh, it does not regenerate it");
            Assert.That(store.TryGet(serpent.Key, out SceneAssetIndexEntry entry), Is.True);
            Assert.That(gen.Jobs[1].InputSha256, Is.EqualTo(entry.Sha256));
            Assert.That(gen.Jobs[1].Seed, Is.Not.EqualTo(gen.Jobs[0].Seed), "the retry uses the next animation seed");
            Assert.That(entry.IsAnimated, Is.False);
            Assert.That(entry.AnimationAttempts, Is.EqualTo(RegionAssetPreparer.MaxAnimationAttempts));
            Assert.That(RegionAssetPreparer.AnimationSettled(entry), Is.True);

            // Settled: the next preparation reuses it without any job.
            var again = new FakeGenerator { JobBehaviour = job => throw new InvalidOperationException("must not run") };
            PreparationResult second = await new RegionAssetPreparer(store, again, "") { AnimateCharacters = true }
                .PrepareAsync(new[] { serpent }, CancellationToken.None);
            Assert.That(second.Ok && second.Cached == 1 && again.Jobs.Count == 0);
        }

        [Test]
        public async Task Preparer_StoredStaticCharacterOnlyGetsAnimated_AndAnimationOffNeedsNone()
        {
            SceneAssetStore store = NewStore();
            AppearanceRequest character = CharacterRequest("fungal scout");
            var staticOnly = new FakeGenerator { JobBehaviour = job => Asset(ContractGlb(job.Seed)) };
            PreparationResult first = await new RegionAssetPreparer(store, staticOnly, "").PrepareAsync(new[] { character }, CancellationToken.None);
            Assert.That(first.Ok && staticOnly.Jobs.Count == 1 && !staticOnly.Jobs[0].Animate, "animation off: static characters");
            Assert.That(store.TryGet(character.Key, out SceneAssetIndexEntry before) && !before.IsAnimated);

            var gen = new FakeGenerator
            {
                JobBehaviour = job =>
                {
                    Assert.That(job.AnimateOnly, Is.True, "the stored mesh is not generated again");
                    return new GeneratedSceneAsset { AnimatedGlb = AnimatedBytes, AnimationSeconds = 270 };
                }
            };
            PreparationResult result = await new RegionAssetPreparer(store, gen, "") { AnimateCharacters = true }
                .PrepareAsync(new[] { character }, CancellationToken.None);
            Assert.That(result.Ok, Is.True, result.Failure?.Error);
            Assert.That(gen.Jobs.Count, Is.EqualTo(1));
            Assert.That(gen.Jobs[0].InputGlb, Is.EqualTo(store.ReadVerifiedGlb(before.Sha256)));
            Assert.That(store.TryGet(character.Key, out SceneAssetIndexEntry after) && after.IsAnimated && after.Sha256 == before.Sha256);
            Assert.That(after.AnimationSeconds, Is.EqualTo(270));
        }

        [Test]
        public async Task Preparer_UnusableOutput_RetriesWithDeterministicDerivedSeeds()
        {
            SceneAssetStore store = NewStore();
            AppearanceRequest request = Requests("Lantern")[0];
            // Attempt 1: placeholder (no contract); attempt 2: worker failure; attempt 3: ok.
            var gen = new FakeGenerator
            {
                Behaviour = (n, seed) =>
                {
                    if (n == 1) return Asset(Glb(new JObject { ["asset"] = new JObject { ["version"] = "2.0" } }));
                    if (n == 2) throw NewOrchestratorException("HOST_FAILED");
                    return Asset(ContractGlb(seed));
                }
            };
            PreparationResult result = await new RegionAssetPreparer(store, gen, "").PrepareAsync(new[] { request }, CancellationToken.None);
            Assert.That(result.Ok, Is.True);
            Assert.That(gen.Seeds, Is.EqualTo(new[]
            {
                RegionAssetPreparer.AttemptSeed(request, 1), RegionAssetPreparer.AttemptSeed(request, 2),
                RegionAssetPreparer.AttemptSeed(request, 3)
            }));
            Assert.That(result.Timings[0].SeedAttempts, Is.EqualTo(3));
            store.TryGet(request.Key, out SceneAssetIndexEntry entry);
            Assert.That(entry.Status, Is.EqualTo(SceneAssetIndexEntry.StatusReady));
            Assert.That(entry.Seed, Is.EqualTo(RegionAssetPreparer.AttemptSeed(request, 3)), "The seed actually used is recorded.");
            Assert.That(result.AttemptLog.Count(l => l.StartsWith("failed")), Is.EqualTo(2));
        }

        [Test]
        public async Task Preparer_ResourceRefusal_WaitsAndRetriesSameSeed_EnvironmentErrorStops()
        {
            SceneAssetStore store = NewStore();
            AppearanceRequest request = Requests("Barrel")[0];
            var waits = new List<TimeSpan>();
            var gen = new FakeGenerator
            {
                Behaviour = (n, seed) => n <= 2 ? throw NewOrchestratorException("INSUFFICIENT_RESOURCES") : Asset(ContractGlb(seed))
            };
            var preparer = new RegionAssetPreparer(store, gen, "", delay: (span, token) => { waits.Add(span); return Task.CompletedTask; });
            PreparationResult ok = await preparer.PrepareAsync(new[] { request }, CancellationToken.None);
            Assert.That(ok.Ok, Is.True);
            Assert.That(gen.Seeds.Distinct().Count(), Is.EqualTo(1), "Transient refusals keep the same seed.");
            Assert.That(waits, Is.EqualTo(new[] { TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30) }));

            var envGen = new FakeGenerator { Behaviour = (n, seed) => throw NewOrchestratorException("TRANSPORT_ERROR") };
            AppearanceRequest other = Requests("Crate")[0];
            PreparationResult env = await new RegionAssetPreparer(NewStore(), envGen, "").PrepareAsync(new[] { other }, CancellationToken.None);
            Assert.That(env.Ok, Is.False);
            Assert.That(env.Failure.Error, Does.Contain("TRANSPORT_ERROR"));
            Assert.That(envGen.Seeds.Count, Is.EqualTo(1), "Environment problems stop immediately.");

            PreparationResult unavailable = await new RegionAssetPreparer(NewStore(), null, "No orchestrator").PrepareAsync(new[] { other }, CancellationToken.None);
            Assert.That(unavailable.Ok, Is.False);
            Assert.That(unavailable.Failure.Error, Is.EqualTo("No orchestrator"));

            Assert.That(RegionAssetPreparer.Classify(new IOException("disk full")), Is.EqualTo(AttemptFailureKind.Environment));
            Assert.That(RegionAssetPreparer.Classify(new InvalidDataException("bad")), Is.EqualTo(AttemptFailureKind.Content));
        }

        [Test]
        public async Task Preparer_SubmitsOneGraphPerRound_AndRetriesOnlyFailuresWithTheNextSeed()
        {
            SceneAssetStore store = NewStore();
            List<AppearanceRequest> requests = Requests("Anvil", "Barrel", "Crate");
            // The second job of the first graph produces an unusable result.
            var gen = new FakeGenerator
            {
                Behaviour = (n, seed) => n == 2 ? throw NewOrchestratorException("HOST_FAILED") : Asset(ContractGlb(seed))
            };
            var preparer = new RegionAssetPreparer(store, gen, "");
            PreparationResult result = await preparer.PrepareAsync(requests, CancellationToken.None);
            Assert.That(result.Ok, Is.True);
            Assert.That(gen.RoundSizes, Is.EqualTo(new[] { 3, 1 }), "All missing assets go in one graph; only the failure is resubmitted.");
            Assert.That(gen.Seeds[3], Is.EqualTo(RegionAssetPreparer.AttemptSeed(requests[1], 2)));
            Assert.That(result.Timings.Select(t => t.Name), Is.EquivalentTo(requests.Select(r => r.DisplayName)));
            Assert.That(preparer.Status.Generated, Is.EqualTo(3));
            Assert.That(preparer.Status.CurrentName, Is.Empty);
            Assert.That(preparer.GenerationsStarted, Is.EqualTo(4));
        }

        [Test]
        public async Task Preparer_GraphRefusal_WaitsAndResubmits_EnvironmentStops()
        {
            var waits = new List<TimeSpan>();
            var gen = new FakeGenerator { GraphError = NewOrchestratorException("RESOURCE_BUSY"), Behaviour = (n, seed) => Asset(ContractGlb(seed)) };
            var preparer = new RegionAssetPreparer(NewStore(), gen, "", delay: (span, token) =>
            {
                waits.Add(span);
                gen.GraphError = null;
                return Task.CompletedTask;
            });
            Assert.That(RegionAssetPreparer.Classify(NewOrchestratorException("RESOURCE_BUSY")), Is.EqualTo(AttemptFailureKind.Transient));
            PreparationResult ok = await preparer.PrepareAsync(Requests("Anvil", "Barrel"), CancellationToken.None);
            Assert.That(ok.Ok, Is.True);
            Assert.That(waits, Is.EqualTo(new[] { TimeSpan.FromSeconds(15) }));
            Assert.That(gen.RoundSizes, Is.EqualTo(new[] { 2, 2 }));

            var broken = new FakeGenerator { GraphError = NewOrchestratorException("TRANSPORT_ERROR") };
            PreparationResult env = await new RegionAssetPreparer(NewStore(), broken, "").PrepareAsync(Requests("Crate"), CancellationToken.None);
            Assert.That(env.Ok, Is.False);
            Assert.That(env.Failure.Error, Does.Contain("TRANSPORT_ERROR"));
        }

        [Test]
        public async Task Preparer_PersistentWorkerFailure_IsBounded()
        {
            var gen = new FakeGenerator { Behaviour = (n, seed) => throw NewOrchestratorException("HOST_FAILED") };
            PreparationResult result = await new RegionAssetPreparer(NewStore(), gen, "").PrepareAsync(Requests("Idol"), CancellationToken.None);
            Assert.That(result.Ok, Is.False);
            Assert.That(gen.Seeds.Count, Is.EqualTo(RegionAssetPreparer.MaxSeedAttempts));
            Assert.That(result.Failure.Error, Does.Contain("HOST_FAILED"));
        }

        [Test]
        public async Task Preparer_Cancellation_StoresNothing_AndRaisesCancellation()
        {
            SceneAssetStore store = NewStore();
            AppearanceRequest request = Requests("Throne")[0];
            var gen = new FakeGenerator { Block = new TaskCompletionSource<bool>(), Behaviour = (n, seed) => Asset(ContractGlb(seed)) };
            using (var cts = new CancellationTokenSource())
            {
                Task<PreparationResult> run = new RegionAssetPreparer(store, gen, "").PrepareAsync(new[] { request }, cts.Token);
                while (gen.Seeds.Count == 0) await Task.Delay(5);
                cts.Cancel();
                Assert.That(async () => await run, Throws.InstanceOf<OperationCanceledException>());
            }
            Assert.That(store.TryGet(request.Key, out _), Is.False, "A cancelled (stale) generation publishes nothing.");
        }

        [Test]
        public async Task Preparer_RejectedTrialImport_HealsWithNextSeed_AndRetryContinuesAfterKnownBadSeeds()
        {
            SceneAssetStore store = NewStore();
            AppearanceRequest request = Requests("Bell")[0];
            var gen = new FakeGenerator { Behaviour = (n, seed) => Asset(ContractGlb(seed)) };
            int accepts = 0;
            var preparer = new RegionAssetPreparer(store, gen, "", accept: (r, glb, token) =>
            {
                accepts++;
                if (accepts == 1) throw new InvalidDataException("flat mesh");
                return Task.CompletedTask;
            });
            PreparationResult result = await preparer.PrepareAsync(new[] { request }, CancellationToken.None);
            Assert.That(result.Ok, Is.True);
            Assert.That(gen.Seeds, Is.EqualTo(new[] { RegionAssetPreparer.AttemptSeed(request, 1), RegionAssetPreparer.AttemptSeed(request, 2) }));

            // Persisted content failures move the start of the seed sequence (Retry / restart).
            SceneAssetStore other = NewStore();
            AppearanceRequest second = Requests("Gong")[0];
            other.RecordFailure(second, "attempt 1");
            other.RecordFailure(second, "attempt 2");
            var gen2 = new FakeGenerator { Behaviour = (n, seed) => Asset(ContractGlb(seed)) };
            Assert.That((await new RegionAssetPreparer(other, gen2, "").PrepareAsync(new[] { second }, CancellationToken.None)).Ok);
            Assert.That(gen2.Seeds, Is.EqualTo(new[] { RegionAssetPreparer.AttemptSeed(second, 3) }));
        }

        [Test]
        public void Store_RewritesSameLengthCorruptFile_OnRegeneration()
        {
            SceneAssetStore store = NewStore();
            AppearanceRequest request = Requests("Anvil")[0];
            byte[] glb = ContractGlb(request.Seed);
            string sha = store.StoreReady(new SceneAssetIndexEntry { Key = request.Key }, glb, null);
            byte[] bad = (byte[])glb.Clone();
            bad[bad.Length - 1] ^= 0x20;
            File.WriteAllBytes(store.GlbPath(sha), bad);
            store.StoreReady(new SceneAssetIndexEntry { Key = request.Key }, glb, null);
            Assert.That(store.ReadVerifiedGlb(sha), Is.EqualTo(glb));
        }

        // ---------------- fit ----------------

        [Test]
        public void Fit_Object_InsideBox_BaseOnGround_Centred_AfterYaw180()
        {
            var bounds = new Bounds(new Vector3(0.1f, 0.35f, -0.05f), new Vector3(1f, 0.7f, 0.6f));
            SceneAssetPlacement p = SceneAssetFit.Compute(new Vector3(1.7f, 1.5f, 1.7f), bounds, AppearanceKind.Object,
                Quaternion.Euler(0f, 180f, 0f));
            Assert.That(p.Scale, Is.EqualTo(1.7f).Within(1e-4f));
            Vector3 min = p.LocalPosition + p.LocalRotation * (bounds.min * p.Scale);
            Vector3 max = p.LocalPosition + p.LocalRotation * (bounds.max * p.Scale);
            Assert.That(Mathf.Min(min.y, max.y), Is.EqualTo(0f).Within(1e-4f));
            Assert.That((min.x + max.x) * 0.5f, Is.EqualTo(0f).Within(1e-4f));
            Assert.That((min.z + max.z) * 0.5f, Is.EqualTo(0f).Within(1e-4f));
            Assert.That(p.FittedBounds.size.x, Is.LessThanOrEqualTo(1.7f + 1e-4f));
            Assert.That(p.FittedBounds.min.y, Is.EqualTo(0f).Within(1e-4f));
        }

        [Test]
        public void Fit_Character_ByHeight_WithWidthCap_AndLyingRotation_AndRejectsBadBounds()
        {
            var tall = new Bounds(new Vector3(0f, 0.5f, 0f), new Vector3(0.4f, 1f, 0.3f));
            SceneAssetPlacement p = SceneAssetFit.Compute(new Vector3(0.85f, 1.8f, 0.7f), tall, AppearanceKind.Character, Quaternion.identity);
            Assert.That(p.Scale, Is.EqualTo(1.8f).Within(1e-4f));
            Assert.That(p.FittedBounds.size.y, Is.EqualTo(1.8f).Within(1e-4f));

            var wide = new Bounds(new Vector3(0f, 0.25f, 0f), new Vector3(1f, 0.5f, 0.4f));
            SceneAssetPlacement w = SceneAssetFit.Compute(new Vector3(1.15f, 1.55f, 1.15f), wide, AppearanceKind.Character, Quaternion.identity);
            Assert.That(w.Scale, Is.EqualTo(SceneAssetFit.CharacterWidthAllowance * 1.15f).Within(1e-4f), "Width cap beats height fit.");

            Quaternion lying = Quaternion.Euler(0f, 180f, 0f) * Quaternion.Euler(-90f, 0f, 0f);
            SceneAssetPlacement down = SceneAssetFit.Compute(new Vector3(0.9f, 0.5f, 1.9f), tall, AppearanceKind.Object, lying);
            Assert.That(down.FittedBounds.size.z, Is.GreaterThan(down.FittedBounds.size.y), "Lying character is long on Z.");
            Assert.That(down.FittedBounds.min.y, Is.EqualTo(0f).Within(1e-4f));

            Assert.Throws<InvalidDataException>(() => SceneAssetFit.Compute(Vector3.one,
                new Bounds(Vector3.zero, Vector3.zero), AppearanceKind.Object, Quaternion.identity));
            Assert.Throws<InvalidDataException>(() => SceneAssetFit.Compute(Vector3.one,
                new Bounds(Vector3.zero, new Vector3(float.NaN, 1f, 1f)), AppearanceKind.Object, Quaternion.identity));
        }

        // ---------------- helpers ----------------

        internal static OrchestratorException NewOrchestratorException(string code)
        {
            ConstructorInfo ctor = typeof(OrchestratorException).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
                .First(c => c.GetParameters().Length > 0 && c.GetParameters()[0].ParameterType == typeof(string));
            object[] args = ctor.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray();
            args[0] = code;
            return (OrchestratorException)ctor.Invoke(args);
        }

        internal static byte[] ContractGlb(uint seed, string pipeline = "triposg:cuda") => Glb(new JObject
        {
            ["asset"] = new JObject
            {
                ["version"] = "2.0",
                ["generator"] = "EchoCradle mesh_contract",
                ["extras"] = new JObject
                {
                    ["contract"] = SceneMeshValidator.Contract,
                    ["backend"] = "triposg",
                    ["pipeline_id"] = pipeline,
                    ["model_revision"] = "abc",
                    ["source_revision"] = "def",
                    ["seed"] = seed,
                    ["settings"] = new JObject()
                }
            },
            ["meshes"] = new JArray(new JObject { ["primitives"] = new JArray() })
        });

        internal static byte[] Glb(JObject doc)
        {
            byte[] json = Encoding.UTF8.GetBytes(doc.ToString(Newtonsoft.Json.Formatting.None));
            int padded = (json.Length + 3) / 4 * 4;
            var bytes = new byte[20 + padded];
            void U32(int at, uint v) { bytes[at] = (byte)v; bytes[at + 1] = (byte)(v >> 8); bytes[at + 2] = (byte)(v >> 16); bytes[at + 3] = (byte)(v >> 24); }
            U32(0, 0x46546c67);
            U32(4, 2);
            U32(8, (uint)bytes.Length);
            U32(12, (uint)padded);
            U32(16, 0x4e4f534a);
            Buffer.BlockCopy(json, 0, bytes, 20, json.Length);
            for (int i = 20 + json.Length; i < bytes.Length; i++) bytes[i] = 0x20;
            return bytes;
        }
    }
}
