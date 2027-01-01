using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>The language model that answers and may call tools of the game on the way.</summary>
    public interface IAgentModel
    {
        /// <summary>The answer; empty when the model only called tools. Fails with <see cref="NoAnswerException"/>.</summary>
        /// <param name="tool">Carries out a tool call (on any thread) and returns what the model is told.</param>
        /// <param name="conversationId">Calls of one conversation reuse what the model already read; null = a single question.</param>
        Task<string> AskAsync(JArray messages, JArray tools, Func<string, JObject, JObject> tool, int maxTokens, float temperature,
            string conversationId, Action<string> onDelta, CancellationToken token);
    }
}
