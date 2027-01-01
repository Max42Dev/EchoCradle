using System;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The body of an NPC or monster for physics: an invisible capsule that follows it. Loose things bump into it
    /// instead of passing through, and shove it aside as far as their weight, or the strength behind them, allows.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class NpcBody : MonoBehaviour
    {
        /// <summary>People give way, so they are easier to move than a crate of their weight.</summary>
        public const float GivesWayFactor = 1.5f;
        private const float Near = 0.06f, LiftOff = 0.06f;
        private static readonly Collider[] Hits = new Collider[16];

        private Rigidbody _body;
        private CapsuleCollider _shape;
        private Func<Vector3, bool> _hasRoom;
        private float _radius, _tall;

        public float Kilograms { get; private set; }

        /// <param name="hasRoom">Can it step this far, or is a wall there?</param>
        public static NpcBody Make(float radius, float tall, float kilograms, Vector3 feet, Func<Vector3, bool> hasRoom)
        {
            var go = new GameObject("NpcBody") { layer = LooseThing.HelperLayer };
            go.transform.position = feet;
            NpcBody made = go.AddComponent<NpcBody>();
            tall = Mathf.Max(tall, 2f * radius + LiftOff);
            (made._radius, made._tall, made.Kilograms, made._hasRoom) = (radius, tall, kilograms, hasRoom);
            made._shape = go.AddComponent<CapsuleCollider>();
            made._shape.radius = radius;
            made._shape.height = tall - LiftOff;
            made._shape.center = new Vector3(0f, (tall + LiftOff) * 0.5f, 0f);
            made._body = go.AddComponent<Rigidbody>();
            made._body.isKinematic = true;
            made._body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            return made;
        }

        /// <summary>Call in every physics step.</summary>
        public void Follow(Vector3 feet)
        {
            // A jump to another place is no push.
            if ((feet - _body.position).sqrMagnitude > 1f) _body.position = feet;
            else _body.MovePosition(feet);
        }

        /// <summary>Would somebody with this strength, who already pushes so many kilograms, also move this body?</summary>
        public bool GivesWay(Vector3 direction, float kilograms, float strength) =>
            Kilograms + kilograms <= strength * GivesWayFactor && _hasRoom(direction * 0.3f);

        /// <summary>How fast the moving things around it shove it, in metres per second. Call before <see cref="Follow"/>.</summary>
        public Vector3 Shove(Vector3 feet, float deltaTime)
        {
            int count = Physics.OverlapCapsuleNonAlloc(feet + Vector3.up * (0.1f + _radius), feet + Vector3.up * (_tall - _radius), _radius + Near, Hits,
                1 << LooseThing.Layer, QueryTriggerInteraction.Ignore);
            Vector3 most = Vector3.zero;
            for (int i = 0; i < count; i++)
            {
                LooseThing thing = LooseThing.Of(Hits[i]);
                if (thing == null || !thing.IsMoving) continue;
                Vector3 middle = feet + Vector3.up * Mathf.Clamp(thing.Body.worldCenterOfMass.y - feet.y, 0.1f, _tall), near = Hits[i].ClosestPoint(middle), away = middle - near;
                away.y = 0f;
                float gap = away.magnitude;
                if (gap < 0.001f) (away, gap) = (Vector3.ProjectOnPlane(middle - thing.Body.worldCenterOfMass, Vector3.up), 0f);
                if (away.sqrMagnitude < 1e-6f) continue;
                away.Normalize();
                float speed = Mathf.Max(0f, Vector3.Dot(thing.Body.GetPointVelocity(near), away));
                // Somebody strong stands behind it: then it goes as they go. On its own only its weight counts.
                if (!thing.IsPushed) speed *= thing.Body.mass / (thing.Body.mass + Kilograms);
                else if (gap < _radius + 0.02f) speed += (_radius + 0.02f - gap) / deltaTime * 0.5f;
                speed = Mathf.Min(speed, 6f);
                if (speed * speed > most.sqrMagnitude) most = away * speed;
            }
            return most.sqrMagnitude < 0.05f * 0.05f ? Vector3.zero : most;
        }

        public static bool Touches(Bounds box)
        {
            int count = Physics.OverlapBoxNonAlloc(box.center, box.extents + Vector3.one * 0.03f, Hits, Quaternion.identity, 1 << LooseThing.HelperLayer, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
                if (Hits[i].TryGetComponent(out NpcBody _)) return true;
            return false;
        }
    }
}
