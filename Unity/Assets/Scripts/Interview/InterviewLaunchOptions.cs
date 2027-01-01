using System;
using System.Globalization;
using System.IO;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Interview
{
    /// <summary>Project-relative developer defaults; explicit options work in standalone builds.</summary>
    public sealed class InterviewLaunchOptions
    {
        public bool TextOnly { get; }
        public string Python { get; }
        public string PackageRoot { get; }
        public string ConfigPath { get; }

        /// <summary>Port to look at first for a running service (<c>--orchestrator 127.0.0.1:PORT</c>). When none runs, the game starts its own.</summary>
        public int? OrchestratorPort { get; }

        /// <summary>The command line describes the service to start, so a running one is not used instead.</summary>
        public bool StartsOwnService { get; }

        public InterviewLaunchOptions(JObject config, string projectRoot, string[] arguments)
        {
            TextOnly = Array.IndexOf(arguments, "--text-only") >= 0 || (bool?)config["textOnly"] == true;
            Python = Resolve(projectRoot, Option(arguments, "--orchestrator-python") ?? (string)config["service"]["pythonExecutable"]);
            PackageRoot = Resolve(projectRoot, Option(arguments, "--orchestrator-root") ?? (string)config["service"]["packageRoot"]);
            string path = Option(arguments, "--orchestrator-config") ?? (string)config["service"]["configPath"];
            ConfigPath = string.IsNullOrWhiteSpace(path) ? null : Resolve(projectRoot, path);
            string address = Option(arguments, "--orchestrator");
            OrchestratorPort = address == null ? (int?)null : LoopbackPort(address);
            StartsOwnService = address == null && Array.Exists(arguments, argument =>
                argument == "--orchestrator-python" || argument == "--orchestrator-root" || argument == "--orchestrator-config");
        }

        private static int LoopbackPort(string address)
        {
            string[] parts = address.Split(':');
            if (parts.Length == 2 && (parts[0] == "127.0.0.1" || parts[0] == "localhost") &&
                int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int port) &&
                port >= 1 && port <= 65535)
                return port;
            throw new ArgumentException("--orchestrator needs 127.0.0.1:PORT or localhost:PORT");
        }

        public static string Resolve(string root, string value) =>
            Path.GetFullPath(Path.Combine(root, Environment.ExpandEnvironmentVariables(value)));

        private static string Option(string[] arguments, string name)
        {
            int index = Array.IndexOf(arguments, name);
            if (index < 0) return null;
            if (index + 1 == arguments.Length || arguments[index + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Missing value for " + name);
            return arguments[index + 1];
        }
    }
}