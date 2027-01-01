using System;
using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Lets an animated body fall limp and get up again. It reads the skeleton it finds: every long bone becomes a
    /// limb with a weight, held by a joint to the limb above it; short ones (fingers, toes) go along. So it
    /// works for any body with bones, not only for people. Limbs exist only while the body is down.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class CharacterRagdoll : MonoBehaviour
    {
        private const float RiseSeconds = 0.8f;
        /// <summary>A bone shorter than this share of the body is no limb of its own.</summary>
        private const float ShortBone = 0.06f;

        private sealed class Limb
        {
            public Transform Bone;
            public Rigidbody Body;
            public Joint Joint;
            public Collider Shape;
        }

        private readonly List<Limb> _limbs = new List<Limb>();
        private Transform[] _bones = Array.Empty<Transform>();
        private Transform _hips;
        private Quaternion[] _animatedTurns, _lyingTurns;
        private Vector3[] _animatedPlaces;
        private Vector3 _lyingHips;
        private CharacterMotion _motion;
        private Animation _animation;
        private SkinnedMeshRenderer _skin;
        private bool _updatedOffscreen;
        private float _rising;

        /// <summary>Lies or falls: physics moves the limbs.</summary>
        public bool IsDown => _limbs.Count > 0;
        public bool IsRising { get; private set; }
        public int LimbCount => _limbs.Count;
        public Vector3 Hips => _hips != null ? _hips.position : transform.position;

        /// <summary>The speed of the fastest limb.</summary>
        public float Speed
        {
            get
            {
                float most = 0f;
                foreach (Limb limb in _limbs) most = Mathf.Max(most, limb.Body.linearVelocity.magnitude);
                return most;
            }
        }

        /// <summary>The body goes limp. False when it has no skeleton to do that with.</summary>
        /// <param name="velocity">How it moves at that moment; the upper body gets a little more, so that it topples.</param>
        public bool Fall(Vector3 velocity, float kilograms = 75f)
        {
            if (IsDown) return true;
            _skin = GetComponentInChildren<SkinnedMeshRenderer>();
            if (_skin == null || _skin.sharedMesh == null) return false;
            _bones = Array.FindAll(_skin.bones, b => b != null);
            var known = new HashSet<Transform>(_bones);
            _hips = Array.Find(_bones, b => !known.Contains(b.parent));
            if (_hips == null || _bones.Length < 3) return false;

            _motion = GetComponent<CharacterMotion>();
            _animation = GetComponentInChildren<Animation>();
            if (!IsRising) KeepPose();
            IsRising = false;
            if (_motion != null) _motion.enabled = false;
            if (_animation != null) _animation.enabled = false;
            _updatedOffscreen = _skin.updateWhenOffscreen;
            _skin.updateWhenOffscreen = true; // The body leaves the box it is normally looked for in.

            Grow(kilograms);
            float low = float.MaxValue, high = float.MinValue;
            foreach (Limb limb in _limbs)
            {
                low = Mathf.Min(low, limb.Bone.position.y);
                high = Mathf.Max(high, limb.Bone.position.y);
            }
            foreach (Limb limb in _limbs)
                limb.Body.linearVelocity = velocity * Mathf.Lerp(0.6f, 1.3f, Mathf.InverseLerp(low, high, limb.Bone.position.y));
            return true;
        }

        /// <summary>The body gets up. <paramref name="moveRoot"/> puts the character where it lies; the limbs stay where they are meanwhile.</summary>
        public void Rise(Action moveRoot)
        {
            if (!IsDown) return;
            _lyingTurns = Array.ConvertAll(_bones, b => b.localRotation);
            Vector3 hips = _hips.position;
            Quaternion turn = _hips.rotation;
            DropLimbs();
            moveRoot?.Invoke();
            _lyingHips = _hips.parent.InverseTransformPoint(hips);
            _lyingTurns[Array.IndexOf(_bones, _hips)] = Quaternion.Inverse(_hips.parent.rotation) * turn;
            _skin.updateWhenOffscreen = _updatedOffscreen;
            IsRising = true;
            _rising = 0f;
            Blend(0f);
            if (_animation != null) _animation.enabled = true;
            if (_motion != null) _motion.enabled = true;
        }

        private void KeepPose()
        {
            _animatedTurns = Array.ConvertAll(_bones, b => b.localRotation);
            _animatedPlaces = Array.ConvertAll(_bones, b => b.localPosition);
        }

        private void Update()
        {
            // The clips write only the bones they know: the others must not keep the mixture of the last frame.
            if (IsRising) Blend(1f);
        }

        private void LateUpdate()
        {
            if (!IsRising) return;
            _rising += Time.deltaTime / RiseSeconds;
            if (_rising >= 1f)
            {
                IsRising = false;
                return;
            }
            KeepPose(); // What the clip shows now.
            Blend(Mathf.SmoothStep(0f, 1f, _rising));
        }

        /// <summary>0 = as it lay, 1 = as animated.</summary>
        private void Blend(float share)
        {
            for (int i = 0; i < _bones.Length; i++)
            {
                if (_bones[i] == null) continue;
                _bones[i].localRotation = Quaternion.Slerp(_lyingTurns[i], _animatedTurns[i], share);
                _bones[i].localPosition = _bones[i] == _hips ? Vector3.Lerp(_lyingHips, _animatedPlaces[i], share) : _animatedPlaces[i];
            }
        }

        private void OnDisable()
        {
            if (IsDown) DropLimbs();
            IsRising = false;
        }

        // ---------------- Limbs ----------------

        private void Grow(float kilograms)
        {
            var number = new Dictionary<Transform, int>();
            for (int i = 0; i < _bones.Length; i++) number[_bones[i]] = i;
            float tall = 0f;
            foreach (Transform a in _bones) tall = Mathf.Max(tall, Vector3.Distance(a.position, _hips.position));
            tall *= 2f;
            (Vector3[] ends, float[] widths) = Measure(number, tall);

            // Parents first, whatever the order of the list is.
            var order = new List<Transform>();
            void Walk(Transform bone)
            {
                if (number.ContainsKey(bone)) order.Add(bone);
                for (int i = 0; i < bone.childCount; i++) Walk(bone.GetChild(i));
            }
            Walk(_hips);

            var limbOf = new Dictionary<Transform, Limb>();
            var volumes = new List<float>();
            float all = 0f;
            foreach (Transform bone in order)
            {
                int n = number[bone];
                Vector3 along = ends[n] - bone.position;
                float length = along.magnitude;
                if (bone != _hips && length < ShortBone * tall) continue;
                float radius = Mathf.Clamp(widths[n], 0.015f * tall, Mathf.Max(0.02f * tall, 0.6f * length));
                Limb limb = MakeLimb(bone, along, length, radius);
                Limb above = null;
                for (Transform up = bone.parent; up != null && above == null && bone != _hips; up = up.parent) limbOf.TryGetValue(up, out above);
                if (above != null) limb.Joint = MakeJoint(limb, above.Body, along);
                limbOf[bone] = limb;
                _limbs.Add(limb);
                float volume = radius * radius * (length + radius);
                volumes.Add(volume);
                all += volume;
            }
            for (int i = 0; i < _limbs.Count; i++)
            {
                // No limb is much lighter than its neighbour: joints between very different weights tremble.
                _limbs[i].Body.mass = Mathf.Max(kilograms * volumes[i] / all, kilograms * 0.02f);
                for (int k = 0; k < i; k++) Physics.IgnoreCollision(_limbs[i].Shape, _limbs[k].Shape);
            }
        }

        private static Limb MakeLimb(Transform bone, Vector3 along, float length, float radius)
        {
            var go = new GameObject("Limb") { layer = LooseThing.HelperLayer };
            go.transform.SetParent(bone, false);
            go.transform.position = bone.position + along * 0.5f;
            if (length > 1e-4f) go.transform.rotation = Quaternion.FromToRotation(Vector3.up, along);
            float scale = Mathf.Max(1e-5f, Mathf.Abs(bone.lossyScale.y)); // Fitted characters have one scale for all directions.
            CapsuleCollider shape = go.AddComponent<CapsuleCollider>();
            shape.radius = radius / scale;
            shape.height = Mathf.Max(length, 2f * radius) / scale;
            Rigidbody body = bone.gameObject.AddComponent<Rigidbody>();
            body.linearDamping = 0.05f;
            body.angularDamping = 1f;
            body.maxDepenetrationVelocity = 2f;
            body.maxAngularVelocity = 15f;
            body.solverIterations = 14;
            body.solverVelocityIterations = 4;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            return new Limb { Bone = bone, Body = body, Shape = shape };
        }

        private static Joint MakeJoint(Limb limb, Rigidbody above, Vector3 along)
        {
            CharacterJoint joint = limb.Bone.gameObject.AddComponent<CharacterJoint>();
            Vector3 twist = limb.Bone.InverseTransformDirection(along.normalized);
            joint.axis = twist;
            joint.swingAxis = Vector3.Cross(twist, Mathf.Abs(twist.y) < 0.8f ? Vector3.up : Vector3.right).normalized;
            joint.lowTwistLimit = new SoftJointLimit { limit = -20f };
            joint.highTwistLimit = new SoftJointLimit { limit = 20f };
            joint.swing1Limit = joint.swing2Limit = new SoftJointLimit { limit = 45f };
            joint.enableProjection = true;
            joint.enablePreprocessing = false;
            joint.connectedBody = above;
            return joint;
        }

        /// <summary>Where every bone ends and how thick the body is around it, from the mesh where it can be read.</summary>
        private (Vector3[] ends, float[] widths) Measure(Dictionary<Transform, int> number, float tall)
        {
            var ends = new Vector3[_bones.Length];
            var widths = new float[_bones.Length];
            var children = new int[_bones.Length];
            foreach (Transform bone in _bones)
            {
                if (bone == _hips || !number.TryGetValue(bone.parent, out int parent)) continue;
                ends[parent] += bone.position;
                children[parent]++;
            }
            for (int i = 0; i < _bones.Length; i++)
            {
                if (children[i] > 0) ends[i] /= children[i];
                else // The last bone goes on the way its parent came.
                    ends[i] = _bones[i].position + (_bones[i] == _hips ? Vector3.zero : (_bones[i].position - _bones[i].parent.position) * 0.6f);
                widths[i] = 0.2f * Vector3.Distance(ends[i], _bones[i].position);
            }

            Mesh mesh = _skin.sharedMesh;
            if (!mesh.isReadable) return (ends, widths);
            BoneWeight[] weights = mesh.boneWeights;
            Vector3[] corners = mesh.vertices;
            Matrix4x4[] binds = mesh.bindposes;
            Transform[] skinBones = _skin.bones;
            if (weights.Length != corners.Length || binds.Length < skinBones.Length) return (ends, widths);
            var sum = new float[_bones.Length];
            var count = new int[_bones.Length];
            var reach = new float[_bones.Length];
            int step = Mathf.Max(1, corners.Length / 6000);
            for (int v = 0; v < corners.Length; v += step)
            {
                Transform bone = skinBones[weights[v].boneIndex0];
                if (bone == null || !number.TryGetValue(bone, out int n)) continue;
                Vector3 at = bone.TransformPoint(binds[weights[v].boneIndex0].MultiplyPoint3x4(corners[v])) - bone.position;
                Vector3 along = (ends[n] - bone.position).normalized;
                float forward = Vector3.Dot(at, along);
                sum[n] += (at - along * forward).magnitude;
                count[n]++;
                reach[n] = Mathf.Max(reach[n], forward);
            }
            for (int i = 0; i < _bones.Length; i++)
            {
                if (count[i] < 8) continue;
                widths[i] = sum[i] / count[i];
                // A head is longer than its bone says.
                if (children[i] == 0 && _bones[i] != _hips)
                    ends[i] = _bones[i].position + (ends[i] - _bones[i].position).normalized * Mathf.Min(reach[i], 0.35f * tall);
            }
            return (ends, widths);
        }

        private void DropLimbs()
        {
            // At once: the same bones may get new limbs in this frame, and a body cannot go before its joint.
            foreach (Limb limb in _limbs)
                if (limb.Joint != null) DestroyImmediate(limb.Joint);
            foreach (Limb limb in _limbs)
            {
                if (limb.Shape != null) DestroyImmediate(limb.Shape.gameObject);
                if (limb.Body != null) DestroyImmediate(limb.Body);
            }
            _limbs.Clear();
        }
    }
}
