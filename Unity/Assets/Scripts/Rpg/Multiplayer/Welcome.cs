namespace EchoCradle.Rpg
{
    /// <summary>The host's answer to a friend who may come in. The whole world follows.</summary>
    public sealed class Welcome
    {
        public string PlayerId { get; set; } = "";
        public string WorldId { get; set; } = "";
        public string HostName { get; set; } = "";
        /// <summary>Characters of this world get animated models.</summary>
        public bool Animated { get; set; }
        /// <summary>So many <see cref="GameMessage.World"/> messages make up the whole world.</summary>
        public int Batches { get; set; }
    }
}
