using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EchoCradle.Prompts;

namespace EchoCradle.Rpg
{
    /// <summary>Neutral maps from <c>Assets/Data/Maps</c> for when no language model answers; varied by the seed.</summary>
    public static class FallbackMaps
    {
        /// <param name="level">world, area or place.</param>
        public static GridMap Read(string level, uint seed)
        {
            GridMap map = GridMapReader.Read(File.ReadAllText(
                Path.Combine(PromptLibrary.ProjectRoot(), "Assets", "Data", "Maps", level + ".txt")));
            if (level == "place") map.Name = map.Summary = ""; // The caller has better names.
            bool flipX = (TerrainNoise.Hash(1, 2, seed) & 1u) != 0, flipY = (TerrainNoise.Hash(3, 4, seed) & 1u) != 0;
            if (flipX) map.Rows = map.Rows.Select(r => new string(r.Reverse().ToArray())).ToList();
            if (flipY) map.Rows.Reverse();
            foreach (MapLine line in map.Lines)
                line.Squares = line.Squares.Select(s =>
                {
                    GridMap.TryParseSquare(s, out int x, out int y);
                    return GridMap.SquareName(flipX ? 9 - x : x, flipY ? 9 - y : y);
                }).ToList();
            return map;
        }
    }
}
