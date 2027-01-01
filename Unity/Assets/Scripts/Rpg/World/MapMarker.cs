using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Somebody on the map.</summary>
    public struct MapMarker
    {
        /// <summary>World metres, see <see cref="MapWindow"/>.</summary>
        public Vector2 At;
        public bool IsCreature, IsPlayer;
    }
}
