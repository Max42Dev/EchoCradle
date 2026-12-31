using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>How high something grows at every point of a place, and in which colours. Plain data, computed on a worker thread.</summary>
    public sealed class GrowthMap
    {
        public const float Highest = 1.5f;
        /// <summary>Colour at the root; alpha = height / <see cref="Highest"/>.</summary>
        public readonly Color32[] Roots = new Color32[PlacePaint.Size * PlacePaint.Size];
        public readonly Color32[] Tips = new Color32[PlacePaint.Size * PlacePaint.Size];
        public bool Any;

        public static GrowthMap Of(PlaceGround ground, PlacePaint paint, IReadOnlyList<SurfaceRecipe> used)
        {
            var map = new GrowthMap();
            const int size = PlacePaint.Size;
            var root = new Color[used.Count];
            var tip = new Color[used.Count];
            bool grows = false;
            for (int s = 0; s < used.Count; s++)
            {
                SurfaceRecipe r = used[s];
                root[s] = SurfaceBaker.ToColor(r.GrowsColor.Length > 0 ? r.GrowsColor : r.Base);
                tip[s] = r.GrowsTips.Length > 0 ? SurfaceBaker.ToColor(r.GrowsTips) : root[s] * 1.18f;
                grows |= r.Grows > 0f;
            }
            if (!grows) return map;
            for (int iz = 0; iz < size; iz++)
            for (int ix = 0; ix < size; ix++)
            {
                int i = iz * size + ix, g = PlaceGround.Index(ix + 1, iz + 1);
                if (ground.Water[g] > ground.Heights[g] - 0.05f) continue;
                float all = 0f, high = 0f;
                Color a = Color.clear, b = Color.clear;
                for (int s = 0; s < used.Count; s++)
                {
                    Color32 four = paint.Weights[s / 4][i];
                    float w = (s % 4 == 0 ? four.r : s % 4 == 1 ? four.g : s % 4 == 2 ? four.b : four.a) / 255f * used[s].Grows;
                    if (w <= 0f) continue;
                    high += w;
                    all += w;
                    a += root[s] * w;
                    b += tip[s] * w;
                }
                if (all <= 0f) continue;
                a /= all;
                b /= all;
                a.a = b.a = Mathf.Clamp01(high / Highest);
                map.Roots[i] = a;
                map.Tips[i] = b;
                map.Any = true;
            }
            foreach (PlacedThing thing in ground.Things)
                if (thing.Asset.IsBuilding || thing.Asset.FootWidth > 1.5f) Clear(map, thing.Box, thing.Asset);
            return map;
        }

        /// <summary>Nothing grows through a floor.</summary>
        private static void Clear(GrowthMap map, PlaceBox box, MapAsset asset)
        {
            float halfWidth = asset.FootWidth * 0.5f + 0.4f, halfDepth = asset.FootDepth * 0.5f + 0.4f, reach = halfWidth + halfDepth;
            for (int z = Mathf.FloorToInt(box.Centre.y - reach); z <= box.Centre.y + reach; z++)
            for (int x = Mathf.FloorToInt(box.Centre.x - reach); x <= box.Centre.x + reach; x++)
            {
                if (Mathf.Abs(x) > PlaceGround.Half || Mathf.Abs(z) > PlaceGround.Half) continue;
                Vector2 d = new Vector2(x, z) - box.Centre;
                if (Mathf.Abs(Vector2.Dot(d, box.Right)) > halfWidth || Mathf.Abs(Vector2.Dot(d, box.Front)) > halfDepth) continue;
                int i = (z + PlaceGround.Half) * PlacePaint.Size + x + PlaceGround.Half;
                map.Roots[i].a = map.Tips[i].a = 0;
            }
        }
    }

    /// <summary>
    /// Grass and everything like it. One mesh of thousands of blades stands on every 10 m of ground where
    /// something grows; the graphics card puts each blade on the ground, gives it height and colour from
    /// <see cref="GrowthMap"/> and moves it in the wind.
    /// </summary>
    public sealed class PlaceGrowth
    {
        private const int Patch = 10, PerSide = PlaceGround.Half * 2 / Patch;
        private const int Blades = 5200;
        public const int Layer = 10; // Small things: the camera leaves them out early.
        private static Mesh _patch;
        private readonly Transform _root;
        private readonly PlaceGround _ground;
        private readonly Material _material;
        private readonly Texture2D _heights, _roots, _tips;
        private readonly MeshRenderer[] _patches = new MeshRenderer[PerSide * PerSide];

        public PlaceGrowth(Transform root, PlaceGround ground)
        {
            _root = root;
            _ground = ground;
            _material = new Material(Shader.Find("EchoCradle/Growth"));
            _heights = new Texture2D(PlaceGround.Points, PlaceGround.Points, TextureFormat.RFloat, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            _heights.SetPixelData(ground.Heights, 0);
            _heights.Apply(false, true);
            _roots = new Texture2D(PlacePaint.Size, PlacePaint.Size, TextureFormat.RGBA32, false, false) { wrapMode = TextureWrapMode.Clamp };
            _tips = new Texture2D(PlacePaint.Size, PlacePaint.Size, TextureFormat.RGBA32, false, false) { wrapMode = TextureWrapMode.Clamp };
            _material.SetTexture("_Heights", _heights);
            _material.SetTexture("_Roots", _roots);
            _material.SetTexture("_Tips", _tips);
        }

        public void Show(GrowthMap map)
        {
            _roots.SetPixels32(map.Roots);
            _roots.Apply(false);
            _tips.SetPixels32(map.Tips);
            _tips.Apply(false);
            for (int z = 0; z < PerSide; z++)
            for (int x = 0; x < PerSide; x++)
            {
                bool any = map.Any && Grows(map, x, z, out float low, out float high) && Put(x, z, low, high);
                MeshRenderer patch = _patches[z * PerSide + x];
                if (patch != null) patch.enabled = any;
            }
        }

        public void Dispose()
        {
            SurfaceLibrary.Destroy(_material);
            SurfaceLibrary.Destroy(_heights);
            SurfaceLibrary.Destroy(_roots);
            SurfaceLibrary.Destroy(_tips);
        }

        private bool Grows(GrowthMap map, int px, int pz, out float low, out float high)
        {
            low = float.MaxValue;
            high = float.MinValue;
            bool any = false;
            for (int z = pz * Patch; z <= (pz + 1) * Patch; z++)
            for (int x = px * Patch; x <= (px + 1) * Patch; x++)
            {
                float y = _ground.Heights[PlaceGround.Index(x + 1, z + 1)];
                low = Mathf.Min(low, y);
                high = Mathf.Max(high, y);
                any |= map.Roots[z * PlacePaint.Size + x].a > 3;
            }
            return any;
        }

        private bool Put(int x, int z, float low, float high)
        {
            int i = z * PerSide + x;
            if (_patches[i] != null) return true;
            var part = new GameObject("Growth") { layer = Layer };
            part.transform.SetParent(_root, false);
            part.transform.localPosition = new Vector3((x + 0.5f) * Patch - PlaceGround.Half, 0f, (z + 0.5f) * Patch - PlaceGround.Half);
            part.AddComponent<MeshFilter>().sharedMesh = _patch != null ? _patch : _patch = NewPatch();
            MeshRenderer renderer = part.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = _material;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.localBounds = new Bounds(new Vector3(0f, (low + high) * 0.5f + 0.5f, 0f), new Vector3(Patch + 2f, high - low + 3f, Patch + 2f));
            _patches[i] = renderer;
            return true;
        }

        /// <summary>
        /// Blades with two bends. Position = root in the patch, y = 0 root .. 1 tip; normal = direction the blade
        /// faces; uv = (side -1..1, random); colour = more random numbers.
        /// </summary>
        private static Mesh NewPatch()
        {
            var random = new System.Random(77);
            float R() => (float)random.NextDouble();
            var vertices = new Vector3[Blades * 5];
            var normals = new Vector3[Blades * 5];
            var uv = new Vector2[Blades * 5];
            var colors = new Color[Blades * 5];
            var triangles = new int[Blades * 9];
            Vector2 tuft = Vector2.zero;
            for (int b = 0; b < Blades; b++)
            {
                // Blades stand in loose tufts.
                if (b % 6 == 0) tuft = new Vector2(R() - 0.5f, R() - 0.5f) * Patch;
                float x = tuft.x + (R() - 0.5f) * 0.22f, z = tuft.y + (R() - 0.5f) * 0.22f, a = R() * Mathf.PI * 2f, id = R();
                var facing = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                var tint = new Color(R(), R(), R(), R());
                for (int k = 0; k < 5; k++)
                {
                    int v = b * 5 + k;
                    vertices[v] = new Vector3(x, k < 2 ? 0f : k < 4 ? 0.5f : 1f, z);
                    uv[v] = new Vector2(k == 4 ? 0f : k % 2 == 0 ? -1f : 1f, id);
                    normals[v] = facing;
                    colors[v] = tint;
                }
                int t = b * 9, o = b * 5;
                triangles[t] = o; triangles[t + 1] = o + 2; triangles[t + 2] = o + 1;
                triangles[t + 3] = o + 1; triangles[t + 4] = o + 2; triangles[t + 5] = o + 3;
                triangles[t + 6] = o + 2; triangles[t + 7] = o + 4; triangles[t + 8] = o + 3;
            }
            var mesh = new Mesh { name = "Growth patch", vertices = vertices, normals = normals, uv = uv, colors = colors, triangles = triangles, hideFlags = HideFlags.DontSave };
            mesh.UploadMeshData(true);
            return mesh;
        }
    }
}
