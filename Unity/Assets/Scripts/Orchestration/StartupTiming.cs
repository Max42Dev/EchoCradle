using System;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Orchestration
{
    /// <summary>
    /// Startup timeline lines in Player.log, prefixed "TIMING". The Unity side stamps its own
    /// milestones; the orchestrator's milestones arrive in its capabilities snapshot
    /// ("startup.timeline") and are logged here once each, so one log shows both sides.
    /// </summary>
    public static class StartupTiming
    {
        private static int _serviceEventsLogged;

        public static void Mark(string name, string details = null)
        {
            var line = new StringBuilder("TIMING ")
                .Append(name)
                .Append(" t=")
                .Append(Time.realtimeSinceStartupAsDouble.ToString("F2"))
                .Append('s');
            if (!string.IsNullOrEmpty(details)) line.Append(' ').Append(details);
            Debug.Log(line.ToString());
        }

        /// <summary>Logs timeline entries the service recorded since the last call.</summary>
        public static void LogServiceTimeline(JObject capabilities)
        {
            if (capabilities?["startup"]?["timeline"] is not JArray timeline) return;
            for (int i = _serviceEventsLogged; i < timeline.Count; i++)
            {
                if (timeline[i] is not JObject entry) continue;
                string name = (string)entry["event"] ?? "?";
                double serviceSeconds = entry["t"]?.Value<double>() ?? 0;
                entry.Remove("event");
                entry.Remove("t");
                Mark("service " + name, "service_t=" + serviceSeconds.ToString("F3") + " " + entry.ToString(Newtonsoft.Json.Formatting.None));
            }
            _serviceEventsLogged = timeline.Count;
        }
    }
}
