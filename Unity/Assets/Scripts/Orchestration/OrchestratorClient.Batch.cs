using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    public sealed partial class OrchestratorClient
    {
        private static readonly Regex BatchRef = new Regex("^[A-Za-z0-9_.-]{1,64}$");
        private readonly HashSet<string> _batches = new HashSet<string>();

        /// <summary>
        /// Submit a job graph in one request (all-or-nothing validation on the server).
        /// Refs may only name earlier entries, so a batch is acyclic. The caller polls
        /// <see cref="GetBatchAsync"/>; <see cref="CloseAsync"/> cancels unfinished batches.
        /// </summary>
        public async Task<OrchestratorBatch> SubmitBatchAsync(IReadOnlyList<OrchestratorBatchJob> jobs,
            CancellationToken token = default)
        {
            if (jobs == null || jobs.Count < 1 || jobs.Count > 32) throw new OrchestratorException("INVALID_SPEC");
            var refs = new List<string>();
            var seen = new HashSet<string>();
            var wire = new JArray();
            foreach (OrchestratorBatchJob job in jobs)
            {
                if (job == null || !BatchRef.IsMatch(job.Ref) || Guid.TryParse(job.Ref, out _) || !seen.Add(job.Ref))
                    throw new OrchestratorException("INVALID_SPEC");
                if (job.InputJob != null && !seen.Contains(job.InputJob) || job.InputJob == job.Ref)
                    throw new OrchestratorException("INVALID_SPEC");
                foreach (string dependency in job.DependsOn)
                    if (dependency == job.Ref || !seen.Contains(dependency) &&
                        !(Guid.TryParse(dependency, out Guid id) && id.ToString("D") == dependency))
                        throw new OrchestratorException("INVALID_SPEC");
                refs.Add(job.Ref);
                wire.Add(job.ToWire());
            }
            var body = new JObject { ["jobs"] = wire, ["idempotency_key"] = Guid.NewGuid().ToString("D") };
            OrchestratorWire.Encode(body);
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                JObject data;
                try
                {
                    data = await JsonAsync(HttpMethod.Post, "/v1/batches", body, linked.Token, true).ConfigureAwait(false);
                }
                catch (Exception error) when (!(error is OrchestratorException rejected && AdmissionRejectedBatch(rejected)))
                {
                    // An ambiguous POST may have been admitted: recover it by the same key, then cancel.
                    _ = RecoverAndCancelBatchAsync(body);
                    throw;
                }
                // Track first: an admitted batch is cancelled on close even if its snapshot is bad.
                string admitted = OrchestratorWire.Id(data["batch_id"]);
                lock (_sync) _batches.Add(admitted);
                return new OrchestratorBatch(data, refs);
            }
        }

        private static bool AdmissionRejectedBatch(OrchestratorException error) =>
            error.HttpStatus >= 400 && error.HttpStatus < 500 || error.HttpStatus == 503 && error.Code == "NOT_READY";

        private async Task RecoverAndCancelBatchAsync(JObject body)
        {
            using (var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                try
                {
                    JObject recovered = await JsonAsync(HttpMethod.Post, "/v1/batches", body, cleanup.Token, true)
                        .ConfigureAwait(false);
                    string id = OrchestratorWire.Id(recovered["batch_id"]);
                    await JsonAsync(HttpMethod.Post, "/v1/batches/" + id + "/cancel", null, cleanup.Token, true)
                        .ConfigureAwait(false);
                }
                catch (Exception) { }
            }
        }

        public async Task<OrchestratorBatch> GetBatchAsync(string batchId, CancellationToken token = default)
        {
            OrchestratorWire.Id(new JValue(batchId));
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                var batch = new OrchestratorBatch(await JsonAsync(HttpMethod.Get, "/v1/batches/" + batchId, null,
                    linked.Token, true).ConfigureAwait(false));
                if (batch.BatchId != batchId) throw new OrchestratorException("PROTOCOL_ERROR");
                if (batch.IsTerminal) lock (_sync) _batches.Remove(batchId);
                return batch;
            }
        }

        /// <summary>Cancel every unfinished job of the batch (running ones finish or are killed).</summary>
        public async Task<OrchestratorBatch> CancelBatchAsync(string batchId, CancellationToken token = default)
        {
            OrchestratorWire.Id(new JValue(batchId));
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                var batch = new OrchestratorBatch(await JsonAsync(HttpMethod.Post, "/v1/batches/" + batchId + "/cancel",
                    null, linked.Token, true).ConfigureAwait(false));
                if (batch.BatchId != batchId) throw new OrchestratorException("PROTOCOL_ERROR");
                lock (_sync) _batches.Remove(batchId);
                return batch;
            }
        }

        /// <summary>
        /// Raise every unfinished job of the batch to <paramref name="priority"/> (never lowers;
        /// running jobs keep running). Used when the player starts waiting for background work.
        /// </summary>
        public async Task<OrchestratorBatch> RaiseBatchPriorityAsync(string batchId, OrchestratorPriority priority,
            CancellationToken token = default)
        {
            OrchestratorWire.Id(new JValue(batchId));
            var body = new JObject { ["priority"] = OrchestratorPriorities.Wire(priority) };
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                var batch = new OrchestratorBatch(await JsonAsync(HttpMethod.Post, "/v1/batches/" + batchId + "/priority",
                    body, linked.Token, true).ConfigureAwait(false));
                if (batch.BatchId != batchId) throw new OrchestratorException("PROTOCOL_ERROR");
                return batch;
            }
        }

        /// <summary>
        /// Interactive session signal: while held (renew before it expires), background work never
        /// evicts the interactive models (LLM, TTS, STT). 0 releases. Returns the remaining hold.
        /// </summary>
        public async Task<int> HoldInteractiveAsync(int holdMs, CancellationToken token = default)
        {
            if (holdMs < 0 || holdMs > 600000) throw new OrchestratorException("INVALID_SPEC");
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                JObject data = await JsonAsync(HttpMethod.Post, "/v1/control/interactive-hold",
                    new JObject { ["hold_ms"] = holdMs }, linked.Token, true).ConfigureAwait(false);
                return OrchestratorWire.Integer(data["hold_ms"], 0, 600000);
            }
        }

        /// <summary>Verified output of a succeeded visual batch job (artifact stays until released).</summary>
        public async Task<OrchestratorVisualResult> FetchVisualResultAsync(OrchestratorBatchEntry entry, uint seed,
            CancellationToken token = default)
        {
            if (entry == null || entry.Kind != "image" && entry.Kind != "image_to_3d" && entry.Kind != "animate_3d")
                throw new OrchestratorException("INVALID_SPEC");
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                JObject snapshot = await SnapshotAsync(entry.JobId, linked.Token).ConfigureAwait(false);
                var job = new OrchestratorJob(snapshot);
                if (job.Kind != entry.Kind) throw new OrchestratorException("PROTOCOL_ERROR");
                if (job.State != "succeeded")
                    throw job.Error ?? new OrchestratorException("JOB_FAILED", jobId: job.JobId, phase: "inference");
                if (!(snapshot["result"] is JObject result)) throw new OrchestratorException("PROTOCOL_ERROR");
                try
                {
                    return await DownloadVisualAsync(result, entry.Kind, seed, linked.Token).ConfigureAwait(false);
                }
                catch (OrchestratorException) { throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { throw new OrchestratorException("ARTIFACT_INVALID"); }
            }
        }

        private async Task CancelBatchesQuietlyAsync(CancellationToken token)
        {
            string[] batches;
            lock (_sync) { batches = new string[_batches.Count]; _batches.CopyTo(batches); }
            foreach (string id in batches)
            {
                try
                {
                    await JsonAsync(HttpMethod.Post, "/v1/batches/" + id + "/cancel", null, token, true)
                        .ConfigureAwait(false);
                }
                catch (Exception) { }
            }
        }
    }
}
