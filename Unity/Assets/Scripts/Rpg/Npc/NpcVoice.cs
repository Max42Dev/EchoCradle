using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>What NPCs say without being asked. The language model writes it; nothing is stored here.</summary>
    public sealed class NpcVoice
    {
        private const int DeadlineMs = 30000;

        private readonly PromptLibrary _prompts;
        private readonly OrchestratorClient _client;

        public NpcVoice(PromptLibrary prompts, OrchestratorClient client)
        {
            _prompts = prompts;
            _client = client;
        }

        /// <summary>The first words to the player; empty when the model gave none.</summary>
        public async Task<string> ApproachAsync(WorldRepository repo, string npcId, string memories, string sees, CancellationToken token)
        {
            var store = new GameStore(repo);
            JArray messages = _prompts.Load("npc/approach").Render(store.Values(PromptAudience.PlayerFacing, npcId)
                .Set("npc.memories", memories).Set("npc.sees", sees), store.ConversationHistory(npcId));
            string text = await _client.PlainTextAsync(messages, 160, 0.7f, DeadlineMs, token, reasoning: OrchestratorReasoning.Off);
            return WorldRepository.SanitizeAssistantProse(text) ?? "";
        }

        /// <summary>A few lines between two NPCs, in turns; the first is by <paramref name="npcId"/>.</summary>
        public async Task<List<string>> ChatAsync(WorldRepository repo, string npcId, string otherId, string memories, CancellationToken token)
        {
            var store = new GameStore(repo);
            PromptValues values = store.Values(PromptAudience.PlayerFacing, npcId).Set("npc.memories", memories);
            PromptValues other = store.Values(PromptAudience.PlayerFacing, otherId);
            foreach (string name in new[] { "name", "role", "mood", "personality", "goals" })
                values.Set("other." + name, () => other.TryGet("self." + name, out string value) ? value : "");
            JObject answer = await _client.StructuredJsonAsync(_prompts.Load("npc/chat").Render(values), _prompts.Json<JObject>("npc/chat.schema"),
                400, 0.8f, DeadlineMs, token, OrchestratorPriority.Background, OrchestratorReasoning.Off);
            return ((answer["lines"] as JArray)?.Select(l => WorldRepository.SanitizeAssistantProse((string)l)) ?? Enumerable.Empty<string>())
                .Where(l => !string.IsNullOrWhiteSpace(l)).Take(4).ToList();
        }
    }
}
