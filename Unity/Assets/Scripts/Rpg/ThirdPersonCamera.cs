using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Exploration camera state: mouse yaw/pitch, zoom, a damped pivot that trails the
    /// player, and pull-in when solid geometry blocks the view. Plain C# (no scene access)
    /// so the math is unit-testable; the controller does the input reads and the sphere cast.
    /// </summary>
    public sealed class ThirdPersonCamera
    {
        private readonly ThirdPersonCameraSettings _settings;
        private Vector3 _pivot;
        private bool _hasPivot;
        private float _currentDistance;

        public ThirdPersonCamera(ThirdPersonCameraSettings settings)
        {
            _settings = settings;
            Pitch = Mathf.Clamp(settings.DefaultPitch, settings.MinPitch, settings.MaxPitch);
            Distance = Mathf.Clamp(settings.DefaultDistance, settings.MinDistance, settings.MaxDistance);
            _currentDistance = Distance;
        }

        /// <summary>Camera heading in degrees, 0 = looking along +Z, in [0, 360).</summary>
        public float Yaw { get; private set; }
        public float Pitch { get; private set; }
        /// <summary>Wanted zoom; the camera may sit closer while something blocks the view.</summary>
        public float Distance { get; private set; }
        public float CurrentDistance => _currentDistance;
        public Vector3 Pivot => _pivot;
        public Quaternion Rotation => Quaternion.Euler(Pitch, Yaw, 0f);
        /// <summary>Unit direction from the pivot to the camera.</summary>
        public Vector3 BackDirection => Rotation * Vector3.back;
        /// <summary>Ground-plane rotation used to turn WASD into world directions.</summary>
        public Quaternion FlatRotation => Quaternion.Euler(0f, Yaw, 0f);

        /// <summary>Applies one frame of mouse axis input (Mouse X / Mouse Y).</summary>
        public void Look(float mouseX, float mouseY)
        {
            float s = _settings.MouseSensitivity;
            Turn(mouseX * s);
            float dy = _settings.InvertY ? mouseY : -mouseY;
            Pitch = Mathf.Clamp(Pitch + dy * s, _settings.MinPitch, _settings.MaxPitch);
        }

        public void Turn(float degrees) => Yaw = Mathf.Repeat(Yaw + degrees, 360f);

        public void SetYaw(float degrees) => Yaw = Mathf.Repeat(degrees, 360f);

        /// <summary>Applies one frame of scroll-wheel input (positive zooms in).</summary>
        public void Zoom(float scroll) =>
            Distance = Mathf.Clamp(Distance - scroll * _settings.ZoomStep, _settings.MinDistance, _settings.MaxDistance);

        /// <summary>Next frame starts exactly at the player (new region, loaded save).</summary>
        public void Snap() => _hasPivot = false;

        /// <summary>The world was moved under the player: the view does not notice.</summary>
        public void Shift(Vector3 by) => _pivot += by;

        /// <summary>Moves the orbit pivot toward the player's feet + pivot height and returns it.</summary>
        public Vector3 UpdatePivot(Vector3 playerFeet, float deltaTime)
        {
            Vector3 target = playerFeet + Vector3.up * _settings.PivotHeight;
            float snap = _settings.SnapDistance;
            if (!_hasPivot || (target - _pivot).sqrMagnitude > snap * snap)
            {
                _pivot = target;
                _currentDistance = Distance;
                _hasPivot = true;
            }
            else
            {
                _pivot = Vector3.Lerp(_pivot, target, Damp(_settings.FollowSharpness, deltaTime));
            }
            return _pivot;
        }

        /// <summary>
        /// Places the camera behind the pivot. <paramref name="freeDistance"/> is how far the view
        /// ray is clear (pass <see cref="float.PositiveInfinity"/> when nothing blocks it): the camera
        /// jumps in at once so it never shows the inside of a wall, and eases back out afterwards.
        /// </summary>
        public Vector3 PlaceCamera(float freeDistance, float deltaTime)
        {
            float wanted = Mathf.Min(Distance, Mathf.Max(0f, freeDistance));
            _currentDistance = wanted < _currentDistance
                ? wanted
                : Mathf.Lerp(_currentDistance, wanted, Damp(_settings.DistanceRecoverSharpness, deltaTime));
            return _pivot + BackDirection * _currentDistance;
        }

        /// <summary>Turns a heading toward a target heading at a capped angular speed.</summary>
        public static float TurnToward(float currentYaw, float targetYaw, float degreesPerSecond, float deltaTime) =>
            Mathf.Repeat(Mathf.MoveTowardsAngle(currentYaw, targetYaw, degreesPerSecond * deltaTime), 360f);

        /// <summary>A heading read from a save (untrusted): wrapped to [0, 360), 0 when not a number.</summary>
        public static float SanitizeYaw(float yaw) =>
            float.IsNaN(yaw) || float.IsInfinity(yaw) ? 0f : Mathf.Repeat(yaw, 360f);

        /// <summary>Heading (degrees, 0 = +Z) of a ground-plane direction.</summary>
        public static float HeadingOf(Vector3 direction) =>
            Mathf.Repeat(Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg, 360f);

        /// <summary>
        /// Whether the mouse steers the camera (cursor locked and hidden). The cursor is freed
        /// whenever the player needs it for the HUD.
        /// </summary>
        public static bool ShouldCaptureCursor(
            bool mouseLookEnabled, bool exploring, bool applicationFocused, bool hudPanelOpen,
            bool typing, bool freeCursorHeld, bool cameraOverridden, bool automated) =>
            mouseLookEnabled && exploring && applicationFocused && !hudPanelOpen &&
            !typing && !freeCursorHeld && !cameraOverridden && !automated;

        /// <summary>Frame-rate independent exponential smoothing factor (0 sharpness snaps).</summary>
        private static float Damp(float sharpness, float deltaTime) =>
            sharpness <= 0f ? 1f : 1f - Mathf.Exp(-sharpness * Mathf.Max(0f, deltaTime));
    }
}
