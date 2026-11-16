using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Helper for building closed, non-reference JSON schemas compatible with
    /// both OrchestratorToolSchema (C#) and Draft 2020-12 (Python service).
    /// </summary>
    public static class ToolDefBuilder
    {
        public static JObject Function(string name, string description, params (string key, JObject propSchema, bool required)[] props)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach ((string key, JObject propSchema, bool isReq) in props)
            {
                properties[key] = propSchema;
                if (isReq) required.Add(key);
            }
            return new JObject
            {
                ["type"] = "function",
                ["function"] = new JObject
                {
                    ["name"] = name,
                    ["description"] = description,
                    ["parameters"] = new JObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["required"] = required,
                        ["properties"] = properties
                    }
                }
            };
        }

        public static JObject Str(string description, int minLength = 0, int maxLength = 512, params string[] enumValues)
        {
            var obj = new JObject
            {
                ["type"] = "string",
                ["description"] = description,
                ["minLength"] = minLength,
                ["maxLength"] = maxLength
            };
            if (enumValues != null && enumValues.Length > 0)
            {
                var arr = new JArray();
                foreach (string v in enumValues) arr.Add(v);
                obj["enum"] = arr;
            }
            return obj;
        }

        public static JObject Int(string description, int min = -10000, int max = 10000) =>
            new JObject
            {
                ["type"] = "integer",
                ["description"] = description,
                ["minimum"] = min,
                ["maximum"] = max
            };

        public static JObject Num(string description, double min = -1000.0, double max = 1000.0) =>
            new JObject
            {
                ["type"] = "number",
                ["description"] = description,
                ["minimum"] = min,
                ["maximum"] = max
            };

        public static JObject Bool(string description) =>
            new JObject
            {
                ["type"] = "boolean",
                ["description"] = description
            };

        public static JObject Obj(string description, params (string key, JObject propSchema, bool required)[] props)
        {
            var properties = new JObject();
            var required = new JArray();
            foreach ((string key, JObject propSchema, bool isReq) in props)
            {
                properties[key] = propSchema;
                if (isReq) required.Add(key);
            }
            var obj = new JObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = required,
                ["properties"] = properties
            };
            if (!string.IsNullOrEmpty(description))
                obj["description"] = description;
            return obj;
        }

        public static JObject Arr(string description, JObject itemSchema, int minItems = 1, int maxItems = 8)
        {
            var obj = new JObject
            {
                ["type"] = "array",
                ["minItems"] = minItems,
                ["maxItems"] = maxItems,
                ["items"] = itemSchema
            };
            if (!string.IsNullOrEmpty(description))
                obj["description"] = description;
            return obj;
        }
    }
}
