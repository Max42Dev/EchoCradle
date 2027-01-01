using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    public sealed partial class OrchestratorClient
    {
        /// <summary>
        /// Asks the small, fast decision model one question with named options (under 0.1 s, never waits for
        /// the language model). Returns how likely each option is, in the order the options were given.
        /// </summary>
        /// <param name="options">Name and a short description of each option; 2 to 32, no name twice.</param>
        public async Task<double[]> DecideAsync(string situation, string question,
            IReadOnlyList<KeyValuePair<string, string>> options, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(situation) || string.IsNullOrWhiteSpace(question) || options == null || options.Count < 2 || options.Count > 32)
                throw new OrchestratorException("INVALID_SPEC");
            var named = new JObject();
            foreach (KeyValuePair<string, string> option in options)
            {
                if (string.IsNullOrWhiteSpace(option.Key) || named.ContainsKey(option.Key)) throw new OrchestratorException("INVALID_SPEC");
                named[option.Key] = option.Value;
            }
            var payload = new JObject
            {
                ["situation"] = situation,
                ["questions"] = new JObject { ["next"] = new JObject { ["type"] = "choice", ["question"] = question, ["options"] = named } }
            };
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime))
            {
                JObject data = await JsonAsync(HttpMethod.Post, "/v1/decide", payload, linked.Token, true).ConfigureAwait(false);
                if (!(data.SelectToken("answers.next.probabilities") is JObject shares) || shares.Count != options.Count)
                    throw new OrchestratorException("PROTOCOL_ERROR");
                var result = new double[options.Count];
                for (int i = 0; i < result.Length; i++)
                {
                    JToken share = shares[options[i].Key];
                    if (share == null || share.Type != JTokenType.Float && share.Type != JTokenType.Integer) throw new OrchestratorException("PROTOCOL_ERROR");
                    result[i] = (double)share;
                    if (!(result[i] >= 0 && result[i] <= 1.0001)) throw new OrchestratorException("PROTOCOL_ERROR");
                }
                return result;
            }
        }
    }
}
