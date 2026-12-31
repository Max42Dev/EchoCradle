using System.Collections.Generic;
using System.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The sky all places of a world share: suns, moons, planets, stars and the night. Written once per world
    /// and saved with it; the air of a place (<see cref="SkyRecipe"/>) comes on top.
    /// </summary>
    public sealed class Heavens
    {
        /// <summary>As many as the sky shader draws.</summary>
        public const int MaxBodies = 6;

        /// <summary>Part of a day the sun is up. A world without a sun has this much light all the time.</summary>
        public float Daylight { get; set; } = 0.6f;
        public string NightTop { get; set; } = "#0b1230";
        public string NightHorizon { get; set; } = "#26304e";
        /// <summary>0 = none, 1 = very many.</summary>
        public float Stars { get; set; } = 0.6f;
        /// <summary>A band of faint stars or glowing gas across the night sky, 0..1.</summary>
        public float Band { get; set; }
        public string BandColor { get; set; } = "#8a86b8";
        public List<SkyBody> Bodies { get; set; } = new List<SkyBody>();

        /// <summary>For prompts: "sun: small white sun; moon or planet: pale cracked moon".</summary>
        public string Describe() => string.Join("; ", Bodies.Select(b => (b.IsSun ? "sun: " : "moon or planet: ") + b.Description));
    }
}
