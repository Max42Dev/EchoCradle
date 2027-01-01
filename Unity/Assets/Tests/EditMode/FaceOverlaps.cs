using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Tests
{
    /// <summary>
    /// Finds z-fighting: faces that look the same way, lie in (almost) the same plane, cover each other and
    /// look different there. The graphics card cannot decide which of them is in front.
    /// </summary>
    public sealed class FaceOverlaps
    {
        /// <summary>Metres between two faces that are still too few.</summary>
        public const float TooClose = 0.004f;
        private const float Cell = 1.5f, SameWay = 0.9998f;

        private sealed class Face
        {
            public Vector3 A, B, C, Normal;
            public Vector2 UvA, UvB, UvC;
            public string Part;
            public int Mark;
        }

        public sealed class Overlap
        {
            public string Parts;
            public float Area;
            public Vector3 At;
            public override string ToString() => $"{Parts}: {Area:0.####} m2 near {At}";
        }

        private readonly List<Face> _faces = new List<Face>();

        /// <param name="parts">What each submesh is made of; the same name means the same material.</param>
        public void Add(Mesh mesh, Matrix4x4 place, params string[] parts)
        {
            Vector3[] vertices = mesh.vertices;
            Vector2[] uvs = mesh.uv;
            for (int part = 0; part < mesh.subMeshCount; part++)
            {
                int[] t = mesh.GetTriangles(part);
                for (int i = 0; i < t.Length; i += 3)
                {
                    var face = new Face { Part = parts[Mathf.Min(part, parts.Length - 1)] };
                    face.A = place.MultiplyPoint3x4(vertices[t[i]]);
                    face.B = place.MultiplyPoint3x4(vertices[t[i + 1]]);
                    face.C = place.MultiplyPoint3x4(vertices[t[i + 2]]);
                    Vector3 cross = Vector3.Cross(face.B - face.A, face.C - face.A);
                    if (cross.magnitude < 1e-6f) continue;
                    face.Normal = cross / cross.magnitude;
                    if (uvs.Length > 0) { face.UvA = uvs[t[i]]; face.UvB = uvs[t[i + 1]]; face.UvC = uvs[t[i + 2]]; }
                    _faces.Add(face);
                }
            }
        }

        /// <summary>The biggest first; one entry for every pair of parts and metre.</summary>
        public List<Overlap> Find(float leastArea = 1e-4f)
        {
            var cells = new Dictionary<Vector3Int, List<Face>>();
            var found = new Dictionary<(string, Vector3Int), Overlap>();
            int mark = 0;
            foreach (Face face in _faces)
            {
                mark++;
                Vector3 low = Vector3.Min(face.A, Vector3.Min(face.B, face.C)) - Vector3.one * TooClose, high = Vector3.Max(face.A, Vector3.Max(face.B, face.C)) + Vector3.one * TooClose;
                Vector3Int from = Vector3Int.FloorToInt(low / Cell), to = Vector3Int.FloorToInt(high / Cell);
                for (int x = from.x; x <= to.x; x++)
                for (int y = from.y; y <= to.y; y++)
                for (int z = from.z; z <= to.z; z++)
                {
                    var key = new Vector3Int(x, y, z);
                    if (!cells.TryGetValue(key, out List<Face> here)) cells[key] = here = new List<Face>();
                    foreach (Face other in here)
                    {
                        if (other.Mark == mark) continue;
                        other.Mark = mark;
                        if (Vector3.Dot(face.Normal, other.Normal) < SameWay) continue;
                        float area = Shared(face, other, out Vector3 at);
                        if (area < leastArea || Mathf.Abs(Vector3.Dot(at - other.A, other.Normal)) > TooClose || LookSame(face, other, at)) continue;
                        string parts = string.CompareOrdinal(face.Part, other.Part) < 0 ? face.Part + " + " + other.Part : other.Part + " + " + face.Part;
                        var place = (parts, Vector3Int.FloorToInt(at));
                        if (!found.TryGetValue(place, out Overlap overlap)) found[place] = overlap = new Overlap { Parts = parts, At = at };
                        overlap.Area += area;
                    }
                    here.Add(face);
                }
            }
            return found.Values.OrderByDescending(o => o.Area).ToList();
        }

        /// <summary>The same material at the same spot of its picture: nobody sees which face wins.</summary>
        private static bool LookSame(Face a, Face b, Vector3 at) => a.Part == b.Part && (UvAt(a, at) - UvAt(b, at)).magnitude < 0.01f;

        private static Vector2 UvAt(Face f, Vector3 p)
        {
            float all = Vector3.Dot(Vector3.Cross(f.B - f.A, f.C - f.A), f.Normal);
            float b = Vector3.Dot(Vector3.Cross(p - f.A, f.C - f.A), f.Normal) / all, c = Vector3.Dot(Vector3.Cross(f.B - f.A, p - f.A), f.Normal) / all;
            return f.UvA * (1f - b - c) + f.UvB * b + f.UvC * c;
        }

        /// <summary>Square metres both faces cover, seen along the normal: one is cut off at the sides of the other.</summary>
        private static float Shared(Face face, Face other, out Vector3 middle)
        {
            var left = new List<Vector3> { face.A, face.B, face.C };
            Vector3[] corners = { other.A, other.B, other.C };
            middle = Vector3.zero;
            for (int i = 0; i < 3 && left.Count > 0; i++)
            {
                Vector3 inward = Vector3.Cross(other.Normal, corners[(i + 1) % 3] - corners[i]).normalized;
                var next = new List<Vector3>();
                for (int k = 0; k < left.Count; k++)
                {
                    Vector3 p = left[k], q = left[(k + 1) % left.Count];
                    float a = Vector3.Dot(p - corners[i], inward), b = Vector3.Dot(q - corners[i], inward);
                    if (a >= 0f) next.Add(p);
                    if (a >= 0f != b >= 0f) next.Add(Vector3.Lerp(p, q, a / (a - b)));
                }
                left = next;
            }
            if (left.Count < 3) return 0f;
            float area = 0f;
            for (int k = 1; k < left.Count - 1; k++)
            {
                float piece = 0.5f * Vector3.Cross(left[k] - left[0], left[k + 1] - left[0]).magnitude;
                area += piece;
                middle += piece * (left[0] + left[k] + left[k + 1]) / 3f;
            }
            if (area > 0f) middle /= area;
            return area;
        }
    }
}
