using System.Collections.Generic;

namespace EchoCradle.Rpg
{
    /// <summary>The short versions of all talks and memories, by the ID of whose they are; the full ones are lists beside it.</summary>
    public sealed class SavedSummaries
    {
        public SortedDictionary<string, RollingSummary> Conversations { get; set; } = new SortedDictionary<string, RollingSummary>();
        public SortedDictionary<string, RollingSummary> Knowledge { get; set; } = new SortedDictionary<string, RollingSummary>();
    }
}
