using System;
using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A structure with its final position on the ground.</summary>
    public sealed class PlacedSpot
    {
        public MapSpot Spot;
        public Vector2 Position;
        /// <summary>Degrees around Y; the front (door) looks to the nearest path.</summary>
        public float Yaw;
        public float Height;
        public float Radius;
    }

    public struct PlacedScatter
    {
        public MapScatter Kind;
        public Vector2 Position;
        public float Yaw, Scale;
    }

    public sealed class Bridge
    {
        public readonly List<Vector3> Points = new List<Vector3>();
        public float Width;
        public string Surface = "";
    }

    /// <summary>
    /// The computed ground of one place: a height every metre, water, bridges, building sites and
    /// scattered things. Local metres, centre = (0, 0). Computed from the saved maps and the seed
    /// only, so it is always the same; safe on any thread.
    /// </summary>
    public sealed class PlaceGround
    {
        public const int Half = 75;
        /// <summary>One point beyond every border, for smooth light across it.</summary>
        public const int Points = Half * 2 + 3;
        public const float NoWater = float.NegativeInfinity;

        public int X, Y;
        public GridMap Map;
        public readonly float[] Heights = new float[Points * Points];
        public readonly float[] Water = new float[Points * Points];
        public readonly byte[] LiquidAt = new byte[Points * Points];
        public readonly List<string> Liquids = new List<string>();
        /// <summary>0..1: how much of the path surface shows; <see cref="PathSurfaceAt"/> says which.</summary>
        public readonly float[] Path = new float[Points * Points];
        public readonly byte[] PathSurfaceAt = new byte[Points * Points];
        public readonly List<string> PathSurfaces = new List<string>();
        public readonly List<Bridge> Bridges = new List<Bridge>();
        public readonly List<PlacedSpot> Spots = new List<PlacedSpot>();
        public readonly List<PlacedScatter> Scatter = new List<PlacedScatter>();

        /// <summary>Level, dry and empty.</summary>
        public static readonly PlaceGround Flat = NewFlat();

        private static PlaceGround NewFlat()
        {
            var ground = new PlaceGround();
            for (int i = 0; i < ground.Water.Length; i++) ground.Water[i] = NoWater;
            return ground;
        }

        /// <summary>Where life happens: the middle of the buildings, else the middle of the place.</summary>
        public Vector2 Heart
        {
            get
            {
                Vector2 sum = Vector2.zero;
                int count = 0;
                foreach (PlacedSpot spot in Spots)
                    if (spot.Spot.IsBuilding) { sum += spot.Position; count++; }
                return count == 0 ? Vector2.zero : sum / count;
            }
        }

        public static int Index(int ix, int iz) => iz * Points + ix;

        public float HeightAt(float x, float z)
        {
            float gx = Mathf.Clamp(x + Half + 1, 0f, Points - 1.001f), gz = Mathf.Clamp(z + Half + 1, 0f, Points - 1.001f);
            int ix = (int)gx, iz = (int)gz;
            float u = gx - ix, v = gz - iz;
            return TerrainNoise.Lerp(
                TerrainNoise.Lerp(Heights[Index(ix, iz)], Heights[Index(ix + 1, iz)], u),
                TerrainNoise.Lerp(Heights[Index(ix, iz + 1)], Heights[Index(ix + 1, iz + 1)], u), v);
        }

        public float WaterAt(float x, float z)
        {
            int ix = Mathf.Clamp(Mathf.RoundToInt(x) + Half + 1, 0, Points - 1), iz = Mathf.Clamp(Mathf.RoundToInt(z) + Half + 1, 0, Points - 1);
            return Water[Index(ix, iz)];
        }

        public bool IsDry(float x, float z) => HeightAt(x, z) > WaterAt(x, z) + 0.1f;

        /// <summary>The free, dry, fairly level point closest to the wish; marks nothing.</summary>
        public Vector2 FreePoint(Vector2 wish, float radius, IReadOnlyList<Vector3> taken)
        {
            float limit = Half - 4f;
            wish = new Vector2(Mathf.Clamp(wish.x, -limit, limit), Mathf.Clamp(wish.y, -limit, limit));
            for (int pass = 0; pass < 2; pass++)
            for (int i = 0; i < 400; i++)
            {
                // A sunflower spiral around the wish.
                float r = 1.7f * Mathf.Sqrt(i), a = i * 2.39996f;
                var p = wish + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;
                if (Mathf.Abs(p.x) > limit || Mathf.Abs(p.y) > limit || !IsDry(p.x, p.y)) continue;
                if (pass == 0 && Slope(p.x, p.y) > 0.45f) continue;
                bool free = true;
                foreach (PlacedSpot spot in Spots)
                    if ((spot.Position - p).magnitude < spot.Radius + radius) { free = false; break; }
                if (free)
                    foreach (PlacedScatter thing in Scatter)
                        if (thing.Kind.Size > 1.2f && (thing.Position - p).sqrMagnitude < Square(radius + Mathf.Min(1.5f, thing.Kind.Size * 0.3f))) { free = false; break; }
                if (free && taken != null)
                    foreach (Vector3 t in taken) // x, y = position, z = radius
                        if ((new Vector2(t.x, t.y) - p).magnitude < t.z + radius) { free = false; break; }
                if (free) return p;
            }
            return wish;
        }

        private static float Square(float v) => v * v;

        /// <summary>Metres up per metre.</summary>
        public float Slope(float x, float z)
        {
            float dx = HeightAt(x + 1f, z) - HeightAt(x - 1f, z), dz = HeightAt(x, z + 1f) - HeightAt(x, z - 1f);
            return Mathf.Sqrt(dx * dx + dz * dz) * 0.5f;
        }

        public static Vector2 SquareCentre(int x, int y) => new Vector2((x - 4.5f) * 15f, (y - 4.5f) * 15f);
    }
}
