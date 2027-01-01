using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A way to walk, a point about every metre. Local metres.</summary>
    public sealed class PlaceWay
    {
        public string Name = "";
        public string Surface = "";
        public float Width = 3f;
        public List<Vector2> Points = new List<Vector2>();
        /// <summary>The way starts at this thing and may touch it.</summary>
        public PlaceThing Owner;

        /// <summary>Straight through the given points; only the corners are rounded.</summary>
        public static List<Vector2> Through(IReadOnlyList<Vector2> corners)
        {
            var points = new List<Vector2> { corners[0] };
            for (int i = 1; i < corners.Count - 1; i++)
            {
                Vector2 at = corners[i], into = corners[i - 1] - at, on = corners[i + 1] - at;
                float r = Mathf.Min(6f, Mathf.Min(into.magnitude, on.magnitude) * 0.5f);
                Vector2 a = at + into.normalized * r, b = at + on.normalized * r;
                for (int k = 0; k <= 6; k++)
                {
                    float t = k / 6f;
                    points.Add(a * ((1f - t) * (1f - t)) + at * (2f * t * (1f - t)) + b * (t * t));
                }
            }
            points.Add(corners[corners.Count - 1]);
            var dense = new List<Vector2> { points[0] };
            for (int i = 1; i < points.Count; i++)
            {
                float length = (points[i] - points[i - 1]).magnitude;
                if (length < 0.01f) continue;
                int n = Mathf.CeilToInt(length);
                for (int k = 1; k <= n; k++) dense.Add(Vector2.Lerp(points[i - 1], points[i], k / (float)n));
            }
            return dense;
        }

        /// <summary>The side on which a point of a way leaves the place; "" inside.</summary>
        public static string SideOf(Vector2 end)
        {
            foreach ((string side, int dx, int dy) in WorldAtlas.Sides)
                if (dx * end.x + dy * end.y >= PlaceGround.Half - 0.5f) return side;
            return "";
        }

        public bool LeavesPlace => Points.Count > 0 && (SideOf(Points[0]).Length > 0 || SideOf(Points[Points.Count - 1]).Length > 0);

        public float Length
        {
            get
            {
                float sum = 0f;
                for (int i = 1; i < Points.Count; i++) sum += (Points[i] - Points[i - 1]).magnitude;
                return sum;
            }
        }

        /// <summary>Metres from the middle line (points are close enough together).</summary>
        public float Distance(Vector2 p)
        {
            float best = float.MaxValue;
            foreach (Vector2 q in Points) best = Mathf.Min(best, (q - p).sqrMagnitude);
            return Mathf.Sqrt(best);
        }

        /// <summary>How far a box reaches into the way, metres; negative = free.</summary>
        public float DepthIn(PlaceBox box)
        {
            float best = float.MaxValue;
            foreach (Vector2 q in Points) best = Mathf.Min(best, box.Distance(q));
            return Width * 0.5f - best;
        }
    }
}
