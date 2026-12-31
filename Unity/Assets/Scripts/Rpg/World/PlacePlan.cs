using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Everything that is deliberately put into one place, made by the language model's commands (one per
    /// line). The model gives every position; a command that cannot be read changes nothing and is answered
    /// with the reason. The commands count from 0 to 150 (0 0 = the south-west corner); inside the program
    /// the middle of the place is 0, 0.
    /// </summary>
    public sealed class PlacePlan
    {
        /// <summary>More things than this would make the game slow.</summary>
        public const int MostThings = 1500;
        private const float Half = PlaceGround.Half;
        private static readonly Regex Number = new Regex(@"-?\d+(\.\d+)?");
        private static readonly Regex Side = new Regex(@"^(.+?)(?:'s)? (front|back|left|right)$", RegexOptions.IgnoreCase);
        private static readonly Regex Several = new Regex(@"^(.+?) (\d+)\s*-\s*(\d+)$");

        public readonly GridMap Map;
        public readonly List<PlaceThing> Things = new List<PlaceThing>();
        public readonly List<PlaceLine> Lines = new List<PlaceLine>();
        public readonly List<PlaceSpread> Spreads = new List<PlaceSpread>();
        /// <summary>The builder's own instructions; the command "brief" rewrites them.</summary>
        public string Brief;
        /// <summary>The builder says that the place is finished.</summary>
        public bool Done;
        /// <summary>What the builder learned for the next places; empty = nothing new.</summary>
        public string Lessons = "";
        private readonly Dictionary<string, int> _counters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private int _group;
        /// <summary>The side of <see cref="_parent"/> the current command counts from; empty = its middle.</summary>
        private string _side = "";
        private PlaceThing _parent;

        private sealed class Refused : Exception { public Refused(string reason) : base(reason) { } }

        public PlacePlan(GridMap map)
        {
            Map = map;
            Brief = map.Brief;
        }

        /// <summary>Carries out one step (several lines) and answers with one line per command.</summary>
        public List<string> Run(string step)
        {
            var answer = new List<string>();
            Done = false;
            foreach (string raw in (step ?? "").Replace("\r", "").Split('\n'))
            {
                string line = raw.Trim().Trim('`', '*').Trim();
                if (line.StartsWith("- ")) line = line.Substring(2).Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                _group++;
                int things = Things.Count;
                try { answer.Add(Command(line)); }
                catch (Refused refused)
                {
                    if (Things.Count > things) Things.RemoveRange(things, Things.Count - things);
                    answer.Add($"NOT DONE: {(line.Length > 70 ? line.Substring(0, 70) + "…" : line)} -> {refused.Message}");
                }
            }
            return answer;
        }

        private string Command(string line)
        {
            List<string> cells = line.Split('|').Select(c => c.Trim().Trim('"').Trim()).ToList();
            int cut = cells[0].IndexOf(' ');
            string verb = (cut < 0 ? cells[0] : cells[0].Substring(0, cut)).ToLowerInvariant().TrimEnd(':');
            string name = cut < 0 ? "" : cells[0].Substring(cut + 1).Trim();
            cells.RemoveAt(0);
            _parent = null;
            _side = "";
            bool counts = verb == "way" || verb == "area" || verb == "put" || verb == "row" || verb == "move";
            if (counts && cells.Count > 0 && cells[0].Length > 0 && !Regex.IsMatch(cells[0], @"^-?[\d.]") && !cells[0].StartsWith("around ", StringComparison.OrdinalIgnoreCase))
            {
                Match side = Side.Match(cells[0]);
                _parent = Find(cells[0]);
                if (_parent == null && side.Success)
                {
                    _parent = Thing(side.Groups[1].Value);
                    _side = side.Groups[2].Value.ToLowerInvariant();
                }
                else if (_parent == null) throw new Refused($"there is no '{cells[0]}'");
                cells.RemoveAt(0);
            }
            switch (verb)
            {
                case "way": return Way(name, cells);
                case "area": return Area(name, cells);
                case "put": return Put(name, cells);
                case "row": return Row(name, cells);
                case "fill": return Fill(name, cells);
                case "spread": return Spread(name, cells);
                case "move": return Move(name, cells);
                case "remove": return Remove(name);
                case "brief":
                    Brief = string.Join(" ", cells.Prepend(name).Where(c => c.Length > 0));
                    return "brief rewritten";
                case "done":
                    Done = true;
                    Lessons = string.Join(" ", cells.Prepend(name).Where(c => c.Length > 0));
                    return "done noted";
                default: throw new Refused($"unknown command '{verb}'; there are way, area, put, row, fill, spread, move, remove, brief, done");
            }
        }

        private string Way(string name, List<string> cells)
        {
            var line = new PlaceLine { Name = NewName(name), IsWay = true, Points = Points(cells, 2), Surface = Surface(cells),
                Width = Mathf.Clamp(Value(cells, "width", 3f), 0.8f, 30f), Parent = _parent };
            PlaceWay way = line.Way();
            if (way.Points.Count < 2) throw new Refused("the way has no length");
            Draw(line);
            return $"way {name}: {Text(way.Length, 0)} m from {At(way.Points[0])} to {At(way.Points[way.Points.Count - 1])}, {Text(line.Width)} wide";
        }

        private string Area(string name, List<string> cells)
        {
            var line = new PlaceLine { Name = NewName(name), Points = Points(cells, 2), Surface = Surface(cells), Parent = _parent };
            Draw(line);
            return $"area {name}: {Cover(line.Area().Cover())}";
        }

        private string Put(string name, List<string> cells)
        {
            MapAsset asset = Asset(name);
            var made = new List<PlaceThing>();
            foreach (List<float> numbers in Positions(cells))
            {
                if (numbers.Count < 2) throw new Refused("a position needs x and y");
                (Vector2 position, float facing) = Resolve(asset, numbers, 0f);
                made.Add(Add(asset, position, facing, numbers.Count > 3 ? numbers[3] : 0f, _parent));
            }
            return asset.IsBuilding || made.Count < 3 ? string.Join("; ", made.Select(Where)) : Range(made) + " placed" + (_parent == null ? "" : " at " + _parent.Id);
        }

        private string Row(string name, List<string> cells)
        {
            MapAsset asset = Asset(name);
            List<Vector2> points;
            if (cells.Count > 0 && cells[0].StartsWith("around ", StringComparison.OrdinalIgnoreCase))
            {
                points = Outline(cells[0].Substring(7).Trim()).Area().Outline;
                points.Add(points[0]);
            }
            else points = Points(cells, 2);
            float every = Value(cells, "every", 0f);
            if (every > 0f && every < 0.2f) throw new Refused("\"every\" is at least 0.2");
            var made = new List<PlaceThing>();
            for (int i = 1; i < points.Count; i++)
            {
                Vector2 along = points[i] - points[i - 1];
                float length = along.magnitude;
                if (length < 0.1f) continue;
                along /= length;
                // The long side follows the line; the front looks to the left of its direction.
                float facing = Mathf.Atan2(-along.y, along.x) * Mathf.Rad2Deg;
                int count = every > 0f ? Mathf.FloorToInt(length / every + 1e-4f) + 1 : Mathf.Max(1, Mathf.RoundToInt(length / asset.Width));
                for (int k = 0; k < count; k++)
                {
                    PlaceThing thing = Add(asset, points[i - 1] + along * (every > 0f ? k * every : (k + 0.5f) * length / count), facing, 0f, _parent);
                    thing.InRow = true;
                    thing.Joined = every <= 0f;
                    if (thing.Joined) thing.Stretch = length / count / asset.Width;
                    made.Add(thing);
                }
            }
            if (made.Count == 0) throw new Refused("the row has no length");
            return $"{Range(made)}: {made.Count} in a row";
        }

        /// <summary>Rows that fill an area, parallel to its first edge.</summary>
        private string Fill(string name, List<string> cells)
        {
            MapAsset asset = Asset(name);
            if (cells.Count == 0) throw new Refused("write: fill <asset> | <area> | every <metres in the row> <metres between rows>");
            PlaceArea area = Outline(cells[0]).Area();
            List<float> every = Numbers(cells.Find(c => c.StartsWith("every", StringComparison.OrdinalIgnoreCase)) ?? "");
            if (every.Count < 2 || every[0] < 0.2f || every[1] < 0.2f)
                throw new Refused("write: fill <asset> | <area> | every <metres in the row> <metres between rows>, at least 0.2");
            Vector2 along = (area.Outline[1] - area.Outline[0]).normalized, side = new Vector2(along.y, -along.x);
            float u0 = area.Outline.Min(p => Vector2.Dot(p, along)) + 1f, u1 = area.Outline.Max(p => Vector2.Dot(p, along)) - 0.9f;
            float v0 = area.Outline.Min(p => Vector2.Dot(p, side)) + 1f, v1 = area.Outline.Max(p => Vector2.Dot(p, side)) - 0.9f;
            float facing = Mathf.Atan2(-along.y, along.x) * Mathf.Rad2Deg;
            var made = new List<PlaceThing>();
            for (int b = 0; v0 + b * every[1] < v1; b++)
            for (int a = 0; u0 + a * every[0] < u1; a++)
            {
                Vector2 p = along * (u0 + a * every[0]) + side * (v0 + b * every[1]);
                if (area.Distance(p) > -0.9f) continue;
                PlaceThing thing = Add(asset, p, facing, 0f, null);
                thing.InRow = thing.Planted = true;
                made.Add(thing);
            }
            if (made.Count == 0) throw new Refused("the area is too small");
            return $"{Range(made)}: {made.Count} in rows";
        }

        private string Spread(string name, List<string> cells)
        {
            MapAsset asset = Asset(name);
            List<float> count = cells.Count == 0 ? new List<float>() : Numbers(cells[0]);
            if (cells.Count < 2 || count.Count == 0) throw new Refused("write: spread <asset> | <how many> | <where> | seed <number>");
            var spread = new PlaceSpread { Asset = asset, Count = Mathf.Clamp((int)count[0], 0, MostThings), Seed = (uint)Mathf.Abs(Value(cells, "seed", 1f)) };
            string where = Regex.Replace(cells[1], @"^(letter|rectangle)\s+", "", RegexOptions.IgnoreCase).Trim('"');
            if (Regex.IsMatch(where, @"^-?[\d.]")) spread.Rectangle = new PlaceArea { Outline = PlaceArea.OutlineOf(Points(new List<string> { where }, 2)) };
            else if (Map.Legend.Any(l => l.Letter == where)) spread.Letter = where;
            else spread.Area = Lines.Find(l => !l.IsWay && Names(where, l)) ?? throw new Refused($"'{where}' is no letter of the map and no area");
            spread.Id = Count(asset.Name + " spread");
            Spreads.Add(spread);
            return spread.Id;
        }

        private string Move(string name, List<string> cells)
        {
            if (Lines.Find(l => Names(name, l)) is PlaceLine line)
                throw new Refused($"write \"{(line.IsWay ? "way" : "area")} {line.Name} | …\" again with its new points");
            PlaceThing thing = Thing(name);
            for (PlaceThing above = _parent; above != null; above = above.Parent)
                if (above == thing) throw new Refused("a thing cannot be moved next to itself");
            List<float> numbers = Positions(cells)[0];
            if (numbers.Count < 2) throw new Refused("a position needs x and y");
            (thing.Position, thing.Facing) = Resolve(thing.Asset, numbers, thing.Facing);
            thing.Parent = _parent;
            if (numbers.Count > 3) thing.Up = numbers[3];
            int followers = Things.Count(t => t.Parent == thing) + Lines.Count(l => l.Parent == thing);
            return Where(thing) + (followers == 0 ? "" : $"; {followers} things moved with it");
        }

        private string Remove(string name)
        {
            int before = Things.Count + Lines.Count + Spreads.Count;
            foreach (string part in name.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0))
            {
                Match several = Several.Match(part);
                var lost = new HashSet<PlaceThing>(Things.Where(t => several.Success
                    ? Same(t.Asset.Name, several.Groups[1].Value) && t.Number >= Int(several.Groups[2].Value) && t.Number <= Int(several.Groups[3].Value)
                    : Same(t.Id, part)));
                // Whatever belongs to a removed thing goes with it; a parent is always older than its children,
                // except after "move": repeat until nothing is added.
                while (Things.Count(t => t.Parent != null && lost.Contains(t.Parent) && lost.Add(t)) > 0) { }
                Things.RemoveAll(lost.Contains);
                Lines.RemoveAll(l => Names(part, l) || l.Parent != null && lost.Contains(l.Parent));
                Spreads.RemoveAll(s => Same(s.Id, part) || s.Area != null && !Lines.Contains(s.Area));
            }
            int gone = before - Things.Count - Lines.Count - Spreads.Count;
            if (gone == 0) throw new Refused($"there is no '{name}'");
            return "removed " + gone;
        }

        // ---------------- Reading ----------------

        private static List<List<float>> Positions(List<string> cells)
        {
            var found = new List<List<float>>();
            foreach (string part in (cells.Count == 0 ? "" : cells[0]).Split(',').Where(p => p.Trim().Length > 0))
            {
                int up = part.IndexOf("up", StringComparison.OrdinalIgnoreCase);
                List<float> numbers = Numbers(up < 0 ? part : part.Substring(0, up));
                if (up >= 0 && numbers.Count > 1)
                {
                    if (numbers.Count == 2) numbers.Add(0f);
                    numbers = numbers.Take(3).Concat(Numbers(part.Substring(up)).Take(1)).ToList();
                }
                found.Add(numbers);
            }
            if (found.Count == 0) throw new Refused("no position given");
            return found;
        }

        /// <summary>Turns written numbers into a position: local metres, or right and front of the parent.</summary>
        private (Vector2 position, float facing) Resolve(MapAsset asset, List<float> numbers, float facing)
        {
            float turn = numbers.Count > 2 ? numbers[2] : _side.Length > 0 ? 0f : facing;
            if (_parent == null) return (new Vector2(numbers[0] - Half, numbers[1] - Half), turn);
            if (_side.Length == 0) return (new Vector2(numbers[0], numbers[1]), turn);
            // Free metres between the wall and the thing's own edge; it looks away from the wall.
            float a = turn * Mathf.Deg2Rad, half = (Mathf.Abs(Mathf.Cos(a)) * asset.FootDepth + Mathf.Abs(Mathf.Sin(a)) * asset.FootWidth) * 0.5f;
            float away = _side == "back" ? 180f : _side == "right" ? 90f : _side == "left" ? 270f : 0f;
            return (Beside(numbers[0], numbers[1] + half), Mathf.Repeat(away + turn, 360f));
        }

        /// <summary>Metres along a side of the parent from its middle, and away from it.</summary>
        private Vector2 Beside(float along, float gap)
        {
            float w = _parent.Asset.FootWidth * 0.5f, d = _parent.Asset.FootDepth * 0.5f;
            return _side == "front" ? new Vector2(along, d + gap) : _side == "back" ? new Vector2(along, -d - gap)
                : _side == "right" ? new Vector2(w + gap, along) : new Vector2(-w - gap, along);
        }

        private List<Vector2> Points(List<string> cells, int least)
        {
            List<List<float>> points = Positions(cells);
            if (points.Count < least || points.Any(p => p.Count < 2)) throw new Refused($"at least {least} points \"x y\" with commas between them are needed");
            return points.Select(p => _side.Length > 0 ? Beside(p[0], p[1]) : _parent != null ? new Vector2(p[0], p[1]) : new Vector2(p[0] - Half, p[1] - Half)).ToList();
        }

        private static List<float> Numbers(string text) => Number.Matches(text).Cast<Match>()
            .Select(m => Mathf.Clamp(float.Parse(m.Value, CultureInfo.InvariantCulture), -10000f, 10000f)).ToList();

        private static float Value(List<string> cells, string key, float fallback)
        {
            foreach (string cell in cells)
                if (cell.StartsWith(key, StringComparison.OrdinalIgnoreCase) && Numbers(cell).Count > 0) return Numbers(cell)[0];
            return fallback;
        }

        private string Surface(List<string> cells)
        {
            string name = (cells.Find(c => c.StartsWith("surface", StringComparison.OrdinalIgnoreCase)) ?? "surface").Substring(7).Trim();
            return Map.Surfaces.Find(s => Same(s.Name, name))?.Name
                   ?? throw new Refused($"no surface '{name}'; there are {string.Join(", ", Map.Surfaces.Select(s => s.Name))}");
        }

        private MapAsset Asset(string name) => Map.Assets.Find(a => Same(a.Name, name))
            ?? throw new Refused($"no asset '{name}'; there are {string.Join(", ", Map.Assets.Select(a => a.Name))}");

        private PlaceThing Thing(string id) => Find(id) ?? throw new Refused($"there is no '{id}'");

        /// <summary>"hall 1", or only "hall" while there is just one.</summary>
        private PlaceThing Find(string id)
        {
            PlaceThing thing = Things.Find(t => Same(t.Id, id));
            if (thing != null) return thing;
            List<PlaceThing> named = Things.Where(t => Same(t.Asset.Name, id)).Take(2).ToList();
            return named.Count == 1 ? named[0] : null;
        }

        private PlaceLine Outline(string name) => Lines.Find(l => !l.IsWay && Names(name, l)) ?? throw new Refused($"there is no area '{name}'");

        private string NewName(string name)
        {
            if (name.Length == 0) throw new Refused("a name is needed");
            return name;
        }

        /// <summary>A line with a known name replaces the old one, and what was spread in it stays with it.</summary>
        private void Draw(PlaceLine line)
        {
            int old = Lines.FindIndex(l => Same(l.Name, line.Name) && l.IsWay == line.IsWay);
            if (old < 0) { Lines.Add(line); return; }
            foreach (PlaceSpread spread in Spreads.Where(s => s.Area == Lines[old])) spread.Area = line;
            Lines[old] = line;
        }

        /// <summary>"way north road" and "north road" are the same line.</summary>
        private static bool Names(string text, PlaceLine line) => Same(text, line.Name) || Same(text, (line.IsWay ? "way " : "area ") + line.Name);

        private string Count(string name)
        {
            _counters.TryGetValue(name, out int n);
            _counters[name] = n + 1;
            return name + " " + (n + 1).ToString(CultureInfo.InvariantCulture);
        }

        private PlaceThing Add(MapAsset asset, Vector2 position, float facing, float up, PlaceThing parent)
        {
            if (Things.Count >= MostThings) throw new Refused($"a place holds at most {MostThings} things");
            var thing = new PlaceThing { Id = Count(asset.Name), Asset = asset, Position = position, Facing = facing, Up = up, Parent = parent, Group = _group };
            thing.Number = _counters[asset.Name];
            Things.Add(thing);
            return thing;
        }

        // ---------------- Writing ----------------

        private static string Where(PlaceThing t)
        {
            PlaceBox box = t.Box();
            return $"{t.Id} at {At(box.Centre)} facing {Text(box.Facing, 0)}, {Cover(box.Cover())}" + (t.Asset.IsBuilding ? ", door " + At(t.DoorPoint(0f)) : "");
        }

        public static string Text(float v, int digits = 1) => Math.Round(v, digits).ToString("0.##", CultureInfo.InvariantCulture);
        public static string At(Vector2 p) => Text(p.x + Half) + " " + Text(p.y + Half);
        public static string Cover((Vector2 low, Vector2 high) c) =>
            $"covers x {Text(c.low.x + Half)} to {Text(c.high.x + Half)}, y {Text(c.low.y + Half)} to {Text(c.high.y + Half)}";

        /// <summary>"thing 3-7" or "thing 3, 5, 9 (3 pieces)"</summary>
        public static string Range(List<PlaceThing> things)
        {
            if (things.Count == 1) return things[0].Id;
            List<int> numbers = things.Select(t => t.Number).OrderBy(n => n).ToList();
            string name = things[0].Asset.Name;
            return numbers[numbers.Count - 1] - numbers[0] + 1 == numbers.Count ? $"{name} {numbers[0]}-{numbers[numbers.Count - 1]}"
                : $"{name} {string.Join(", ", numbers.Take(8))}{(numbers.Count > 8 ? ", …" : "")} ({numbers.Count} pieces)";
        }

        private static int Int(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;
        private static bool Same(string a, string b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
