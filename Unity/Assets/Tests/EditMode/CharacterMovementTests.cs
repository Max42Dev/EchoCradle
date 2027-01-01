using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>
    /// Walking, running and jumping: which part of a generated clip loops or plays, the jump arc,
    /// and endless mouse look for local (relative) and remote-desktop (absolute) pointers.
    /// </summary>
    public sealed class CharacterMovementTests
    {
        private const float Step = 0.05f;
        private static readonly Vector2 Window = new Vector2(1280f, 720f);

        /// <summary>
        /// A generated "walk": stands for <paramref name="still"/> frames, then swings two bones with
        /// a <paramref name="period"/>-frame gait cycle, and for the last <paramref name="drift"/>
        /// frames keeps swinging while the hips climb (like MoMask's walks drifting at the end).
        /// </summary>
        private static (Quaternion[][] poses, float[] heights) WalkLikeClip(int still, int period, int cycles, int drift)
        {
            int n = still + period * cycles + drift;
            var poses = new Quaternion[n][];
            var heights = new float[n];
            for (int i = 0; i < n; i++)
            {
                float phase = i < still ? 0f : 2f * Mathf.PI * (i - still) / period;
                float swing = i < still ? 0f : 35f * Mathf.Sin(phase);
                poses[i] = new[]
                {
                    Quaternion.AngleAxis(swing, Vector3.right),
                    Quaternion.AngleAxis(-swing, Vector3.right),
                    Quaternion.AngleAxis(10f * Mathf.Cos(phase), Vector3.up)
                };
                heights[i] = 0.9f + (i >= n - drift ? 0.02f * (i - (n - drift)) : 0f);
            }
            return (poses, heights);
        }

        [Test]
        public void LoopSkipsTheStandingStartAndTheDriftAndSpansWholeGaitCycles()
        {
            const int still = 30, period = 24, cycles = 3, drift = 20;
            (Quaternion[][] poses, float[] heights) = WalkLikeClip(still, period, cycles, drift);

            ClipWindow loop = CharacterClipAnalysis.FindLoop(poses, heights, Step);

            Assert.That(loop.Start, Is.GreaterThanOrEqualTo(still * Step - 1e-4f), "starts after standing still");
            Assert.That(loop.End, Is.LessThanOrEqualTo((still + period * cycles) * Step + 1e-4f), "ends before the drift");
            float cyclesInLoop = loop.Length / (period * Step);
            Assert.That(cyclesInLoop, Is.EqualTo(Mathf.Round(cyclesInLoop)).Within(0.05f), "whole gait cycles: " + loop);
            Assert.That(loop.Length, Is.GreaterThanOrEqualTo(CharacterClipAnalysis.MinLoopSeconds));
        }

        [Test]
        public void ALoopNeverTakesHalfAStride()
        {
            // Mirrored legs half a cycle apart look alike per bone pair only when swapped; the
            // analysis compares bone by bone, so the loop must be a full cycle.
            (Quaternion[][] poses, float[] heights) = WalkLikeClip(10, 30, 3, 0);
            ClipWindow loop = CharacterClipAnalysis.FindLoop(poses, heights, Step);
            Assert.That(loop.Length, Is.GreaterThanOrEqualTo(30 * Step - 1e-4f), loop.ToString());
        }

        [Test]
        public void AClipWithoutMotionLoopsWhole()
        {
            var poses = new Quaternion[40][];
            for (int i = 0; i < poses.Length; i++) poses[i] = new[] { Quaternion.identity };
            ClipWindow loop = CharacterClipAnalysis.FindLoop(poses, new float[40], Step);
            Assert.That(loop.Start, Is.EqualTo(0f));
            Assert.That(loop.End, Is.EqualTo(39 * Step).Within(1e-4f));
        }

        /// <summary>Stands, jumps (busy frames 20..40, hips highest at 32), stands, then fidgets a little.</summary>
        private static (Quaternion[][] poses, float[] heights) JumpLikeClip()
        {
            const int n = 80;
            var poses = new Quaternion[n][];
            var heights = new float[n];
            for (int i = 0; i < n; i++)
            {
                float bend = i >= 20 && i <= 40 ? 60f * Mathf.Sin(Mathf.PI * (i - 20) / 20f) * ((i % 2) == 0 ? 1f : 0.6f) : 0f;
                if (i >= 65) bend = 3f * Mathf.Sin(i); // small fidget
                poses[i] = new[] { Quaternion.AngleAxis(bend, Vector3.right), Quaternion.AngleAxis(bend * 0.5f, Vector3.forward) };
                heights[i] = 0.9f + (i >= 26 && i <= 38 ? 0.3f * Mathf.Sin(Mathf.PI * (i - 26) / 12f) : 0f);
            }
            return (poses, heights);
        }

        [Test]
        public void OneShotsPlayTheirMainBurstAndJumpsFindTheirApex()
        {
            (Quaternion[][] poses, float[] heights) = JumpLikeClip();
            ClipWindow burst = CharacterClipAnalysis.FindBurst(poses, Step, 0.15f);
            Assert.That(burst.Start, Is.InRange(0.6f, 1.05f), burst.ToString());
            Assert.That(burst.End, Is.InRange(1.95f, 2.4f), burst.ToString());

            float apex = CharacterClipAnalysis.FindApex(heights, burst, Step);
            Assert.That(apex, Is.EqualTo(32 * Step).Within(1e-4f));
        }

        [Test]
        public void JumpWindowCentresTheApexOnTheAirTimeAndStaysInsideTheBurst()
        {
            var burst = new ClipWindow(0.5f, 2.5f);
            ClipWindow w = CharacterClipAnalysis.JumpWindow(burst, 1.5f, 0.6f);
            Assert.That(w.Start, Is.EqualTo(1.5f - 0.3f - 0.05f).Within(1e-4f));
            Assert.That(w.End, Is.EqualTo(1.5f + 0.3f + 0.35f).Within(1e-4f));

            ClipWindow tight = CharacterClipAnalysis.JumpWindow(new ClipWindow(1.4f, 1.7f), 1.5f, 1f);
            Assert.That(tight.Start, Is.EqualTo(1.4f));
            Assert.That(tight.End, Is.EqualTo(1.7f));
        }

        [Test]
        public void JumpReachesItsHeightAndLandsAfterItsAirTime()
        {
            var settings = ScriptableObject.CreateInstance<ThirdPersonCameraSettings>();
            try
            {
                float v = settings.JumpSpeed, g = settings.Gravity;
                Assert.That(v * v / (2f * g), Is.EqualTo(settings.JumpHeight).Within(1e-4f));
                Assert.That(settings.JumpAirSeconds, Is.EqualTo(2f * v / g).Within(1e-4f));
                Assert.That(settings.RunSpeed, Is.GreaterThan(settings.WalkSpeed));
            }
            finally
            {
                Object.DestroyImmediate(settings);
            }
        }

        [Test]
        public void ARelativePointerIsRecentredBeforeItReachesTheEdge()
        {
            var pointer = new MouseLookPointer();
            Assert.That(pointer.Step(Window * 0.5f, Window, 0f), Is.False);
            Assert.That(pointer.Step(new Vector2(800f, 360f), Window, 0.02f), Is.False, "still near the centre");
            Assert.That(pointer.Step(new Vector2(1000f, 360f), Window, 0.04f), Is.True, "past a quarter of the width");
            // The warp took: the cursor is at the centre and keeps moving from there.
            Assert.That(pointer.Step(new Vector2(660f, 360f), Window, 0.06f), Is.False);
            Assert.That(pointer.Step(new Vector2(700f, 360f), Window, 0.08f), Is.False);
            Assert.That(pointer.IsAbsolute, Is.False);
            Assert.That(pointer.EdgeTurn(new Vector2(0f, 360f), Window), Is.EqualTo(0f), "a relative pointer never edge-turns");
        }

        [Test]
        public void ARemotePointerThatJumpsBackAfterARecentreTurnsAtTheEdges()
        {
            var pointer = new MouseLookPointer();
            pointer.Step(Window * 0.5f, Window, 0f);
            Assert.That(pointer.Step(new Vector2(1100f, 360f), Window, 0.02f), Is.True);
            // The next remote event puts the cursor back where the viewer's pointer is.
            Assert.That(pointer.Step(new Vector2(1110f, 360f), Window, 0.04f), Is.False);
            Assert.That(pointer.IsAbsolute, Is.True);
            Assert.That(pointer.Step(new Vector2(1270f, 360f), Window, 0.06f), Is.False, "no more recentring");

            Assert.That(pointer.EdgeTurn(new Vector2(1279f, 360f), Window), Is.EqualTo(1f).Within(0.02f));
            Assert.That(pointer.EdgeTurn(new Vector2(0f, 360f), Window), Is.EqualTo(-1f));
            Assert.That(pointer.EdgeTurn(new Vector2(640f, 360f), Window), Is.EqualTo(0f));
            float halfIn = pointer.EdgeTurn(new Vector2(MouseLookPointer.EdgeFraction * Window.x * 0.5f, 360f), Window);
            Assert.That(halfIn, Is.EqualTo(-0.5f).Within(1e-4f));
        }

        [Test]
        public void MinimisingTheWindowIsNotARemotePointer()
        {
            var pointer = new MouseLookPointer();
            var minimised = new Vector2(32001f, -31312f); // what Unity reports for a minimised window
            pointer.Step(Window * 0.5f, Window, 0f);
            Assert.That(pointer.Step(minimised, Window, 0.02f), Is.False);
            Assert.That(pointer.Step(minimised, Window, 0.04f), Is.False);
            Assert.That(pointer.IsAbsolute, Is.False);
            // Restored with the cursor in a corner: pulled back to the centre, and no turning by itself.
            Assert.That(pointer.Step(new Vector2(0f, 719f), Window, 0.06f), Is.True);
            Assert.That(pointer.Step(Window * 0.5f, Window, 0.08f), Is.False);
            Assert.That(pointer.EdgeTurn(new Vector2(0f, 719f), Window), Is.EqualTo(0f));
        }

        [Test]
        public void AJumpBackLongAfterTheRecentreIsJustMovement()
        {
            var pointer = new MouseLookPointer();
            pointer.Step(Window * 0.5f, Window, 0f);
            Assert.That(pointer.Step(new Vector2(1100f, 360f), Window, 0.02f), Is.True);
            pointer.Step(Window * 0.5f, Window, 0.04f);
            pointer.Step(new Vector2(1100f, 360f), Window, 0.04f + MouseLookPointer.DetectSeconds + 0.1f);
            Assert.That(pointer.IsAbsolute, Is.False);
        }
    }
}
