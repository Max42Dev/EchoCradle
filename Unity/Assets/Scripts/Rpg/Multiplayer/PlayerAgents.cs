using System.Threading;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The language model at work for one player. One thing at a time: the tools the model may call belong to the
    /// question it answers. Every player has their own, so nobody waits for somebody else's talk.
    /// </summary>
    public sealed class PlayerAgents
    {
        /// <summary>Null while no orchestrator runs.</summary>
        public OrchestratorClient Client { get; }
        public GameplayAgentService Story { get; }
        public GodModeAgentService God { get; }
        public SummaryKeeper Summaries { get; }
        public SemaphoreSlim Turn { get; } = new SemaphoreSlim(1, 1);

        public PlayerAgents(OrchestratorClient client)
            : this(new OrchestratorAgentModel(client), new SummaryKeeper(new TextShortener(PromptLibrary.Game, client))) => Client = client;

        public PlayerAgents(IAgentModel model, SummaryKeeper summaries)
        {
            Story = new GameplayAgentService(model);
            God = new GodModeAgentService(model);
            Summaries = summaries;
        }
    }
}
