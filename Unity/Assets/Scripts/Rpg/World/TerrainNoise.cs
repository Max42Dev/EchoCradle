using System;

namespace EchoCradle.Rpg
{
    /// <summary>Repeatable noise: the same position and seed always give the same value, on any thread.</summary>
    public static class TerrainNoise
    {
        public static uint Hash(int x, int y, uint seed)
        {
            unchecked
            {
                uint h = seed ^ 0x9E3779B9u;
                h = (h ^ (uint)x) * 0x85EBCA6Bu; h ^= h >> 13;
                h = (h ^ (uint)y) * 0xC2B2AE35u; h ^= h >> 16;
                h *= 0x27D4EB2Fu; h ^= h >> 15;
                return h;
            }
        }

        public static uint HashText(string text)
        {
            uint h = 2166136261u;
            foreach (char c in (text ?? "").ToLowerInvariant()) h = unchecked((h ^ c) * 16777619u);
            return h;
        }

        /// <summary>0..1</summary>
        public static float Random(int x, int y, uint seed) => (Hash(x, y, seed) & 0xFFFFFF) / 16777216f;

        /// <summary>Smooth noise, about -1..1, one bump per unit. <paramref name="period"/> > 0 repeats (seamless textures).</summary>
        public static float Smooth(float x, float y, uint seed, int periodX = 0, int periodY = 0)
        {
            int ix = Floor(x), iy = Floor(y);
            float fx = x - ix, fy = y - iy;
            float u = fx * fx * fx * (fx * (fx * 6f - 15f) + 10f), v = fy * fy * fy * (fy * (fy * 6f - 15f) + 10f);
            float a = Corner(ix, iy, fx, fy, seed, periodX, periodY), b = Corner(ix + 1, iy, fx - 1f, fy, seed, periodX, periodY);
            float c = Corner(ix, iy + 1, fx, fy - 1f, seed, periodX, periodY), d = Corner(ix + 1, iy + 1, fx - 1f, fy - 1f, seed, periodX, periodY);
            return 1.5f * Lerp(Lerp(a, b, u), Lerp(c, d, u), v);
        }

        private static float Corner(int ix, int iy, float dx, float dy, uint seed, int px, int py)
        {
            if (px > 0) ix = Mod(ix, px);
            if (py > 0) iy = Mod(iy, py);
            double angle = Random(ix, iy, seed) * Math.PI * 2d;
            return (float)(Math.Cos(angle) * dx + Math.Sin(angle) * dy);
        }

        public static float Fractal(float x, float y, uint seed, int octaves, int period = 0)
        {
            float sum = 0f, amp = 1f, norm = 0f;
            for (int i = 0; i < octaves; i++)
            {
                sum += amp * Smooth(x, y, seed + (uint)i * 101u, period, period);
                norm += amp;
                amp *= 0.5f; x *= 2f; y *= 2f; period *= 2;
            }
            return sum / norm;
        }

        /// <summary>0..1 with sharp crests (mountains).</summary>
        public static float Ridged(float x, float y, uint seed, int octaves)
        {
            float sum = 0f, amp = 1f, norm = 0f;
            for (int i = 0; i < octaves; i++)
            {
                float n = 1f - Math.Abs(Smooth(x, y, seed + (uint)i * 57u));
                sum += amp * n * n;
                norm += amp;
                amp *= 0.45f; x *= 2.1f; y *= 2.1f;
            }
            return sum / norm;
        }

        /// <summary>Distance to the nearest and second nearest random point, and a random 0..1 of the nearest.</summary>
        public static void Cells(float x, float y, uint seed, int period, out float first, out float second, out float id)
        {
            int ix = Floor(x), iy = Floor(y);
            first = second = 9f;
            id = 0f;
            for (int oy = -1; oy <= 1; oy++)
            for (int ox = -1; ox <= 1; ox++)
            {
                int cx = ix + ox, cy = iy + oy;
                int hx = period > 0 ? Mod(cx, period) : cx, hy = period > 0 ? Mod(cy, period) : cy;
                float dx = cx + 0.1f + 0.8f * Random(hx, hy, seed) - x, dy = cy + 0.1f + 0.8f * Random(hx, hy, seed + 7u) - y;
                float d = (float)Math.Sqrt(dx * dx + dy * dy);
                if (d < first) { second = first; first = d; id = Random(hx, hy, seed + 13u); }
                else if (d < second) second = d;
            }
        }

        public static int Floor(float v) { int i = (int)v; return v < i ? i - 1 : i; }
        public static int Mod(int a, int m) { int r = a % m; return r < 0 ? r + m : r; }
        public static float Lerp(float a, float b, float t) => a + (b - a) * t;
        public static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
        public static float Step(float from, float to, float v)
        {
            float t = Clamp01((v - from) / (to - from));
            return t * t * (3f - 2f * t);
        }
    }
}
