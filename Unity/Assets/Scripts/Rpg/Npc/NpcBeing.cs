namespace EchoCradle.Rpg
{
    /// <summary>Somebody an NPC sees or hears now.</summary>
    public sealed class NpcBeing
    {
        public string Id = "", Name = "";
        /// <summary>A key of "beings" in <c>npc/decide.words.json</c>.</summary>
        public string Kind = "";
        public float Distance;
        /// <summary>Degrees to the right of where the NPC looks, -180 to 180.</summary>
        public float Angle;
        /// <summary>Only heard: behind a wall, or behind the back.</summary>
        public bool OnlyHeard;
        public string Doing = "";
        public int Trust, Fear;
        public bool MayGreet = true, MayTalk = true, MayFollow = true, MayAttack = true;
    }
}
