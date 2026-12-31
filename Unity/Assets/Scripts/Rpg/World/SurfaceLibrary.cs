using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Computes every surface once, on a worker thread, and keeps its textures and wall material.</summary>
    public sealed class SurfaceLibrary
    {
        public sealed class Entry
        {
            public Task<BakedSurface> Baking;
            public Texture2D Color, Detail;
            public Material Wall;
            public float Natural, Glow;
        }

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>();

        private static string Key(SurfaceRecipe r) => r.Name + "|" + r.Base + "|" + r.Shine + "|" + r.Metal + "|" + r.Glow + "|" +
            string.Join("|", r.Layers.Select(l => l.Pattern + l.Size + l.Color));

        /// <summary>Starts the computation if needed; textures exist once it is done and this is called again.</summary>
        public Entry Get(SurfaceRecipe recipe)
        {
            string key = Key(recipe);
            if (!_entries.TryGetValue(key, out Entry entry))
                _entries[key] = entry = new Entry { Baking = Task.Run(() => SurfaceBaker.Bake(recipe)) };
            if (entry.Color != null || !entry.Baking.IsCompleted) return entry;
            BakedSurface baked = entry.Baking.Result;
            entry.Color = Picture(recipe.Name, baked.Color, false);
            entry.Detail = Picture(recipe.Name + " detail", baked.Detail, true);
            entry.Natural = baked.Natural ? 1f : 0f;
            entry.Glow = baked.Glow;
            entry.Wall = new Material(Shader.Find("EchoCradle/PlaceSurface")) { name = recipe.Name, mainTexture = entry.Color };
            entry.Wall.SetTexture("_Detail", entry.Detail);
            entry.Wall.SetFloat("_Glow", entry.Glow);
            entry.Wall.mainTextureScale = Vector2.one / SurfaceBaker.TileMetres;
            baked.Color = baked.Detail = null;
            return entry;
        }

        private static Texture2D Picture(string name, Color32[] pixels, bool linear)
        {
            var texture = new Texture2D(SurfaceBaker.Size, SurfaceBaker.Size, TextureFormat.RGBA32, true, linear)
                { name = name, wrapMode = TextureWrapMode.Repeat, anisoLevel = 6 };
            texture.SetPixels32(pixels);
            texture.Apply(true, true);
            return texture;
        }

        public void Clear()
        {
            foreach (Entry entry in _entries.Values)
            {
                Destroy(entry.Color);
                Destroy(entry.Detail);
                Destroy(entry.Wall);
            }
            _entries.Clear();
        }

        public static void Destroy(Object o)
        {
            if (o == null) return;
            if (Application.isPlaying) Object.Destroy(o); else Object.DestroyImmediate(o);
        }
    }
}
