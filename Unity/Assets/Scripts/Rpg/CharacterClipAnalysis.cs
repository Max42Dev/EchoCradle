using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A time range inside an animation clip, in seconds.</summary>
    public readonly struct ClipWindow
    {
        public ClipWindow(float start, float end)
        {
            Start = start;
            End = end;
        }

        public float Start { get; }
        public float End { get; }
        public float Length => End - Start;
        public override string ToString() => Start.ToString("F2") + "-" + End.ToString("F2") + "s";
    }

    /// <summary>
    /// Finds the usable part of a generated clip. Text-to-motion clips (MoMask) are not cycles:
    /// "walk forward" starts standing, speeds up, and drifts or slows at the end, and "jump"
    /// stands before and after the jump. Given the clip sampled at a fixed rate (bone rotations
    /// per frame and the hip height), this picks the steady stretch whose last pose flows back
    /// into its first (for loops) or the main burst of motion and its highest point (one-shots).
    /// Plain C# so it is unit-testable; <see cref="CharacterMotion"/> does the sampling.
    /// </summary>
    public static class CharacterClipAnalysis
    {
        /// <summary>Shortest loop accepted (one stride is half a gait cycle and mirrors the legs).</summary>
        public const float MinLoopSeconds = 0.5f;
        /// <summary>Frames whose (smoothed) motion is below this share of the peak count as standing.</summary>
        public const float ActiveShare = 0.3f;
        /// <summary>Weight of a hip height change (relative to the mean height) against bone rotation (radians).</summary>
        private const float HeightWeight = 12f;

        /// <summary>
        /// The best seamless loop: the stretch within the steady (moving) part of the clip whose end
        /// pose and velocity match its start. Falls back to the whole clip when nothing qualifies.
        /// </summary>
        public static ClipWindow FindLoop(Quaternion[][] poses, float[] heights, float frameSeconds)
        {
            int n = poses.Length;
            var whole = new ClipWindow(0f, Mathf.Max(0, n - 1) * frameSeconds);
            if (n < 4 || frameSeconds <= 0f) return whole;
            float[] motion = SmoothedMotion(poses);
            float threshold = ActiveShare * Max(motion);
            if (threshold <= 0f) return whole;
            float meanHeight = Mean(heights);

            int minFrames = Mathf.Max(2, Mathf.CeilToInt(MinLoopSeconds / frameSeconds));
            float bestCost = float.PositiveInfinity;
            int bestA = -1, bestB = -1;
            for (int a = 1; a < n - 1; a++)
            {
                if (motion[a] < threshold) continue;
                for (int b = a + 1; b < n - 1; b++)
                {
                    if (motion[b] < threshold) break; // the stretch must stay in the steady part
                    if (b - a < minFrames) continue;
                    float cost = Distance(poses, heights, meanHeight, a, b) +
                                 Distance(poses, heights, meanHeight, a - 1, b - 1) +
                                 Distance(poses, heights, meanHeight, a + 1, b + 1);
                    if (cost < bestCost)
                    {
                        bestCost = cost;
                        bestA = a;
                        bestB = b;
                    }
                }
            }
            return bestA < 0 ? whole : new ClipWindow(bestA * frameSeconds, bestB * frameSeconds);
        }

        /// <summary>The main burst of motion (around the busiest frame), padded on both sides.</summary>
        public static ClipWindow FindBurst(Quaternion[][] poses, float frameSeconds, float padSeconds)
        {
            int n = poses.Length;
            float length = Mathf.Max(0, n - 1) * frameSeconds;
            if (n < 3 || frameSeconds <= 0f) return new ClipWindow(0f, length);
            float[] motion = SmoothedMotion(poses);
            int peak = ArgMax(motion, 0, n - 1);
            float threshold = ActiveShare * motion[peak];
            if (threshold <= 0f) return new ClipWindow(0f, length);
            int first = peak, last = peak;
            while (first > 0 && motion[first - 1] >= threshold) first--;
            while (last < n - 1 && motion[last + 1] >= threshold) last++;
            // Motion of frame i is the change from i-1, so the burst starts one frame earlier.
            float start = Mathf.Max(0f, (first - 1) * frameSeconds - padSeconds);
            float end = Mathf.Min(length, last * frameSeconds + padSeconds);
            return new ClipWindow(start, end);
        }

        /// <summary>Time of the highest hip position inside <paramref name="window"/> (a jump's apex).</summary>
        public static float FindApex(float[] heights, ClipWindow window, float frameSeconds)
        {
            if (heights.Length == 0 || frameSeconds <= 0f) return window.Start;
            int from = Mathf.Clamp(Mathf.FloorToInt(window.Start / frameSeconds), 0, heights.Length - 1);
            int to = Mathf.Clamp(Mathf.CeilToInt(window.End / frameSeconds), from, heights.Length - 1);
            return ArgMax(heights, from, to) * frameSeconds;
        }

        /// <summary>
        /// The part of a jump clip to play for a jump of <paramref name="airSeconds"/>: the clip's
        /// apex lines up with the jump's, the crouch before take-off is skipped (the jump starts at
        /// once on the key press) and the landing is kept.
        /// </summary>
        public static ClipWindow JumpWindow(ClipWindow burst, float apex, float airSeconds)
        {
            float half = airSeconds * 0.5f;
            float start = Mathf.Clamp(apex - half - 0.05f, burst.Start, apex);
            float end = Mathf.Clamp(apex + half + 0.35f, apex, burst.End);
            return new ClipWindow(start, Mathf.Max(end, start));
        }

        private static float Distance(Quaternion[][] poses, float[] heights, float meanHeight, int i, int j)
        {
            float d = PoseDistance(poses[i], poses[j]);
            if (meanHeight > 1e-4f && i < heights.Length && j < heights.Length)
                d += HeightWeight * Mathf.Abs(heights[i] - heights[j]) / meanHeight;
            return d;
        }

        /// <summary>Sum of the bone rotation differences, in radians.</summary>
        public static float PoseDistance(Quaternion[] a, Quaternion[] b)
        {
            float sum = 0f;
            int count = Mathf.Min(a.Length, b.Length);
            for (int k = 0; k < count; k++)
            {
                float dot = Mathf.Abs(Quaternion.Dot(a[k], b[k]));
                sum += 2f * Mathf.Acos(Mathf.Min(1f, dot));
            }
            return sum;
        }

        /// <summary>Per-frame pose change (frame i from i-1), smoothed over five frames.</summary>
        private static float[] SmoothedMotion(Quaternion[][] poses)
        {
            int n = poses.Length;
            var raw = new float[n];
            for (int i = 1; i < n; i++) raw[i] = PoseDistance(poses[i - 1], poses[i]);
            if (n > 1) raw[0] = raw[1];
            var smooth = new float[n];
            for (int i = 0; i < n; i++)
            {
                float sum = 0f;
                int count = 0;
                for (int k = Mathf.Max(0, i - 2); k <= Mathf.Min(n - 1, i + 2); k++)
                {
                    sum += raw[k];
                    count++;
                }
                smooth[i] = sum / count;
            }
            return smooth;
        }

        private static int ArgMax(float[] values, int from, int to)
        {
            int best = from;
            for (int i = from + 1; i <= to; i++)
                if (values[i] > values[best]) best = i;
            return best;
        }

        private static float Max(float[] values) => values.Length == 0 ? 0f : values[ArgMax(values, 0, values.Length - 1)];

        private static float Mean(float[] values)
        {
            if (values.Length == 0) return 0f;
            float sum = 0f;
            foreach (float v in values) sum += v;
            return sum / values.Length;
        }
    }
}
