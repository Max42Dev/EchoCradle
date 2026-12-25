namespace EchoCradle.Rpg
{
    /// <summary>What is written once for a new campaign, before its first region.</summary>
    public sealed class CampaignFoundation
    {
        public RulesManifest Manifest { get; set; }
        public string Premise { get; set; } = "";
        public string PlayerStory { get; set; } = "";
        public string OpeningBrief { get; set; } = "";
        public string StyleShort { get; set; } = "";
        public string StyleLong { get; set; } = "";
        /// <summary>The secret behind the premise; never shown to the player.</summary>
        public string HiddenStory { get; set; } = "";
    }
}
