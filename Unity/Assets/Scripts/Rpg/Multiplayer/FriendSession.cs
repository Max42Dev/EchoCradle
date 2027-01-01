using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Debug = UnityEngine.Debug;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// A friend's side of the game: keeps a copy of the host's world, asks the host to do what the player wants and
    /// gets the 3D models from there. Main thread only.
    /// </summary>
    public sealed class FriendSession : IDisposable
    {
        /// <summary>Changes of the world are put in for so long in one frame.</summary>
        private const double StepMilliseconds = 2;
        private const int FilesAtOnce = 4;

        private sealed class ComingFile
        {
            public byte[] Bytes;
            public int Filled;
            public bool Asked;
            public readonly TaskCompletionSource<byte[]> Done = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly IGameLink _link;
        private readonly GameStream _stream;
        private readonly JoinRequest _request;
        private readonly Func<string, string> _folderOf;
        private readonly TaskCompletionSource<WorldRepository> _joined = new TaskCompletionSource<WorldRepository>(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>Everything that came in, in order: changes of the world are read on other threads and put in here.</summary>
        private readonly Queue<(Task<List<Action>> read, Action<FriendSession> then)> _steps = new Queue<(Task<List<Action>>, Action<FriendSession>)>();
        private readonly Dictionary<int, TaskCompletionSource<ActResult>> _asked = new Dictionary<int, TaskCompletionSource<ActResult>>();
        private readonly Dictionary<string, TaskCompletionSource<ModelOffer>> _wished = new Dictionary<string, TaskCompletionSource<ModelOffer>>(StringComparer.Ordinal);
        private readonly Dictionary<string, ComingFile> _files = new Dictionary<string, ComingFile>(StringComparer.Ordinal);
        private readonly Queue<string> _filesToAsk = new Queue<string>();
        private readonly Stopwatch _clock = new Stopwatch();
        private WorldRepository _repo;
        private int _batches = int.MaxValue, _batchesTaken, _number, _filesComing, _stepAt;
        private bool _ended;

        public Welcome Welcome { get; private set; }
        /// <summary>The copy of the world, once it is complete.</summary>
        public Task<WorldRepository> Joined => _joined.Task;
        /// <summary>How much of the world has arrived, 0 to 1.</summary>
        public float Progress => Welcome == null ? 0f : _batches == 0 ? 1f : Math.Min(1f, (float)_batchesTaken / _batches);

        public event Action<WorldNotice> Noticed;
        public event Action<MotionFrame> Moved;
        /// <summary>Another player is in the world now, or left it: the id of the character.</summary>
        public event Action<string> Came;
        public event Action<string> Left;
        /// <summary>The game with the host is over; says why.</summary>
        public event Action<string> Ended;

        /// <param name="folderOf">Where the models of a world (by its id) are kept on this PC.</param>
        public FriendSession(IGameLink link, JoinRequest request, Func<string, string> folderOf)
        {
            _link = link;
            _request = request;
            _folderOf = folderOf;
            _stream = new GameStream(link, GameStream.HostNumber, OnMessage);
            _link.Arrived += OnArrived;
            _link.Left += OnLeft;
            _link.Received += OnReceived;
        }

        private void OnArrived(ulong _) => _stream.Send(GameMessage.Join, _request);

        private void OnLeft(ulong _) => End(Welcome == null ? "The host's game does not answer." : "The connection to the host is gone. The world is saved there.");

        private void OnReceived(ulong _, byte[] piece)
        {
            if (_ended) return;
            try { _stream.Take(piece); }
            catch (Exception error)
            {
                Debug.LogWarning("MULTIPLAYER unreadable message: " + error);
                End("The host's game sent something this game does not understand.");
            }
        }

        private void End(string why)
        {
            if (_ended) return;
            _ended = true;
            _stream.Close();
            _steps.Clear();
            var error = new IOException(why);
            _joined.TrySetException(error);
            _ = _joined.Task.Exception; // Seen, also when nobody waits.
            foreach (TaskCompletionSource<ActResult> waiting in _asked.Values) waiting.TrySetResult(new ActResult { NoAnswer = true, Message = why });
            foreach (TaskCompletionSource<ModelOffer> waiting in _wished.Values) waiting.TrySetResult(new ModelOffer { Error = why });
            foreach (ComingFile file in _files.Values) file.Done.TrySetCanceled();
            _asked.Clear();
            _wished.Clear();
            _files.Clear();
            Ended?.Invoke(why);
        }

        // ---------------- From the host ----------------

        private void OnMessage(GameMessage kind, byte[] body)
        {
            switch (kind)
            {
                case GameMessage.Refused:
                    End(GameStream.Read<string>(body));
                    return;
                case GameMessage.Welcome:
                    Welcome = GameStream.Read<Welcome>(body);
                    _batches = Welcome.Batches;
                    _repo = WorldRepository.NewCopy(Welcome.PlayerId, _folderOf(Welcome.WorldId));
                    return;
                case GameMessage.World:
                    WorldRepository repo = _repo ?? throw new InvalidDataException("A world came before the welcome.");
                    Task<List<Action>> read = Task.Run(() => GameStream.Read<List<SaveChange>>(body).ConvertAll(repo.Prepare));
                    _steps.Enqueue((read, s => s.BatchTaken()));
                    return;
                case GameMessage.Scene:
                    int version = GameStream.Read<object>(body) is long number ? (int)number : throw new InvalidDataException("No number.");
                    Then(s => s._repo.TakeSceneVersion(version));
                    return;
                case GameMessage.Players:
                    PlayersHere players = GameStream.Read<PlayersHere>(body);
                    Then(s => s.TakePlayers(players));
                    return;
                case GameMessage.Result:
                    NumberedCommand answer = GameStream.Read<NumberedCommand>(body);
                    Then(s => s.TakeResult(answer));
                    return;
                case GameMessage.Notice:
                    WorldNotice notice = GameStream.Read<WorldNotice>(body);
                    Then(s => s.Noticed?.Invoke(notice));
                    return;
                case GameMessage.Motion:
                    Moved?.Invoke(MotionFrame.Read(body)); // At once: where somebody is does not wait for anything.
                    return;
                case GameMessage.Model:
                    ModelOffer offer = GameStream.Read<ModelOffer>(body);
                    if (!_wished.TryGetValue(offer.Key, out TaskCompletionSource<ModelOffer> wish)) return;
                    _wished.Remove(offer.Key);
                    wish.TrySetResult(offer);
                    return;
                case GameMessage.FilePart:
                    TakePart(body);
                    return;
                default: throw new InvalidDataException("Unexpected " + kind);
            }
        }

        private void Then(Action<FriendSession> action) => _steps.Enqueue((null, action));

        private void BatchTaken()
        {
            if (++_batchesTaken == _batches) _joined.TrySetResult(_repo);
        }

        private void TakePlayers(PlayersHere players)
        {
            foreach (string id in new List<string>(_repo.Friends))
            {
                if (players.Ids.Contains(id)) continue;
                _repo.SetPlaying(id, false);
                Left?.Invoke(id);
            }
            foreach (string id in players.Ids)
            {
                if (_repo.Friends.Contains(id)) continue;
                _repo.SetPlaying(id, true);
                if (id != _repo.PlayerId) Came?.Invoke(id);
            }
        }

        private void TakeResult(NumberedCommand answer)
        {
            if (!_asked.TryGetValue(answer.Number, out TaskCompletionSource<ActResult> asked)) return;
            _asked.Remove(answer.Number);
            asked.TrySetResult(answer.Result);
        }

        /// <summary>Call every frame.</summary>
        public void Pump()
        {
            if (_ended) return;
            try { TakeSteps(); }
            catch (Exception error)
            {
                Debug.LogWarning("MULTIPLAYER the copy of the world is broken: " + error);
                End("The copy of the host's world got out of step. Join again.");
                return;
            }
            while (_filesComing < FilesAtOnce && _filesToAsk.Count > 0)
            {
                string sha = _filesToAsk.Dequeue();
                if (!_files.TryGetValue(sha, out ComingFile file) || file.Asked) continue;
                file.Asked = true;
                _filesComing++;
                _stream.Send(GameMessage.WantFile, sha);
            }
            _stream.Pump();
        }

        private void TakeSteps()
        {
            _clock.Restart();
            while (_steps.Count > 0 && !_ended && (!_joined.Task.IsCompleted || _clock.Elapsed.TotalMilliseconds < StepMilliseconds))
            {
                (Task<List<Action>> read, Action<FriendSession> then) = _steps.Peek();
                if (read != null)
                {
                    if (!read.IsCompleted) return;
                    List<Action> steps = read.GetAwaiter().GetResult();
                    while (_stepAt < steps.Count)
                    {
                        steps[_stepAt++]();
                        if (_joined.Task.IsCompleted && _clock.Elapsed.TotalMilliseconds >= StepMilliseconds) return;
                    }
                    _stepAt = 0;
                }
                _steps.Dequeue();
                then(this);
            }
        }

        // ---------------- To the host ----------------

        /// <summary>The copy is shown now: the others may see this player.</summary>
        public void Ready() => _stream.Send(GameMessage.Ready);

        /// <summary>The host does it. The world has changed here too when the result is there.</summary>
        public Task<ActResult> DoAsync(PlayerCommand command)
        {
            if (_ended) return Task.FromResult(new ActResult { NoAnswer = true, Message = "The connection to the host is gone." });
            var asked = new TaskCompletionSource<ActResult>();
            _asked[++_number] = asked;
            _stream.Send(GameMessage.Command, new NumberedCommand { Number = _number, Command = command });
            return asked.Task;
        }

        public void SendMotion(MotionFrame frame)
        {
            if (!_ended) _stream.SendLoose(GameMessage.Motion, frame.Write());
        }

        // ---------------- 3D models ----------------

        /// <summary>Asks for these models at once, so that the host can make the missing ones together.</summary>
        public Dictionary<string, Task<ModelOffer>> WishModels(IEnumerable<string> keys, bool urgent)
        {
            var wishes = new Dictionary<string, Task<ModelOffer>>(StringComparer.Ordinal);
            var wish = new ModelWish { Urgent = urgent };
            foreach (string key in keys)
            {
                if (wishes.ContainsKey(key)) continue;
                if (_ended)
                {
                    wishes[key] = Task.FromResult(new ModelOffer { Key = key, Error = "The connection to the host is gone." });
                    continue;
                }
                bool open = _wished.TryGetValue(key, out TaskCompletionSource<ModelOffer> waiting);
                if (!open) _wished[key] = waiting = new TaskCompletionSource<ModelOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
                wishes[key] = waiting.Task;
                if (!open || urgent) wish.Keys.Add(key);
            }
            if (wish.Keys.Count > 0) _stream.Send(GameMessage.WantModels, wish);
            return wishes;
        }

        public async Task<byte[]> FileAsync(string sha256)
        {
            if (_ended) throw new IOException("The connection to the host is gone.");
            if (!_files.TryGetValue(sha256, out ComingFile file))
            {
                _files[sha256] = file = new ComingFile();
                _filesToAsk.Enqueue(sha256);
            }
            byte[] bytes = await file.Done.Task;
            string found = await Task.Run(() => SceneAppearance.Sha256Hex(bytes));
            return found == sha256 ? bytes : throw new InvalidDataException("A 3D model arrived damaged.");
        }

        private void TakePart(byte[] part)
        {
            (string sha, int size) = FileParts.ReadHead(part);
            if (!_files.TryGetValue(sha, out ComingFile file)) return;
            if (size <= 0 || size > SceneAssetStore.MaxGlbBytes) throw new InvalidDataException("A file is too big.");
            file.Bytes ??= new byte[size];
            int count = part.Length - FileParts.HeadBytes;
            if (file.Filled + count > file.Bytes.Length) throw new InvalidDataException("A file is longer than it said.");
            Buffer.BlockCopy(part, FileParts.HeadBytes, file.Bytes, file.Filled, count);
            file.Filled += count;
            if (file.Filled < file.Bytes.Length) return;
            _files.Remove(sha);
            _filesComing--;
            file.Done.TrySetResult(file.Bytes);
        }

        public void Dispose()
        {
            if (!_ended)
            {
                Ended = null; // The player leaves and knows it.
                End("You left the game.");
            }
            _link.Arrived -= OnArrived;
            _link.Left -= OnLeft;
            _link.Received -= OnReceived;
            _link.Dispose();
        }
    }
}
