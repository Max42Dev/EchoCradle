using System.Collections.Generic;
using EchoCradle.Rpg;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>Loose things, the pushing player and the ragdoll in the real physics engine, without any model.</summary>
    public sealed class LooseThingTests
    {
        private const float Step = 0.02f;
        private readonly List<GameObject> _made = new List<GameObject>();
        private SimulationMode _mode;
        private PlaceGround _ground;
        private RegionRecord _region;

        [SetUp]
        public void SetUp()
        {
            _mode = Physics.simulationMode;
            Physics.simulationMode = SimulationMode.Script;
            _ground = new PlaceGround { Map = new GridMap() };
            _region = new RegionRecord();
            GameObject floor = Box("Floor", new Vector3(0f, -0.5f, 0f), new Vector3(150f, 1f, 150f));
            floor.AddComponent<BoxCollider>();
        }

        [TearDown]
        public void TearDown()
        {
            Physics.simulationMode = _mode;
            foreach (GameObject o in _made) if (o != null) Object.DestroyImmediate(o);
            _made.Clear();
            for (GameObject push; (push = GameObject.Find("PlayerPush")) != null;) Object.DestroyImmediate(push); // Some tests make several.
        }

        private GameObject Box(string name, Vector3 at, Vector3 size)
        {
            GameObject box = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Object.DestroyImmediate(box.GetComponent<Collider>());
            box.name = name;
            box.transform.position = at;
            box.transform.localScale = size;
            _made.Add(box);
            return box;
        }

        private LooseThing Loose(LooseThings things, Vector3 at, float kilograms, float size = 0.8f) => Loose(things, at, kilograms, Vector3.one * size);

        private LooseThing Loose(LooseThings things, Vector3 at, float kilograms, Vector3 size)
        {
            _ground.Things.Add(new PlacedThing { Asset = new MapAsset { Name = "thing", Weight = kilograms, Movable = true }, Loose = true });
            return things.Add(Box("thing", at, size), _ground.Things.Count - 1);
        }

        /// <summary>The player walks as in the game; returns where the feet are in the end.</summary>
        private static Vector3 Walk(PlayerPush push, LooseThings things, Vector3 feet, Vector3 direction, float seconds, float pace = 3.5f)
        {
            for (float t = 0f; t < seconds; t += Step)
            {
                float speed = push.Push(feet, direction, pace);
                Vector3 to = feet + direction * (speed * Step);
                if (!push.Blocks(to, direction)) feet = to;
                push.Follow(feet, true);
                Physics.Simulate(Step);
                things.Step(Step);
            }
            return feet;
        }

        private static void Wait(LooseThings things, float seconds)
        {
            for (float t = 0f; t < seconds; t += Step)
            {
                Physics.Simulate(Step);
                things.Step(Step);
            }
        }

        [Test]
        public void Thing_RestsUntilPushed_ThenIsSavedAndComesBackThere()
        {
            var things = new LooseThings(_ground, _region);
            LooseThing crate = Loose(things, new Vector3(0f, 0.4f, 2f), 20f);
            Physics.SyncTransforms();
            Wait(things, 0.5f);
            Assert.That(crate.transform.position, Is.EqualTo(new Vector3(0f, 0.4f, 2f)), "Nothing moves by itself.");
            things.Store();
            Assert.That(_region.MovedThings, Is.Empty);

            Vector3 feet = Walk(new PlayerPush(), things, Vector3.zero, Vector3.forward, 2f);
            Assert.That(feet.z, Is.GreaterThan(3f), "The player gets on.");
            Assert.That(crate.transform.position.z, Is.GreaterThan(feet.z + 0.3f), "The crate is pushed ahead.");
            Assert.That(crate.transform.position.y, Is.EqualTo(0.4f).Within(0.5f));
            Wait(things, 5f);
            Assert.That(crate.IsMoving, Is.False, "It comes to rest.");

            things.Store();
            Vector3 left = crate.transform.position;
            Object.DestroyImmediate(crate.gameObject);
            RegionRecord loaded = JsonConvert.DeserializeObject<RegionRecord>(JsonConvert.SerializeObject(_region));
            LooseThing again = new LooseThings(_ground, loaded).Add(Box("thing", new Vector3(0f, 0.4f, 2f), Vector3.one * 0.8f), 0);
            Assert.That((again.transform.position - left).magnitude, Is.LessThan(0.001f));
        }

        [TestCase(0f)]
        [TestCase(0.12f)]
        public void LowWideThing_IsPushed_AlsoWhenItWasBuiltIntoTheGround(float sunk)
        {
            var things = new LooseThings(_ground, _region);
            LooseThing bowl = Loose(things, new Vector3(0f, 0.3f - sunk, 2f), 25f, new Vector3(1.5f, 0.6f, 1.5f));
            Physics.SyncTransforms();
            Vector3 feet = Walk(new PlayerPush(), things, Vector3.zero, Vector3.forward, 2.5f, 7.5f);
            Assert.That(bowl.transform.position.z, Is.GreaterThan(3f), "feet " + feet);
            Assert.That(feet.z, Is.LessThan(bowl.transform.position.z - 0.5f));
        }

        [Test]
        public void DetailedModel_HasItsWholeShape()
        {
            const int n = 90;
            var corners = new Vector3[n * n];
            for (int i = 0; i < corners.Length; i++) // A rough bowl with 8100 corners.
            {
                float a = i % n * Mathf.PI * 2f / n, h = i / n / (n - 1f), r = 0.5f + 0.25f * h + 0.02f * Mathf.Sin(i * 12.9898f);
                corners[i] = new Vector3(Mathf.Cos(a) * r, 0.6f * h, Mathf.Sin(a) * r);
            }
            var faces = new List<int>();
            for (int i = 0; i < n * (n - 1); i++) faces.AddRange(new[] { i, i + n, i / n * n + (i + 1) % n });
            var model = new Mesh { vertices = corners, triangles = faces.ToArray() };
            model.RecalculateBounds();
            Mesh hull = SimpleHull.Of(model);
            Assert.That(hull.vertexCount, Is.InRange(20, 64));
            hull.RecalculateBounds();
            Assert.That((hull.bounds.size - model.bounds.size).magnitude, Is.LessThan(0.01f));

            var things = new LooseThings(_ground, _region);
            _ground.Things.Add(new PlacedThing { Asset = new MapAsset { Name = "bowl", Weight = 25f, Movable = true }, Loose = true });
            GameObject bowl = Box("bowl", new Vector3(0f, 0f, 2f), Vector3.one);
            bowl.GetComponent<MeshFilter>().sharedMesh = model;
            LooseThing thing = things.Add(bowl, 0);
            Physics.SyncTransforms();
            Assert.That((thing.Bounds.size - model.bounds.size).magnitude, Is.LessThan(0.1f));
            Walk(new PlayerPush(), things, Vector3.zero, Vector3.forward, 2.5f, 7.5f);
            Assert.That(bowl.transform.position.z, Is.GreaterThan(3f));
        }

        [Test]
        public void RollingThing_StopsSoon()
        {
            var things = new LooseThings(_ground, _region);
            _ground.Things.Add(new PlacedThing { Asset = new MapAsset { Name = "log", Weight = 90f, Movable = true }, Loose = true });
            GameObject log = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            _made.Add(log);
            Object.DestroyImmediate(log.GetComponent<Collider>());
            log.transform.SetPositionAndRotation(new Vector3(0f, 0.4f, 0f), Quaternion.Euler(0f, 0f, 90f));
            log.transform.localScale = new Vector3(0.8f, 1f, 0.8f);
            LooseThing thing = things.Add(log, 0);
            Physics.SyncTransforms();
            thing.Wake();
            thing.Body.linearVelocity = new Vector3(0f, 0f, 4f);
            Wait(things, 6f);
            Assert.That(thing.IsMoving, Is.False, "speed " + thing.Body.linearVelocity.magnitude);
            Assert.That(log.transform.position.z, Is.InRange(1f, 9f));
        }

        [Test]
        public void HeavierThings_GoSlower_AndAFullBarrelStays()
        {
            float Pushed(float kilograms, float x)
            {
                var things = new LooseThings(_ground, _region);
                LooseThing thing = Loose(things, new Vector3(x, 0.4f, 2f), kilograms);
                Physics.SyncTransforms();
                Walk(new PlayerPush(), things, new Vector3(x, 0f, 0f), Vector3.forward, 2.5f);
                return thing.transform.position.z - 2f;
            }
            float light = Pushed(10f, -9f), middle = Pushed(40f, -3f), heavy = Pushed(70f, 3f), barrel = Pushed(180f, 9f);
            Assert.That(barrel, Is.EqualTo(0f).Within(0.001f));
            Assert.That(heavy, Is.GreaterThan(0.3f));
            Assert.That(middle, Is.GreaterThan(heavy));
            Assert.That(light, Is.GreaterThan(middle));
        }

        [TestCase(1, false)]
        [TestCase(2, false)]
        [TestCase(4, true)]
        public void StrongerCharacter_PushesHeavierThings(int rating, bool moves)
        {
            var manifest = new RulesManifest { StrengthAttributeId = "attr.sinew" };
            var person = new CharacterRecord();
            person.Progression.Attributes["attr.sinew"] = rating;
            var things = new LooseThings(_ground, _region);
            LooseThing barrel = Loose(things, new Vector3(0f, 0.4f, 2f), 120f);
            Physics.SyncTransforms();
            Walk(new PlayerPush { Strength = ProgressionKernel.PushStrength(person, manifest) }, things, Vector3.zero, Vector3.forward, 2.5f);
            Assert.That(barrel.transform.position.z > 2.3f, Is.EqualTo(moves), "z " + barrel.transform.position.z);
        }

        [Test]
        public void PushStrength_ComesFromTheStrengthAttributeOnly()
        {
            var person = new CharacterRecord();
            person.Progression.Attributes["attr.charm"] = 5;
            person.Progression.Attributes["attr.sinew"] = 3;
            Assert.That(ProgressionKernel.PushStrength(person, new RulesManifest { StrengthAttributeId = "attr.sinew" }), Is.EqualTo(109f).Within(1f));
            Assert.That(ProgressionKernel.PushStrength(person, new RulesManifest()), Is.EqualTo(80f).Within(0.01f), "No such attribute: average.");
        }

        [TestCase(0.8f, 0.8f)]
        [TestCase(0.6f, 2f)]
        public void RunningIntoAHeavyThing_DoesNotThrowIt(float width, float height)
        {
            var things = new LooseThings(_ground, _region);
            LooseThing thing = Loose(things, new Vector3(0f, height * 0.5f, 3f), 60f, new Vector3(width, height, width));
            Physics.SyncTransforms();
            Walk(new PlayerPush(), things, Vector3.zero, Vector3.forward, 0.6f, 7.5f);
            Assert.That(thing.IsMoving, Is.True);
            Assert.That(thing.Body.linearVelocity.magnitude, Is.LessThan(1.5f));
        }

        [Test]
        public void LightThing_DoesNotPushAWell()
        {
            var things = new LooseThings(_ground, _region);
            LooseThing crate = Loose(things, new Vector3(0f, 0.4f, 2f), 15f), well = Loose(things, new Vector3(0f, 0.6f, 4f), 3000f, 1.5f);
            Physics.SyncTransforms();
            Vector3 feet = Walk(new PlayerPush(), things, Vector3.zero, Vector3.forward, 4f, 7.5f);
            Assert.That(well.transform.position.z, Is.EqualTo(4f).Within(0.05f));
            Assert.That(feet.z, Is.LessThan(3f), "crate " + crate.transform.position);
        }

        [Test]
        public void HeavyThing_StaysAndBlocks()
        {
            var things = new LooseThings(_ground, _region);
            LooseThing rock = Loose(things, new Vector3(0f, 0.6f, 2f), 900f, 1.2f);
            Physics.SyncTransforms();
            Vector3 feet = Walk(new PlayerPush(), things, Vector3.zero, Vector3.forward, 2f);
            Assert.That(rock.transform.position.z, Is.EqualTo(2f).Within(0.001f));
            Assert.That(feet.z, Is.InRange(0.9f, 1.25f));
            Vector3 back = Walk(new PlayerPush(), things, feet, Vector3.back, 0.5f);
            Assert.That(back.z, Is.LessThan(feet.z - 1f), "Nobody sticks to it.");
        }

        [TestCase(3.5f)]
        [TestCase(7.5f)]
        public void ThingAgainstAWall_StopsThePlayer(float pace)
        {
            var things = new LooseThings(_ground, _region);
            LooseThing crate = Loose(things, new Vector3(0f, 0.5f, 2f), 20f, 1f);
            Box("Wall", new Vector3(0f, 1.5f, 3.5f), new Vector3(6f, 3f, 1f)).AddComponent<BoxCollider>();
            Physics.SyncTransforms();
            Vector3 feet = Walk(new PlayerPush(), things, Vector3.zero, Vector3.forward, 3f, pace);
            Assert.That(crate.transform.position.z, Is.LessThan(2.65f), "Not through the wall.");
            Assert.That(feet.z, Is.LessThan(2.1f), "Not through the crate.");
        }

        [Test]
        public void Stack_FallsWhenTheLowerOneIsPushedAway()
        {
            var things = new LooseThings(_ground, _region);
            LooseThing low = Loose(things, new Vector3(0f, 0.4f, 2f), 30f), high = Loose(things, new Vector3(0f, 1.2f, 2f), 5f);
            Physics.SyncTransforms();
            low.Wake();
            Assert.That(high.IsMoving, Is.True);
            low.Body.linearVelocity = new Vector3(9f, 0f, 0f);
            Wait(things, 5f);
            Assert.That(high.transform.position.y, Is.LessThan(0.9f), "It does not hang in the air.");
        }

        /// <summary>Somebody standing at z = 3; returns where they are in the end.</summary>
        private (float person, float crate, float player) PushAgainstSomebody(float crateKilograms, float personKilograms, bool room)
        {
            var things = new LooseThings(_ground, _region);
            LooseThing crate = Loose(things, new Vector3(0f, 0.4f, 1.5f), crateKilograms);
            Vector3 stands = new Vector3(0f, 0f, 3f);
            NpcBody body = NpcBody.Make(0.39f, 1.8f, personKilograms, stands, _ => room);
            _made.Add(body.gameObject);
            Physics.SyncTransforms();
            var push = new PlayerPush();
            Vector3 feet = Vector3.zero;
            for (int i = 0; i < 200; i++)
            {
                Vector3 to = feet + Vector3.forward * (push.Push(feet, Vector3.forward, 3.5f) * Step);
                if (!push.Blocks(to, Vector3.forward)) feet = to;
                push.Follow(feet, true);
                Vector3 shove = body.Shove(stands, Step);
                if (room) stands += shove * Step;
                body.Follow(stands);
                Physics.Simulate(Step);
                things.Step(Step);
                float gap = (stands - crate.Body.worldCenterOfMass).z - 0.4f - 0.39f;
                if (Mathf.Abs(crate.transform.position.x - stands.x) < 0.3f) Assert.That(gap, Is.GreaterThan(-0.1f), "Not through them, step " + i);
            }
            return (stands.z, crate.transform.position.z, feet.z);
        }

        [Test]
        public void PushedThing_TakesAPersonAlong()
        {
            (float person, float crate, float player) = PushAgainstSomebody(15f, 75f, true);
            Assert.That(person, Is.GreaterThan(3.8f));
            Assert.That(crate, Is.LessThan(person));
            Assert.That(player, Is.LessThan(crate));
        }

        [TestCase(75f, false)]
        [TestCase(145f, true)]
        public void PushedThing_StopsAtWhoCannotGiveWay(float kilograms, bool room)
        {
            (float person, float crate, float player) = PushAgainstSomebody(15f, kilograms, room);
            Assert.That(person, Is.EqualTo(3f).Within(0.3f));
            Assert.That(crate, Is.LessThan(2.5f));
            Assert.That(player, Is.LessThan(2f));
        }

        [Test]
        public void SlidingThing_StopsAtAPerson_AndShovesThemALittle()
        {
            var things = new LooseThings(_ground, _region);
            LooseThing crate = Loose(things, new Vector3(0f, 0.4f, 0f), 30f);
            Vector3 stands = new Vector3(0f, 0f, 2f);
            NpcBody body = NpcBody.Make(0.39f, 1.8f, 75f, stands, _ => true);
            _made.Add(body.gameObject);
            Physics.SyncTransforms();
            crate.Wake();
            crate.Body.linearVelocity = new Vector3(0f, 0f, 6f);
            for (int i = 0; i < 150; i++)
            {
                stands += body.Shove(stands, Step) * Step;
                body.Follow(stands);
                Physics.Simulate(Step);
                things.Step(Step);
            }
            Assert.That(crate.transform.position.z, Is.LessThan(stands.z - 0.6f));
            Assert.That(stands.z, Is.InRange(2.01f, 2.8f));
        }

        [Test]
        public void MovingThing_PushesARestingOne()
        {
            var things = new LooseThings(_ground, _region);
            LooseThing first = Loose(things, new Vector3(0f, 0.4f, 0f), 30f), second = Loose(things, new Vector3(0f, 0.4f, 1.5f), 10f);
            Physics.SyncTransforms();
            first.Wake();
            first.Body.linearVelocity = new Vector3(0f, 0f, 6f);
            Wait(things, 3f);
            Assert.That(second.transform.position.z, Is.GreaterThan(1.7f));
            Assert.That(second.WasMoved, Is.True);
        }

        [Test]
        public void Ragdoll_FallsHoldsTogetherAndStandsUp()
        {
            (GameObject body, Transform[] bones) = Person();
            var upright = new List<Quaternion>();
            var lengths = new List<float>();
            foreach (Transform bone in bones) upright.Add(bone.localRotation);
            for (int i = 1; i < bones.Length; i++) lengths.Add(Vector3.Distance(bones[i].position, bones[i].parent.position));
            CharacterRagdoll ragdoll = body.AddComponent<CharacterRagdoll>();
            Assert.That(ragdoll.Fall(new Vector3(0f, 1f, -2.5f)), Is.True);
            Assert.That(ragdoll.LimbCount, Is.InRange(8, bones.Length));
            float fastest = 0f;
            for (float t = 0f; t < 4f; t += Step)
            {
                Physics.Simulate(Step);
                fastest = Mathf.Max(fastest, ragdoll.Speed);
            }
            Assert.That(fastest, Is.LessThan(12f), "It falls, it does not explode.");
            Assert.That(ragdoll.Hips.y, Is.InRange(0f, 0.5f), "It lies on the ground.");
            Assert.That(ragdoll.Speed, Is.LessThan(0.4f), "It lies still.");
            for (int i = 1; i < bones.Length; i++)
                Assert.That(Vector3.Distance(bones[i].position, bones[i].parent.position), Is.EqualTo(lengths[i - 1]).Within(0.08f), bones[i].name);

            Vector3 lying = ragdoll.Hips;
            ragdoll.Rise(() => body.transform.position = new Vector3(lying.x, 0f, lying.z));
            Assert.That((ragdoll.Hips - lying).magnitude, Is.LessThan(0.01f), "No jump when it starts to get up.");
            Assert.That(ragdoll.IsDown, Is.False);
            Assert.That(body.GetComponentsInChildren<Rigidbody>(), Is.Empty);
            Assert.That(body.GetComponentsInChildren<Collider>(), Is.Empty);
        }

        /// <summary>A skinned stick figure: 1.7 m, a box of skin around every bone.</summary>
        private (GameObject, Transform[]) Person()
        {
            var root = new GameObject("Person");
            _made.Add(root);
            var at = new (string name, int parent, Vector3 place)[]
            {
                ("hips", -1, new Vector3(0f, 0.95f, 0f)), ("spine", 0, new Vector3(0f, 1.15f, 0f)), ("chest", 1, new Vector3(0f, 1.35f, 0f)), ("head", 2, new Vector3(0f, 1.52f, 0f)),
                ("arm l", 2, new Vector3(-0.2f, 1.4f, 0f)), ("fore l", 4, new Vector3(-0.3f, 1.15f, 0f)), ("hand l", 5, new Vector3(-0.35f, 0.9f, 0.02f)),
                ("arm r", 2, new Vector3(0.2f, 1.4f, 0f)), ("fore r", 7, new Vector3(0.3f, 1.15f, 0f)), ("hand r", 8, new Vector3(0.35f, 0.9f, 0.02f)),
                ("leg l", 0, new Vector3(-0.1f, 0.9f, 0f)), ("shin l", 10, new Vector3(-0.1f, 0.5f, 0.02f)), ("foot l", 11, new Vector3(-0.1f, 0.08f, 0f)),
                ("leg r", 0, new Vector3(0.1f, 0.9f, 0f)), ("shin r", 13, new Vector3(0.1f, 0.5f, 0.02f)), ("foot r", 14, new Vector3(0.1f, 0.08f, 0f))
            };
            var bones = new Transform[at.Length];
            var corners = new List<Vector3>();
            var weights = new List<BoneWeight>();
            var faces = new List<int>();
            for (int i = 0; i < at.Length; i++)
            {
                bones[i] = new GameObject(at[i].name).transform;
                bones[i].SetParent(at[i].parent < 0 ? root.transform : bones[at[i].parent], false);
                bones[i].position = at[i].place;
                faces.AddRange(new[] { corners.Count, corners.Count + 1, corners.Count + 2 });
                for (int c = 0; c < 8; c++)
                {
                    corners.Add(at[i].place + new Vector3((c & 1) == 0 ? -0.06f : 0.06f, (c & 2) == 0 ? -0.1f : 0.1f, (c & 4) == 0 ? -0.06f : 0.06f));
                    weights.Add(new BoneWeight { boneIndex0 = i, weight0 = 1f });
                }
            }
            var mesh = new Mesh { vertices = corners.ToArray(), triangles = faces.ToArray(), boneWeights = weights.ToArray() };
            mesh.bindposes = System.Array.ConvertAll(bones, b => b.worldToLocalMatrix);
            var skin = new GameObject("Skin").AddComponent<SkinnedMeshRenderer>();
            skin.transform.SetParent(root.transform, false);
            skin.sharedMesh = mesh;
            skin.bones = bones;
            return (root, bones);
        }
    }
}
