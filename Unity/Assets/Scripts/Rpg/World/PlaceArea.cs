using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A piece of ground with its own surface. Local metres.</summary>
    public sealed class PlaceArea
    {
        public string Name = "";
        public string Surface = "";
        public List<Vector2> Outline = new List<Vector2>();

        /// <summary>Two points are opposite corners of a rectangle; three or more are the outline.</summary>
        public static List<Vector2> OutlineOf(IReadOnlyList<Vector2> points) => points.Count != 2 ? points.ToList() : new List<Vector2>
            { points[0], new Vector2(points[1].x, points[0].y), points[1], new Vector2(points[0].x, points[1].y) };

        public bool Contains(Vector2 p)
        {
            bool inside = false;
            for (int i = 0; i < Outline.Count; i++)
            {
                Vector2 a = Outline[i], b = Outline[(i + 1) % Outline.Count];
                if (a.y > p.y != b.y > p.y && p.x < (b.x - a.x) * (p.y - a.y) / (b.y - a.y) + a.x) inside = !inside;
            }
            return inside;
        }

        /// <summary>Metres to the edge, negative inside.</summary>
        public float Distance(Vector2 p)
        {
            float best = float.MaxValue;
            for (int i = 0; i < Outline.Count; i++)
            {
                Vector2 a = Outline[i], ab = Outline[(i + 1) % Outline.Count] - a;
                float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / Mathf.Max(1e-6f, ab.sqrMagnitude));
                best = Mathf.Min(best, (p - a - ab * t).magnitude);
            }
            return Contains(p) ? -best : best;
        }

        public (Vector2 low, Vector2 high) Cover() =>
            (new Vector2(Outline.Min(p => p.x), Outline.Min(p => p.y)), new Vector2(Outline.Max(p => p.x), Outline.Max(p => p.y)));
    }
}
