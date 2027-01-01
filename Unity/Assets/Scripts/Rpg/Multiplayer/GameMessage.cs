namespace EchoCradle.Rpg
{
    /// <summary>What the games of host and friends tell each other.</summary>
    public enum GameMessage : byte
    {
        // First words.
        Join, Refused, Welcome, Ready,
        // The world of the host.
        World, Scene, Players,
        // What players do, and what comes of it.
        Command, Result, Notice, Motion,
        // 3D models.
        WantModels, Model, WantFile, FilePart
    }
}
