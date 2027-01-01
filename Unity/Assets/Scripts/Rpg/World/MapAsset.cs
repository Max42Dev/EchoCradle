using System;
using Newtonsoft.Json;

namespace EchoCradle.Rpg
{
    /// <summary>Something that can stand in a place: a building (built by code) or an object (a 3D model). Metres.</summary>
    public sealed class MapAsset
    {
        public string Name { get; set; } = "";
        public bool IsBuilding { get; set; }
        /// <summary>Objects only: what it looks like, for its picture.</summary>
        public string Look { get; set; } = "";
        public float Width { get; set; } = 1f;
        public float Depth { get; set; } = 1f;
        public float Height { get; set; } = 1f;
        /// <summary>Width and depth where it touches the ground: a tree has a wide crown and a thin trunk. 0 = as wide as the whole.</summary>
        public float Foot { get; set; }
        public int Floors { get; set; } = 1;
        /// <summary>flat, gable, dome or none.</summary>
        public string Roof { get; set; } = "gable";
        public string WallSurface { get; set; } = "";
        public string RoofSurface { get; set; } = "";
        /// <summary>0 = stiff, 1 = moves much in the wind.</summary>
        public float Sways { get; set; }
        /// <summary>Colour of the light it gives when it is dark; "" = none.</summary>
        public string Light { get; set; } = "";
        /// <summary>Metres this light reaches.</summary>
        public float LightReach { get; set; }
        /// <summary>Kilograms; decides how hard a movable object is to push.</summary>
        public float Weight { get; set; } = 1f;
        /// <summary>Stands loose: it can be pushed, knocked over and falls. False for anything fixed or rooted.</summary>
        public bool Movable { get; set; }
        /// <summary>How many stand in the finished place; an asset that is not used needs no model.</summary>
        public int Placed { get; set; }

        [JsonIgnore] public float FootWidth => Foot > 0f ? Math.Min(Foot, Width) : Width;
        [JsonIgnore] public float FootDepth => Foot > 0f ? Math.Min(Foot, Depth) : Depth;
        [JsonIgnore] public float Longest => Math.Max(Width, Math.Max(Depth, Height));
        /// <summary>Metres from the middle of the front wall to the middle of the door.</summary>
        [JsonIgnore] public float DoorOffset => (BuildingBuilder.DoorBay(Width) + 0.5f) * Width / BuildingBuilder.Bays(Width) - Width * 0.5f;
    }
}
