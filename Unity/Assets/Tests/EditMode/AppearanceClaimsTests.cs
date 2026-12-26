using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Rpg;
using NUnit.Framework;

namespace EchoCradle.Tests
{
    /// <summary>The loading screen and the background work never generate the same appearance twice.</summary>
    public sealed class AppearanceClaimsTests
    {
        private string _tempDir;

        [SetUp]
        public void SetUp()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "EchoCradleClaims-" + Guid.NewGuid().ToString("N"));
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
