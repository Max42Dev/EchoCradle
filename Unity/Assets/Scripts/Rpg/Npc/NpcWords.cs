using System;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>The short texts a situation is put together from (<c>npc/decide.words.json</c>).</summary>
    public sealed class NpcWords
    {
        private readonly JObject _texts;

        public NpcWords(PromptLibrary prompts) { _texts = prompts.Json<JObject>("npc/decide.words"); }

        /// <summary>A missing text is a mistake in the file and throws.</summary>
        public string Get(string path, string self = "", string target = "", string text = "") =>
            ((string)_texts.SelectToken(path) ?? throw new InvalidOperationException("npc/decide.words.json has no '" + path + "'."))
            .Replace("{self}", self).Replace("{target}", target).Replace("{text}", text);

        public string Ago(float seconds) =>
            seconds < 50f ? Get("ago.seconds", text: Math.Max(1, (int)seconds).ToString())
            : seconds < 90f ? Get("ago.minute") : Get("ago.minutes", text: Math.Round(seconds / 60f).ToString("0"));

        public string Metres(float distance) =>
            distance < 1.5f ? Get("metres.one") : Get("metres.many", text: Math.Round(distance).ToString("0"));

        public string Where(float angle) =>
            Get("where." + (Math.Abs(angle) <= 25f ? "front" : Math.Abs(angle) >= 130f ? "behind" : angle < 0f ? "left" : "right"));
    }
}
