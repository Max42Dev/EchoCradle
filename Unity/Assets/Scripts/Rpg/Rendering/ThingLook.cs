using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>What the map says about a thing beyond its model: it moves in the wind, it gives light.</summary>
    public static class ThingLook
    {
        private static readonly int Sway = Shader.PropertyToID("_Sway"), Tall = Shader.PropertyToID("_Tall"), Low = Shader.PropertyToID("_Low"),
            Through = Shader.PropertyToID("_Through"), Grain = Shader.PropertyToID("_Grain");

        /// <param name="metres">Metres of one unit of the model.</param>
        public static void Dress(GameObject model, MapAsset asset, float metres)
        {
            Bounds all = default;
            bool any = false;
            foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true))
            {
                Bounds own = renderer.localBounds;
                foreach (Material material in renderer.sharedMaterials)
                {
                    if (material == null) continue;
                    material.enableInstancing = true;
                    material.SetFloat(Low, own.min.y);
                    material.SetFloat(Tall, own.size.y);
                    material.SetFloat(Sway, asset.Sways * Mathf.Min(1.4f, 0.16f * asset.Height));
                    material.SetFloat(Through, asset.Sways > 0f ? 0.6f : 0f);
                    material.SetFloat(Grain, 1f);
                }
                if (any) all.Encapsulate(own); else all = own;
                any = true;
            }
            if (any && asset.Light.Length > 0)
                Lamp.Add(model, new Vector3(0f, asset.Height * 0.8f / Mathf.Max(metres, 1e-3f), 0f), asset.Light, asset.LightReach);
        }
    }
}
