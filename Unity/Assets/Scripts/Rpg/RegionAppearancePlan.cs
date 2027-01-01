using System;
using System.Collections.Generic;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Every appearance one region needs before it may be shown: the player, every
    /// character there (defeated ones reuse their mesh), props, ground items and the things of its map.
    /// Identical appearances share one request (deduplicated by key).
    /// </summary>
    public sealed class RegionAppearancePlan
    {
        private readonly Dictionary<string, AppearanceRequest> _byEntity =
            new Dictionary<string, AppearanceRequest>(StringComparer.OrdinalIgnoreCase);
        private readonly List<AppearanceRequest> _unique = new List<AppearanceRequest>();
        private readonly HashSet<string> _keys = new HashSet<string>(StringComparer.Ordinal);

        public string RegionId { get; }
        public IReadOnlyList<AppearanceRequest> Unique => _unique;
        public int EntityCount => _byEntity.Count;

        private RegionAppearancePlan(string regionId)
        {
            RegionId = regionId ?? "";
        }

        public bool TryGet(string entityId, out AppearanceRequest request) =>
            _byEntity.TryGetValue(entityId ?? "", out request);

        public bool ContainsKey(string key) => key != null && _keys.Contains(key);

        public static RegionAppearancePlan Build(WorldRepository repo, string regionId)
        {
            if (repo == null) throw new ArgumentNullException(nameof(repo));
            var plan = new RegionAppearancePlan(regionId);
            CampaignData campaign = repo.Campaign;
            lock (repo.SyncRoot)
            {
                if (!repo.Regions.TryGetValue(regionId ?? "", out RegionRecord region)) return plan;
                CharacterRecord player = repo.Player;
                if (player != null) plan.Add(player.Id, SceneAppearance.ForCharacter(player, campaign));
                var characters = new List<CharacterRecord>(repo.Characters.Values);
                characters.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
                foreach (CharacterRecord ch in characters)
                {
                    if (player != null && string.Equals(ch.Id, player.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(ch.RegionId, region.Id, StringComparison.OrdinalIgnoreCase) || repo.IsAway(ch)) continue;
                    plan.Add(ch.Id, SceneAppearance.ForCharacter(ch, campaign));
                }
                foreach (PropRecord prop in region.Props)
                    plan.Add(prop.Id, SceneAppearance.ForProp(prop, campaign));
                var items = new List<ItemRecord>(repo.Items.Values);
                items.Sort((a, b) => string.CompareOrdinal(a.Id, b.Id));
                foreach (ItemRecord item in items)
                {
                    if (!string.IsNullOrEmpty(item.OwnerEntityId) ||
                        !string.Equals(item.RegionId, region.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    plan.Add(item.Id, SceneAppearance.ForItem(item, campaign));
                }
                if (region.Map == null) return plan;
                foreach (MapAsset thing in region.Map.Assets)
                    if (!thing.IsBuilding && thing.Placed > 0) plan.Add(ThingId(thing.Name), SceneAppearance.ForThing(thing.Name, thing.Look, campaign));
            }
            return plan;
        }

        /// <summary>The things of a map, before the place itself is built.</summary>
        public static RegionAppearancePlan OfMap(GridMap map, CampaignData campaign)
        {
            var plan = new RegionAppearancePlan("");
            foreach (MapAsset thing in map.Assets)
                if (!thing.IsBuilding) plan.Add(ThingId(thing.Name), SceneAppearance.ForThing(thing.Name, thing.Look, campaign));
            return plan;
        }

        /// <summary>What the player carries. The place does not wait for these models; the bag shows a placeholder.</summary>
        public static RegionAppearancePlan Carried(WorldRepository repo)
        {
            var plan = new RegionAppearancePlan("");
            lock (repo.SyncRoot)
                if (repo.Player != null)
                    foreach (ItemRecord item in RpgSimulation.Carried(repo, repo.Player)) plan.Add(item.Id, SceneAppearance.ForItem(item, repo.Campaign));
            return plan;
        }

        /// <summary>Just these things.</summary>
        public static RegionAppearancePlan Of(IEnumerable<(string entityId, AppearanceRequest request)> things)
        {
            var plan = new RegionAppearancePlan("");
            foreach ((string entityId, AppearanceRequest request) in things) plan.Add(entityId, request);
            return plan;
        }

        /// <summary>Without people and creatures: models that fit beside the language model.</summary>
        public RegionAppearancePlan Things()
        {
            var plan = new RegionAppearancePlan(RegionId);
            foreach (KeyValuePair<string, AppearanceRequest> e in _byEntity)
                if (e.Value.Kind == AppearanceKind.Object) plan.Add(e.Key, e.Value);
            return plan;
        }

        /// <summary>A thing of the map (plant, rock, well): the same name is the same model, in every place.</summary>
        public static string ThingId(string name) => "thing:" + (name ?? "").Trim().ToLowerInvariant();

        private void Add(string entityId, AppearanceRequest request)
        {
            if (string.IsNullOrEmpty(entityId)) return;
            _byEntity[entityId] = request;
            if (_keys.Add(request.Key)) _unique.Add(request);
        }
    }
}
