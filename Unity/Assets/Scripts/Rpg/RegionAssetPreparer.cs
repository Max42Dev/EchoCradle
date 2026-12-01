using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;

namespace EchoCradle.Rpg
{
    /// <summary>Verified bytes from one text → image → mesh generation.</summary>
    public sealed class GeneratedSceneAsset
    {
        public byte[] Glb { get; set; }
        public byte[] Png { get; set; }
        public string ImagePipelineId { get; set; } = "";
        public double ImageSeconds { get; set; }
        public double MeshSeconds { get; set; }
        /// <summary>Characters: the rigged, animated model (null when the animation step failed).</summary>
        public byte[] AnimatedGlb { get; set; }
        public double AnimationSeconds { get; set; }
        /// <summary>Why the animation step failed (the static mesh may still be fine).</summary>
        public Exception AnimationError { get; set; }
        /// <summary>Server artifacts to release once the bytes are stored.</summary>
        public List<string> ArtifactIds { get; } = new List<string>();
    }

    /// <summary>
    /// One appearance to generate with one seed (attempt is 1-based): picture → 3D model, plus
    /// the animation for characters (<see cref="Animate"/>). An animation-only job
    /// (<see cref="InputGlb"/> set) animates an already stored static mesh with an animation seed.
    /// </summary>
    public sealed class SceneAssetJob
    {
        public AppearanceRequest Request { get; }
        public uint Seed { get; }
        public int Attempt { get; }
        public bool Animate { get; }
        /// <summary>Animation-only: the stored static mesh to rig and animate.</summary>
        public byte[] InputGlb { get; }
        public string InputSha256 { get; }
        public bool AnimateOnly => InputGlb != null;
        /// <summary>Orchestrator jobs in this job's graph.</summary>
        public int GraphJobs => AnimateOnly ? 1 : Animate ? 3 : 2;

        public SceneAssetJob(AppearanceRequest request, uint seed, int attempt, bool animate = false)
        {
            Request = request ?? throw new ArgumentNullException(nameof(request));
            Seed = seed;
            Attempt = attempt;
            Animate = animate;
        }

        public SceneAssetJob(AppearanceRequest request, uint seed, int attempt, byte[] inputGlb, string inputSha256)
            : this(request, seed, attempt, true)
        {
            InputGlb = inputGlb ?? throw new ArgumentNullException(nameof(inputGlb));
            InputSha256 = inputSha256 ?? throw new ArgumentNullException(nameof(inputSha256));
        }
    }

    /// <summary>A finished job: verified bytes, or the error that ended it.</summary>
    public sealed class SceneAssetOutcome
    {
        public SceneAssetJob Job { get; }
        public GeneratedSceneAsset Asset { get; }
        public Exception Error { get; }

        public SceneAssetOutcome(SceneAssetJob job, GeneratedSceneAsset asset, Exception error)
        {
            Job = job;
            Asset = asset;
            Error = error;
        }
    }

    /// <summary>What the graph is doing now, for the loading screen.</summary>
    public sealed class SceneGraphProgress
    {
        /// <summary>The job whose step is running (null while everything waits).</summary>
        public SceneAssetJob Current;
        /// <summary>"picture", "3D model" or "animation".</summary>
        public string Step = "";
        /// <summary>Clock value (preparer clock) when <see cref="Current"/>'s step started.</summary>
        public double CurrentStartedAt;
        /// <summary>Non-empty while nothing runs because the orchestrator waits for memory.</summary>
        public string WaitingReason = "";
    }

    public interface ISceneAssetGenerator
    {
        /// <summary>
        /// Generates every job (picture, then 3D model) as one job graph; the orchestrator
        /// decides what runs in parallel. <paramref name="onOutcome"/> runs on the caller's
        /// context once per job as soon as it finishes; returning false stops the graph
        /// (remaining work is cancelled). Throws for problems that prevent the whole graph.
        /// </summary>
        Task GenerateAsync(IReadOnlyList<SceneAssetJob> jobs, Func<SceneAssetOutcome, Task<bool>> onOutcome,
            Action<SceneGraphProgress> onProgress, Func<double> clock, CancellationToken token);

        /// <summary>Best effort; must not throw.</summary>
        Task ReleaseAsync(GeneratedSceneAsset asset);

        /// <summary>
        /// Raise the priority of everything this generator has submitted and not finished, and
        /// of later graphs (never lowers). Best effort: throws only on cancellation.
        /// </summary>
        Task RaisePriorityAsync(OrchestratorPriority priority, CancellationToken token);
    }

    /// <summary>
    /// Appearance keys being generated right now, shared by every preparer of one store, so
    /// the same appearance is never generated twice at the same time (e.g. by the loading
    /// screen and by background preparation of a nearby area). Thread-safe.
    /// </summary>
    public sealed class AppearanceClaims
    {
        public sealed class Claim
        {
            internal Claim(string key, object owner) { Key = key; Owner = owner; }
            public string Key { get; }
            /// <summary>The preparer generating it (so a waiting loading screen can raise its priority).</summary>
            public object Owner { get; }
            internal readonly TaskCompletionSource<bool> Done =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, Claim> _owners = new Dictionary<string, Claim>(StringComparer.Ordinal);

        /// <summary>Claims <paramref name="key"/>, or returns null and the current claim (its task completes when released).</summary>
        public Claim TryClaim(string key, out Task inFlight, object owner = null) => TryClaim(key, owner, out inFlight, out _);

        public Claim TryClaim(string key, object owner, out Task inFlight, out Claim existing)
        {
            lock (_sync)
            {
                if (_owners.TryGetValue(key, out existing))
                {
                    inFlight = existing.Done.Task;
                    return null;
                }
                var claim = new Claim(key, owner);
                _owners[key] = claim;
                inFlight = null;
                return claim;
            }
        }

        /// <summary>Lets go of a claim (idempotent; never releases somebody else's claim of the key).</summary>
        public void Release(Claim claim)
        {
            if (claim == null) return;
            lock (_sync)
            {
                if (_owners.TryGetValue(claim.Key, out Claim owner) && owner == claim) _owners.Remove(claim.Key);
            }
            claim.Done.TrySetResult(true);
        }

        public bool IsClaimed(string key)
        {
            lock (_sync) return key != null && _owners.ContainsKey(key);
        }

        public int Count
        {
            get { lock (_sync) return _owners.Count; }
        }
    }

    /// <summary>How a failed attempt is handled.</summary>
    public enum AttemptFailureKind
    {
        /// <summary>Unusable output (no foreground, broken contract, invalid file): next derived seed.</summary>
        Content,
        /// <summary>Resource refusal (admission, VRAM, busy): wait and retry the same seed.</summary>
        Transient,
        /// <summary>No orchestrator/GPU/deployment, disk full: preparation stops with the reason.</summary>
        Environment
    }

    /// <summary>Live progress for the loading screen. Written by the preparing context only.</summary>
    public sealed class PreparationStatus
    {
        public int UniqueCount;
        public int Cached;
        public int ToGenerate;
        /// <summary>1-based index among the assets being generated (0 = none yet).</summary>
        public int GenerateIndex;
        public int Generated;
        /// <summary>1-based seed attempt for the current asset.</summary>
        public int SeedAttempt;
        public string CurrentName = "";
        public double CurrentStartedAt;
        public double StartedAt;
        /// <summary>"picture" or "3D model" of the current asset.</summary>
        public string CurrentStep = "";
        /// <summary>Non-empty while waiting for resources; the loading screen shows it.</summary>
        public string WaitingReason = "";
        /// <summary>When a refused attempt is retried (0: the orchestrator decides when it starts).</summary>
        public double WaitUntil;
    }

    /// <summary>An environment problem that stops preparation (the game cannot show the region).</summary>
    public sealed class PreparationFailure
    {
        public AppearanceRequest Request { get; }
        public string Error { get; }
        public int Attempts { get; }

        public PreparationFailure(AppearanceRequest request, string error, int attempts)
        {
            Request = request;
            Error = error ?? "";
            Attempts = attempts;
        }
    }

    public sealed class AssetTiming
    {
        public string Key = "";
        public string Name = "";
        public uint Seed;
        public int SeedAttempts;
        public int TransientWaits;
        public double ImageSeconds;
        public double MeshSeconds;
        public double AnimationSeconds;
        public double TotalSeconds;
        public string MeshPipelineId = "";
    }

    public sealed class PreparationResult
    {
        public PreparationFailure Failure { get; set; }
        public bool Ok => Failure == null;
        public List<AssetTiming> Timings { get; } = new List<AssetTiming>();
        public List<string> AttemptLog { get; } = new List<string>();
        public int Cached { get; set; }
        public double TotalSeconds { get; set; }
    }

    /// <summary>
    /// Makes every requested appearance available in the store before a region is shown.
    /// Stored assets are reused (hash-verified). Missing ones are submitted together as one
    /// job graph per round (picture then 3D model per appearance, blocking priority), so the
    /// orchestrator keeps its models loaded and overlaps stages whenever memory allows.
    /// Assets heal themselves deterministically: unusable output retries with the next
    /// derived seed in the next round (key + attempt index, so a world always takes the
    /// same attempts), resource refusals wait and retry. Only environment problems stop
    /// preparation. Output is validated before it is stored; server artifacts are released
    /// after the bytes are saved.
    /// </summary>
    public sealed class RegionAssetPreparer
    {
        public const int MaxSeedAttempts = 4;
        /// <summary>
        /// Animation seeds tried per character. A body the humanoid rig cannot map (a serpent,
        /// a slime) never animates; after these attempts it is shown static instead of blocking.
        /// </summary>
        public const int MaxAnimationAttempts = 2;
        public static readonly double[] TransientWaitSeconds = { 15, 30, 60 };
        public const double MaxTransientWaitSeconds = 30 * 60;

        private readonly SceneAssetStore _store;
        private readonly ISceneAssetGenerator _generator;
        private readonly string _unavailableReason;
        private readonly Func<byte[], uint, SceneMeshProvenance> _validate;
        private readonly Func<double> _clock;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Action<string> _log;
        private readonly Func<AppearanceRequest, byte[], CancellationToken, Task> _accept;
        private readonly Func<AppearanceRequest, byte[], CancellationToken, Task> _acceptAnimated;
        private readonly AppearanceClaims _claims;

        /// <summary>
        /// Characters also need their animated model (rig + clips) before they count as ready.
        /// Off when no real animation pipeline is available: characters are then static.
        /// </summary>
        public bool AnimateCharacters { get; set; }

        /// <summary>Recorded with stored animations.</summary>
        public string AnimationPipelineId { get; set; } = "";

        public bool NeedsAnimation(AppearanceRequest request) =>
            AnimateCharacters && request.Kind == AppearanceKind.Character;

        /// <summary>Animated, or given up after <see cref="MaxAnimationAttempts"/> (shown static).</summary>
        public static bool AnimationSettled(SceneAssetIndexEntry entry) =>
            entry.IsAnimated || entry.AnimationAttempts >= MaxAnimationAttempts;
        private readonly Stopwatch _uptime = Stopwatch.StartNew();

        public PreparationStatus Status { get; private set; } = new PreparationStatus();
        public int GenerationsStarted { get; private set; }
        public double Now => _clock();

        /// <summary>
        /// The player waits for this preparation (loading screen): when it has to wait for an appearance
        /// another (background) preparation is generating, that preparation is raised to blocking priority.
        /// </summary>
        public bool PromoteWhenWaiting { get; set; }

        public RegionAssetPreparer(SceneAssetStore store, ISceneAssetGenerator generator, string unavailableReason,
            Func<byte[], uint, SceneMeshProvenance> validate = null, Func<double> clock = null,
            Func<TimeSpan, CancellationToken, Task> delay = null, Action<string> log = null,
            Func<AppearanceRequest, byte[], CancellationToken, Task> accept = null, AppearanceClaims claims = null,
            Func<AppearanceRequest, byte[], CancellationToken, Task> acceptAnimated = null)
        {
            _acceptAnimated = acceptAnimated;
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _generator = generator;
            _unavailableReason = string.IsNullOrEmpty(unavailableReason) ? "Local 3D generation is unavailable." : unavailableReason;
            _validate = validate ?? ((bytes, seed) => SceneMeshValidator.ValidateStrict(bytes, seed));
            _clock = clock ?? (() => _uptime.Elapsed.TotalSeconds);
            _delay = delay ?? ((span, token) => Task.Delay(span, token));
            _log = log ?? (_ => { });
            _accept = accept;
            _claims = claims;
        }

        /// <summary>
        /// The player now waits for this preparation (travel to an area prepared in the
        /// background): raise its remaining orchestrator jobs to blocking priority.
        /// </summary>
        public Task PromoteAsync(CancellationToken token) =>
            _generator == null ? Task.CompletedTask : _generator.RaisePriorityAsync(OrchestratorPriority.Blocking, token);

        /// <summary>Seed for attempt <paramref name="attempt"/> (1-based); attempt 1 is the request seed.</summary>
        public static uint AttemptSeed(AppearanceRequest request, int attempt)
        {
            if (attempt <= 1) return request.Seed;
            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(Encoding.UTF8.GetBytes("retry|" + request.Key + "|" + attempt + "|" + request.Seed));
            uint value = (uint)(digest[0] | digest[1] << 8 | digest[2] << 16 | digest[3] << 24);
            return value == 0 ? 1u : value;
        }

        /// <summary>Seed of animation attempt <paramref name="attempt"/> (1-based) of a character.</summary>
        public static uint AnimationSeed(AppearanceRequest request, uint meshSeed, int attempt)
        {
            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(Encoding.UTF8.GetBytes("animate|" + request.Key + "|" + attempt + "|" + meshSeed));
            uint value = (uint)(digest[0] | digest[1] << 8 | digest[2] << 16 | digest[3] << 24);
            return value == 0 ? 1u : value;
        }

        public static AttemptFailureKind Classify(Exception error)
        {
            if (error is OrchestratorException remote)
            {
                switch (remote.Code)
                {
                    case "INSUFFICIENT_RESOURCES":
                    case "CONCURRENCY_NOT_SUPPORTED":
                    case "UNLOAD_FAILED":
                    case "NOT_READY":
                    case "QUEUE_FULL":
                    case "RESOURCE_BUSY":
                    case "RESOURCE_EXHAUSTED":
                    case "BUSY":
                    case "RATE_LIMITED":
                        return AttemptFailureKind.Transient;
                    case "TRANSPORT_ERROR":
                    case "CONNECT_FAILED":
                    case "INSTANCE_CHANGED":
                    case "ORCHESTRATOR_STOPPED":
                    case "DEVICE_UNAVAILABLE":
                    case "ASSET_NOT_READY":
                    case "UNSUPPORTED_CAPABILITY":
                    case "INVALID_CONFIG":
                    case "STARTUP_FAILED":
                    case "OWNERSHIP_FAILED":
                    case "INVALID_TOKEN":
                    case "STORAGE_FULL":
                    case "INSUFFICIENT_STORAGE":
                        return AttemptFailureKind.Environment;
                    default:
                        return AttemptFailureKind.Content; // HOST_FAILED, JOB_FAILED, ARTIFACT_INVALID, …
                }
            }
            // Disk full / unwritable store (InvalidDataException is not an IOException).
            if (error is IOException || error is UnauthorizedAccessException) return AttemptFailureKind.Environment;
            return AttemptFailureKind.Content;
        }

        /// <summary>
        /// Throws only <see cref="OperationCanceledException"/>; nothing partial is stored.
        /// Appearances another preparer is generating right now (shared <see cref="AppearanceClaims"/>)
        /// are not generated again: this preparation waits for them and then uses the stored result
        /// (or generates them itself if the other one gave up).
        /// </summary>
        /// <param name="alreadyVerified">Hashes already decoded this session; their files are not re-read.</param>
        public async Task<PreparationResult> PrepareAsync(IReadOnlyList<AppearanceRequest> requests, CancellationToken token,
            Func<string, bool> alreadyVerified = null)
        {
            if (requests == null) throw new ArgumentNullException(nameof(requests));
            var status = new PreparationStatus { UniqueCount = requests.Count, StartedAt = _clock() };
            Status = status;
            var result = new PreparationResult();
            var held = new Dictionary<string, AppearanceClaims.Claim>(StringComparer.Ordinal);
            try
            {
                IReadOnlyList<AppearanceRequest> pending = requests;
                while (true)
                {
                    var deferred = new List<AppearanceRequest>();
                    var others = new List<Task>();
                    await PreparePassAsync(pending, status, result, held, deferred, others, token, alreadyVerified);
                    if (!result.Ok || deferred.Count == 0) break;
                    status.CurrentName = "";
                    status.CurrentStep = "";
                    status.WaitingReason = deferred.Count == 1
                        ? "Waiting for '" + deferred[0].DisplayName + "', already being generated for another area"
                        : "Waiting for " + deferred.Count + " 3D models already being generated for another area";
                    Log(result, "waiting for " + deferred.Count + " appearance(s) generated by another preparation");
                    await WhenAllAsync(others, token);
                    status.WaitingReason = "";
                    pending = deferred;
                }
            }
            finally
            {
                foreach (AppearanceClaims.Claim claim in held.Values) _claims?.Release(claim);
            }
            result.Cached = status.Cached;
            status.CurrentName = "";
            status.CurrentStep = "";
            status.WaitingReason = "";
            result.TotalSeconds = _clock() - status.StartedAt;
            return result;
        }

        /// <summary>The next animation attempt of a stored character, or null when it is animated or given up.</summary>
        private async Task<SceneAssetJob> AnimationJobAsync(AppearanceRequest request, SceneAssetIndexEntry entry,
            CancellationToken token)
        {
            if (!NeedsAnimation(request) || AnimationSettled(entry)) return null;
            string sha = entry.Sha256;
            byte[] glb = await Task.Run(() => _store.ReadVerifiedGlb(sha), token);
            int attempt = entry.AnimationAttempts + 1;
            return new SceneAssetJob(request, AnimationSeed(request, entry.Seed, attempt), attempt, glb, sha);
        }

        private void Release(Dictionary<string, AppearanceClaims.Claim> held, string key)
        {
            if (!held.TryGetValue(key, out AppearanceClaims.Claim claim)) return;
            held.Remove(key);
            _claims?.Release(claim);
        }

        private Task<bool> IntactAsync(string sha, CancellationToken token) => Task.Run(() =>
        {
            try { _store.ReadVerifiedGlb(sha); return true; }
            catch (Exception error) when (error is IOException || error is InvalidDataException) { return false; }
        }, token);

        private static async Task WhenAllAsync(List<Task> tasks, CancellationToken token)
        {
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => cancelled.TrySetResult(true)))
            {
                await Task.WhenAny(Task.WhenAll(tasks), cancelled.Task);
                token.ThrowIfCancellationRequested();
            }
        }

        /// <summary>One pass: reuse stored assets, claim and generate the missing ones, defer those claimed elsewhere.</summary>
        private async Task PreparePassAsync(IReadOnlyList<AppearanceRequest> requests, PreparationStatus status,
            PreparationResult result, Dictionary<string, AppearanceClaims.Claim> held, List<AppearanceRequest> deferred,
            List<Task> others, CancellationToken token, Func<string, bool> alreadyVerified)
        {
            // Stored assets first: verify the file still matches its hash, else regenerate it.
            var missing = new List<AppearanceRequest>();
            foreach (AppearanceRequest request in requests)
            {
                token.ThrowIfCancellationRequested();
                if (_store.TryGet(request.Key, out SceneAssetIndexEntry entry) && entry.Status == SceneAssetIndexEntry.StatusReady)
                {
                    string sha = entry.Sha256;
                    bool intact = (alreadyVerified != null && alreadyVerified(sha)) || await IntactAsync(sha, token);
                    if (intact && NeedsAnimation(request) && entry.IsAnimated &&
                        !(alreadyVerified != null && alreadyVerified(entry.AnimatedSha256)) &&
                        !await IntactAsync(entry.AnimatedSha256, token))
                    {
                        Log(result, "stored animation of " + request.Key + " failed its hash check; animating again");
                        _store.ForgetAnimation(request.Key, sha);
                        _store.TryGet(request.Key, out entry);
                    }
                    if (intact && (!NeedsAnimation(request) || AnimationSettled(entry)))
                    {
                        status.Cached++;
                        continue;
                    }
                    if (intact)
                    {
                        // Static mesh stored, animation still missing: an animation-only job.
                        missing.Add(request);
                        continue;
                    }
                    if (_claims != null && _claims.IsClaimed(request.Key))
                    {
                        // Being regenerated by another preparation right now: wait for it.
                        missing.Add(request);
                        continue;
                    }
                    Log(result, "stored asset " + request.Key + " failed its hash check; regenerating");
                    try { _store.Forget(request.Key); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    {
                        result.Failure = new PreparationFailure(request, "Cannot write the 3D asset folder: " + error.Message, 0);
                        return;
                    }
                }
                missing.Add(request);
            }

            // Claim what nobody else is generating; wait for the rest instead of generating it twice.
            var mine = new List<AppearanceRequest>();
            foreach (AppearanceRequest request in missing)
            {
                if (held.ContainsKey(request.Key))
                {
                    mine.Add(request);
                    continue;
                }
                if (_claims != null)
                {
                    AppearanceClaims.Claim claim = _claims.TryClaim(request.Key, this, out Task inFlight,
                        out AppearanceClaims.Claim existing);
                    if (claim == null)
                    {
                        deferred.Add(request);
                        others.Add(inFlight);
                        if (PromoteWhenWaiting && existing?.Owner is RegionAssetPreparer owner && owner != this)
                        {
                            Log(result, "'" + request.DisplayName + "' is being generated by another preparation; raising it to blocking priority");
                            try { await owner.PromoteAsync(token); }
                            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                            catch (Exception error) { Log(result, "raise failed: " + Describe(error)); }
                        }
                        continue;
                    }
                    held[request.Key] = claim;
                }
                mine.Add(request);
            }
            missing = mine;
            status.ToGenerate += missing.Count;

            if (missing.Count > 0 && _generator == null)
            {
                result.Failure = new PreparationFailure(missing[0], _unavailableReason, 0);
                return;
            }

            var attempts = new Dictionary<string, AttemptState>();
            var queue = new List<SceneAssetJob>();
            foreach (AppearanceRequest request in missing)
            {
                bool stored = _store.TryGet(request.Key, out SceneAssetIndexEntry entry);
                if (stored && entry.Status == SceneAssetIndexEntry.StatusReady)
                {
                    // Only the animation is missing (or was generated for another area that gave up).
                    SceneAssetJob animateOnly;
                    try { animateOnly = await AnimationJobAsync(request, entry, token); }
                    catch (Exception error) when (error is IOException || error is InvalidDataException)
                    {
                        result.Failure = new PreparationFailure(request, "Stored 3D model unreadable: " + error.Message, 0);
                        return;
                    }
                    if (animateOnly == null)
                    {
                        status.Cached++;
                        status.ToGenerate--;
                        Release(held, request.Key);
                        continue;
                    }
                    attempts[request.Key] = new AttemptState { First = 1 };
                    queue.Add(animateOnly);
                    continue;
                }
                // Continue after seeds that already produced unusable output (also across Retry and
                // restarts), so the sequence stays deterministic without replaying known failures.
                int first = stored && entry.Status == SceneAssetIndexEntry.StatusFailed ? entry.Attempts + 1 : 1;
                attempts[request.Key] = new AttemptState { First = first };
                queue.Add(new SceneAssetJob(request, AttemptSeed(request, first), first, NeedsAnimation(request)));
            }

            while (queue.Count > 0 && result.Failure == null)
            {
                token.ThrowIfCancellationRequested();
                List<SceneAssetJob> round = queue;
                queue = new List<SceneAssetJob>();
                double roundWait = 0;
                string waitReason = "";
                double roundStarted = _clock();
                foreach (SceneAssetJob job in round)
                {
                    GenerationsStarted++;
                    Log(result, $"{(job.AnimateOnly ? "animate" : job.Animate ? "generate+animate" : "generate")} '{job.Request.DisplayName}' key={job.Request.Key} attempt={job.Attempt} seed={job.Seed}");
                }
                var done = new HashSet<SceneAssetJob>();

                // An appearance is complete: stored (and animated, or given up), so waiting preparations may use it.
                void Complete(SceneAssetJob job, AssetTiming timing)
                {
                    AttemptState state = attempts[job.Request.Key];
                    if (timing != null)
                    {
                        timing.SeedAttempts = job.Attempt;
                        timing.TransientWaits = state.Waits;
                        timing.TotalSeconds = _clock() - roundStarted;
                        result.Timings.Add(timing);
                    }
                    status.Generated++;
                    status.GenerateIndex = Math.Min(status.Generated + 1, status.ToGenerate);
                    Release(held, job.Request.Key);
                }

                // Transient refusal: wait and retry the same job. False when the wait budget is spent.
                bool WaitAndRetry(SceneAssetJob job, string described)
                {
                    AttemptState state = attempts[job.Request.Key];
                    double wait = TransientWaitSeconds[Math.Min(state.Waits, TransientWaitSeconds.Length - 1)];
                    if (state.Waited + wait > MaxTransientWaitSeconds)
                    {
                        result.Failure = new PreparationFailure(job.Request,
                            "Resources stayed unavailable for " + (int)(state.Waited / 60) + " min: " + described, job.Attempt);
                        return false;
                    }
                    state.Waits++;
                    state.Waited += wait;
                    roundWait = Math.Max(roundWait, wait);
                    waitReason = "Waiting for GPU/RAM (" + described + ")";
                    queue.Add(job); // Same seed: a refusal says nothing about the output.
                    return true;
                }

                async Task<bool> OnOutcome(SceneAssetOutcome outcome)
                {
                    SceneAssetJob job = outcome.Job;
                    done.Add(job);
                    AttemptState state = attempts[job.Request.Key];
                    if (job.AnimateOnly)
                    {
                        try
                        {
                            return await OnAnimationAsync(job, outcome.Asset, outcome.Error, job.InputGlb, job.InputSha256, null);
                        }
                        finally
                        {
                            if (outcome.Asset != null)
                            {
                                try { await _generator.ReleaseAsync(outcome.Asset); }
                                catch (Exception) { }
                            }
                        }
                    }
                    (AssetTiming timing, Exception error) = await AcceptAsync(job, outcome, token);
                    if (timing != null)
                    {
                        Log(result, $"stored '{job.Request.DisplayName}' attempt={job.Attempt} seed={job.Seed} mesh={timing.MeshPipelineId} " +
                                    $"image={timing.ImageSeconds:F1}s mesh={timing.MeshSeconds:F1}s");
                        if (!job.Animate)
                        {
                            Complete(job, timing);
                            return true;
                        }
                        // The graph's animation step ran on this mesh: accept it, or retry the animation alone.
                        byte[] mesh = outcome.Asset.Glb;
                        return await OnAnimationAsync(job, outcome.Asset, null, mesh, SceneAppearance.Sha256Hex(mesh), timing);
                    }
                    string described = Describe(error);
                    AttemptFailureKind kind = Classify(error);
                    Log(result, $"failed '{job.Request.DisplayName}' attempt={job.Attempt} seed={job.Seed} kind={kind}: {described}");
                    if (kind == AttemptFailureKind.Environment)
                    {
                        result.Failure = new PreparationFailure(job.Request, described, job.Attempt);
                        return false;
                    }
                    if (kind == AttemptFailureKind.Content)
                    {
                        // Persisted so the next seed is used after Retry or a restart.
                        try { _store.RecordFailure(job.Request, "attempt " + job.Attempt + " seed " + job.Seed + ": " + described); }
                        catch (Exception storeError) when (storeError is IOException || storeError is UnauthorizedAccessException)
                        {
                            result.Failure = new PreparationFailure(job.Request, "Cannot write the 3D asset folder: " + storeError.Message, job.Attempt);
                            return false;
                        }
                        state.LastContentError = described;
                        int next = job.Attempt + 1;
                        if (next >= state.First + MaxSeedAttempts)
                        {
                            result.Failure = new PreparationFailure(job.Request,
                                "The 3D worker produced no usable model on " + MaxSeedAttempts +
                                " further seeds (Retry continues with new seeds); last error: " + described, MaxSeedAttempts);
                            return false;
                        }
                        queue.Add(new SceneAssetJob(job.Request, AttemptSeed(job.Request, next), next, job.Animate));
                        return true;
                    }
                    return WaitAndRetry(job, described);
                }

                // The animation step of a character finished (or failed) on the stored mesh staticSha.
                async Task<bool> OnAnimationAsync(SceneAssetJob job, GeneratedSceneAsset asset, Exception error,
                    byte[] staticGlb, string staticSha, AssetTiming timing)
                {
                    error = error ?? asset?.AnimationError;
                    if (error == null)
                    {
                        try
                        {
                            byte[] animated = asset?.AnimatedGlb ?? throw new InvalidDataException("Generator returned no animated model.");
                            if (_acceptAnimated != null) await _acceptAnimated(job.Request, animated, token);
                            double seconds = asset.AnimationSeconds;
                            bool stored = await Task.Run(() => _store.StoreAnimation(job.Request.Key, staticSha, animated,
                                AnimationPipelineId, Math.Round(seconds, 1)), token);
                            if (!stored) throw new InvalidDataException("The stored mesh changed while it was animated.");
                            if (timing != null) timing.AnimationSeconds = seconds;
                            Log(result, $"animated '{job.Request.DisplayName}' animation={seconds:F1}s");
                            Complete(job, timing);
                            return true;
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception accepted)
                        {
                            error = accepted;
                        }
                    }
                    string described = Describe(error);
                    AttemptFailureKind kind = Classify(error);
                    Log(result, $"animation failed '{job.Request.DisplayName}' kind={kind}: {described}");
                    if (kind == AttemptFailureKind.Environment)
                    {
                        result.Failure = new PreparationFailure(job.Request, described, job.Attempt);
                        return false;
                    }
                    if (kind == AttemptFailureKind.Transient)
                    {
                        SceneAssetJob retry = job.AnimateOnly ? job : new SceneAssetJob(job.Request,
                            AnimationSeed(job.Request, job.Seed, 1), 1, staticGlb, staticSha);
                        return WaitAndRetry(retry, described);
                    }
                    int tried = await Task.Run(() => _store.RecordAnimationFailure(job.Request.Key, staticSha, described), token);
                    if (tried >= MaxAnimationAttempts)
                    {
                        // A body the humanoid rig cannot map: show it static rather than never loading.
                        Log(result, $"'{job.Request.DisplayName}' stays static after {tried} animation attempts: {described}");
                        Complete(job, timing);
                        return true;
                    }
                    uint meshSeed = _store.TryGet(job.Request.Key, out SceneAssetIndexEntry row) ? row.Seed : job.Seed;
                    queue.Add(new SceneAssetJob(job.Request, AnimationSeed(job.Request, meshSeed, tried + 1), tried + 1,
                        staticGlb, staticSha));
                    return true;
                }

                void OnProgress(SceneGraphProgress progress)
                {
                    SceneAssetJob current = progress.Current;
                    if (current != null)
                    {
                        status.CurrentName = string.IsNullOrWhiteSpace(current.Request.DisplayName)
                            ? current.Request.Prompt : current.Request.DisplayName;
                        status.CurrentStep = progress.Step ?? "";
                        status.CurrentStartedAt = progress.CurrentStartedAt;
                        status.SeedAttempt = current.Attempt;
                    }
                    status.GenerateIndex = Math.Min(status.Generated + 1, status.ToGenerate);
                    status.WaitingReason = progress.WaitingReason ?? "";
                    status.WaitUntil = 0;
                }

                try
                {
                    await _generator.GenerateAsync(round, OnOutcome, OnProgress, _clock, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception error)
                {
                    // The graph itself could not run (submission refused, service gone...).
                    string described = Describe(error);
                    AttemptFailureKind kind = Classify(error);
                    SceneAssetJob first = round.Find(job => !done.Contains(job)) ?? round[0];
                    Log(result, $"graph failed kind={kind}: {described}");
                    if (kind != AttemptFailureKind.Transient)
                    {
                        result.Failure = result.Failure ?? new PreparationFailure(first.Request, described, first.Attempt);
                        break;
                    }
                    AttemptState state = attempts[first.Request.Key];
                    double wait = TransientWaitSeconds[Math.Min(state.Waits, TransientWaitSeconds.Length - 1)];
                    if (state.Waited + wait > MaxTransientWaitSeconds)
                    {
                        result.Failure = new PreparationFailure(first.Request,
                            "Resources stayed unavailable for " + (int)(state.Waited / 60) + " min: " + described, first.Attempt);
                        break;
                    }
                    state.Waits++;
                    state.Waited += wait;
                    roundWait = Math.Max(roundWait, wait);
                    waitReason = "Waiting for GPU/RAM (" + described + ")";
                    foreach (SceneAssetJob job in round)
                        if (!done.Contains(job) && !queue.Contains(job)) queue.Add(job);
                }
                if (result.Failure == null && queue.Count > 0 && roundWait > 0)
                {
                    status.WaitingReason = waitReason;
                    status.WaitUntil = _clock() + roundWait;
                    await _delay(TimeSpan.FromSeconds(roundWait), token);
                }
            }
        }

        private sealed class AttemptState
        {
            public int First;
            public int Waits;
            public double Waited;
            public string LastContentError = "";
        }

        /// <summary>Validate, trial-import and store one finished job; always releases its artifacts.</summary>
        private async Task<(AssetTiming, Exception)> AcceptAsync(SceneAssetJob job, SceneAssetOutcome outcome,
            CancellationToken token)
        {
            GeneratedSceneAsset generated = outcome.Asset;
            try
            {
                if (outcome.Error != null) return (null, outcome.Error);
                if (generated?.Glb == null) throw new InvalidDataException("Generator returned no mesh.");
                GeneratedSceneAsset g = generated;
                AppearanceRequest request = job.Request;
                uint seed = job.Seed;
                SceneMeshProvenance provenance = await Task.Run(() => _validate(g.Glb, seed), token);
                // Trial import on the caller's (Unity main) context: unusable meshes heal with the next seed.
                if (_accept != null) await _accept(request, g.Glb, token);
                string pipeline = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    _store.StoreReady(new SceneAssetIndexEntry
                    {
                        Key = request.Key,
                        Kind = request.Kind.ToString(),
                        Prompt = request.Prompt,
                        NegativePrompt = request.NegativePrompt,
                        Seed = seed,
                        ImagePipelineId = g.ImagePipelineId ?? "",
                        MeshPipelineId = provenance.PipelineId,
                        Backend = provenance.Backend,
                        ModelRevision = provenance.ModelRevision,
                        ImageSeconds = Math.Round(g.ImageSeconds, 1),
                        MeshSeconds = Math.Round(g.MeshSeconds, 1)
                    }, g.Glb, g.Png);
                    return provenance.PipelineId;
                }, token);
                return (new AssetTiming
                {
                    Key = request.Key,
                    Name = request.DisplayName,
                    Seed = seed,
                    ImageSeconds = g.ImageSeconds,
                    MeshSeconds = g.MeshSeconds,
                    MeshPipelineId = pipeline
                }, null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error)
            {
                return (null, error);
            }
            finally
            {
                if (generated != null)
                {
                    try { await _generator.ReleaseAsync(generated); }
                    catch (Exception) { }
                }
            }
        }

        private void Log(PreparationResult result, string line)
        {
            result.AttemptLog.Add(line);
            try { _log(line); }
            catch (Exception) { }
        }

        public static string Describe(Exception error)
        {
            if (error == null) return "";
            if (error is OrchestratorException remote)
            {
                string details = remote.Details.Count > 0 ? " " + remote.Details.ToString(Newtonsoft.Json.Formatting.None) : "";
                return remote.Code + (remote.Phase != null ? " (" + remote.Phase + ")" : "") + details;
            }
            return error.GetType().Name + ": " + error.Message;
        }
    }
}
