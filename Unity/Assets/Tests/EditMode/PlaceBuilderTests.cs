using System.Collections.Generic;
using System.Linq;
using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>Places built by commands: exact positions, honest problems, the same result every time.</summary>
    public sealed class PlaceBuilderTests
    {
        private const string Level = "legend:\na | plain | height 0 | shape flat | surface clay\nw | pool | height -2 | shape basin | surface clay | liquid water #305060\n" +
                                     "rows:\naaaaaaaaww\naaaaaaaaww\naaaaaaaaaa\nassets:\nhall | building 9 x 6 | floors 1 | roof gable tile | walls clay\n" +
                                     "box | object 1 x 1 x 1\nrail | object 2 x 0.2 x 1\ntall post | object 6 x 6 x 9 | foot 0.6\nherb | object 0.4 x 0.4 x 0.4\n" +
                                     "surfaces:\nclay | #806040 | stains 1 #705030\ntile | #a04030 | plates 0.4 #803020\ngravel | #777777 | pebbles 0.2 #666666\n";

        private static PlaceBuilder Builder()
        {
            GridMap map = GridMapReader.Read(Level);
            GridMapReader.LinkSurfaces(map, null, new MapLine[0]);
            return new PlaceBuilder(PlaceGroundBuilder.Land(new WorldAtlas { Seed = 5u }, 55, 55, map));
        }

        private static string Run(PlaceBuilder place, string step, out int problems)
        {
            List<string> done = place.Plan.Run(step);
            place.Finish();
            return PlaceCheck.Answer(place, done, out problems);
        }

        private static PlaceThing Thing(PlaceBuilder place, string id) => place.Plan.Things.Single(t => t.Id == id);

        [Test]
        public void WhatIsNoHouse_MayStandInLiquid()
        {
            string answer = Run(Builder(), "put box | 135 135", out int problems);
            Assert.That(problems, Is.Zero, answer);
            Assert.That(answer, Does.Contain("In liquid, no problem for what belongs there: box 1 stands in liquid"));
        }

        [Test]
        public void ThingsStandExactlyWhereTheCommandSays()
        {
            PlaceBuilder place = Builder();
            string answer = Run(place, "way road | 0 60, 150 60 | width 4 | surface gravel\nput hall | 60 70 180\nput box | hall 1 front | 3 0.1, 3 0.1 up 1", out int problems);
            Assert.That(problems, Is.Zero, answer);
            PlaceBox box = Thing(place, "box 1").Box();
            // The front looks south: its right is the west. 3 m half depth + 0.1 + half a box in front of the wall.
            Assert.That(box.Centre.x + 75f, Is.EqualTo(57f).Within(0.01f));
            Assert.That(box.Centre.y + 75f, Is.EqualTo(66.4f).Within(0.01f));
            List<PlacedThing> boxes = place.Ground.Things.Where(t => t.Asset.Name == "box").ToList();
            Assert.That(boxes[1].Height - boxes[0].Height, Is.EqualTo(1f).Within(0.01f));
            Run(place, "move hall 1 | 60 80 0", out _);
            Assert.That(Thing(place, "box 1").Box().Centre.y + 75f, Is.EqualTo(83.6f).Within(0.01f), "What belongs to a thing moves with it.");
        }

        [Test]
        public void TheDoorIsWhereTheBuildingHasIt()
        {
            PlaceBuilder place = Builder();
            Run(place, "put hall | 60 70 0", out _);
            Mesh mesh = BuildingBuilder.Build(place.Plan.Map.Assets[0], 1u);
            float x = place.Plan.Map.Assets[0].DoorOffset;
            // The walls (part 0) leave a gap in the front where the door is.
            int[] walls = mesh.GetTriangles(0);
            Vector3[] vertices = mesh.vertices;
            for (int i = 0; i < walls.Length; i += 3)
            {
                Vector3 middle = (vertices[walls[i]] + vertices[walls[i + 1]] + vertices[walls[i + 2]]) / 3f;
                Assert.That(middle.z > 2.8f && middle.y < 2.3f && middle.y > 0.1f && Mathf.Abs(middle.x - x) < 0.4f, Is.False, middle.ToString());
            }
            Object.DestroyImmediate(mesh);
        }

        [Test]
        public void WindowsAreSeenThrough_AndCastNoShadow()
        {
            PlaceBuilder place = Builder();
            Run(place, "put hall | 60 70 0", out _);
            place.Plan.Map.People = true;
            var surfaces = new SurfaceLibrary();
            var view = new PlaceView(place.Ground, surfaces);
            try
            {
                System.Collections.IEnumerator build = view.Build(5u, (x, y) => null);
                while (build.MoveNext()) System.Threading.Thread.Sleep(1);
                Transform hall = view.Root.transform.Find("hall");
                Assert.That(hall.GetComponent<MeshFilter>().sharedMesh.GetTriangles(2), Is.Not.Empty);
                Material glass = hall.GetComponent<MeshRenderer>().sharedMaterials[2];
                Assert.That(glass.shader.name, Is.EqualTo("EchoCradle/PlaceGlass"));
                Assert.That(glass.renderQueue, Is.GreaterThan((int)UnityEngine.Rendering.RenderQueue.Transparent), "After liquids.");
                Assert.That(glass.passCount, Is.EqualTo(1), "No pass for shadows or depth.");
                Assert.That(glass.GetColor("_NightGlow").r, Is.GreaterThan(0.5f), "Somebody lives here.");
            }
            finally
            {
                view.Dispose();
                surfaces.Clear();
            }
        }

        [TestCase("put box | 20 20, 20.5 20", "overlaps")]
        [TestCase("put box | 149.9 20", "outside")]
        [TestCase("put hall | 135 135", "liquid")]
        [TestCase("put box | 20 20 0 up 2", "floats")]
        [TestCase("way road | 0 20, 150 20 | width 4 | surface gravel\nput box | 50 21", "stands on way road")]
        [TestCase("put hall | 60 70 180\nput box | hall 1 front | 0 0.3", "blocks the door of hall 1")]
        public void ProblemsAreNamed(string step, string expected)
        {
            string answer = Run(Builder(), step, out int problems);
            Assert.That(problems, Is.GreaterThan(0), answer);
            Assert.That(answer, Does.Contain(expected));
        }

        [TestCase("put tower | 20 20", "no asset 'tower'; there are hall, box")]
        [TestCase("way road | 0 20 | surface gravel", "at least 2 points")]
        [TestCase("area yard | 1 1, 9 9 | surface gold", "no surface 'gold'")]
        [TestCase("move box 7 | 20 20", "there is no 'box 7'")]
        [TestCase("The place looks good now.", "unknown command")]
        [TestCase("row herb | 0 0, 150 150 | every 0.0001", "\"every\" is at least")]
        [TestCase("area yard | 1 1, 149 149 | surface clay\nfill herb | yard | every 0.2 0.2", "at most 1500")]
        public void UnreadableCommandsChangeNothing_AndSayWhy(string step, string expected)
        {
            PlaceBuilder place = Builder();
            string answer = Run(place, step, out int problems);
            Assert.That(problems, Is.GreaterThan(0));
            Assert.That(answer, Does.Contain("NOT DONE").And.Contain(expected));
            Assert.That(place.Plan.Things, Is.Empty);
        }

        [Test]
        public void FencesOpenAtWaysAndDoors_FieldsAtThings()
        {
            PlaceBuilder place = Builder();
            string answer = Run(place, "way road | 0 60, 150 60 | width 4 | surface gravel\narea yard | 40 50, 70 90 | surface clay\n" +
                                       "row rail | around yard\nput box | 50 80\nfill herb | yard | every 1 1", out int problems);
            Assert.That(problems, Is.Zero, answer);
            Assert.That(answer, Does.Contain("Rows are left open at: box 1, road"));
            PlaceWay road = place.Ways.Single(w => w.Name == "road");
            Assert.That(place.Standing.All(t => road.DepthIn(t.Box()) <= 0.1f));
            Assert.That(place.Standing.Count(t => t.Joined), Is.GreaterThan(60));
        }

        [Test]
        public void SpreadThings_KeepOffEverythingBuilt()
        {
            PlaceBuilder place = Builder();
            Run(place, "way road | 0 60, 150 60 | width 4 | surface gravel\nput hall | 60 70 180\nspread tall post | 60 | a | seed 1\nspread herb | 200 | a | seed 2", out int problems);
            Assert.That(problems, Is.Zero);
            Assert.That(place.Grown.Count, Is.GreaterThan(150));
            PlaceThing hall = Thing(place, "hall 1");
            foreach (PlaceThing t in place.Grown)
            {
                Assert.That(t.Box().Overlap(hall.Box()) + t.Box().Overlap(hall.DoorBox()), Is.Zero);
                Assert.That(place.Ways[0].DepthIn(t.Box()), Is.LessThanOrEqualTo(0f));
                Assert.That(place.Ground.IsDry(t.Position.x, t.Position.y));
            }
        }

        [Test]
        public void TheSameSteps_GiveTheSamePlace()
        {
            PlaceBuilder place = Builder();
            string[] steps = { "way road | 0 60, 80 65, 150 60 | width 4 | surface gravel\nput hall | 60 72 180\nput nothing | 1 1",
                "remove hall 1\nput hall | 62 74 180\nspread herb | 50 | a | seed 3\nbrief | another text\ndone | keep doors free" };
            foreach (string step in steps) Run(place, step, out _);
            Assert.That(place.Plan.Done && place.Plan.Lessons == "keep doors free" && place.Plan.Brief == "another text");
            PlaceBuilder again = Builder();
            again.Plan.Map.Steps.AddRange(steps);
            PlaceGround ground = PlaceBuilder.Replay(PlaceGroundBuilder.Land(new WorldAtlas { Seed = 5u }, 55, 55, again.Plan.Map));
            Assert.That(ground.Heights, Is.EqualTo(place.Ground.Heights));
            Assert.That(ground.Things.Select(t => (t.Asset.Name, t.Box.Centre, t.Height)), Is.EqualTo(place.Ground.Things.Select(t => (t.Asset.Name, t.Box.Centre, t.Height))));
            Assert.That(again.Plan.Map.Assets.Single(a => a.Name == "hall").Placed, Is.EqualTo(1));
        }

        [Test]
        public void TheOnlyOne_NeedsNoNumber_AndRectanglesLieInAreas()
        {
            PlaceBuilder place = Builder();
            string answer = Run(place, "area yard | 10 10, 60 60 | surface gravel\nput hall | 100 70 180\nput box | hall front | 3 1\n" +
                                       "spread herb | 20 | rectangle \"12 12, 58 58\" | seed 1", out int problems);
            Assert.That(problems, Is.Zero, answer);
            Assert.That(Thing(place, "box 1").Parent, Is.SameAs(Thing(place, "hall 1")));
            Assert.That(place.Grown.Count, Is.EqualTo(20));
            Assert.That(Run(place, "put hall | 30 100 180\nput box | hall front | 3 1", out _), Does.Contain("there is no 'hall'"));
        }

        [Test]
        public void AWayDrawnAgain_ReplacesTheOldOne()
        {
            PlaceBuilder place = Builder();
            Run(place, "way road | 0 60, 150 60 | width 4 | surface gravel\nway road | 0 40, 150 40 | width 3 | surface clay", out int problems);
            Assert.That(problems, Is.Zero);
            Assert.That(place.Ways.Single().Points[0].y + 75f, Is.EqualTo(40f));
            Run(place, "remove way road", out problems);
            Assert.That(problems + place.Ways.Count, Is.Zero);
        }

        [Test]
        public void AnEmptyPlace_IsAPlaceToo()
        {
            PlaceBuilder place = Builder();
            string answer = Run(place, "done", out int problems);
            Assert.That(problems, Is.Zero, answer);
            Assert.That(place.Plan.Done);
            Assert.That(place.Ground.Things, Is.Empty);
        }

        [Test]
        public void TheMapPicture_IsAPng()
        {
            PlaceBuilder place = Builder();
            Run(place, "put hall | 60 70 180", out _);
            byte[] picture = PlaceTopView.Picture(place);
            Assert.That(picture.Take(4), Is.EqualTo(new byte[] { 0x89, 0x50, 0x4E, 0x47 }));
        }
    }
}
