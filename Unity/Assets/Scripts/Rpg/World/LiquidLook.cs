using System.Globalization;
using System.Text.RegularExpressions;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Colour and light of a liquid as the maps write it: "muddy water #5a4a32", "lava #ff5a10 glow 2".</summary>
    public readonly struct LiquidLook
    {
        public readonly Color Color;
        /// <summary>0 = none, at most 3.</summary>
        public readonly float Glow;

        private LiquidLook(Color color, float glow)
        {
            Color = color;
            Glow = glow;
        }

        public static LiquidLook Of(string liquid)
        {
            Match color = Regex.Match(liquid, "#[0-9a-fA-F]{6}"), glow = Regex.Match(liquid, @"glow\s+(\d+(\.\d+)?)");
            return new LiquidLook(SurfaceBaker.ToColor(color.Success ? color.Value : "#2f5f66"),
                glow.Success ? Mathf.Min(3f, float.Parse(glow.Groups[1].Value, CultureInfo.InvariantCulture)) : 0f);
        }
    }
}
