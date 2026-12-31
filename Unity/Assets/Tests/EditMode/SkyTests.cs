using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>The sky of a world: reading it, where things stand, and light without jumps.</summary>
    public sealed class SkyTests
    {
        private const uint Seed = 4711u;
        private static readonly SkyAir Air = SkyAir.Of(new SkyRecipe());

        private const string Strange =
            "daylight: 0.5 | night: #102030 #203040 | stars 0.8 | band 0.5 #aa66ff\n" +
            "sun | small white star | #ffffff | size 2 | height 60\nsun | dim red star | #ff7040 | size 5 | height 40\n" +
            "body | giant planet | #c09060 #805030 | size 24 | bands | ring #d0c0a0 | cycle fixed southwest 30\n" +
            "body | grey moon | #c0c0c0 #808080 | size 4 | craters | height 50 | cycle 10\n";

        [Test]
        public void Reader_ReadsSunsBodiesAndNight()
        {
            Heavens heavens = HeavensReader.Read(Strange);
            Assert.That(heavens.Daylight, Is.EqualTo(0.5f));
            Assert.That(heavens.NightTop, Is.EqualTo("#102030"));
            Assert.That(heavens.Stars, Is.EqualTo(0.8f));
            Assert.That(heavens.Band, Is.EqualTo(0.5f));
            Assert.That(heavens.BandColor, Is.EqualTo("#aa66ff"));
            Assert.That(heavens.Bodies.Count(b => b.IsSun), Is.EqualTo(2));
            SkyBody planet = heavens.Bodies[2], moon = heavens.Bodies[3];
            Assert.That(planet.Description, Is.EqualTo("giant planet"));
            Assert.That(planet.Fixed && planet.Bearing == 225f && planet.Height == 30f);
            Assert.That(planet.Pattern, Is.EqualTo("bands"));
            Assert.That(planet.Ring, Is.EqualTo("#d0c0a0"));
            Assert.That(moon.Cycle, Is.EqualTo(10f));
            Assert.That(moon.Color2, Is.EqualTo("#808080"));
        }

        [Test]
        public void Reader_RepairsOddValuesAndRefusesOtherText()
        {
            Heavens heavens = HeavensReader.Read("daylight: 5\nnight: #ffffff #ffffff\nsun | x | size 900 | height 200\n" +
                                                 string.Concat(Enumerable.Repeat("body | y | cycle 0\n", 20)));
            Assert.That(heavens.Daylight, Is.EqualTo(0.8f));
            Assert.That(SurfaceBaker.ToColor(heavens.NightTop).r, Is.LessThan(0.21f), "A night is dark.");
            Assert.That(heavens.Bodies.Count, Is.EqualTo(Heavens.MaxBodies));
            Assert.That(heavens.Bodies[0].Size, Is.EqualTo(12f));
            Assert.That(heavens.Bodies[1].Cycle, Is.EqualTo(2f));
            Assert.Throws<InvalidDataException>(() => HeavensReader.Read("I cannot do that."));
            Assert.DoesNotThrow(() => HeavensReader.Fallback());
        }

        [Test]
        public void Sun_RisesInTheEastStandsHighAtNoonAndSetsInTheWest()
        {
            Heavens heavens = HeavensReader.Read("daylight: 0.6\nsun | s | #ffffff | height 50");
            Vector3 At(double hour) => SkyState.Direction(heavens, 0, Seed, hour * 60);
            Assert.That(At(4.8).x, Is.EqualTo(1f).Within(1e-3), "Sunrise in the east.");
            Assert.That(SkyState.Elevation(At(12)), Is.EqualTo(50f).Within(0.01f));
            Assert.That(At(12).z, Is.LessThan(0f), "Noon in the south.");
            Assert.That(At(19.2).x, Is.EqualTo(-1f).Within(1e-3), "Sunset in the west.");
            Assert.That(SkyState.Elevation(At(0)), Is.EqualTo(-50f).Within(0.01f));
            Assert.That(SkyState.Day(heavens, Seed, 12 * 60), Is.EqualTo(1f));
            Assert.That(SkyState.Day(heavens, Seed, 0), Is.EqualTo(0f));
        }

        [Test]
        public void Moon_GoesFromFullToFullInItsCycle()
        {
            Heavens heavens = HeavensReader.Read("daylight: 0.5\nsun | s | #ffffff | height 50\nbody | m | height 50 | cycle 10");
            float Apart(double days) => Vector3.Dot(SkyState.Direction(heavens, 0, Seed, days * 1440), SkyState.Direction(heavens, 1, Seed, days * 1440));
            Assert.That(Apart(3), Is.EqualTo(Apart(13)).Within(1e-3));
            float[] all = Enumerable.Range(0, 200).Select(i => Apart(i / 20.0)).ToArray();
            Assert.That(all.Min(), Is.LessThan(-0.99f), "Full moon.");
            Assert.That(all.Max(), Is.GreaterThan(0.99f), "New moon.");
        }

        [Test]
        public void Light_NeverJumps()
        {
            foreach (string text in new[] { Strange, File.ReadAllText(Path.Combine(EchoCradle.Prompts.PromptLibrary.ProjectRoot(), "Assets/Data/Maps/heavens.txt")) })
            {
                Heavens heavens = HeavensReader.Read(text);
                SkyLight before = SkyState.Light(heavens, Air, Seed, 0);
                for (int minute = 1; minute < 12 * 1440; minute++)
                {
                    SkyLight now = SkyState.Light(heavens, Air, Seed, minute);
                    Assert.That(Mathf.Abs(now.Intensity - before.Intensity), Is.LessThan(0.08f), "minute " + minute);
                    if (now.Intensity > 0f) Assert.That(now.Direction.y, Is.GreaterThan(0f), "Light from below the ground, minute " + minute);
                    before = now;
                }
            }
        }

        [Test]
        public void World_WithoutASunKeepsItsLight()
        {
            Heavens cave = HeavensReader.Read("daylight: 0.4\nnight: #101010 #202020 | stars 0");
            Assert.That(SkyState.Light(cave, Air, Seed, 0).Intensity, Is.EqualTo(SkyState.Light(cave, Air, Seed, 700).Intensity).And.GreaterThan(0f));
            Assert.That(SkyState.Day(cave, Seed, 0), Is.EqualTo(0.4f));
        }

        [Test]
        public void View_MovesALightOnlyWhileItIsDark()
        {
            var parent = new GameObject("Sky test");
            var view = new SkyView(parent.transform);
            try
            {
                Heavens heavens = HeavensReader.Read(Strange);
                Light[] lights = parent.GetComponentsInChildren<Light>(true).Where(l => l.type == LightType.Directional).ToArray();
                Assert.That(lights.Length, Is.EqualTo(2));
                Assert.That(lights.All(l => l.shadows == LightShadows.Soft));
                Quaternion[] was = null;
                float[] shone = null;
                for (double minutes = 600; minutes < 640; minutes += 1 / 64.0)
                {
                    view.Show(heavens, Air, Seed, minutes);
                    for (int i = 0; was != null && i < 2; i++)
                        if (Quaternion.Angle(was[i], lights[i].transform.rotation) > 0.01f)
                            Assert.That(Mathf.Min(shone[i], lights[i].intensity), Is.LessThan(0.03f), "Light " + i + " moved while it was seen.");
                    was = lights.Select(l => l.transform.rotation).ToArray();
                    shone = lights.Select(l => l.intensity).ToArray();
                }
            }
            finally
            {
                view.Dispose();
                UnityEngine.Object.DestroyImmediate(parent);
                RenderSettings.skybox = null;
            }
        }

        [Test]
        public async Task World_KeepsItsSkyInTheSave()
        {
            string folder = Path.Combine(Path.GetTempPath(), "EchoCradleSky-" + Guid.NewGuid().ToString("N"));
            try
            {
                WorldRepository repo = await new WorldGenerationCoordinator(null).BuildCampaignWorldAsync(
                    "Ada", "Any World", "Echo", "Walker", "calm", 7u, folder);
                repo.Atlas.Heavens = HeavensReader.Read(Strange);
                repo.SaveToDisk();
                Heavens loaded = WorldRepository.LoadFromDisk(folder).Atlas.Heavens;
                Assert.That(loaded.Bodies.Count, Is.EqualTo(4));
                Assert.That(loaded.Describe(), Is.EqualTo(repo.Atlas.Heavens.Describe()));
                Assert.That(loaded.Bodies[2].Ring, Is.EqualTo("#d0c0a0"));
            }
            finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        }
    }
}
