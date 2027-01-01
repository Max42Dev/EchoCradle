using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace EchoCradle.Rpg
{
    /// <summary>Unity meshes from computed ground. Main thread only.</summary>
    public static class PlaceMeshes
    {
        private const int Side = PlaceGround.Half * 2 + 1;

        public static Mesh Land(PlaceGround ground)
        {
            var vertices = new Vector3[Side * Side];
            var normals = new Vector3[Side * Side];
            for (int iz = 0; iz < Side; iz++)
            for (int ix = 0; ix < Side; ix++)
            {
                int i = PlaceGround.Index(ix + 1, iz + 1);
                vertices[iz * Side + ix] = new Vector3(ix - PlaceGround.Half, ground.Heights[i], iz - PlaceGround.Half);
                normals[iz * Side + ix] = new Vector3(ground.Heights[i - 1] - ground.Heights[i + 1], 2f,
                    ground.Heights[i - PlaceGround.Points] - ground.Heights[i + PlaceGround.Points]).normalized;
            }
            var triangles = new int[(Side - 1) * (Side - 1) * 6];
            int t = 0;
            for (int z = 0; z < Side - 1; z++)
            for (int x = 0; x < Side - 1; x++)
            {
                int a = z * Side + x, b = a + 1, c = a + Side, d = c + 1;
                // The shorter diagonal keeps ridges and banks smooth.
                if (Mathf.Abs(vertices[a].y - vertices[d].y) < Mathf.Abs(vertices[b].y - vertices[c].y))
                { triangles[t++] = a; triangles[t++] = d; triangles[t++] = b; triangles[t++] = a; triangles[t++] = c; triangles[t++] = d; }
                else
                { triangles[t++] = a; triangles[t++] = c; triangles[t++] = b; triangles[t++] = b; triangles[t++] = c; triangles[t++] = d; }
            }
            return Finish("Land", vertices, normals, triangles);
        }

        /// <summary>The surface of one liquid; null when the place has none of it.</summary>
        public static Mesh Liquid(PlaceGround ground, int liquid)
        {
            var index = new Dictionary<int, int>();
            var vertices = new List<Vector3>();
            var colors = new List<Color32>();
            var triangles = new List<int>();
            int Vertex(int ix, int iz, float level)
            {
                int i = PlaceGround.Index(ix, iz);
                if (index.TryGetValue(i, out int v)) return v;
                float y = ground.Water[i] > PlaceGround.NoWater ? ground.Water[i] : level;
                vertices.Add(new Vector3(ix - PlaceGround.Half - 1, y, iz - PlaceGround.Half - 1));
                colors.Add(new Color32(255, 255, 255, (byte)(255f * Mathf.Clamp01((y - ground.Heights[i]) / 1.6f))));
                return index[i] = vertices.Count - 1;
            }
            for (int z = 1; z < Side; z++)
            for (int x = 1; x < Side; x++)
            {
                float level = PlaceGround.NoWater;
                int owner = -1; // Between two liquids only the higher one is drawn.
                bool under = false;
                for (int k = 0; k < 4; k++)
                {
                    int i = PlaceGround.Index(x + (k & 1), z + (k >> 1));
                    if (ground.Water[i] <= PlaceGround.NoWater) continue;
                    if (ground.Water[i] > level) { level = ground.Water[i]; owner = ground.LiquidAt[i]; }
                    under |= ground.Water[i] > ground.Heights[i];
                }
                if (!under || owner != liquid) continue;
                int a = Vertex(x, z, level), b = Vertex(x + 1, z, level), c = Vertex(x, z + 1, level), d = Vertex(x + 1, z + 1, level);
                triangles.AddRange(new[] { a, c, b, b, c, d });
            }
            if (triangles.Count == 0) return null;
            var normals = new Vector3[vertices.Count];
            var tangents = new Vector4[vertices.Count];
            for (int i = 0; i < normals.Length; i++) { normals[i] = Vector3.up; tangents[i] = new Vector4(1f, 0f, 0f, -1f); }
            Mesh mesh = Finish("Liquid", vertices.ToArray(), normals, triangles.ToArray());
            mesh.SetColors(colors);
            mesh.tangents = tangents;
            return mesh;
        }

        private static Mesh Finish(string name, Vector3[] vertices, Vector3[] normals, int[] triangles)
        {
            var mesh = new Mesh { name = name, indexFormat = IndexFormat.UInt32, vertices = vertices, normals = normals, triangles = triangles };
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
