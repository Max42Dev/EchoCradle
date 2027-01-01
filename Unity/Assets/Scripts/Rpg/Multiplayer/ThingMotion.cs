namespace EchoCradle.Rpg
{
    /// <summary>A loose thing somebody pushed, as the PC that moves it sees it.</summary>
    public struct ThingMotion
    {
        public string Place;
        /// <summary>In <see cref="PlaceGround.Things"/>; the same on every PC.</summary>
        public int Index;
        public string Name;
        public float X, Y, Z, TurnX, TurnY, TurnZ;
        /// <summary>It lies still now.</summary>
        public bool Rests;
    }
}
