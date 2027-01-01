using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A thing with its final position on the ground. Local metres.</summary>
    public struct PlacedThing
    {
        public MapAsset Asset;
        public PlaceBox Box;
        /// <summary>Of its lowest point.</summary>
        public float Height;
        /// <summary>Degrees; a fence piece follows the slope along its width.</summary>
        public float Pitch;
        /// <summary>Longer or shorter along its width, to fit a row.</summary>
        public float Stretch;
        public float Scale;
        public bool Grown;
        /// <summary>Can be pushed and falls; never something grown or a piece of a fence.</summary>
        public bool Loose;
    }
}
