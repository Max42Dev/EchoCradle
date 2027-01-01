using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.AI;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// A thing that can be pushed, knocked over and fall. It rests exactly as it was built (kinematic, costs
    /// nothing) until something touches it; then it and everything that leans on it move by physics, until
    /// they lie still again. <see cref="LooseThings"/> looks after all of one place.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class LooseThing : MonoBehaviour
    {
        /// <summary>Unity layer of the colliders of loose things.</summary>
        public const int Layer = 12;
        /// <summary>Layer of what only physics needs: supports under loose things, the player's pushing body, limbs of a fallen body.</summary>
        public const int HelperLayer = 2;

        private static readonly Collider[] Near = new Collider[64];

        public int Index { get; private set; }
        public Rigidbody Body { get; private set; }
        public bool IsMoving => Body != null && !Body.isKinematic;
        /// <summary>It was moved since the place was built, so its position must be saved.</summary>
        public bool WasMoved { get; set; }
        /// <summary>The other players' PCs know that it moves.</summary>
        public bool WasTold { get; set; }
        /// <summary>Physics steps for which it still counts as pushed by the player, directly or through other things.</summary>
        public int PushedSteps { get; set; }
        public bool IsPushed => PushedSteps > 0;
        private float _still;
        private Vector3 _stillAt;
        private Quaternion _stillTurn;

        private Collider[] _colliders;

        /// <param name="hullOf">The simple shape of a model, or null to use its box.</param>
        public void Prepare(int index, float kilograms, Func<Mesh, Mesh> hullOf)
        {
            Index = index;
            AddHulls(hullOf);
            Body = gameObject.AddComponent<Rigidbody>();
            Body.mass = kilograms;
            Body.linearDamping = 0.1f;
            Body.angularDamping = 0.6f;
            // Things are built a little into a slope: they come out of it slowly instead of jumping.
            Body.maxDepenetrationVelocity = 1f;
            Body.isKinematic = true;
            KeepWalkersOut();
        }

        /// <summary>People walk around it: it cuts a hole into their ways wherever it lies, also after it was moved.</summary>
        private void KeepWalkersOut()
        {
            Bounds all = default;
            bool any = false;
            foreach (MeshFilter filter in GetComponentsInChildren<MeshFilter>())
            {
                if (filter.sharedMesh == null) continue;
                Matrix4x4 toOwn = transform.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                Bounds mesh = filter.sharedMesh.bounds;
                for (int c = 0; c < 8; c++)
                {
                    Vector3 corner = toOwn.MultiplyPoint3x4(mesh.center + Vector3.Scale(mesh.extents, new Vector3((c & 1) * 2 - 1, (c & 2) - 1, (c & 4) / 2 - 1)));
                    if (!any) all = new Bounds(corner, Vector3.zero);
                    all.Encapsulate(corner);
                    any = true;
                }
            }
            Vector3 size = Vector3.Scale(all.size, transform.lossyScale);
            if (!any || Mathf.Max(size.x, Mathf.Max(size.y, size.z)) < 0.35f) return; // One steps over a cup.
            NavMeshObstacle hole = gameObject.AddComponent<NavMeshObstacle>();
            hole.shape = NavMeshObstacleShape.Box;
            hole.center = all.center;
            hole.size = all.size;
            hole.carving = true;
            hole.carveOnlyStationary = true;
        }

        /// <summary>The convex shape of every mesh, so that a barrel rolls and a lamp falls on its side.</summary>
        private void AddHulls(Func<Mesh, Mesh> hullOf)
        {
            foreach (MeshFilter filter in GetComponentsInChildren<MeshFilter>())
            {
                Mesh mesh = filter.sharedMesh;
                if (mesh == null) continue;
                // Of its own, because the layer of the picture decides how far it is drawn.
                var hull = new GameObject("Hull") { layer = Layer };
                hull.transform.SetParent(filter.transform, false);
                Mesh simple = hullOf(mesh);
                if (simple != null)
                {
                    MeshCollider shape = hull.AddComponent<MeshCollider>();
                    shape.convex = true;
                    shape.sharedMesh = simple;
                }
                else
                {
                    BoxCollider box = hull.AddComponent<BoxCollider>();
                    box.center = mesh.bounds.center;
                    box.size = mesh.bounds.size;
                }
            }
            _colliders = GetComponentsInChildren<Collider>(); // Without those that are switched off.
        }

        public Bounds Bounds
        {
            get
            {
                var all = new Bounds(transform.position, Vector3.zero);
                for (int i = 0; i < _colliders.Length; i++)
                    if (i == 0) all = _colliders[i].bounds;
                    else all.Encapsulate(_colliders[i].bounds);
                return all;
            }
        }

        /// <summary>Physics takes over, also for everything that touches it: what stands on a crate must not hang in the air.</summary>
        public void Wake()
        {
            if (Body == null || !Body.isKinematic) return;
            Body.isKinematic = false;
            Body.interpolation = RigidbodyInterpolation.Interpolate;
            Body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            _still = 0f;
            WasMoved = true;
            WakeAround(Bounds, 0.04f);
        }

        /// <summary>Moved by <paramref name="step"/> it would be inside <paramref name="other"/>, which pushes it back against <paramref name="direction"/>.</summary>
        public bool Presses(Collider other, Vector3 step, Vector3 direction)
        {
            foreach (Collider mine in _colliders)
                if (mine.gameObject.activeInHierarchy && Physics.ComputePenetration(mine, mine.transform.position + step, mine.transform.rotation,
                        other, other.transform.position, other.transform.rotation, out Vector3 back, out float _) && Vector3.Dot(back, direction) < -0.6f)
                    return true;
            return false;
        }

        /// <summary>Hardly moved for a while. Trembling on rough ground counts as still, a slow fall does not.</summary>
        public bool LiesStill(float deltaTime)
        {
            Vector3 at = Body.worldCenterOfMass;
            if (_still == 0f || (at - _stillAt).sqrMagnitude > 0.03f * 0.03f || Quaternion.Angle(Body.rotation, _stillTurn) > 4f)
            {
                (_stillAt, _stillTurn) = (at, Body.rotation);
                _still = deltaTime;
                return false;
            }
            return (_still += deltaTime) > 0.8f;
        }

        public void Rest()
        {
            if (Body == null || Body.isKinematic) return;
            Body.interpolation = RigidbodyInterpolation.None;
            Body.linearVelocity = Body.angularVelocity = Vector3.zero;
            Body.isKinematic = true;
        }

        /// <summary>Wakes every resting thing in a box, as long as it is not heavier than <paramref name="most"/> kilograms.</summary>
        public static void WakeAround(Bounds box, float margin, float most = float.PositiveInfinity)
        {
            int count = Physics.OverlapBoxNonAlloc(box.center, box.extents + Vector3.one * margin, Near, Quaternion.identity, 1 << Layer, QueryTriggerInteraction.Ignore);
            if (count == 0) return;
            List<LooseThing> found = null; // Waking looks around again and uses the same array.
            for (int i = 0; i < count; i++)
            {
                LooseThing thing = Of(Near[i]);
                if (thing != null && !thing.IsMoving && thing.Body.mass <= most) (found ??= new List<LooseThing>()).Add(thing);
            }
            if (found == null) return;
            foreach (LooseThing thing in found) thing.Wake();
        }

        public static LooseThing Of(Collider collider)
        {
            Rigidbody body = collider != null ? collider.attachedRigidbody : null;
            return body != null && body.TryGetComponent(out LooseThing thing) ? thing : null;
        }
    }
}
