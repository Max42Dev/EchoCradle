using System.Collections.Generic;

namespace EchoCradle.Rpg
{
    /// <summary>Measured outcome of one region preparation (for logs and play-test evidence).</summary>
    public sealed class PreparationReport
    {
        public string RegionId { get; }
        public int EntityCount { get; }
        public int UniqueAppearances { get; }
        public int Cached { get; }
        public int Generated { get; }
        public int GenerationCalls { get; }
        public double Seconds { get; }
        public bool Ok { get; }
        public string Failure { get; }
        public IReadOnlyList<AssetTiming> Timings { get; }
        public IReadOnlyList<string> AttemptLog { get; }

        public PreparationReport(string regionId, int entityCount, int uniqueAppearances, PreparationResult result,
            int generationCalls, double seconds)
        {
            RegionId = regionId ?? "";
            EntityCount = entityCount;
            UniqueAppearances = uniqueAppearances;
            Cached = result?.Cached ?? 0;
            Generated = result?.Timings.Count ?? 0;
            GenerationCalls = generationCalls;
            Seconds = seconds;
            Ok = result != null && result.Ok;
            Failure = result?.Failure == null ? "" : (result.Failure.Request?.DisplayName ?? "preparation") + ": " + result.Failure.Error;
            Timings = result != null ? (IReadOnlyList<AssetTiming>)result.Timings : new List<AssetTiming>();
            AttemptLog = result != null ? (IReadOnlyList<string>)result.AttemptLog : new List<string>();
        }
    }
}
