using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Prompts
{
    /// <summary>
    /// The prompt files of the game (<c>Assets/Data/Prompts</c>). An ID is the path without its
    /// extension: <c>npc/talk</c> is the template <c>npc/talk.md</c>, <c>npc/talk.tools</c> the JSON file
    /// with its tool texts. An edited file is used by the next call without a restart.
    /// </summary>
    public sealed class PromptLibrary
    {
        private static readonly Regex ValidId =
            new Regex(@"\A[a-z0-9_]+(/[a-z0-9_]+)*(\.[a-z]+)?\z", RegexOptions.CultureInvariant);

        private static PromptLibrary _game;

        private readonly string _folder;
        private readonly ConcurrentDictionary<string, (DateTime written, PromptTemplate template)> _templates =
            new ConcurrentDictionary<string, (DateTime, PromptTemplate)>(StringComparer.Ordinal);

        /// <summary>The game's own prompts. The first access must be on Unity's main thread.</summary>
        public static PromptLibrary Game => _game ?? (_game = new PromptLibrary(Path.Combine(ProjectRoot(), "Assets", "Data", "Prompts")));

        public PromptLibrary(string folder)
        {
            _folder = folder ?? throw new ArgumentNullException(nameof(folder));
        }

        /// <summary>The Unity project folder, also from a player built into <c>Builds/Windows</c>.</summary>
        public static string ProjectRoot()
        {
            string root = Path.GetFullPath(Path.Combine(UnityEngine.Application.dataPath, ".."));
            return Directory.Exists(Path.Combine(root, "Assets")) ? root : Path.GetFullPath(Path.Combine(root, "../.."));
        }

        public PromptTemplate Load(string id)
        {
            string path = PathOf(id, ".md");
            DateTime written = File.GetLastWriteTimeUtc(path);
            if (_templates.TryGetValue(id, out var cached) && cached.written == written) return cached.template;
            var template = new PromptTemplate(id, File.ReadAllText(path, Encoding.UTF8));
            _templates[id] = (written, template);
            return template;
        }

        /// <summary>A JSON file beside the prompts: tool declarations, an answer format or a set of texts.</summary>
        public T Json<T>(string id) where T : JToken
        {
            return (T)JToken.Parse(File.ReadAllText(PathOf(id, ".json"), Encoding.UTF8));
        }

        private string PathOf(string id, string extension)
        {
            if (id == null || !ValidId.IsMatch(id)) throw new ArgumentException("Invalid prompt ID: " + id, nameof(id));
            return Path.Combine(_folder, id + extension);
        }
    }
}
