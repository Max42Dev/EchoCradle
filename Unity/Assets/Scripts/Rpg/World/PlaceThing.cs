using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>One thing while a place is being built. Its position may belong to another thing: it moves with that one.</summary>
    public sealed class PlaceThing
    {
        public const float DoorWidth = 1.5f;
        /// <summary>Metres in front of a door that stay empty.</summary>
        public const float DoorFree = 2f;

        public string Id = "";
        public int Number;
        public MapAsset Asset;
        /// <summary>Metres to the right and to the front of the parent; without a parent: local metres of the place.</summary>
        public Vector2 Position;
        public float Facing;
        /// <summary>Height above the ground, for stacks.</summary>
        public float Up;
        public PlaceThing Parent;
        /// <summary>The command that made it.</summary>
        public int Group;
        public float Stretch = 1f, Scale = 1f;
        public bool Grown;
        /// <summary>Made by "row" or "fill".</summary>
        public bool InRow;
        /// <summary>Fills an area; left out where something else is.</summary>
        public bool Planted;
        /// <summary>End to end with its neighbours, as a fence; left out where a way or a door is.</summary>
        public bool Joined;
        /// <summary>What passes here when the piece was left out of its row, else empty.</summary>
        public string LeftOutFor = "";

        public (Vector2 position, float facing) World()
        {
            if (Parent == null) return (Position, Mathf.Repeat(Facing, 360f));
            (Vector2 at, float facing) = Parent.World();
            (Vector2 right, Vector2 front) = PlaceBox.Directions(facing);
            return (at + right * Position.x + front * Position.y, Mathf.Repeat(facing + Facing, 360f));
        }

        public PlaceBox Box()
        {
            (Vector2 at, float facing) = World();
            return new PlaceBox(at, Asset.FootWidth * Stretch * Scale, Asset.FootDepth * Scale, facing);
        }

        /// <summary>The free ground in front of the door of a building.</summary>
        public PlaceBox DoorBox()
        {
            PlaceBox box = Box();
            return new PlaceBox(DoorPoint(DoorFree * 0.5f), DoorWidth, DoorFree - 0.1f, box.Facing);
        }

        /// <param name="ahead">Metres in front of the door.</param>
        public Vector2 DoorPoint(float ahead)
        {
            PlaceBox box = Box();
            return box.Centre + box.Right * Asset.DoorOffset + box.Front * (Asset.Depth * 0.5f + ahead);
        }
    }
}
