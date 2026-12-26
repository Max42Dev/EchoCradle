using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Procedural scene helpers: entity roots with invisible colliders (generated meshes
    /// provide every visual) and synthesized placeholder SFX.
    /// </summary>
    public static class WorldSceneFactory
    {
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
    }
}
