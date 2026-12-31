using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace EchoCradle.Rpg
{
    /// <summary>The picture the builder gets after every step: the place from above, north up.</summary>
    public static class PlaceTopView
    {
        private const int Scale = 6, Size = PlaceGround.Half * 2 * Scale;

        /// <summary>A PNG file; works on any thread.</summary>
        public static byte[] Picture(PlaceBuilder place)
        {
            PlaceGround ground = place.Ground;
            var pixels = new Color32[Size * Size];
            Dictionary<string, Color32> colors = ground.Map.Surfaces.ToDictionary(s => s.Name, s =>
            {
                Color32 c = SurfaceBaker.ToColor(s.Base);
                return new Color32((byte)(c.r * 0.7f + 60f), (byte)(c.g * 0.7f + 60f), (byte)(c.b * 0.7f + 60f), 255);
            });
            Vector2 Centre(int x, int y) => new Vector2((x + 0.5f) / Scale - PlaceGround.Half, (y + 0.5f) / Scale - PlaceGround.Half);
            for (int y = 0; y < Size; y += 3)
            for (int x = 0; x < Size; x += 3)
            {
                Vector2 p = Centre(x + 1, y + 1);
                int i = PlaceGround.Index(Mathf.RoundToInt(p.x) + PlaceGround.Half + 1, Mathf.RoundToInt(p.y) + PlaceGround.Half + 1);
                Color32 c = ground.Path[i] > 0.5f ? colors[ground.PathSurfaces[ground.PathSurfaceAt[i]]]
                    : !ground.IsDry(p.x, p.y) ? new Color32(60, 110, 170, 255) : colors[PlacePainter.LegendAt(ground, p.x, p.y).Surface];
                for (int k = 0; k < 9; k++) pixels[(y + k / 3) * Size + x + k % 3] = c;
            }
            void Draw(PlaceBox box, Color32 color)
            {
                float r = box.Reach + 1f;
                int Pixel(float v) => Mathf.Clamp(Mathf.RoundToInt((v + PlaceGround.Half) * Scale), 0, Size - 1);
                for (int y = Pixel(box.Centre.y - r); y <= Pixel(box.Centre.y + r); y++)
                for (int x = Pixel(box.Centre.x - r); x <= Pixel(box.Centre.x + r); x++)
                    if (box.Distance(Centre(x, y)) <= 0f) pixels[y * Size + x] = color;
            }
            foreach (PlaceThing thing in place.Grown) Draw(thing.Box(), new Color32(40, 90, 40, 255));
            foreach (PlaceThing thing in place.Standing) Draw(thing.Box(), thing.Asset.IsBuilding ? new Color32(190, 70, 50, 255) : new Color32(240, 210, 90, 255));
            foreach (PlaceThing thing in place.Standing)
                if (thing.Asset.IsBuilding) Draw(thing.DoorBox(), new Color32(250, 250, 250, 255));
            for (int a = 0; a < Size; a += 15 * Scale)
            for (int b = 0; b < Size; b++)
            {
                Darken(pixels, a * Size + b);
                Darken(pixels, b * Size + a);
            }
            return ImageConversion.EncodeArrayToPNG(pixels, GraphicsFormat.R8G8B8A8_SRGB, Size, Size);
        }

        private static void Darken(Color32[] pixels, int i) =>
            pixels[i] = new Color32((byte)(pixels[i].r * 0.7f), (byte)(pixels[i].g * 0.7f), (byte)(pixels[i].b * 0.7f), 255);
    }
}
