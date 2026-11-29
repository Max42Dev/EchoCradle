using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    /// <summary>
    /// Caller priority of a job. Among ready jobs the orchestrator starts the highest
    /// priority first, then in submission order; running jobs are never interrupted.
    /// </summary>
    public enum OrchestratorPriority
    {
        /// <summary>Speech recognition, speech output, chat and agents the player triggered now.</summary>
        Interactive,
        /// <summary>Work a loading screen is waiting for (assets of the region being entered).</summary>
        Blocking,
        /// <summary>Preparation for areas the player has not entered yet.</summary>
        Background
    }

    internal static class OrchestratorPriorities
    {
        internal static string Wire(OrchestratorPriority priority)
        {
            switch (priority)
            {
                case OrchestratorPriority.Interactive: return "interactive";
                case OrchestratorPriority.Blocking: return "blocking";
                case OrchestratorPriority.Background: return "background";
                default: throw new OrchestratorException("INVALID_SPEC");
            }
        }

        internal static OrchestratorPriority Parse(JToken value)
        {
            switch (OrchestratorWire.Text(value, 16))
            {
                case "interactive": return OrchestratorPriority.Interactive;
                case "blocking": return OrchestratorPriority.Blocking;
                case "background": return OrchestratorPriority.Background;
                default: throw new OrchestratorException("PROTOCOL_ERROR");
            }
        }

        /// <summary>Queued phases (queued, waiting_dependency, waiting_resources) or the state.</summary>
        internal static string Phase(JToken value, string state)
        {
            string phase = OrchestratorWire.Text(value, 32);
            bool queued = phase == "queued" || phase == "waiting_dependency" || phase == "waiting_resources";
            if (state == "queued" ? !queued : phase != state)
                throw new OrchestratorException("PROTOCOL_ERROR");
            return phase;
        }
    }
}
