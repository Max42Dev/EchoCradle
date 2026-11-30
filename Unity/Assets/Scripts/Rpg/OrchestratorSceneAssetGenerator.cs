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
    /// picture job (DreamShaper) and a 3D job that consumes it (<c>input_job</c>), at the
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

        private sealed class Pending
        {
            public SceneAssetJob Job;
            public string ImageRef, MeshRef;
            public GeneratedSceneAsset Asset;
            public bool PictureFetched, Finished;
        }

        public async Task GenerateAsync(IReadOnlyList<SceneAssetJob> jobs, Func<SceneAssetOutcome, Task<bool>> onOutcome,
            Action<SceneGraphProgress> onProgress, Func<double> clock, CancellationToken token)
        {
            if (jobs == null || jobs.Count == 0) return;
            // A batch holds at most 32 jobs: two per appearance.
            for (int offset = 0; offset < jobs.Count; offset += 16)
            {
                var slice = new List<SceneAssetJob>();
                for (int i = offset; i < Math.Min(jobs.Count, offset + 16); i++) slice.Add(jobs[i]);
                if (!await GenerateGraphAsync(slice, onOutcome, onProgress, clock, token)) return;
            }
        }

        private async Task<bool> GenerateGraphAsync(List<SceneAssetJob> jobs, Func<SceneAssetOutcome, Task<bool>> onOutcome,
            Action<SceneGraphProgress> onProgress, Func<double> clock, CancellationToken token)
        {
            var graph = new List<OrchestratorBatchJob>();
            var pending = new List<Pending>();
            OrchestratorPriority priority = Priority;
            for (int i = 0; i < jobs.Count; i++)
            {
                SceneAssetJob job = jobs[i];
                var item = new Pending
                {
                    Job = job, ImageRef = "asset" + i + "-picture", MeshRef = "asset" + i + "-mesh",
                    Asset = new GeneratedSceneAsset { ImagePipelineId = _imagePipelineId }
                };
                pending.Add(item);
                graph.Add(new OrchestratorBatchJob(item.ImageRef, "image", priority, new JObject
                {
                    ["text"] = job.Request.Prompt, ["negative_prompt"] = job.Request.NegativePrompt,
                    ["seed"] = job.Seed, ["deadline_ms"] = ImageDeadlineMs
                }));
                graph.Add(new OrchestratorBatchJob(item.MeshRef, "image_to_3d", priority, new JObject
                {
                    ["seed"] = job.Seed, ["deadline_ms"] = MeshDeadlineMs
                }, inputJob: item.ImageRef));
            }
            OrchestratorBatch batch = await _client.SubmitBatchAsync(graph, token);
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
                        OrchestratorBatchEntry picture = entries[item.ImageRef], mesh = entries[item.MeshRef];
                        SceneAssetOutcome outcome = null;
                        try
                        {
                            if (picture.State == "succeeded" && !item.PictureFetched)
                            {
                                // Fetch the picture at once: the server keeps artifacts for ten minutes.
                                OrchestratorVisualResult png = await _client.FetchVisualResultAsync(picture, item.Job.Seed, token);
                                item.Asset.Png = png.Payload;
                                item.Asset.ArtifactIds.Add(png.ArtifactId);
                                item.Asset.ImageSeconds = await RunSecondsAsync(picture.JobId, token);
                                item.PictureFetched = true;
                            }
                            if (mesh.State == "succeeded" && item.PictureFetched)
                            {
                                OrchestratorVisualResult glb = await _client.FetchVisualResultAsync(mesh, item.Job.Seed, token);
                                item.Asset.Glb = glb.Payload;
                                item.Asset.ArtifactIds.Add(glb.ArtifactId);
                                item.Asset.MeshSeconds = await RunSecondsAsync(mesh.JobId, token);
                                outcome = new SceneAssetOutcome(item.Job, item.Asset, null);
                            }
                            else if (mesh.IsTerminal && mesh.State != "succeeded")
                            {
                                // A failed picture cancels its mesh: report the picture's error then.
                                OrchestratorBatchEntry cause = picture.IsTerminal && picture.State != "succeeded" ? picture : mesh;
                                OrchestratorJob failed = await _client.GetJobAsync(cause.JobId, token);
                                Exception error = failed.Error ?? new OrchestratorException("JOB_FAILED", jobId: failed.JobId,
                                    phase: "inference");
                                outcome = new SceneAssetOutcome(item.Job, item.Asset, error);
                            }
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
                foreach ((string reference, string step) in new[] { (item.MeshRef, "3D model"), (item.ImageRef, "picture") })
                {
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
