using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    /// <summary>What the orchestrator says about the connection to other PCs.</summary>
    public sealed class MultiplayerState
    {
        public bool IsHost { get; }
        public bool IsGuest { get; }
        /// <summary>Guest: the host's PC answers.</summary>
        public bool Connected { get; }
        /// <summary>Host: the port friends connect to.</summary>
        public int Port { get; }
        /// <summary>Host: proves that somebody was invited.</summary>
        public string Code { get; }
        /// <summary>Host: address in the home network; may be empty.</summary>
        public string HomeAddress { get; }
        /// <summary>Guest: the host's game is behind this port of this PC.</summary>
        public int GamePort { get; }
        public IReadOnlyList<string> Friends { get; }

        internal MultiplayerState(JObject data)
        {
            string role = (string)data["role"];
            IsHost = role == "host";
            IsGuest = role == "guest";
            Connected = (bool?)data["connected"] ?? false;
            Port = (int?)data["port"] ?? 0;
            Code = (string)data["code"] ?? "";
            HomeAddress = (string)data["home_address"] ?? "";
            GamePort = (int?)data["game_port"] ?? 0;
            Friends = (data["friends"] as JArray)?.Select(f => (string)f).ToList() ?? new List<string>();
        }

        /// <summary>What a friend types in to join, with this address of the host.</summary>
        public string Invitation(string address) => address + ":" + Port + "#" + Code;
    }
}
