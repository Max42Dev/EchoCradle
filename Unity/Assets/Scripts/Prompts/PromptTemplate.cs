using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Prompts
{
    /// <summary>
    /// A prompt read from a text file. <c># system</c>, <c># user</c> and <c># assistant</c> lines start
    /// chat messages and <c># history</c> marks where earlier turns go; other sections (<c># text</c>,
    /// <c># negative</c>) are plain text. <c>{name}</c> or <c>{player.name}</c> is replaced by a value.
    /// There is no logic in templates: a line is left out when all its placeholders are empty, and lists
    /// arrive as text. Values are inserted as they are and never read as a template.
    /// </summary>
    public sealed class PromptTemplate
    {
        private const string History = "history";

        private static readonly string[] SectionNames = { "system", "user", "assistant", History, "text", "negative" };

        private static readonly Regex Placeholder =
            new Regex(@"\{([A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\}", RegexOptions.CultureInvariant);

        private readonly List<(string name, string[] lines)> _sections = new List<(string, string[])>();

        public string Id { get; }

        /// <summary>Every placeholder name the template uses.</summary>
        public ISet<string> Names { get; } = new HashSet<string>(StringComparer.Ordinal);

        public PromptTemplate(string id, string text)
        {
            Id = id ?? throw new ArgumentNullException(nameof(id));
            string section = null;
            var lines = new List<string>();
            foreach (string line in (text ?? "").Replace("\r\n", "\n").Split('\n'))
            {
                string next = SectionNames.FirstOrDefault(name => line.TrimEnd() == "# " + name);
                if (next == null)
                {
                    if (section == null && !string.IsNullOrWhiteSpace(line))
                        throw new InvalidDataException($"Prompt '{id}' has text before its first section line such as '# system'.");
                    lines.Add(line);
                    foreach (Match match in Placeholder.Matches(line)) Names.Add(match.Groups[1].Value);
                    continue;
                }
                if (section != null) _sections.Add((section, lines.ToArray()));
                section = next;
                lines.Clear();
            }
            if (section == null) throw new InvalidDataException($"Prompt '{id}' has no section line such as '# system'.");
            _sections.Add((section, lines.ToArray()));
        }

        /// <summary>
        /// The chat messages with all values inserted; empty messages are left out. A name missing from
        /// <paramref name="values"/> is a mistake in the template or the caller and throws; an empty value
        /// is allowed.
        /// </summary>
        public JArray Render(PromptValues values, JArray history = null)
        {
            var messages = new JArray();
            foreach ((string name, string[] lines) in _sections)
            {
                if (name == History)
                {
                    foreach (JToken turn in history ?? new JArray()) messages.Add(turn.DeepClone());
                    continue;
                }
                if (name != "system" && name != "user" && name != "assistant") continue;
                string body = Fill(lines, values);
                if (body.Length > 0) messages.Add(new JObject { ["role"] = name, ["content"] = body });
            }
            return messages;
        }

        /// <summary>One plain section (<c>text</c> or <c>negative</c>) with all values inserted.</summary>
        public string RenderText(string section, PromptValues values)
        {
            foreach ((string name, string[] lines) in _sections)
                if (name == section) return Fill(lines, values);
            throw new InvalidDataException($"Prompt '{Id}' has no '# {section}' section.");
        }

        private string Fill(string[] lines, PromptValues values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            var content = new StringBuilder();
            foreach (string line in lines)
            {
                bool any = false, filled = false;
                string text = Placeholder.Replace(line, match =>
                {
                    string name = match.Groups[1].Value;
                    if (!values.TryGet(name, out string value))
                        throw new KeyNotFoundException($"Prompt '{Id}' uses unknown placeholder '{{{name}}}'.");
                    any = true;
                    filled |= !string.IsNullOrWhiteSpace(value);
                    return value;
                });
                if (!any || filled) content.Append(text).Append('\n');
            }
            return content.ToString().Trim();
        }
    }
}
