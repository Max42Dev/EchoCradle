using System;
using System.Globalization;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>The computed pictures of one surface; seamless, <see cref="SurfaceBaker.TileMetres"/> wide.</summary>
    public sealed class BakedSurface
    {
        /// <summary>RGB = colour, A = height.</summary>
        public Color32[] Color;
        /// <summary>RG = bump direction, B = shine, A = metal.</summary>
        public Color32[] Detail;
        public float Glow;
        /// <summary>May be cut into random pieces against repetition (not plates or bricks).</summary>
        public bool Natural = true;
    }

    /// <summary>Computes the textures of a <see cref="SurfaceRecipe"/>: colour, bumps and shine from the same patterns.</summary>
    public static class SurfaceBaker
    {
        public const int Size = 512;
        /// <summary>150 m is a whole number of tiles, so neighbouring places continue the picture.</summary>
        public const float TileMetres = 5f;

        public static BakedSurface Bake(SurfaceRecipe recipe)
        {
            uint seed = TerrainNoise.HashText(recipe.Name);
            var color = new Vector3[Size * Size];
            var height = new float[Size * Size];
            var shine = new float[Size * Size];
            Vector3 ground = Rgb(recipe.Base);
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                float u = x / (float)Size, v = y / (float)Size;
                float n = TerrainNoise.Fractal(u * 6f, v * 6f, seed, 5, 6);
                int i = y * Size + x;
                color[i] = ground * (1f + 0.16f * n);
                height[i] = 0.012f * n;
                shine[i] = recipe.Shine;
            }
            var baked = new BakedSurface { Glow = recipe.Glow };
            uint layerSeed = seed;
            foreach (SurfaceLayer layer in recipe.Layers)
            {
                layerSeed += 977u;
                Apply(layer, layerSeed, color, height, shine);
                if (layer.Pattern == "plates" || layer.Pattern == "bricks" || layer.Pattern == "ripples") baked.Natural = false;
            }
            Pack(baked, color, height, shine, recipe.Metal);
            return baked;
        }

        private static void Apply(SurfaceLayer layer, uint seed, Vector3[] color, float[] height, float[] shine)
        {
            Vector3 tint = Rgb(layer.Color);
            // Whole repeats per tile keep it seamless.
            int count = Mathf.Clamp(Mathf.RoundToInt(TileMetres / Mathf.Max(0.02f, layer.Size)), 1, 128);
            float size = TileMetres / count;
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                float u = x / (float)Size * count, v = y / (float)Size * count;
                int i = y * Size + x;
                float amount = 0f, bump = 0f, gloss = 0f, shade = 1f;
                switch (layer.Pattern)
                {
                    case "grains":
                        amount = TerrainNoise.Step(0.05f, 0.5f, TerrainNoise.Fractal(u, v, seed, 2, count));
                        bump = amount * Mathf.Min(0.02f, size * 0.25f);
                        break;
                    case "pebbles":
                    {
                        TerrainNoise.Cells(u, v, seed, count, out float d, out float _, out float id);
                        float r = 0.28f + 0.22f * id;
                        amount = TerrainNoise.Step(r, r - 0.08f, d);
                        bump = Mathf.Sqrt(Mathf.Max(0f, 1f - d * d / (r * r))) * size * 0.3f;
                        shade = 0.7f + 0.6f * id;
                        break;
                    }
                    case "cracks":
                    {
                        float bend = 0.25f * TerrainNoise.Smooth(u * 2f, v * 2f, seed + 3u, count * 2, count * 2);
                        TerrainNoise.Cells(u + bend, v + bend, seed, count, out float d, out float e, out float _);
                        float width = Mathf.Clamp(0.035f / size, 0.015f, 0.09f); // A crack is about 2 cm wide at any pattern size.
                        amount = 1f - TerrainNoise.Step(width * 0.3f, width, e - d);
                        bump = -amount * Mathf.Min(0.05f, size * 0.12f);
                        break;
                    }
                    case "cells":
                    {
                        TerrainNoise.Cells(u, v, seed, count, out float d, out float e, out float id);
                        float edge = TerrainNoise.Step(0f, 0.18f, e - d);
                        amount = 0.25f + 0.75f * id;
                        bump = edge * size * 0.1f;
                        shade = 0.75f + 0.25f * edge;
                        break;
                    }
                    case "plates":
                    case "bricks":
                    {
                        float pu = u, pv = layer.Pattern == "bricks" ? v * 2f : v;
                        int rows = layer.Pattern == "bricks" ? count * 2 : count;
                        int row = TerrainNoise.Floor(pv);
                        if (layer.Pattern == "bricks" && (row & 1) == 1) pu += 0.5f;
                        int column = TerrainNoise.Floor(pu);
                        float eu = Mathf.Min(pu - column, 1f - pu + column) * size;
                        float ev = Mathf.Min(pv - row, 1f - pv + row) * size * (layer.Pattern == "bricks" ? 0.5f : 1f);
                        float gap = Mathf.Clamp(size * 0.03f, 0.012f, 0.03f);
                        amount = 1f - TerrainNoise.Step(gap * 0.5f, gap, Mathf.Min(eu, ev)); // The colour is the joint.
                        bump = -amount * 0.02f;
                        float id = TerrainNoise.Random(TerrainNoise.Mod(column, count), TerrainNoise.Mod(row, rows), seed);
                        color[i] *= 0.84f + 0.32f * id;
                        gloss = -0.3f * amount;
                        break;
                    }
                    case "strands":
                    {
                        // Thin blades lying in slowly changing directions.
                        float turn = TerrainNoise.Smooth(u * 0.5f, v * 0.5f, seed + 5u, Mathf.Max(1, count / 2), Mathf.Max(1, count / 2));
                        float a = TerrainNoise.Smooth(u * 13f + 5f * turn, v + 2f * turn, seed, count * 13, count);
                        float b = TerrainNoise.Smooth(u, v * 13f + 5f * turn, seed + 1u, count, count * 13);
                        float blade = Mathf.Max(a, b);
                        amount = TerrainNoise.Step(0f, 0.55f, blade);
                        bump = blade * Mathf.Min(0.012f, size * 0.05f);
                        amount *= 0.8f;
                        shade = 0.8f + 0.35f * amount;
                        break;
                    }
                    case "ripples":
                    {
                        float wave = Mathf.Sin(2f * Mathf.PI * (v + 0.35f * TerrainNoise.Fractal(u, v, seed, 2, count)));
                        amount = 0.5f + 0.5f * wave;
                        bump = wave * size * 0.06f;
                        break;
                    }
                    case "stains":
                        amount = 0.85f * TerrainNoise.Step(0.02f, 0.32f, TerrainNoise.Fractal(u, v, seed, 5, count));
                        gloss = -0.1f * amount;
                        break;
                    case "scratches":
                    {
                        float s = TerrainNoise.Smooth(u * 14f, v, seed, count * 14, count);
                        float t = TerrainNoise.Smooth(u, v * 14f, seed + 1u, count, count * 14);
                        amount = TerrainNoise.Step(0.55f, 0.8f, Mathf.Max(s, t));
                        bump = -amount * 0.003f;
                        gloss = 0.2f * amount;
                        break;
                    }
                    case "veins":
                    {
                        float n = Mathf.Abs(TerrainNoise.Fractal(u, v, seed, 3, count));
                        amount = 1f - TerrainNoise.Step(0.015f, 0.09f, n);
                        bump = amount * Mathf.Min(0.02f, size * 0.05f);
                        gloss = 0.2f * amount;
                        break;
                    }
                }
                color[i] = Vector3.Lerp(color[i], tint * shade, amount);
                height[i] += bump;
                shine[i] += gloss;
            }
        }

        private static void Pack(BakedSurface baked, Vector3[] color, float[] height, float[] shine, float metal)
        {
            float low = float.MaxValue, high = float.MinValue;
            foreach (float h in height) { low = Mathf.Min(low, h); high = Mathf.Max(high, h); }
            float range = Mathf.Max(1e-4f, high - low), pixel = TileMetres / Size;
            baked.Color = new Color32[Size * Size];
            baked.Detail = new Color32[Size * Size];
            for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int i = y * Size + x;
                float dx = height[y * Size + (x + 1) % Size] - height[y * Size + (x + Size - 1) % Size];
                float dy = height[(y + 1) % Size * Size + x] - height[(y + Size - 1) % Size * Size + x];
                Vector3 n = new Vector3(-dx / (2f * pixel), -dy / (2f * pixel), 1f).normalized;
                Vector3 c = color[i];
                float h = (height[i] - low) / range;
                c *= 0.82f + 0.25f * h; // Hollows are a little darker.
                baked.Color[i] = new Color32(Byte(c.x), Byte(c.y), Byte(c.z), Byte(h));
                baked.Detail[i] = new Color32(Byte(n.x * 0.5f + 0.5f), Byte(n.y * 0.5f + 0.5f), Byte(shine[i]), Byte(metal));
            }
        }

        private static byte Byte(float v) => (byte)(Mathf.Clamp01(v) * 255f + 0.5f);

        public static Vector3 Rgb(string hex)
        {
            int v = hex != null && hex.Length == 7 && int.TryParse(hex.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int p) ? p : 0x777777;
            return new Vector3((v >> 16 & 255) / 255f, (v >> 8 & 255) / 255f, (v & 255) / 255f);
        }

        public static Color ToColor(string hex) { Vector3 c = Rgb(hex); return new Color(c.x, c.y, c.z, 1f); }
    }
}
