namespace EchoCradle.Rpg
{
    /// <summary>A command on its way to the host, and its result on the way back.</summary>
    public sealed class NumberedCommand
    {
        public int Number { get; set; }
        public PlayerCommand Command { get; set; }
        public ActResult Result { get; set; }
    }
}
