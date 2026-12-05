using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Tuning for the exploration camera and how the player character turns, walks, runs and jumps.</summary>
    [CreateAssetMenu(menuName = "EchoCradle/Third-person camera settings")]
    public sealed class ThirdPersonCameraSettings : ScriptableObject
    {
        [Header("Mouse")]
        [SerializeField, Tooltip("Degrees per unit of the Mouse X / Mouse Y input axes.")]
        private float mouseSensitivity = 3f;

        [SerializeField, Tooltip("Moving the mouse up looks down.")]
        private bool invertY;

        [SerializeField, Tooltip("Degrees per second that Q / E turn the camera.")]
        private float keyTurnSpeed = 90f;

        [SerializeField, Min(0f), Tooltip("Degrees per second the camera keeps turning while a remote-desktop (absolute) pointer is held at the left or right edge.")]
        private float edgeTurnSpeed = 180f;

        [Header("Orbit")]
        [SerializeField, Range(-80f, 0f), Tooltip("Lowest pitch (negative looks up from below the shoulder).")]
        private float minPitch = -15f;

        [SerializeField, Range(0f, 89f), Tooltip("Highest pitch (looking down on the player).")]
        private float maxPitch = 70f;

        [SerializeField, Tooltip("Pitch when a world is entered.")]
        private float defaultPitch = 18f;

        [SerializeField, Min(0.5f), Tooltip("Closest zoom (metres from the pivot).")]
        private float minDistance = 2.5f;

        [SerializeField, Min(0.5f), Tooltip("Farthest zoom (metres from the pivot).")]
        private float maxDistance = 16f;

        [SerializeField, Min(0.5f), Tooltip("Zoom when a world is entered.")]
        private float defaultDistance = 7f;

        [SerializeField, Tooltip("Metres of zoom per unit of the Mouse ScrollWheel axis.")]
        private float zoomStep = 6f;

        [SerializeField, Tooltip("Height of the orbit pivot above the player's feet.")]
        private float pivotHeight = 1.5f;

        [Header("Follow")]
        [SerializeField, Min(0f), Tooltip("How quickly the pivot catches up with the player (higher is tighter; 0 snaps).")]
        private float followSharpness = 14f;

        [SerializeField, Min(0f), Tooltip("How quickly the camera backs out again after an obstacle stops blocking it.")]
        private float distanceRecoverSharpness = 6f;

        [SerializeField, Min(0f), Tooltip("A player jump farther than this (travel, respawn) snaps the camera instead of swooping.")]
        private float snapDistance = 6f;

        [SerializeField, Min(0.01f), Tooltip("Radius of the sphere cast that keeps the camera out of solid objects.")]
        private float collisionRadius = 0.3f;

        [Header("Character")]
        [SerializeField, Min(1f), Tooltip("Degrees per second the character turns to face the view or its walking direction.")]
        private float characterTurnSpeed = 720f;

        [SerializeField, Min(0.1f), Tooltip("Walking speed (metres per second).")]
        private float walkSpeed = 3.5f;

        [SerializeField, Min(0.1f), Tooltip("Running speed while Shift is held (metres per second).")]
        private float runSpeed = 7.5f;

        [SerializeField, Min(0f), Tooltip("Height of a jump (Space), in metres.")]
        private float jumpHeight = 1.1f;

        [SerializeField, Min(1f), Tooltip("Downward acceleration while jumping (metres per second squared).")]
        private float gravity = 22f;

        public float MouseSensitivity => mouseSensitivity;
        public bool InvertY => invertY;
        public float KeyTurnSpeed => keyTurnSpeed;
        public float EdgeTurnSpeed => edgeTurnSpeed;
        public float MinPitch => minPitch;
        public float MaxPitch => maxPitch;
        public float DefaultPitch => defaultPitch;
        public float MinDistance => Mathf.Min(minDistance, maxDistance);
        public float MaxDistance => Mathf.Max(minDistance, maxDistance);
        public float DefaultDistance => defaultDistance;
        public float ZoomStep => zoomStep;
        public float PivotHeight => pivotHeight;
        public float FollowSharpness => followSharpness;
        public float DistanceRecoverSharpness => distanceRecoverSharpness;
        public float SnapDistance => snapDistance;
        public float CollisionRadius => collisionRadius;
        public float CharacterTurnSpeed => characterTurnSpeed;
        public float WalkSpeed => walkSpeed;
        public float RunSpeed => Mathf.Max(walkSpeed, runSpeed);
        public float JumpHeight => jumpHeight;
        public float Gravity => gravity;
        /// <summary>Take-off speed that reaches <see cref="JumpHeight"/>.</summary>
        public float JumpSpeed => Mathf.Sqrt(2f * gravity * jumpHeight);
        /// <summary>Time from take-off to landing on flat ground.</summary>
        public float JumpAirSeconds => 2f * JumpSpeed / gravity;
    }
}
