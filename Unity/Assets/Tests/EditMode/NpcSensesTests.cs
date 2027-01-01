using System.Collections.Generic;
using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>The NPC's hearing circle, sight cone, and the action choice from probabilities.</summary>
    public sealed class NpcSensesTests
    {
        [Test]
        public void HearsAllRoundWithinTwoMetres()
        {
            Assert.IsTrue(NpcSenses.Hears(Vector3.zero, new Vector3(-1.9f, 0f, 0f)));
            Assert.IsTrue(NpcSenses.Hears(Vector3.zero, new Vector3(0f, 0f, -1.5f)), "behind counts");
            Assert.IsFalse(NpcSenses.Hears(Vector3.zero, new Vector3(0f, 0f, 2.5f)));
        }

        [Test]
        public void SeesInFrontUpToTwelveMetres()
        {
            Assert.IsTrue(NpcSenses.InSightCone(Vector3.zero, 0f, new Vector3(0f, 0f, 11.9f)));
            Assert.IsFalse(NpcSenses.InSightCone(Vector3.zero, 0f, new Vector3(0f, 0f, 12.5f)));
        }

        [Test]
        public void ConeIsFiftyDegreesEitherSide()
        {
            float r = 8f;
            Vector3 at45 = new Vector3(Mathf.Sin(45f * Mathf.Deg2Rad), 0f, Mathf.Cos(45f * Mathf.Deg2Rad)) * r;
            Vector3 at60 = new Vector3(Mathf.Sin(60f * Mathf.Deg2Rad), 0f, Mathf.Cos(60f * Mathf.Deg2Rad)) * r;
            Assert.IsTrue(NpcSenses.InSightCone(Vector3.zero, 0f, at45));
            Assert.IsFalse(NpcSenses.InSightCone(Vector3.zero, 0f, at60));
        }

        [Test]
        public void HeadingTurnsTheCone()
        {
            // Facing +X (yaw 90) in the save's convention: a target on +X is in front, +Z is to the side.
            Assert.IsTrue(NpcSenses.InSightCone(Vector3.zero, 90f, new Vector3(8f, 0f, 0f)));
            Assert.IsFalse(NpcSenses.InSightCone(Vector3.zero, 90f, new Vector3(0f, 0f, 8f)));
        }

        [Test]
        public void WallBlocksSightButNotHearing()
        {
            Vector3 inFrontFar = new Vector3(0f, 0f, 8f);
            Vector3 behindNear = new Vector3(0f, 0f, -1f);
            Assert.IsFalse(NpcSenses.Perceives(Vector3.zero, 0f, inFrontFar, sightBlockedByWall: true));
            Assert.IsTrue(NpcSenses.Perceives(Vector3.zero, 0f, behindNear, sightBlockedByWall: true));
        }
    }
}
