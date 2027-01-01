namespace EchoCradle.Rpg
{
    /// <summary>What an NPC or monster does until its next decision.</summary>
    public enum NpcAction
    {
        Idle,
        Wander,
        Greet,
        Talk,
        Follow,
        MoveTo,
        Attack,
        Flee,
    }
}
