using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    public sealed class SquashTests
    {
        [TestCase(1f / 20f)]
        [TestCase(1f / 60f)]
        [TestCase(1f / 200f)]
        public void Body_GivesWayAndComesBackToItsSize(float frame)
        {
            var body = new GameObject("Body");
            try
            {
                body.transform.localScale = new Vector3(2f, 3f, 2f);
                var squash = new Squash();
                squash.Step(body.transform, frame);
                squash.Push(-1f);
                float lowest = 0f;
                for (float t = 0f; t < 2f; t += frame)
                {
                    squash.Step(body.transform, frame);
                    lowest = Mathf.Min(lowest, squash.Value);
                    Vector3 s = body.transform.localScale;
                    Assert.That(s.x * s.y * s.z, Is.EqualTo(12f).Within(0.01f), "keeps its volume");
                }
                Assert.That(lowest, Is.InRange(-0.22f, -0.05f));
                Assert.That(body.transform.localScale, Is.EqualTo(new Vector3(2f, 3f, 2f)));
            }
            finally { Object.DestroyImmediate(body); }
        }

        [Test]
        public void NextBody_LeavesTheFirstAsItWas()
        {
            var first = new GameObject("First");
            var second = new GameObject("Second");
            try
            {
                var squash = new Squash();
                squash.Step(first.transform, 0.02f);
                squash.Push(-1f);
                squash.Step(first.transform, 0.05f);
                Assert.That(first.transform.localScale, Is.Not.EqualTo(Vector3.one));
                squash.Step(second.transform, 0.02f);
                Assert.That(first.transform.localScale, Is.EqualTo(Vector3.one));
            }
            finally { Object.DestroyImmediate(first); Object.DestroyImmediate(second); }
        }
    }
}
