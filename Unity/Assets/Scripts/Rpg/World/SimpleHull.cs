using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// A rough convex shape of a detailed model for physics: only its outermost points, seen from many sides. The
    /// physics engine allows 256 faces; from a detailed model it would silently make a shape with pieces missing.
    /// </summary>
    public static class SimpleHull
    {
        private const int Sides = 58;
        private static readonly Vector3[] Directions = MakeDirections();

        private static Vector3[] MakeDirections()
        {
            var all = new List<Vector3> { Vector3.up, Vector3.down, Vector3.left, Vector3.right, Vector3.forward, Vector3.back };
            for (int i = 0; i < Sides; i++) // Evenly spread over a ball.
            {
                float y = 1f - 2f * (i + 0.5f) / Sides, r = Mathf.Sqrt(1f - y * y), a = i * 2.3999632f;
                all.Add(new Vector3(Mathf.Cos(a) * r, y, Mathf.Sin(a) * r));
            }
            return all.ToArray();
        }

        /// <summary>A mesh whose corners are the outermost points, for a convex collider only. Null when the model is flat or cannot be read.</summary>
        public static Mesh Of(Mesh model)
        {
            if (!model.isReadable || model.vertexCount < 4) return null;
            Vector3 size = model.bounds.size;
            if (Mathf.Min(size.x, Mathf.Min(size.y, size.z)) < 0.005f * Mathf.Max(size.x, Mathf.Max(size.y, size.z))) return null;
            Vector3[] corners = model.vertices;
            // Every side counts the same, also of something long and thin.
            var even = new Vector3(1f / size.x, 1f / size.y, 1f / size.z);
            var most = new float[Directions.Length];
            var found = new int[Directions.Length];
            for (int d = 0; d < most.Length; d++) most[d] = float.NegativeInfinity;
            for (int v = 0; v < corners.Length; v++)
            {
                float x = corners[v].x * even.x, y = corners[v].y * even.y, z = corners[v].z * even.z;
                for (int d = 0; d < Directions.Length; d++)
                {
                    float far = x * Directions[d].x + y * Directions[d].y + z * Directions[d].z;
                    if (far <= most[d]) continue;
                    most[d] = far;
                    found[d] = v;
                }
            }
            var points = new List<Vector3>();
            foreach (int v in new HashSet<int>(found)) points.Add(corners[v]);
            if (points.Count < 4) return null;
            var faces = new int[(points.Count - 2) * 3]; // Any faces will do: only the corners count.
            for (int i = 0; i < points.Count - 2; i++) (faces[i * 3], faces[i * 3 + 1], faces[i * 3 + 2]) = (0, i + 1, i + 2);
            return new Mesh { name = "Hull", vertices = points.ToArray(), triangles = faces };
        }
    }
}
