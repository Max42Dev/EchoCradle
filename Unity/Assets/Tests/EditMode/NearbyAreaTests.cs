using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using EchoCradle.Rpg;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace EchoCradle.Tests
{
    /// <summary>
    /// Background preparation of the areas behind the current region's exits: which exits,
    /// pre-authored regions hidden until visited, travel hand-off (priority raise, no duplicate
    /// work), cancellation, and no concurrent generation of the same appearance.
    /// </summary>
    public sealed class NearbyAreaTests
    {
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "EchoCradleNearby-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        [TearDown]
        public void TearDown()
        {
            try { Directory.Delete(_tempDir, true); }
            catch (Exception) { }
        }

        private static async Task Until(Func<bool> condition, string what, int timeoutMs = 5000)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!condition())
            {
                if (clock.ElapsedMilliseconds > timeoutMs) Assert.Fail("Timed out waiting for " + what);
                await Task.Delay(5);
            }
        }

        // ---------------- which exits ----------------

        private static WorldRepository RepoWithExits(out RegionRecord current)
        {
            var repo = new WorldRepository();
            repo.InitializeNew(new CampaignData { SaveId = "s", Seed = 5u, WorldTheme = "Fen" },
                WorldGenerationCoordinator.ParseCampaignFoundationJson(new JObject(), "Fen", 5u).Manifest, "");
            current = new RegionRecord { Id = "region.a", Name = "A" };
            repo.Regions["region.a"] = current;
            repo.Regions["region.b"] = new RegionRecord { Id = "region.b", Name = "B" };
            repo.Regions["region.c"] = new RegionRecord { Id = "region.c", Name = "C" };
            repo.Campaign.CurrentRegionId = "region.a";
            current.Exits.Add(new RegionExit { ExitId = "far-b", TargetRegionId = "region.b", Position = new Vec3Data(0, 0, 15) });
            current.Exits.Add(new RegionExit { ExitId = "locked-c", TargetRegionId = "region.c", IsLocked = true, Position = new Vec3Data(1, 0, 0) });
            current.Exits.Add(new RegionExit { ExitId = "near-frontier", Position = new Vec3Data(2, 0, 0) });
            current.Exits.Add(new RegionExit { ExitId = "self", TargetRegionId = "region.a", Position = new Vec3Data(0, 0, 1) });
            current.Exits.Add(new RegionExit { ExitId = "dup-b", TargetRegionId = "region.b", Position = new Vec3Data(0, 0, 20) });
            current.Exits.Add(new RegionExit { ExitId = "dangling", TargetRegionId = "region.gone", Position = new Vec3Data(5, 0, 0) });
            return repo;
        }

        [Test]
        public void Planner_UnlockedExits_NearestFirst_FrontiersIncluded_SkipsLockedSelfAndDuplicates()
        {
            WorldRepository repo = RepoWithExits(out _);
            List<NearbyTarget> plan = NearbyAreaPlanner.Plan(repo, new Vec3Data(0, 0, 0));
            Assert.That(plan.Select(t => t.ToString()), Is.EqualTo(new[]
            {
                "frontier:near-frontier", "frontier:dangling", "region:region.b"
            }));
            // From the far side the existing region is nearest.
            plan = NearbyAreaPlanner.Plan(repo, new Vec3Data(0, 0, 16));
            Assert.That(plan[0].ToString(), Is.EqualTo("region:region.b"));
        }

        // ---------------- frontier authored ahead: stored, hidden until visited ----------------

        [Test]
        public async Task FrontierAuthoredAhead_IsStoredLikeTravel_ButHiddenUntilVisited()
        {
            var architect = new WorldGenerationCoordinator(null);
            string slot = Path.Combine(_tempDir, "slot");
            WorldRepository repo = await architect.BuildCampaignWorldAsync("Ada", "Clockwork Fen", "Echo", "Tinkerer",
                "grounded", 99u, slot);
            RegionRecord start = repo.CurrentRegion;
            RegionExit frontier = start.Exits.First(e => string.IsNullOrEmpty(e.TargetRegionId));
            int sceneVersion = repo.SceneVersion;
            int visibleSituations = repo.DiscoveredSituations().Count;

            RegionRecord ahead = await architect.GenerateFrontierRegionAsync(repo, frontier, null, CancellationToken.None,
                OrchestratorPriority.Background, sourceRegion: start);

            // Stored exactly like a travelled-to region: linked, saved, back exit to the source.
            Assert.That(frontier.TargetRegionId, Is.EqualTo(ahead.Id));
            Assert.That(ahead.Seed, Is.EqualTo(SceneAppearance.DeriveSeed(repo.Campaign.Seed,
                "frontier-region|" + start.Id + "|" + frontier.ExitId)),
                "The region seed depends on the exit, not on when it is authored (ahead of time or on travel).");
            Assert.That(repo.Regions.ContainsKey(ahead.Id), Is.True);
            Assert.That(ahead.Exits.Any(e => e.TargetRegionId == start.Id), Is.True);
            Assert.That(repo.Situations.Values.Any(s => s.RegionId == ahead.Id), Is.True);
            Assert.That(repo.CurrentRegion.Id, Is.EqualTo(start.Id));
            WorldRepository reloaded = WorldRepository.LoadFromDisk(repo.SaveFolder);
            Assert.That(reloaded.Regions[ahead.Id].Unvisited, Is.True, "Persisted with the save, still unvisited.");
            Assert.That(reloaded.Regions[start.Id].Exits.First(e => e.ExitId == frontier.ExitId).TargetRegionId, Is.EqualTo(ahead.Id));

            // Not discovered: nothing player-facing changes.
            Assert.That(ahead.Unvisited, Is.True);
            Assert.That(repo.SceneVersion, Is.EqualTo(sceneVersion), "The current scene is not rebuilt.");
            Assert.That(repo.IsRegionDiscovered(ahead.Id), Is.False);
            Assert.That(repo.DiscoveredRegions().Select(r => r.Id), Does.Not.Contain(ahead.Id));
            Assert.That(repo.DiscoveredSituations().Count, Is.EqualTo(visibleSituations));
            PromptValues narrator = new GameStore(repo).Values(PromptAudience.PlayerFacing);
            PromptValues author = new GameStore(repo).Values(PromptAudience.Author);
            Assert.That(author.TryGet("story.hidden", out string hidden) && hidden.Contains(ahead.Name), "The director knows it.");
            foreach (string name in narrator.Names)
            {
                narrator.TryGet(name, out string value);
                Assert.That(value, Does.Not.Contain(ahead.Name), name);
                foreach (SituationRecord sit in repo.Situations.Values.Where(s => s.RegionId == ahead.Id))
                    Assert.That(value, Does.Not.Contain(sit.Title), name);
            }
            var god = new GodModeAgentService(null, architect);
            JObject inspect = god.ExecuteGodTool(repo, "god_inspect_world", new JObject(), new List<string>());
            Assert.That(inspect["regionsAvailable"].Values<string>(), Does.Not.Contain(ahead.Id));
            foreach (JToken sit in (JArray)inspect["situations"])
                Assert.That(repo.Situations[(string)sit["id"]].RegionId, Is.Not.EqualTo(ahead.Id));
            CharacterRecord hiddenNpc = repo.Characters.Values.First(c => c.RegionId == ahead.Id);
            JObject teleport = god.ExecuteGodTool(repo, "god_teleport_region", new JObject { ["region_id_or_spawn"] = ahead.Name }, new List<string>());
            Assert.That(repo.CurrentRegion.Id, Is.EqualTo(start.Id), "God Mode cannot reach an unknown place: " + teleport);

            // Travel discovers it (and travel then uses it instead of authoring again).
            int regionsBefore = repo.Regions.Count;
            SimulationResult travel = RpgSimulation.TravelToRegion(repo, ahead.Id);
            Assert.That(travel.Ok, Is.True);
            Assert.That(ahead.Unvisited, Is.False);
            Assert.That(repo.Regions.Count, Is.EqualTo(regionsBefore));
            Assert.That(repo.DiscoveredRegions().Select(r => r.Id), Does.Contain(ahead.Id));
            Assert.That(repo.DiscoveredSituations().Count, Is.GreaterThan(visibleSituations));
            Assert.That(repo.IsRegionDiscovered(hiddenNpc.RegionId), Is.True);
        }

        // ---------------- the coordinator ----------------

        private sealed class FakeHost : INearbyAreaHost
        {
            public bool MayStart = true;
            public readonly Dictionary<string, string> Exits = new Dictionary<string, string>(); // exit -> region or null
            public readonly HashSet<string> Ready = new HashSet<string>();
            public readonly List<string> Authored = new List<string>();
            public readonly List<string> Prepared = new List<string>();
            public readonly List<CancellationToken> Tokens = new List<CancellationToken>();
            public TaskCompletionSource<string> AuthorGate;
            public TaskCompletionSource<PreparationResult> AssetGate;
            public int Promotions;

            public bool MayStartAuthoring => MayStart;
            public string ResolveExit(string source, string exitId) => Exits.TryGetValue(exitId, out string r) ? r : null;

            public async Task<string> AuthorFrontierAsync(string source, string exitId, CancellationToken token)
            {
                lock (Authored) { Authored.Add(exitId); Tokens.Add(token); }
                TaskCompletionSource<string> gate = AuthorGate;
                if (gate != null)
                    using (token.Register(() => gate.TrySetCanceled()))
                        await gate.Task;
                string region = "region.ahead-" + exitId;
                Exits[exitId] = region;
                return region;
            }

            public bool AssetsReady(string regionId) => Ready.Contains(regionId);

            public async Task<PreparationResult> PrepareAssetsAsync(string regionId, CancellationToken token)
            {
                lock (Prepared) { Prepared.Add(regionId); Tokens.Add(token); }
                TaskCompletionSource<PreparationResult> gate = AssetGate;
                if (gate != null)
                    using (token.Register(() => gate.TrySetCanceled()))
                        await gate.Task;
                Ready.Add(regionId);
                return new PreparationResult();
            }

            public Task PromoteAssetsAsync(CancellationToken token)
            {
                Interlocked.Increment(ref Promotions);
                return Task.CompletedTask;
            }

            public Task DelayAsync(TimeSpan delay, CancellationToken token) => Task.Delay(5, token);
        }

        [Test]
        public async Task Coordinator_AuthorsFrontierThenPreparesAssets_ExistingRegionsGetAssetsOnly_InOrder()
        {
            var host = new FakeHost();
            host.Ready.Add("region.done");
            var nearby = new NearbyAreaPreparation(host);
            nearby.SetTargets("region.a", new[]
            {
                new NearbyTarget("x1", ""), new NearbyTarget("x2", "region.old"), new NearbyTarget("x3", "region.done")
            });
            await Until(() => nearby.IsIdle && nearby.Completed.Count == 3, "all three areas");
            Assert.That(host.Authored, Is.EqualTo(new[] { "x1" }), "Only the frontier is authored.");
            Assert.That(host.Prepared, Is.EqualTo(new[] { "region.ahead-x1", "region.old" }),
                "Frontier region's assets right after it is authored, then the existing one; ready ones are skipped.");
        }

        [Test]
        public async Task Coordinator_NeverStartsAuthoringWhileThePlayerTalks()
        {
            var host = new FakeHost { MayStart = false };
            var nearby = new NearbyAreaPreparation(host);
            nearby.SetTargets("region.a", new[] { new NearbyTarget("x1", "") });
            await Task.Delay(100);
            Assert.That(host.Authored, Is.Empty);
            host.MayStart = true;
            await Until(() => host.Authored.Count == 1, "authoring after the conversation");
        }

        [Test]
        public async Task Travel_TakesOverRunningAssets_RaisesPriority_AndNothingRunsTwice()
        {
            var host = new FakeHost { AssetGate = new TaskCompletionSource<PreparationResult>() };
            var nearby = new NearbyAreaPreparation(host);
            nearby.SetTargets("region.a", new[] { new NearbyTarget("x2", "region.b"), new NearbyTarget("x3", "region.c") });
            await Until(() => nearby.RunningRegionId == "region.b", "background assets of b");

            Task<PreparationResult> adopted = nearby.ClaimAssets("region.b");
            Assert.That(adopted, Is.Not.Null, "Travel waits for the running preparation instead of starting another.");
            await Until(() => host.Promotions == 1, "priority raise");
            // Re-planning while travel waits (scene rebuild) never cancels or restarts the claimed work.
            nearby.SetTargets("region.a", new[] { new NearbyTarget("x2", "region.b"), new NearbyTarget("x3", "region.c") });
            Assert.That(host.Tokens[0].IsCancellationRequested, Is.False);
            host.AssetGate.SetResult(new PreparationResult());
            await adopted;
            await Until(() => nearby.IsIdle, "idle");
            Assert.That(host.Prepared.Count(r => r == "region.b"), Is.EqualTo(1));
            Assert.That(host.Prepared, Does.Contain("region.c"));

            // Not started yet: dropped from the queue, travel prepares it itself (no duplicate later).
            var queued = new FakeHost { AssetGate = new TaskCompletionSource<PreparationResult>() };
            var second = new NearbyAreaPreparation(queued);
            second.SetTargets("region.a", new[] { new NearbyTarget("x2", "region.b"), new NearbyTarget("x3", "region.c") });
            await Until(() => second.RunningRegionId == "region.b", "b running");
            Assert.That(second.ClaimAssets("region.c"), Is.Null);
            second.SetTargets("region.a", new[] { new NearbyTarget("x2", "region.b"), new NearbyTarget("x3", "region.c") });
            queued.AssetGate.SetResult(new PreparationResult());
            await Until(() => second.IsIdle, "idle");
            Assert.That(queued.Prepared, Is.EqualTo(new[] { "region.b" }), "Handed-off c is never prepared in the background.");
            Assert.That(queued.Promotions, Is.Zero);
        }

        [Test]
        public async Task Travel_ThroughFrontierBeingAuthored_WaitsForIt_AndTheLoopLeavesTheAssetsToTravel()
        {
            var host = new FakeHost { AuthorGate = new TaskCompletionSource<string>() };
            var nearby = new NearbyAreaPreparation(host);
            nearby.SetTargets("region.a", new[] { new NearbyTarget("x1", "") });
            await Until(() => nearby.RunningKind == NearbyAreaPreparation.WorkKind.Author, "authoring");
            Task<string> ahead = nearby.ClaimFrontier("x1");
            Assert.That(ahead, Is.Not.Null);
            host.AuthorGate.SetResult("ok");
            Assert.That(await ahead, Is.EqualTo("region.ahead-x1"));
            Assert.That(nearby.ClaimAssets("region.ahead-x1"), Is.Null);
            await Until(() => nearby.IsIdle, "idle");
            Assert.That(host.Authored, Is.EqualTo(new[] { "x1" }), "Authored once.");
            Assert.That(host.Prepared, Is.Empty, "Travel prepares the assets at blocking priority itself.");
        }

        [Test]
        public async Task LeavingTheRegion_CancelsWorkForAreasNoLongerAdjacent_QuitCancelsEverything()
        {
            var host = new FakeHost { AssetGate = new TaskCompletionSource<PreparationResult>() };
            var nearby = new NearbyAreaPreparation(host);
            nearby.SetTargets("region.a", new[] { new NearbyTarget("x2", "region.b"), new NearbyTarget("x3", "region.c") });
            await Until(() => nearby.RunningRegionId == "region.b", "b running");
            CancellationToken bToken = host.Tokens[0];

            // Travelled to c: b is still adjacent (c's back exit) -> keeps running; another stays queued.
            nearby.SetTargets("region.c", new[] { new NearbyTarget("back", "region.b"), new NearbyTarget("y", "region.d") });
            Assert.That(bToken.IsCancellationRequested, Is.False);
            // Travelled to d: b is no longer adjacent -> cancelled; d's own neighbour is prepared.
            host.AssetGate = new TaskCompletionSource<PreparationResult>(); // e gets its own gate
            nearby.SetTargets("region.d", new[] { new NearbyTarget("z", "region.e") });
            Assert.That(bToken.IsCancellationRequested, Is.True);
            await Until(() => nearby.RunningRegionId == "region.e", "e running");
            Assert.That(host.Prepared, Does.Not.Contain("region.c"));

            // Menu / load / quit: everything is cancelled and the loop ends.
            CancellationToken eToken = host.Tokens.Last();
            nearby.CancelAll();
            Assert.That(eToken.IsCancellationRequested, Is.True);
            await nearby.Completion;
            Assert.That(nearby.IsIdle, Is.True);
            Assert.That(nearby.SourceRegionId, Is.Empty);
        }

        [Test]
        public async Task CancelThenReplanSameTargets_TargetIsQueuedAgain_NotLostToTheDyingWork()
        {
            var host = new FakeHost { AssetGate = new TaskCompletionSource<PreparationResult>() };
            var nearby = new NearbyAreaPreparation(host);
            var targets = new[] { new NearbyTarget("x2", "region.b") };
            nearby.SetTargets("region.a", targets);
            await Until(() => nearby.RunningRegionId == "region.b", "b running");
            nearby.CancelAll();      // menu
            host.AssetGate = new TaskCompletionSource<PreparationResult>();
            nearby.SetTargets("region.a", targets); // load the same save again
            await Until(() => host.Prepared.Count == 2, "b prepared again");
            host.AssetGate.SetResult(new PreparationResult());
            await Until(() => nearby.IsIdle && nearby.Completed.Contains("region.b"), "b completed");
        }

        // ---------------- no concurrent generation of the same appearance ----------------

        [Test]
        public async Task TwoPreparations_ShareClaims_SameAppearanceIsGeneratedOnce_TheOtherWaitsAndReuses()
        {
            var store = new SceneAssetStore(Path.Combine(_tempDir, "slot-claims"));
            store.Load();
            var claims = new AppearanceClaims();
            List<AppearanceRequest> background = SceneAssetTests.Requests("Lantern", "Shared Anvil");
            List<AppearanceRequest> foreground = SceneAssetTests.Requests("Shared Anvil", "Barrel");
            var bgGen = new SceneAssetTests.FakeGenerator
            {
                Block = new TaskCompletionSource<bool>(),
                Behaviour = (n, seed) => SceneAssetTests.Asset(SceneAssetTests.ContractGlb(seed))
            };
            var fgGen = new SceneAssetTests.FakeGenerator { Behaviour = (n, seed) => SceneAssetTests.Asset(SceneAssetTests.ContractGlb(seed)) };
            var bgPreparer = new RegionAssetPreparer(store, bgGen, "", claims: claims);
            var fgPreparer = new RegionAssetPreparer(store, fgGen, "", claims: claims) { PromoteWhenWaiting = true };

            Task<PreparationResult> bg = bgPreparer.PrepareAsync(background, CancellationToken.None);
            await Until(() => bgGen.Seeds.Count == 1, "background generating");
            Assert.That(claims.IsClaimed(background[1].Key), Is.True);

            Task<PreparationResult> fg = fgPreparer.PrepareAsync(foreground, CancellationToken.None);
            await Until(() => fgGen.Seeds.Count == 1 && fgPreparer.Status.WaitingReason.Length > 0, "foreground waiting for the shared one");
            Assert.That(fgGen.Seeds, Is.EqualTo(new[] { foreground[1].Seed }), "Only the barrel; the anvil is in flight elsewhere.");
            Assert.That(fg.IsCompleted, Is.False);

            // The loading screen waits for the shared one: the background preparation is raised to blocking.
            Assert.That(bgGen.Raised, Is.EqualTo(new[] { OrchestratorPriority.Blocking }));

            bgGen.Block.SetResult(true);
            PreparationResult bgResult = await bg;
            PreparationResult fgResult = await fg;
            Assert.That(bgResult.Ok && fgResult.Ok, Is.True);
            Assert.That(bgGen.Seeds.Count + fgGen.Seeds.Count, Is.EqualTo(3), "Three unique appearances, three generations.");
            Assert.That(fgResult.Cached, Is.EqualTo(1), "The shared appearance came from the store.");
            Assert.That(claims.Count, Is.Zero, "Every claim is released.");
        }

        [Test]
        public async Task CancelledPreparation_ReleasesItsClaims_SoTheOtherGeneratesWithTheSameSeedSequence()
        {
            var store = new SceneAssetStore(Path.Combine(_tempDir, "slot-cancel"));
            store.Load();
            var claims = new AppearanceClaims();
            List<AppearanceRequest> shared = SceneAssetTests.Requests("Bell");
            var bgGen = new SceneAssetTests.FakeGenerator
            {
                Block = new TaskCompletionSource<bool>(),
                Behaviour = (n, seed) => SceneAssetTests.Asset(SceneAssetTests.ContractGlb(seed))
            };
            var fgGen = new SceneAssetTests.FakeGenerator { Behaviour = (n, seed) => SceneAssetTests.Asset(SceneAssetTests.ContractGlb(seed)) };
            using (var leave = new CancellationTokenSource())
            {
                Task<PreparationResult> bg = new RegionAssetPreparer(store, bgGen, "", claims: claims).PrepareAsync(shared, leave.Token);
                await Until(() => bgGen.Seeds.Count == 1, "background generating");
                Task<PreparationResult> fg = new RegionAssetPreparer(store, fgGen, "", claims: claims).PrepareAsync(shared, CancellationToken.None);
                await Task.Delay(50);
                Assert.That(fgGen.Seeds, Is.Empty);
                leave.Cancel(); // the player left: background work for that area stops
                Assert.That(async () => await bg, Throws.InstanceOf<OperationCanceledException>());
                PreparationResult result = await fg;
                Assert.That(result.Ok, Is.True);
                Assert.That(fgGen.Seeds, Is.EqualTo(new[] { RegionAssetPreparer.AttemptSeed(shared[0], 1) }),
                    "Same deterministic seed as the cancelled attempt.");
            }
            Assert.That(claims.Count, Is.Zero);
        }
    }
}
