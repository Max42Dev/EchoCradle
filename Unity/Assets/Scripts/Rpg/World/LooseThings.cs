using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// All loose things of one place: puts them where they were left, lets moving ones wake what they hit, brings
    /// them to rest and writes down where they are. A thing never leaves its place, and never falls out of the world.
    /// </summary>
    public sealed class LooseThings
    {
        private const float Edge = PlaceGround.Half - 0.5f;

        private readonly List<LooseThing> _all = new List<LooseThing>();
        /// <summary>One for all things of a kind.</summary>
        private readonly Dictionary<Mesh, Mesh> _hulls = new Dictionary<Mesh, Mesh>();
        private readonly PlaceGround _ground;
        private readonly RegionRecord _region;

        public IReadOnlyList<LooseThing> All => _all;

        public LooseThings(PlaceGround ground, RegionRecord region)
        {
            _ground = ground;
            _region = region;
        }

        /// <param name="copy">Stands where the place was built; it is moved to where it was left.</param>
        /// <param name="index">In <see cref="PlaceGround.Things"/>.</param>
        public LooseThing Add(GameObject copy, int index)
        {
            MapAsset asset = _ground.Things[index].Asset;
            var thing = copy.AddComponent<LooseThing>();
            MovedThing moved = _region.MovedThings.Find(m => m.Index == index && m.Name == asset.Name);
            if (moved != null)
            {
                copy.transform.localPosition = new Vector3(moved.Position.X, moved.Position.Y, moved.Position.Z);
                copy.transform.localRotation = Quaternion.Euler(moved.Turn.X, moved.Turn.Y, moved.Turn.Z);
            }
            thing.Prepare(index, asset.Weight, HullOf);
            thing.WasMoved = moved != null;
            _all.Add(thing);
            return thing;
        }

        public LooseThing Find(int index)
        {
            for (int i = 0; i < _all.Count; i++)
                if (_all[i] != null && _all[i].Index == index) return _all[i];
            return null;
        }

        public string NameOf(LooseThing thing) => _ground.Things[thing.Index].Asset.Name;

        private Mesh HullOf(Mesh model)
        {
            if (!_hulls.TryGetValue(model, out Mesh hull)) _hulls[model] = hull = SimpleHull.Of(model);
            return hull;
        }

        /// <summary>The things themselves are gone, or go in this frame.</summary>
        public void Dispose()
        {
            foreach (Mesh hull in _hulls.Values) SurfaceLibrary.Destroy(hull);
            _hulls.Clear();
            _all.Clear();
        }

        /// <summary>After all things were added: what was moving when it was saved goes on.</summary>
        public void Continue()
        {
            Physics.SyncTransforms();
            foreach (LooseThing thing in _all)
            {
                MovedThing moved = _region.MovedThings.Find(m => m.Index == thing.Index);
                if (moved != null && moved.Moving && thing.WasMoved) thing.Wake();
            }
        }

        /// <summary>Call in every physics step. True when something came to rest.</summary>
        public bool Step(float deltaTime)
        {
            bool settled = false;
            for (int i = 0; i < _all.Count; i++)
            {
                LooseThing thing = _all[i];
                if (thing == null || !thing.IsMoving) continue;
                if (thing.PushedSteps > 0) thing.PushedSteps--;
                Rigidbody body = thing.Body;
                KeepInside(thing);
                float speed = body.linearVelocity.magnitude, turn = body.angularVelocity.magnitude;
                body.angularDamping = speed < 1.5f ? 3f : 0.6f; // Real ground is soft: what rolls slowly stops.
                if (speed > 0.15f || turn > 0.3f) LooseThing.WakeAround(thing.Bounds, 0.02f + 1.5f * speed * deltaTime);
                if (!thing.LiesStill(deltaTime) || NpcBody.Touches(thing.Bounds)) continue; // What leans on somebody falls when they go.
                thing.Rest();
                settled = true;
            }
            return settled;
        }

        private void KeepInside(LooseThing thing)
        {
            Transform parent = thing.transform.parent;
            Vector3 origin = parent != null ? parent.position : Vector3.zero; // Places are never turned.
            Vector3 at = thing.Body.position - origin, speed = thing.Body.linearVelocity;
            var inside = new Vector3(Mathf.Clamp(at.x, -Edge, Edge), at.y, Mathf.Clamp(at.z, -Edge, Edge));
            if (inside.x != at.x) speed.x = 0f;
            if (inside.z != at.z) speed.z = 0f;
            float land = _ground.HeightAt(inside.x, inside.z);
            if (at.y < land - 3f)
            {
                inside.y = land + 0.2f;
                speed = Vector3.zero;
            }
            if (inside == at) return;
            thing.Body.position = inside + origin;
            thing.Body.linearVelocity = speed;
        }

        /// <summary>Writes the positions of everything that was ever moved into the place. Lock the world around it.</summary>
        public void Store()
        {
            foreach (LooseThing thing in _all)
            {
                if (thing == null || !thing.WasMoved) continue;
                MovedThing moved = _region.MovedThings.Find(m => m.Index == thing.Index);
                if (moved == null) _region.MovedThings.Add(moved = new MovedThing { Index = thing.Index });
                Vector3 at = thing.transform.localPosition, turn = thing.transform.localEulerAngles;
                moved.Name = _ground.Things[thing.Index].Asset.Name;
                moved.Position = new Vec3Data(at.x, at.y, at.z);
                moved.Turn = new Vec3Data(turn.x, turn.y, turn.z);
                moved.Moving = thing.IsMoving;
            }
        }

        /// <summary>The place itself is about to be moved (the player crossed a border): call with false before and true after it.</summary>
        public void Smooth(bool on)
        {
            foreach (LooseThing thing in _all)
                if (thing != null && thing.IsMoving) thing.Body.interpolation = on ? RigidbodyInterpolation.Interpolate : RigidbodyInterpolation.None;
        }
    }
}
