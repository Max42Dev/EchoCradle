using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The host's side of a game with friends. The world of the host is the only one that counts: friends get a copy
    /// and every change of it, and send what they want to do. Main thread only.
    /// </summary>
    public sealed class HostSession : IDisposable
    {
        /// <summary>World changes sent together, in characters.</summary>
        private const int BatchChars = 64 * 1024;
        private const float SecondsBetweenSaves = 0.5f;
        public const int MostFriends = 7;

        private sealed class Friend
        {
            public ulong Number;
            public GameStream Stream;
            public string Id = "", Name = "";
            /// <summary>Changes that happen while the whole world is being read for this friend; null once it was sent.</summary>
            public List<SaveChange> Meanwhile;
            public bool Plays;
            public Task<PlayerAgents> Agents;
            public readonly CancellationTokenSource Gone = new CancellationTokenSource();
        }

        private readonly WorldRepository _repo;
        private readonly WorldActions _actions;
        private readonly IGameLink _link;
        private readonly IModelSource _models;
        private readonly Func<Task<PlayerAgents>> _newAgents;
        private readonly string _version;
        private readonly bool _animated;
        private readonly Dictionary<ulong, Friend> _friends = new Dictionary<ulong, Friend>();
        private readonly ConcurrentQueue<SaveChange> _changes = new ConcurrentQueue<SaveChange>();
        private int _sceneSent = -1;
        private float _saveAgainAt;
        private bool _disposed;

        /// <summary>A friend is in the world now, or left it: the id of the character.</summary>
        public event Action<string> Came;
        public event Action<string> Left;
        /// <summary>A friend's PC moved these; already written into the world.</summary>
        public event Action<MotionFrame, string> Moved;

        public int FriendCount => _friends.Values.Count(f => f.Plays);
        /// <summary>Names of those on their way in.</summary>
        public IEnumerable<string> Loading => _friends.Values.Where(f => f.Id.Length > 0 && !f.Plays).Select(f => f.Name);

        /// <param name="newAgents">Makes the language model access for one friend.</param>
        /// <param name="animated">Characters of this world get animated models.</param>
        public HostSession(WorldRepository repo, WorldActions actions, IGameLink link, IModelSource models, Func<Task<PlayerAgents>> newAgents, string version, bool animated)
        {
            _repo = repo;
            _actions = actions;
            _link = link;
            _models = models;
            _newAgents = newAgents;
            _version = version;
            _animated = animated;
            _link.Arrived += OnArrived;
            _link.Left += OnLeft;
            _link.Received += OnReceived;
            _actions.Noticed += Tell;
        }

        // ---------------- Coming and going ----------------

        private void OnArrived(ulong number)
        {
            var friend = new Friend { Number = number };
            friend.Stream = new GameStream(_link, number, (kind, body) => OnMessage(friend, kind, body));
            _friends[number] = friend;
        }

        private void OnReceived(ulong number, byte[] piece)
        {
            if (!_friends.TryGetValue(number, out Friend friend)) return;
            try { friend.Stream.Take(piece); }
            catch (Exception error)
            {
                Debug.LogWarning($"MULTIPLAYER {friend.Name} sent something unreadable: {error.Message}");
                _link.Drop(number);
                OnLeft(number);
            }
        }

        private void OnLeft(ulong number)
        {
            if (!_friends.TryGetValue(number, out Friend friend)) return;
            _friends.Remove(number);
            friend.Stream.Close();
            friend.Gone.Cancel();
            if (friend.Agents != null) _ = CloseAgentsAsync(friend.Agents);
            if (!friend.Plays) return;
            _repo.SetPlaying(friend.Id, false);
            _repo.BumpSceneVersion();
            TellPlayers();
            Debug.Log("MULTIPLAYER left " + friend.Id);
            Left?.Invoke(friend.Id);
        }

        private static async Task CloseAgentsAsync(Task<PlayerAgents> agents)
        {
            try
            {
                PlayerAgents open = await agents;
                await open.CloseAsync();
                open.Client?.Dispose();
            }
            catch (Exception) { } // It never came to life.
        }

        private void Join(Friend friend, JoinRequest request)
        {
            string name = (request.Name ?? "").Trim(), refusal = null;
            if (friend.Id.Length > 0) return;
            if (request.Version != _version) refusal = $"The host plays version {_version}, you have {request.Version}. Both need the same.";
            else if (name.Length == 0 || name.Length > 40) refusal = "Choose a name of at most 40 letters.";
            else if (_friends.Values.Count(f => f.Id.Length > 0) >= MostFriends) refusal = "The game is full.";
            else
            {
                string id = PlayerIdOf(name);
                if (string.Equals(_repo.Campaign.PlayerName, name, StringComparison.OrdinalIgnoreCase) || _friends.Values.Any(f => f.Id == id))
                    refusal = "Somebody in this game already has the name " + name + ".";
                else
                {
                    friend.Id = id;
                    friend.Name = name;
                }
            }
            if (refusal != null)
            {
                friend.Stream.Send(GameMessage.Refused, refusal);
                friend.Stream.Pump();
                return; // The friend hangs up.
            }
            Enter(friend.Id, name, request.Concept);
            _ = SendWorldAsync(friend);
        }

        public static string PlayerIdOf(string name)
        {
            string id = WorldRepository.SlugId("player", name);
            // Names without Latin letters are told apart by their hash.
            return name.All(c => c < 128) ? id : id + "-" + SceneAppearance.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(name.ToLowerInvariant())).Substring(0, 8);
        }

        /// <summary>The character of this name as it was left, or a new one beside the host.</summary>
        private void Enter(string id, string name, string concept)
        {
            lock (_repo.SyncRoot)
            {
                CharacterRecord host = _repo.Characters[_repo.Campaign.PlayerEntityId];
                if (!_repo.Characters.TryGetValue(id, out CharacterRecord player))
                {
                    string role = string.IsNullOrWhiteSpace(concept) ? "Resourceful newcomer" : concept.Trim();
                    if (role.Length > 140) role = role.Substring(0, 140);
                    player = new CharacterRecord
                    {
                        Id = id, Kind = EntityKind.Player, Name = name, Role = role, Description = $"{name}, {role}",
                        Color = new ColorRgbData(0.92f, 0.62f, 0.22f), Scale = new Vec3Data(0.85f, 1.8f, 0.7f)
                    };
                    ProgressionKernel.InitializeEntityProgression(player, _repo.Manifest, level: 1,
                        backgroundSkills: _repo.Manifest.Skills.Take(2).Select(s => s.Id).ToList());
                    _repo.Characters[id] = player;
                    _repo.RecordEvent("player.joined", $"{name}, {role}, joined {host.Name}.", id, host.Id);
                }
                if (!_repo.Regions.ContainsKey(player.RegionId ?? ""))
                {
                    float angle = (_friends.Count * 70f + host.FacingYaw + 90f) * Mathf.Deg2Rad;
                    player.RegionId = host.RegionId;
                    player.Position = new Vec3Data(host.Position.X + Mathf.Sin(angle) * 1.5f, 0f, host.Position.Z + Mathf.Cos(angle) * 1.5f);
                    player.FacingYaw = host.FacingYaw;
                }
            }
            using (_repo.ActAs(id)) RpgSimulation.PackBag(_repo);
        }

        private async Task SendWorldAsync(Friend friend)
        {
            try
            {
                friend.Meanwhile = new List<SaveChange>();
                List<SaveChange> all = await Task.Run(() => _repo.Watch(_changes.Enqueue), friend.Gone.Token);
                List<List<SaveChange>> batches = Batches(all);
                friend.Stream.Send(GameMessage.Welcome, new Welcome
                {
                    PlayerId = friend.Id, WorldId = _repo.Campaign.SaveId, HostName = _repo.Campaign.PlayerName, Animated = _animated, Batches = batches.Count
                });
                foreach (List<SaveChange> batch in batches) friend.Stream.Send(GameMessage.World, batch);
                SortChanges();
                foreach (List<SaveChange> batch in Batches(friend.Meanwhile)) friend.Stream.Send(GameMessage.World, batch);
                friend.Meanwhile = null;
                friend.Stream.Send(GameMessage.Players, Players());
                friend.Stream.Send(GameMessage.Scene, _repo.SceneVersion);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                Debug.LogWarning("MULTIPLAYER world not sent: " + error);
                _link.Drop(friend.Number);
                OnLeft(friend.Number);
            }
        }

        private static List<List<SaveChange>> Batches(List<SaveChange> changes)
        {
            var batches = new List<List<SaveChange>>();
            int chars = BatchChars;
            foreach (SaveChange change in changes)
            {
                if (chars >= BatchChars)
                {
                    batches.Add(new List<SaveChange>());
                    chars = 0;
                }
                batches[batches.Count - 1].Add(change);
                chars += (change.Text?.Length ?? 0) + change.File.Length;
            }
            return batches;
        }

        private PlayersHere Players() => new PlayersHere { Ids = _friends.Values.Where(f => f.Plays).Select(f => f.Id).ToList() };

        private void TellPlayers() => ToAll(GameMessage.Players, Players());

        // ---------------- What friends send ----------------

        private void OnMessage(Friend friend, GameMessage kind, byte[] body)
        {
            switch (kind)
            {
                case GameMessage.Join:
                    Join(friend, GameStream.Read<JoinRequest>(body));
                    return;
                case GameMessage.Ready:
                    if (friend.Id.Length == 0 || friend.Plays) return;
                    friend.Plays = true;
                    friend.Agents ??= _newAgents(); // Ready before the first talk.
                    _repo.SetPlaying(friend.Id, true);
                    _repo.BumpSceneVersion();
                    TellPlayers();
                    Debug.Log("MULTIPLAYER came " + friend.Id);
                    Came?.Invoke(friend.Id);
                    return;
                case GameMessage.Command:
                    if (friend.Id.Length > 0) _ = CarryOutAsync(friend, GameStream.Read<NumberedCommand>(body));
                    return;
                case GameMessage.Motion:
                    if (friend.Plays) TakeMotion(friend, body);
                    return;
                case GameMessage.WantModels:
                    if (friend.Id.Length > 0) _ = FindModelsAsync(friend, GameStream.Read<ModelWish>(body));
                    return;
                case GameMessage.WantFile:
                    string sha = GameStream.Read<string>(body), path = friend.Id.Length > 0 && SceneAssetStore.IsHex64(sha) ? _models.FileOf(sha) : null;
                    if (path != null) friend.Stream.SendFile(FileParts.Of(path, sha));
                    return;
                default: throw new InvalidDataException("Unexpected " + kind);
            }
        }

        private async Task CarryOutAsync(Friend friend, NumberedCommand order)
        {
            ActResult result;
            try
            {
                PlayerAgents agents = null;
                if (order.Command.Kind != CommandKind.WantPlace && order.Command.Kind < CommandKind.NpcBlow) agents = await (friend.Agents ??= _newAgents());
                result = await _actions.DoAsync(friend.Id, order.Command, agents, friend.Gone.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception error)
            {
                Debug.LogWarning("MULTIPLAYER command failed: " + error);
                friend.Agents = null; // Made again with the next command.
                result = new ActResult { NoAnswer = true, Message = NoAnswerException.Because(error).Message };
            }
            if (friend.Gone.IsCancellationRequested) return;
            ShareWorld(); // The friend sees what changed before the result.
            friend.Stream.Send(GameMessage.Result, new NumberedCommand { Number = order.Number, Result = result });
        }

        private void TakeMotion(Friend friend, byte[] body)
        {
            MotionFrame frame = MotionFrame.Read(body);
            lock (_repo.SyncRoot)
            {
                // The rules decide who is where; a friend only moves the own character, and the NPCs of the place it looks after.
                for (int i = frame.Bodies.Count - 1; i >= 0; i--)
                {
                    BodyMotion b = frame.Bodies[i];
                    bool own = string.Equals(b.Id, friend.Id, StringComparison.OrdinalIgnoreCase);
                    if (!_repo.Characters.TryGetValue(b.Id, out CharacterRecord somebody) || !string.Equals(somebody.RegionId, b.Place, StringComparison.OrdinalIgnoreCase) ||
                        !own && (somebody.Kind == EntityKind.Player || _repo.KeeperOf(b.Place) != friend.Id))
                    {
                        frame.Bodies.RemoveAt(i);
                        continue;
                    }
                    (somebody.Position.X, somebody.Position.Y, somebody.Position.Z, somebody.FacingYaw) = (b.X, 0f, b.Z, b.Yaw);
                    if (own && !b.InTheAir) _repo.SetFloor(friend.Id, b.Y);
                }
                foreach (ThingMotion thing in frame.Things) // Also where the host is not.
                    if (_repo.Regions.TryGetValue(thing.Place, out RegionRecord place)) Keep(place, thing);
            }
            byte[] forOthers = null;
            foreach (Friend other in _friends.Values)
                if (other != friend && other.Plays) other.Stream.SendLoose(GameMessage.Motion, forOthers ??= WithTime(frame));
            Moved?.Invoke(frame, friend.Id);
        }

        private static void Keep(RegionRecord place, ThingMotion t)
        {
            MovedThing moved = place.MovedThings.Find(m => m.Index == t.Index);
            if (moved == null) place.MovedThings.Add(moved = new MovedThing { Index = t.Index });
            (moved.Name, moved.Position, moved.Turn, moved.Moving) = (t.Name, new Vec3Data(t.X, t.Y, t.Z), new Vec3Data(t.TurnX, t.TurnY, t.TurnZ), !t.Rests);
        }

        private byte[] WithTime(MotionFrame frame)
        {
            frame.WorldMinutes = -1; // Only the host tells the time.
            return frame.Write();
        }

        private async Task FindModelsAsync(Friend friend, ModelWish wish)
        {
            var open = new HashSet<string>(wish.Keys, StringComparer.Ordinal);
            string error = "The host has no such model.";
            try
            {
                await _models.FindAsync(friend.Id, wish, offer =>
                {
                    if (open.Remove(offer.Key) && !friend.Gone.IsCancellationRequested) friend.Stream.Send(GameMessage.Model, offer);
                }, friend.Gone.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception failure)
            {
                Debug.LogWarning("MULTIPLAYER models for a friend failed: " + failure);
                error = failure.Message;
            }
            if (friend.Gone.IsCancellationRequested) return;
            foreach (string key in open) friend.Stream.Send(GameMessage.Model, new ModelOffer { Key = key, Error = error });
        }

        // ---------------- What friends get ----------------

        /// <summary>Call every frame.</summary>
        public void Pump(float now)
        {
            if (_disposed) return;
            if (_friends.Count > 0 && _repo.SceneVersion != _sceneSent && now >= _saveAgainAt)
            {
                _saveAgainAt = now + SecondsBetweenSaves;
                ShareWorld();
            }
            else SortChanges();
            foreach (Friend friend in _friends.Values) friend.Stream.Pump();
        }

        private readonly List<SaveChange> _sorted = new List<SaveChange>();

        /// <summary>Hands the changes so far to everybody.</summary>
        private void SortChanges()
        {
            if (_changes.IsEmpty) return;
            _sorted.Clear();
            while (_changes.TryDequeue(out SaveChange change)) _sorted.Add(change);
            List<List<SaveChange>> batches = null;
            foreach (Friend friend in _friends.Values)
            {
                if (friend.Id.Length == 0) continue;
                if (friend.Meanwhile != null) friend.Meanwhile.AddRange(_sorted);
                else foreach (List<SaveChange> batch in batches ??= Batches(_sorted)) friend.Stream.Send(GameMessage.World, batch);
            }
        }

        private void ShareWorld()
        {
            int scene = _repo.SceneVersion;
            if (scene != _sceneSent) _repo.SaveToDisk();
            SortChanges();
            if (scene == _sceneSent) return;
            _sceneSent = scene;
            foreach (Friend friend in _friends.Values)
                if (friend.Id.Length > 0 && friend.Meanwhile == null) friend.Stream.Send(GameMessage.Scene, scene);
        }

        private void Tell(WorldNotice notice) => ToAll(GameMessage.Notice, notice);

        private void ToAll(GameMessage kind, object body)
        {
            foreach (Friend friend in _friends.Values)
                if (friend.Plays) friend.Stream.Send(kind, body);
        }

        public void SendMotion(MotionFrame frame)
        {
            byte[] bytes = null;
            foreach (Friend friend in _friends.Values)
                if (friend.Plays) friend.Stream.SendLoose(GameMessage.Motion, bytes ??= frame.Write());
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _actions.Noticed -= Tell;
            _link.Arrived -= OnArrived;
            _link.Received -= OnReceived;
            foreach (ulong number in _friends.Keys.ToList()) OnLeft(number);
            _link.Left -= OnLeft;
            _repo.Watch(null);
            _link.Dispose();
        }
    }
}
