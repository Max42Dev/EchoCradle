using EchoCradle.Prompts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Interview
{
    /// <summary>Builds one interview turn from the prompt files <c>interview/*</c>.</summary>
    public static class InterviewPrompt
    {
        /// <summary>Latest messages a turn sends; the caller keeps all of them.</summary>
        private const int RecentMessages = 16;

        public static JArray Tools(InterviewState state, PromptLibrary prompts) =>
            state.ToolDeclarations(prompts.Json<JArray>("interview/turn.tools"));

        public static JArray Messages(InterviewState state, JArray history, PromptLibrary prompts)
        {
            JObject questions = prompts.Json<JObject>("interview/questions");
            JArray missing = state.Missing();
            var recent = new JArray();
            for (int i = System.Math.Max(0, history.Count - RecentMessages); i < history.Count; i++) recent.Add(history[i].DeepClone());
            return prompts.Load("interview/turn").Render(new PromptValues()
                .Set("opening", history.Count == 0 ? (string)questions["opening"] : "")
                .Set("recorded", state.Snapshot().ToString(Formatting.None))
                .Set("missing", missing.ToString(Formatting.None))
                .Set("question", (string)questions[missing.Count == 0 ? "closing" : (string)missing[0]]), recent);
        }
    }
}
