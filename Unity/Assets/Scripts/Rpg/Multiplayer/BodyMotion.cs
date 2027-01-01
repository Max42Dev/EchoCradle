namespace EchoCradle.Rpg
{
    /// <summary>Where somebody is right now and what they do, as the PC that moves them sees it.</summary>
    public struct BodyMotion
    {
        public string Id;
        public string Place;
        /// <summary>Metres from the middle of the place; the height is above the land.</summary>
        public float X, Y, Z;
        public float Yaw;
        public CharacterMotion.Gait Gait;
        public NpcAction Action;
        public string Target;
        public bool InTheAir;
        /// <summary>Was thrown over and lies on the ground.</summary>
        public bool Lies;
        /// <summary>A player who is not busy: an NPC may begin to talk.</summary>
        public bool MayBeAddressed;
    }
}
