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
        private readonly ConcurrentDictionary<string, bool> _friends = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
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

        /// <summary>The friends who play right now, without the host. Not saved.</summary>
        public ICollection<string> Friends => _friends.Keys;

        /// <summary>A friend came or went. Characters of players who are not there stay in the save, but nobody sees them.</summary>
        public void SetPlaying(string playerId, bool plays)
        {
            if (plays) _friends[playerId] = true;
            else _friends.TryRemove(playerId, out _);
        }

        /// <summary>The character of a friend who does not play right now. Who asks or acts is there, also while the world still loads.</summary>
        public bool IsAway(CharacterRecord somebody) => somebody.Kind == EntityKind.Player && !_friends.ContainsKey(somebody.Id) &&
            !string.Equals(somebody.Id, Campaign.PlayerEntityId, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(somebody.Id, PlayerId, StringComparison.OrdinalIgnoreCase);

        /// <summary>The characters of everybody who plays now.</summary>
        public List<CharacterRecord> PlayersHere()
        {
            lock (_sync) return Characters.Values.Where(c => c.Kind == EntityKind.Player && !IsAway(c)).ToList();
        }

        /// <summary>
        /// The player whose PC moves the NPCs of a place: the host where the host is, else the first of the
        /// friends there; "" where nobody is. Every PC comes to the same answer by itself.
        /// </summary>
        public string KeeperOf(string regionId)
        {
            lock (_sync)
            {
                string keeper = "";
                foreach (CharacterRecord somebody in Characters.Values)
                {
                    if (somebody.Kind != EntityKind.Player || IsAway(somebody) ||
                        !string.Equals(somebody.RegionId, regionId, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(somebody.Id, Campaign.PlayerEntityId, StringComparison.OrdinalIgnoreCase)) return somebody.Id;
                    if (keeper.Length == 0 || string.CompareOrdinal(somebody.Id, keeper) < 0) keeper = somebody.Id;
                }
                return keeper;
            }
        }

        /// <summary>
        /// The conversation of the acting player with a partner. Every player has an own one: the first player's has the
        /// partner's ID, as in a world with one player.
        /// </summary>
        public string TalkId(string partnerId) => TalkId(partnerId, PlayerId);

        public string TalkId(string partnerId, string playerId) =>
            string.Equals(playerId, Campaign.PlayerEntityId, StringComparison.OrdinalIgnoreCase) ? partnerId : partnerId + "@" + playerId;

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
