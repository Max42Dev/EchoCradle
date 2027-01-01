using System.Collections.Generic;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// What a player (or an NPC this PC moves) wants to do. The PC of the host carries it out for everybody, see
    /// <see cref="WorldActions"/>.
    /// </summary>
    public sealed class PlayerCommand
    {
        public CommandKind Kind { get; set; }
        /// <summary>Whom or what it is done to.</summary>
        public string Target { get; set; } = "";
        /// <summary>The NPC who does it; empty when the player does.</summary>
        public string Npc { get; set; } = "";
        public string Text { get; set; } = "";
        /// <summary>Items.</summary>
        public List<string> Ids { get; set; }
        /// <summary>Who notices it.</summary>
        public List<string> Witnesses { get; set; }
        /// <summary>Lines of a talk between NPCs.</summary>
        public List<string> Lines { get; set; }
        /// <summary>A square of the bag, or of the world.</summary>
        public int X { get; set; }
        public int Y { get; set; }
        public bool Turned { get; set; }
        public Vec3Data At { get; set; }
        /// <summary>Who comes along into the next place.</summary>
        public List<Follower> Followers { get; set; }

        public sealed class Follower
        {
            public string Id { get; set; } = "";
            public Vec3Data At { get; set; }
        }
    }
}
