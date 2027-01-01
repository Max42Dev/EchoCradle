using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Which player something is done for. Alone it is always the player of the save. In a multiplayer game the
    /// host runs the rules for every player, and a friend's copy of the world belongs to the friend.
    /// </summary>
    public sealed partial class WorldRepository
    {
        private readonly AsyncLocal<string> _acting = new AsyncLocal<string>();
        private readonly ConcurrentDictionary<string, float> _floors = new ConcurrentDictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, int> _knockouts = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The player of this PC in a friend's copy of the world; empty in the world itself.</summary>
        public string LocalPlayerId { get; private set; } = "";

        /// <summary>True for the copy a friend keeps in memory: the host changes the world, and nothing is saved here.</summary>
        public bool IsCopy => LocalPlayerId.Length > 0;

        /// <summary>The player who acts right now.</summary>
        public string PlayerId => _acting.Value ?? (IsCopy ? LocalPlayerId : Campaign.PlayerEntityId);

        /// <summary>
        /// Until it is disposed, <see cref="Player"/>, <see cref="CurrentRegion"/> and all that uses them mean this
        /// player, also in the tasks started meanwhile. Not for methods that return an Awaitable.
        /// </summary>
        public IDisposable ActAs(string playerId)
        {
            string before = _acting.Value;
            _acting.Value = playerId;
            return new Acting(this, before);
        }

        private sealed class Acting : IDisposable
        {
            private readonly WorldRepository _repo;
            private readonly string _before;
            public Acting(WorldRepository repo, string before) => (_repo, _before) = (repo, before);
            public void Dispose() => _repo._acting.Value = _before;
        }

        public CharacterRecord Player
        {
            get { lock (_sync) return Characters.TryGetValue(PlayerId, out CharacterRecord player) ? player : null; }
        }

        /// <summary>The place the acting player is in.</summary>
        public string CurrentRegionId
        {
            get
            {
                string id = PlayerId;
                if (!IsCopy && string.Equals(id, Campaign.PlayerEntityId, StringComparison.OrdinalIgnoreCase)) return Campaign.CurrentRegionId;
                lock (_sync) return Characters.TryGetValue(id, out CharacterRecord player) ? player.RegionId : "";
            }
        }

        public RegionRecord CurrentRegion
        {
            get
            {
                lock (_sync)
                    return Regions.TryGetValue(CurrentRegionId ?? "", out RegionRecord region) ? region : Regions.Values.FirstOrDefault();
            }
        }

        /// <summary>Puts the acting player into a place.</summary>
        public void MovePlayer(string regionId, Vec3Data position)
        {
            lock (_sync)
            {
                CharacterRecord player = Player;
                if (!IsCopy && string.Equals(player.Id, Campaign.PlayerEntityId, StringComparison.OrdinalIgnoreCase)) Campaign.CurrentRegionId = regionId;
                player.RegionId = regionId;
                player.Position = position;
            }
        }

        public bool IsPlayer(string characterId)
        {
            lock (_sync) return Characters.TryGetValue(characterId ?? "", out CharacterRecord character) && character.Kind == EntityKind.Player;
        }

        /// <summary>
        /// The conversation of the acting player with a partner. Every player has an own one: the first player's has the
        /// partner's ID, as in a world with one player.
        /// </summary>
        public string TalkId(string partnerId)
        {
            string id = PlayerId;
            return string.Equals(id, Campaign.PlayerEntityId, StringComparison.OrdinalIgnoreCase) ? partnerId : partnerId + "@" + id;
        }

        /// <summary>
        /// How far the floor or bridge a player stands on is above the land; 0 on the land. The game keeps it
        /// up to date, so that rules on any thread know where to put something down. Not saved.
        /// </summary>
        public float FloorOf(string playerId) => _floors.TryGetValue(playerId ?? "", out float floor) ? floor : 0f;
        public void SetFloor(string playerId, float floor) => _floors[playerId] = floor;

        /// <summary>How often a player was knocked out since the game started: the game lets the body fall. Not saved.</summary>
        public int KnockoutsOf(string playerId) => _knockouts.TryGetValue(playerId ?? "", out int count) ? count : 0;
        public void CountKnockout(string playerId) => _knockouts.AddOrUpdate(playerId, 1, (_, count) => count + 1);
    }
}
