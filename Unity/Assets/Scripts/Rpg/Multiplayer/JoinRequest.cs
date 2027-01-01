namespace EchoCradle.Rpg
{
    /// <summary>The first words of a friend: who wants to come in.</summary>
    public sealed class JoinRequest
    {
        /// <summary>Of the game; both sides need the same, because the worlds are kept the same.</summary>
        public string Version { get; set; } = "";
        /// <summary>The same name later is the same character.</summary>
        public string Name { get; set; } = "";
        /// <summary>Who the character is, in the player's words; only used for a new one.</summary>
        public string Concept { get; set; } = "";
    }
}
