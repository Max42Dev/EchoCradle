using System;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>The language model behind the orchestrator of this PC.</summary>
    public sealed class OrchestratorAgentModel : IAgentModel
    {
        private readonly OrchestratorClient _client;
        private readonly bool _inBackground;
        private Task<OrchestratorClient> _own;

        /// <param name="client">Null while no orchestrator runs: every question then fails.</param>
        /// <param name="inBackground">For questions no player waits for: they have their own line, and players go first.</param>
        public OrchestratorAgentModel(OrchestratorClient client, bool inBackground = false)
        {
            _client = client;
            _inBackground = inBackground;
        }

        private async Task<OrchestratorClient> LineAsync()
        {
            if (!_inBackground) return _client;
            if (_own == null || _own.IsFaulted || _own.IsCanceled) _own = _client.AnotherAsync();
            return await _own.ConfigureAwait(false);
        }

        /// <summary>Closes the line of its own; the client it was given stays open.</summary>
        public async Task CloseAsync()
        {
            Task<OrchestratorClient> own = _own;
            _own = null;
            if (own == null) return;
            try { await (await own.ConfigureAwait(false)).CloseAsync().ConfigureAwait(false); }
            catch (Exception error) { UnityEngine.Debug.Log("A line to the model was closed already: " + error.Message); }
        }

        public async Task<string> AskAsync(JArray messages, JArray tools, Func<string, JObject, JObject> tool, int maxTokens,
            float temperature, string conversationId, Action<string> onDelta, CancellationToken token)
        {
            if (_client == null) throw NoAnswerException.NotRunning();
            try
            {
                OrchestratorClient line = await LineAsync().ConfigureAwait(false);
                await line.ResetSessionAsync(tools, tool, token).ConfigureAwait(false);
                OrchestratorJob job = await line.TextAsync(messages, maxTokens, temperature, GameplayAgentService.LlmDeadlineMs,
                    onDelta, token, _inBackground ? OrchestratorPriority.Background : OrchestratorPriority.Interactive, conversationId: conversationId).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (job.State != "succeeded") throw job.Error ?? new OrchestratorException("TEXT_FAILED");
                return WorldRepository.SanitizeAssistantProse(job.Text) ?? "";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                UnityEngine.Debug.LogWarning("The model gave no answer: " + error.Message);
                throw NoAnswerException.Because(error);
            }
        }
    }
}
