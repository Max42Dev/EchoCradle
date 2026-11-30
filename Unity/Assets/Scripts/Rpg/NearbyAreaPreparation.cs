using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace EchoCradle.Rpg
{
    /// <summary>One unlocked exit of the region the player is in, and the region behind it.</summary>
    public sealed class NearbyTarget
    {
        public string ExitId { get; }
        /// <summary>Empty for a frontier exit (no region authored behind it yet).</summary>
        public string RegionId { get; }
        public bool IsFrontier => string.IsNullOrEmpty(RegionId);

        public NearbyTarget(string exitId, string regionId)
        {
            ExitId = exitId ?? "";
            RegionId = regionId ?? "";
        }

        public override string ToString() => IsFrontier ? "frontier:" + ExitId : "region:" + RegionId;
    }

    /// <summary>Which exits to prepare, nearest to the player first (exit order breaks ties).</summary>
    public static class NearbyAreaPlanner
    {
        public static List<NearbyTarget> Plan(WorldRepository repo, Vec3Data playerPosition)
        {
            if (repo == null) throw new ArgumentNullException(nameof(repo));
            var targets = new List<NearbyTarget>();
            lock (repo.SyncRoot)
            {
                RegionRecord region = repo.CurrentRegion;
                if (region == null) return targets;
                var exits = new List<(RegionExit exit, int index, float distance)>();
                for (int i = 0; i < region.Exits.Count; i++)
                {
                    RegionExit exit = region.Exits[i];
                    if (exit == null || exit.IsLocked) continue;
                    float dx = (exit.Position?.X ?? 0f) - (playerPosition?.X ?? 0f);
                    float dz = (exit.Position?.Z ?? 0f) - (playerPosition?.Z ?? 0f);
                    exits.Add((exit, i, dx * dx + dz * dz));
                }
                exits.Sort((a, b) => a.distance != b.distance ? a.distance.CompareTo(b.distance) : a.index.CompareTo(b.index));
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach ((RegionExit exit, int _, float _) in exits)
                {
                    bool frontier = string.IsNullOrEmpty(exit.TargetRegionId) || !repo.Regions.ContainsKey(exit.TargetRegionId);
                    if (!frontier && string.Equals(exit.TargetRegionId, region.Id, StringComparison.OrdinalIgnoreCase)) continue;
                    string key = frontier ? "exit:" + exit.ExitId : "region:" + exit.TargetRegionId;
                    if (!seen.Add(key)) continue;
                    targets.Add(new NearbyTarget(exit.ExitId, frontier ? "" : exit.TargetRegionId));
                }
            }
            return targets;
        }
    }

    /// <summary>What the background preparation needs from the game (fakes in tests).</summary>
    public interface INearbyAreaHost
    {
        /// <summary>False while the player is in a conversation or waits for an interactive reply.</summary>
        bool MayStartAuthoring { get; }
        /// <summary>The region the exit of <paramref name="sourceRegionId"/> leads to now, or null (frontier).</summary>
        string ResolveExit(string sourceRegionId, string exitId);
        /// <summary>Authors the frontier region at background priority; stored like a travelled-to region but unvisited.</summary>
        Task<string> AuthorFrontierAsync(string sourceRegionId, string exitId, CancellationToken token);
        /// <summary>Every appearance of the region is stored and decoded (travel needs no loading screen).</summary>
        bool AssetsReady(string regionId);
        /// <summary>Generates/stores/imports the region's appearances at background priority.</summary>
        Task<PreparationResult> PrepareAssetsAsync(string regionId, CancellationToken token);
        /// <summary>Raise the running background asset preparation to blocking priority.</summary>
        Task PromoteAssetsAsync(CancellationToken token);
        Task DelayAsync(TimeSpan delay, CancellationToken token);
    }

    /// <summary>
    /// Prepares the areas behind the current region's unlocked exits in the background while
    /// the player plays, one area at a time: a frontier exit's region is authored first (world
    /// director, background priority), then every area's pictures and 3D models are generated
    /// at background priority into the normal store. Travel takes over running work through
    /// <see cref="ClaimFrontier"/> / <see cref="ClaimAssets"/> (raised to blocking priority), so
    /// nothing is generated twice. Entering another region re-plans: work for areas that are no
    /// longer adjacent is cancelled; stored results are kept. Not thread-affine, but meant to be
    /// driven from Unity's main thread.
    /// </summary>
    public sealed class NearbyAreaPreparation
    {
        public enum WorkKind
        {
            None,
            Author,
            Assets
        }

        private sealed class Work
        {
            public WorkKind Kind;
            public string ExitId = "";
            public string RegionId = "";
            public CancellationTokenSource Cts;
            public Task<string> AuthorTask;
            public Task<PreparationResult> AssetTask;
            /// <summary>Travel took it over: never cancelled by re-planning, not continued by the loop.</summary>
            public bool Claimed;
        }

        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

        private readonly INearbyAreaHost _host;
        private readonly Action<string> _log;
        private readonly object _sync = new object();
        private readonly List<NearbyTarget> _queue = new List<NearbyTarget>();
        private readonly HashSet<string> _failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _handedOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private CancellationTokenSource _lifetime = new CancellationTokenSource();
        private Work _running;
        private Task _loop;
        private int _activeLoop;
        private int _loopCounter;
        private string _source = "";

        public NearbyAreaPreparation(INearbyAreaHost host, Action<string> log = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _log = log ?? (_ => { });
        }

        public string SourceRegionId { get { lock (_sync) return _source; } }
        public WorkKind RunningKind { get { lock (_sync) return _running?.Kind ?? WorkKind.None; } }
        public string RunningExitId { get { lock (_sync) return _running?.ExitId ?? ""; } }
        public string RunningRegionId { get { lock (_sync) return _running?.RegionId ?? ""; } }
        public int QueuedCount { get { lock (_sync) return _queue.Count; } }
        public bool IsIdle { get { lock (_sync) return _running == null && _queue.Count == 0; } }
        public string LastError { get; private set; } = "";
        /// <summary>Areas finished (stored and decoded) during this region visit, for logs and tests.</summary>
        public List<string> Completed { get; } = new List<string>();
        /// <summary>Completes when the current loop has stopped (idle or cancelled).</summary>
        public Task Completion { get { lock (_sync) return _loop ?? Task.CompletedTask; } }

        /// <summary>
        /// The player is in <paramref name="sourceRegionId"/> (entered, or its exits changed).
        /// Running work stays if its area is still a target (or travel claimed it); otherwise it
        /// is cancelled. The queue becomes <paramref name="targets"/> in order.
        /// </summary>
        public void SetTargets(string sourceRegionId, IReadOnlyList<NearbyTarget> targets)
        {
            sourceRegionId = sourceRegionId ?? "";
            CancellationToken start = default;
            int loopId = 0;
            lock (_sync)
            {
                if (!string.Equals(_source, sourceRegionId, StringComparison.OrdinalIgnoreCase))
                {
                    // A new region visit: earlier failures and hand-offs no longer apply.
                    _failed.Clear();
                    _handedOff.Clear();
                    Completed.Clear();
                    LastError = "";
                    _source = sourceRegionId;
                }
                _queue.Clear();
                if (targets != null) _queue.AddRange(targets);
                if (_running != null && !_running.Claimed && !_running.Cts.IsCancellationRequested && !IsWantedLocked(_running))
                {
                    _log("cancel " + Describe(_running) + " (no longer adjacent)");
                    _running.Cts.Cancel();
                }
                // Work being cancelled (still cleaning up) does not count: its target is queued again.
                if (_running != null && !_running.Cts.IsCancellationRequested) _queue.RemoveAll(t => Matches(_running, t));
                if (_queue.Count > 0 && _activeLoop == 0)
                {
                    if (_lifetime.IsCancellationRequested) _lifetime = new CancellationTokenSource();
                    start = _lifetime.Token;
                    loopId = _activeLoop = ++_loopCounter;
                }
            }
            if (loopId == 0) return;
            // Runs on the caller's context (Unity's main thread in the game): the host touches Unity objects.
            Task loop = RunAsync(loopId, start);
            lock (_sync) _loop = loop;
        }

        /// <summary>
        /// Travel through a frontier exit: returns the running authoring of that exit (the caller
        /// awaits it, then prepares the assets itself), or null when it has not started (it is
        /// dropped from the queue; the caller authors at blocking priority).
        /// </summary>
        public Task<string> ClaimFrontier(string exitId)
        {
            lock (_sync)
            {
                // The player is leaving: the rest of this region's queue is re-planned on arrival.
                _queue.Clear();
                _handedOff.Add("exit:" + exitId);
                if (_running != null && _running.Kind == WorkKind.Author &&
                    string.Equals(_running.ExitId, exitId, StringComparison.OrdinalIgnoreCase))
                {
                    _running.Claimed = true;
                    _log("travel takes over " + Describe(_running));
                    return _running.AuthorTask;
                }
                return null;
            }
        }

        /// <summary>
        /// Travel to <paramref name="regionId"/>: returns its running background asset preparation,
        /// raised to blocking priority (the caller shows its progress on the loading screen and
        /// awaits it), or null when it is not running (dropped from the queue; the caller prepares).
        /// </summary>
        public Task<PreparationResult> ClaimAssets(string regionId)
        {
            Task<PreparationResult> task = null;
            lock (_sync)
            {
                _queue.Clear(); // The player is leaving: re-planned on arrival.
                _handedOff.Add("region:" + regionId);
                if (_running != null && _running.Kind == WorkKind.Assets &&
                    string.Equals(_running.RegionId, regionId, StringComparison.OrdinalIgnoreCase))
                {
                    _running.Claimed = true;
                    _log("travel takes over " + Describe(_running) + "; raising it to blocking priority");
                    task = _running.AssetTask;
                }
            }
            if (task != null) _ = PromoteQuietlyAsync();
            return task;
        }

        /// <summary>Travel did not happen after all (Back): background preparation may take the area again.</summary>
        public void ReleaseHandOff(string exitId, string regionId)
        {
            lock (_sync)
            {
                if (!string.IsNullOrEmpty(exitId)) _handedOff.Remove("exit:" + exitId);
                if (!string.IsNullOrEmpty(regionId)) _handedOff.Remove("region:" + regionId);
            }
        }

        /// <summary>Leaving the world (menu, load, quit): cancel everything, keep stored results.</summary>
        public void CancelAll()
        {
            lock (_sync)
            {
                _queue.Clear();
                _running?.Cts.Cancel();
                _running = null; // Its own finally checks identity.
                _lifetime.Cancel();
                _activeLoop = 0; // The cancelled loop exits on its own; a new one may start.
                _source = "";
                _failed.Clear();
                _handedOff.Clear();
            }
        }

        private async Task PromoteQuietlyAsync()
        {
            try { await _host.PromoteAssetsAsync(CancellationToken.None); }
            catch (Exception error) { _log("promote failed: " + error.Message); }
        }

        private async Task RunAsync(int loopId, CancellationToken lifetime)
        {
            try
            {
                await RunLoopAsync(loopId, lifetime);
            }
            finally
            {
                lock (_sync)
                {
                    if (_activeLoop == loopId) _activeLoop = 0;
                }
            }
        }

        private async Task RunLoopAsync(int loopId, CancellationToken lifetime)
        {
            while (!lifetime.IsCancellationRequested)
            {
                NearbyTarget next;
                string source;
                lock (_sync)
                {
                    if (_queue.Count == 0)
                    {
                        // Atomically with the empty check, so SetTargets starts a new loop.
                        if (_activeLoop == loopId) _activeLoop = 0;
                        return;
                    }
                    next = _queue[0];
                    _queue.RemoveAt(0);
                    source = _source;
                }
                try
                {
                    string regionId = next.RegionId;
                    if (next.IsFrontier)
                    {
                        regionId = await AuthorAsync(source, next.ExitId, lifetime);
                        if (regionId == null) continue;
                    }
                    await PrepareAssetsAsync(regionId, lifetime);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception error)
                {
                    // Never let one area stop the others; travel shows the loading screen for it.
                    LastError = error.Message;
                    _log("failed " + next + ": " + error);
                }
            }
        }

        /// <summary>Returns the authored region id, or null when skipped, failed, cancelled or claimed.</summary>
        private async Task<string> AuthorAsync(string source, string exitId, CancellationToken lifetime)
        {
            string resolved = _host.ResolveExit(source, exitId);
            if (resolved != null) return resolved; // Authored meanwhile (travel or a previous run).
            while (true)
            {
                lock (_sync)
                {
                    if (_failed.Contains("exit:" + exitId) || _handedOff.Contains("exit:" + exitId) ||
                        !_source.Equals(source, StringComparison.OrdinalIgnoreCase))
                        return null;
                }
                // The world director shares the LLM with conversations: never start while the player talks.
                if (_host.MayStartAuthoring)
                {
                    // The exit may have been authored (travel), locked or removed while we waited.
                    if (_host.ResolveExit(source, exitId) != null) return null;
                    break;
                }
                await _host.DelayAsync(PollInterval, lifetime);
                lock (_sync)
                {
                    // Re-planned while waiting: only continue if this exit is still wanted next.
                    if (_queue.Exists(t => t.IsFrontier && string.Equals(t.ExitId, exitId, StringComparison.OrdinalIgnoreCase)))
                        return null; // It is queued again (SetTargets): that entry will run instead.
                }
            }
            Work work;
            lock (_sync)
            {
                if (lifetime.IsCancellationRequested) return null;
                work = new Work
                {
                    Kind = WorkKind.Author, ExitId = exitId,
                    Cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime)
                };
                work.AuthorTask = _host.AuthorFrontierAsync(source, exitId, work.Cts.Token);
                _running = work;
            }
            _log("author " + Describe(work));
            try
            {
                string regionId = await work.AuthorTask;
                _log("authored " + Describe(work) + " -> " + regionId);
                lock (_sync)
                {
                    // Travel waits for it and prepares the assets itself.
                    if (work.Claimed || _handedOff.Contains("region:" + regionId)) return null;
                }
                return regionId;
            }
            catch (OperationCanceledException) when (work.Cts.IsCancellationRequested)
            {
                _log("cancelled " + Describe(work));
                return null;
            }
            catch (Exception error)
            {
                lock (_sync) _failed.Add("exit:" + exitId);
                LastError = error.Message;
                _log("author failed " + Describe(work) + ": " + error.Message);
                return null;
            }
            finally
            {
                lock (_sync)
                {
                    if (_running == work) _running = null;
                }
                work.Cts.Dispose();
            }
        }

        private async Task PrepareAssetsAsync(string regionId, CancellationToken lifetime)
        {
            Work work;
            lock (_sync)
            {
                if (string.IsNullOrEmpty(regionId) || _failed.Contains("region:" + regionId) ||
                    _handedOff.Contains("region:" + regionId) || lifetime.IsCancellationRequested)
                    return;
            }
            if (_host.AssetsReady(regionId))
            {
                lock (_sync)
                {
                    if (!Completed.Contains(regionId)) Completed.Add(regionId);
                }
                return;
            }
            lock (_sync)
            {
                work = new Work
                {
                    Kind = WorkKind.Assets, RegionId = regionId,
                    Cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime)
                };
                work.AssetTask = _host.PrepareAssetsAsync(regionId, work.Cts.Token);
                _running = work;
            }
            _log("prepare " + Describe(work));
            try
            {
                PreparationResult result = await work.AssetTask;
                if (result != null && result.Ok)
                {
                    lock (_sync)
                    {
                        if (!Completed.Contains(regionId)) Completed.Add(regionId);
                    }
                    _log("prepared " + Describe(work) + " cached=" + result.Cached + " generated=" + result.Timings.Count +
                         " seconds=" + result.TotalSeconds.ToString("F1"));
                }
                else
                {
                    lock (_sync) _failed.Add("region:" + regionId);
                    LastError = result?.Failure?.Error ?? "preparation failed";
                    _log("prepare failed " + Describe(work) + ": " + LastError);
                }
            }
            catch (OperationCanceledException) when (work.Cts.IsCancellationRequested)
            {
                _log("cancelled " + Describe(work));
            }
            catch (Exception error)
            {
                lock (_sync) _failed.Add("region:" + regionId);
                LastError = error.Message;
                _log("prepare failed " + Describe(work) + ": " + error.Message);
            }
            finally
            {
                lock (_sync)
                {
                    if (_running == work) _running = null;
                }
                work.Cts.Dispose();
            }
        }

        private bool IsWantedLocked(Work work)
        {
            foreach (NearbyTarget target in _queue)
                if (Matches(work, target)) return true;
            return false;
        }

        private static bool Matches(Work work, NearbyTarget target) =>
            work.Kind == WorkKind.Author
                ? target.IsFrontier && string.Equals(target.ExitId, work.ExitId, StringComparison.OrdinalIgnoreCase)
                : string.Equals(target.RegionId, work.RegionId, StringComparison.OrdinalIgnoreCase);

        private static string Describe(Work work) =>
            work.Kind == WorkKind.Author ? "authoring beyond exit " + work.ExitId : "assets of " + work.RegionId;
    }
}
