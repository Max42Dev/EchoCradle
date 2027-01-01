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

        /// <param name="client">Null while no orchestrator runs: every question then fails.</param>
        public OrchestratorAgentModel(OrchestratorClient client) => _client = client;

        public async Task<string> AskAsync(JArray messages, JArray tools, Func<string, JObject, JObject> tool, int maxTokens,
            float temperature, string conversationId, Action<string> onDelta, CancellationToken token)
        {
            if (_client == null) throw NoAnswerException.NotRunning();
            try
            {
                await _client.ResetSessionAsync(tools, tool, token).ConfigureAwait(false);
                OrchestratorJob job = await _client.TextAsync(messages, maxTokens, temperature, GameplayAgentService.LlmDeadlineMs,
                    onDelta, token, conversationId: conversationId).ConfigureAwait(false);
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
