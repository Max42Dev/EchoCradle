using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EchoCradle.Prompts;
using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>The maps, the ground computed from them, and places written ahead of the player.</summary>
    public sealed class WorldPlaceTests
    {
        private string _folder;

        [SetUp]
        public void SetUp() => _folder = Path.Combine(Path.GetTempPath(), "EchoCradlePlaces-" + Guid.NewGuid().ToString("N"));

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
        }

        /// <summary>Writes the first other place of the start area where people live.</summary>
        public static Task<RegionRecord> PeopledPlaceAsync(WorldGenerationCoordinator architect, WorldRepository repo)
        {
            for (int y = 50; y < 60; y++)
            for (int x = 50; x < 60; x++)
                if (repo.Atlas.Square(x, y).People && repo.RegionAt(x, y) == null) return architect.AuthorPlaceAsync(repo, x, y);
            throw new InvalidOperationException("No square with people.");
        }

        private static string MapText(string name) =>
            File.ReadAllText(Path.Combine(PromptLibrary.ProjectRoot(), "Assets", "Tests", "Maps", name + ".txt"));

        private Task<WorldRepository> World(uint seed = 7u) => new WorldGenerationCoordinator(null).BuildCampaignWorldAsync(
            "Ada", "Any World", "Echo", "Walker", "calm", seed, _folder);

        [TestCase("written1")]
        [TestCase("written2")]
        [TestCase("written3")]
        [TestCase("valley")]
        [TestCase("spaceport")]
        [TestCase("alien")]
        public void PlaceMaps_WrittenByTheModel_AreReadAndBuilt(string name)
        {
            GridMap map = GridMapReader.Read(MapText(name));
            var road = new MapLine { Name = "area road", Surface = "packed basalt gravel" };
            GridMapReader.LinkSurfaces(map, null, new[] { road });
            Assert.That(map.Surfaces.Any(s => s.Name == road.Surface), "A road of the area map needs a surface too.");
            Assert.That(map.Rows.Count, Is.EqualTo(10));
            Assert.That(map.Rows.All(r => r.Length == 10));
            Assert.That(map.Name, Is.Not.Empty);
            Assert.That(map.Surfaces, Is.Not.Empty);
            foreach (MapLegend legend in map.Legend)
            {
                Assert.That(map.Surfaces.Any(s => s.Name == legend.Surface), "surface of " + legend.Description);
                Assert.That(legend.Scatter.All(s => s.Name.Any(char.IsLetter) && !s.Name.Contains("_")), legend.Description);
            }
            foreach (MapSpot spot in map.Spots.Where(s => s.IsBuilding))
                Assert.That(map.Surfaces.Any(s => s.Name == spot.WallSurface), "walls of " + spot.Description);

            var atlas = new WorldAtlas { Seed = 5u };
            PlaceGround ground = PlaceGroundBuilder.Build(atlas, 55, 55, map);
            Assert.That(ground.Heights.All(h => !float.IsNaN(h) && Mathf.Abs(h) < 500f));
            Assert.That(PlaceGroundBuilder.Build(atlas, 55, 55, map).Heights, Is.EqualTo(ground.Heights), "Same seed, same ground.");
        }

        [Test]
        public void WorldAndAreaMaps_WrittenByTheModel_AreRead()
        {
            GridMap world = GridMapReader.Read(MapText("written_world")), area = GridMapReader.Read(MapText("written_area"));
            Assert.That(world.Legend.All(l => l.Description.Length > 0));
            Assert.That(area.Legend.Any(l => l.People) && area.Legend.Any(l => !l.People));
        }

        [Test]
        public void Scatter_HasAnAmount()
        {
            GridMap map = GridMapReader.Read("legend:\na | wood | scatter many oak tree 9, few flat stone 1, fern 0.6\nrows:\naaaaaaaaaa");
            Assert.That(map.Legend[0].Scatter.Select(s => s.Name), Is.EqualTo(new[] { "oak tree", "flat stone", "fern" }));
            Assert.That(map.Legend[0].Scatter[0].Amount, Is.GreaterThan(map.Legend[0].Scatter[2].Amount));
            Assert.That(map.Legend[0].Scatter[1].Amount, Is.LessThan(map.Legend[0].Scatter[2].Amount));
        }

        [Test]
        public void AnUnreadableAnswer_IsRejected() => Assert.That(() => GridMapReader.Read("I cannot draw."), Throws.Exception);

        [Test]
        public async Task NeighbouringPlaces_MeetAtTheBorder()
        {
            WorldRepository repo = await World();
            var architect = new WorldGenerationCoordinator(null);
            RegionRecord here = repo.CurrentRegion;
            PlaceGround a = repo.GroundOf(here);
            Assert.That(a.PathSurfaces.All(p => here.Map.Surfaces.Any(s => s.Name == p)));
            PlaceGround east = repo.GroundOf(await architect.AuthorPlaceAsync(repo, here.PlaceX + 1, here.PlaceY));
            PlaceGround north = repo.GroundOf(await architect.AuthorPlaceAsync(repo, here.PlaceX, here.PlaceY + 1));
            for (int i = -75; i <= 75; i += 5)
            {
                Assert.That(east.HeightAt(-75f, i), Is.EqualTo(a.HeightAt(75f, i)).Within(0.02f), "east border at " + i);
                Assert.That(north.HeightAt(i, -75f), Is.EqualTo(a.HeightAt(i, 75f)).Within(0.02f), "north border at " + i);
            }
        }

        [Test]
        public async Task PlaceWrittenAhead_IsSaved_AndTheSameAfterLoading()
        {
            WorldRepository repo = await World();
            RegionRecord start = repo.CurrentRegion;
            Assert.That((start.PlaceX, start.PlaceY), Is.EqualTo((WorldGenerationCoordinator.StartPlace, WorldGenerationCoordinator.StartPlace)));
            Assert.That(start.Unvisited, Is.False);
            int scene = repo.SceneVersion;
            RegionRecord ahead = await PeopledPlaceAsync(new WorldGenerationCoordinator(null), repo);
            Assert.That(ahead.Unvisited, Is.True);
            Assert.That(repo.SceneVersion, Is.EqualTo(scene), "The scene the player sees is not rebuilt.");
            Assert.That(repo.Situations.Values.Any(s => s.RegionId == ahead.Id));
            Assert.That(await new WorldGenerationCoordinator(null).AuthorPlaceAsync(repo, ahead.PlaceX, ahead.PlaceY), Is.SameAs(ahead));

            WorldRepository loaded = WorldRepository.LoadFromDisk(repo.SaveFolder);
            RegionRecord again = loaded.RegionAt(ahead.PlaceX, ahead.PlaceY);
            Assert.That(again.Id, Is.EqualTo(ahead.Id));
            Assert.That(loaded.GroundOf(again).Heights, Is.EqualTo(repo.GroundOf(ahead).Heights));
            Assert.That(loaded.Atlas.Things.Select(t => t.Name), Is.EqualTo(repo.Atlas.Things.Select(t => t.Name)));
        }

        [Test]
        public async Task TheWild_HasNoPeople()
        {
            WorldRepository repo = await World();
            for (int x = 50; x < 60; x++)
                if (!repo.Atlas.Square(x, 50).People)
                {
                    RegionRecord wild = await new WorldGenerationCoordinator(null).AuthorPlaceAsync(repo, x, 50);
                    Assert.That(repo.Characters.Values.Any(c => c.RegionId == wild.Id), Is.False);
                    Assert.That(wild.Name, Is.Not.Empty);
                    return;
                }
            Assert.Fail("No wild square.");
        }

        [Test]
        public async Task EverythingStandsOnDryGround_WithRoomAround()
        {
            WorldRepository repo = await World(11u);
            RegionRecord here = repo.CurrentRegion;
            PlaceGround ground = repo.GroundOf(here);
            List<Vec3Data> all = here.Props.Select(p => p.Position)
                .Concat(repo.Characters.Values.Where(c => c.RegionId == here.Id).Select(c => c.Position))
                .Concat(repo.Items.Values.Where(i => i.RegionId == here.Id && string.IsNullOrEmpty(i.OwnerEntityId)).Select(i => i.Position)).ToList();
            Assert.That(all.Count, Is.GreaterThan(4));
            foreach (Vec3Data p in all) Assert.That(ground.IsDry(p.X, p.Z), $"{p.X}, {p.Z}");
            for (int i = 0; i < all.Count; i++)
            for (int j = i + 1; j < all.Count; j++)
                Assert.That(new Vector2(all[i].X - all[j].X, all[i].Z - all[j].Z).magnitude, Is.GreaterThan(1.5f));
        }

        [Test]
        public void Assets_AreOfferedAgain_OftenNearTheirSquare_NeverFarAway()
        {
            var atlas = new WorldAtlas { Seed = 3u };
            for (int i = 0; i < 200; i++) atlas.Things.Add(new AssetOrigin { Name = "thing " + i, X = 50, Y = 50 });
            int near = atlas.OfferedAt(51, 50, atlas.Things, 1000).Count, middle = atlas.OfferedAt(55, 50, atlas.Things, 1000).Count,
                far = atlas.OfferedAt(90, 90, atlas.Things, 1000).Count;
            Assert.That(near, Is.GreaterThan(150));
            Assert.That(middle, Is.LessThan(near).And.GreaterThan(20));
            Assert.That(far, Is.Zero);
        }

        [Test]
        public void SquaresAreGeneratedNearestFirst_AndNotBeyondTheWorld()
        {
            List<(int, int)> order = PlaceOrder.Around(55, 55, new Vector3(70f, 0f, 10f));
            Assert.That(order.Count, Is.EqualTo(8));
            Assert.That(order[0], Is.EqualTo((56, 55)));
            Assert.That(PlaceOrder.Around(0, 0, Vector3.zero).Count, Is.EqualTo(3));
        }
    }
}
