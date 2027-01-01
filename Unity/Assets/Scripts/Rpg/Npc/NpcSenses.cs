using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// What an NPC can perceive, as plain geometry. Hearing is a circle all round; sight is a cone in front.
    /// Sight is blocked by walls (the caller raycasts); hearing is not.
    /// Heading follows the save: degrees, 0 = +Z, clockwise seen from above.
    /// </summary>
    public static class NpcSenses
    {
        public const float HearingRadius = 2f;
        public const float SightRange = 12f;
        public const float SightHalfAngle = 50f;

        public static bool Hears(Vector3 self, Vector3 target) =>
            Flat(target - self).sqrMagnitude <= HearingRadius * HearingRadius;

        /// <summary>Inside the sight cone, ignoring walls.</summary>
        public static bool InSightCone(Vector3 self, float facingYaw, Vector3 target)
        {
            Vector3 offset = Flat(target - self);
            if (offset.sqrMagnitude > SightRange * SightRange || offset.sqrMagnitude < 1e-6f) return false;
            Vector3 forward = Quaternion.Euler(0f, facingYaw, 0f) * Vector3.forward;
            return Vector3.Angle(forward, offset) <= SightHalfAngle;
        }

        /// <summary>Heard, or seen in the cone with nothing in between.</summary>
        public static bool Perceives(Vector3 self, float facingYaw, Vector3 target, bool sightBlockedByWall) =>
            Hears(self, target) || (InSightCone(self, facingYaw, target) && !sightBlockedByWall);

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);
    }
}
