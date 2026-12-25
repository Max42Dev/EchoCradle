using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Prompts
{
    /// <summary>
    /// Shortens a text to roughly a number of words with the language model (prompt file
    /// <c>text/shorten</c>). If the model is unavailable or gives no usable answer, the start of the
    /// text is returned, cut at a sentence end.
    /// </summary>
    public sealed class TextShortener
    {
        public const string PromptId = "text/shorten";
        public const int DeadlineMs = 120000;

        /// <summary>Texts and answers up to this factor over the target count as short enough.</summary>
        private const double Tolerance = 1.25;
        private const int Attempts = 2;

        /// <summary>One model call that returns <c>{"summary": "..."}</c>.</summary>
        public delegate Task<JObject> ModelCall(JArray messages, JObject schema, int maxTokens, CancellationToken token);

        private readonly PromptLibrary _prompts;
        private readonly ModelCall _model;

        /// <param name="client">Null uses the fallback only.</param>
        /// <param name="priority">Background unless the player is waiting for the result.</param>
        public TextShortener(PromptLibrary prompts, OrchestratorClient client,
            OrchestratorPriority priority = OrchestratorPriority.Background)
            : this(prompts, client == null ? (ModelCall)null : (messages, schema, maxTokens, token) =>
                client.StructuredJsonAsync(messages, schema, maxTokens, 0.3f, DeadlineMs, token, priority,
                    OrchestratorReasoning.Off))
        {
        }

        public TextShortener(PromptLibrary prompts, ModelCall model)
        {
            _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
            _model = model;
        }

        /// <summary>
        /// Returns the text in about <paramref name="targetWords"/> words. A text that is short enough is
        /// returned unchanged without a model call. <c>complete</c> is false when the result is only the
        /// start of the text; do not store that as a summary, try again later instead.
        /// </summary>
        public async Task<(string text, bool complete)> ShortenAsync(string text, int targetWords,
            CancellationToken token = default)
        {
            if (targetWords < 5) throw new ArgumentOutOfRangeException(nameof(targetWords));
            string source = (text ?? "").Trim();
            if (FitsIn(source, targetWords)) return (source, true);

            if (_model != null)
            {
                PromptTemplate prompt = _prompts.Load(PromptId);
                string shortest = source;
                for (int attempt = 0; attempt < Attempts; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        // A result that is still too long is shortened once more.
                        JArray messages = prompt.Render(new PromptValues()
                            .Set("text", shortest)
                            .Set("words", targetWords.ToString(CultureInfo.InvariantCulture)));
                        JObject answer = await _model(messages, Schema(), targetWords * 4 + 64, token).ConfigureAwait(false);
                        string summary = answer?["summary"]?.Type == JTokenType.String
                            ? ((string)answer["summary"]).Trim() : "";
                        if (summary.Length == 0 || CountWords(summary) >= CountWords(shortest)) continue;
                        shortest = summary;
                        if (FitsIn(summary, targetWords)) return (summary, true);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception error)
                    {
                        UnityEngine.Debug.LogWarning("[TextShortener] Attempt failed: " + error.Message);
                    }
                }
                // The target is approximate: a real summary that is somewhat long beats a cut text.
                if (!ReferenceEquals(shortest, source) && FitsIn(shortest, targetWords * 2)) return (shortest, true);
            }
            return (CutAtSentence(source, targetWords), false);
        }

        public static int CountWords(string text) =>
            string.IsNullOrWhiteSpace(text) ? 0 : text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;

        private static bool FitsIn(string text, int words) => CountWords(text) <= words * Tolerance;

        private static JObject Schema() => new JObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JArray("summary"),
            ["properties"] = new JObject { ["summary"] = new JObject { ["type"] = "string", ["minLength"] = 1 } }
        };

        /// <summary>The first sentences that fit; the first words when even one sentence is too long.</summary>
        private static string CutAtSentence(string text, int words)
        {
            int count = 0, end = 0, sentenceEnd = 0;
            for (int i = 0; i < text.Length && count < words; i++)
            {
                bool lastOfWord = !char.IsWhiteSpace(text[i]) && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]));
                if (!lastOfWord) continue;
                count++;
                end = i + 1;
                if (text[i] == '.' || text[i] == '!' || text[i] == '?') sentenceEnd = end;
            }
            return sentenceEnd > 0 ? text.Substring(0, sentenceEnd) : text.Substring(0, end) + "...";
        }
    }
}
