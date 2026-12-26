using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Turns the text map of a place into ground: blended squares, then rivers, roads, building sites
    /// and scattered things. Near its border a place becomes the plain land of the area map, so
    /// neighbours always meet, whichever is built first.
    /// </summary>
    public static class PlaceGroundBuilder
    {
        private const int N = PlaceGround.Points;
        private const float BorderFade = 16f;

        private sealed class Curve
        {
            public List<Vector2> Points = new List<Vector2>();
            public float[] Level;
            public float Width;
            public float Depth;
            public bool Crossing;
            public MapLine Line;
        }

        public static PlaceGround Build(WorldAtlas atlas, int placeX, int placeY, GridMap map)
        {
            var ground = new PlaceGround { X = placeX, Y = placeY, Map = map };
            uint seed = TerrainNoise.Hash(placeX, placeY, atlas.Seed);
            float ox = placeX * WorldAtlas.PlaceSize, oz = placeY * WorldAtlas.PlaceSize;
            for (int i = 0; i < ground.Water.Length; i++) ground.Water[i] = PlaceGround.NoWater;

            Land(ground, atlas, ox, oz);

            List<Curve> channels = new List<Curve>(), paths = new List<Curve>();
            foreach (CrossingLine line in atlas.LinesThrough(placeX, placeY))
                (line.Line.IsChannel ? channels : paths).Add(Route(ground, line, seed));
            foreach (MapLine line in map.Lines)
            {
                Curve curve = LocalCurve(ground, line, seed);
                if (curve != null) (line.IsChannel ? channels : paths).Add(curve);
            }
            // Distance to the nearest channel, measured from its bank (negative = inside).
            var bank = new float[N * N];
            for (int i = 0; i < bank.Length; i++) bank[i] = 999f;
            foreach (Curve channel in channels) Carve(ground, channel, bank);
            foreach (Curve path in paths) Pave(ground, path, bank);
            Sites(ground, paths, bank, seed);
            ScatterThings(ground, seed);
            return ground;
        }

        // ---------------- Land ----------------

        private static void Land(PlaceGround ground, WorldAtlas atlas, float ox, float oz)
        {
            GridMap map = ground.Map;
            uint seed = atlas.Seed;
            var basin = new float[N * N];
            var basinLevel = new float[N * N];
            for (int iz = 0; iz < N; iz++)
            for (int ix = 0; ix < N; ix++)
            {
                float x = ix - PlaceGround.Half - 1, z = iz - PlaceGround.Half - 1;
                float wx = ox + x, wz = oz + z;
                float land = atlas.LandHeight(wx, wz);
                // Bent square borders, so nobody sees the grid.
                float bx = x + 7f * TerrainNoise.Fractal(wx / 21f, wz / 21f, seed + 21u, 2);
                float bz = z + 7f * TerrainNoise.Fractal(wx / 21f, wz / 21f, seed + 22u, 2);
                float sx = bx / 15f + 4.5f, sz = bz / 15f + 4.5f;
                int cx = TerrainNoise.Floor(sx), cz = TerrainNoise.Floor(sz);
                float u = TerrainNoise.Step(0.1f, 0.9f, sx - cx), v = TerrainNoise.Step(0.1f, 0.9f, sz - cz);
                float offset = 0f, wet = 0f, level = 0f;
                for (int k = 0; k < 4; k++)
                {
                    int qx = cx + (k & 1), qz = cz + (k >> 1);
                    float w = ((k & 1) == 0 ? 1f - u : u) * ((k >> 1) == 0 ? 1f - v : v);
                    if (w <= 0f) continue;
                    MapLegend legend = map.At(qx, qz);
                    offset += w * (Mathf.Clamp(legend.Height, -12f, 40f) + ShapeNoise(legend, wx, wz, seed));
                    if (legend.Shape == "basin" && legend.Liquid.Length > 0) { wet += w; level += w * legend.Height; }
                }
                float border = PlaceGround.Half - Mathf.Max(Mathf.Abs(x), Mathf.Abs(z));
                float inner = TerrainNoise.Step(0f, BorderFade, border);
                int i = PlaceGround.Index(ix, iz);
                ground.Heights[i] = land + offset * inner;
                if (wet > 0.01f) { basin[i] = wet * inner; basinLevel[i] = level / wet; }
            }
            Basins(ground, basin, basinLevel);
        }

        private static float ShapeNoise(MapLegend legend, float x, float z, uint seed)
        {
            switch (legend.Shape)
            {
                case "flat": return 0.05f * TerrainNoise.Smooth(x / 9f, z / 9f, seed + 31u);
                case "rough": return 2.2f * TerrainNoise.Fractal(x / 13f, z / 13f, seed + 32u, 4);
                case "ridges": return 13f * (TerrainNoise.Ridged(x / 48f, z / 48f, seed + 33u, 4) - 0.35f);
                case "dunes":
                {
                    float bend = 6f * TerrainNoise.Smooth(x / 40f, z / 40f, seed + 34u);
                    float wave = (x * 0.8f + z * 0.45f + bend) / 19f;
                    float t = wave - TerrainNoise.Floor(wave);
                    return 2.6f * (t < 0.7f ? TerrainNoise.Step(0f, 0.7f, t) : 1f - TerrainNoise.Step(0.7f, 1f, t)) - 0.8f;
                }
                case "terraces":
                {
                    float h = 9f * (0.5f + 0.5f * TerrainNoise.Fractal(x / 45f, z / 45f, seed + 35u, 2));
                    float step = h / 2.5f;
                    int whole = TerrainNoise.Floor(step);
                    return 2.5f * (whole + TerrainNoise.Step(0.8f, 1f, step - whole)) - 4f;
                }
                case "basin": return -3f + 0.4f * TerrainNoise.Smooth(x / 8f, z / 8f, seed + 36u);
                default: return 2.4f * TerrainNoise.Fractal(x / 34f, z / 34f, seed + 37u, 3);
            }
        }

        /// <summary>Connected basin squares share one flat liquid surface, and their shore is never lower than it.</summary>
        private static void Basins(PlaceGround ground, float[] wet, float[] legendLevel)
        {
            var seen = new bool[N * N];
            for (int start = 0; start < wet.Length; start++)
            {
                if (seen[start] || wet[start] < 0.5f) continue;
                var pool = new List<int>();
                var open = new Stack<int>();
                open.Push(start);
                seen[start] = true;
                float land = 0f;
                while (open.Count > 0)
                {
                    int i = open.Pop();
                    pool.Add(i);
                    land += ground.Heights[i];
                    int x = i % N, z = i / N;
                    if (x > 0) Visit(i - 1);
                    if (x < N - 1) Visit(i + 1);
                    if (z > 0) Visit(i - N);
                    if (z < N - 1) Visit(i + N);
                }
                void Visit(int j)
                {
                    if (seen[j] || wet[j] < 0.02f) return;
                    seen[j] = true;
                    open.Push(j);
                }
                var core = pool.Where(i => wet[i] > 0.5f).ToList();
                float level = core.Average(i => ground.Heights[i]) + 2.1f;
                byte liquid = LiquidIndex(ground, LiquidOf(ground, start));
                foreach (int i in pool)
                {
                    float shore = TerrainNoise.Step(0.5f, 0.12f, wet[i]);
                    float bed = level - 2.6f * TerrainNoise.Step(0.4f, 0.95f, wet[i]) + 0.4f * shore;
                    ground.Heights[i] = wet[i] > 0.5f ? Mathf.Min(ground.Heights[i], bed)
                        : Mathf.Max(ground.Heights[i], TerrainNoise.Lerp(level - 0.1f, level + 0.5f, shore));
                    if (wet[i] > 0.2f) { ground.Water[i] = level; ground.LiquidAt[i] = liquid; }
                }
            }
        }

        private static string LiquidOf(PlaceGround ground, int index)
        {
            float x = index % N - PlaceGround.Half - 1, z = index / N - PlaceGround.Half - 1;
            int cx = Mathf.RoundToInt(x / 15f + 4.5f), cz = Mathf.RoundToInt(z / 15f + 4.5f);
            for (int r = 0; r < 3; r++)
            for (int dz = -r; dz <= r; dz++)
            for (int dx = -r; dx <= r; dx++)
            {
                MapLegend l = ground.Map.At(cx + dx, cz + dz);
                if (l.Shape == "basin" && l.Liquid.Length > 0) return l.Liquid;
            }
            return "water";
        }

        private static byte LiquidIndex(PlaceGround ground, string liquid)
        {
            int i = ground.Liquids.IndexOf(liquid);
            if (i < 0) { ground.Liquids.Add(liquid); i = ground.Liquids.Count - 1; }
            return (byte)i;
        }

        // ---------------- Lines ----------------

        /// <summary>A line of the area map: from border to border, or to the middle, around steep ground.</summary>
        private static Curve Route(PlaceGround ground, CrossingLine line, uint seed)
        {
            var middle = new Vector2(24f * (TerrainNoise.Random(1, 1, seed) - 0.5f), 24f * (TerrainNoise.Random(2, 1, seed) - 0.5f));
            Vector2 from = line.Entry ?? middle, to = line.Exit ?? middle;
            // Straight across the border: both places see the same line there.
            Vector2 a = line.Entry.HasValue ? from - line.EntryDirection * 18f : from, b = line.Exit.HasValue ? to - line.ExitDirection * 18f : to;
            var raw = new List<Vector2>();
            if (line.Entry.HasValue) { raw.Add(from + line.EntryDirection * 25f); raw.Add(from); }
            raw.AddRange(Search(ground, a, b, line.Line.IsChannel, seed));
            if (line.Exit.HasValue) { raw.Add(to); raw.Add(to + line.ExitDirection * 25f); }
            var curve = new Curve { Points = Rounded(raw), Width = line.Line.Width, Depth = line.Line.Depth, Line = line.Line, Crossing = true };
            float start = line.Entry.HasValue ? line.EntryHeight : ground.HeightAt(from.x, from.y);
            float end = line.Exit.HasValue ? line.ExitHeight : ground.HeightAt(to.x, to.y);
            curve.Level = new float[curve.Points.Count];
            for (int i = 0; i < curve.Level.Length; i++)
                curve.Level[i] = TerrainNoise.Lerp(start, end, TerrainNoise.Step(0.1f, 0.9f, i / (float)(curve.Level.Length - 1)));
            return curve;
        }

        private static Curve LocalCurve(PlaceGround ground, MapLine line, uint seed)
        {
            var raw = new List<Vector2>();
            foreach (string square in line.Squares)
            {
                if (!GridMap.TryParseSquare(square, out int x, out int y)) continue;
                Vector2 p = PlaceGround.SquareCentre(x, y);
                raw.Add(p + new Vector2(8f * (TerrainNoise.Random(x, y, seed + 5u) - 0.5f), 8f * (TerrainNoise.Random(x, y, seed + 6u) - 0.5f)));
            }
            if (raw.Count < 2) return null;
            var curve = new Curve { Points = Rounded(raw), Width = line.Width, Depth = line.Depth, Line = line };
            curve.Level = Smoothed(curve.Points.Select(p => ground.HeightAt(p.x, p.y)).ToArray(), line.IsChannel ? 40 : 8);
            return curve;
        }

        /// <summary>A* on a 5 m grid; climbing is expensive, and rivers also avoid high ground.</summary>
        private static List<Vector2> Search(PlaceGround ground, Vector2 from, Vector2 to, bool low, uint seed)
        {
            const int size = 27; // -65..65 m
            int Cell(float v) => Mathf.Clamp(Mathf.RoundToInt(v / 5f) + 13, 0, size - 1);
            Vector2 Pos(int i) => new Vector2((i % size - 13) * 5f, (i / size - 13) * 5f);
            int start = Cell(from.y) * size + Cell(from.x), goal = Cell(to.y) * size + Cell(to.x);
            var cost = Enumerable.Repeat(float.MaxValue, size * size).ToArray();
            var back = new int[size * size];
            var open = new List<int> { start };
            cost[start] = 0f;
            while (open.Count > 0)
            {
                int best = 0;
                for (int i = 1; i < open.Count; i++)
                    if (cost[open[i]] + (Pos(open[i]) - Pos(goal)).magnitude < cost[open[best]] + (Pos(open[best]) - Pos(goal)).magnitude) best = i;
                int at = open[best];
                open.RemoveAt(best);
                if (at == goal) break;
                Vector2 p = Pos(at);
                float h = ground.HeightAt(p.x, p.y);
                for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = at % size + dx, nz = at / size + dz;
                    if (dx == 0 && dz == 0 || nx < 0 || nz < 0 || nx >= size || nz >= size) continue;
                    int next = nz * size + nx;
                    Vector2 q = Pos(next);
                    float hq = ground.HeightAt(q.x, q.y);
                    float step = (q - p).magnitude * (1f + 0.9f * TerrainNoise.Random(nx, nz, seed + 9u)) + 6f * Mathf.Abs(hq - h) +
                                 (low ? 0.6f * Mathf.Max(0f, hq) : 0f);
                    if (cost[at] + step >= cost[next]) continue;
                    if (cost[next] == float.MaxValue) open.Add(next);
                    cost[next] = cost[at] + step;
                    back[next] = at;
                }
            }
            var path = new List<Vector2> { to };
            for (int at = goal, guard = 0; at != start && guard < 2000; at = back[at], guard++) if (at != goal) path.Add(Pos(at));
            path.Add(from);
            path.Reverse();
            // Every third point is enough; the curve is rounded afterwards.
            return path.Where((p, i) => i == 0 || i == path.Count - 1 || i % 3 == 0).ToList();
        }

        /// <summary>Corner cutting, then a point about every 1.5 m.</summary>
        private static List<Vector2> Rounded(List<Vector2> points)
        {
            for (int pass = 0; pass < 3; pass++)
            {
                var next = new List<Vector2> { points[0] };
                for (int i = 0; i < points.Count - 1; i++)
                {
                    next.Add(Vector2.Lerp(points[i], points[i + 1], 0.25f));
                    next.Add(Vector2.Lerp(points[i], points[i + 1], 0.75f));
                }
                next.Add(points[points.Count - 1]);
                points = next;
            }
            var even = new List<Vector2> { points[0] };
            foreach (Vector2 p in points)
            {
                Vector2 last = even[even.Count - 1];
                int steps = Mathf.FloorToInt((p - last).magnitude / 1.5f);
                for (int i = 1; i <= steps; i++) even.Add(Vector2.Lerp(last, p, i / (float)steps));
            }
            if (even.Count < 2) even.Add(points[points.Count - 1] + Vector2.right * 0.1f);
            return even;
        }

        private static float[] Smoothed(float[] values, int passes)
        {
            for (int pass = 0; pass < passes; pass++)
            {
                var next = (float[])values.Clone();
                for (int i = 1; i < values.Length - 1; i++) next[i] = (values[i - 1] + values[i] * 2f + values[i + 1]) * 0.25f;
                values = next;
            }
            return values;
        }

        /// <summary>Calls back for every ground point within <paramref name="reach"/> of the curve, with its nearest curve point.</summary>
        private static void Along(Curve curve, float reach, Action<int, float, int> visit)
        {
            var distance = new Dictionary<int, (float d, int at)>();
            for (int c = 0; c < curve.Points.Count; c++)
            {
                Vector2 p = curve.Points[c];
                int x0 = Mathf.Max(0, Mathf.CeilToInt(p.x - reach) + PlaceGround.Half + 1), x1 = Mathf.Min(N - 1, Mathf.FloorToInt(p.x + reach) + PlaceGround.Half + 1);
                int z0 = Mathf.Max(0, Mathf.CeilToInt(p.y - reach) + PlaceGround.Half + 1), z1 = Mathf.Min(N - 1, Mathf.FloorToInt(p.y + reach) + PlaceGround.Half + 1);
                Vector2 q = curve.Points[Mathf.Min(c + 1, curve.Points.Count - 1)], dir = q - p;
                float len = Mathf.Max(1e-4f, dir.sqrMagnitude);
                for (int iz = z0; iz <= z1; iz++)
                for (int ix = x0; ix <= x1; ix++)
                {
                    var at = new Vector2(ix - PlaceGround.Half - 1, iz - PlaceGround.Half - 1);
                    float d = (at - p - dir * Mathf.Clamp01(Vector2.Dot(at - p, dir) / len)).magnitude;
                    int i = PlaceGround.Index(ix, iz);
                    if (d < reach && (!distance.TryGetValue(i, out (float d, int at) old) || d < old.d)) distance[i] = (d, c);
                }
            }
            foreach (KeyValuePair<int, (float d, int at)> e in distance) visit(e.Key, e.Value.d, e.Value.at);
        }

        /// <summary>Lines the model drew inside a place must not change its border.</summary>
        private static float Inner(int index, bool crossing)
        {
            if (crossing) return 1f;
            float x = Mathf.Abs(index % N - PlaceGround.Half - 1), z = Mathf.Abs(index / N - PlaceGround.Half - 1);
            return TerrainNoise.Step(1f, 12f, PlaceGround.Half - Mathf.Max(x, z));
        }

        private static void Carve(PlaceGround ground, Curve channel, float[] bank)
        {
            float half = channel.Width * 0.5f, slopeWidth = 7f;
            bool wet = channel.Line.Liquid.Length > 0;
            byte liquid = wet ? LiquidIndex(ground, channel.Line.Liquid) : (byte)0;
            Along(channel, half + slopeWidth + 1f, (i, d, at) =>
            {
                float level = channel.Level[at] - (wet ? 0.7f : 0f), inner = Inner(i, channel.Crossing);
                float target;
                if (d < half) { float t = d / half; target = level - channel.Depth * (1f - t * t * t); }
                else target = TerrainNoise.Lerp(level + (wet ? 0.35f : 0.1f), ground.Heights[i], TerrainNoise.Step(0f, slopeWidth, d - half));
                bool inOther = bank[i] < 0f && target > ground.Heights[i]; // Never fill another channel.
                if (!inOther) ground.Heights[i] = TerrainNoise.Lerp(ground.Heights[i], target, inner);
                bank[i] = Mathf.Min(bank[i], d - half);
                if (wet && d < half + 2f && inner > 0.5f) { ground.Water[i] = level; ground.LiquidAt[i] = liquid; }
            });
        }

        private static void Pave(PlaceGround ground, Curve path, float[] bank)
        {
            float half = path.Width * 0.5f;
            int surface = ground.PathSurfaces.IndexOf(path.Line.Surface);
            if (surface < 0) { ground.PathSurfaces.Add(path.Line.Surface); surface = ground.PathSurfaces.Count - 1; }
            // The road follows the land, only smoother; it is higher where it must cross water.
            var over = new bool[path.Points.Count];
            var level = new float[path.Points.Count];
            for (int c = 0; c < level.Length; c++)
            {
                Vector2 p = path.Points[c];
                level[c] = ground.HeightAt(p.x, p.y);
                over[c] = BankAt(bank, p) < 1.2f;
            }
            for (int c = 0; c < level.Length; c++)
            {
                if (!over[c]) continue;
                int from = c;
                while (c < level.Length - 1 && over[c + 1]) c++;
                int a = Mathf.Max(0, from - 1), b = Mathf.Min(level.Length - 1, c + 1);
                var bridge = new Bridge { Width = path.Width, Surface = path.Line.Surface };
                for (int k = a; k <= b; k++)
                {
                    level[k] = TerrainNoise.Lerp(level[a], level[b], b == a ? 0f : (k - a) / (float)(b - a));
                    Vector2 p = path.Points[k];
                    if (Mathf.Abs(p.x) <= PlaceGround.Half + 0.5f && Mathf.Abs(p.y) <= PlaceGround.Half + 0.5f)
                        bridge.Points.Add(new Vector3(p.x, level[k] + 0.06f, p.y));
                }
                if (bridge.Points.Count > 1) ground.Bridges.Add(bridge);
            }
            level = Smoothed(level, 10);
            Along(path, half + 4f, (i, d, at) =>
            {
                float inner = Inner(i, path.Crossing);
                float x = Mathf.Abs(i % N - PlaceGround.Half - 1), z = Mathf.Abs(i / N - PlaceGround.Half - 1);
                float shape = TerrainNoise.Step(0f, 12f, PlaceGround.Half - Mathf.Max(x, z)); // On the border: exactly the land.
                if (bank[i] > 0.5f)
                {
                    float keep = TerrainNoise.Step(half, half + 4f, d);
                    ground.Heights[i] = TerrainNoise.Lerp(TerrainNoise.Lerp(level[at], ground.Heights[i], keep), ground.Heights[i], 1f - inner * shape);
                }
                float show = (1f - TerrainNoise.Step(half - 0.6f, half + 0.7f, d)) * inner * (bank[i] > -0.5f ? 1f : 0f);
                if (show > ground.Path[i]) { ground.Path[i] = show; ground.PathSurfaceAt[i] = (byte)surface; }
            });
        }

        private static float BankAt(float[] bank, Vector2 p)
        {
            int ix = Mathf.Clamp(Mathf.RoundToInt(p.x) + PlaceGround.Half + 1, 0, N - 1), iz = Mathf.Clamp(Mathf.RoundToInt(p.y) + PlaceGround.Half + 1, 0, N - 1);
            return bank[PlaceGround.Index(ix, iz)];
        }

        // ---------------- Sites and scattered things ----------------

        private static void Sites(PlaceGround ground, List<Curve> paths, float[] bank, uint seed)
        {
            foreach (MapSpot spot in ground.Map.Spots)
            {
                if (!GridMap.TryParseSquare(spot.Square, out int sx, out int sy)) continue;
                spot.Width = Mathf.Clamp(spot.Width, spot.IsBuilding ? 4f : 0.5f, 36f);
                spot.Depth = Mathf.Clamp(spot.Depth, spot.IsBuilding ? 4f : 0.5f, 36f);
                float radius = spot.IsBuilding ? 0.5f * new Vector2(spot.Width, spot.Depth).magnitude : 0.6f * spot.Width;
                var placed = new PlacedSpot { Spot = spot, Radius = radius + 0.5f };
                Vector2 wish = PlaceGround.SquareCentre(sx, sy);
                float limit = PlaceGround.Half - radius - 8f;
                wish = new Vector2(Mathf.Clamp(wish.x, -limit, limit), Mathf.Clamp(wish.y, -limit, limit));
                placed.Position = FreeSite(ground, paths, bank, wish, placed.Radius, limit);
                // The front looks to the nearest path, in quarter turns for buildings.
                Vector2 look = Vector2.down;
                float nearest = 60f;
                foreach (Curve path in paths)
                foreach (Vector2 p in path.Points)
                    if ((p - placed.Position).magnitude < nearest) { nearest = (p - placed.Position).magnitude; look = p - placed.Position; }
                placed.Yaw = Mathf.Atan2(look.x, look.y) * Mathf.Rad2Deg;
                placed.Height = SiteHeight(ground, placed);
                Level(ground, placed, bank);
                ground.Spots.Add(placed);
            }
        }

        private static Vector2 FreeSite(PlaceGround ground, List<Curve> paths, float[] bank, Vector2 wish, float radius, float limit)
        {
            for (int i = 0; i < 300; i++)
            {
                float r = 1.6f * Mathf.Sqrt(i), a = i * 2.39996f;
                Vector2 p = wish + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;
                if (Mathf.Abs(p.x) > limit || Mathf.Abs(p.y) > limit) continue;
                bool free = BankAt(bank, p) > radius + 1f && ground.IsDry(p.x, p.y);
                foreach (PlacedSpot other in ground.Spots) free &= (other.Position - p).magnitude > other.Radius + radius + 1f;
                foreach (Curve path in paths)
                {
                    if (!free) break;
                    foreach (Vector2 q in path.Points)
                        if ((q - p).magnitude < radius + path.Width * 0.5f) { free = false; break; }
                }
                if (free) return p;
            }
            return wish;
        }

        private static float SiteHeight(PlaceGround ground, PlacedSpot spot)
        {
            float sum = 0f, water = PlaceGround.NoWater;
            for (int i = 0; i < 9; i++)
            {
                Vector2 p = spot.Position + new Vector2(i % 3 - 1, i / 3 - 1) * spot.Radius * 0.6f;
                sum += ground.HeightAt(p.x, p.y) / 9f;
                water = Mathf.Max(water, ground.WaterAt(p.x, p.y));
            }
            return Mathf.Max(sum, water + 0.4f);
        }

        private static void Level(PlaceGround ground, PlacedSpot spot, float[] bank)
        {
            float reach = spot.Radius + 6f;
            for (int iz = 0; iz < N; iz++)
            for (int ix = 0; ix < N; ix++)
            {
                float d = (new Vector2(ix - PlaceGround.Half - 1, iz - PlaceGround.Half - 1) - spot.Position).magnitude;
                int i = PlaceGround.Index(ix, iz);
                if (d > reach || bank[i] < 0.5f) continue;
                ground.Heights[i] = TerrainNoise.Lerp(spot.Height, ground.Heights[i], TerrainNoise.Step(spot.Radius, reach, d) );
            }
        }

        private static void ScatterThings(PlaceGround ground, uint seed)
        {
            var kinds = new List<MapScatter>();
            foreach (MapLegend legend in ground.Map.Legend) kinds.AddRange(legend.Scatter);
            uint kindSeed = seed;
            foreach (MapScatter kind in kinds)
            {
                kindSeed += 97u;
                float spacing = 2.4f + kind.Size * 0.8f;
                int steps = Mathf.FloorToInt((PlaceGround.Half - 1) * 2 / spacing);
                for (int gz = 0; gz < steps; gz++)
                for (int gx = 0; gx < steps; gx++)
                {
                    float x = (gx + 0.15f + 0.7f * TerrainNoise.Random(gx, gz, kindSeed)) * spacing - PlaceGround.Half + 1f;
                    float z = (gz + 0.15f + 0.7f * TerrainNoise.Random(gx, gz, kindSeed + 1u)) * spacing - PlaceGround.Half + 1f;
                    MapLegend here = ground.Map.At(Mathf.RoundToInt(x / 15f + 4.5f), Mathf.RoundToInt(z / 15f + 4.5f));
                    if (!here.Scatter.Contains(kind)) continue;
                    // Groups with gaps between them look grown, not planted.
                    float group = 0.5f + 0.5f * TerrainNoise.Smooth(x / 17f, z / 17f, kindSeed + 2u);
                    if (TerrainNoise.Random(gx, gz, kindSeed + 3u) > group * 1.05f * kind.Amount) continue;
                    if (!ground.IsDry(x, z) || ground.Slope(x, z) > (kind.Size > 2f ? 0.7f : 1.2f)) continue;
                    if (ground.Path[PlaceGround.Index(Mathf.RoundToInt(x) + PlaceGround.Half + 1, Mathf.RoundToInt(z) + PlaceGround.Half + 1)] > 0.1f) continue;
                    bool free = true;
                    foreach (PlacedSpot spot in ground.Spots) free &= (spot.Position - new Vector2(x, z)).magnitude > spot.Radius + kind.Size * 0.4f;
                    if (!free) continue;
                    ground.Scatter.Add(new PlacedScatter
                    {
                        Kind = kind, Position = new Vector2(x, z), Yaw = 360f * TerrainNoise.Random(gx, gz, kindSeed + 4u),
                        Scale = 0.65f + 0.7f * TerrainNoise.Random(gx, gz, kindSeed + 5u)
                    });
                }
            }
        }
    }
}
