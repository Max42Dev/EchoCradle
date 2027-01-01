using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Reads the text map of a model answer. Forgiving: whatever is missing, out of range or
    /// misspelled is repaired; only a text without any legend or rows is refused.
    /// </summary>
    public static class GridMapReader
    {
        private static readonly Regex Hex = new Regex("#[0-9a-fA-F]{6}");
        private static readonly Regex Number = new Regex(@"-?\d+(\.\d+)?");
        private static readonly Regex Square = new Regex(@"\b[A-Ja-j](10|[1-9])\b");

        public static GridMap Read(string text)
        {
            var map = new GridMap();
            string section = "";
            var steps = new List<string>(); // Only written example maps have them.
            foreach (string raw in (text ?? "").Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim().Trim('`', '*').Replace("<", "").Replace(">", "").Replace('_', ' ').Trim();
                if (line.StartsWith("- ")) line = line.Substring(2).Trim();
                if (line.Length == 0) continue;
                Match head = Regex.Match(line, @"^(name|summary|sky|steep|people|brief|legend|rows|lines|assets|surfaces|air|build)\s*:\s*(.*)$", RegexOptions.IgnoreCase);
                if (head.Success)
                {
                    section = head.Groups[1].Value.ToLowerInvariant();
                    line = head.Groups[2].Value.Trim();
                    if (line.Length == 0) continue;
                }
                string[] cells = line.Split('|').Select(c => c.Trim()).ToArray();
                switch (section)
                {
                    case "name": if (map.Name.Length == 0) map.Name = line; break;
                    case "summary": map.Summary = (map.Summary + " " + line).Trim(); break;
                    case "steep": map.SteepSurface = line; break;
                    case "sky": ReadSky(map.Sky, line, cells); break;
                    case "legend": ReadLegend(map, cells); break;
                    case "rows": ReadRow(map, line); break;
                    case "lines": ReadLine(map, line, cells); break;
                    case "assets": ReadAsset(map, cells); break;
                    case "people": map.People = line.StartsWith("y", StringComparison.OrdinalIgnoreCase); break;
                    case "brief": map.Brief = (map.Brief + " " + line).Trim(); break;
                    case "build": steps.Add(line); break;
                    case "surfaces": ReadSurface(map, cells); break;
                    case "air": ReadAir(map.Sky, cells); break;
                }
            }
            if (steps.Count > 0) map.Steps.Add(string.Join("\n", steps));
            Repair(map);
            return map;
        }

        private static void ReadLegend(GridMap map, string[] cells)
        {
            if (cells.Length < 2 || cells[0].Length != 1 || !char.IsLetterOrDigit(cells[0][0])) return;
            if (map.Legend.Any(l => l.Letter == cells[0])) return;
            var legend = new MapLegend { Letter = cells[0], Description = cells[1] };
            foreach (string cell in cells.Skip(2))
            {
                (string key, string value) = KeyValue(cell);
                switch (key)
                {
                    case "height": legend.Height = Num(value, 0f); break;
                    case "shape": legend.Shape = Nearest(value, GridMap.Shapes, "hills"); break;
                    case "surface": legend.Surface = value; break;
                    case "liquid": case "filled": legend.Liquid = Liquid(value); break;
                    case "people": legend.People = value.StartsWith("y", StringComparison.OrdinalIgnoreCase); break;
                }
            }
            if (legend.Liquid.Length > 0) legend.Shape = "basin"; // Only a hollow holds a liquid.
            map.Legend.Add(legend);
        }

        private static void ReadRow(GridMap map, string line)
        {
            // "1: aaab", "1 | a a b", "aabb": only letters of the map itself count.
            string row = Regex.Replace(line, @"^\s*\d+\s*[:|.)]?\s*", "").Replace(" ", "").Replace("|", "").Replace(",", "");
            if (row.Length > 0 && map.Rows.Count < GridMap.Size) map.Rows.Add(row);
        }

        private static void ReadLine(GridMap map, string line, string[] cells)
        {
            if (cells.Length < 2) return;
            var result = new MapLine { Name = cells[0] };
            result.Squares = Square.Matches(cells[1]).Cast<Match>().Select(m => m.Value.ToUpperInvariant()).ToList();
            bool? channel = null;
            foreach (string cell in cells.Skip(2))
            {
                (string key, string value) = KeyValue(cell);
                switch (key)
                {
                    case "channel": channel = true; break;
                    case "path": channel = false; break;
                    case "width": result.Width = Clamp(Num(value, 4f), 1.5f, 30f); break;
                    case "depth": result.Depth = Clamp(Num(value, 1.5f), 0.3f, 12f); break;
                    case "liquid": case "filled": result.Liquid = Liquid(value); break;
                    case "surface": result.Surface = value; break;
                }
            }
            result.IsChannel = channel ?? (result.Liquid.Length > 0 || line.IndexOf("depth", StringComparison.OrdinalIgnoreCase) >= 0);
            if (result.Squares.Count > 0) map.Lines.Add(result);
        }

        /// <summary>"name | building 10 x 8 | floors 2 | roof flat tin | walls clay" or "name | object 1 x 2 x 3 | foot 0.4"</summary>
        private static void ReadAsset(GridMap map, string[] cells)
        {
            string name = Regex.Replace(cells[0], @"\s+", " ").Trim(' ', ',', ';', '.');
            if (cells.Length < 2 || name.Length < 2 || map.Assets.Any(a => Same(a.Name, name))) return;
            // Things are numbered "name 3": a number at the end of a name would be ambiguous.
            var asset = new MapAsset { Name = Regex.Replace(name, @"\s+\d+$", "") };
            List<float> size = null;
            float weight = 0f;
            foreach (string cell in cells.Skip(1))
            {
                (string key, string value) = KeyValue(cell);
                List<float> numbers = Number.Matches(cell).Cast<Match>().Select(m => Math.Abs(Num(m.Value, 0f))).ToList();
                switch (key)
                {
                    case "building": asset.IsBuilding = true; size = numbers; break;
                    case "object": case "size": size = numbers; break;
                    case "look": asset.Look = value; break;
                    case "foot": asset.Foot = Clamp(Num(value, 0f), 0f, 40f); break;
                    case "floors": asset.Floors = (int)Clamp(Num(value, 1f), 1f, 40f); break;
                    case "roof":
                        asset.Roof = Nearest(value.Split(' ')[0], new[] { "flat", "gable", "dome", "none" }, "flat");
                        if (value.Contains(" ")) asset.RoofSurface = value.Substring(value.IndexOf(' ') + 1).Trim();
                        break;
                    case "walls": case "wall": asset.WallSurface = value; break;
                    case "sways": case "sway": asset.Sways = Clamp(Num(value, 0.5f), 0f, 1f); break;
                    case "weight": weight = Num(value, 0f); break;
                    case "movable": case "move": asset.Movable = Yes(value); break;
                    case "light":
                        Match shine = Hex.Match(value);
                        asset.Light = shine.Success ? shine.Value : "#ffc070";
                        asset.LightReach = Clamp(Num(Hex.Replace(value, ""), 6f), 1f, 25f);
                        break;
                    default: if (size == null && numbers.Count > 1) size = numbers; break; // The word "object" was forgotten.
                }
            }
            size = size ?? new List<float>();
            float least = asset.IsBuilding ? 3f : 0.1f;
            asset.Width = Clamp(size.Count > 0 ? size[0] : least * 2f, least, 60f);
            asset.Depth = Clamp(size.Count > 1 ? size[1] : asset.Width, least, 60f);
            asset.Height = asset.IsBuilding ? BuildingBuilder.HeightOf(asset) : Clamp(size.Count > 2 ? size[2] : asset.Width, 0.05f, 60f);
            // Nothing is lighter than a basket of its size or heavier than solid iron; no weight given: like wood with gaps.
            float space = asset.Width * asset.Depth * asset.Height;
            asset.Weight = Math.Max(0.05f, weight > 0f ? Clamp(weight, space * 5f, space * 8000f) : space * 300f);
            map.Assets.Add(asset);
        }

        private static void ReadSurface(GridMap map, string[] cells)
        {
            if (cells.Length < 2) return;
            var recipe = new SurfaceRecipe { Name = cells[0] };
            foreach (string cell in cells.Skip(1))
            {
                (string key, string value) = KeyValue(cell);
                Match color = Hex.Match(cell);
                if (key == "shine") recipe.Shine = Clamp(Num(value, 0.1f), 0f, 0.95f);
                else if (key == "metal") recipe.Metal = Clamp(Num(value, 1f), 0f, 1f);
                else if (key == "glow") recipe.Glow = Clamp(Num(value, 1f), 0f, 3f);
                else if (key == "grows")
                {
                    List<string> colors = Hex.Matches(value).Cast<Match>().Select(m => m.Value).ToList();
                    recipe.Grows = Clamp(Num(Hex.Replace(value, ""), 0.2f), 0f, 1.5f);
                    recipe.GrowsColor = colors.Count > 0 ? colors[0] : "";
                    recipe.GrowsTips = colors.Count > 1 ? colors[1] : "";
                }
                else if (cell.StartsWith("#") || key == "base") { if (color.Success) recipe.Base = color.Value; }
                else if (color.Success)
                {
                    string pattern = Nearest(key, SurfaceRecipe.Patterns, null);
                    if (pattern == null || recipe.Layers.Count >= 4) continue;
                    recipe.Layers.Add(new SurfaceLayer
                    {
                        Pattern = pattern, Color = color.Value,
                        Size = Clamp(Num(Hex.Replace(value, ""), 0.5f), 0.02f, 5f)
                    });
                }
            }
            map.Surfaces.Add(recipe);
        }

        private static void ReadSky(SkyRecipe sky, string line, string[] cells)
        {
            List<string> colors = Hex.Matches(line).Cast<Match>().Select(m => m.Value).ToList();
            if (colors.Count > 0) sky.Top = colors[0];
            if (colors.Count > 1) sky.Horizon = colors[1];
            if (colors.Count > 2) sky.Sun = colors[2];
            foreach (string cell in cells)
            {
                (string key, string value) = KeyValue(cell);
                if (key == "haze") sky.Haze = Clamp(Num(value, 0.3f), 0f, 1f);
                if (key == "clouds") sky.Clouds = Clamp(Num(value, 0.4f), 0f, 1f);
                if (key == "wind") sky.Wind = Clamp(Num(value, 0.35f), 0f, 1f);
                if (key == "mist") sky.Mist = Clamp(Num(value, 0.15f), 0f, 1f);
                if (key == "warm") sky.Warm = Clamp(Num(value, 0f), -1f, 1f);
                if (key == "vivid") sky.Vivid = Clamp(Num(value, 0f), -1f, 1f);
                if (key == "contrast") sky.Contrast = Clamp(Num(value, 0f), -1f, 1f);
            }
        }

        /// <summary>"fireflies | #d8ff70 | size 0.03 | amount 0.3 | moves swarm | when night | glow 2"</summary>
        private static void ReadAir(SkyRecipe sky, string[] cells)
        {
            if (sky.Air != null || cells[0].Length == 0 || cells[0].StartsWith("none", StringComparison.OrdinalIgnoreCase) ||
                cells[0].StartsWith("nothing", StringComparison.OrdinalIgnoreCase)) return;
            var air = new AirRecipe { What = cells[0] };
            foreach (string cell in cells.Skip(1))
            {
                (string key, string value) = KeyValue(cell);
                Match color = Hex.Match(cell);
                if (color.Success) air.Color = color.Value;
                switch (key)
                {
                    case "size": air.Size = Clamp(Num(value, 0.03f), 0.004f, 0.3f); break;
                    case "amount": air.Amount = Clamp(Num(value, 0.3f), 0f, 1f); break;
                    case "moves": air.Moves = Nearest(value, AirRecipe.Ways, "drift"); break;
                    case "when": air.When = Nearest(value, new[] { "day", "night", "always" }, "always"); break;
                    case "glow": air.Glow = Clamp(Num(value, 1f), 0f, 3f); break;
                }
            }
            sky.Air = air;
        }

        // ---------------- Repair ----------------

        private static void Repair(GridMap map)
        {
            if (map.Legend.Count == 0 || map.Rows.Count == 0)
                throw new InvalidDataException("The map has no legend or no rows.");
            foreach (MapLegend legend in map.Legend) legend.Height = Clamp(legend.Height, -20f, 80f);
            string letters = string.Concat(map.Legend.Select(l => l.Letter));
            for (int r = 0; r < map.Rows.Count; r++)
            {
                char[] row = new char[GridMap.Size];
                char last = '\0';
                for (int x = 0; x < GridMap.Size; x++)
                {
                    char c = x < map.Rows[r].Length ? map.Rows[r][x] : '\0';
                    if (letters.IndexOf(c) < 0 && letters.IndexOf(char.ToLowerInvariant(c)) >= 0) c = char.ToLowerInvariant(c);
                    if (c == '\0' || letters.IndexOf(c) < 0) c = last != '\0' ? last : r > 0 ? map.Rows[r - 1][x] : letters[0];
                    row[x] = last = c;
                }
                map.Rows[r] = new string(row);
            }
            while (map.Rows.Count < GridMap.Size) map.Rows.Add(map.Rows[map.Rows.Count - 1]);
            if (map.Name.Length > 60) map.Name = map.Name.Substring(0, 60).Trim();
        }

        /// <summary>
        /// Place maps: every surface that is named anywhere gets a recipe (the closest known one, or a
        /// shade of the place's own ground), and names are rewritten to the recipe's. All others
        /// stay too: ways and areas are built later. <paramref name="ways"/>
        /// are the paths of the area map that run through this place.
        /// </summary>
        public static void LinkSurfaces(GridMap map, IEnumerable<SurfaceRecipe> known, IEnumerable<MapLine> ways)
        {
            // A surface that exists nearby keeps its look, whatever this map says about it.
            var all = new List<SurfaceRecipe>(known ?? Enumerable.Empty<SurfaceRecipe>());
            all.InsertRange(0, map.Surfaces.Where(own => all.All(k => !Same(k.Name, own.Name))));
            var used = new List<SurfaceRecipe>();
            string Link(string name, string fallback)
            {
                if (string.IsNullOrWhiteSpace(name) || Same(name.Trim(), "none")) name = fallback;
                SurfaceRecipe found = all.FirstOrDefault(r => Same(r.Name, name)) ?? MostWordsShared(all, name);
                if (found == null)
                {
                    // Forgotten by the model: a darker or lighter shade of what this place has.
                    float shade = 0.7f + 0.6f * (TerrainNoise.HashText(name) % 100u) / 100f;
                    Color own = SurfaceBaker.ToColor(all.Count > 0 ? all[0].Base : "#6a665c");
                    string Shade(float s) => "#" + ColorUtility.ToHtmlStringRGB(new Color(own.r * s, own.g * s, own.b * s));
                    found = new SurfaceRecipe { Name = name, Base = Shade(shade) };
                    found.Layers.Add(new SurfaceLayer { Pattern = "stains", Size = 1.5f, Color = Shade(shade * 0.8f) });
                    found.Layers.Add(new SurfaceLayer { Pattern = "grains", Size = 0.1f, Color = Shade(shade * 1.15f) });
                    all.Add(found);
                }
                if (!used.Contains(found)) used.Add(found);
                return found.Name;
            }
            foreach (MapLegend legend in map.Legend) legend.Surface = Link(legend.Surface, legend.Description);
            string first = map.Legend[0].Surface;
            map.SteepSurface = Link(map.SteepSurface, first);
            foreach (MapLine line in map.Lines) line.Surface = Link(line.Surface, line.IsChannel ? map.SteepSurface : first);
            foreach (MapLine way in ways) way.Surface = Link(way.Surface, first);
            foreach (MapAsset asset in map.Assets.Where(a => a.IsBuilding))
            {
                asset.WallSurface = Link(asset.WallSurface, map.SteepSurface);
                asset.RoofSurface = Link(asset.RoofSurface, asset.WallSurface);
            }
            map.Surfaces = used.Concat(all.Where(r => !used.Contains(r))).GroupBy(r => r.Name.Trim().ToLowerInvariant()).Select(g => g.First()).ToList();
        }

        private static SurfaceRecipe MostWordsShared(List<SurfaceRecipe> all, string name)
        {
            string[] words = Words(name);
            SurfaceRecipe best = null;
            int bestCount = 0;
            foreach (SurfaceRecipe recipe in all)
            {
                int count = Words(recipe.Name).Count(w => words.Contains(w));
                if (count > bestCount) { best = recipe; bestCount = count; }
            }
            return best;
        }

        private static string[] Words(string text) => (text ?? "").ToLowerInvariant().Split(' ', '-', ',', '_').Where(w => w.Length > 2).ToArray();
        private static bool Same(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

        private static (string key, string value) KeyValue(string cell)
        {
            int cut = cell.IndexOfAny(new[] { ' ', ':', '=' });
            return cut < 0 ? (cell.ToLowerInvariant(), "")
                : (cell.Substring(0, cut).ToLowerInvariant(), cell.Substring(cut + 1).Trim(' ', ':', '='));
        }

        private static string Liquid(string value)
        {
            string v = Regex.Replace(value ?? "", @"^(with|by)\s+", "").Trim();
            return Regex.IsMatch(v, @"^none\b", RegexOptions.IgnoreCase) || v.Equals("dry", StringComparison.OrdinalIgnoreCase) ||
                   v.Equals("empty", StringComparison.OrdinalIgnoreCase) ? "" : v;
        }

        private static string Nearest(string value, string[] allowed, string fallback)
        {
            string v = (value ?? "").Trim().ToLowerInvariant();
            foreach (string a in allowed) if (v == a) return a;
            foreach (string a in allowed) if (v.Length >= 4 && (v.StartsWith(a.Substring(0, Math.Min(4, a.Length))))) return a;
            return fallback;
        }

        private static float Num(string text, float fallback)
        {
            Match m = Number.Match(text ?? "");
            return m.Success && float.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? f : fallback;
        }

        private static float Clamp(float v, float min, float max) => Math.Max(min, Math.Min(max, v));

        /// <summary>"yes", "free", "push" and the like make a thing movable; anything else, such as "no" or "fixed", does not.</summary>
        private static bool Yes(string value)
        {
            string word = Regex.Match(value, "[a-zA-Z]+").Value.ToLowerInvariant();
            return new[] { "yes", "true", "free", "push", "loose" }.Contains(word);
        }
    }
}
