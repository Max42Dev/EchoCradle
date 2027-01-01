using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    /// <summary>
    /// One node of a job graph. <see cref="Fields"/> are the kind's ordinary job fields
    /// (text, seed, negative_prompt, messages, deadline_ms...). <see cref="InputJob"/>
    /// names an earlier ref whose output becomes this job's input (image -> image_to_3d ->
    /// animate_3d); <see cref="DependsOn"/> names earlier refs that must succeed first.
    /// The orchestrator, not the caller, decides what runs in parallel.
    /// </summary>
    public sealed class OrchestratorBatchJob
    {
        public string Ref { get; }
        public string Kind { get; }
        public OrchestratorPriority Priority { get; }
        public JObject Fields { get; }
        public string InputJob { get; }
        public IReadOnlyList<string> DependsOn { get; }
        /// <summary>The announced task it belongs to (<see cref="JobPlan"/>), or null.</summary>
        public string Task { get; }

        public OrchestratorBatchJob(string reference, string kind, OrchestratorPriority priority, JObject fields,
            string inputJob = null, IReadOnlyList<string> dependsOn = null, string task = null)
        {
            Ref = reference ?? throw new ArgumentNullException(nameof(reference));
            Kind = kind ?? throw new ArgumentNullException(nameof(kind));
            Priority = priority;
            Fields = (JObject)(fields ?? new JObject()).DeepClone();
            InputJob = inputJob;
            Task = task;
            DependsOn = new List<string>(dependsOn ?? Array.Empty<string>()).AsReadOnly();
        }

        internal JObject ToWire()
        {
            var spec = (JObject)Fields.DeepClone();
            foreach (string reserved in new[] { "ref", "kind", "priority", "input_job", "depends_on", "task" })
                if (spec[reserved] != null) throw new OrchestratorException("INVALID_SPEC");
            spec["ref"] = Ref;
            spec["kind"] = Kind;
            spec["priority"] = OrchestratorPriorities.Wire(Priority);
            if (InputJob != null) spec["input_job"] = InputJob;
            if (Task != null) spec["task"] = Task;
            if (DependsOn.Count > 0) spec["depends_on"] = new JArray(DependsOn);
            return spec;
        }
    }

    /// <summary>One job of a batch snapshot (no result; fetch finished jobs by ID).</summary>
    public sealed class OrchestratorBatchEntry
    {
        public string Ref { get; }
        public string JobId { get; }
        public string Kind { get; }
        public OrchestratorPriority Priority { get; }
        public string State { get; }
        public string Phase { get; }
        public int Revision { get; }
        public bool IsTerminal => State == "succeeded" || State == "failed" || State == "cancelled";
        /// <summary>Why a queued job waits, else null. A copy.</summary>
        public JObject Wait => (JObject)_wait?.DeepClone();
        private readonly JObject _wait;

        internal OrchestratorBatchEntry(JObject data)
        {
            if (data == null) throw new OrchestratorException("PROTOCOL_ERROR");
            Ref = OrchestratorWire.Text(data["ref"], 64);
            JobId = OrchestratorWire.Id(data["job_id"]);
            Kind = OrchestratorWire.Text(data["kind"], 32);
            if (Kind != "text" && Kind != "tts" && Kind != "stt" && Kind != "image" && Kind != "image_to_3d" &&
                Kind != "animate_3d")
                throw new OrchestratorException("PROTOCOL_ERROR");
            Priority = OrchestratorPriorities.Parse(data["priority"]);
            State = OrchestratorWire.Text(data["state"], 32);
            if (!IsTerminal && State != "queued" && State != "running" && State != "waiting_tool")
                throw new OrchestratorException("PROTOCOL_ERROR");
            Phase = OrchestratorPriorities.Phase(data["phase"], State);
            Revision = OrchestratorWire.Integer(data["revision"], 1, int.MaxValue);
            JToken wait = data["wait"] ?? throw new OrchestratorException("PROTOCOL_ERROR");
            if (wait.Type != JTokenType.Null && !(wait is JObject) || State != "queued" && wait.Type != JTokenType.Null)
                throw new OrchestratorException("PROTOCOL_ERROR");
            _wait = (JObject)(wait as JObject)?.DeepClone();
        }
    }

    /// <summary>Canonical batch progress: counts by phase, per-job states, wait reasons.</summary>
    public sealed class OrchestratorBatch
    {
        public string BatchId { get; }
        /// <summary>active, succeeded, failed or cancelled.</summary>
        public string State { get; }
        public long Revision { get; }
        public int Total { get; }
        public int Done { get; }
        public int Succeeded { get; }
        public int Failed { get; }
        public int Cancelled { get; }
        public IReadOnlyDictionary<string, int> Phases { get; }
        public IReadOnlyList<OrchestratorBatchEntry> Jobs { get; }
        public bool IsTerminal => State != "active";

        internal OrchestratorBatch(JObject data, IReadOnlyList<string> refs = null)
        {
            OrchestratorWire.Integer(data["v"], 1, 1);
            BatchId = OrchestratorWire.Id(data["batch_id"]);
            State = OrchestratorWire.Text(data["state"], 16);
            if (State != "active" && State != "succeeded" && State != "failed" && State != "cancelled")
                throw new OrchestratorException("PROTOCOL_ERROR");
            JToken revision = data["revision"];
            if (revision?.Type != JTokenType.Integer || (long)revision < 0) throw new OrchestratorException("PROTOCOL_ERROR");
            Revision = (long)revision;
            Total = OrchestratorWire.Integer(data["total"], 0, 32);
            Done = OrchestratorWire.Integer(data["done"], 0, Total);
            Succeeded = OrchestratorWire.Integer(data["succeeded"], 0, Total);
            Failed = OrchestratorWire.Integer(data["failed"], 0, Total);
            Cancelled = OrchestratorWire.Integer(data["cancelled"], 0, Total);
            if (!(data["phases"] is JObject phases) || phases.Count != 4)
                throw new OrchestratorException("PROTOCOL_ERROR");
            var counts = new Dictionary<string, int>();
            foreach (string name in new[] { "queued", "waiting_dependency", "waiting_resources", "running" })
                counts[name] = OrchestratorWire.Integer(phases[name], 0, Total);
            Phases = counts;
            if (!(data["jobs"] is JArray jobs) || jobs.Count != Total) throw new OrchestratorException("PROTOCOL_ERROR");
            var entries = new List<OrchestratorBatchEntry>();
            foreach (JToken job in jobs) entries.Add(new OrchestratorBatchEntry(job as JObject));
            if (refs != null)
            {
                if (refs.Count != entries.Count) throw new OrchestratorException("PROTOCOL_ERROR");
                for (int i = 0; i < refs.Count; i++)
                    if (entries[i].Ref != refs[i]) throw new OrchestratorException("PROTOCOL_ERROR");
            }
            Jobs = entries.AsReadOnly();
        }
    }
}
