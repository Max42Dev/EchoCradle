using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    public sealed partial class OrchestratorClient
    {
        /// <param name="frame">"panel" or "button": a menu frame whose outside and middle are transparent.</param>
        public Task<OrchestratorVisualResult> GenerateImageAsync(string text, uint seed,
            string negativePrompt = "", int deadlineMs = 600000, CancellationToken token = default,
            OrchestratorPriority priority = OrchestratorPriority.Blocking, string frame = null)
        {
            var spec = new JObject { ["kind"] = "image", ["priority"] = OrchestratorPriorities.Wire(priority),
                ["text"] = text, ["negative_prompt"] = negativePrompt, ["seed"] = seed,
                ["deadline_ms"] = deadlineMs };
            if (frame != null) spec["frame"] = frame;
            return VisualAsync(spec, null, null, token);
        }

        /// <summary>
        /// A static GLB of the picture: an object, or a living subject (only these can be animated).
        /// </summary>
        public Task<OrchestratorVisualResult> Generate3DAsync(byte[] png, uint seed, OrchestratorSubject subject,
            int deadlineMs = 600000, CancellationToken token = default,
            OrchestratorPriority priority = OrchestratorPriority.Blocking) =>
            VisualAsync(new JObject { ["kind"] = "image_to_3d", ["priority"] = OrchestratorPriorities.Wire(priority),
                ["seed"] = seed, ["subject"] = OrchestratorSubjects.Wire(subject), ["deadline_ms"] = deadlineMs },
                png, "image/png", token);

        public Task<OrchestratorVisualResult> Animate3DAsync(byte[] glb, uint seed,
            int deadlineMs = 600000, CancellationToken token = default,
            OrchestratorPriority priority = OrchestratorPriority.Blocking) =>
            VisualAsync(new JObject { ["kind"] = "animate_3d", ["priority"] = OrchestratorPriorities.Wire(priority),
                ["seed"] = seed, ["deadline_ms"] = deadlineMs }, glb, "model/gltf-binary", token);

        /// <summary>
        /// Uploads a validated GLB as a server artifact, e.g. a stored mesh that a batch
        /// <c>animate_3d</c> job consumes via <c>input_artifact_id</c>. Release it when done.
        /// </summary>
        public async Task<string> UploadModelAsync(byte[] glb, CancellationToken token = default)
        {
            byte[] copy = (byte[])(glb ?? throw new ArgumentNullException(nameof(glb))).Clone();
            VisualContainer.Validate(copy, "model/gltf-binary");
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                JObject upload = await JsonAsync(HttpMethod.Post, "/v1/artifacts", null, linked.Token,
                    binary: copy, mediaType: "model/gltf-binary").ConfigureAwait(false);
                return OrchestratorWire.Id(upload["artifact_id"]);
            }
        }

        /// <summary>
        /// Uploads a validated PNG/JPEG for an image part <c>{"type":"image","artifact_id":id}</c>
        /// (<see cref="OrchestratorImages"/>). The service copies message images when it accepts the
        /// job (release the upload afterwards) and consumes images a tool result returns; anything
        /// left expires with the artifact TTL. Text calls upload <c>"data"</c> parts themselves.
        /// </summary>
        public async Task<string> UploadImageAsync(byte[] image, CancellationToken token = default)
        {
            byte[] copy = (byte[])(image ?? throw new ArgumentNullException(nameof(image))).Clone();
            string media = OrchestratorImages.MediaType(copy);
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                JObject upload = await JsonAsync(HttpMethod.Post, "/v1/artifacts", null, linked.Token,
                    binary: copy, mediaType: media).ConfigureAwait(false);
                return OrchestratorWire.Id(upload["artifact_id"]);
            }
        }

        public async Task ReleaseArtifactAsync(string artifactId, CancellationToken token = default)
        {
            OrchestratorWire.Id(new JValue(artifactId));
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
            {
                await JsonAsync(HttpMethod.Get, "/v1/health/live", null, linked.Token, true).ConfigureAwait(false);
                JObject result = await JsonAsync(HttpMethod.Delete, "/v1/artifacts/" + artifactId,
                    null, linked.Token).ConfigureAwait(false);
                if (OrchestratorWire.Id(result["artifact_id"]) != artifactId || (string)result["state"] != "deleted")
                    throw new OrchestratorException("PROTOCOL_ERROR");
            }
        }

        private Task<OrchestratorVisualResult> VisualAsync(JObject spec, byte[] input, string inputMedia,
            CancellationToken token)
        {
            if (inputMedia != null && (input == null || input.Length == 0 || input.Length > VisualContainer.Limit))
                throw new OrchestratorException("ARTIFACT_INVALID");
            // Snapshot before scheduling any worker; later caller mutations cannot alter upload bytes.
            byte[] copy = input == null ? null : (byte[])input.Clone();
            return Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                OrchestratorWire.Integer(spec["deadline_ms"], 1000, 3600000);
                if ((string)spec["kind"] == "image" &&
                    (string.IsNullOrEmpty((string)spec["text"]) || ((string)spec["text"]).Length > 16384 ||
                    spec["negative_prompt"].Type != JTokenType.String || ((string)spec["negative_prompt"]).Length > 16384))
                    throw new OrchestratorException("INVALID_SPEC");
                if (copy != null) VisualContainer.Validate(copy, inputMedia);
                OrchestratorWire.Encode(spec); // Check bounds before allocating server storage.
                using (var operation = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
                {
                    string uploaded = null;
                    try
                    {
                        operation.Token.ThrowIfCancellationRequested();
                        if (copy != null)
                        {
                            JObject upload = await JsonAsync(HttpMethod.Post, "/v1/artifacts", null,
                                operation.Token, binary: copy, mediaType: inputMedia).ConfigureAwait(false);
                            uploaded = OrchestratorWire.Id(upload["artifact_id"]);
                            spec["input_artifact_id"] = uploaded;
                        }
                        JObject result = await RunJobAsync(spec, operation.Token,
                            admittedAsync: () => CleanupVisualUploadAsync(uploaded)).ConfigureAwait(false);
                        return await DownloadVisualAsync(result, (string)spec["kind"], (uint)spec["seed"],
                            operation.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        Lifetime.ThrowIfCancellationRequested();
                        throw new OrchestratorException("DEADLINE_EXCEEDED");
                    }
                    catch (OrchestratorException error)
                    {
                        if (AdmissionRejected(error)) await CleanupVisualUploadAsync(uploaded).ConfigureAwait(false);
                        throw;
                    }
                    catch (Exception)
                    {
                        token.ThrowIfCancellationRequested();
                        Lifetime.ThrowIfCancellationRequested();
                        throw new OrchestratorException("ARTIFACT_INVALID");
                    }
                }
            });
        }

        /// <summary>Download one finished visual job output; verify descriptor, hash, headers and container.</summary>
        internal async Task<OrchestratorVisualResult> DownloadVisualAsync(JObject result, string kind, uint seed,
            CancellationToken token)
        {
            string artifact = OrchestratorWire.Id(result["artifact_id"]);
            string media = kind == "image" ? "image/png" : "model/gltf-binary";
            int length = OrchestratorWire.Integer(result["byte_length"], 1, VisualContainer.Limit);
            string digest = OrchestratorWire.Text(result["sha256"], 64);
            if ((string)result["media_type"] != media || digest.Length != 64 ||
                result["seed"]?.Type != JTokenType.Integer || (long)result["seed"] != seed ||
                result["experimental"]?.Type != JTokenType.Boolean || !(bool)result["experimental"])
                throw new OrchestratorException("ARTIFACT_INVALID");
            foreach (char c in digest)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f'))
                    throw new OrchestratorException("ARTIFACT_INVALID");
            await JsonAsync(HttpMethod.Get, "/v1/health/live", null, token, true).ConfigureAwait(false);
            byte[] bytes;
            using (var download = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                download.CancelAfter(TimeSpan.FromSeconds(30));
                using (HttpResponseMessage response = await ResponseAsync(HttpMethod.Get,
                    "/v1/artifacts/" + artifact, null, download.Token).ConfigureAwait(false))
                using (download.Token.Register(() => response.Dispose()))
                using (Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                {
                    bytes = await ReadBoundedAsync(stream, length, download.Token).ConfigureAwait(false);
                    string actual;
                    using (SHA256 sha = SHA256.Create())
                        actual = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                    if ((int)response.StatusCode != 200 || bytes.Length != length || actual != digest ||
                        Header(response, "X-Content-SHA256") != digest ||
                        response.Content.Headers.ContentType?.ToString() != media ||
                        response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value != length)
                        throw new OrchestratorException("ARTIFACT_INVALID");
                }
            }
            await JsonAsync(HttpMethod.Get, "/v1/health/live", null, token, true).ConfigureAwait(false);
            VisualContainer.Validate(bytes, media);
            token.ThrowIfCancellationRequested();
            return new OrchestratorVisualResult(bytes, artifact, media, digest, seed);
        }

        private async Task CleanupVisualUploadAsync(string id)
        {
            if (id == null) return;
            using (var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                await DeleteArtifactQuietlyAsync(id, cleanup.Token).ConfigureAwait(false);
        }
    }
}