using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Which way a line crosses the border of a map; the maps on both sides agree on it.</summary>
    public sealed class AreaLine
    {
        public MapLine Line { get; set; } = new MapLine();
        /// <summary>north, east, south, west or empty: the line goes on in the next area.</summary>
        public string StartSide { get; set; } = "";
        public string EndSide { get; set; } = "";
    }

    /// <summary>A line of the area map inside one place, in local metres (centre = 0, 0).</summary>
    public sealed class CrossingLine
    {
        public MapLine Line;
        /// <summary>Null: the line begins or ends in this place.</summary>
        public Vector2? Entry, Exit;
        public Vector2 EntryDirection, ExitDirection;
        public float EntryHeight, ExitHeight;
        public string EntrySide = "", ExitSide = "";
    }

    /// <summary>A thing or surface and the square it first appeared in. It keeps that square when it is used again.</summary>
    public sealed class AssetOrigin
    {
        public string Name { get; set; } = "";
        public int X { get; set; }
        public int Y { get; set; }
        /// <summary>Things only.</summary>
        public MapAsset Thing { get; set; }
        /// <summary>Surfaces only.</summary>
        public SurfaceRecipe Surface { get; set; }
    }

    /// <summary>
    /// The world and area maps of a save. A place is one square of an area map (150 m); its position
    /// counts over the whole world: X 0-99 from west to east, Y 0-99 from south to north.
    /// </summary>
    public sealed class WorldAtlas
    {
        public const float PlaceSize = 150f;
        public const int PlacesPerSide = GridMap.Size * GridMap.Size;
        /// <summary>Land height along the border between two areas, so that they meet without knowing each other.</summary>
        private const float AreaBorderHeight = 8f;

        public int SchemaVersion { get; set; } = 1;
        public uint Seed { get; set; }
        public GridMap World { get; set; }
        /// <summary>The sky above every place.</summary>
        public Heavens Heavens { get; set; } = new Heavens();
        /// <summary>Key: "x,y" of the world square.</summary>
        public Dictionary<string, GridMap> Areas { get; set; } = new Dictionary<string, GridMap>();
        public Dictionary<string, List<AreaLine>> AreaLines { get; set; } = new Dictionary<string, List<AreaLine>>();

        /// <summary>
        /// Every border that is decided. The place that is written first decides; its neighbour goes on with the same land
        /// and the same lake. Key: <see cref="EdgeKey"/>.
        /// </summary>
        public Dictionary<string, PlaceBorder> Edges { get; set; } = new Dictionary<string, PlaceBorder>();

        /// <summary>The houses of the places, offered to new places like the things.</summary>
        public List<AssetOrigin> Buildings { get; set; } = new List<AssetOrigin>();
        public List<AssetOrigin> Things { get; set; } = new List<AssetOrigin>();
        public List<AssetOrigin> Surfaces { get; set; } = new List<AssetOrigin>();

        /// <summary>What the language model wrote for itself about building in this world; it rewrites the text after every place.</summary>
        public string BuilderNotes { get; set; } = "";

        /// <summary>Notes everything that is new in a place.</summary>
        public void Remember(int x, int y, GridMap map)
        {
            foreach (MapAsset thing in map.Assets)
                if (thing.IsBuilding && thing.Placed > 0 && Buildings.All(t => !Same(t.Name, thing.Name))) Buildings.Add(new AssetOrigin { Name = thing.Name, X = x, Y = y, Thing = thing });
                else if (!thing.IsBuilding && thing.Placed > 0 && Things.All(t => !Same(t.Name, thing.Name))) Things.Add(new AssetOrigin { Name = thing.Name, X = x, Y = y, Thing = thing });
            foreach (SurfaceRecipe surface in map.Surfaces)
                if (Surfaces.All(s => !Same(s.Name, surface.Name))) Surfaces.Add(new AssetOrigin { Name = surface.Name, X = x, Y = y, Surface = surface });
        }

        /// <summary>
        /// What a new place is offered for use again: likely when the origin is close, never far away.
        /// So the same flowers grow a few squares on, and the land changes with the journey.
        /// </summary>
        public List<AssetOrigin> OfferedAt(int x, int y, List<AssetOrigin> all, int most)
        {
            uint seed = TerrainNoise.Hash(x, y, Seed + 977u);
            float Distance(AssetOrigin a) => Mathf.Sqrt((a.X - x) * (a.X - x) + (a.Y - y) * (a.Y - y));
            return all.Where(a => TerrainNoise.Random((int)(TerrainNoise.HashText(a.Name) & 0xFFFF), 5, seed) < Mathf.Exp(-Distance(a) / 4f) * 1.2f)
                .OrderBy(Distance).ThenBy(a => a.Name, StringComparer.Ordinal).Take(most).ToList();
        }

        /// <summary>One name for a border, whichever side it is seen from.</summary>
        public static string EdgeKey(int x, int y, int dx, int dy) =>
            Key(Math.Min(x, x + dx), Math.Min(y, y + dy)) + (dx != 0 ? ",east" : ",north");

        /// <summary>
        /// Makes a new map fit the finished neighbours, which never change: a lake that goes on keeps its liquid and
        /// colour, and the ground of a neighbour reaches one to three squares into the new place, here more and there
        /// less, so that one landscape turns into the other without a straight line along the border.
        /// </summary>
        public void ContinueEdges(int x, int y, GridMap map)
        {
            const int last = GridMap.Size - 1, deepest = 3;
            var coloured = new HashSet<MapLegend>();
            var taken = new HashSet<(int, int)>(); // In a corner the first side counts.
            List<(int dx, int dy, PlaceBorder edge)> finished = Sides.Where(s => Edges.ContainsKey(EdgeKey(x, y, s.dx, s.dy)))
                .Select(s => (s.dx, s.dy, Edges[EdgeKey(x, y, s.dx, s.dy)])).ToList();
            // First the outer squares of all sides, which must fit, then what reaches further inside.
            for (int inside = 0; inside < deepest; inside++)
            foreach ((int dx, int dy, PlaceBorder edge) in finished)
                for (int i = 0; i < GridMap.Size; i++)
                {
                    if (inside >= Reach(x, y, dx, dy, i)) continue;
                    int sx = dx > 0 ? last - inside : dx < 0 ? inside : i, sy = dy > 0 ? last - inside : dy < 0 ? inside : i;
                    if (taken.Add((sx, sy))) Fit(map, sx, sy, edge.Squares[i], coloured);
                }
        }

        /// <summary>How many squares the ground of a neighbour reaches into a new place, 1 to 3; it changes slowly along the border.</summary>
        private int Reach(int x, int y, int dx, int dy, int i)
        {
            float along = (dx != 0 ? y : x) * GridMap.Size + i, across = (dx != 0 ? x : y) * 7.3f + (dx + dy) * 2.1f;
            return Math.Max(1, Math.Min(3, (int)Math.Round(2f + 2.4f * TerrainNoise.Smooth(along / 2.7f, across + 0.5f, Seed + (dx != 0 ? 51u : 52u)))));
        }

        private static void Fit(GridMap map, int sx, int sy, MapLegend theirs, HashSet<MapLegend> coloured)
        {
            bool Wet(MapLegend l) => l.Shape == "basin" && l.Liquid.Length > 0;
            MapLegend own = map.At(sx, sy);
            if (Wet(own) && Wet(theirs) && coloured.Add(own)) own.Liquid = theirs.Liquid;
            if (Wet(own) == Wet(theirs) && Same(own.Surface, theirs.Surface) && (!Wet(own) || own.Liquid == theirs.Liquid)) return;
            MapLegend like = map.Legend.Find(l => l.Shape == theirs.Shape && l.Height == theirs.Height && Same(l.Surface, theirs.Surface) && l.Liquid == theirs.Liquid);
            if (like == null)
            {
                char letter = 'a';
                while (map.Legend.Any(l => l.Letter == letter.ToString())) letter++;
                like = new MapLegend { Letter = letter.ToString(), Description = theirs.Description, Height = theirs.Height, Shape = theirs.Shape, Surface = theirs.Surface, Liquid = theirs.Liquid };
                map.Legend.Add(like);
                coloured.Add(like);
            }
            string row = map.Rows[GridMap.Size - 1 - sy];
            map.Rows[GridMap.Size - 1 - sy] = row.Substring(0, sx) + like.Letter + row.Substring(sx + 1);
        }

        /// <summary>The map of a new place decides the borders that no neighbour has decided yet.</summary>
        public void DecideEdges(int x, int y, GridMap map) => Edges = EdgesWith(x, y, map);

        /// <summary>The borders after <see cref="DecideEdges"/>. Changes nothing here; about 0.1 s, so make it on a worker thread.</summary>
        public Dictionary<string, PlaceBorder> EdgesWith(int x, int y, GridMap map)
        {
            var edges = new Dictionary<string, PlaceBorder>(Edges);
            foreach ((string _, int dx, int dy) in Sides)
            {
                string key = EdgeKey(x, y, dx, dy);
                if (edges.ContainsKey(key)) continue;
                edges[key] = new PlaceBorder { Squares = Enumerable.Range(0, GridMap.Size).Select(i => dx != 0 ? map.At(dx > 0 ? GridMap.Size - 1 : 0, i) : map.At(i, dy > 0 ? GridMap.Size - 1 : 0)).ToList() };
            }
            PlaceGroundBuilder.SettleLakes(new WorldAtlas { Seed = Seed, Areas = Areas, AreaLines = AreaLines, Edges = edges }, x, y, map);
            return edges;
        }

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        public static string Key(int x, int y) => x.ToString(CultureInfo.InvariantCulture) + "," + y.ToString(CultureInfo.InvariantCulture);
        public static bool Inside(int x, int y) => x >= 0 && y >= 0 && x < PlacesPerSide && y < PlacesPerSide;
        public static string AreaKeyOf(int placeX, int placeY) => Key(placeX / GridMap.Size, placeY / GridMap.Size);

        public MapLegend Square(int placeX, int placeY) =>
            Inside(placeX, placeY) && Areas.TryGetValue(AreaKeyOf(placeX, placeY), out GridMap area)
                ? area.At(placeX % GridMap.Size, placeY % GridMap.Size) : null;

        /// <summary>Height of the land without the details of the places; smooth everywhere. World metres.</summary>
        public float LandHeight(float worldX, float worldZ)
        {
            const float areaSize = PlaceSize * GridMap.Size;
            float px = worldX + PlaceSize * 0.5f, pz = worldZ + PlaceSize * 0.5f; // Place (0,0) starts at 0 now.
            int ax = TerrainNoise.Floor(px / areaSize), ay = TerrainNoise.Floor(pz / areaSize);
            float lx = px - ax * areaSize, lz = pz - ay * areaSize;
            float height = AreaBorderHeight;
            if (Areas.TryGetValue(Key(ax, ay), out GridMap area))
            {
                float sx = lx / PlaceSize - 0.5f, sz = lz / PlaceSize - 0.5f;
                int ix = TerrainNoise.Floor(sx), iz = TerrainNoise.Floor(sz);
                float u = TerrainNoise.Step(0f, 1f, sx - ix), v = TerrainNoise.Step(0f, 1f, sz - iz);
                float inner = TerrainNoise.Lerp(
                    TerrainNoise.Lerp(area.At(ix, iz).Height, area.At(ix + 1, iz).Height, u),
                    TerrainNoise.Lerp(area.At(ix, iz + 1).Height, area.At(ix + 1, iz + 1).Height, u), v);
                float border = Math.Min(Math.Min(lx, areaSize - lx), Math.Min(lz, areaSize - lz));
                height = TerrainNoise.Lerp(AreaBorderHeight, inner, TerrainNoise.Step(0f, PlaceSize, border));
            }
            return height + 1.2f * TerrainNoise.Smooth(worldX / 55f, worldZ / 55f, Seed + 3u);
        }

        /// <summary>Stores an area map and fixes where its lines leave it and which lines come in from finished areas.</summary>
        public void AddArea(int areaX, int areaY, GridMap area)
        {
            foreach (MapLegend legend in area.Legend) legend.Height = Math.Max(0f, Math.Min(60f, legend.Height));
            // New dictionaries: worker threads may be reading the old ones.
            Areas = new Dictionary<string, GridMap>(Areas) { [Key(areaX, areaY)] = area };
            var lines = new List<AreaLine>();
            foreach (MapLine line in area.Lines)
            {
                if (Cells(line).Count == 0) continue;
                lines.Add(new AreaLine
                {
                    Line = line,
                    StartSide = OpenSide(areaX, areaY, Cells(line)[0]),
                    EndSide = Cells(line).Count > 1 ? OpenSide(areaX, areaY, Cells(line).Last()) : ""
                });
            }
            foreach ((string side, int dx, int dy) in Sides)
            {
                if (!AreaLines.TryGetValue(Key(areaX + dx, areaY + dy), out List<AreaLine> theirs)) continue;
                foreach (AreaLine other in theirs)
                foreach (bool start in new[] { true, false })
                {
                    if ((start ? other.StartSide : other.EndSide) != Opposite(side)) continue;
                    List<Vector2Int> cells = Cells(other.Line);
                    Vector2Int from = start ? cells[0] : cells[cells.Count - 1];
                    int ex = dx != 0 ? (dx < 0 ? 0 : 9) : from.x, ey = dy != 0 ? (dy < 0 ? 0 : 9) : from.y;
                    // It runs on to the lowest square of the new area.
                    int bx = 5, by = 5;
                    float best = float.MaxValue;
                    for (int y = 2; y < 8; y++)
                    for (int x = 2; x < 8; x++)
                        if (area.At(x, y).Height < best) { best = area.At(x, y).Height; bx = x; by = y; }
                    lines.Add(new AreaLine
                    {
                        StartSide = side,
                        Line = new MapLine
                        {
                            Name = other.Line.Name, IsChannel = other.Line.IsChannel, Width = other.Line.Width, Depth = other.Line.Depth,
                            Liquid = other.Line.Liquid, Surface = other.Line.Surface,
                            Squares = new List<string> { GridMap.SquareName(ex, ey), GridMap.SquareName(bx, by) }
                        }
                    });
                }
            }
            AreaLines = new Dictionary<string, List<AreaLine>>(AreaLines) { [Key(areaX, areaY)] = lines };
        }

        public static readonly (string side, int dx, int dy)[] Sides =
            { ("north", 0, 1), ("east", 1, 0), ("south", 0, -1), ("west", -1, 0) };

        public static string Opposite(string side) =>
            side == "north" ? "south" : side == "south" ? "north" : side == "east" ? "west" : "east";

        private string OpenSide(int areaX, int areaY, Vector2Int cell)
        {
            foreach ((string side, int dx, int dy) in Sides)
            {
                bool atEdge = dx < 0 && cell.x == 0 || dx > 0 && cell.x == 9 || dy < 0 && cell.y == 0 || dy > 0 && cell.y == 9;
                int nx = areaX + dx, ny = areaY + dy;
                // Toward a finished area nothing new may cross: its places may already be built.
                if (atEdge && nx >= 0 && ny >= 0 && nx < GridMap.Size && ny < GridMap.Size && !Areas.ContainsKey(Key(nx, ny))) return side;
            }
            return "";
        }

        /// <summary>The squares of a line, one step at a time (no diagonal jumps).</summary>
        private static List<Vector2Int> Cells(MapLine line)
        {
            var cells = new List<Vector2Int>();
            foreach (string name in line.Squares)
            {
                if (!GridMap.TryParseSquare(name, out int x, out int y)) continue;
                var target = new Vector2Int(x, y);
                if (cells.Count == 0) { cells.Add(target); continue; }
                Vector2Int at = cells[cells.Count - 1];
                while (at != target)
                {
                    int dx = target.x - at.x, dy = target.y - at.y;
                    if (Math.Abs(dx) >= Math.Abs(dy)) at.x += Math.Sign(dx); else at.y += Math.Sign(dy);
                    cells.Add(at);
                }
            }
            return cells;
        }

        /// <summary>The rivers and roads of the area map that run through one place.</summary>
        public List<CrossingLine> LinesThrough(int placeX, int placeY)
        {
            var result = new List<CrossingLine>();
            if (!AreaLines.TryGetValue(AreaKeyOf(placeX, placeY), out List<AreaLine> lines)) return result;
            var here = new Vector2Int(placeX % GridMap.Size, placeY % GridMap.Size);
            foreach (AreaLine area in lines)
            {
                List<Vector2Int> cells = Cells(area.Line);
                var steps = new List<Vector2Int>();
                if (area.StartSide.Length > 0) steps.Add(cells[0] + Delta(area.StartSide));
                steps.AddRange(cells);
                if (area.EndSide.Length > 0) steps.Add(cells[cells.Count - 1] + Delta(area.EndSide));
                int i = steps.IndexOf(here);
                if (i < 0 || steps.Count < 2) continue;
                int last = steps.LastIndexOf(here); // A loop through the same square counts once.
                var crossing = new CrossingLine { Line = area.Line };
                if (i > 0) Cross(placeX, placeY, steps[i - 1] - here, area.Line, out crossing.Entry, out crossing.EntryDirection, out crossing.EntryHeight, out crossing.EntrySide);
                if (last < steps.Count - 1) Cross(placeX, placeY, steps[last + 1] - here, area.Line, out crossing.Exit, out crossing.ExitDirection, out crossing.ExitHeight, out crossing.ExitSide);
                result.Add(crossing);
            }
            return result;
        }

        private static Vector2Int Delta(string side)
        {
            foreach ((string s, int dx, int dy) in Sides) if (s == side) return new Vector2Int(dx, dy);
            return Vector2Int.zero;
        }

        private void Cross(int placeX, int placeY, Vector2Int direction, MapLine line, out Vector2? point, out Vector2 outward,
            out float height, out string side)
        {
            // The edge has one name, seen from both sides.
            int ex = Math.Min(placeX, placeX + direction.x), ey = Math.Min(placeY, placeY + direction.y);
            uint seed = Seed + (direction.x != 0 ? 71u : 137u);
            // Rivers and roads use different halves of the edge.
            float half = TerrainNoise.Random(ex, ey, seed) < 0.5f ? 1f : -1f;
            float offset = (line.IsChannel ? half : -half) * (12f + 34f * TerrainNoise.Random(ex, ey, seed ^ TerrainNoise.HashText(line.Name)));
            float edge = PlaceSize * 0.5f;
            var p = direction.x != 0 ? new Vector2(direction.x * edge, offset) : new Vector2(offset, direction.y * edge);
            point = p;
            outward = direction;
            height = LandHeight(placeX * PlaceSize + p.x, placeY * PlaceSize + p.y);
            side = Sides.First(s => s.dx == direction.x && s.dy == direction.y).side;
        }
    }
}
