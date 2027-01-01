using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Submits a region's appearances as one orchestrator job graph: per appearance a
    /// picture job (DreamShaper) and a 3D job that consumes it (<c>input_job</c>; objects
    /// with subject <c>object</c>, characters and creatures with <c>living</c>, the only
    /// models an <c>animate_3d</c> job accepts), at the
    /// generator's priority (blocking for a loading screen, background for nearby areas;
    /// <see cref="RaisePriorityAsync"/> raises unfinished graphs when the player starts waiting).
    /// The orchestrator keeps its models resident and decides what runs side by side; the game's chat/speech stay at interactive priority and go first.
    /// Results are downloaded and verified as each asset finishes. All awaits resume on
    /// the caller's context, so <c>onOutcome</c> (store + trial import) runs on Unity's.
    /// </summary>
    public sealed class OrchestratorSceneAssetGenerator : ISceneAssetGenerator
    {
        private const int ImageDeadlineMs = 10 * 60 * 1000;
        private const int MeshDeadlineMs = 20 * 60 * 1000;
        /// <summary>Rig + five motions + retarget measured ~270 s on the L4; generous for queueing.</summary>
        private const int AnimationDeadlineMs = 30 * 60 * 1000;
        private const int MaxBatchJobs = 32;
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

        private readonly OrchestratorClient _client;
        private readonly string _imagePipelineId;
        private readonly object _sync = new object();
        private readonly HashSet<string> _activeBatches = new HashSet<string>();
        private OrchestratorPriority _priority;

        public OrchestratorPriority Priority
        {
            get { lock (_sync) return _priority; }
        }

        public OrchestratorSceneAssetGenerator(OrchestratorClient client, string imagePipelineId,
            OrchestratorPriority priority = OrchestratorPriority.Blocking)
        {
            _client = client ?? throw new ArgumentNullException(nameof(client));
            _imagePipelineId = imagePipelineId ?? "";
            _priority = priority;
        }

        /// <summary>Objects are static props; characters and creatures are living subjects.</summary>
        public static OrchestratorSubject SubjectOf(AppearanceKind kind) =>
            kind == AppearanceKind.Object ? OrchestratorSubject.Object : OrchestratorSubject.Living;

        private sealed class Pending
        {
            public SceneAssetJob Job;
            public string ImageRef, MeshRef, AnimationRef;
            public GeneratedSceneAsset Asset;
            public bool PictureFetched, MeshFetched, Finished;
        }

        /// <summary>A character's picture shows one whole person with free arms and legs, so its model can be rigged.</summary>
        public static JObject PictureSpec(SceneAssetJob job)
        {
            var spec = new JObject
            {
                ["text"] = job.Request.Prompt, ["negative_prompt"] = job.Request.NegativePrompt,
                ["seed"] = job.Seed, ["deadline_ms"] = ImageDeadlineMs
            };
            if (job.Request.Kind == AppearanceKind.Character) spec["pose"] = "standing";
            return spec;
        }

        public async Task GenerateAsync(IReadOnlyList<SceneAssetJob> jobs, Func<SceneAssetOutcome, Task<bool>> onOutcome,
            Action<SceneGraphProgress> onProgress, Func<double> clock, CancellationToken token)
        {
            if (jobs == null || jobs.Count == 0) return;
            // A batch holds at most 32 jobs: one to three per appearance (picture, 3D model, animation).
            var slice = new List<SceneAssetJob>();
            int size = 0;
            foreach (SceneAssetJob job in jobs)
            {
                if (size + job.GraphJobs > MaxBatchJobs)
                {
                    if (!await GenerateGraphAsync(slice, onOutcome, onProgress, clock, token)) return;
                    slice = new List<SceneAssetJob>();
                    size = 0;
                }
                slice.Add(job);
                size += job.GraphJobs;
            }
            if (slice.Count > 0) await GenerateGraphAsync(slice, onOutcome, onProgress, clock, token);
        }

        private async Task<bool> GenerateGraphAsync(List<SceneAssetJob> jobs, Func<SceneAssetOutcome, Task<bool>> onOutcome,
            Action<SceneGraphProgress> onProgress, Func<double> clock, CancellationToken token)
        {
            var graph = new List<OrchestratorBatchJob>();
            var pending = new List<Pending>();
            OrchestratorPriority priority = Priority;
            var uploads = new List<string>();
            OrchestratorBatch batch;
            try
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    SceneAssetJob job = jobs[i];
                    var item = new Pending { Job = job, Asset = new GeneratedSceneAsset { ImagePipelineId = _imagePipelineId } };
                    pending.Add(item);
                    // Readable in the service log's timeline; the index keeps it unique.
                    string name = WorldRepository.SlugId("asset" + i, job.Request.DisplayName, i + 1);
                    if (job.AnimateOnly)
                    {
                        // The static mesh is stored already: animate an uploaded copy.
                        string uploaded = await _client.UploadModelAsync(job.InputGlb, token);
                        uploads.Add(uploaded);
                        item.AnimationRef = name + "-animation";
                        graph.Add(new OrchestratorBatchJob(item.AnimationRef, "animate_3d", priority, new JObject
                        {
                            ["seed"] = job.Seed, ["deadline_ms"] = AnimationDeadlineMs, ["input_artifact_id"] = uploaded
                        }, task: JobPlan.Tag(PlaceJobs.Motions)));
                        continue;
                    }
                    item.ImageRef = name + "-picture";
                    item.MeshRef = name + "-mesh";
                    bool isThing = job.Request.Kind == AppearanceKind.Object;
                    graph.Add(new OrchestratorBatchJob(item.ImageRef, "image", priority, PictureSpec(job),
                        task: JobPlan.Tag(isThing ? PlaceJobs.ThingPictures : PlaceJobs.BodyPictures)));
                    graph.Add(new OrchestratorBatchJob(item.MeshRef, "image_to_3d", priority, new JObject
                    {
                        ["seed"] = job.Seed, ["deadline_ms"] = MeshDeadlineMs,
                        ["subject"] = OrchestratorSubjects.Wire(SubjectOf(job.Request.Kind))
                    }, inputJob: item.ImageRef, task: JobPlan.Tag(isThing ? PlaceJobs.Things : PlaceJobs.Bodies)));
                    if (!job.Animate) continue;
                    item.AnimationRef = name + "-animation";
                    graph.Add(new OrchestratorBatchJob(item.AnimationRef, "animate_3d", priority, new JObject
                    {
                        ["seed"] = job.Seed, ["deadline_ms"] = AnimationDeadlineMs
                    }, inputJob: item.MeshRef, task: JobPlan.Tag(PlaceJobs.Motions)));
                }
                batch = await _client.SubmitBatchAsync(graph, token);
            }
            finally
            {
                // A submitted job holds its own copy of the input bytes: the uploads are no longer needed.
                foreach (string id in uploads) await ReleaseQuietlyAsync(id);
            }
            var startedAt = new Dictionary<string, double>();
            bool finished = false;
            lock (_sync) _activeBatches.Add(batch.BatchId);
            try
            {
                // Raised while this graph was being submitted: raise it too.
                if (Priority < priority) await RaiseQuietlyAsync(batch.BatchId, Priority, token);
                while (true)
                {
                    var entries = new Dictionary<string, OrchestratorBatchEntry>();
                    foreach (OrchestratorBatchEntry entry in batch.Jobs) entries[entry.Ref] = entry;
                    Report(batch, pending, entries, startedAt, onProgress, clock);
                    foreach (Pending item in pending)
                    {
                        if (item.Finished) continue;
                        SceneAssetOutcome outcome = null;
                        try
                        {
                            outcome = await PollAsync(item, entries, token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception error)
                        {
                            // An unusable or unreadable result belongs to this asset alone (the
                            // preparer classifies it: next seed, wait or stop), never to the graph.
                            outcome = new SceneAssetOutcome(item.Job, item.Asset, error);
                        }
                        if (outcome == null) continue;
                        item.Finished = true;
                        if (!await onOutcome(outcome)) return false;
                    }
                    if (pending.TrueForAll(item => item.Finished))
                    {
                        finished = true;
                        return true;
                    }
                    await Task.Delay(PollInterval, token);
                    batch = await _client.GetBatchAsync(batch.BatchId, token);
                }
            }
            finally
            {
                lock (_sync) _activeBatches.Remove(batch.BatchId);
                if (!finished)
                {
                    try
                    {
                        using (var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                            await _client.CancelBatchAsync(batch.BatchId, cleanup.Token);
                    }
                    catch (Exception) { } // Server TTL and client close also cancel it.
                    foreach (Pending item in pending)
                        if (!item.Finished) await ReleaseAsync(item.Asset);
                }
            }
        }

        /// <summary>Fetches finished steps of one appearance; returns its outcome once nothing more will come.</summary>
        private async Task<SceneAssetOutcome> PollAsync(Pending item, Dictionary<string, OrchestratorBatchEntry> entries,
            CancellationToken token)
        {
            OrchestratorBatchEntry animation = item.AnimationRef != null ? entries[item.AnimationRef] : null;
            if (item.Job.AnimateOnly)
            {
                if (!animation.IsTerminal) return null;
                await FetchAnimationAsync(item, animation, token);
                return new SceneAssetOutcome(item.Job, item.Asset, null);
            }
            OrchestratorBatchEntry picture = entries[item.ImageRef], mesh = entries[item.MeshRef];
            if (picture.State == "succeeded" && !item.PictureFetched)
            {
                // Fetch each result at once: the server keeps artifacts for ten minutes.
                OrchestratorVisualResult png = await _client.FetchVisualResultAsync(picture, item.Job.Seed, token);
                item.Asset.Png = png.Payload;
                item.Asset.ArtifactIds.Add(png.ArtifactId);
                item.Asset.ImageSeconds = await RunSecondsAsync(picture.JobId, token);
                item.PictureFetched = true;
            }
            if (mesh.State == "succeeded" && item.PictureFetched && !item.MeshFetched)
            {
                OrchestratorVisualResult glb = await _client.FetchVisualResultAsync(mesh, item.Job.Seed, token);
                item.Asset.Glb = glb.Payload;
                item.Asset.ArtifactIds.Add(glb.ArtifactId);
                item.Asset.MeshSeconds = await RunSecondsAsync(mesh.JobId, token);
                item.MeshFetched = true;
            }
            if (item.MeshFetched)
            {
                if (animation != null && !animation.IsTerminal) return null;
                if (animation != null) await FetchAnimationAsync(item, animation, token);
                return new SceneAssetOutcome(item.Job, item.Asset, null);
            }
            if (mesh.IsTerminal && mesh.State != "succeeded")
            {
                // A failed picture cancels its mesh (and animation): report the first error.
                OrchestratorBatchEntry cause = picture.IsTerminal && picture.State != "succeeded" ? picture : mesh;
                return new SceneAssetOutcome(item.Job, item.Asset, await JobErrorAsync(cause, token));
            }
            return null;
        }

        /// <summary>The animated model, or the animation step's error (the mesh itself is fine).</summary>
        private async Task FetchAnimationAsync(Pending item, OrchestratorBatchEntry animation, CancellationToken token)
        {
            if (animation.State != "succeeded")
            {
                item.Asset.AnimationError = await JobErrorAsync(animation, token);
                return;
            }
            try
            {
                OrchestratorVisualResult glb = await _client.FetchVisualResultAsync(animation, item.Job.Seed, token);
                item.Asset.AnimatedGlb = glb.Payload;
                item.Asset.ArtifactIds.Add(glb.ArtifactId);
                item.Asset.AnimationSeconds = await RunSecondsAsync(animation.JobId, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { item.Asset.AnimationError = error; }
        }

        private async Task<Exception> JobErrorAsync(OrchestratorBatchEntry entry, CancellationToken token)
        {
            OrchestratorJob failed = await _client.GetJobAsync(entry.JobId, token);
            return failed.Error ?? new OrchestratorException(entry.State == "cancelled" ? "JOB_CANCELLED" : "JOB_FAILED",
                jobId: failed.JobId, phase: "inference");
        }

        private async Task ReleaseQuietlyAsync(string id)
        {
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    await _client.ReleaseArtifactAsync(id, timeout.Token);
            }
            catch (Exception) { } // Artifacts also expire by TTL.
        }

        private async Task<double> RunSecondsAsync(string jobId, CancellationToken token)
        {
            OrchestratorJob job = await _client.GetJobAsync(jobId, token);
            return job.StartedMs.HasValue && job.FinishedMs.HasValue
                ? (job.FinishedMs.Value - job.StartedMs.Value) / 1000.0 : 0;
        }

        private static void Report(OrchestratorBatch batch, List<Pending> pending,
            Dictionary<string, OrchestratorBatchEntry> entries, Dictionary<string, double> startedAt,
            Action<SceneGraphProgress> onProgress, Func<double> clock)
        {
            var progress = new SceneGraphProgress();
            foreach (Pending item in pending)
            {
                foreach ((string reference, string step) in new[]
                         { (item.AnimationRef, "animation"), (item.MeshRef, "3D model"), (item.ImageRef, "picture") })
                {
                    if (reference == null) continue;
                    OrchestratorBatchEntry entry = entries[reference];
                    if (entry.State != "running") continue;
                    if (!startedAt.ContainsKey(reference)) startedAt[reference] = clock();
                    if (progress.Current == null)
                    {
                        progress.Current = item.Job;
                        progress.Step = step;
                        progress.CurrentStartedAt = startedAt[reference];
                    }
                }
            }
            if (progress.Current == null)
            {
                foreach (OrchestratorBatchEntry entry in batch.Jobs)
                {
                    JObject wait = entry.Wait;
                    if (entry.Phase != "waiting_resources" || wait == null) continue;
                    progress.WaitingReason = Describe(wait);
                    break;
                }
            }
            onProgress?.Invoke(progress);
        }

        private static string Describe(JObject wait)
        {
            switch ((string)wait["reason"])
            {
                case "resources":
                    return $"Waiting for free {((string)wait["resource"] ?? "memory").ToUpperInvariant()} " +
                           $"(needs {((double?)wait["required_gib"] ?? 0):F1} GiB, {((double?)wait["available_gib"] ?? 0):F1} GiB free)";
                case "provisioning": return "Waiting for the local AI models to be installed";
                case "model_busy": return "Waiting for the model to finish another task";
                default: return "Waiting for the local AI service";
            }
        }

        public async Task RaisePriorityAsync(OrchestratorPriority priority, CancellationToken token)
        {
            string[] batches;
            lock (_sync)
            {
                if (priority >= _priority) return; // Interactive < Blocking < Background: never lowers.
                _priority = priority;
                batches = new string[_activeBatches.Count];
                _activeBatches.CopyTo(batches);
            }
            foreach (string id in batches) await RaiseQuietlyAsync(id, priority, token);
        }

        private async Task RaiseQuietlyAsync(string batchId, OrchestratorPriority priority, CancellationToken token)
        {
            try
            {
                await _client.RaiseBatchPriorityAsync(batchId, priority, token);
                UnityEngine.Debug.Log("SCENE_ASSET batch " + batchId + " raised to " + priority);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                // An older service without the route, or the batch just finished: it still completes.
                UnityEngine.Debug.LogWarning("SCENE_ASSET could not raise batch priority: " + RegionAssetPreparer.Describe(error));
            }
        }

        public async Task ReleaseAsync(GeneratedSceneAsset asset)
        {
            if (asset == null) return;
            foreach (string id in asset.ArtifactIds)
            {
                try
                {
                    using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                        await _client.ReleaseArtifactAsync(id, timeout.Token);
                }
                catch (Exception) { } // Artifacts also expire by TTL.
            }
            asset.ArtifactIds.Clear();
        }
    }
}
