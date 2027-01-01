using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A way of a neighbouring place that ends at the border with this one.</summary>
    public sealed class ArrivingWay
    {
        public string Name { get; set; } = "";
        public string Surface { get; set; } = "";
        public string Side { get; set; } = "";
        public float Width { get; set; }
        /// <summary>Where it reaches the border, in local metres of this place.</summary>
        public float X { get; set; }
        public float Z { get; set; }
        [JsonIgnore] public Vector2 At { get => new Vector2(X, Z); set => (X, Z) = (value.x, value.y); }
    }

    /// <summary>Tells the language model what the finished neighbours of a new place really look like at the border.</summary>
    public static class PlaceSurroundings
    {
        /// <summary>"north edge: A-C grey mud -0.2 m; D-H water #203038, 1.5 m deep" for every border that is decided.</summary>
        public static string Edges(WorldAtlas atlas, int x, int y)
        {
            var lines = new List<string>();
            foreach ((string side, int dx, int dy) in WorldAtlas.Sides)
            {
                if (!atlas.Edges.TryGetValue(WorldAtlas.EdgeKey(x, y, dx, dy), out PlaceBorder border)) continue;
                var parts = new List<string>();
                // As the map is read: columns A to J, rows 1 to 10 from north to south.
                string Name(int i) => dx != 0 ? (i + 1).ToString() : ((char)('A' + i)).ToString();
                MapLegend At(int i) => border.Squares[dx != 0 ? GridMap.Size - 1 - i : i];
                for (int i = 0; i < GridMap.Size;)
                {
                    int from = i;
                    MapLegend square = At(i);
                    while (i < GridMap.Size && At(i).Letter == square.Letter) i++;
                    string where = (dx != 0 ? "row " : "column ") + Name(from) + (i - 1 > from ? "-" + Name(i - 1) : "");
                    parts.Add($"{where} {square.Description}, " + (square.Liquid.Length > 0 && square.Shape == "basin"
                        ? $"liquid {square.Liquid}, height {PlacePlan.Text(square.Height)}"
                        : $"dry, height {PlacePlan.Text(square.Height)}, shape {square.Shape}") + $", surface {square.Surface}");
                }
                lines.Add($"\n{side} edge: " + string.Join("; ", parts));
            }
            return string.Join("", lines);
        }

        /// <summary>The area map and the square of it this place is, so that the model sees how a lake or a valley goes on.</summary>
        public static string AreaMap(WorldAtlas atlas, int x, int y)
        {
            if (!atlas.Areas.TryGetValue(WorldAtlas.AreaKeyOf(x, y), out GridMap area)) return "";
            return $"this place is square {GridMap.SquareName(x % GridMap.Size, y % GridMap.Size)}\n" + string.Join("\n", area.Rows) + "\n" + string.Join("\n", area.Legend.Select(l => l.Letter + " = " + l.Description));
        }

        /// <summary>The ways the neighbours built up to the border. Those of the area map cross it by themselves.</summary>
        public static List<ArrivingWay> Ways(WorldRepository repo, int x, int y)
        {
            var found = new List<ArrivingWay>();
            foreach ((string side, int dx, int dy) in WorldAtlas.Sides)
            {
                RegionRecord there = repo.RegionAt(x + dx, y + dy);
                if (there?.Map == null) continue;
                var crossing = new HashSet<string>(repo.Atlas.LinesThrough(x + dx, y + dy).Select(l => l.Line.Name), StringComparer.OrdinalIgnoreCase);
                foreach (PlaceWay way in repo.GroundOf(there).Roads)
                {
                    if (way.Points.Count == 0 || crossing.Contains(way.Name)) continue;
                    foreach (Vector2 end in new[] { way.Points[0], way.Points[way.Points.Count - 1] })
                    {
                        // Seen from there, this place lies on the opposite side.
                        if (PlaceWay.SideOf(end) != WorldAtlas.Opposite(side) || found.Any(f => f.Name == way.Name && f.Side == side)) continue;
                        found.Add(new ArrivingWay
                        {
                            Name = way.Name, Surface = way.Surface, Width = way.Width, Side = side,
                            At = dx != 0 ? new Vector2(dx * PlaceGround.Half, end.y) : new Vector2(end.x, dy * PlaceGround.Half)
                        });
                    }
                }
            }
            return found;
        }

        public static string Describe(ArrivingWay way) =>
            $"\n{way.Name} | from the {way.Side}, arrives at {PlacePlan.At(way.At)} | width {PlacePlan.Text(way.Width)} | surface {way.Surface}";

        /// <summary>A building in the form of the place map, to be used again.</summary>
        public static string Describe(MapAsset building) =>
            $"\n{building.Name} | building {PlacePlan.Text(building.Width)} x {PlacePlan.Text(building.Depth)} | floors {building.Floors} | roof {building.Roof} {building.RoofSurface} | walls {building.WallSurface}" +
            (building.Light.Length > 0 ? $" | light {building.Light} {PlacePlan.Text(building.LightReach)}" : "");
    }
}
