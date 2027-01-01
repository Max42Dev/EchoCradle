using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// In a friend's game: "makes" models by getting them from the host, who has them or makes them. The same
    /// preparation as at the host checks and stores them on this PC, so each comes only once.
    /// </summary>
    public sealed class HostModelGenerator : ISceneAssetGenerator
    {
        private readonly FriendSession _session;
        private readonly Dictionary<string, AppearanceRequest> _waiting = new Dictionary<string, AppearanceRequest>(StringComparer.Ordinal);

        private readonly Func<bool> _playerWaits;

        /// <param name="playerWaits">A loading screen waits for the models.</param>
        public HostModelGenerator(FriendSession session, Func<bool> playerWaits)
        {
            _session = session;
            _playerWaits = playerWaits;
        }

        public async Task GenerateAsync(IReadOnlyList<SceneAssetJob> jobs, Func<SceneAssetOutcome, Task<bool>> onOutcome,
            Action<SceneGraphProgress> onProgress, Func<double> clock, CancellationToken token)
        {
            foreach (SceneAssetJob job in jobs) _waiting[job.Request.Key] = job.Request;
            var gone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                using (token.Register(() => gone.TrySetResult(true)))
                {
                    Dictionary<string, Task<ModelOffer>> offers = _session.WishModels(jobs.Select(j => j.Request.Key), urgent: _playerWaits());
                    List<Task<SceneAssetOutcome>> open = jobs.Select(j => FetchAsync(j, offers[j.Request.Key])).ToList();
                    onProgress(new SceneGraphProgress { WaitingReason = "The host makes the 3D models" });
                    while (open.Count > 0)
                    {
                        Task first = await Task.WhenAny(open.Cast<Task>().Append(gone.Task));
                        token.ThrowIfCancellationRequested();
                        var finished = (Task<SceneAssetOutcome>)first;
                        open.Remove(finished);
                        SceneAssetOutcome outcome = await finished;
                        onProgress(new SceneGraphProgress { Current = outcome.Job, Step = "3D model from the host", CurrentStartedAt = clock() });
                        if (!await onOutcome(outcome)) return;
                    }
                }
            }
            finally
            {
                foreach (SceneAssetJob job in jobs) _waiting.Remove(job.Request.Key);
            }
        }

        private async Task<SceneAssetOutcome> FetchAsync(SceneAssetJob job, Task<ModelOffer> wish)
        {
            try
            {
                ModelOffer offer = await wish;
                if (offer.Error.Length > 0) return new SceneAssetOutcome(job, null, new IOException(offer.Error)); // Nothing a second try here would heal.
                var asset = new GeneratedSceneAsset { ImagePipelineId = offer.ImagePipelineId };
                if (!job.AnimateOnly) asset.Glb = await _session.FileAsync(offer.Model);
                if (job.Animate)
                {
                    if (offer.Animated.Length > 0) asset.AnimatedGlb = await _session.FileAsync(offer.Animated);
                    else asset.AnimationError = new InvalidDataException("The host's model has no movements.");
                }
                return new SceneAssetOutcome(job, asset, null);
            }
            catch (OperationCanceledException) { return new SceneAssetOutcome(job, null, new IOException("The connection to the host is gone.")); }
            catch (Exception error) { return new SceneAssetOutcome(job, null, error); }
        }

        public Task ReleaseAsync(GeneratedSceneAsset asset) => Task.CompletedTask;

        /// <summary>The player waits for these now: the host is told.</summary>
        public Task RaisePriorityAsync(OrchestratorPriority priority, CancellationToken token)
        {
            if (_waiting.Count > 0) _session.WishModels(_waiting.Keys.ToList(), urgent: true);
            return Task.CompletedTask;
        }
    }
}
