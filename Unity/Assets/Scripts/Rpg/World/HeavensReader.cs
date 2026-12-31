using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using EchoCradle.Prompts;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Reads the text a model writes for the sky of a world (prompt <c>world/heavens</c>). Forgiving: missing or
    /// odd values are repaired; only a text without any known line is refused.
    /// </summary>
    public static class HeavensReader
    {
        private static readonly Regex Hex = new Regex("#[0-9a-fA-F]{6}");
        private static readonly Regex Number = new Regex(@"-?\d+(\.\d+)?");
        private static readonly string[] Compass =
            { "north", "northeast", "east", "southeast", "south", "southwest", "west", "northwest" };

        /// <summary>The neutral sky for when no language model answers.</summary>
        public static Heavens Fallback() => Read(File.ReadAllText(
            Path.Combine(PromptLibrary.ProjectRoot(), "Assets", "Data", "Maps", "heavens.txt")));

        public static Heavens Read(string text)
        {
            var heavens = new Heavens();
            bool known = false;
            // "daylight: 0.5 | night: ..." on one line are two lines.
            string lines = Regex.Replace((text ?? "").Replace("\r", ""), @"\|\s*(?=(daylight|night)\s*:)", "\n", RegexOptions.IgnoreCase);
            foreach (string raw in lines.Split('\n'))
            {
                string line = raw.Trim().Trim('`', '*').Replace("<", "").Replace(">", "").Trim();
                if (line.StartsWith("- ")) line = line.Substring(2).Trim();
                Match head = Regex.Match(line, @"^(daylight|night|sun|body)\b\s*[:|]?\s*(.*)$", RegexOptions.IgnoreCase);
                if (!head.Success) continue;
                known = true;
                string rest = head.Groups[2].Value;
                string[] cells = rest.Split('|').Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();
                switch (head.Groups[1].Value.ToLowerInvariant())
                {
                    case "daylight": heavens.Daylight = Mathf.Clamp01(Num(rest, 0.6f)); break;
                    case "night": ReadNight(heavens, cells); break;
                    case "sun": Add(heavens, ReadBody(cells, true)); break;
                    case "body": Add(heavens, ReadBody(cells, false)); break;
                }
            }
            if (!known) throw new InvalidDataException("The text describes no sky.");
            // Drawn in this order: the suns are farthest away, a small moon passes in front of a big planet.
            heavens.Bodies = heavens.Bodies.OrderByDescending(b => b.IsSun).ThenByDescending(b => b.IsSun ? 0f : b.Size).ToList();
            // A sun that moves needs a day and a night.
            if (heavens.Bodies.Any(b => b.IsSun)) heavens.Daylight = Mathf.Clamp(heavens.Daylight, 0.25f, 0.8f);
            return heavens;
        }

        private static void Add(Heavens heavens, SkyBody body)
        {
            if (heavens.Bodies.Count < Heavens.MaxBodies) heavens.Bodies.Add(body);
        }

        private static void ReadNight(Heavens heavens, string[] cells)
        {
            foreach (string cell in cells)
            {
                List<string> colors = Colors(cell);
                if (Starts(cell, "stars")) heavens.Stars = Mathf.Clamp01(Num(cell, 0.6f));
                else if (Starts(cell, "band"))
                {
                    heavens.Band = Mathf.Clamp01(Num(cell, 0.4f));
                    if (colors.Count > 0) heavens.BandColor = colors[0];
                }
                else
                {
                    if (colors.Count > 0) heavens.NightTop = Dark(colors[0], 0.2f);
                    if (colors.Count > 1) heavens.NightHorizon = Dark(colors[1], 0.34f);
                }
            }
        }

        private static SkyBody ReadBody(string[] cells, bool sun)
        {
            var body = new SkyBody { IsSun = sun, Pattern = "plain", Cycle = sun ? 0f : 8f };
            if (!sun) body.Color = "#cfcabd";
            bool first = true;
            foreach (string cell in cells)
            {
                List<string> colors = Colors(cell);
                // Also "cycle fixed southwest 30".
                if (Starts(cell, "((cycle|height) )?fixed"))
                {
                    body.Fixed = true;
                    string where = cell.ToLowerInvariant().Replace("-", "").Replace("north ", "north").Replace("south ", "south");
                    int at = Array.FindLastIndex(Compass, c => Regex.IsMatch(where, @"\b" + c + @"(?![a-z])"));
                    if (at >= 0) body.Bearing = at * 45f;
                    body.Height = Num(cell, 30f);
                }
                else if (Starts(cell, "size")) body.Size = Num(cell, body.Size);
                else if (Starts(cell, "height")) body.Height = Num(cell, body.Height);
                else if (Starts(cell, "cycle")) body.Cycle = Num(cell, body.Cycle);
                else if (Starts(cell, "craters") || Starts(cell, "bands") || Starts(cell, "plain")) body.Pattern = cell.Split(' ')[0].ToLowerInvariant();
                else if (Starts(cell, "ring")) body.Ring = colors.Count > 0 ? colors[0] : body.Color;
                else if (colors.Count > 0)
                {
                    body.Color = colors[0];
                    if (colors.Count > 1) body.Color2 = colors[1];
                }
                else if (first) body.Description = cell;
                first = false;
            }
            body.Size = Mathf.Clamp(body.Size, SkyBody.MinSize, sun ? 12f : SkyBody.MaxSize);
            body.Height = Mathf.Clamp(body.Height, body.Fixed ? 5f : 25f, 80f);
            // Below two days a moon would race across the sky.
            if (!sun) body.Cycle = Mathf.Clamp(body.Cycle, 2f, 100f);
            return body;
        }

        /// <summary>A night colour may have any hue, but it stays dark.</summary>
        private static string Dark(string hex, float most)
        {
            Color c = SurfaceBaker.ToColor(hex);
            float top = Mathf.Max(c.r, c.g, c.b);
            return top <= most ? hex : "#" + ColorUtility.ToHtmlStringRGB(c * (most / top)).ToLowerInvariant();
        }

        private static bool Starts(string cell, string word) => Regex.IsMatch(cell, "^" + word + @"\b", RegexOptions.IgnoreCase);
        private static List<string> Colors(string cell) => Hex.Matches(cell).Cast<Match>().Select(m => m.Value).ToList();

        private static float Num(string text, float fallback)
        {
            Match m = Number.Match(Hex.Replace(text, ""));
            return m.Success && float.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
        }
    }
}
