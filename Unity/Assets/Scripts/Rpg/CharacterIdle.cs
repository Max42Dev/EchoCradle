using System;
using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Makes a generated Idle clip worth watching. Text-to-motion answers "stands still and breathes"
    /// with a sway of a few centimetres over four seconds, whose end does not meet its start: in the
    /// game people looked frozen and jerked once per loop. This blends the end into the start and
    /// enlarges the turns of the upper body until the sway can be seen. Hips and legs keep the
    /// generated motion, so the feet do not slide. Done once per clip, not per frame.
    /// </summary>
    public static class CharacterIdle
    {
        /// <summary>A joint of a standing character moves at least this share of its height (12 cm of 1.7 m).</summary>
        public const float VisibleTravelShare = 0.07f;

        private const float TargetTravelShare = 0.09f;
        private const float MaxGain = 5f;
        private const float GainStep = 0.5f;
        private const float SampleSeconds = 0.05f;
        private const float BlendSeconds = 0.8f;
        /// <summary>A branch of the hips that reaches this share of the height above them is the upper body.</summary>
        private const float AboveHipsShare = 0.1f;

        private static readonly Dictionary<string, float> Phases = new Dictionary<string, float>(StringComparer.Ordinal);

        /// <summary>
        /// Where in its idle loop (0 to 1) a character starts. Everybody gets another place, far from
        /// those before; the same character keeps its own, so a rebuilt scene does not change its pose.
        /// </summary>
        public static float PhaseOf(string character)
        {
            if (!Phases.TryGetValue(character, out float phase))
            {
                phase = Mathf.Repeat(Phases.Count * 0.618034f, 1f); // golden ratio: never close together
                Phases[character] = phase;
            }
            return phase;
        }

        /// <summary>
        /// The visible, seamless version of <paramref name="source"/>, owned by the caller. Poses
        /// <paramref name="target"/> (the object with the Animation) while measuring. Null when the
        /// clip is too short or there are no bones.
        /// </summary>
        public static AnimationClip Build(AnimationClip source, GameObject target, Transform[] bones)
        {
            bones = Array.FindAll(bones, b => b != null && b != target.transform && b.IsChildOf(target.transform));
            // The first key of a generated clip is one step in; the time before it, and the very end,
            // show another pose.
            int frames = Mathf.FloorToInt((source.length - SampleSeconds - 0.001f) / SampleSeconds) + 1;
            int blend = Mathf.RoundToInt(BlendSeconds / SampleSeconds);
            if (bones.Length == 0 || frames < blend * 2) return null;

            var turns = new Quaternion[bones.Length][];
            var places = new Vector3[bones.Length][];
            for (int b = 0; b < bones.Length; b++)
            {
                turns[b] = new Quaternion[frames];
                places[b] = new Vector3[frames];
            }
            for (int i = 0; i < frames; i++)
            {
                source.SampleAnimation(target, SampleSeconds + i * SampleSeconds);
                for (int b = 0; b < bones.Length; b++)
                {
                    turns[b][i] = bones[b].localRotation;
                    places[b][i] = bones[b].localPosition;
                }
            }
            float height = Extent(bones);
            bool[] upper = UpperBody(bones, height);
            var means = new Quaternion[bones.Length];
            for (int b = 0; b < bones.Length; b++)
            {
                turns[b] = CloseLoop(turns[b], blend);
                places[b] = CloseLoop(places[b], blend);
                means[b] = Mean(turns[b]);
            }

            float gain = 1f;
            while (gain < MaxGain && Travel(bones, turns, places, means, upper, gain) < TargetTravelShare * height)
                gain += GainStep;

            var clip = new AnimationClip { name = CharacterMotion.Idle, legacy = true, wrapMode = WrapMode.Loop };
            int count = frames - blend;
            for (int b = 0; b < bones.Length; b++)
            {
                string path = PathOf(bones[b], target.transform);
                int bone = b;
                Quaternion Turn(int i) => Enlarge(turns[bone][i], means[bone], upper[bone] ? gain : 1f);
                SetCurve(clip, path, "localRotation.x", count, i => Turn(i).x);
                SetCurve(clip, path, "localRotation.y", count, i => Turn(i).y);
                SetCurve(clip, path, "localRotation.z", count, i => Turn(i).z);
                SetCurve(clip, path, "localRotation.w", count, i => Turn(i).w);
                SetCurve(clip, path, "localPosition.x", count, i => places[bone][i].x);
                SetCurve(clip, path, "localPosition.y", count, i => places[bone][i].y);
                SetCurve(clip, path, "localPosition.z", count, i => places[bone][i].z);
            }
            return clip;
        }

        /// <summary>
        /// A cycle from a clip that is none: its last <paramref name="blend"/> frames are laid over its
        /// first ones and fade into them, so the frame after the last is the first.
        /// </summary>
        private static Quaternion[] CloseLoop(Quaternion[] frames, int blend)
        {
            int count = frames.Length - blend;
            var loop = new Quaternion[count];
            for (int i = 0; i < count; i++)
            {
                Quaternion q = i < blend ? Quaternion.Slerp(frames[count + i], frames[i], Mathf.SmoothStep(0f, 1f, i / (float)blend)) : frames[i];
                // q and -q are the same turn; curves need neighbours on the same side.
                loop[i] = i > 0 && Quaternion.Dot(q, loop[0]) < 0f ? new Quaternion(-q.x, -q.y, -q.z, -q.w) : q;
            }
            return loop;
        }

        private static Vector3[] CloseLoop(Vector3[] frames, int blend)
        {
            int count = frames.Length - blend;
            var loop = new Vector3[count];
            for (int i = 0; i < count; i++)
                loop[i] = i < blend ? Vector3.Lerp(frames[count + i], frames[i], Mathf.SmoothStep(0f, 1f, i / (float)blend)) : frames[i];
            return loop;
        }

        /// <summary>The turn, <paramref name="gain"/> times as far from the mean pose.</summary>
        private static Quaternion Enlarge(Quaternion turn, Quaternion mean, float gain)
        {
            if (gain == 1f) return turn;
            Quaternion larger = mean * Quaternion.SlerpUnclamped(Quaternion.identity, Quaternion.Inverse(mean) * turn, gain);
            return Quaternion.Dot(larger, mean) < 0f ? new Quaternion(-larger.x, -larger.y, -larger.z, -larger.w) : larger;
        }

        private static Quaternion Mean(Quaternion[] turns)
        {
            Vector4 sum = Vector4.zero;
            foreach (Quaternion q in turns) sum += new Vector4(q.x, q.y, q.z, q.w);
            sum.Normalize();
            return new Quaternion(sum.x, sum.y, sum.z, sum.w);
        }

        /// <summary>The largest distance a joint covers over the loop, in world units.</summary>
        private static float Travel(Transform[] bones, Quaternion[][] turns, Vector3[][] places, Quaternion[] means,
            bool[] upper, float gain)
        {
            var boxes = new Bounds[bones.Length];
            for (int i = 0; i < turns[0].Length; i++)
            {
                for (int b = 0; b < bones.Length; b++)
                    bones[b].SetLocalPositionAndRotation(places[b][i], Enlarge(turns[b][i], means[b], upper[b] ? gain : 1f));
                for (int b = 0; b < bones.Length; b++)
                    if (i == 0) boxes[b] = new Bounds(bones[b].position, Vector3.zero);
                    else boxes[b].Encapsulate(bones[b].position);
            }
            float most = 0f;
            foreach (Bounds box in boxes) most = Mathf.Max(most, box.size.magnitude);
            return most;
        }

        /// <summary>
        /// Bones above the hips with all that hangs on them (arms too, whose hands are below). Generated
        /// skeletons have no bone names to go by; the hips are where the skeleton first branches.
        /// </summary>
        private static bool[] UpperBody(Transform[] bones, float height)
        {
            var known = new HashSet<Transform>(bones);
            Transform hips = Array.Find(bones, b => !known.Contains(b.parent));
            for (Transform only = OnlyChild(hips, known); only != null; only = OnlyChild(hips, known)) hips = only;
            var upper = new bool[bones.Length];
            foreach (Transform branch in hips)
            {
                if (!known.Contains(branch) ||
                    !Array.Exists(bones, b => b.IsChildOf(branch) && b.position.y > hips.position.y + AboveHipsShare * height))
                    continue;
                for (int b = 0; b < bones.Length; b++) upper[b] |= bones[b].IsChildOf(branch);
            }
            return upper;
        }

        /// <summary>The next bone when exactly one follows, otherwise null.</summary>
        private static Transform OnlyChild(Transform bone, HashSet<Transform> known)
        {
            Transform only = null;
            foreach (Transform child in bone)
            {
                if (!known.Contains(child)) continue;
                if (only != null) return null;
                only = child;
            }
            return only;
        }

        private static float Extent(Transform[] bones)
        {
            float low = float.PositiveInfinity, high = float.NegativeInfinity;
            foreach (Transform bone in bones)
            {
                low = Mathf.Min(low, bone.position.y);
                high = Mathf.Max(high, bone.position.y);
            }
            return high - low;
        }

        private static string PathOf(Transform bone, Transform root)
        {
            string path = bone.name;
            for (Transform t = bone.parent; t != root; t = t.parent) path = t.name + "/" + path;
            return path;
        }

        /// <summary>A smooth curve through the frames of a cycle; the last key repeats the first.</summary>
        private static void SetCurve(AnimationClip clip, string path, string property, int count, Func<int, float> value)
        {
            var keys = new Keyframe[count + 1];
            for (int i = 0; i <= count; i++)
            {
                float slope = (value((i + 1) % count) - value((i + count - 1) % count)) / (2f * SampleSeconds);
                keys[i] = new Keyframe(i * SampleSeconds, value(i % count), slope, slope);
            }
            clip.SetCurve(path, typeof(Transform), property, new AnimationCurve(keys));
        }
    }
}
