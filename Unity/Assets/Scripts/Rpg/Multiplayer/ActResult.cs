using System.Collections.Generic;

namespace EchoCradle.Rpg
{
    /// <summary>What came of a <see cref="PlayerCommand"/>, for the one who gave it.</summary>
    public sealed class ActResult
    {
        public bool Ok { get; set; }
        /// <summary>For the player: what happened, or why not.</summary>
        public string Message { get; set; } = "";
        /// <summary>A check was made and failed.</summary>
        public bool Missed { get; set; }
        /// <summary>The target lies on the ground now, or the player does.</summary>
        public bool Down { get; set; }
        public List<string> Effects { get; set; } = new List<string>();
        /// <summary>The model gave no answer: the same words can be sent again.</summary>
        public bool NoAnswer { get; set; }
        /// <summary>The rules put the player somewhere else (null = not).</summary>
        public Vec3Data MovedTo { get; set; }
        public string MovedToPlace { get; set; } = "";

        public static ActResult Of(SimulationResult result) => new ActResult
        {
            Ok = result.Ok, Message = result.Message, Missed = result.Check?.Band == CheckOutcomeBand.Miss
        };

        public static ActResult Failed(string message) => new ActResult { Message = message };
    }
}
