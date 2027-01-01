namespace EchoCradle.Rpg
{
    /// <summary>
    /// One file of a save that changed. The host sends these to the friends, who keep the same world in memory:
    /// what is saved is exactly what has to be known elsewhere, and nothing that stayed the same is sent.
    /// </summary>
    public sealed class SaveChange
    {
        public string File { get; set; } = "";
        /// <summary>The whole file, or the new lines of a list; null when the file is gone.</summary>
        public string Text { get; set; }
        /// <summary>The number of the first new line of a list that grows; -1 for a whole file.</summary>
        public int From { get; set; } = -1;
    }
}
