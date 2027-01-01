namespace EchoCradle.Rpg
{
    /// <summary>A finished model the host has, or why there is none (<see cref="GameMessage.Model"/>).</summary>
    public sealed class ModelOffer
    {
        public string Key { get; set; } = "";
        /// <summary>SHA-256 of the files.</summary>
        public string Model { get; set; } = "";
        /// <summary>The same with bones and movements; empty for things, and for bodies that cannot be animated.</summary>
        public string Animated { get; set; } = "";
        public string ImagePipelineId { get; set; } = "";
        public string Error { get; set; } = "";
    }
}
