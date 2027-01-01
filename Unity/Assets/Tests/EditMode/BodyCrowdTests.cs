using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    public sealed class BodyCrowdTests
    {
        private static BodyCrowd.Body Person(float x, float z, float kilograms = 75f, bool stays = false) =>
            new BodyCrowd.Body { At = new Vector2(x, z), Radius = 0.4f, Kilograms = kilograms, Stays = stays };

        [Test]
        public void Overlapping_ArePushedApart_TheLighterOneMore()
        {
            var crowd = new BodyCrowd();
            crowd.Add(Person(0f, 0f, 150f));
            crowd.Add(Person(0.5f, 0f, 50f));
            crowd.Separate(1f);
            Assert.That(Vector2.Distance(crowd.PositionOf(0), crowd.PositionOf(1)), Is.EqualTo(0.8f).Within(0.01f));
            Assert.That(crowd.PushOn(1).magnitude, Is.EqualTo(3f * crowd.PushOn(0).magnitude).Within(0.01f));
        }

        [Test]
        public void WhoStays_IsNotMoved_AndNobodyJumps()
        {
            var crowd = new BodyCrowd();
            crowd.Add(Person(0f, 0f, 75f, true));
            crowd.Add(Person(0.1f, 0f));
            crowd.Separate(0.1f);
            Assert.That(crowd.PushOn(0), Is.EqualTo(Vector2.zero));
            Assert.That(crowd.PushOn(1).magnitude, Is.EqualTo(0.1f).Within(0.001f));
        }

        [Test]
        public void SameSpot_AndFarAbove()
        {
            var crowd = new BodyCrowd();
            for (int i = 0; i < 20; i++) crowd.Add(Person(1f, 1f));
            for (int i = 0; i < 300; i++) Again(crowd, 20);
            for (int i = 0; i < 20; i++)
                for (int j = i + 1; j < 20; j++) Assert.That(Vector2.Distance(crowd.PositionOf(i), crowd.PositionOf(j)), Is.GreaterThan(0.7f));

            crowd.Clear();
            crowd.Add(Person(0f, 0f));
            BodyCrowd.Body upstairs = Person(0f, 0f);
            upstairs.Height = 3f;
            crowd.Add(upstairs);
            crowd.Separate(1f);
            Assert.That(crowd.PushOn(0), Is.EqualTo(Vector2.zero));
        }

        private static void Again(BodyCrowd crowd, int count)
        {
            var at = new Vector2[count];
            for (int i = 0; i < count; i++) at[i] = crowd.PositionOf(i);
            crowd.Clear();
            for (int i = 0; i < count; i++) crowd.Add(Person(at[i].x, at[i].y));
            crowd.Separate(0.2f);
        }

        [Test]
        public void HeadOn_TheySlipPastEachOther()
        {
            Vector2 a = new Vector2(-3f, 0f), b = new Vector2(3f, 0f);
            var crowd = new BodyCrowd();
            for (int i = 0; i < 400; i++)
            {
                Vector2 toRight = (new Vector2(3f, 0f) - a).normalized * 3f, toLeft = (new Vector2(-3f, 0f) - b).normalized * 3f;
                a += Vector2.ClampMagnitude(toRight, 3f) * 0.016f;
                b += Vector2.ClampMagnitude(toLeft, 3f) * 0.016f;
                crowd.Clear();
                BodyCrowd.Body one = Person(a.x, a.y), two = Person(b.x, b.y);
                one.Velocity = toRight;
                two.Velocity = toLeft;
                crowd.Add(one);
                crowd.Add(two);
                crowd.Separate(0.13f);
                a = crowd.PositionOf(0);
                b = crowd.PositionOf(1);
                Assert.That(Vector2.Distance(a, b), Is.GreaterThan(0.7f));
            }
            Assert.That(a.x, Is.GreaterThan(2f));
            Assert.That(b.x, Is.LessThan(-2f));
        }

        [Test]
        public void Sizes_FitStrikeAndTalkDistance()
        {
            var person = new CharacterRecord { Scale = new Vec3Data(0.85f, 1.8f, 0.7f) };
            var monster = new CharacterRecord { Scale = new Vec3Data(1.15f, 1.55f, 1.15f) };
            Assert.That(BodyCrowd.KilogramsOf(person), Is.EqualTo(75f).Within(2f));
            Assert.That(BodyCrowd.KilogramsOf(monster), Is.GreaterThan(120f));
            Assert.That(2f * BodyCrowd.RadiusOf(new CharacterRecord { Scale = new Vec3Data(5f, 5f, 5f) }), Is.LessThan(1.36f), "Two giants still reach each other.");
        }
    }
}
