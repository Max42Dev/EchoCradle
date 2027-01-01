using System.Collections.Generic;
using System.Linq;
using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>Nothing the program builds flickers: no two faces that look different share a plane.</summary>
    public sealed class FaceOverlapTests
    {
        private const string Level = "legend:\na | plain | height 0 | shape flat | surface clay\nh | hills | height 1 | shape rough | surface clay\n" +
                                     "w | pool | height -2 | shape basin | surface clay | liquid water #305060\n" +
                                     "rows:\naaaaaaawww\naaaaaaawww\naaaaaaawww\naaaaaaaaaa\naaaaaaaaaa\naaaaaaaaaa\nhhhaaaaaaa\nhhhaaaaaaa\nhhhaaaaaaa\naaaaaaaaaa\n" +
                                     "assets:\nhall | building 9 x 6 | floors 1 | roof gable tile | walls clay\ntower | building 5 x 5 | floors 3 | roof flat tile | walls clay\n" +
                                     "surfaces:\nclay | #806040 | stains 1 #705030\ntile | #a04030 | plates 0.4 #803020\ngravel | #777777 | pebbles 0.2 #666666\n";

        private static PlaceGround Place(string step)
        {
            GridMap map = GridMapReader.Read(Level);
            GridMapReader.LinkSurfaces(map, null, new MapLine[0]);
            map.Steps.Add(step);
            return PlaceGroundBuilder.Build(new WorldAtlas { Seed = 5u }, 55, 55, map);
        }

        private static List<FaceOverlaps.Overlap> Overlaps(PlaceGround ground)
        {
            var faces = new FaceOverlaps();
            void Add(Mesh mesh, Matrix4x4 at, params string[] parts)
            {
                if (mesh == null) return;
                faces.Add(mesh, at, parts);
                Object.DestroyImmediate(mesh);
            }
            Add(PlaceMeshes.Land(ground), Matrix4x4.identity, "land");
            for (int i = 0; i < ground.Liquids.Count; i++) Add(PlaceMeshes.Liquid(ground, i), Matrix4x4.identity, "liquid " + i);
            foreach (Bridge bridge in ground.Bridges) Add(BuildingBuilder.Deck(bridge), Matrix4x4.identity, bridge.Surface);
            foreach (PlacedThing house in ground.Things.Where(t => t.Asset.IsBuilding))
                Add(BuildingBuilder.Build(house.Asset, 3u), Matrix4x4.TRS(new Vector3(house.Box.Centre.x, house.Height, house.Box.Centre.y),
                    Quaternion.Euler(0f, house.Box.Facing, 0f), Vector3.one), house.Asset.WallSurface, house.Asset.RoofSurface, "glass");
            return faces.Find();
        }

        private static void AssertNone(List<FaceOverlaps.Overlap> found) =>
            Assert.That(found, Is.Empty, $"{found.Count} places, {found.Sum(o => o.Area):0.##} m2: " + string.Join("; ", found.Take(8)));

        [Test]
        public void TwoFacesInOnePlane_AreFound()
        {
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            Mesh mesh = quad.GetComponent<MeshFilter>().sharedMesh;
            Object.DestroyImmediate(quad);
            float Area(float away, string second, float side)
            {
                var faces = new FaceOverlaps();
                faces.Add(mesh, Matrix4x4.identity, "one");
                faces.Add(mesh, Matrix4x4.Translate(new Vector3(side, 0f, away)), second);
                return faces.Find().Sum(o => o.Area);
            }
            Assert.That(Area(0f, "two", 0.5f), Is.EqualTo(0.5f).Within(0.001f));
            Assert.That(Area(0f, "one", 0.5f), Is.EqualTo(0.5f).Within(0.001f), "The same material, but another part of its picture.");
            Assert.That(Area(0f, "one", 0f), Is.Zero, "Both faces look the same.");
            Assert.That(Area(0.01f, "two", 0.5f), Is.Zero, "1 cm is enough.");
        }

        [Test]
        public void Buildings_HaveNoFacesInOnePlane([Values("gable", "flat", "dome", "none")] string roof, [Values(1, 3)] int floors, [Values(1u, 2u, 3u)] uint seed)
        {
            foreach ((float width, float depth) in new[] { (9f, 6f), (4f, 7f), (2.5f, 2.5f), (22f, 13f) })
            {
                Mesh mesh = BuildingBuilder.Build(new MapAsset { Name = "house", IsBuilding = true, Width = width, Depth = depth, Floors = floors, Roof = roof }, seed);
                var faces = new FaceOverlaps();
                faces.Add(mesh, Matrix4x4.identity, "walls", "roof", "glass");
                Object.DestroyImmediate(mesh);
                AssertNone(faces.Find());
            }
        }

        [TestCase("put hall | 40 60 180\nput hall | 41.5 60 180\nput hall | 49.1 60 180\nput tower | 56.1 60.5 180", TestName = "Houses in and beside each other")]
        [TestCase("put hall | 20 40 0\nput hall | 20 53 90\nput hall | 20 143 180\nput hall | 5 80 90", TestName = "Houses on a slope and at the border")]
        [TestCase("way long | 90 130, 150 130 | width 4 | surface gravel\nway short | 130 90, 130 150 | width 3 | surface clay\nway third | 100 100, 148 148 | width 3 | surface tile", TestName = "Bridges that cross")]
        [TestCase("way old | 90 130, 148 130 | width 4 | surface gravel\nway new | 92 130, 149 130 | width 4 | surface tile\nway next | 90 131, 148 129 | width 4 | surface clay", TestName = "Bridges on the same way")]
        public void Places_HaveNoFacesInOnePlane(string step)
        {
            PlaceGround ground = Place(step);
            Assert.That(ground.Bridges.Count >= step.Split('\n').Count(l => l.StartsWith("way")));
            // Two houses that stand in each other can have a sliver of their frames in one plane by chance.
            AssertNone(Overlaps(ground).Where(o => o.Area > 0.02f).ToList());
        }

        [Test]
        public void TwoLiquidsThatMeet_AreNotDrawnOverEachOther()
        {
            PlaceGround ground = PlaceGround.Flat.Copy();
            ground.Liquids.AddRange(new[] { "water", "lava" });
            for (int i = 0; i < ground.Water.Length; i++)
            {
                ground.Heights[i] = -1f;
                ground.LiquidAt[i] = (byte)(i % PlaceGround.Points < 70 ? 0 : 1);
                ground.Water[i] = ground.LiquidAt[i] == 0 ? 0f : 0.2f;
            }
            Mesh water = PlaceMeshes.Liquid(ground, 0), lava = PlaceMeshes.Liquid(ground, 1);
            Assert.That(water.triangles.Length + lava.triangles.Length, Is.EqualTo(150 * 150 * 6), "Every square once.");
            Object.DestroyImmediate(water);
            Object.DestroyImmediate(lava);
            AssertNone(Overlaps(ground));
        }

        [Test]
        public void NoGroundComesUpThroughAFloorOrABridge()
        {
            PlaceGround ground = Place("put hall | 20 40 0\nput hall | 20 53 90\nput hall | 20 143 180\nway long | 90 130, 148 130 | width 4 | surface gravel");
            foreach (PlacedThing house in ground.Things)
                for (float v = -0.5f; v <= 0.5f; v += 0.05f)
                for (float u = -0.5f; u <= 0.5f; u += 0.05f)
                {
                    Vector2 p = house.Box.At(u, v);
                    Assert.That(ground.HeightAt(p.x, p.y), Is.LessThan(house.Height + 0.05f), p.ToString());
                }
            foreach (Vector3 p in ground.Bridges.SelectMany(b => b.Points))
                Assert.That(ground.HeightAt(p.x, p.z), Is.LessThan(p.y - 0.03f), p.ToString());
        }
    }
}
