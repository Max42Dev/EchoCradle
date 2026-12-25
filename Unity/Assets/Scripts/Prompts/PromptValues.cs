using System;
using System.Collections.Generic;

namespace EchoCradle.Prompts
{
    /// <summary>
    /// Named values for the placeholders of a prompt. A value given as a function is read only when a
    /// template uses it.
    /// </summary>
    public sealed class PromptValues
    {
        private readonly Dictionary<string, Func<string>> _values = new Dictionary<string, Func<string>>(StringComparer.Ordinal);

        public IEnumerable<string> Names => _values.Keys;

        public PromptValues Set(string name, string value) => Set(name, () => value);

        public PromptValues Set(string name, Func<string> value)
        {
            _values[name] = value ?? throw new ArgumentNullException(nameof(value));
            return this;
        }

        public bool TryGet(string name, out string value)
        {
            bool known = _values.TryGetValue(name, out Func<string> read);
            value = known ? read() ?? "" : null;
            return known;
        }

        /// <summary>
        /// A list as text: every entry on its own line, starting with a line break. A template line such
        /// as <c>What you remember:{self.memories}</c> then shows heading and list, or nothing.
        /// </summary>
        public static string List(IEnumerable<string> entries)
        {
            string text = string.Join("\n- ", entries);
            return text.Length == 0 ? "" : "\n- " + text;
        }
    }
}
