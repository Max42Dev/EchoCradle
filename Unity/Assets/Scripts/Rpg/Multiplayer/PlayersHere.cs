using System.Collections.Generic;

namespace EchoCradle.Rpg
{
    /// <summary>Who plays right now besides the host (<see cref="GameMessage.Players"/>).</summary>
    public sealed class PlayersHere
    {
        public List<string> Ids { get; set; } = new List<string>();
    }
}
