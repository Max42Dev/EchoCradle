using System;
using System.Collections.Generic;
using System.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>What one NPC noticed in the last minutes: who did what to whom. Long memory is in the save.</summary>
    public sealed class NpcMemory
    {
        private const int Most = 5;

        private readonly List<(string text, float at, float until)> _lines = new List<(string, float, float)>();

        /// <summary>The same thing again only makes the memory fresh.</summary>
        public void Add(string text, float now, float seconds)
        {
            _lines.RemoveAll(l => l.text == text || l.until < now);
            _lines.Add((text, now, now + seconds));
            if (_lines.Count > Most) _lines.RemoveAt(0);
        }

        /// <summary>Oldest first, each with how long ago it was.</summary>
        public string Tell(float now, NpcWords words) => string.Join(" ", _lines.Where(l => l.until >= now)
            .Select(l => words.Ago(now - l.at) + " " + l.text));
    }
}
