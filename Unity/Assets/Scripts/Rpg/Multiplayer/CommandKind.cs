namespace EchoCradle.Rpg
{
    /// <summary>Everything that changes the world because somebody does something.</summary>
    public enum CommandKind
    {
        // Players.
        PickUp, UseProp, Attack, Talk, Act, God, Say, Rest, SpendPoint, Study, EnterPlace, WantPlace,
        // Bag.
        Arrange, Give, Drop, UseItem,
        // NPCs, told by the PC that moves them.
        NpcBlow, NpcSays, NpcChat, NpcActs
    }
}
