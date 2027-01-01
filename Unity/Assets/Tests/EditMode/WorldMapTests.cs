using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using EchoCradle.Prompts;
using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>The minimap and the large map: where things are drawn, in which colours, and what stays blank.</summary>
    public sealed class WorldMapTests
    {
        private static MapWindow Window => new MapWindow(new Rect(100f, 200f, 300f, 300f), MapWindow.WorldOf(55, 55, 0f, 0f), 2f);

        [Test]
        public void NorthIsUp_AndEastIsRight()
        {
            Assert.That(Window.ToScreen(MapWindow.WorldOf(55, 55, 0f, 0f)), Is.EqualTo(new Vector2(250f, 350f)));
            Assert.That(Window.ToScreen(MapWindow.WorldOf(55, 55, 10f, 0f)), Is.EqualTo(new Vector2(270f, 350f)));
            Assert.That(Window.ToScreen(MapWindow.WorldOf(55, 55, 0f, 10f)), Is.EqualTo(new Vector2(250f, 330f)));
        }

        [Test]
        public void NeighbouringSquares_MeetExactly()
        {
            Rect here = Window.SquareOnScreen(55, 55), east = Window.SquareOnScreen(56, 55), north = Window.SquareOnScreen(55, 56);
            Assert.That(here, Is.EqualTo(new Rect(100f, 200f, 300f, 300f)));
            Assert.That(east.xMin, Is.EqualTo(here.xMax));
            Assert.That(north.yMax, Is.EqualTo(here.yMin));
            Assert.That(Window.ToScreen(MapWindow.WorldOf(55, 55, 75f, 3f)), Is.EqualTo(Window.ToScreen(MapWindow.WorldOf(56, 55, -75f, 3f))));
        }

        [Test]
        public void LargeMap_ShowsAllExploredSquares_AsBigAsPossible()
        {
            var screen = new Rect(0f, 0f, 600f, 600f);
            MapWindow one = MapWindow.Around(screen, new RectInt(55, 55, 1, 1)), two = MapWindow.Around(screen, new RectInt(54, 55, 2, 1)),
                nine = MapWindow.Around(screen, new RectInt(54, 54, 3, 3));
            Assert.That(one.SquareOnScreen(55, 55).center, Is.EqualTo(screen.center));
            Assert.That(one.SquareOnScreen(55, 55).width, Is.InRange(400f, 599f), "Around it one sees that nothing is known.");
            Assert.That(two.Shows(two.SquareOnScreen(54, 55).min, 0f) && two.Shows(two.SquareOnScreen(55, 55).max, 0f));
            Assert.That(Vector2.Distance(nine.SquareOnScreen(54, 56).min, screen.min), Is.LessThan(0.1f));
            Assert.That(Vector2.Distance(nine.SquareOnScreen(56, 54).max, screen.max), Is.LessThan(0.1f));
        }

        [Test]
        public void Pictures_AreCutAtTheEdgeOfTheWindow()
        {
            // The south-east quarter of the picture is inside.
            Assert.That(Window.Cut(new Rect(0f, 100f, 200f, 200f), out Rect seen, out Rect texture));
            Assert.That(seen, Is.EqualTo(new Rect(100f, 200f, 100f, 100f)));
            Assert.That(texture, Is.EqualTo(new Rect(0.5f, 0f, 0.5f, 0.5f)));
            Assert.That(Window.Cut(new Rect(0f, 0f, 90f, 90f), out _, out _), Is.False);
        }

        [TestCase(0f)]
        [TestCase(90f)]
        [TestCase(135f)]
        [TestCase(300f)]
        public void Arrow_PointsWhereAStepForwardLeads(float facing)
        {
            Vector2 player = MapWindow.WorldOf(55, 55, 12f, -7f), at = Window.ToScreen(player);
            Vector3 forward = Quaternion.Euler(0f, facing, 0f) * Vector3.forward * 5f; // As the character walks in the scene.
            Vector2 walked = Window.ToScreen(player + new Vector2(forward.x, forward.z)) - at;
            Vector2 tip = (Vector2)MapWindow.Turned(at, facing).MultiplyPoint3x4(at + new Vector2(0f, -10f)) - at; // The picture points up.
            Assert.That(Vector2.Angle(walked, tip), Is.LessThan(0.5f));
        }

        [Test]
        public void OnlyVisitedPlaces_AreExplored()
        {
            RegionRecord here = new RegionRecord { Unvisited = true }, visited = new RegionRecord(), ahead = new RegionRecord { Unvisited = true };
            Assert.That(SquareMaps.IsExplored(visited, here));
            Assert.That(SquareMaps.IsExplored(here, here), "The player is there.");
            Assert.That(SquareMaps.IsExplored(ahead, here), Is.False, "Built ahead, never entered.");
            Assert.That(SquareMaps.IsExplored(null, here), Is.False);
            Assert.That(Newtonsoft.Json.JsonConvert.DeserializeObject<RegionRecord>("{\"Id\":\"a\"}").Unvisited, Is.False, "A save that does not say so.");
        }

        private static PlaceGround Ground(string text, WorldAtlas atlas = null)
        {
            GridMap map = GridMapReader.Read(text);
            GridMapReader.LinkSurfaces(map, null, new MapLine[0]);
            return PlaceGroundBuilder.Build(atlas ?? new WorldAtlas { Seed = 5u }, 55, 55, map);
        }

        /// <summary>The middle colour of a few metres around a point.</summary>
        private static Color Around(Color32[] pixels, float x, float z, int metres = 3)
        {
            Color sum = Color.clear;
            int count = 0;
            for (int py = PlaceMapPainter.PixelAt(z - metres); py < PlaceMapPainter.PixelAt(z + metres); py++)
            for (int px = PlaceMapPainter.PixelAt(x - metres); px < PlaceMapPainter.PixelAt(x + metres); px++, count++)
                sum += (Color)pixels[py * PlaceMapPainter.Size + px];
            return sum / count;
        }

        private const string Town = "name: A\nlegend:\ns | field | height 0 | shape flat | surface ground\n" +
            "l | lake | height -2.5 | shape basin | liquid {1} | surface ground\nrows:\n" +
            "ssssssssss\nssssssssss\nssssssslll\nssssssslll\nssssssslll\nssssssslll\nssssssslll\nssssssssss\nssssssssss\nssssssssss\n" +
            "assets:\nhut | building 12 x 10 | floors 1 | roof flat red tiles | walls ground\n" +
            "surfaces:\nground | {0}\nred tiles | #c02020\n" +
            "build:\nway High Street | 5 20, 100 20 | width 4 | surface ground\nput hut | 30 90 facing 180\n";

        [TestCase("#f4f6fa", "water #3a70b0")] // Snow.
        [TestCase("#3a2a24", "lava #ff5a10 glow 2")]
        public void Map_HasTheColoursOfThePlace(string groundColor, string liquid)
        {
            PlaceGround ground = Ground(string.Format(Town, groundColor, liquid));
            Color32[] pixels = PlaceMapPainter.Paint(ground);
            Assert.That(pixels.Length, Is.EqualTo(PlaceMapPainter.Size * PlaceMapPainter.Size));
            Assert.That(ground.Things.Any(t => t.Asset.IsBuilding) && ground.Roads.Count == 1);
            float Far(Color a, Color b) => Mathf.Abs(a.r - b.r) + Mathf.Abs(a.g - b.g) + Mathf.Abs(a.b - b.b);

            Color land = Around(pixels, -60f, -30f), lake = Around(pixels, 52f, 0f), hut = Around(pixels, 30f - 75f, 90f - 75f), road = Around(pixels, -30f, 20f - 75f, 1);
            Assert.That(Far(land, SurfaceBaker.ToColor(groundColor)), Is.LessThan(0.25f));
            Assert.That(Far(lake, LiquidLook.Of(liquid).Color), Is.LessThan(0.35f));
            Assert.That(hut.r, Is.GreaterThan(2f * hut.b), "The roof is red.");
            Color[] all = { land, lake, hut, road };
            for (int i = 0; i < all.Length; i++)
            for (int j = i + 1; j < all.Length; j++)
                Assert.That(Far(all[i], all[j]), Is.GreaterThan(0.1f), $"{i} and {j} look the same.");
        }

        [Test]
        public void SquareMaps_PaintOnce_AndLeaveUnvisitedPlacesBlank()
        {
            string town = string.Format(Town, "#507030", "water #3a70b0");
            var repo = new WorldRepository();
            RegionRecord Add(int x, bool unvisited)
            {
                var region = new RegionRecord { Id = "region." + x, Name = "Place " + x, PlaceX = x, PlaceY = 55, Unvisited = unvisited, Map = Ground(town).Map };
                repo.Regions[region.Id] = region;
                return region;
            }
            RegionRecord here = Add(55, false), ahead = Add(56, true);
            Add(54, false);
            repo.Campaign.CurrentRegionId = here.Id;
            using var maps = new SquareMaps();
            void Finish(int version)
            {
                for (int i = 0; i < 1000 && maps.Version < version; i++) { maps.Update(repo); Thread.Sleep(10); }
                for (int i = 0; i < 5; i++) { maps.Update(repo); Thread.Sleep(10); }
                Assert.That(maps.Version, Is.EqualTo(version));
            }
            Finish(2);
            Assert.That(maps.PictureOf(55, 55) != null && maps.PictureOf(54, 55) != null);
            Assert.That(maps.PictureOf(56, 55) == null, "Not explored yet.");
            Texture2D first = maps.PictureOf(55, 55), west = maps.PictureOf(54, 55);

            repo.KeepGround(here.Id, Ground(town)); // Built anew.
            Finish(3);
            Assert.That(maps.PictureOf(55, 55), Is.Not.SameAs(first));
            Assert.That(maps.PictureOf(54, 55), Is.SameAs(west));

            ahead.Unvisited = false;
            repo.Campaign.CurrentRegionId = ahead.Id; // Two squares from the western one: it is released.
            Finish(5);
            Assert.That(maps.PictureOf(56, 55) != null);
            Assert.That(maps.PictureOf(54, 55) == null && west == null);
        }

        [Test]
        public void Names_NeverCoverEachOther_AndStayInside()
        {
            PlaceGround ground = Ground(File.ReadAllText(Path.Combine(PromptLibrary.ProjectRoot(), "Assets", "Tests", "Maps", "valley.txt")));
            var region = new RegionRecord { Name = "Miller's Ford", PlaceX = 55, PlaceY = 55 };
            List<MapNames.Name> names = MapNames.Lay(Window, new[] { (region, ground) }, (text, _) => new Vector2(text.Length * 7f, 14f));
            Assert.That(names[0].Text, Is.EqualTo("Miller's Ford"));
            Assert.That(names.Any(n => n.Text == "miller's tavern"));
            foreach (MapNames.Name name in names)
            {
                Assert.That(Window.Shows(name.Screen.min, 0f) && Window.Shows(name.Screen.max, 0f), name.Text);
                Assert.That(names.Count(n => n.Screen.Overlaps(name.Screen)), Is.EqualTo(1), name.Text);
            }
        }
    }
}
