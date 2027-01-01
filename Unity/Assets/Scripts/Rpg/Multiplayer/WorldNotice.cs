namespace EchoCradle.Rpg
{
    /// <summary>
    /// Something happened that others can see or hear. Every PC with a player in that place shows it, and the
    /// NPCs moved there remember it.
    /// </summary>
    public sealed class WorldNotice
    {
        public const string Hit = "hit", Missed = "missed", Down = "down", Greet = "greet", Flee = "flee", Talk = "talk", Said = "said";
        /// <summary>News without somebody who does it: only the line counts.</summary>
        public const string News = "news";

        /// <summary>The place; empty = everybody hears it.</summary>
        public string Place { get; set; } = "";
        public string Actor { get; set; } = "";
        public string Target { get; set; } = "";
        public string Act { get; set; } = News;
        /// <summary>What was said.</summary>
        public string Words { get; set; } = "";
        /// <summary>For the list of messages; empty = nothing is written there.</summary>
        public string Line { get; set; } = "";
        /// <summary>This player already sees it as the result of an own command.</summary>
        public string KnownTo { get; set; } = "";
        /// <summary>The player who was knocked out by it.</summary>
        public string KnockedOut { get; set; } = "";
        /// <summary>An NPC begins to talk with the target, a player.</summary>
        public bool Addresses { get; set; }

        public bool IsBlow => Act == Hit || Act == Missed || Act == Down;
    }
}
