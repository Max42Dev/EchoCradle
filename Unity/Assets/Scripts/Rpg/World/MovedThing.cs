namespace EchoCradle.Rpg
{
    /// <summary>Saved: where a thing of a place is now, after somebody or something moved it. Metres from the middle of the place.</summary>
    public sealed class MovedThing
    {
        /// <summary>Which thing of the finished place (<see cref="PlaceGround.Things"/>); the same map always gives the same order.</summary>
        public int Index { get; set; }
        /// <summary>Its name, to notice when the place is another one.</summary>
        public string Name { get; set; } = "";
        public Vec3Data Position { get; set; } = new Vec3Data();
        /// <summary>Euler angles in degrees.</summary>
        public Vec3Data Turn { get; set; } = new Vec3Data();
        /// <summary>It was still moving when this was written: it goes on falling when the place is shown again.</summary>
        public bool Moving { get; set; }
    }
}
