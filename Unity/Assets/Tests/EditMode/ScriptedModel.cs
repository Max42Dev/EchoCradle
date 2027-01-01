using System;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Rpg;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Tests
{
    /// <summary>Stands in for the language model: gives the answer of the test and may call tools.</summary>
    public sealed class ScriptedModel : IAgentModel
    {
        private readonly Func<Func<string, JObject, JObject>, string> _answer;

        public int Calls { get; private set; }

        public ScriptedModel(string answer) : this(_ => answer) { }

        /// <param name="answer">Gets the tools and returns the answer.</param>
        public ScriptedModel(Func<Func<string, JObject, JObject>, string> answer) => _answer = answer;

        /// <summary>A model that is not there.</summary>
        public static ScriptedModel Missing => new ScriptedModel(_ => throw NoAnswerException.NotRunning());

        public Task<string> AskAsync(JArray messages, JArray tools, Func<string, JObject, JObject> tool, int maxTokens, float temperature,
            string conversationId, Action<string> onDelta, CancellationToken token)
        {
            Calls++;
            return Task.Run(() => _answer(tool), token); // On another thread, as the real one.
        }
    }
}
