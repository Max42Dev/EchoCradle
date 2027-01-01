using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Builds a hollow building from a few numbers: walls split into bays with windows, a door in the
    /// front (+Z), floors and a roof. The ground floor can be entered.
    /// Submeshes: 0 = walls, 1 = roof, trim and floors, 2 = window glass.
    /// </summary>
    public static class BuildingBuilder
    {
        private const float Storey = 3.2f, Wall = 0.3f, Foundation = 3f, DoorWidth = 1.5f, DoorHeight = 2.4f;

        private sealed class Parts
        {
            public readonly List<Vector3> Vertices = new List<Vector3>();
            public readonly List<Vector3> Normals = new List<Vector3>();
            public readonly List<Vector2> Uvs = new List<Vector2>();
            public readonly List<Vector4> Tangents = new List<Vector4>();
            public readonly List<int>[] Triangles = { new List<int>(), new List<int>(), new List<int>() };
            public Matrix4x4 Frame = Matrix4x4.identity;

            public void Quad(int part, Vector3 a, Vector3 b, Vector3 c, Vector3 d)
            {
                a = Frame.MultiplyPoint3x4(a); b = Frame.MultiplyPoint3x4(b); c = Frame.MultiplyPoint3x4(c); d = Frame.MultiplyPoint3x4(d);
                Vector3 normal = Vector3.Cross(b - a, d - a);
                if (normal.sqrMagnitude < 1e-9f) normal = Vector3.Cross(c - b, d - b);
                normal.Normalize();
                // Metres along the face, so bricks have the same size everywhere.
                Vector3 right = Mathf.Abs(normal.y) > 0.95f ? Vector3.right : Vector3.Cross(Vector3.up, normal).normalized;
                Vector3 up = Vector3.Cross(normal, right);
                int first = Vertices.Count;
                foreach (Vector3 v in new[] { a, b, c, d })
                {
                    Vertices.Add(v);
                    Normals.Add(normal);
                    Tangents.Add(new Vector4(right.x, right.y, right.z, 1f));
                    Uvs.Add(new Vector2(Vector3.Dot(v, right), Vector3.Dot(v, up)));
                }
                Triangles[part].AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
            }

            public void Box(int part, Vector3 min, Vector3 max)
            {
                if (max.x - min.x < 0.01f || max.y - min.y < 0.01f || max.z - min.z < 0.01f) return;
                Vector3 P(int x, int y, int z) => new Vector3(x == 0 ? min.x : max.x, y == 0 ? min.y : max.y, z == 0 ? min.z : max.z);
                Quad(part, P(0, 0, 0), P(0, 1, 0), P(1, 1, 0), P(1, 0, 0));
                Quad(part, P(1, 0, 1), P(1, 1, 1), P(0, 1, 1), P(0, 0, 1));
                Quad(part, P(0, 0, 1), P(0, 1, 1), P(0, 1, 0), P(0, 0, 0));
                Quad(part, P(1, 0, 0), P(1, 1, 0), P(1, 1, 1), P(1, 0, 1));
                Quad(part, P(0, 1, 0), P(0, 1, 1), P(1, 1, 1), P(1, 1, 0));
                Quad(part, P(0, 0, 1), P(0, 0, 0), P(1, 0, 0), P(1, 0, 1));
            }
        }

        /// <summary>The front is divided into bays about 3 m wide; the door is in the middle one.</summary>
        public static int Bays(float length) => Mathf.Max(1, Mathf.RoundToInt(length / 3f));
        public static int DoorBay(float width) => Bays(width) / 2;

        /// <summary>Metres with the roof.</summary>
        public static float HeightOf(MapAsset asset)
        {
            float walls = asset.Floors * Storey, narrow = Mathf.Min(asset.Width, asset.Depth);
            return walls + (asset.Roof == "gable" ? (narrow * 0.5f + 0.6f) * 0.85f + 0.2f : asset.Roof == "dome" ? 0.3f + narrow * 0.4f : asset.Roof == "flat" ? 0.9f : 0f);
        }

        /// <summary>Metres up per metre on a gable roof.</summary>
        public static float RoofRise(MapAsset asset)
        {
            float half = Mathf.Min(asset.Width, asset.Depth) * 0.5f + 0.6f;
            return (half * 0.85f + 0.35f) / half;
        }

        public static Mesh Build(MapAsset spot, uint seed)
        {
            var parts = new Parts();
            float w = spot.Width, d = spot.Depth;
            int floors = Mathf.Clamp(spot.Floors, 1, 40);
            float top = floors * Storey;
            float window = 0.9f + 1.1f * TerrainNoise.Random(1, 0, seed);
            for (int side = 0; side < 4; side++)
            {
                float length = side % 2 == 0 ? w : d, reach = side % 2 == 0 ? d : w;
                // Every side is built as if it were the front: x along the wall, z = outside.
                parts.Frame = Matrix4x4.Rotate(Quaternion.Euler(0f, side * 90f, 0f)) * Matrix4x4.Translate(new Vector3(0f, 0f, reach * 0.5f - Wall));
                Side(parts, length, floors, side == 0, window, seed + (uint)side);
            }
            parts.Frame = Matrix4x4.identity;
            float hw = w * 0.5f, hd = d * 0.5f;
            parts.Box(1, new Vector3(-hw - 0.12f, -Foundation, -hd - 0.12f), new Vector3(hw + 0.12f, 0.08f, hd + 0.12f));
            for (int f = 1; f < floors; f++)
                parts.Box(1, new Vector3(-hw - 0.05f, f * Storey - 0.2f, -hd - 0.05f), new Vector3(hw + 0.05f, f * Storey + 0.02f, hd + 0.05f)); // A little above the tops of the walls below.
            foreach (int sx in new[] { -1, 1 })
            foreach (int sz in new[] { -1, 1 })
            {
                var c = new Vector3(sx * hw, 0f, sz * hd);
                parts.Box(1, c + new Vector3(-0.2f, 0f, -0.2f), c + new Vector3(0.2f, top + 0.03f, 0.2f));
            }
            Roof(parts, spot.Roof, hw, hd, top);
            var mesh = new Mesh { name = spot.Name, indexFormat = IndexFormat.UInt32, subMeshCount = 3 };
            mesh.SetVertices(parts.Vertices);
            mesh.SetNormals(parts.Normals);
            mesh.SetTangents(parts.Tangents);
            mesh.SetUVs(0, parts.Uvs);
            for (int i = 0; i < 3; i++) mesh.SetTriangles(parts.Triangles[i], i);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static void Side(Parts parts, float length, int floors, bool front, float window, uint seed)
        {
            int bays = Bays(length);
            float bay = length / bays, left = -length * 0.5f;
            int door = front ? DoorBay(length) : -1;
            for (int f = 0; f < floors; f++)
            for (int b = 0; b < bays; b++)
            {
                float x0 = left + b * bay, x1 = x0 + bay, y0 = f * Storey, y1 = y0 + Storey, mid = (x0 + x1) * 0.5f;
                float foot = f == 0 ? -0.04f : y0; // Lower than the posts and door frames, inside the foundation.
                float half, low, high;
                bool isDoor = f == 0 && b == door;
                if (isDoor) { half = DoorWidth * 0.5f; low = y0; high = y0 + DoorHeight; }
                else if (bay > 1.8f && (floors > 1 || TerrainNoise.Random(b, f, seed) < 0.75f))
                { half = Mathf.Min(window, bay - 0.9f) * 0.5f; low = y0 + 1f; high = y0 + 2.4f; }
                else { parts.Box(0, new Vector3(x0, foot, 0f), new Vector3(x1, y1, Wall)); continue; }
                // The hole in the wall is a little bigger than the opening: its sides end behind the frame, not in its faces.
                const float g = 0.02f;
                parts.Box(0, new Vector3(x0, foot, 0f), new Vector3(mid - half - g, y1, Wall));
                parts.Box(0, new Vector3(mid + half + g, foot, 0f), new Vector3(x1, y1, Wall));
                parts.Box(0, new Vector3(mid - half - g, high + g, 0f), new Vector3(mid + half + g, y1, Wall));
                if (!isDoor) parts.Box(0, new Vector3(mid - half - g, foot, 0f), new Vector3(mid + half + g, low - g, Wall));
                // Frame around the opening.
                const float r = 0.12f, o = Wall + 0.06f;
                parts.Box(1, new Vector3(mid - half - r, low, -0.02f), new Vector3(mid - half, high + r, o));
                parts.Box(1, new Vector3(mid + half, low, -0.02f), new Vector3(mid + half + r, high + r, o));
                parts.Box(1, new Vector3(mid - half, high, -0.02f), new Vector3(mid + half, high + r, o));
                if (isDoor) continue;
                parts.Box(1, new Vector3(mid - half - r, low - 0.1f, -0.02f), new Vector3(mid + half + r, low, o + 0.08f));
                parts.Box(2, new Vector3(mid - half, low, 0.12f), new Vector3(mid + half, high, 0.16f));
            }
        }

        private static void Roof(Parts parts, string roof, float hw, float hd, float top)
        {
            if (roof == "none") return;
            if (roof == "gable")
            {
                // The ridge runs along the longer side.
                bool turn = hd > hw;
                parts.Frame = turn ? Matrix4x4.Rotate(Quaternion.Euler(0f, 90f, 0f)) : Matrix4x4.identity;
                float a = (turn ? hd : hw) + 0.5f, b = (turn ? hw : hd) + 0.6f, h = b * 0.85f, t = 0.22f, eave = top - 0.35f;
                foreach (int s in new[] { -1, 1 })
                {
                    Vector3 e0 = new Vector3(-a, eave, s * b), e1 = new Vector3(a, eave, s * b), r0 = new Vector3(-a, top + h, 0f), r1 = new Vector3(a, top + h, 0f);
                    Vector3 up = Vector3.up * t;
                    if (s > 0) { parts.Quad(1, e1 + up, r1 + up, r0 + up, e0 + up); parts.Quad(1, e0, r0, r1, e1); parts.Quad(1, e1, e1 + up, e0 + up, e0); }
                    else { parts.Quad(1, e0 + up, r0 + up, r1 + up, e1 + up); parts.Quad(1, e1, r1, r0, e0); parts.Quad(1, e0, e0 + up, e1 + up, e1); }
                    // Roof ends and the triangular wall below.
                    foreach (int x in new[] { -1, 1 })
                    {
                        Vector3 e = new Vector3(x * a, eave, s * b), r = new Vector3(x * a, top + h, 0f);
                        if (x * s > 0) parts.Quad(1, e, r, r + up, e + up); else parts.Quad(1, e + up, r + up, r, e);
                    }
                }
                // The walls go on up to the roof: "edge" is its underside right above them.
                float wa = a - 0.5f, wb = b - 0.6f, edge = Mathf.Max(top, eave + (top + h - eave) * (b - wb) / b);
                foreach (int x in new[] { -1, 1 })
                foreach (int s in new[] { -1, 1 })
                {
                    Vector3 l = new Vector3(x * wa, top, s * wb), up = new Vector3(x * wa, edge, s * wb), m = new Vector3(x * wa, top + h, 0f), c = new Vector3(x * wa, top, 0f);
                    parts.Quad(0, l, up, m, c); parts.Quad(0, c, m, up, l);
                }
                foreach (int s in new[] { -1, 1 })
                    parts.Box(0, new Vector3(-wa, top, s > 0 ? wb - Wall : -wb), new Vector3(wa, edge, s > 0 ? wb : Wall - wb));
                parts.Frame = Matrix4x4.identity;
                return;
            }
            parts.Box(1, new Vector3(-hw - 0.2f, top, -hd - 0.2f), new Vector3(hw + 0.2f, top + 0.3f, hd + 0.2f));
            if (roof == "flat")
            {
                parts.Box(1, new Vector3(-hw - 0.2f, top + 0.3f, -hd - 0.2f), new Vector3(hw + 0.2f, top + 0.9f, -hd + 0.1f));
                parts.Box(1, new Vector3(-hw - 0.2f, top + 0.3f, hd - 0.1f), new Vector3(hw + 0.2f, top + 0.9f, hd + 0.2f));
                parts.Box(1, new Vector3(-hw - 0.2f, top + 0.3f, -hd + 0.1f), new Vector3(-hw + 0.1f, top + 0.9f, hd - 0.1f));
                parts.Box(1, new Vector3(hw - 0.1f, top + 0.3f, -hd + 0.1f), new Vector3(hw + 0.2f, top + 0.9f, hd - 0.1f));
                return;
            }
            const int around = 20, rings = 6;
            float radius = Mathf.Min(hw, hd);
            Vector3 Dome(int ring, int step)
            {
                float v = ring * Mathf.PI * 0.5f / rings, u = step * 2f * Mathf.PI / around;
                return new Vector3(Mathf.Cos(v) * Mathf.Cos(u) * radius, top + 0.3f + Mathf.Sin(v) * radius * 0.8f, Mathf.Cos(v) * Mathf.Sin(u) * radius);
            }
            for (int r = 0; r < rings; r++)
            for (int s = 0; s < around; s++)
                parts.Quad(1, Dome(r, s), Dome(r + 1, s), Dome(r + 1, s + 1), Dome(r, s + 1));
        }

        /// <summary>A deck with rails along the points of a bridge.</summary>
        public static Mesh Deck(Bridge bridge)
        {
            var parts = new Parts();
            float half = bridge.Width * 0.5f + 0.213f; // Uneven, so it never lies in the plane of a wall.
            List<Vector3> points = bridge.Points.Where((p, i) => i == 0 || (p - bridge.Points[i - 1]).magnitude > 0.01f).ToList();
            if (points.Count < 2) points.Add(points[0] + Vector3.forward * 0.1f);
            int last = points.Count - 1;
            // To the right at every point; the pieces meet exactly, so nothing lies inside or over another piece.
            var right = new Vector3[points.Count];
            for (int i = 0; i <= last; i++)
            {
                Vector3 before = Along(Mathf.Max(0, i - 1)), after = Along(Mathf.Min(last - 1, i)), middle = (before + after).normalized;
                right[i] = Vector3.Cross(Vector3.up, middle) / Mathf.Max(0.7f, Vector3.Dot(middle, after));
            }
            Vector3 Along(int i) => new Vector3(points[i + 1].x - points[i].x, 0f, points[i + 1].z - points[i].z).normalized;
            void Beam(float x0, float x1, float y0, float y1)
            {
                Vector3 P(int x, int y, int i) => points[i] + right[i] * (x == 0 ? x0 : x1) + Vector3.up * (y == 0 ? y0 : y1);
                for (int i = 0; i < last; i++)
                {
                    parts.Quad(0, P(0, 1, i), P(0, 1, i + 1), P(1, 1, i + 1), P(1, 1, i));
                    parts.Quad(0, P(0, 0, i + 1), P(0, 0, i), P(1, 0, i), P(1, 0, i + 1));
                    parts.Quad(0, P(0, 0, i + 1), P(0, 1, i + 1), P(0, 1, i), P(0, 0, i));
                    parts.Quad(0, P(1, 0, i), P(1, 1, i), P(1, 1, i + 1), P(1, 0, i + 1));
                }
                parts.Quad(0, P(0, 0, 0), P(0, 1, 0), P(1, 1, 0), P(1, 0, 0));
                parts.Quad(0, P(1, 0, last), P(1, 1, last), P(0, 1, last), P(0, 0, last));
            }
            Beam(-half, half, -0.3f, 0f);
            foreach (int s in new[] { -1, 1 })
            {
                Beam(s * half - 0.08f, s * half + 0.08f, 0.85f, 0.98f);
                for (int i = 0; i < last; i += 2)
                {
                    // Turned a little: its faces never lie in the plane of the side of a bridge that crosses this one.
                    Quaternion ahead = Quaternion.LookRotation(Along(i));
                    parts.Frame = Matrix4x4.TRS(points[i] + ahead * new Vector3(s * half, 0f, 0.08f), ahead * Quaternion.Euler(0f, 7f, 0f), Vector3.one);
                    parts.Box(0, new Vector3(-0.1f, -0.33f, -0.1f), new Vector3(0.1f, 1.05f, 0.1f));
                }
                parts.Frame = Matrix4x4.identity;
            }
            var mesh = new Mesh { name = "Bridge", indexFormat = IndexFormat.UInt32 };
            mesh.SetVertices(parts.Vertices);
            mesh.SetNormals(parts.Normals);
            mesh.SetTangents(parts.Tangents);
            mesh.SetUVs(0, parts.Uvs);
            mesh.SetTriangles(parts.Triangles[0], 0);
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
