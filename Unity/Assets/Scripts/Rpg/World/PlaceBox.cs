using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A turned rectangle on the ground. Facing as on a compass: 0 = the front looks north, 90 = east.</summary>
    public readonly struct PlaceBox
    {
        public readonly Vector2 Centre, Right, Front;
        public readonly float Width, Depth, Facing;

        public PlaceBox(Vector2 centre, float width, float depth, float facing)
        {
            Centre = centre;
            Width = width;
            Depth = depth;
            Facing = facing;
            (Right, Front) = Directions(facing);
        }

        /// <summary>From the middle to a corner.</summary>
        public float Reach => 0.5f * Mathf.Sqrt(Width * Width + Depth * Depth);

        public static (Vector2 right, Vector2 front) Directions(float facing)
        {
            float a = facing * Mathf.Deg2Rad, s = Mathf.Sin(a), c = Mathf.Cos(a);
            return (new Vector2(c, -s), new Vector2(s, c));
        }

        /// <summary>u and v from -0.5 to 0.5.</summary>
        public Vector2 At(float u, float v) => Centre + Right * (Width * u) + Front * (Depth * v);

        /// <summary>The corners, the middles of the sides and the middle.</summary>
        public IEnumerable<Vector2> Samples()
        {
            for (int v = -1; v <= 1; v++)
            for (int u = -1; u <= 1; u++)
                yield return At(u * 0.5f, v * 0.5f);
        }

        public (Vector2 low, Vector2 high) Cover()
        {
            var half = new Vector2(Mathf.Abs(Right.x) * Width + Mathf.Abs(Front.x) * Depth, Mathf.Abs(Right.y) * Width + Mathf.Abs(Front.y) * Depth) * 0.5f;
            return (Centre - half, Centre + half);
        }

        /// <summary>Metres from a point to the box, 0 inside.</summary>
        public float Distance(Vector2 p)
        {
            Vector2 d = p - Centre;
            float u = Mathf.Max(0f, Mathf.Abs(Vector2.Dot(d, Right)) - Width * 0.5f), v = Mathf.Max(0f, Mathf.Abs(Vector2.Dot(d, Front)) - Depth * 0.5f);
            return Mathf.Sqrt(u * u + v * v);
        }

        /// <summary>Metres one of them must move until both are free; 0 = free.</summary>
        public float Overlap(PlaceBox other)
        {
            Vector2 between = other.Centre - Centre;
            float far = Reach + other.Reach;
            if (between.sqrMagnitude > far * far) return 0f;
            float least = float.MaxValue;
            for (int i = 0; i < 4 && least > 0f; i++)
            {
                Vector2 axis = i == 0 ? Right : i == 1 ? Front : i == 2 ? other.Right : other.Front;
                least = Mathf.Min(least, HalfAlong(axis) + other.HalfAlong(axis) - Mathf.Abs(Vector2.Dot(between, axis)));
            }
            return Mathf.Max(0f, least);
        }

        private float HalfAlong(Vector2 axis) =>
            0.5f * (Mathf.Abs(Vector2.Dot(Right, axis)) * Width + Mathf.Abs(Vector2.Dot(Front, axis)) * Depth);
    }
}
