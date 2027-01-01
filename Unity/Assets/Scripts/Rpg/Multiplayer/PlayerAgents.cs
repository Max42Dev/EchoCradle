using System.Threading;
using System.Threading.Tasks;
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
        /// <summary>The world's own turn after what the player did. It has its own line to the model: no talk waits for it.</summary>
        public GameplayAgentService World { get; }
        public GodModeAgentService God { get; }
        public SummaryKeeper Summaries { get; }
        public SemaphoreSlim Turn { get; } = new SemaphoreSlim(1, 1);

        private readonly OrchestratorAgentModel _background;

        public PlayerAgents(OrchestratorClient client) : this(client, new OrchestratorAgentModel(client, inBackground: true)) { }

        private PlayerAgents(OrchestratorClient client, OrchestratorAgentModel background)
            : this(new OrchestratorAgentModel(client), background, new SummaryKeeper(new TextShortener(PromptLibrary.Game, client))) =>
            (Client, _background) = (client, background);

        public PlayerAgents(IAgentModel model, IAgentModel background, SummaryKeeper summaries)
        {
            World = new GameplayAgentService(background);
            Story = new GameplayAgentService(model);
            God = new GodModeAgentService(model);
            Summaries = summaries;
        }

        /// <summary>Closes the line for the world's turns; <see cref="Client"/> belongs to who made it.</summary>
        public Task CloseAsync() => _background?.CloseAsync() ?? Task.CompletedTask;
    }
}
