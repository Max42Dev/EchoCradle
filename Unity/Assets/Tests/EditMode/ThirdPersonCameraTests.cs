using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>
    /// Exploration mouse look: orbit limits, zoom, pivot follow and snapping, pull-in at
    /// obstacles, character turning, and when the cursor may be captured.
    /// </summary>
    public sealed class ThirdPersonCameraTests
    {
        private ThirdPersonCameraSettings _settings;
        private ThirdPersonCamera _camera;

        [SetUp]
        public void SetUp()
        {
            _settings = ScriptableObject.CreateInstance<ThirdPersonCameraSettings>();
            _camera = new ThirdPersonCamera(_settings);
        }

        [TearDown]
        public void TearDown() => Object.DestroyImmediate(_settings);

        [Test]
        public void StartsBehindThePlayerAtTheDefaultPitchAndZoom()
        {
            Assert.That(_camera.Yaw, Is.EqualTo(0f));
            Assert.That(_camera.Pitch, Is.EqualTo(_settings.DefaultPitch));
            Assert.That(_camera.Distance, Is.EqualTo(_settings.DefaultDistance));
            // Looking along +Z, so the camera sits on the -Z side, above the pivot.
            Assert.That(_camera.BackDirection.z, Is.LessThan(0f));
            Assert.That(_camera.BackDirection.y, Is.GreaterThan(0f));
        }

        [Test]
        public void MouseXTurnsAndWrapsTheHeading()
        {
            _camera.Look(10f / _settings.MouseSensitivity, 0f);
            Assert.That(_camera.Yaw, Is.EqualTo(10f).Within(1e-3f));
            _camera.Look(-20f / _settings.MouseSensitivity, 0f);
            Assert.That(_camera.Yaw, Is.EqualTo(350f).Within(1e-3f));
        }

        [Test]
        public void MouseUpLooksUpAndPitchStaysWithinLimits()
        {
            float before = _camera.Pitch;
            _camera.Look(0f, 1f);
            Assert.That(_camera.Pitch, Is.LessThan(before), "Mouse up lowers the pitch (looks up) without invert.");
            _camera.Look(0f, 1000f);
            Assert.That(_camera.Pitch, Is.EqualTo(_settings.MinPitch));
            _camera.Look(0f, -1000f);
            Assert.That(_camera.Pitch, Is.EqualTo(_settings.MaxPitch));
        }

        [Test]
        public void ZoomIsClamped()
        {
            _camera.Zoom(1000f);
            Assert.That(_camera.Distance, Is.EqualTo(_settings.MinDistance));
            _camera.Zoom(-1000f);
            Assert.That(_camera.Distance, Is.EqualTo(_settings.MaxDistance));
        }

        [Test]
        public void WasdIsRelativeToTheCameraHeading()
        {
            _camera.SetYaw(90f);
            Vector3 forward = _camera.FlatRotation * Vector3.forward;
            Assert.That(forward.x, Is.EqualTo(1f).Within(1e-4f), "W walks toward +X when the camera looks along +X.");
            Assert.That(ThirdPersonCamera.HeadingOf(forward), Is.EqualTo(90f).Within(1e-3f));
        }

        [Test]
        public void PivotSnapsFirstThenTrailsThePlayer()
        {
            Vector3 first = _camera.UpdatePivot(Vector3.zero, 0.016f);
            Assert.That(first, Is.EqualTo(Vector3.up * _settings.PivotHeight));

            Vector3 trailing = _camera.UpdatePivot(new Vector3(1f, 0f, 0f), 0.016f);
            Assert.That(trailing.x, Is.GreaterThan(0f).And.LessThan(1f), "A small step is followed smoothly.");

            for (int i = 0; i < 200; i++) _camera.UpdatePivot(new Vector3(1f, 0f, 0f), 0.016f);
            Assert.That(_camera.Pivot.x, Is.EqualTo(1f).Within(1e-3f), "The pivot catches up.");
        }

        [Test]
        public void AJumpLikeTravelSnapsTheCamera()
        {
            _camera.UpdatePivot(Vector3.zero, 0.016f);
            Vector3 far = new Vector3(_settings.SnapDistance + 5f, 0f, 0f);
            Vector3 pivot = _camera.UpdatePivot(far, 0.016f);
            Assert.That(pivot, Is.EqualTo(far + Vector3.up * _settings.PivotHeight));
        }

        [Test]
        public void ObstaclesPullTheCameraInAtOnceAndItEasesBackOut()
        {
            _camera.UpdatePivot(Vector3.zero, 0.016f);
            Vector3 clear = _camera.PlaceCamera(float.PositiveInfinity, 0.016f);
            Assert.That(Vector3.Distance(clear, _camera.Pivot), Is.EqualTo(_camera.Distance).Within(1e-3f));

            _camera.PlaceCamera(1.5f, 0.016f);
            Assert.That(_camera.CurrentDistance, Is.EqualTo(1.5f), "Never shows the inside of a wall.");

            _camera.PlaceCamera(float.PositiveInfinity, 0.016f);
            Assert.That(_camera.CurrentDistance, Is.GreaterThan(1.5f).And.LessThan(_camera.Distance));
            for (int i = 0; i < 300; i++) _camera.PlaceCamera(float.PositiveInfinity, 0.016f);
            Assert.That(_camera.CurrentDistance, Is.EqualTo(_camera.Distance).Within(1e-3f));
        }

        [Test]
        public void CameraLooksAtThePivot()
        {
            _camera.Look(37f, -4f);
            _camera.UpdatePivot(new Vector3(3f, 0f, -2f), 0.016f);
            Vector3 position = _camera.PlaceCamera(float.PositiveInfinity, 0.016f);
            Vector3 toPivot = (_camera.Pivot - position).normalized;
            Assert.That(Vector3.Dot(toPivot, _camera.Rotation * Vector3.forward), Is.EqualTo(1f).Within(1e-4f));
        }

        [Test]
        public void CharacterTurnsTheShortWayAtACappedSpeed()
        {
            float yaw = ThirdPersonCamera.TurnToward(350f, 10f, 100f, 0.1f);
            Assert.That(yaw, Is.EqualTo(0f).Within(1e-3f), "350 -> 10 turns +10 through 0, not -340.");
            Assert.That(ThirdPersonCamera.TurnToward(0f, 90f, 1000f, 1f), Is.EqualTo(90f).Within(1e-3f), "No overshoot.");
        }

        [TestCase(135.5f, ExpectedResult = 135.5f)]
        [TestCase(-90f, ExpectedResult = 270f)]
        [TestCase(720f, ExpectedResult = 0f)]
        [TestCase(float.NaN, ExpectedResult = 0f)]
        [TestCase(float.PositiveInfinity, ExpectedResult = 0f)]
        public float SavedFacingIsWrappedAndNonNumbersFallBackToNorth(float saved) => ThirdPersonCamera.SanitizeYaw(saved);

        [TestCase(true, true, true, false, false, false, false, false, ExpectedResult = true)]
        [TestCase(false, true, true, false, false, false, false, false, ExpectedResult = false)] // Tab / Esc
        [TestCase(true, false, true, false, false, false, false, false, ExpectedResult = false)] // menu / loading
        [TestCase(true, true, false, false, false, false, false, false, ExpectedResult = false)] // window unfocused
        [TestCase(true, true, true, true, false, false, false, false, ExpectedResult = false)] // sheet / inventory / god mode
        [TestCase(true, true, true, false, true, false, false, false, ExpectedResult = false)] // typing
        [TestCase(true, true, true, false, false, true, false, false, ExpectedResult = false)] // Alt held
        [TestCase(true, true, true, false, false, false, true, false, ExpectedResult = false)] // play-test close-up
        [TestCase(true, true, true, false, false, false, false, true, ExpectedResult = false)] // smoke run
        public bool CursorIsCapturedOnlyWhileFreelyExploring(
            bool mouseLook, bool exploring, bool focused, bool hudOpen, bool typing, bool altHeld, bool overridden, bool automated) =>
            ThirdPersonCamera.ShouldCaptureCursor(mouseLook, exploring, focused, hudOpen, typing, altHeld, overridden, automated);
    }
}
