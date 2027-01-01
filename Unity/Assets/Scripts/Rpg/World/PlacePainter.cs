using System;
using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Which surface shows where on a place: up to <see cref="Slots"/> surfaces with weights.</summary>
    public sealed class PlacePaint
    {
        public const int Slots = 12;
        public const int Size = PlaceGround.Half * 2 + 1;
        public readonly List<string> Surfaces = new List<string>();
        /// <summary>Three pictures with four weights each.</summary>
        public readonly Color32[][] Weights = { new Color32[Size * Size], new Color32[Size * Size], new Color32[Size * Size] };
    }

    public static class PlacePainter
    {
        /// <param name="neighbour">The map of a finished place by its position; null = not there (yet).</param>
        public static PlacePaint Paint(PlaceGround ground, uint worldSeed, Func<int, int, GridMap> neighbour)
        {
            var paint = new PlacePaint();
            var weights = new float[PlacePaint.Slots];
            const int size = PlacePaint.Size;
            // Own surfaces first: they always get a slot.
            foreach (MapLegend legend in ground.Map.Legend) Slot(paint, legend.Surface);
            Slot(paint, ground.Map.SteepSurface);
            foreach (string surface in ground.PathSurfaces) Slot(paint, surface);
            for (int iz = 0; iz < size; iz++)
            for (int ix = 0; ix < size; ix++)
            {
                Array.Clear(weights, 0, weights.Length);
                float x = ix - PlaceGround.Half, z = iz - PlaceGround.Half;
                int i = PlaceGround.Index(ix + 1, iz + 1);
                int slot = Slot(paint, SurfaceAt(ground, x, z, worldSeed, neighbour));
                weights[slot < 0 ? 0 : slot] = 1f;
                float steep = TerrainNoise.Step(0.75f, 1.15f, ground.Slope(x, z));
                Blend(weights, Slot(paint, ground.Map.SteepSurface), steep);
                if (ground.Path[i] > 0f) Blend(weights, Slot(paint, ground.PathSurfaces[ground.PathSurfaceAt[i]]), ground.Path[i]);
                for (int k = 0; k < 3; k++)
                    paint.Weights[k][iz * size + ix] = new Color32(B(weights[k * 4]), B(weights[k * 4 + 1]), B(weights[k * 4 + 2]), B(weights[k * 4 + 3]));
            }
            return paint;
        }

        private static byte B(float v) => (byte)(Mathf.Clamp01(v) * 255f + 0.5f);

        private static void Blend(float[] weights, int slot, float amount)
        {
            if (slot < 0 || amount <= 0f) return;
            for (int k = 0; k < weights.Length; k++) weights[k] *= 1f - amount;
            weights[slot] += amount;
        }

        /// <summary>
        /// The bent and frayed square borders run on across the place border (both places compute the
        /// same), so two surfaces mix there in an irregular strip once both places exist.
        /// </summary>
        private static string SurfaceAt(PlaceGround ground, float x, float z, uint seed, Func<int, int, GridMap> neighbour)
        {
            (int sx, int sz) = SquareAt(ground, x, z, seed);
            int dx = sx < 0 ? -1 : sx > 9 ? 1 : 0, dz = sz < 0 ? -1 : sz > 9 ? 1 : 0;
            if (dx != 0 || dz != 0)
            {
                GridMap other = neighbour?.Invoke(ground.X + dx, ground.Y + dz);
                if (other != null) return other.At(sx - dx * 10, sz - dz * 10).Surface;
            }
            return ground.Map.At(sx, sz).Surface;
        }

        /// <summary>The square a point belongs to; outside of 0-9 it is one of the neighbour. Borders are bent.</summary>
        public static (int x, int y) SquareAt(PlaceGround ground, float x, float z, uint seed)
        {
            float wx = ground.X * WorldAtlas.PlaceSize + x, wz = ground.Y * WorldAtlas.PlaceSize + z;
            float px = x + 7f * TerrainNoise.Fractal(wx / 21f, wz / 21f, seed + 21u, 2) + 4f * TerrainNoise.Fractal(wx / 4f, wz / 4f, seed + 41u, 2);
            float pz = z + 7f * TerrainNoise.Fractal(wx / 21f, wz / 21f, seed + 22u, 2) + 4f * TerrainNoise.Fractal(wx / 4f, wz / 4f, seed + 42u, 2);
            return (Mathf.RoundToInt(px / 15f + 4.5f), Mathf.RoundToInt(pz / 15f + 4.5f));
        }

        /// <summary>What the ground is at a point, with the same bent borders as in the picture.</summary>
        public static MapLegend LegendAt(PlaceGround ground, float x, float z)
        {
            (int sx, int sz) = SquareAt(ground, x, z, ground.Seed);
            return ground.Map.At(sx, sz);
        }

        /// <summary>-1 when all slots are taken: the place's own first surface shows instead.</summary>
        private static int Slot(PlacePaint paint, string surface)
        {
            int i = paint.Surfaces.IndexOf(surface);
            if (i >= 0 || paint.Surfaces.Count >= PlacePaint.Slots) return i;
            paint.Surfaces.Add(surface);
            return paint.Surfaces.Count - 1;
        }
    }
}
