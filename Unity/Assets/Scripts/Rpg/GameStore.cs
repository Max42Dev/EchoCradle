using System;
using System.Collections.Generic;
using System.Linq;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>Who reads a prompt. Decides which story values exist for it.</summary>
    public enum PromptAudience
    {
        /// <summary>Speaks to the player (characters, narrator): <c>story.hidden</c> does not exist.</summary>
        PlayerFacing,
        /// <summary>Writes the world (director, region author): may use <c>story.hidden</c>.</summary>
        Author
    }

    /// <summary>
    /// All values prompt files may use, read from the saved world when a prompt asks for them. Global
    /// values are <c>player.*</c>, <c>players.*</c>, <c>companion.*</c>, <c>date</c>, <c>world.*</c>, <c>story.*</c> and
    /// <c>region.*</c>; <c>self.*</c> belongs to the character a prompt is about. The list with
    /// explanations is in <c>Assets/Data/Prompts/README.md</c>.
    /// </summary>
    public sealed class GameStore
    {
        /// <summary>Most recent entries a prompt gets besides the short version of the older ones.</summary>
        public const int RecentTurns = 24, RecentMemories = 16, RecentEvents = 20;

        private readonly WorldRepository _repo;

        public GameStore(WorldRepository repo)
        {
            _repo = repo ?? throw new ArgumentNullException(nameof(repo));
        }

        /// <param name="selfId">The character the prompt is about; null leaves <c>self.*</c> out.</param>
        public PromptValues Values(PromptAudience audience, string selfId = null)
        {
            var values = new PromptValues();
            CampaignData campaign = _repo.Campaign;
            void Add(string name, Func<string> read) => values.Set(name, () => { lock (_repo.SyncRoot) return read(); });

            // The player this is done for now; the values may be read later, on another task.
            CharacterRecord player = _repo.Player;
            bool first = player == null || Same(player.Id, campaign.PlayerEntityId);
            Add("player.name", () => first ? campaign.PlayerName : player.Name);
            Add("player.concept", () => first ? campaign.PlayerConcept : player.Role);
            Add("player.story", () => first ? campaign.PlayerStory : player.Description);
            Add("player.items", () => PromptValues.List(_repo.Items.Values
                .Where(i => Same(i.OwnerEntityId, player?.Id)).Select(i => $"{i.Id}: {i.Name}")));
            string About(CharacterRecord p) => Same(p.Id, campaign.PlayerEntityId)
                ? $"{campaign.PlayerName}, {campaign.PlayerConcept}. {campaign.PlayerStory}" : $"{p.Name}, {p.Role}. {p.Description}";
            Add("players.names", () => Together(_repo.PlayersHere().Select(p => p.Name).ToList()));
            Add("players.about", () => PromptValues.List(_repo.PlayersHere().Select(p => About(p).Trim())));
            Add("players.others", () => PromptValues.List(_repo.PlayersHere().Where(p => !Same(p.Id, player?.Id))
                .Select(p => $"{p.Name}, {p.Role}, in {PlaceName(_repo, p.RegionId)}")));
            Add("companion.name", () => campaign.CompanionName);
            Add("date", () => WorldRepository.FormatWorldTime(campaign.WorldMinutes));

            Add("world.style", () => campaign.WorldTheme);
            Add("world.art_style", () => ArtDirector.StyleOf(campaign));
            Add("world.style.long", () => First(campaign.WorldStyleLong, campaign.WorldTheme));
            Add("world.tone", () => campaign.Tone);
            Add("world.skills", () => PromptValues.List(_repo.Manifest.Skills.Select(s => $"{s.Id}: {s.Name}")));
            Add("world.survival_pool", () => _repo.Manifest.Resources.FirstOrDefault(r => r.IsIntegrity)?.Name);
            // Only places the player has been to: regions authored ahead of time stay unknown.
            Add("world.visited", () => string.Join(", ", _repo.DiscoveredRegions().Select(r => r.Name)));

            Add("story.premise", () => campaign.Premise);
            Add("story.short", () => _repo.Story.Revealed.Text);
            Add("story.recent", () => Recent(StoryLines(_repo, full: false), _repo.Story.Revealed, RecentEvents));
            Add("story.revealed", () => PromptValues.List(StoryLines(_repo, full: true)));
            Add("story.situations", () => PromptValues.List(_repo.DiscoveredSituations()
                .Where(s => s.Status == SituationStatus.Active || s.Status == SituationStatus.Changed)
                .Select(s => $"{s.Title}: {s.Description}")));
            if (audience == PromptAudience.Author) Add("story.hidden", HiddenStory);

            Add("region.name", () => _repo.CurrentRegion?.Name);
            Add("region.summary", () => _repo.CurrentRegion?.Summary);
            Add("region.characters", () => PromptValues.List(PeopleIn(_repo.CurrentRegion?.Id, player?.Id)
                .Select(c => $"{c.Id}: {c.Name} ({c.Role}, mood: {c.Mood}{(c.IsHostile ? ", hostile" : "")}{(c.IsDefeated ? ", incapacitated" : "")})")));
            Add("region.props", () => PromptValues.List((_repo.CurrentRegion?.Props ?? new List<PropRecord>())
                .Select(p => $"{p.Id}: {p.Label}. {p.Description} ({p.InteractionHint})")));
            Add("region.items", () => PromptValues.List(_repo.Items.Values
                .Where(i => string.IsNullOrEmpty(i.OwnerEntityId) && Same(i.RegionId, _repo.CurrentRegion?.Id))
                .Select(i => $"{i.Id}: {i.Name}")));

            if (selfId != null) AddSelf(Add, selfId);
            return values;
        }

        private void AddSelf(Action<string, Func<string>> add, string id)
        {
            void Add(string name, Func<CharacterRecord, string> read) =>
                add("self." + name, () => _repo.Characters.TryGetValue(id, out CharacterRecord self) ? read(self) : "");

            Add("name", self => self.Name);
            Add("role", self => self.Role);
            Add("description", self => self.Description);
            Add("personality", self => string.Join(", ", self.Personality));
            Add("goals", self => string.Join("; ", self.Goals));
            Add("mood", self => self.Mood);
            Add("inventory", self => PromptValues.List(self.InventoryItemIds
                .Where(_repo.Items.ContainsKey).Select(item => $"{item}: {_repo.Items[item].Name}")));
            Add("relationships", self => PromptValues.List(self.Relationships
                .Where(r => _repo.Characters.ContainsKey(r.Key))
                .Select(r => $"{_repo.Characters[r.Key].Name}: trust {r.Value.Trust}, fear {r.Value.Fear}" +
                             (string.IsNullOrWhiteSpace(r.Value.Note) ? "" : $" ({r.Value.Note})"))));
            Add("nearby", self => PromptValues.List(PeopleIn(self.RegionId, self.Id)
                .Select(c => $"{c.Name} ({c.Role}, mood: {c.Mood}{(c.IsDefeated ? ", incapacitated" : "")})")));
            Add("region.name", self => RegionOf(self)?.Name);
            Add("region.summary", self => RegionOf(self)?.Summary);
            Add("memories.summary", self => KnowledgeOf(self.Id).Summary.Text);
            Add("memories.recent", self => Recent(MemoryLines(_repo, self.Id), KnowledgeOf(self.Id).Summary, RecentMemories));
            Add("conversation.summary", self => ConversationSummary(self.Id));
            string listener = _repo.PlayerId;
            Add("talks.others", self => PromptValues.List(TalksWithOthers(self, listener)));
        }

        /// <summary>What a character and the other players said to each other: a character knows all its talks.</summary>
        private IEnumerable<string> TalksWithOthers(CharacterRecord self, string listener)
        {
            const int latest = 4;
            foreach (CharacterRecord other in _repo.Characters.Values.Where(c => c.Kind == EntityKind.Player && !Same(c.Id, listener)))
            {
                if (!_repo.Conversations.TryGetValue(_repo.TalkId(self.Id, other.Id), out ConversationRecord talk) || talk.Turns.Count == 0) continue;
                IEnumerable<string> said = talk.Turns.Skip(Math.Max(0, talk.Turns.Count - latest)).Select(t => $"{(t.FromPlayer ? other.Name : self.Name)}: \"{t.Text}\"");
                yield return $"{other.Name}, last at {Mark(talk.Turns[talk.Turns.Count - 1].WorldMinute, talk.Turns[talk.Turns.Count - 1].Place)}. {talk.Summary.Text} {string.Join(" ", said)}";
            }
        }

        private static string Together(List<string> names) =>
            names.Count < 2 ? names.FirstOrDefault() ?? "" : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[names.Count - 1];

        /// <summary>Short version of the turns no longer sent word for word; empty when all are sent.</summary>
        public string ConversationSummary(string partnerId)
        {
            lock (_repo.SyncRoot)
                return _repo.Conversations.TryGetValue(_repo.TalkId(partnerId), out ConversationRecord talk) ? talk.Summary.Text : "";
        }

        /// <summary>What the player said with its game time and place: "[Day 3, 14:05, Old Mill] Hello".</summary>
        public static string Marked(ConversationTurn turn) => $"[{Mark(turn.WorldMinute, turn.Place)}] {turn.Text}";

        /// <summary>
        /// The latest turns with a partner as chat messages, for the <c># history</c> section. Only the
        /// player's lines show the mark; on its own lines a model would learn to write marks itself.
        /// </summary>
        public JArray ConversationHistory(string partnerId)
        {
            var history = new JArray();
            lock (_repo.SyncRoot)
            {
                if (!_repo.Conversations.TryGetValue(_repo.TalkId(partnerId), out ConversationRecord talk)) return history;
                for (int i = Math.Max(talk.Summary.Covered, talk.Turns.Count - RecentTurns); i < talk.Turns.Count; i++)
                    history.Add(new JObject
                    {
                        ["role"] = talk.Turns[i].FromPlayer ? "user" : "assistant",
                        ["content"] = talk.Turns[i].FromPlayer ? Marked(talk.Turns[i]) : talk.Turns[i].Text
                    });
            }
            return history;
        }

        // ---------------- complete lists the short versions are made from ----------------

        /// <summary>Game time and place: "Day 3, 14:05, Old Mill".</summary>
        public static string Mark(long minute, string place) =>
            WorldRepository.FormatWorldTime(minute) + (string.IsNullOrEmpty(place) ? "" : ", " + place);

        /// <summary>Everything the player experienced, oldest first.</summary>
        public static List<string> StoryLines(WorldRepository repo, bool full)
        {
            lock (repo.SyncRoot)
                return repo.Events.Where(e => e.RevealableToPlayer && !IsGodEdit(e))
                    .Select(e => $"{Mark(e.WorldMinute, PlaceName(repo, e.RegionId))}: {(full ? First(e.Detail, e.Summary) : e.Summary)}")
                    .ToList();
        }

        /// <summary>Events in full, with their time and place.</summary>
        public List<string> EventLines(IEnumerable<DurableEvent> events)
        {
            lock (_repo.SyncRoot)
                return events.Select(e => $"{Mark(e.WorldMinute, PlaceName(_repo, e.RegionId))}: {First(e.Detail, e.Summary)}")
                    .ToList();
        }

        private static string PlaceName(WorldRepository repo, string regionId) =>
            repo.Regions.TryGetValue(regionId ?? "", out RegionRecord region) ? region.Name : "";

        /// <summary>A change made in God Mode: it is saved, but nobody in the world saw it happen.</summary>
        public static bool IsGodEdit(DurableEvent e) => e.ActorId == ConversationRecord.GodId;

        /// <summary>
        /// Everything a character learned, oldest first. God Mode edits are left out, and so are its own
        /// talks with players: they are in the conversations, word for word.
        /// </summary>
        public static List<string> MemoryLines(WorldRepository repo, string characterId)
        {
            lock (repo.SyncRoot)
            {
                if (!repo.Knowledge.TryGetValue(characterId, out CharacterKnowledge knowledge)) return new List<string>();
                var leftOut = new HashSet<string>(repo.Events
                    .Where(e => IsGodEdit(e) || (e.Kind == GameplayAgentService.DialogueEvent && Same(e.TargetId, characterId) && repo.IsPlayer(e.ActorId))).Select(e => e.Id));
                return knowledge.Entries.Where(e => !leftOut.Contains(e.EventId))
                    .Select(e => $"{Mark(e.WorldMinute, PlaceName(repo, e.RegionId))}, {(e.IsBelief ? "belief" : e.Source)}: {e.Summary}")
                    .ToList();
            }
        }

        private string HiddenStory()
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(_repo.Story.Hidden)) lines.Add(_repo.Story.Hidden);
            lines.AddRange(_repo.Events.Where(e => !e.RevealableToPlayer).Select(e => First(e.Detail, e.Summary)));
            foreach (RegionRecord region in _repo.Regions.Values.Where(r => r.Unvisited))
            {
                lines.Add($"Not yet visited: {region.Name}. {region.Summary}");
                lines.AddRange(_repo.Situations.Values.Where(s => Same(s.RegionId, region.Id)).Select(s => $"{s.Title}: {s.Description}"));
            }
            return PromptValues.List(lines);
        }

        private static string Recent(List<string> lines, RollingSummary summary, int most) =>
            PromptValues.List(lines.Skip(Math.Max(summary.Covered, lines.Count - most)));

        private IEnumerable<CharacterRecord> PeopleIn(string regionId, string exceptId) =>
            _repo.Characters.Values.Where(c => !Same(c.Id, exceptId) && Same(c.RegionId, regionId) && !_repo.IsAway(c));

        private RegionRecord RegionOf(CharacterRecord self) =>
            _repo.Regions.TryGetValue(self.RegionId ?? "", out RegionRecord region) ? region : null;

        private CharacterKnowledge KnowledgeOf(string id) =>
            _repo.Knowledge.TryGetValue(id, out CharacterKnowledge knowledge) ? knowledge : new CharacterKnowledge();

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static string First(string preferred, string fallback) =>
            string.IsNullOrWhiteSpace(preferred) ? fallback ?? "" : preferred;
    }
}
