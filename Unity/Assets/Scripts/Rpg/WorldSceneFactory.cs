using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Procedural scene helpers: entity roots with invisible colliders (generated meshes
    /// provide every visual), floor/rail materials and synthesized placeholder SFX.
    /// </summary>
    public static class WorldSceneFactory
    {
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

        /// <summary>
        /// Entity root (pivot on the ground) with its gameplay identity and an invisible
        /// collider child sized to the fitted visual. Nothing is rendered here.
        /// </summary>
        public static GameObject CreateEntity(
            Transform parent,
            string entityId,
            WorldObjectKind kind,
            string label,
            string subtitle,
            Vector3 groundPosition,
            Bounds colliderBounds,
            bool solidCollider)
        {
            var root = new GameObject(kind + ":" + label);
            root.transform.SetParent(parent, false);
            root.transform.position = groundPosition;

            var colliderGo = new GameObject("Collider");
            colliderGo.transform.SetParent(root.transform, false);
            BoxCollider col = colliderGo.AddComponent<BoxCollider>();
            col.center = colliderBounds.center;
            col.size = new Vector3(
                Mathf.Max(0.2f, colliderBounds.size.x),
                Mathf.Max(0.2f, colliderBounds.size.y),
                Mathf.Max(0.2f, colliderBounds.size.z));
            col.isTrigger = !solidCollider;

            string selectedText = $">> {label} [F] <<";
            float labelHeight = Mathf.Max(0.6f, colliderBounds.max.y + 0.35f);
            Configure(colliderGo.AddComponent<WorldObjectView>(), entityId, kind, label, selectedText, subtitle, labelHeight);
            Configure(root.AddComponent<WorldObjectView>(), entityId, kind, label, selectedText, subtitle, labelHeight);
            return root;
        }

        /// <summary>Sizes the invisible collider and label height to the fitted visual bounds.</summary>
        public static void FitCollider(GameObject root, Bounds bounds)
        {
            Transform child = root.transform.Find("Collider");
            BoxCollider col = child != null ? child.GetComponent<BoxCollider>() : null;
            if (col == null) return;
            col.center = bounds.center;
            col.size = new Vector3(Mathf.Max(0.2f, bounds.size.x), Mathf.Max(0.2f, bounds.size.y), Mathf.Max(0.2f, bounds.size.z));
            float labelHeight = Mathf.Max(0.6f, bounds.max.y + 0.35f);
            foreach (WorldObjectView view in root.GetComponentsInChildren<WorldObjectView>(true)) view.LabelHeight = labelHeight;
        }

        private static void Configure(WorldObjectView view, string entityId, WorldObjectKind kind, string label,
            string selectedText, string subtitle, float labelHeight)
        {
            view.EntityId = entityId;
            view.DisplayLabel = label;
            view.SelectedLabel = selectedText;
            view.Subtitle = subtitle;
            view.Kind = kind;
            view.LabelHeight = labelHeight;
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
    }
}
