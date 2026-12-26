using System;
using System.Collections.Generic;
using System.Globalization;

namespace EchoCradle.Rpg
{
    /// <summary>One letter of a map: what every square with this letter is.</summary>
    public sealed class MapLegend
    {
        public string Letter { get; set; } = "";
        public string Description { get; set; } = "";
        /// <summary>Metres. Area map: above the lowest land. Place map: above the place's normal ground.</summary>
        public float Height { get; set; }
        /// <summary>Place map only: one of <see cref="GridMap.Shapes"/>.</summary>
        public string Shape { get; set; } = "hills";
        public string Surface { get; set; } = "";
        /// <summary>Place map only: the liquid in a basin; empty = dry.</summary>
        public string Liquid { get; set; } = "";
        public List<MapScatter> Scatter { get; set; } = new List<MapScatter>();
        /// <summary>Area map only: somebody lives or works here.</summary>
        public bool People { get; set; }
    }

    /// <summary>A small thing that stands around many times.</summary>
    public sealed class MapScatter
    {
        public string Name { get; set; } = "";
        /// <summary>Metres, the longest side.</summary>
        public float Size { get; set; } = 1f;
        /// <summary>1 = many, close together.</summary>
        public float Amount { get; set; } = 0.35f;
    }

    /// <summary>A river, trench, road, ... through the named squares.</summary>
    public sealed class MapLine
    {
        public string Name { get; set; } = "";
        /// <summary>True = lowers the ground (river, trench); false = smooths it (road, path).</summary>
        public bool IsChannel { get; set; }
        public List<string> Squares { get; set; } = new List<string>();
        public float Width { get; set; } = 3f;
        public float Depth { get; set; } = 1.5f;
        public string Liquid { get; set; } = "";
        public string Surface { get; set; } = "";
    }

    /// <summary>One single thing at one square: a building (built by code) or an object (a 3D model).</summary>
    public sealed class MapSpot
    {
        public string Square { get; set; } = "";
        public string Description { get; set; } = "";
        public bool IsBuilding { get; set; }
        /// <summary>Metres: a building's width and depth, an object's longest side.</summary>
        public float Width { get; set; } = 6f;
        public float Depth { get; set; } = 6f;
        public int Floors { get; set; } = 1;
        /// <summary>flat, gable, dome or none.</summary>
        public string Roof { get; set; } = "gable";
        public string WallSurface { get; set; } = "";
        public string RoofSurface { get; set; } = "";
    }

    /// <summary>
    /// A 10 x 10 map written by the language model, on any of the three levels (world, area, place).
    /// Squares are named like a chess board: column A-J from west to east, row 1-10 from north to south.
    /// Plain text on purpose; <see cref="GridMapReader"/> reads it and repairs what is wrong.
    /// </summary>
    public sealed class GridMap
    {
        public const int Size = 10;
        public static readonly string[] Shapes = { "flat", "hills", "rough", "ridges", "dunes", "terraces", "basin" };

        public string Name { get; set; } = "";
        public string Summary { get; set; } = "";
        public List<MapLegend> Legend { get; set; } = new List<MapLegend>();
        public List<string> Rows { get; set; } = new List<string>();
        public List<MapLine> Lines { get; set; } = new List<MapLine>();
        public List<MapSpot> Spots { get; set; } = new List<MapSpot>();
        public List<SurfaceRecipe> Surfaces { get; set; } = new List<SurfaceRecipe>();
        /// <summary>The surface of steep ground.</summary>
        public string SteepSurface { get; set; } = "";
        public SkyRecipe Sky { get; set; } = new SkyRecipe();

        /// <param name="x">0-9 from west to east.</param>
        /// <param name="y">0-9 from south to north.</param>
        public MapLegend At(int x, int y)
        {
            x = Math.Max(0, Math.Min(Size - 1, x));
            y = Math.Max(0, Math.Min(Size - 1, y));
            string letter = Rows[Size - 1 - y].Substring(x, 1);
            foreach (MapLegend legend in Legend)
                if (legend.Letter == letter) return legend;
            return Legend[0];
        }

        public static string SquareName(int x, int y) =>
            (char)('A' + x) + (Size - y).ToString(CultureInfo.InvariantCulture);

        public static bool TryParseSquare(string name, out int x, out int y)
        {
            x = y = 0;
            string s = (name ?? "").Trim().ToUpperInvariant();
            if (s.Length < 2 || s[0] < 'A' || s[0] >= 'A' + Size || !int.TryParse(s.Substring(1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int row) || row < 1 || row > Size) return false;
            x = s[0] - 'A';
            y = Size - row;
            return true;
        }
    }

    /// <summary>Colours and air of a place.</summary>
    public sealed class SkyRecipe
    {
        public string Top { get; set; } = "#4d84c4";
        public string Horizon { get; set; } = "#c9d8e2";
        public string Sun { get; set; } = "#fff2d8";
        /// <summary>0 = clear, 1 = thick.</summary>
        public float Haze { get; set; } = 0.3f;
        /// <summary>0 = none, 1 = overcast.</summary>
        public float Clouds { get; set; } = 0.4f;
    }

    /// <summary>One pattern on top of a surface's base colour.</summary>
    public sealed class SurfaceLayer
    {
        public string Pattern { get; set; } = "";
        /// <summary>Metres.</summary>
        public float Size { get; set; } = 0.5f;
        public string Color { get; set; } = "#808080";
    }

    /// <summary>What a ground or wall looks like, as data; <see cref="SurfaceBaker"/> computes the textures.</summary>
    public sealed class SurfaceRecipe
    {
        public static readonly string[] Patterns =
            { "grains", "pebbles", "cracks", "plates", "bricks", "strands", "ripples", "stains", "scratches", "cells", "veins" };

        public string Name { get; set; } = "";
        public string Base { get; set; } = "#777777";
        public List<SurfaceLayer> Layers { get; set; } = new List<SurfaceLayer>();
        /// <summary>0 = matt, 1 = mirror.</summary>
        public float Shine { get; set; } = 0.1f;
        public float Metal { get; set; }
        /// <summary>0 = none; lava, neon, glowing moss.</summary>
        public float Glow { get; set; }
    }
}
