using System;
using System.Collections.Generic;
using System.Linq;
using EchoCradle.Prompts;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// What an NPC knows when it decides, as the text and the options for the decision model. Plain data,
    /// without Unity objects: who is perceived is found out before.
    /// </summary>
    public sealed class NpcSituation
    {
        private const int MostBeings = 4, MostThings = 3, NameLength = 32; // The service allows 32 options, 64 letters a name.

        public string Text { get; private set; }
        public string Question { get; private set; }
        /// <summary>The part about who is seen or heard.</summary>
        public string Sees { get; private set; }
        public IReadOnlyList<NpcOption> Options { get; private set; }

        /// <param name="things">ID, name and distance of things to walk to, nearest first.</param>
        /// <param name="mayMove">False while there is no way to walk.</param>
        public static NpcSituation Build(PromptLibrary prompts, NpcWords words, CharacterRecord self, string doing, string memories,
            IReadOnlyList<NpcBeing> beings, IReadOnlyList<(string id, string name, float distance)> things, bool mayMove = true)
        {
            var near = beings.OrderBy(b => b.Distance).Take(MostBeings).ToList();
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { self.Name };
            string Unique(string name)
            {
                name = name.Length > NameLength ? name.Substring(0, NameLength).TrimEnd() : name;
                string free = name;
                for (int i = 2; !used.Add(free); i++) free = name + " " + i;
                return free;
            }

            var options = new List<NpcOption>();
            void Offer(string key, NpcAction action, string name = "", string id = "") =>
                options.Add(new NpcOption(words.Get("options." + key + ".name", self.Name, name), words.Get("options." + key + ".text", self.Name, name), action, id));
            var thingLines = new List<string>();
            foreach ((string id, string fullName, float distance) in things.Take(MostThings))
            {
                string name = Unique(fullName);
                thingLines.Add($"{name} ({words.Metres(distance)})");
                if (mayMove) Offer("move_to", NpcAction.MoveTo, name, id);
            }
            if (mayMove) Offer("wander", NpcAction.Wander);
            Offer("idle", NpcAction.Idle);
            var sees = new List<string>();
            foreach (NpcBeing being in near)
            {
                string name = Unique(being.Name);
                string kind = being.Kind.Length == 0 ? "" : ", " + words.Get("beings." + being.Kind);
                string place = words.Metres(being.Distance) + " " + words.Get("away") + " " + words.Where(being.Angle);
                string line = $"{name}{kind}, {place}{(being.OnlyHeard ? ", " + words.Get("only_heard") : "")}.";
                if (being.Doing.Length > 0 && !being.OnlyHeard) line += $" {name} {being.Doing}.";
                string feeling = being.Fear >= 3 ? "fear" : being.Trust <= -3 ? "hate" : being.Trust < 0 ? "distrust"
                    : being.Trust >= 4 ? "friend" : being.Trust > 0 ? "trust" : null;
                if (feeling != null) line += " " + words.Get("feelings." + feeling, self.Name, name);
                sees.Add(line);

                if (being.MayGreet) Offer("greet", NpcAction.Greet, name, being.Id);
                if (being.MayTalk) Offer("talk", NpcAction.Talk, name, being.Id);
                if (mayMove && being.MayFollow) Offer("follow", NpcAction.Follow, name, being.Id);
                if (being.MayAttack) Offer("attack", NpcAction.Attack, name, being.Id);
                if (mayMove) Offer("flee", NpcAction.Flee, name, being.Id);
            }
            if (options.Count == 1) Offer("wander", NpcAction.Idle); // A question needs two answers.

            string seen = sees.Count == 0 ? words.Get("nobody") : string.Join(" ", sees);
            PromptValues values = new PromptValues()
                .Set("self.name", self.Name).Set("self.role", self.Role).Set("self.mood", self.Mood)
                .Set("self.kind", words.Get("beings." + (self.Kind == EntityKind.Monster ? "monster" : "person")))
                .Set("self.personality", string.Join(", ", self.Personality)).Set("self.goals", string.Join(" ", self.Goals))
                .Set("npc.things", string.Join(", ", thingLines)).Set("npc.doing", doing).Set("npc.memories", memories)
                .Set("npc.sees", seen);
            return new NpcSituation
            {
                Text = prompts.Load("npc/decide").RenderText("text", values),
                Sees = seen,
                Question = words.Get("question", self.Name),
                Options = options
            };
        }
    }
}
