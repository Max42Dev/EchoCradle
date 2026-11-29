using UnityEngine;

namespace EchoCradle.Rpg
{
    public enum WorldObjectKind
    {
        Player,
        Npc,
        Monster,
        Prop,
        Item,
        Exit
    }

    /// <summary>Gameplay identity of a world entity; on the entity root and on its collider child.</summary>
    public sealed class WorldObjectView : MonoBehaviour
    {
        public string EntityId { get; set; } = "";
        public string DisplayLabel { get; set; } = "";
        public string SelectedLabel { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public WorldObjectKind Kind { get; set; }
        /// <summary>Height above the root pivot for the floating name label.</summary>
        public float LabelHeight { get; set; } = 2.2f;
    }
}
