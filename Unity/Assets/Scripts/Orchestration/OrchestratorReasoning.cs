using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    /// <summary>
    /// How much a text call may think before answering. Identical for every model: the
    /// orchestrator catalog maps it to the model's own switch and sampling set; models
    /// without reasoning ignore it. A call that passes no mode (<c>null</c>) gets the model's
    /// catalog default: Low for the Qwen reasoning models, Off for the rest. Thinking is never
    /// part of the returned or streamed text and does not spend <c>maxTokens</c>: a thinking call
    /// gets a per-mode allowance on top (Low 2048, High 8192 tokens) after which the server ends
    /// thinking, so the call's context window must hold prompt, allowance and answer.
    /// </summary>
    public enum OrchestratorReasoning
    {
        /// <summary>Answer directly (lowest latency).</summary>
        Off,
        /// <summary>Brief thinking before the answer.</summary>
        Low,
        /// <summary>Thorough thinking for complex tasks.</summary>
        High
    }

    /// <summary>Wire fields and bounds shared by every text call (mirrors service_protocol.py).</summary>
    internal static class OrchestratorTextOptions
    {
        internal const int MaxTokensLimit = 32768;
        internal const int DeadlineLimitMs = 600000;
        internal const int ContextFloor = 512;
        internal const int ContextCeiling = 1048576;

        internal static bool Valid(int maxTokens, float? temperature, int deadlineMs, int? contextWindow,
            string conversationId) =>
            maxTokens >= 1 && maxTokens <= MaxTokensLimit &&
            (!temperature.HasValue || (!float.IsNaN(temperature.Value) && !float.IsInfinity(temperature.Value) &&
                                       temperature.Value >= 0f && temperature.Value <= 2f)) &&
            deadlineMs >= 1000 && deadlineMs <= DeadlineLimitMs &&
            (!contextWindow.HasValue || (contextWindow.Value >= ContextFloor && contextWindow.Value <= ContextCeiling)) &&
            ValidConversation(conversationId);

        /// <summary>Null (a one-shot) or 1..64 characters of <c>[A-Za-z0-9_.:-]</c>.</summary>
        internal static bool ValidConversation(string conversationId)
        {
            if (conversationId == null) return true;
            if (conversationId.Length < 1 || conversationId.Length > 64) return false;
            foreach (char c in conversationId)
                if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') && !(c >= '0' && c <= '9') &&
                    c != '_' && c != '.' && c != ':' && c != '-')
                    return false;
            return true;
        }

        /// <summary>
        /// Adds the optional fields: no temperature means the model's sampling default for the
        /// reasoning mode (an explicit value overrides it); no reasoning means the model's default
        /// mode (an explicit Off is sent); no context window means the model's configured context.
        /// Above the model's maximum the job fails with CONTEXT_LIMIT. No conversation ID makes the
        /// call a one-shot.
        /// </summary>
        internal static void Apply(JObject spec, float? temperature, OrchestratorReasoning? reasoning, int? contextWindow,
            string conversationId)
        {
            if (temperature.HasValue) spec["temperature"] = temperature.Value;
            if (reasoning.HasValue) spec["reasoning"] = Wire(reasoning.Value);
            if (contextWindow.HasValue) spec["context_window"] = contextWindow.Value;
            if (conversationId != null) spec["conversation_id"] = conversationId;
        }

        internal static string Wire(OrchestratorReasoning reasoning)
        {
            switch (reasoning)
            {
                case OrchestratorReasoning.Off: return "off";
                case OrchestratorReasoning.Low: return "low";
                case OrchestratorReasoning.High: return "high";
                default: throw new OrchestratorException("INVALID_SPEC");
            }
        }
    }
}
