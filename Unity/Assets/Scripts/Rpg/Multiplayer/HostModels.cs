using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace EchoCradle.Rpg
{
    /// <summary>The models of the host's world for the friends: from the save, or made now.</summary>
    public sealed class HostModels : IModelSource
    {
        private readonly WorldRepository _repo;
        private readonly SceneAssetLibrary _library;

        public HostModels(WorldRepository repo, SceneAssetLibrary library)
        {
            _repo = repo;
            _library = library;
        }

        public string FileOf(string sha256) => _library.FileOf(sha256);

        public async Task FindAsync(string playerId, ModelWish wish, Action<ModelOffer> found, CancellationToken token)
        {
            Dictionary<string, AppearanceRequest> known = await Task.Run(() => LooksAround(_repo, playerId), token);
            var missing = new List<AppearanceRequest>();
            foreach (string key in wish.Keys.Distinct())
            {
                // What is gone from the world meanwhile may still be stored.
                SceneAssetIndexEntry entry = _library.FinishedModel(key, known.TryGetValue(key, out AppearanceRequest look) && look.Kind == AppearanceKind.Character);
                if (entry != null) found(Offer(entry));
                else if (look != null) missing.Add(look);
            }
            if (missing.Count > 0) await _library.MakeForOthersAsync(missing, wish.Urgent, entry => found(Offer(entry)), token);
        }

        private static ModelOffer Offer(SceneAssetIndexEntry entry) => new ModelOffer
        {
            Key = entry.Key, Model = entry.Sha256, Animated = entry.AnimatedSha256 ?? "", ImagePipelineId = entry.ImagePipelineId
        };

        /// <summary>Everything a player can see now: the place, the eight around it, and what is in the bag.</summary>
        public static Dictionary<string, AppearanceRequest> LooksAround(WorldRepository repo, string playerId)
        {
            var looks = new Dictionary<string, AppearanceRequest>(StringComparer.Ordinal);
            void Add(RegionAppearancePlan plan)
            {
                foreach (AppearanceRequest look in plan.Unique) looks[look.Key] = look;
            }
            using (repo.ActAs(playerId))
            {
                RegionRecord here = repo.CurrentRegion;
                if (here == null) return looks;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (repo.RegionAt(here.PlaceX + dx, here.PlaceY + dy) is RegionRecord region) Add(RegionAppearancePlan.Build(repo, region.Id));
                Add(RegionAppearancePlan.Carried(repo));
            }
            return looks;
        }
    }
}
