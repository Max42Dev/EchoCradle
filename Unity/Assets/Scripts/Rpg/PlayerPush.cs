using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The player's body for physics: an invisible capsule that follows the player and pushes loose things. What
    /// is too heavy stays where it is and blocks the way; heavy things slow the player down.
    /// </summary>
    public sealed class PlayerPush
    {
        /// <summary>Kilograms the player can just push, from their attributes (<see cref="ProgressionKernel.PushStrength"/>).</summary>
        public float Strength { get; set; } = 80f;
        private const float Radius = 0.35f, Tall = 1.75f, LiftOff = 0.06f;

        /// <summary>In the last step a thing the player pushes pressed against somebody who gives way.</summary>
        public bool PushesSomebody { get; private set; }

        private readonly Collider[] _hits = new Collider[32];
        private readonly Rigidbody _body;
        private readonly CapsuleCollider _shape;

        public PlayerPush()
        {
            var go = new GameObject("PlayerPush") { layer = LooseThing.HelperLayer };
            _shape = go.AddComponent<CapsuleCollider>();
            _shape.radius = Radius;
            _shape.height = Tall - LiftOff;
            _shape.center = new Vector3(0f, (Tall + LiftOff) * 0.5f, 0f);
            _shape.sharedMaterial = new PhysicsMaterial("PlayerPush")
            {
                staticFriction = 0f, dynamicFriction = 0f, bounciness = 0f, frictionCombine = PhysicsMaterialCombine.Minimum
            };
            _body = go.AddComponent<Rigidbody>();
            _body.isKinematic = true;
            _body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
        }

        /// <summary>Call in every physics step. Not <paramref name="solid"/>: nothing is pushed (the player lies on the ground).</summary>
        public void Follow(Vector3 feet, bool solid)
        {
            if (_shape.enabled != solid) _shape.enabled = solid;
            // A jump to another place is no push.
            if ((feet - _body.position).sqrMagnitude > 1f) _body.position = feet;
            else _body.MovePosition(feet);
        }

        /// <summary>The player wants to walk this way: wakes the things in front. Returns how fast that goes, at most <paramref name="pace"/>, in metres per second.</summary>
        public float Push(Vector3 feet, Vector3 direction, float pace)
        {
            float heaviest = 0f;
            // Slower before the touch: the pushing body throws what it meets at full speed.
            int count = Touched(feet + direction * Mathf.Max(0.15f, pace * 0.05f), Radius + 0.07f, 0.1f);
            for (int i = 0; i < count; i++)
            {
                LooseThing thing = LooseThing.Of(_hits[i]);
                if (thing == null || thing.Body.mass > Strength || !Ahead(_hits[i], feet, direction)) continue;
                heaviest = Mathf.Max(heaviest, thing.Body.mass);
            }
            if (heaviest <= 0f) return pace;
            for (int i = 0; i < count; i++)
            {
                LooseThing thing = LooseThing.Of(_hits[i]);
                if (thing != null && !thing.IsMoving && thing.Body.mass <= Strength && Ahead(_hits[i], feet, direction)) thing.Wake();
            }
            // A basket hardly slows, a chair a little, and what is at the limit only creeps.
            return Mathf.Min(pace, 0.4f + 6f * Mathf.Pow(1f - heaviest / Strength, 3f));
        }

        /// <summary>Something loose that does not give way: too heavy, or stuck against a wall. Walking away from it is always possible.</summary>
        public bool Blocks(Vector3 feet, Vector3 direction)
        {
            direction = new Vector3(direction.x, 0f, direction.z).normalized;
            int count = Touched(feet, 0.24f, 0.5f);
            for (int i = 0; i < count; i++)
                if (Ahead(_hits[i], feet, direction)) return true;
            PushesSomebody = false;
            count = Touched(feet, Radius + 0.07f, 0.1f);
            for (int i = 0; i < count; i++)
            {
                LooseThing thing = LooseThing.Of(_hits[i]);
                if (thing == null || !Ahead(_hits[i], feet, direction)) continue;
                if (thing.Body.mass > Strength || thing.IsMoving && IsStuck(thing, direction, 0, 0f)) return true;
            }
            return false;
        }

        /// <summary>
        /// It cannot move this way because a wall is behind it, or things that are too heavy together. The pushing body
        /// has no limit to its strength: without this it would press a crate through the wall.
        /// </summary>
        private bool IsStuck(LooseThing thing, Vector3 direction, int depth, float kilograms)
        {
            kilograms += thing.Body.mass;
            if (kilograms > Strength) return true;
            // A little up, so that the ground it stands on does not count.
            Vector3 ahead = direction * 0.06f + Vector3.up * 0.04f;
            Bounds box = thing.Bounds;
            Collider[] near = Physics.OverlapBox(box.center + ahead, box.extents, Quaternion.identity, Physics.AllLayers, QueryTriggerInteraction.Ignore);
            foreach (Collider other in near)
            {
                LooseThing next = LooseThing.Of(other);
                NpcBody somebody = null;
                if (next == thing || next == null && other.attachedRigidbody != null && !other.TryGetComponent(out somebody)) continue; // Itself, the player, limbs.
                if (!thing.Presses(other, ahead, direction)) continue;
                if (somebody != null)
                {
                    if (!somebody.GivesWay(direction, kilograms, Strength)) return true;
                    PushesSomebody = true;
                    continue;
                }
                if (next == null || depth < 3 && IsStuck(next, direction, depth + 1, kilograms)) return true;
            }
            thing.PushedSteps = 3; // It really goes with the player.
            return false;
        }

        /// <summary>The loose thing that flies or rolls into the player with enough force to throw them over, or null.</summary>
        public LooseThing Hit(Vector3 feet)
        {
            int count = Touched(feet, Radius + 0.15f, 0.2f);
            for (int i = 0; i < count; i++)
            {
                LooseThing thing = LooseThing.Of(_hits[i]);
                if (thing == null || !thing.IsMoving) continue;
                Vector3 to = feet + Vector3.up - thing.Body.worldCenterOfMass;
                float towards = Vector3.Dot(thing.Body.linearVelocity, to.normalized);
                if (towards > 3f && towards * thing.Body.mass > 160f) return thing;
            }
            return null;
        }

        private int Touched(Vector3 feet, float radius, float from) =>
            Physics.OverlapCapsuleNonAlloc(feet + Vector3.up * (from + radius), feet + Vector3.up * (Tall - radius), radius, _hits,
                1 << LooseThing.Layer, QueryTriggerInteraction.Ignore);

        private static bool Ahead(Collider thing, Vector3 feet, Vector3 direction)
        {
            Vector3 chest = feet + Vector3.up, near = thing.ClosestPoint(chest), to = near - chest;
            to.y = 0f;
            if (to.sqrMagnitude < 1e-4f) to = thing.bounds.center - chest; // The player is inside its shape.
            to.y = 0f;
            return Vector3.Dot(to, direction) > 0f;
        }
    }
}
