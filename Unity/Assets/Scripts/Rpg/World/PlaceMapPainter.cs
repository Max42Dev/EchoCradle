using System;
using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Draws the map of one place from its computed ground: surfaces and liquids in their own colours, hills by light
    /// from the north-west, then ways, trees, bridges and houses with outlines. North is up. Works on any thread.
    /// </summary>
    public sealed class PlaceMapPainter
    {
        public const int PixelsPerMetre = 4, Size = PlaceGround.Half * 2 * PixelsPerMetre;

        private const int N = PlaceGround.Points;
        private const byte Land = 0, Way = 1, Wet = 2;
        private static readonly Vector2 ToLight = new Vector2(-0.7071f, 0.7071f);

        private readonly PlaceGround _ground;
        private readonly Color[] _pixels = new Color[Size * Size];
        private readonly byte[] _kinds = new byte[Size * Size];
        private readonly Dictionary<string, Color> _surfaces = new Dictionary<string, Color>();

        private PlaceMapPainter(PlaceGround ground) => _ground = ground;

        /// <summary>The pixels of a texture of <see cref="Size"/> x <see cref="Size"/>, the south-west corner first.</summary>
        public static Color32[] Paint(PlaceGround ground)
        {
            var painter = new PlaceMapPainter(ground);
            if (ground.Map == null) Array.Fill(painter._pixels, new Color(0.45f, 0.5f, 0.4f)); // Flat test ground.
            else painter.PaintAll();
            var result = new Color32[Size * Size];
            for (int i = 0; i < result.Length; i++)
            {
                Color c = painter._pixels[i];
                c.a = 1f;
                result[i] = c;
            }
            return result;
        }

        /// <summary>The pixel a point of the place lies in. Local metres.</summary>
        public static int PixelAt(float metres) => Mathf.Clamp(Mathf.FloorToInt((metres + PlaceGround.Half) * PixelsPerMetre), 0, Size - 1);

        private static Vector2 PointOf(int px, int py) =>
            new Vector2((px + 0.5f) / PixelsPerMetre - PlaceGround.Half, (py + 0.5f) / PixelsPerMetre - PlaceGround.Half);

        private void PaintAll()
        {
            foreach (SurfaceRecipe recipe in _ground.Map.Surfaces) _surfaces[recipe.Name] = ColorOf(recipe);
            PaintLand();
            PaintWays();
            Outline();
            foreach (PlacedThing thing in _ground.Things)
                if (!thing.Asset.IsBuilding && thing.Asset.Longest >= 1.2f) PaintThing(thing);
            foreach (Bridge bridge in _ground.Bridges) PaintBridge(bridge);
            foreach (PlacedThing thing in _ground.Things)
                if (thing.Asset.IsBuilding) PaintHouse(thing);
        }

        /// <summary>A surface seen from far away: its base with a share of its patterns and of what grows on it.</summary>
        public static Color ColorOf(SurfaceRecipe recipe)
        {
            Color color = SurfaceBaker.ToColor(recipe.Base);
            foreach (SurfaceLayer layer in recipe.Layers) color = Color.Lerp(color, SurfaceBaker.ToColor(layer.Color), 0.15f);
            if (recipe.Grows > 0f && recipe.GrowsColor.Length > 0) color = Color.Lerp(color, SurfaceBaker.ToColor(recipe.GrowsColor), 0.35f);
            return color;
        }

        private Color Surface(string name) => _surfaces.TryGetValue(name ?? "", out Color color) ? color : Color.gray;

        private static float Brightness(Color c) => 0.3f * c.r + 0.59f * c.g + 0.11f * c.b;

        private static Color Shaded(Color c, float light) => light <= 1f ? c * light : Color.Lerp(c, Color.white, light - 1f);

        // ---------------- Land and liquids ----------------

        private void PaintLand()
        {
            var squares = new Color[GridMap.Size * GridMap.Size];
            for (int y = 0; y < GridMap.Size; y++)
            for (int x = 0; x < GridMap.Size; x++)
                squares[y * GridMap.Size + x] = Surface(_ground.Map.At(x, y).Surface);
            Color steepColor = Surface(_ground.Map.SteepSurface.Length > 0 ? _ground.Map.SteepSurface : _ground.Map.At(0, 0).Surface);
            float[] light = new float[N * N], steep = new float[N * N];
            for (int z = 0; z < N; z++)
            for (int x = 0; x < N; x++)
            {
                int i = PlaceGround.Index(x, z), w = Mathf.Max(0, x - 1), e = Mathf.Min(N - 1, x + 1), s = Mathf.Max(0, z - 1), n = Mathf.Min(N - 1, z + 1);
                var rise = new Vector2((_ground.Heights[PlaceGround.Index(e, z)] - _ground.Heights[PlaceGround.Index(w, z)]) / (e - w),
                    (_ground.Heights[PlaceGround.Index(x, n)] - _ground.Heights[PlaceGround.Index(x, s)]) / (n - s));
                light[i] = 1f - Mathf.Clamp(0.55f * Vector2.Dot(rise, ToLight), -0.3f, 0.4f);
                steep[i] = TerrainNoise.Step(0.75f, 1.15f, rise.magnitude);
            }
            var liquids = new List<LiquidLook>();
            foreach (string liquid in _ground.Liquids) liquids.Add(LiquidLook.Of(liquid));
            for (int py = 0; py < Size; py++)
            for (int px = 0; px < Size; px++)
            {
                Vector2 p = PointOf(px, py);
                float gx = p.x + PlaceGround.Half + 1, gz = p.y + PlaceGround.Half + 1;
                int ix = (int)gx, iz = (int)gz, i = PlaceGround.Index(ix, iz), at = py * Size + px;
                float u = gx - ix, v = gz - iz;
                float Mix(float[] values) => TerrainNoise.Lerp(TerrainNoise.Lerp(values[i], values[i + 1], u), TerrainNoise.Lerp(values[i + N], values[i + N + 1], u), v);
                float level = PlaceGround.NoWater;
                int liquid = 0;
                for (int k = 0; k < 4; k++) // Between two liquids only the higher one is seen.
                {
                    int corner = i + (k & 1) + (k >> 1) * N;
                    if (_ground.Water[corner] <= level) continue;
                    level = _ground.Water[corner];
                    liquid = _ground.LiquidAt[corner];
                }
                float depth = level - Mix(_ground.Heights);
                if (depth > 0f)
                {
                    _kinds[at] = Wet;
                    _pixels[at] = LiquidPixel(liquids[liquid], depth, px, py);
                    continue;
                }
                (int sx, int sz) = PlacePainter.SquareAt(_ground, p.x, p.y, _ground.Seed);
                Color color = squares[Mathf.Clamp(sz, 0, GridMap.Size - 1) * GridMap.Size + Mathf.Clamp(sx, 0, GridMap.Size - 1)];
                color = Color.Lerp(color, steepColor, Mix(steep));
                int near = PlaceGround.Index(Mathf.RoundToInt(gx), Mathf.RoundToInt(gz));
                if (_ground.PathSurfaces.Count > 0) color = Color.Lerp(color, Surface(_ground.PathSurfaces[_ground.PathSurfaceAt[near]]), Mix(_ground.Path));
                _pixels[at] = Shaded(color, Mix(light));
            }
        }

        /// <summary>Darker where it is deep, with small waves, so that even brown or green water looks like a liquid.</summary>
        private static Color LiquidPixel(LiquidLook look, float depth, int px, int py)
        {
            Color color = look.Glow > 0f ? Shaded(look.Color, 1.1f) : Shaded(look.Color, 1.12f - 0.3f * Mathf.Clamp01(depth / 2.5f));
            const int high = 14, wide = 32;
            int row = py / high, x = (px + row % 2 * wide / 2) % wide;
            int wave = high / 2 + Mathf.RoundToInt(1.5f * Mathf.Sin(x * Mathf.PI / 7f));
            return x < 15 && Mathf.Abs(py % high - wave) < 1 ? Shaded(color, 1.28f) : color;
        }

        // ---------------- Ways ----------------

        /// <summary>A way often has the surface of the ground beside it: it is drawn lighter than that, or darker on bright ground.</summary>
        private void PaintWays()
        {
            foreach (PlaceWay way in _ground.Roads)
            {
                Color color = Surface(way.Surface);
                for (int i = 0; i < way.Points.Count; i++)
                    Stroke(way.Points[i], way.Points[Mathf.Min(i + 1, way.Points.Count - 1)], way.Width * 0.5f, (at, _, __) =>
                    {
                        if (_kinds[at] != Land) return;
                        _kinds[at] = Way;
                        float ground = Brightness(_pixels[at]), own = Brightness(color);
                        bool darker = ground > 0.75f || own < ground - 0.12f;
                        _pixels[at] = darker ? Shaded(color, 0.72f) : Shaded(color, 1.38f);
                    });
            }
        }

        /// <summary>A dark line around ways, and around liquids with a light one inside it.</summary>
        private void Outline()
        {
            var light = new float[Size * Size];
            for (int py = 0; py < Size; py++)
            for (int px = 0; px < Size; px++)
            {
                int at = py * Size + px;
                byte kind = _kinds[at];
                if (kind != Wet) light[at] = Near(px, py, 2, Wet) ? 0.5f : kind == Land && Near(px, py, 1, Way) ? 0.62f : 1f;
                else light[at] = Near(px, py, 3, Land) || Near(px, py, 3, Way) ? 1.3f : 1f;
            }
            for (int i = 0; i < light.Length; i++)
                if (light[i] != 1f) _pixels[i] = Shaded(_pixels[i], light[i]);
        }

        private bool Near(int px, int py, int far, byte kind) =>
            px >= far && _kinds[py * Size + px - far] == kind || px < Size - far && _kinds[py * Size + px + far] == kind ||
            py >= far && _kinds[(py - far) * Size + px] == kind || py < Size - far && _kinds[(py + far) * Size + px] == kind;

        /// <summary>Calls back for every pixel within reach of a line: pixel, metres from the line, metres along it.</summary>
        private static void Stroke(Vector2 from, Vector2 to, float reach, Action<int, float, float> visit)
        {
            Vector2 way = to - from;
            float length = way.magnitude;
            Vector2 along = length > 0.001f ? way / length : Vector2.up;
            for (int py = PixelAt(Mathf.Min(from.y, to.y) - reach); py <= PixelAt(Mathf.Max(from.y, to.y) + reach); py++)
            for (int px = PixelAt(Mathf.Min(from.x, to.x) - reach); px <= PixelAt(Mathf.Max(from.x, to.x) + reach); px++)
            {
                Vector2 p = PointOf(px, py) - from;
                float far = Vector2.Dot(p, along), aside = (p - along * Mathf.Clamp(far, 0f, length)).magnitude;
                if (aside <= reach) visit(py * Size + px, aside, far);
            }
        }

        // ---------------- What stands here ----------------

        /// <summary>Pale planks between two dark rails.</summary>
        private void PaintBridge(Bridge bridge)
        {
            const float rail = 0.55f;
            Color planks = Color.Lerp(Surface(bridge.Surface), new Color(0.86f, 0.72f, 0.5f), 0.5f), rails = new Color(0.16f, 0.1f, 0.06f);
            float half = Mathf.Max(1f, bridge.Width * 0.5f), walked = 0f;
            for (int pass = 0; pass < 2; pass++) // The rails first: the planks of the next piece cover their ends.
            for (int i = 0; i + 1 < bridge.Points.Count; i++)
            {
                Vector2 from = new Vector2(bridge.Points[i].x, bridge.Points[i].z), to = new Vector2(bridge.Points[i + 1].x, bridge.Points[i + 1].z);
                float start = walked;
                if (pass == 0) Stroke(from, to, half + rail, (at, _, __) => _pixels[at] = rails);
                else Stroke(from, to, half, (at, _, far) => _pixels[at] = Shaded(planks, Mathf.Repeat(start + far, 1.5f) < 0.4f ? 0.6f : 1.05f));
                if (pass == 1) walked += (to - from).magnitude;
            }
        }

        /// <summary>A round crown for what grows, else its outline on the ground. Darker than the ground: the data knows no colour.</summary>
        private void PaintThing(PlacedThing thing)
        {
            float wide = Mathf.Max(0.8f, thing.Box.Width), deep = Mathf.Max(0.8f, thing.Box.Depth);
            float crown = Mathf.Max(thing.Asset.Width, thing.Asset.Depth) * thing.Scale * 0.5f;
            bool round = thing.Grown || crown > Mathf.Max(wide, deep) * 0.75f;
            float reach = round ? Mathf.Max(0.5f, crown) : 0.5f * Mathf.Sqrt(wide * wide + deep * deep);
            Vector2 centre = thing.Box.Centre;
            Stroke(centre, centre, reach + 0.3f, (at, far, _) =>
            {
                Vector2 d = PointOf(at % Size, at / Size) - centre;
                float edge = round ? reach - far
                    : Mathf.Min(wide * 0.5f - Mathf.Abs(Vector2.Dot(d, thing.Box.Right)), deep * 0.5f - Mathf.Abs(Vector2.Dot(d, thing.Box.Front)));
                if (edge < 0f) return;
                _pixels[at] = Shaded(_pixels[at], edge < 0.3f ? 0.55f : round && Vector2.Dot(d, ToLight) > reach * 0.15f ? 0.86f : 0.72f);
            });
        }

        /// <summary>The roof from above: dark outline, one side in the light, and a shadow to the south-east.</summary>
        private void PaintHouse(PlacedThing house)
        {
            PlaceBox box = house.Box;
            MapAsset asset = house.Asset;
            Color roof = Surface(asset.Roof == "none" || asset.RoofSurface.Length == 0 ? asset.WallSurface : asset.RoofSurface);
            Vector2 shadow = box.Centre - ToLight * 1.1f;
            Stroke(shadow, shadow, box.Reach, (at, _, __) =>
            {
                if (box.Distance(PointOf(at % Size, at / Size) + ToLight * 1.1f) <= 0f) _pixels[at] = Shaded(_pixels[at], 0.55f);
            });
            bool ridgeAcross = box.Depth > box.Width; // The ridge runs along the longer side.
            Vector2 slope = ridgeAcross ? box.Right : box.Front;
            float lit = Vector2.Dot(slope, ToLight) >= 0f ? 1f : -1f, half = Mathf.Min(box.Width, box.Depth) * 0.5f;
            Stroke(box.Centre, box.Centre, box.Reach, (at, far, _) =>
            {
                Vector2 d = PointOf(at % Size, at / Size) - box.Centre;
                float edge = Mathf.Min(box.Width * 0.5f - Mathf.Abs(Vector2.Dot(d, box.Right)), box.Depth * 0.5f - Mathf.Abs(Vector2.Dot(d, box.Front)));
                if (edge < 0f) return;
                float side = Vector2.Dot(d, slope) * lit, light = 1.1f;
                if (asset.Roof == "gable") light = Mathf.Abs(side) < 0.16f ? 0.6f : side > 0f ? 1.3f : 0.85f;
                else if (asset.Roof == "dome" && far < half) light = Mathf.Lerp(0.8f, 1.4f, 0.5f + 0.5f * Vector2.Dot(d, ToLight) / half);
                _pixels[at] = edge < 0.5f ? new Color(0.1f, 0.07f, 0.06f) : Shaded(roof, light);
            });
        }
    }
}
