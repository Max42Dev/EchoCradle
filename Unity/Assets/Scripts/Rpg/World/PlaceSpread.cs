namespace EchoCradle.Rpg
{
    /// <summary>Wild growth: the program finds the positions, after everything else stands.</summary>
    public sealed class PlaceSpread
    {
        public string Id = "";
        public MapAsset Asset;
        public int Count;
        public uint Seed;
        /// <summary>One of the three says where.</summary>
        public string Letter = "";
        public PlaceLine Area;
        public PlaceArea Rectangle;
        public int Placed;
    }
}
