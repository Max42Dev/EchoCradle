using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>The visible ground of one place. Built in small steps so the game never stutters.</summary>
    public sealed class PlaceView
    {
        public readonly GameObject Root;
        public readonly PlaceGround Ground;
        private static readonly SurfaceRecipe Glass = new SurfaceRecipe
        {
            Name = "window glass", Base = "#1a2129", Shine = 0.95f, Metal = 0.4f,
            Layers = { new SurfaceLayer { Pattern = "stains", Size = 2f, Color = "#222c36" } }
        };

        private readonly SurfaceLibrary _surfaces;
        private readonly List<UnityEngine.Object> _owned = new List<UnityEngine.Object>();
        private readonly Texture2D[] _weights = new Texture2D[3];
        private Material _material;
        private Texture2DArray _colors, _details;
        public bool Built { get; private set; }

        public PlaceView(PlaceGround ground, SurfaceLibrary surfaces)
        {
            Ground = ground;
            _surfaces = surfaces;
            Root = new GameObject("Place " + ground.X + "," + ground.Y);
        }

        public IEnumerator Build(uint seed, Func<int, int, GridMap> neighbour)
        {
            Mesh land = Own(PlaceMeshes.Land(Ground));
            yield return null;
            _material = Own(new Material(Shader.Find("EchoCradle/PlaceGround")));
            _material.SetVector("_Place", new Vector4(Ground.X * WorldAtlas.PlaceSize, 0f, Ground.Y * WorldAtlas.PlaceSize, SurfaceBaker.TileMetres));
            IEnumerator paint = Repaint(seed, neighbour);
            while (paint.MoveNext()) yield return paint.Current;
            Part("Land", land, true, _material);
            yield return null;
            for (int i = 0; i < Ground.Liquids.Count; i++)
            {
                Mesh liquid = PlaceMeshes.Liquid(Ground, i);
                if (liquid != null) Part("Liquid", Own(liquid), false, LiquidMaterial(Ground.Liquids[i]));
            }
            yield return null;
            foreach (Bridge bridge in Ground.Bridges)
                Part("Bridge", Own(BuildingBuilder.Deck(bridge)), true, Wall(bridge.Surface));
            while (_surfaces.Get(Glass).Wall == null) yield return null;
            Material glass = _surfaces.Get(Glass).Wall;
            foreach (PlacedSpot spot in Ground.Spots.Where(s => s.Spot.IsBuilding))
            {
                yield return null;
                Mesh mesh = Own(BuildingBuilder.Build(spot.Spot, TerrainNoise.HashText(spot.Spot.Description) + seed));
                GameObject part = Part(spot.Spot.Description, mesh, true, Wall(spot.Spot.WallSurface), Wall(spot.Spot.RoofSurface), glass);
                part.transform.localPosition = new Vector3(spot.Position.x, spot.Height, spot.Position.y);
                part.transform.localRotation = Quaternion.Euler(0f, spot.Yaw, 0f);
            }
            Built = true;
        }

        /// <summary>Computes which surface shows where; again when a neighbour appears.</summary>
        public IEnumerator Repaint(uint seed, Func<int, int, GridMap> neighbour)
        {
            var around = new Dictionary<(int, int), GridMap>();
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if (dx != 0 || dy != 0) around[(Ground.X + dx, Ground.Y + dy)] = neighbour?.Invoke(Ground.X + dx, Ground.Y + dy);
            Task<PlacePaint> painting = Task.Run(() => PlacePainter.Paint(Ground, seed, (x, y) => around[(x, y)]));
            while (!painting.IsCompleted) yield return null;
            PlacePaint paint = painting.Result;
            var recipes = new Dictionary<string, SurfaceRecipe>();
            foreach (GridMap map in new[] { Ground.Map }.Concat(around.Values.Where(m => m != null)))
                foreach (SurfaceRecipe recipe in map.Surfaces)
                    if (!recipes.ContainsKey(recipe.Name)) recipes[recipe.Name] = recipe;
            List<SurfaceRecipe> used = paint.Surfaces.Select(name => recipes[name]).ToList();
            foreach (SurfaceRecipe recipe in used)
                while (_surfaces.Get(recipe).Color == null) yield return null;
            Texture2DArray colors = Pictures(used.Select(r => _surfaces.Get(r).Color).ToList());
            Texture2DArray details = Pictures(used.Select(r => _surfaces.Get(r).Detail).ToList());
            var info = new Vector4[PlacePaint.Slots];
            for (int i = 0; i < used.Count; i++) info[i] = new Vector4(_surfaces.Get(used[i]).Natural, _surfaces.Get(used[i]).Glow, 0f, 0f);
            _material.SetTexture("_Colors", colors);
            _material.SetTexture("_Details", details);
            _material.SetVectorArray("_Info", info);
            for (int i = 0; i < 3; i++)
            {
                if (_weights[i] == null)
                    _weights[i] = Own(new Texture2D(PlacePaint.Size, PlacePaint.Size, TextureFormat.RGBA32, false, true) { wrapMode = TextureWrapMode.Clamp });
                _weights[i].SetPixels32(paint.Weights[i]);
                _weights[i].Apply(false);
                _material.SetTexture("_Weights" + i, _weights[i]);
            }
            SurfaceLibrary.Destroy(_colors);
            SurfaceLibrary.Destroy(_details);
            _colors = colors;
            _details = details;
        }

        private static Texture2DArray Pictures(List<Texture2D> pictures)
        {
            var array = new Texture2DArray(SurfaceBaker.Size, SurfaceBaker.Size, pictures.Count, TextureFormat.RGBA32, true, true)
                { wrapMode = TextureWrapMode.Repeat, anisoLevel = 6 };
            array.Apply(false, true);
            for (int i = 0; i < pictures.Count; i++) Graphics.CopyTexture(pictures[i], 0, array, i);
            return array;
        }

        private Material Wall(string surface)
        {
            SurfaceRecipe recipe = Ground.Map.Surfaces.First(s => s.Name == surface);
            SurfaceLibrary.Entry entry = _surfaces.Get(recipe);
            if (entry.Color == null) { entry.Baking.Wait(); entry = _surfaces.Get(recipe); }
            return entry.Wall;
        }

        /// <summary>"muddy water #5a4a32", "lava #ff5a10 glow 2"</summary>
        private Material LiquidMaterial(string liquid)
        {
            Match color = Regex.Match(liquid, "#[0-9a-fA-F]{6}"), glow = Regex.Match(liquid, @"glow\s+(\d+(\.\d+)?)");
            var material = Own(new Material(Shader.Find("EchoCradle/PlaceLiquid")));
            Color c = SurfaceBaker.ToColor(color.Success ? color.Value : "#2f5f66");
            float shine = glow.Success ? Mathf.Min(3f, float.Parse(glow.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) : 0f;
            c.a = shine > 0f ? 1f : 0.86f;
            material.color = c;
            material.SetFloat("_Glow", shine);
            material.SetFloat("_Speed", shine > 0f ? 0.3f : 1f);
            material.SetVector("_Place", new Vector4(Ground.X * WorldAtlas.PlaceSize, 0f, Ground.Y * WorldAtlas.PlaceSize, 0f));
            return material;
        }

        private GameObject Part(string name, Mesh mesh, bool solid, params Material[] materials)
        {
            var part = new GameObject(name);
            part.transform.SetParent(Root.transform, false);
            part.AddComponent<MeshFilter>().sharedMesh = mesh;
            part.AddComponent<MeshRenderer>().sharedMaterials = materials;
            if (solid) part.AddComponent<MeshCollider>().sharedMesh = mesh;
            part.layer = name == "Land" ? 8 : name == "Liquid" ? 0 : 9; // Land, structures: see the game controller.
            return part;
        }

        private T Own<T>(T o) where T : UnityEngine.Object { _owned.Add(o); return o; }

        public void Dispose()
        {
            SurfaceLibrary.Destroy(Root);
            foreach (UnityEngine.Object o in _owned) SurfaceLibrary.Destroy(o);
            SurfaceLibrary.Destroy(_colors);
            SurfaceLibrary.Destroy(_details);
        }

        private static Color Tint(Color c) => Color.Lerp(c, Color.white * Mathf.Max(c.grayscale, 0.3f), 0.55f);

        /// <summary>Sky, light and haze of a place; <paramref name="blend"/> 0..1 on the way from one place to the next.</summary>
        public static void ApplySky(SkyRecipe from, SkyRecipe to, float blend, Light sun, ref Material material)
        {
            if (material == null) material = new Material(Shader.Find("EchoCradle/PlaceSky"));
            Color top = Color.Lerp(SurfaceBaker.ToColor(from.Top), SurfaceBaker.ToColor(to.Top), blend);
            Color horizon = Color.Lerp(SurfaceBaker.ToColor(from.Horizon), SurfaceBaker.ToColor(to.Horizon), blend);
            Color light = Color.Lerp(SurfaceBaker.ToColor(from.Sun), SurfaceBaker.ToColor(to.Sun), blend);
            float clouds = Mathf.Lerp(from.Clouds, to.Clouds, blend), haze = Mathf.Lerp(from.Haze, to.Haze, blend);
            material.SetColor("_Top", top);
            material.SetColor("_Horizon", horizon);
            material.SetColor("_Sun", light);
            material.SetFloat("_Clouds", clouds);
            material.SetVector("_SunDirection", -sun.transform.forward);
            RenderSettings.skybox = material;
            // The sky may be any colour; the light is only tinted by it, so things keep their own colours.
            sun.color = Color.Lerp(light, Color.white, 0.55f);
            sun.intensity = 1.25f - 0.45f * clouds;
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = Tint(Color.Lerp(top, horizon, 0.5f)) * 0.62f;
            RenderSettings.ambientEquatorColor = Tint(horizon) * 0.45f;
            RenderSettings.ambientGroundColor = Tint(horizon) * 0.25f;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = horizon;
            // The air closes before the end of the built land (at least 150 m around the player).
            RenderSettings.fogStartDistance = Mathf.Lerp(70f, 5f, haze);
            RenderSettings.fogEndDistance = Mathf.Lerp(148f, 90f, haze);
        }
    }
}
