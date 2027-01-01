using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Turns the text map of a place into ground: blended squares, then rivers and roads, then whatever was
    /// built (<see cref="PlaceBuilder"/>). Near its border a place becomes the plain land of the area map, so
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

        /// <summary>The finished place: its land and everything that was built on it.</summary>
        public static PlaceGround Build(WorldAtlas atlas, int placeX, int placeY, GridMap map) =>
            PlaceBuilder.Replay(Land(atlas, placeX, placeY, map));

        /// <summary>The land with its liquids and the lines of the maps, before anything is built.</summary>
        public static PlaceGround Land(WorldAtlas atlas, int placeX, int placeY, GridMap map)
        {
            var ground = new PlaceGround { X = placeX, Y = placeY, Seed = atlas.Seed, Map = map };
            uint seed = TerrainNoise.Hash(placeX, placeY, atlas.Seed);
            float ox = placeX * WorldAtlas.PlaceSize, oz = placeY * WorldAtlas.PlaceSize;
            for (int i = 0; i < ground.Water.Length; i++) ground.Water[i] = PlaceGround.NoWater;

            Squares(ground, atlas, ox, oz);

            List<Curve> channels = new List<Curve>(), paths = new List<Curve>();
            foreach (CrossingLine line in atlas.LinesThrough(placeX, placeY))
                (line.Line.IsChannel ? channels : paths).Add(Route(ground, line, seed));
            foreach (MapLine line in map.Lines)
            {
                Curve curve = LocalCurve(ground, line, seed);
                if (curve != null) (line.IsChannel ? channels : paths).Add(curve);
            }
            float[] bank = ground.Bank;
            for (int i = 0; i < bank.Length; i++) bank[i] = 999f;
            foreach (Curve channel in channels) Carve(ground, channel, bank);
            foreach (Curve path in paths) Pave(ground, path, bank);
            foreach (Curve path in paths)
                ground.Ways.Add(new PlaceWay { Name = path.Line.Name, Surface = path.Line.Surface, Width = path.Width, Points = path.Points.Where(Inside).ToList() });
            ground.Ways.RemoveAll(w => w.Points.Count == 0);
            return ground;
        }

        private static bool Inside(Vector2 p) => Mathf.Abs(p.x) <= PlaceGround.Half && Mathf.Abs(p.y) <= PlaceGround.Half;

        /// <summary>Changes the land for what is built on it: areas, ways and level ground under big things.</summary>
        public static void Shape(PlaceGround ground, List<PlaceArea> areas, List<PlaceWay> ways, List<PlaceBox> sites)
        {
            foreach (PlaceArea area in areas) Cover(ground, area);
            foreach (PlaceWay way in ways)
                Pave(ground, new Curve { Points = way.Points, Width = way.Width, Line = new MapLine { Name = way.Name, Surface = way.Surface } }, ground.Bank);
            Level(ground, sites);
            SinkUnderBridges(ground);
        }

        /// <summary>The ground stays below a bridge where it begins and ends on land.</summary>
        private static void SinkUnderBridges(PlaceGround ground)
        {
            foreach (Bridge bridge in ground.Bridges)
            foreach (Vector3 p in bridge.Points)
                Sink(ground, new PlaceBox(new Vector2(p.x, p.z), bridge.Width, bridge.Width, 0f), p.y - Bridge.Above);
        }

        /// <summary>No ground under the box, nor in the squares its sides cut, lies higher. The border never changes.</summary>
        public static void Sink(PlaceGround ground, PlaceBox box, float most)
        {
            const float reach = 1.42f; // The diagonal of a square of the ground.
            (Vector2 low, Vector2 high) = box.Cover();
            for (int iz = Mathf.Max(2, PointAt(low.y - reach)); iz <= Mathf.Min(N - 3, PointAt(high.y + reach) + 1); iz++)
            for (int ix = Mathf.Max(2, PointAt(low.x - reach)); ix <= Mathf.Min(N - 3, PointAt(high.x + reach) + 1); ix++)
            {
                int i = PlaceGround.Index(ix, iz);
                if (ground.Heights[i] > most && box.Distance(new Vector2(ix - PlaceGround.Half - 1, iz - PlaceGround.Half - 1)) < reach) ground.Heights[i] = most;
            }
        }

        /// <summary>Paints an area with its surface; later areas and all ways lie on top.</summary>
        private static void Cover(PlaceGround ground, PlaceArea area)
        {
            int surface = PathSurface(ground, area.Surface);
            (Vector2 low, Vector2 high) = area.Cover();
            for (int iz = Mathf.Max(0, PointAt(low.y)); iz <= Mathf.Min(N - 1, PointAt(high.y) + 1); iz++)
            for (int ix = Mathf.Max(0, PointAt(low.x)); ix <= Mathf.Min(N - 1, PointAt(high.x) + 1); ix++)
            {
                int i = PlaceGround.Index(ix, iz);
                if (ground.Water[i] > ground.Heights[i]) continue;
                float show = 1f - TerrainNoise.Step(-0.5f, 0.6f, area.Distance(new Vector2(ix - PlaceGround.Half - 1, iz - PlaceGround.Half - 1)));
                Paint(ground, i, show * Inner(i, false), surface);
            }
        }

        private static int PointAt(float metres) => Mathf.FloorToInt(metres) + PlaceGround.Half + 1;

        private static int PathSurface(PlaceGround ground, string name)
        {
            int surface = ground.PathSurfaces.IndexOf(name);
            if (surface < 0) { ground.PathSurfaces.Add(name); surface = ground.PathSurfaces.Count - 1; }
            return surface;
        }

        private static void Paint(PlaceGround ground, int i, float show, int surface)
        {
            if (show < 0.5f && show <= ground.Path[i]) return;
            ground.Path[i] = show;
            ground.PathSurfaceAt[i] = (byte)surface;
        }

        /// <summary>Level ground under every site; between close sites the heights blend.</summary>
        private static void Level(PlaceGround ground, List<PlaceBox> sites)
        {
            const float flat = 1f, reach = 5f;
            float[] sum = new float[N * N], weight = new float[N * N], most = new float[N * N];
            foreach (PlaceBox site in sites)
            {
                float height = site.Samples().Average(p => ground.HeightAt(p.x, p.y));
                float r = site.Reach + reach;
                for (int iz = Mathf.Max(0, PointAt(site.Centre.y - r)); iz <= Mathf.Min(N - 1, PointAt(site.Centre.y + r)); iz++)
                for (int ix = Mathf.Max(0, PointAt(site.Centre.x - r)); ix <= Mathf.Min(N - 1, PointAt(site.Centre.x + r)); ix++)
                {
                    int i = PlaceGround.Index(ix, iz);
                    float w = 1f - TerrainNoise.Step(flat, reach, site.Distance(new Vector2(ix - PlaceGround.Half - 1, iz - PlaceGround.Half - 1)));
                    if (w <= 0f || ground.Bank[i] < 0.5f || ground.Water[i] > ground.Heights[i]) continue;
                    // The nearest site counts by far the most, so its ground is really level.
                    float strong = w * w * w * w;
                    strong *= strong;
                    sum[i] += strong * height;
                    weight[i] += strong;
                    most[i] = Mathf.Max(most[i], w);
                }
            }
            for (int i = 0; i < sum.Length; i++)
                if (weight[i] > 0f) ground.Heights[i] = TerrainNoise.Lerp(ground.Heights[i], sum[i] / weight[i], most[i] * Inner(i, false));
        }

        // ---------------- Land ----------------

        private static void Squares(PlaceGround ground, WorldAtlas atlas, float ox, float oz)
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

        /// <summary>
        /// Connected basin squares share one flat liquid surface, and their shore is never lower than it.
        /// The height in the map is the depth (-0.4 to wade, -2 to swim): the surface itself lies just below the banks.
        /// </summary>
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
                // The land without the hollow (its noise is 3 m deep); above 0 the whole lake lies higher.
                float level = core.Average(i => ground.Heights[i] + 3f - Mathf.Min(0f, legendLevel[i])) - 0.35f;
                byte liquid = LiquidIndex(ground, LiquidOf(ground, start));
                foreach (int i in pool)
                {
                    float shore = TerrainNoise.Step(0.5f, 0.12f, wet[i]);
                    float depth = Mathf.Clamp(0.3f - legendLevel[i], 0.4f, 4f) + 0.15f * TerrainNoise.Smooth(i % N * 0.13f, i / N * 0.13f, 77u);
                    float bed = level - depth * TerrainNoise.Step(0.4f, 0.95f, wet[i]) + 0.4f * shore;
                    ground.Heights[i] = wet[i] > 0.5f ? bed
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
            int surface = PathSurface(ground, path.Line.Surface);
            // The road follows the land, only smoother; it is higher where it must cross water.
            var over = new bool[path.Points.Count];
            var level = new float[path.Points.Count];
            for (int c = 0; c < level.Length; c++)
            {
                Vector2 p = path.Points[c];
                level[c] = ground.HeightAt(p.x, p.y);
                over[c] = BankAt(bank, p) < 1.2f || !ground.IsDry(p.x, p.y);
            }
            for (int c = 0; c < level.Length; c++)
            {
                if (!over[c]) continue;
                int from = c;
                while (c < level.Length - 1 && over[c + 1]) c++;
                int a = Mathf.Max(0, from - 1), b = Mathf.Min(level.Length - 1, c + 1);
                foreach (int end in new[] { a, b }) // A way that ends in the liquid becomes a pier.
                    level[end] = Mathf.Max(level[end], ground.WaterAt(path.Points[end].x, path.Points[end].y) + 0.5f);
                var bridge = new Bridge { Width = path.Width, Surface = path.Line.Surface };
                for (int k = a; k <= b; k++)
                {
                    level[k] = TerrainNoise.Lerp(level[a], level[b], b == a ? 0f : (k - a) / (float)(b - a));
                    Vector2 p = path.Points[k];
                    if (!Inside(p)) // Exactly to the border: the neighbour builds the other half.
                    {
                        Vector2 q = k > a && Inside(path.Points[k - 1]) ? path.Points[k - 1] : k < b && Inside(path.Points[k + 1]) ? path.Points[k + 1] : p;
                        if (q == p) continue;
                        float Share(float from, float to) => Mathf.Abs(to) <= PlaceGround.Half ? 1f : (PlaceGround.Half - Mathf.Abs(from)) / (Mathf.Abs(to) - Mathf.Abs(from));
                        p = Vector2.Lerp(q, p, Mathf.Min(Share(q.x, p.x), Share(q.y, p.y)));
                    }
                    bridge.Points.Add(new Vector3(p.x, level[k] + Bridge.Above, p.y));
                }
                if (bridge.Points.Count < 2) continue;
                LiftOverOthers(ground.Bridges, bridge);
                ground.Bridges.Add(bridge);
            }
            level = Smoothed(level, 10);
            Along(path, half + 4f, (i, d, at) =>
            {
                float inner = Inner(i, path.Crossing);
                float x = Mathf.Abs(i % N - PlaceGround.Half - 1), z = Mathf.Abs(i / N - PlaceGround.Half - 1);
                float shape = TerrainNoise.Step(0f, 12f, PlaceGround.Half - Mathf.Max(x, z)); // On the border: exactly the land.
                bool dry = ground.Water[i] <= ground.Heights[i];
                if (bank[i] > 0.5f && dry)
                {
                    float keep = TerrainNoise.Step(half, half + 4f, d);
                    ground.Heights[i] = TerrainNoise.Lerp(TerrainNoise.Lerp(level[at], ground.Heights[i], keep), ground.Heights[i], 1f - inner * shape);
                }
                float show = (1f - TerrainNoise.Step(half - 0.6f, half + 0.7f, d)) * inner * (bank[i] > -0.5f && dry ? 1f : 0f);
                Paint(ground, i, show, surface);
            });
        }

        /// <summary>Bridges over the same liquid have the same height: where they cross or share their way, the later one lies on top.</summary>
        private static void LiftOverOthers(List<Bridge> others, Bridge bridge)
        {
            const float apart = 0.04f;
            float width = bridge.Width;
            var touches = new bool[others.Count];
            for (int i = 0; i < bridge.Points.Count; i++)
            {
                Vector3 p = bridge.Points[i];
                var near = new List<float>();
                for (int o = 0; o < others.Count; o++)
                {
                    // Already up where the edges meet: the next point is up to 1.5 m away.
                    float closest = (width + others[o].Width) * 0.5f + 0.5f + 1.6f, height = float.NaN;
                    foreach (Vector3 q in others[o].Points)
                    {
                        float d = new Vector2(p.x - q.x, p.z - q.z).magnitude;
                        if (d < closest) { closest = d; height = q.y; }
                    }
                    if (float.IsNaN(height)) continue;
                    near.Add(height);
                    touches[o] |= Mathf.Abs(height - p.y) < 0.3f;
                }
                near.Sort();
                foreach (float height in near)
                    if (Mathf.Abs(p.y - height) < apart) p.y = height + apart;
                bridge.Points[i] = p;
            }
            // Their sides, ends and posts do not lie in one plane either.
            float more = 0.03f * touches.Count(t => t);
            if (more == 0f) return;
            bridge.Width += 2f * more;
            List<Vector3> old = bridge.Points.ToList();
            for (int i = 0; i < old.Count; i++)
                bridge.Points[i] += more * (old[Mathf.Min(i + 1, old.Count - 1)] - old[Mathf.Max(i - 1, 0)]).normalized;
        }

        private static float BankAt(float[] bank, Vector2 p)
        {
            int ix = Mathf.Clamp(Mathf.RoundToInt(p.x) + PlaceGround.Half + 1, 0, N - 1), iz = Mathf.Clamp(Mathf.RoundToInt(p.y) + PlaceGround.Half + 1, 0, N - 1);
            return bank[PlaceGround.Index(ix, iz)];
        }
    }
}
