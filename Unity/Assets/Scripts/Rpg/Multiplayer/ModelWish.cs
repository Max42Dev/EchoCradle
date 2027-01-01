using System.Collections.Generic;

namespace EchoCradle.Rpg
{
    /// <summary>A friend asks for 3D models by their appearance keys (<see cref="GameMessage.WantModels"/>).</summary>
    public sealed class ModelWish
    {
        public List<string> Keys { get; set; } = new List<string>();
        /// <summary>The friend waits for them.</summary>
        public bool Urgent { get; set; }
    }
}
