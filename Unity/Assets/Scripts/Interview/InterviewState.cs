using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
#if ECHOCRADLE_TOOL_GENERATOR
using ModelContextProtocol.Server;
#endif

namespace EchoCradle.Interview
{
    /// <summary>Thread-safe, bounded domain authority for the single configured tool.</summary>
    public sealed class InterviewState
    {
        private readonly object _sync = new object();
        private readonly JObject _schema;
        private readonly JObject _values = new JObject();
        private bool _accepting;
        private int _generation;

        public InterviewState(JObject schema)
        {
            _schema = (JObject)schema.DeepClone();
            if ((string)_schema["type"] != "object" || (bool?)_schema["additionalProperties"] != false ||
                !(_schema["required"] is JArray) || !(_schema["properties"] is JObject))
                throw new ArgumentException("Unsupported interview schema.");
            foreach (JProperty field in ((JObject)_schema["properties"]).Properties())
            {
                if ((string)field.Value["type"] != "string" || (int?)field.Value["maxLength"] == null ||
                    (int)field.Value["maxLength"] < 1 || (int)field.Value["maxLength"] > 2000)
                    throw new ArgumentException("Unsupported field schema.");
                foreach (JProperty rule in ((JObject)field.Value).Properties())
                    if (rule.Name != "type" && rule.Name != "minLength" && rule.Name != "maxLength")
                        throw new ArgumentException("Unsupported field rule.");
            }
            foreach (JToken field in (JArray)_schema["required"])
                if (field.Type != JTokenType.String || _schema["properties"][(string)field] == null)
                    throw new ArgumentException("Unknown required field.");
        }

        public void AcceptTools(bool accepting) { lock (_sync) _accepting = accepting; }
        public bool IsComplete
        {
            get
            {
                lock (_sync)
                {
                    foreach (JToken requiredField in (JArray)_schema["required"])
                        if (!Recorded(_values, (string)requiredField)) return false;
                    return true;
                }
            }
        }
        public Func<string, JObject, JObject> SessionHandler()
        {
            int generation;
            lock (_sync) generation = ++_generation;
            return (name, arguments) =>
            {
                lock (_sync)
                    return generation == _generation ? InterviewToolBindings.Invoke(this, name, arguments) :
                        new JObject { ["error"] = "stale_session" };
            };
        }
        public JObject Snapshot() { lock (_sync) return (JObject)_values.DeepClone(); }

        public JArray Missing()
        {
            lock (_sync)
            {
                var missing = new JArray();
                foreach (JToken field in (JArray)_schema["required"])
                    if (!Recorded(_values, (string)field)) missing.Add(field.DeepClone());
                return missing;
            }
        }

        /// <summary>
        /// Source-defined tool; SDK metadata is compiled by the local generator only. Its texts for the
        /// model are in the prompt file <c>interview/turn.tools.json</c>.
        /// </summary>
#if ECHOCRADLE_TOOL_GENERATOR
        [McpServerTool(Name = "config_set", Destructive = true, Idempotent = true, OpenWorld = false)]
#endif
        public JObject RecordPreference(
            string field, string value)
        {
            lock (_sync)
            {
                if (!_accepting) return new JObject { ["error"] = "turn_cancelled" };
                if (field == null || value == null) return new JObject { ["error"] = "invalid_arguments" };
                value = value.Trim();
                if (!Valid(field, value)) return new JObject { ["error"] = "invalid_field_value" };
                _values[field] = value;
                return new JObject { ["recorded"] = Snapshot(), ["missing"] = Missing() };
            }
        }

        /// <param name="declared">The tool texts from <c>interview/turn.tools.json</c>; not changed.</param>
        public JArray ToolDeclarations(JArray declared)
        {
            var tools = (JArray)declared.DeepClone();
            // Domain constraints stay data-driven, not duplicated in tool metadata.
            var fields = new JArray();
            int maximum = 0;
            foreach (JProperty property in ((JObject)_schema["properties"]).Properties())
            {
                fields.Add(property.Name);
                maximum = Math.Max(maximum, (int)property.Value["maxLength"]);
            }
            JObject parameters = (JObject)tools[0]["function"]["parameters"]["properties"];
            parameters["field"]["enum"] = fields;
            parameters["value"]["maxLength"] = maximum;
            return tools;
        }

        private bool Valid(string field, string value)
        {
            JToken rule = _schema["properties"][field];
            if (rule == null || value.Length < ((int?)rule["minLength"] ?? 0) || value.Length > (int)rule["maxLength"])
                return false;
            foreach (char character in value) if (char.IsControl(character)) return false;
            return true;
        }

        private bool Recorded(JObject values, string field) =>
            values[field]?.Type == JTokenType.String && Valid(field, (string)values[field]) &&
            ((int?)_schema["properties"][field]["minLength"] == 0 ||
                !string.IsNullOrWhiteSpace((string)values[field]));

        public void ValidateComplete(JObject values)
        {
            foreach (JToken field in (JArray)_schema["required"])
                if (!Recorded(values, (string)field))
                    throw new InvalidOperationException("Incomplete interview.");
            foreach (JProperty field in values.Properties())
                if (field.Value.Type != JTokenType.String || !Valid(field.Name, (string)field.Value))
                    throw new InvalidOperationException("Invalid interview value.");
        }

        public static JObject Message(string role, string text) => new JObject { ["role"] = role, ["content"] = text };
    }
}