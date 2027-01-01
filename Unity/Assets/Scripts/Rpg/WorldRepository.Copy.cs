using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;

namespace EchoCradle.Rpg
{
    /// <summary>The world of a host in the memory of a friend's PC, and what the host's world tells about its changes.</summary>
    public sealed partial class WorldRepository
    {
        /// <summary>Files only the saved world needs.</summary>
        private static readonly string[] HostOnly = { "checkpoint.json", "removed.ndjson" };
        private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new ConcurrentDictionary<Type, PropertyInfo[]>();

        private Action<SaveChange> _changed;
        /// <summary>In a copy: what the map of each place looks like now, as a hash.</summary>
        private readonly Dictionary<string, string> _maps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>In a copy: the characters this PC moves itself, whose place must not be set back by what the host saved.</summary>
        public Func<string, bool> MovedHere { get; set; } = _ => false;

        /// <summary>An empty copy for the player of this PC. <see cref="Prepare"/> fills it.</summary>
        /// <param name="folder">Where models of this world are kept on this PC; nothing else is stored.</param>
        public static WorldRepository NewCopy(string playerId, string folder) =>
            new WorldRepository { LocalPlayerId = playerId, SaveFolder = folder };

        /// <summary>
        /// From now on every file that changes is also told to <paramref name="changed"/> (under the lock of the
        /// world, on any thread; null ends it). Returns the whole world as it is now, in the order a copy needs it.
        /// </summary>
        public List<SaveChange> Watch(Action<SaveChange> changed)
        {
            lock (_sync)
            {
                _changed = changed; // Who listened before hears what this save changes.
                if (changed == null) return new List<SaveChange>();
                SaveToDisk();
                List<SaveChange> all = _files.Everything().Where(c => Array.IndexOf(HostOnly, c.File) < 0).ToList();
                // Lines belong to the records named in the summaries, so the lists come last.
                return all.Where(c => c.From < 0).OrderBy(c => c.File == "campaign.json" ? 0 : 1).Concat(all.Where(c => c.From >= 0)).ToList();
            }
        }

        private void Tell(SaveChange change)
        {
            if (Array.IndexOf(HostOnly, change.File) < 0) _changed?.Invoke(change);
        }

        /// <summary>
        /// Reads a change of the host's world (any thread) and returns the step that puts it into this copy (main
        /// thread, quick). Records that are already here stay the same objects with new contents.
        /// </summary>
        public Action Prepare(SaveChange change)
        {
            string file = change.File, text = change.Text;
            int slash = file.LastIndexOf('/');
            string folder = slash < 0 ? "" : file.Substring(0, slash), name = Path.GetFileNameWithoutExtension(file.Substring(slash + 1));
            switch (folder)
            {
                case "world/regions": return Region(name, text);
                case "characters": return Record(Characters, name, text, c => c.Id, KeepPlace);
                case "items": return Record(Items, name, text, i => i.Id);
                case "situations": return Record(Situations, name, text, s => s.Id);
                case "knowledge": return Lines<KnowledgeEntry>(change, () => Find(Knowledge, name)?.Entries);
                case "conversations": return Lines<ConversationTurn>(change, () => Find(Conversations, name)?.Turns);
                case "events": return Lines<DurableEvent>(change, () => Events);
            }
            switch (file)
            {
                case "campaign.json":
                    CampaignData campaign = Parse<CampaignData>(text);
                    return Locked(() => CopyInto(Campaign, campaign));
                case "rules/manifest.json":
                    RulesManifest manifest = Parse<RulesManifest>(text);
                    ProgressionKernel.ValidateManifest(manifest);
                    return Locked(() => Manifest = manifest);
                case "world/atlas.json":
                    WorldAtlas atlas = Parse<WorldAtlas>(text);
                    return Locked(() => Atlas = atlas);
                case "story.json":
                    StoryRecord story = Parse<StoryRecord>(text);
                    return Locked(() => Story = story);
                case "summaries.json":
                    SavedSummaries summaries = Parse<SavedSummaries>(text);
                    return Locked(() => TakeSummaries(summaries));
            }
            throw new InvalidDataException("Unknown part of the world: " + file);
        }

        /// <summary>Something visible changed in the host's world.</summary>
        public void TakeSceneVersion(int version)
        {
            lock (_sync) SceneVersion = version;
        }

        private static T Parse<T>(string text) where T : class =>
            JsonConvert.DeserializeObject<T>(text ?? "") ?? throw new InvalidDataException("An empty " + typeof(T).Name + " arrived.");

        private Action Locked(Action step) => () => { lock (_sync) step(); };

        private Action Record<T>(Dictionary<string, T> records, string name, string text, Func<T, string> idOf, Action<T, T> keep = null,
            Action<T> taken = null) where T : class
        {
            T fresh = text == null ? null : Parse<T>(text);
            return Locked(() =>
            {
                if (fresh == null)
                {
                    string gone = records.Keys.FirstOrDefault(id => SaveFiles.FileName(id) == name);
                    if (gone != null) records.Remove(gone);
                    return;
                }
                if (!records.TryGetValue(idOf(fresh), out T known))
                {
                    records[idOf(fresh)] = fresh;
                    taken?.Invoke(fresh);
                    return;
                }
                keep?.Invoke(known, fresh);
                CopyInto(known, fresh);
                taken?.Invoke(known);
            });
        }

        /// <summary>The land is built from the map, so an unchanged map stays the same object.</summary>
        private Action Region(string name, string text)
        {
            string map = text == null ? "" : SceneAppearance.Sha256Hex(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(Parse<RegionRecord>(text).Map)));
            return Record(Regions, name, text, r => r.Id, (known, fresh) =>
            {
                if (_maps.TryGetValue(known.Id, out string before) && before == map) fresh.Map = known.Map;
                else _grounds.TryRemove(known.Id, out _);
            }, r => _maps[r.Id] = map);
        }

        /// <summary>The player of this PC, and who is moved here, are where this PC shows them.</summary>
        private void KeepPlace(CharacterRecord known, CharacterRecord fresh)
        {
            bool me = string.Equals(known.Id, LocalPlayerId, StringComparison.OrdinalIgnoreCase);
            if (!me && !MovedHere(known.Id)) return;
            (fresh.Position, fresh.FacingYaw) = (known.Position, known.FacingYaw);
            if (me) fresh.RegionId = known.RegionId;
        }

        private Action Lines<T>(SaveChange change, Func<List<T>> listOf) where T : class
        {
            var lines = new List<T>();
            foreach (string line in (change.Text ?? "").Split('\n'))
                if (!string.IsNullOrWhiteSpace(line)) lines.Add(Parse<T>(line));
            return Locked(() =>
            {
                List<T> list = listOf();
                if (list == null) return; // Its owner is gone.
                int from = Math.Max(0, change.From);
                if (from > list.Count) throw new InvalidDataException("Lines of " + change.File + " are missing.");
                list.RemoveRange(from, list.Count - from);
                list.AddRange(lines);
            });
        }

        private void TakeSummaries(SavedSummaries summaries)
        {
            foreach (KeyValuePair<string, RollingSummary> of in summaries.Knowledge)
            {
                if (!Knowledge.TryGetValue(of.Key, out CharacterKnowledge knowledge)) Knowledge[of.Key] = knowledge = new CharacterKnowledge { CharacterId = of.Key };
                knowledge.Summary = of.Value;
            }
            foreach (KeyValuePair<string, RollingSummary> of in summaries.Conversations)
            {
                if (!Conversations.TryGetValue(of.Key, out ConversationRecord talk)) Conversations[of.Key] = talk = new ConversationRecord { Id = of.Key };
                talk.Summary = of.Value;
            }
        }

        private static T Find<T>(Dictionary<string, T> records, string name) where T : class
        {
            foreach (KeyValuePair<string, T> record in records)
                if (SaveFiles.FileName(record.Key) == name) return record.Value;
            return null;
        }

        private static void CopyInto(object known, object fresh)
        {
            foreach (PropertyInfo property in Properties.GetOrAdd(known.GetType(), t => t.GetProperties().Where(p => p.CanRead && p.CanWrite).ToArray()))
                property.SetValue(known, property.GetValue(fresh));
        }
    }
}
