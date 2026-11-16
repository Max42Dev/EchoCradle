using System;
using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    public enum WorldObjectKind
    {
        Player,
        Npc,
        Monster,
        Prop,
        Item,
        Exit
    }

    public sealed class WorldObjectView : MonoBehaviour
    {
        public string EntityId { get; set; } = "";
        public string DisplayLabel { get; set; } = "";
        public string SelectedLabel { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public WorldObjectKind Kind { get; set; }
    }

    /// <summary>
    /// Owns procedural Texture2D and Material instances created for a scene root so
    /// destroying the scene root deterministically frees all native GPU resources.
    /// </summary>
    public sealed class RuntimeSceneResourceCleanup : MonoBehaviour
    {
        private readonly List<UnityEngine.Object> _owned = new List<UnityEngine.Object>();

        public T Track<T>(T asset) where T : UnityEngine.Object
        {
            if (asset != null) _owned.Add(asset);
            return asset;
        }

        private void OnDestroy()
        {
            for (int i = _owned.Count - 1; i >= 0; i--)
            {
                UnityEngine.Object obj = _owned[i];
                if (obj == null) continue;
                if (Application.isPlaying) Destroy(obj);
                else DestroyImmediate(obj);
            }
            _owned.Clear();
        }
    }

    /// <summary>
    /// Procedural 3D labeled-box texture painter and synthesized placeholder SFX player.
    /// Zero external assets required; every box displays a distinct color + crisp text on its faces!
    /// </summary>
    public static class LabeledBoxFactory
    {
        private static readonly Dictionary<string, int[]> Font5x7 = new Dictionary<string, int[]>
        {
            [" "] = new[] { 0, 0, 0, 0, 0, 0, 0 },
            ["!"] = new[] { 4, 4, 4, 4, 4, 0, 4 },
            ["\""] = new[] { 10, 10, 0, 0, 0, 0, 0 },
            ["#"] = new[] { 10, 31, 10, 10, 31, 10, 0 },
            ["'"] = new[] { 4, 4, 0, 0, 0, 0, 0 },
            ["("] = new[] { 2, 4, 8, 8, 8, 4, 2 },
            [")"] = new[] { 8, 4, 2, 2, 2, 4, 8 },
            ["+"] = new[] { 0, 4, 4, 31, 4, 4, 0 },
            [","] = new[] { 0, 0, 0, 0, 4, 4, 8 },
            ["-"] = new[] { 0, 0, 0, 31, 0, 0, 0 },
            ["."] = new[] { 0, 0, 0, 0, 0, 4, 4 },
            ["/"] = new[] { 1, 1, 2, 4, 8, 16, 16 },
            [":"] = new[] { 0, 4, 4, 0, 4, 4, 0 },
            ["?"] = new[] { 14, 17, 1, 2, 4, 0, 4 },
            ["_"] = new[] { 0, 0, 0, 0, 0, 0, 31 },
            ["["] = new[] { 14, 8, 8, 8, 8, 8, 14 },
            ["]"] = new[] { 14, 2, 2, 2, 2, 2, 14 },
            ["0"] = new[] { 14, 17, 19, 21, 25, 17, 14 },
            ["1"] = new[] { 4, 12, 4, 4, 4, 4, 14 },
            ["2"] = new[] { 14, 17, 1, 6, 8, 16, 31 },
            ["3"] = new[] { 31, 2, 4, 6, 1, 17, 14 },
            ["4"] = new[] { 2, 6, 10, 18, 31, 2, 2 },
            ["5"] = new[] { 31, 16, 30, 1, 1, 17, 14 },
            ["6"] = new[] { 6, 8, 16, 30, 17, 17, 14 },
            ["7"] = new[] { 31, 1, 2, 4, 8, 8, 8 },
            ["8"] = new[] { 14, 17, 17, 14, 17, 17, 14 },
            ["9"] = new[] { 14, 17, 17, 15, 1, 2, 12 },
            ["A"] = new[] { 14, 17, 17, 31, 17, 17, 17 },
            ["B"] = new[] { 30, 17, 17, 30, 17, 17, 30 },
            ["C"] = new[] { 14, 17, 16, 16, 16, 17, 14 },
            ["D"] = new[] { 28, 18, 17, 17, 17, 18, 28 },
            ["E"] = new[] { 31, 16, 16, 30, 16, 16, 31 },
            ["F"] = new[] { 31, 16, 16, 30, 16, 16, 16 },
            ["G"] = new[] { 14, 17, 16, 23, 17, 17, 15 },
            ["H"] = new[] { 17, 17, 17, 31, 17, 17, 17 },
            ["I"] = new[] { 14, 4, 4, 4, 4, 4, 14 },
            ["J"] = new[] { 7, 2, 2, 2, 2, 18, 12 },
            ["K"] = new[] { 17, 18, 20, 24, 20, 18, 17 },
            ["L"] = new[] { 16, 16, 16, 16, 16, 16, 31 },
            ["M"] = new[] { 17, 27, 21, 21, 17, 17, 17 },
            ["N"] = new[] { 17, 25, 21, 19, 17, 17, 17 },
            ["O"] = new[] { 14, 17, 17, 17, 17, 17, 14 },
            ["P"] = new[] { 30, 17, 17, 30, 16, 16, 16 },
            ["Q"] = new[] { 14, 17, 17, 17, 21, 18, 13 },
            ["R"] = new[] { 30, 17, 17, 30, 20, 18, 17 },
            ["S"] = new[] { 15, 16, 16, 14, 1, 1, 30 },
            ["T"] = new[] { 31, 4, 4, 4, 4, 4, 4 },
            ["U"] = new[] { 17, 17, 17, 17, 17, 17, 14 },
            ["V"] = new[] { 17, 17, 17, 17, 17, 10, 4 },
            ["W"] = new[] { 17, 17, 17, 21, 21, 27, 17 },
            ["X"] = new[] { 17, 17, 10, 4, 10, 17, 17 },
            ["Y"] = new[] { 17, 17, 10, 4, 4, 4, 4 },
            ["Z"] = new[] { 31, 1, 2, 4, 8, 16, 31 }
        };

        private static Shader _cachedShader;

        public static Shader GetLitOrUnlitShader()
        {
            if (_cachedShader != null) return _cachedShader;
            _cachedShader = Shader.Find("Standard");
            if (_cachedShader == null)
            {
                Material bundled = Resources.Load<Material>("CharacterPreviewUnlit")
                                   ?? Resources.Load<Material>("CharacterPreviewMetallic")
                                   ?? Resources.Load<Material>("CharacterPreviewSpecular");
                if (bundled != null && bundled.shader != null)
                    _cachedShader = bundled.shader;
            }
            if (_cachedShader == null)
            {
                _cachedShader = Shader.Find("Legacy Shaders/Diffuse")
                                ?? Shader.Find("Unlit/Texture")
                                ?? Shader.Find("Sprites/Default");
            }
            return _cachedShader;
        }

        public static Material CreateSolidColorMaterial(Color color, Transform ownerRoot = null)
        {
            RuntimeSceneResourceCleanup tracker = EnsureTracker(ownerRoot);
            var mat = tracker != null ? tracker.Track(new Material(GetLitOrUnlitShader())) : new Material(GetLitOrUnlitShader());
            Texture2D swatch = BuildSolidTexture(color);
            if (tracker != null) tracker.Track(swatch);
            mat.color = Color.white;
            mat.mainTexture = swatch;
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
            if (mat.HasProperty("_BaseColorTexture")) mat.SetTexture("_BaseColorTexture", swatch);
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.1f);
            return mat;
        }

        private static RuntimeSceneResourceCleanup EnsureTracker(Transform ownerRoot)
        {
            if (ownerRoot == null) return null;
            RuntimeSceneResourceCleanup existing = ownerRoot.GetComponent<RuntimeSceneResourceCleanup>();
            return existing != null ? existing : ownerRoot.gameObject.AddComponent<RuntimeSceneResourceCleanup>();
        }

        private static Texture2D BuildSolidTexture(Color color)
        {
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };
            Color32 c = color;
            var px = new Color32[16];
            for (int i = 0; i < 16; i++) px[i] = c;
            tex.SetPixels32(px);
            tex.Apply(false, false);
            return tex;
        }

        public static GameObject CreateLabeledBox(
            Transform parent,
            string entityId,
            string topTag,
            string mainLabel,
            string subtitle,
            Color baseColor,
            Vector3 bottomPosition,
            Vector3 size,
            WorldObjectKind kind,
            bool solidCollider)
        {
            var root = new GameObject(topTag + ":" + mainLabel);
            root.transform.SetParent(parent, false);
            root.transform.position = bottomPosition;

            GameObject cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.name = "BoxVisual";
            cube.transform.SetParent(root.transform, false);
            float sx = Mathf.Max(0.25f, size.x);
            float sy = Mathf.Max(0.25f, size.y);
            float sz = Mathf.Max(0.25f, size.z);
            cube.transform.localScale = new Vector3(sx, sy, sz);
            cube.transform.localPosition = new Vector3(0f, sy * 0.5f, 0f);
            FixCubeFaceUvsUpright(cube.GetComponent<MeshFilter>());

            BoxCollider col = cube.GetComponent<BoxCollider>();
            if (col != null) col.isTrigger = !solidCollider;

            RuntimeSceneResourceCleanup tracker = EnsureTracker(parent != null ? parent : root.transform);
            Texture2D tex = BuildFaceTexture(topTag, mainLabel, baseColor, 128);
            Renderer rend = cube.GetComponent<Renderer>();
            var mat = new Material(GetLitOrUnlitShader());
            if (tracker != null)
            {
                tracker.Track(tex);
                tracker.Track(mat);
            }
            mat.color = Color.white;
            mat.mainTexture = tex;
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
            if (mat.HasProperty("_BaseColorTexture")) mat.SetTexture("_BaseColorTexture", tex);
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.15f);
            rend.sharedMaterial = mat;

            string selectedText = $">> {mainLabel} [F] <<";
            WorldObjectView view = cube.AddComponent<WorldObjectView>();
            view.EntityId = entityId;
            view.DisplayLabel = mainLabel;
            view.SelectedLabel = selectedText;
            view.Subtitle = subtitle;
            view.Kind = kind;

            WorldObjectView rootView = root.AddComponent<WorldObjectView>();
            rootView.EntityId = entityId;
            rootView.DisplayLabel = mainLabel;
            rootView.SelectedLabel = selectedText;
            rootView.Subtitle = subtitle;
            rootView.Kind = kind;

            return root;
        }

        public static Texture2D BuildFaceTexture(string tag, string label, Color bg, int size = 128)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp
            };

            Color32 bg32 = bg;
            Color32 alt32 = new Color(Mathf.Max(0f, bg.r - 0.06f), Mathf.Max(0f, bg.g - 0.06f), Mathf.Max(0f, bg.b - 0.06f), 1f);
            Color32 border32 = new Color(Mathf.Max(0f, bg.r * 0.45f), Mathf.Max(0f, bg.g * 0.45f), Mathf.Max(0f, bg.b * 0.45f), 1f);
            float luma = 0.299f * bg.r + 0.587f * bg.g + 0.114f * bg.b;
            Color32 fg = luma > 0.62f ? new Color32(18, 20, 26, 255) : new Color32(248, 250, 252, 255);
            Color32 shadow = luma > 0.62f ? new Color32(235, 235, 240, 255) : new Color32(15, 18, 24, 255);

            var pixels = new Color32[size * size];
            int border = Mathf.Max(4, size / 20);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool isBorder = x < border || x >= size - border || y < border || y >= size - border;
                    bool stripe = ((x + y) / 12) % 2 == 0;
                    pixels[y * size + x] = isBorder ? border32 : (stripe ? bg32 : alt32);
                }
            }

            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(tag))
                lines.Add("[" + tag.Trim().ToUpperInvariant() + "]");
            WrapIntoLines((label ?? "BOX").ToUpperInvariant(), 12, 3, lines);

            int scale = 2;
            int charW = 5 * scale;
            int charH = 7 * scale;
            int gapX = 2;
            int gapY = 5;
            int totalH = lines.Count * charH + Mathf.Max(0, lines.Count - 1) * gapY;
            int topY = (size + totalH) / 2 - charH;

            for (int li = 0; li < lines.Count; li++)
            {
                string line = lines[li];
                int lineW = line.Length * charW + Mathf.Max(0, line.Length - 1) * gapX;
                int startX = Mathf.Max(border + 2, (size - lineW) / 2);
                int baseY = topY - li * (charH + gapY);

                for (int ci = 0; ci < line.Length; ci++)
                {
                    string key = line[ci].ToString();
                    if (!Font5x7.TryGetValue(key, out int[] glyph))
                        glyph = Font5x7["?"];

                    int x0 = startX + ci * (charW + gapX);
                    for (int gy = 0; gy < 7; gy++)
                    {
                        int mask = glyph[gy];
                        // Unity Texture2D Y=0 is bottom, so flip glyph row vertically!
                        int pyBase = baseY + (6 - gy) * scale;
                        for (int gx = 0; gx < 5; gx++)
                        {
                            if ((mask & (1 << (4 - gx))) == 0) continue;
                            int pxBase = x0 + gx * scale;
                            for (int sy = 0; sy < scale; sy++)
                            {
                                for (int sx = 0; sx < scale; sx++)
                                {
                                    SetPixelSafe(pixels, size, pxBase + sx + 1, pyBase + sy - 1, shadow);
                                    SetPixelSafe(pixels, size, pxBase + sx, pyBase + sy, fg);
                                }
                            }
                        }
                    }
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        public static AudioClip CreatePlaceholderTone(string name, float frequencyHz, float durationSeconds = 0.14f)
        {
            int rate = 24000;
            int count = Mathf.Max(256, Mathf.RoundToInt(rate * durationSeconds));
            var samples = new float[count];
            for (int i = 0; i < count; i++)
            {
                float t = i / (float)rate;
                float env = Mathf.Clamp01(1f - (i / (float)count));
                samples[i] = Mathf.Sin(2f * Mathf.PI * frequencyHz * t) * 0.18f * env;
            }
            AudioClip clip = AudioClip.Create(name, count, 1, rate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        private static Mesh _uprightCubeMesh;

        private static void FixCubeFaceUvsUpright(MeshFilter mf)
        {
            if (mf == null || mf.sharedMesh == null) return;
            if (_uprightCubeMesh == null)
            {
                Mesh src = mf.sharedMesh;
                _uprightCubeMesh = UnityEngine.Object.Instantiate(src);
                _uprightCubeMesh.name = "UprightLabeledCube";
                Vector3[] v = _uprightCubeMesh.vertices;
                Vector3[] n = _uprightCubeMesh.normals;
                var uv = new Vector2[v.Length];
                for (int i = 0; i < v.Length; i++)
                {
                    Vector3 norm = n[i];
                    Vector3 p = v[i];
                    float u, t;
                    if (Mathf.Abs(norm.z) > 0.5f)
                    {
                        // +Z face viewed from +Z has +X on left; -Z face viewed from -Z has -X on left
                        u = norm.z > 0f ? 0.5f - p.x : p.x + 0.5f;
                        t = p.y + 0.5f;
                    }
                    else if (Mathf.Abs(norm.x) > 0.5f)
                    {
                        // +X face viewed from +X has -Z on left; -X face viewed from -X has +Z on left
                        u = norm.x > 0f ? p.z + 0.5f : 0.5f - p.z;
                        t = p.y + 0.5f;
                    }
                    else
                    {
                        // Top (+Y) viewed from -Z looking +Z: +X is right, +Z is up
                        u = p.x + 0.5f;
                        t = norm.y > 0f ? p.z + 0.5f : 0.5f - p.z;
                    }
                    uv[i] = new Vector2(u, t);
                }
                _uprightCubeMesh.uv = uv;
            }
            mf.sharedMesh = _uprightCubeMesh;
        }

        public static Material CreateFloorGridMaterial(Color baseColor, Transform ownerRoot = null)
        {
            RuntimeSceneResourceCleanup tracker = EnsureTracker(ownerRoot);
            int size = 128;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Repeat
            };
            Color32 cA = baseColor;
            Color32 cB = new Color(Mathf.Max(0f, baseColor.r - 0.04f), Mathf.Max(0f, baseColor.g - 0.04f), Mathf.Max(0f, baseColor.b - 0.04f), 1f);
            Color32 line = new Color(Mathf.Min(1f, baseColor.r + 0.09f), Mathf.Min(1f, baseColor.g + 0.09f), Mathf.Min(1f, baseColor.b + 0.09f), 1f);
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    bool border = x < 2 || y < 2;
                    bool checker = ((x / 64) + (y / 64)) % 2 == 0;
                    px[y * size + x] = border ? line : (checker ? cA : cB);
                }
            }
            tex.SetPixels32(px);
            tex.Apply(false, false);

            var mat = new Material(GetLitOrUnlitShader());
            if (tracker != null)
            {
                tracker.Track(tex);
                tracker.Track(mat);
            }
            mat.color = Color.white;
            mat.mainTexture = tex;
            mat.mainTextureScale = new Vector2(12f, 12f);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
            if (mat.HasProperty("_BaseColorTexture")) mat.SetTexture("_BaseColorTexture", tex);
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.08f);
            return mat;
        }

        private static void SetPixelSafe(Color32[] pixels, int size, int x, int y, Color32 c)
        {
            if (x >= 0 && x < size && y >= 0 && y < size)
                pixels[y * size + x] = c;
        }

        private static void WrapIntoLines(string text, int maxCols, int maxLines, List<string> target)
        {
            string[] words = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string cur = "";
            int added = 0;
            foreach (string raw in words)
            {
                string word = raw.Length > maxCols ? raw.Substring(0, maxCols) : raw;
                string cand = cur.Length == 0 ? word : cur + " " + word;
                if (cand.Length <= maxCols)
                {
                    cur = cand;
                }
                else
                {
                    if (cur.Length > 0)
                    {
                        target.Add(cur);
                        added++;
                        if (added >= maxLines) return;
                    }
                    cur = word;
                }
            }
            if (cur.Length > 0 && added < maxLines)
                target.Add(cur);
        }
    }
}
