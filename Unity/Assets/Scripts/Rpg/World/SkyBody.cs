namespace EchoCradle.Rpg
{
    /// <summary>Something in the sky of a world: a sun, or a moon or planet that is lit by the first sun.</summary>
    public sealed class SkyBody
    {
        public const float MinSize = 0.5f, MaxSize = 40f;

        public bool IsSun { get; set; }
        public string Description { get; set; } = "";
        public string Color { get; set; } = "#fff2d8";
        /// <summary>Colour of the pattern; moons and planets only.</summary>
        public string Color2 { get; set; } = "#8a8780";
        /// <summary>Degrees across; the real sun and moon are 0.5.</summary>
        public float Size { get; set; } = 3f;
        /// <summary>Degrees above the horizon at its highest point (south).</summary>
        public float Height { get; set; } = 50f;
        /// <summary>plain, craters or bands.</summary>
        public string Pattern { get; set; } = "plain";
        /// <summary>Colour of a ring; empty = none.</summary>
        public string Ring { get; set; } = "";
        /// <summary>Game days from one full moon to the next; 0 = moves with the sun.</summary>
        public float Cycle { get; set; }
        /// <summary>Always at the same point of the sky: <see cref="Bearing"/> and <see cref="Height"/>.</summary>
        public bool Fixed { get; set; }
        /// <summary>Degrees clockwise from north; only for fixed ones.</summary>
        public float Bearing { get; set; } = 180f;
    }
}
