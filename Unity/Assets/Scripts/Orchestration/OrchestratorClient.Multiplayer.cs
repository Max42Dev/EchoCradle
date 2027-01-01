using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    /// <summary>Games with friends: the orchestrators connect the PCs, encrypted, and share the work.</summary>
    public sealed partial class OrchestratorClient
    {
        public Task<MultiplayerState> MultiplayerAsync(CancellationToken token = default) => LineAsync(HttpMethod.Get, "", null, token);

        /// <param name="port">The port friends connect to.</param>
        /// <param name="gamePort">Where this game waits for the games of friends.</param>
        public Task<MultiplayerState> HostAsync(int port, int gamePort, CancellationToken token = default) =>
            LineAsync(HttpMethod.Post, "/host", new JObject { ["port"] = port, ["game_port"] = gamePort }, token);

        public Task<MultiplayerState> JoinAsync(string invitation, string name, CancellationToken token = default) =>
            LineAsync(HttpMethod.Post, "/join", new JObject { ["invitation"] = invitation, ["name"] = name }, token);

        public Task<MultiplayerState> LeaveAsync(CancellationToken token = default) => LineAsync(HttpMethod.Delete, "", null, token);

        private async Task<MultiplayerState> LineAsync(HttpMethod method, string what, JObject payload, CancellationToken token)
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token, Lifetime))
                return new MultiplayerState(await JsonAsync(method, "/v1/multiplayer" + what, payload, linked.Token, seconds: 30).ConfigureAwait(false));
        }

        /// <summary>A second access to the same service: every client has one talk with tools at a time.</summary>
        public Task<OrchestratorClient> AnotherAsync(CancellationToken token = default) => ConnectAsync(Origin.ToString(), Token, token);
    }
}
