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
                Assert.That(map.Surfaces.Any(s => s.Name == legend.Surface), "surface of " + legend.Description);
            Assert.That(map.Assets.All(a => a.Name.Any(char.IsLetter) && !a.Name.Contains("_")));
            foreach (MapAsset asset in map.Assets.Where(a => a.IsBuilding))
                Assert.That(map.Surfaces.Any(s => s.Name == asset.WallSurface), "walls of " + asset.Name);

            var atlas = new WorldAtlas { Seed = 5u };
            PlaceGround ground = PlaceGroundBuilder.Build(atlas, 55, 55, map);
            Assert.That(ground.Things, Is.Not.Empty);
            Assert.That(ground.Heights.All(h => !float.IsNaN(h) && Mathf.Abs(h) < 500f));
            Assert.That(PlaceGroundBuilder.Build(atlas, 55, 55, map).Heights, Is.EqualTo(ground.Heights), "Same seed, same ground.");
        }

        [Test]
        public void Reader_KnowsGrowthLampsWindAndAir()
        {
            const string text = "name: A\nsky: #4a86c8 #cfdde4 #fff0d0 | haze 0.2 | wind 0.8 | mist 2 | warm -0.5 | vivid 0.25\n" +
                "air: ash | #503020 | size 0.02 | amount 0.4 | moves falling | when night | glow 9\n" +
                "legend:\na | meadow | height 0 | surface grass\nrows:\naaaaaaaaaa\n" +
                "assets:\noil lamp | object 0.3 x 0.3 x 2 | light #ffcc88 7 | look an iron post\nwillow | object 4 x 4 x 7 | sways 0.6\n" +
                "surfaces:\ngrass | #405020 | strands 0.3 #608030 | shine 0.1 | grows 0.4 #506030 #a0a050";
            GridMap map = GridMapReader.Read(text);
            Assert.That(map.Sky.Wind, Is.EqualTo(0.8f));
            Assert.That(map.Sky.Mist, Is.EqualTo(1f), "Out of range is repaired.");
            Assert.That(map.Sky.Warm, Is.EqualTo(-0.5f));
            Assert.That(map.Sky.Air.What, Is.EqualTo("ash"));
            Assert.That(map.Sky.Air.Moves, Is.EqualTo("fall"));
            Assert.That(map.Sky.Air.When, Is.EqualTo("night"));
            Assert.That(map.Sky.Air.Glow, Is.EqualTo(3f));
            Assert.That(map.Assets[0].Light, Is.EqualTo("#ffcc88"));
            Assert.That(map.Assets[0].LightReach, Is.EqualTo(7f));
            Assert.That(map.Assets[0].Height, Is.EqualTo(2f));
            Assert.That(map.Assets[1].Sways, Is.EqualTo(0.6f));
            Assert.That(map.Surfaces[0].Grows, Is.EqualTo(0.4f));
            Assert.That(map.Surfaces[0].GrowsColor, Is.EqualTo("#506030"));
            Assert.That(map.Surfaces[0].GrowsTips, Is.EqualTo("#a0a050"));
            Assert.That(map.Surfaces[0].Layers.Count, Is.EqualTo(1));
            Assert.That(GridMapReader.Read(text.Replace("air: ash", "air: none")).Sky.Air, Is.Null);
        }

        [Test]
        public void Object_WeightAndMovable_AreReadAndRepaired()
        {
            const string text = "name: A\nlegend:\na | meadow | height 0 | surface grass\nrows:\naaaaaaaaaa\n" +
                "assets:\ncrate | object 1 x 1 x 1 | weight 12 kg | movable yes | look a wooden crate\n" +
                "well | object 2 x 2 x 3 | weight 900 | movable no | look a stone well\n" +
                "pebble | object 0.2 x 0.2 x 0.2 | weight -4 | movable free | look a grey pebble\n" +
                "barrel | object 1 x 1 x 1 | look an oak barrel\n" +
                "statue | object 1 x 1 x 2 | weight 90000 | movable push | look a marble statue\n" +
                "surfaces:\ngrass | #405020 | strands 0.3 #608030 | shine 0.1";
            GridMap map = GridMapReader.Read(text);
            MapAsset crate = map.Assets.Single(a => a.Name == "crate"), well = map.Assets.Single(a => a.Name == "well");
            MapAsset pebble = map.Assets.Single(a => a.Name == "pebble"), barrel = map.Assets.Single(a => a.Name == "barrel");
            MapAsset statue = map.Assets.Single(a => a.Name == "statue");
            Assert.That(crate.Weight, Is.EqualTo(12f));
            Assert.That(crate.Movable, Is.True);
            Assert.That(well.Weight, Is.EqualTo(900f));
            Assert.That(well.Movable, Is.False);
            Assert.That(pebble.Weight, Is.EqualTo(2.4f).Within(0.001f), "No sensible weight: it comes from the size.");
            Assert.That(pebble.Movable, Is.True);
            Assert.That(barrel.Movable, Is.False, "Missing movable means fixed.");
            Assert.That(barrel.Weight, Is.EqualTo(300f));
            Assert.That(statue.Weight, Is.EqualTo(16000f), "Nothing is heavier than solid iron.");
        }

        [Test]
        public void Liquid_AlwaysStandsInAHollow_AndNoneIsDry()
        {
            GridMap map = GridMapReader.Read("name: A\nlegend:\na | shore | height 0 | shape flat | liquid none | surface mud\n" +
                "b | open lake | height -2 | shape flat | liquid lake water #203038 | surface mud\nrows:\naaaaabbbbb");
            Assert.That(map.Legend[0].Liquid, Is.Empty);
            Assert.That(map.Legend[0].Shape, Is.EqualTo("flat"));
            Assert.That(map.Legend[1].Liquid, Is.EqualTo("lake water #203038"));
            Assert.That(map.Legend[1].Shape, Is.EqualTo("basin"));
        }

        [Test]
        public void Lake_IsAsDeepAsTheMapSays()
        {
            GridMap map = GridMapReader.Read("name: A\nlegend:\ng | shore | height 0 | shape flat | liquid none | surface mud\n" +
                "s | shallows | height -0.4 | shape basin | liquid water #203038 | surface mud\n" +
                "d | deep water | height -2.5 | shape basin | liquid water #203038 | surface mud\nrows:\n" +
                "gggggggggg\ngggggggggg\ngsssssdddg\ngsssssdddg\ngsssssdddg\ngsssssdddg\ngsssssdddg\ngggggggggg\ngggggggggg\ngggggggggg\nsurfaces:\nmud | #403020");
            GridMapReader.LinkSurfaces(map, null, Array.Empty<MapLine>());
            PlaceGround ground = PlaceGroundBuilder.Land(new WorldAtlas { Seed = 5u }, 55, 55, map);
            float Depth(float x, float z) => ground.WaterAt(x, z) - ground.HeightAt(x, z);
            Assert.That(Depth(-30f, 7.5f), Is.InRange(0.3f, 1.1f), "One can wade.");
            Assert.That(Depth(37f, 7.5f), Is.InRange(2f, 3.5f), "One must swim.");
            Assert.That(Depth(0f, -60f), Is.LessThan(0f), "The shore is dry.");
            Assert.That(ground.HeightAt(-30f, 60f) - ground.WaterAt(-30f, 7.5f), Is.InRange(-0.5f, 1.5f), "The surface lies just below the banks.");
        }

        private static GridMap Map(string rows, string more = "")
        {
            GridMap map = GridMapReader.Read("name: A\nlegend:\ng | shore | height 0 | shape flat | liquid none | surface mud\n" +
                "h | hill | height 9 | shape hills | liquid none | surface mud\n" +
                "d | lake | height -2.5 | shape basin | liquid water #203038 | surface mud\nrows:\n" + rows + "\n" + more + "surfaces:\nmud | #403020");
            GridMapReader.LinkSurfaces(map, null, Array.Empty<MapLine>());
            return map;
        }

        /// <summary>A lake at the east border and a hill north of it; the eastern neighbour knows nothing of them.</summary>
        private static (PlaceGround west, PlaceGround east) TwoPlaces(string eastRows)
        {
            var atlas = new WorldAtlas { Seed = 5u };
            GridMap west = Map("gggggggggg\ngggggggghh\ngggggggghh\ngggggggggg\nggggggdddd\nggggggdddd\nggggggdddd\ngggggggggg\ngggggggggg\ngggggggggg"), east = Map(eastRows);
            atlas.DecideEdges(55, 55, west);
            atlas.DecideEdges(56, 55, east);
            return (PlaceGroundBuilder.Land(atlas, 55, 55, west), PlaceGroundBuilder.Land(atlas, 56, 55, east));
        }

        [TestCase("gggggggggg")]
        [TestCase("dddggggggg")]
        [TestCase("hhhhhhhhhh")]
        public void LakesAndHills_GoOnAcrossTheBorder(string row)
        {
            (PlaceGround west, PlaceGround east) = TwoPlaces(string.Join("\n", Enumerable.Repeat(row, 10)));
            int wet = 0;
            for (int z = -75; z <= 75; z++)
            {
                Assert.That(east.HeightAt(-75f, z), Is.EqualTo(west.HeightAt(75f, z)).Within(0.02f), "height at " + z);
                bool liquid = west.WaterAt(75f, z) > west.HeightAt(75f, z);
                Assert.That(east.WaterAt(-75f, z) > east.HeightAt(-75f, z), Is.EqualTo(liquid), "liquid at " + z);
                if (!liquid) continue;
                wet++;
                Assert.That(east.WaterAt(-75f, z), Is.EqualTo(west.WaterAt(75f, z)).Within(0.02f), "surface at " + z);
            }
            Assert.That(wet, Is.InRange(25, 70), "The lake reaches the border.");
            Assert.That(west.HeightAt(75f, 45f) - west.HeightAt(75f, -50f), Is.GreaterThan(4f), "So does the hill.");
        }

        [Test]
        public void AWayToTheEdge_ArrivesInTheNeighbour_AndIsPaintedThere()
        {
            var atlas = new WorldAtlas { Seed = 5u };
            string flat = string.Join("\n", Enumerable.Repeat("gggggggggg", 10));
            GridMap map = Map(flat);
            atlas.DecideEdges(55, 55, map);
            map.Steps.Add("way lane | 60 40, 145 40 | width 3 | surface mud");
            PlaceGround ground = PlaceGroundBuilder.Build(atlas, 55, 55, map);
            PlaceWay lane = ground.Roads.Single();
            Assert.That(lane.Points.Last().x, Is.EqualTo(75f).Within(0.01f), "It is led on to the border.");
            Assert.That(ground.Path[PlaceGround.Index(75 + 76, -35 + 76)], Is.GreaterThan(0.9f));

            PlaceBuilder place = BesideALane(atlas, "way lane | 3 44, 60 70 | width 3 | surface mud");
            Assert.That(PlaceExits.NotContinued(place), Is.Empty, "An end near the arriving way is led to it.");
            Assert.That(place.Ground.Path[PlaceGround.Index(-75 + 76, -35 + 76)], Is.GreaterThan(0.9f));
        }

        /// <summary>The western neighbour is finished; its lane arrives at 0 40.</summary>
        private static PlaceBuilder BesideALane(WorldAtlas atlas, string step, string more = "")
        {
            GridMap map = Map(string.Join("\n", Enumerable.Repeat("gggggggggg", 10)), more);
            map.FinishedSides.Add("west");
            map.Arriving.Add(new ArrivingWay { Name = "lane", Surface = "mud", Width = 3f, Side = "west", At = new Vector2(-75f, -35f) });
            map.Steps.Add(step);
            return PlaceBuilder.Rebuild(PlaceGroundBuilder.Land(atlas, 56, 55, map));
        }

        [Test]
        public void AWay_NeverCrossesAFinishedBorder_WhereNoneArrives()
        {
            PlaceBuilder place = BesideALane(new WorldAtlas { Seed = 5u }, "way track | 0 120, 150 120 | width 3 | surface mud");
            PlaceWay track = place.Ways.Single();
            Assert.That(track.Points.Min(p => p.x), Is.GreaterThan(-71f), "The finished place in the west has no way there.");
            Assert.That(track.Points.Max(p => p.x), Is.EqualTo(75f).Within(0.01f), "In the east nothing is finished.");
            for (int z = 0; z < PlaceGround.Points; z++) Assert.That(place.Ground.Path[PlaceGround.Index(1, z)], Is.LessThan(0.01f));
            Assert.That(place.KeptIn.Single(), Does.Contain("track").And.Contain("west"));
        }

        [TestCase("way track | 60 20, 60 130 | width 3 | surface mud\nput hall | 30 42 0")]
        [TestCase("put hall | 30 42 0")]
        [TestCase("")]
        public void AnArrivingWay_IsAlwaysLedOn_AroundHouses(string step)
        {
            var atlas = new WorldAtlas { Seed = 5u };
            PlaceBuilder place = BesideALane(atlas, step, "assets:\nhall | building 9 x 16 | floors 1 | roof gable mud | walls mud\n");
            Assert.That(PlaceExits.NotContinued(place), Has.Count.EqualTo(1));
            string more = PlaceExits.Complete(place);
            Assert.That(PlaceExits.NotContinued(place), Is.Empty);
            PlaceWay lane = place.Ways.Single(w => w.Name == "lane");
            Assert.That(lane.Length, Is.GreaterThan(5f));
            foreach (PlaceThing hall in place.Standing) Assert.That(lane.DepthIn(hall.Box()), Is.LessThan(0.1f), "Not through the house.");
            if (step.StartsWith("way")) Assert.That(place.Ways.Single(w => w.Name == "track").Distance(lane.Points.Last()), Is.LessThan(1.5f));

            GridMap map = place.Ground.Map;
            map.Steps.Add(more);
            GridMap loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<GridMap>(Newtonsoft.Json.JsonConvert.SerializeObject(map));
            Assert.That(PlaceGroundBuilder.Build(atlas, 56, 55, loaded).Path, Is.EqualTo(place.Ground.Path), "The same after loading.");
        }

        [Test]
        public void OuterSquares_BecomeLikeTheFinishedNeighbour_AndTheNeighbourStays()
        {
            var atlas = new WorldAtlas { Seed = 5u };
            GridMap west = Map("gggggggggg\ngggggggghh\ngggggggghh\ngggggggggg\nggggggdddd\nggggggdddd\nggggggdddd\ngggggggggg\ngggggggggg\ngggggggggg");
            atlas.DecideEdges(55, 55, west);
            string before = Newtonsoft.Json.JsonConvert.SerializeObject(atlas.Edges);
            GridMap east = Map(string.Join("\n", Enumerable.Repeat("dddddddddd", 10)));
            atlas.ContinueEdges(56, 55, east);
            for (int y = 0; y < 10; y++)
            {
                Assert.That(east.At(0, y).Surface, Is.EqualTo(west.At(9, y).Surface));
                Assert.That(east.At(0, y).Liquid, Is.EqualTo(west.At(9, y).Liquid), "row " + y);
                Assert.That(east.At(3, y).Letter, Is.EqualTo("d"), "The neighbour reaches at most three squares inside.");
            }
            Assert.That(Enumerable.Range(0, 10).Where(y => west.At(9, y).Liquid.Length == 0).Select(y => Enumerable.Range(0, 4).First(x => east.At(x, y).Letter == "d")).Distinct().Count(),
                Is.GreaterThan(1), "The shore does not run straight along the border.");
            atlas.DecideEdges(56, 55, east);
            foreach (KeyValuePair<string, PlaceBorder> edge in Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, PlaceBorder>>(before))
                Assert.That(Newtonsoft.Json.JsonConvert.SerializeObject(atlas.Edges[edge.Key]), Is.EqualTo(Newtonsoft.Json.JsonConvert.SerializeObject(edge.Value)));
        }

        [Test]
        public void ALakeThatGoesOn_KeepsItsColour()
        {
            var atlas = new WorldAtlas { Seed = 5u };
            string lake = string.Join("\n", Enumerable.Repeat("dddddddddd", 10));
            atlas.DecideEdges(55, 55, Map(lake));
            GridMap east = Map(lake);
            east.Legend.Single(l => l.Letter == "d").Liquid = "water #112233";
            atlas.ContinueEdges(56, 55, east);
            Assert.That(east.Legend.Single(l => l.Letter == "d").Liquid, Is.EqualTo("water #203038"));
        }

        [Test]
        public void TheModelIsToldTheFinishedEdge_InItsOwnSquares()
        {
            var atlas = new WorldAtlas { Seed = 5u };
            atlas.DecideEdges(55, 55, Map("gggggggggg\ngggggggghh\ngggggggghh\ngggggggggg\nggggggdddd\nggggggdddd\nggggggdddd\ngggggggggg\ngggggggggg\ngggggggggg"));
            string edges = PlaceSurroundings.Edges(atlas, 56, 55);
            Assert.That(edges, Does.Contain("west edge: row 1 shore").And.Contain("row 2-3 hill").And.Contain("row 5-7 lake, liquid water #203038"));
            Assert.That(edges, Does.Not.Contain("east edge"));
        }

        [Test]
        public void SurfaceNone_IsNoMaterial()
        {
            GridMap map = GridMapReader.Read("name: A\nsteep: none\nlegend:\na | meadow | height 0 | surface grass\nrows:\naaaaaaaaaa\n" +
                "lines:\nditch | A1 C3 | channel | surface none\nsurfaces:\ngrass | #405020 | strands 0.3 #608030");
            GridMapReader.LinkSurfaces(map, null, Array.Empty<MapLine>());
            Assert.That(map.Surfaces.Select(s => s.Name), Is.EqualTo(new[] { "grass" }));
            Assert.That(map.Lines[0].Surface, Is.EqualTo("grass"));
        }

        [Test]
        public void WorldAndAreaMaps_WrittenByTheModel_AreRead()
        {
            GridMap world = GridMapReader.Read(MapText("written_world")), area = GridMapReader.Read(MapText("written_area"));
            Assert.That(world.Legend.All(l => l.Description.Length > 0));
            Assert.That(area.Legend.Any(l => l.People) && area.Legend.Any(l => !l.People));
        }

        [Test]
        public void Assets_AreRead_WithTheirSize()
        {
            GridMap map = GridMapReader.Read("brief: a wood,\nnothing else\npeople: no\nlegend:\na | wood\nrows:\naaaaaaaaaa\nassets:\n" +
                "oak_tree | object 6 x 6 x 9 m | foot 0.8\nflat stone 2 | object 1 x 0.6 x 0.2\nhut | building 6 x 5 | floors 2 | roof dome reed | walls clay\noak tree | object 1 x 1 x 1");
            Assert.That(map.Brief, Is.EqualTo("a wood, nothing else"));
            Assert.That(map.People, Is.False);
            Assert.That(map.Assets.Select(a => a.Name), Is.EqualTo(new[] { "oak tree", "flat stone", "hut" }));
            Assert.That((map.Assets[0].Width, map.Assets[0].Height, map.Assets[0].FootWidth), Is.EqualTo((6f, 9f, 0.8f)));
            Assert.That((map.Assets[1].Depth, map.Assets[1].FootDepth), Is.EqualTo((0.6f, 0.6f)));
            Assert.That(map.Assets[2].IsBuilding && map.Assets[2].Floors == 2 && map.Assets[2].RoofSurface == "reed");
            Assert.That(map.Assets[2].Height, Is.GreaterThan(6.4f));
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

        [Test]
        public void Models_ThingsOfEveryPlaceComeBeforePeople_ButAWantedPlaceIsFirst()
        {
            ModelNeed none = default, things = new ModelNeed { Things = true }, people = new ModelNeed { People = true };
            var stored = new ModelNeed { People = true, Stored = true };
            Assert.That(PlaceOrder.NextModels(new[] { none, people, things }, false), Is.EqualTo(2));
            Assert.That(PlaceOrder.NextModels(new[] { people, things }, true), Is.EqualTo(0));
            Assert.That(PlaceOrder.NextModels(new[] { none, things, stored }, false), Is.EqualTo(2));
            Assert.That(PlaceOrder.NextModels(new[] { none, people }, false), Is.EqualTo(1));
            Assert.That(PlaceOrder.NextModels(new[] { none, none }, true), Is.EqualTo(-1));
        }

        [Test]
        public async Task ThingsOfAPlace_LeaveOutItsPeople()
        {
            WorldRepository repo = await World();
            RegionAppearancePlan all = RegionAppearancePlan.Build(repo, repo.CurrentRegion.Id), things = all.Things();
            Assert.That(all.Unique.Any(r => r.Kind != AppearanceKind.Object));
            Assert.That(things.Unique.Select(r => r.Key), Is.EquivalentTo(all.Unique.Where(r => r.Kind == AppearanceKind.Object).Select(r => r.Key)));
        }
    }
}
