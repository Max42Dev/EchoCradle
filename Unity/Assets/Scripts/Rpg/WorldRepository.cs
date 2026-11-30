using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    public sealed class SaveHistoryEntry
    {
        public string SnapshotId { get; set; } = "";
        public string FolderPath { get; set; } = "";
        public int Revision { get; set; }
        public string CurrentRegionName { get; set; } = "";
        public long WorldMinutes { get; set; }
        public string UpdatedUtc { get; set; } = "";
        public bool IsLatest { get; set; }
    }

    public sealed class SaveSlotSummary
    {
        public string SaveId { get; set; } = "";
        public string FolderPath { get; set; } = "";
        public string PlayerName { get; set; } = "";
        public string WorldTheme { get; set; } = "";
        public string CurrentRegionName { get; set; } = "";
        public long WorldMinutes { get; set; }
        public string UpdatedUtc { get; set; } = "";
        public List<SaveHistoryEntry> History { get; set; } = new List<SaveHistoryEntry>();
        public HashSet<string> AllSlotFolders { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Authoritative runtime RPG state, event journal, scoped disclosure filter,
    /// deterministic layout helper, and atomic JSON save/load repository.
    /// </summary>
    public sealed class WorldRepository
    {
        private readonly object _sync = new object();

        public CampaignData Campaign { get; private set; } = new CampaignData();
        public RulesManifest Manifest { get; private set; } = new RulesManifest();
        public Dictionary<string, RegionRecord> Regions { get; } = new Dictionary<string, RegionRecord>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CharacterRecord> Characters { get; } = new Dictionary<string, CharacterRecord>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ItemRecord> Items { get; } = new Dictionary<string, ItemRecord>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, SituationRecord> Situations { get; } = new Dictionary<string, SituationRecord>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CharacterKnowledge> Knowledge { get; } = new Dictionary<string, CharacterKnowledge>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, EpisodeRecord> Episodes { get; } = new Dictionary<string, EpisodeRecord>(StringComparer.OrdinalIgnoreCase);
        public List<DurableEvent> Events { get; } = new List<DurableEvent>();
        public HashSet<string> AwardLedger { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> ChallengeCooldowns { get; } = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ActionLedgerEntry> ActionLedger { get; } = new Dictionary<string, ActionLedgerEntry>(StringComparer.Ordinal);
        public DeterministicRng Rng { get; private set; } = new DeterministicRng(1u);
        public string SaveFolder { get; private set; } = "";

        /// <summary>Incremented whenever scene-visible geometry, props, items, or characters change.</summary>
        public int SceneVersion { get; private set; } = 1;

        public object SyncRoot => _sync;

        public void InitializeNew(CampaignData campaign, RulesManifest manifest, string saveFolder)
        {
            lock (_sync)
            {
                ProgressionKernel.ValidateManifest(manifest);
                Campaign = campaign ?? throw new ArgumentNullException(nameof(campaign));
                Manifest = manifest;
                SaveFolder = saveFolder ?? "";
                Rng = new DeterministicRng(campaign.Seed);
                Regions.Clear();
                Characters.Clear();
                Items.Clear();
                Situations.Clear();
                Knowledge.Clear();
                Episodes.Clear();
                Events.Clear();
                AwardLedger.Clear();
                ChallengeCooldowns.Clear();
                ActionLedger.Clear();
                Campaign.CreatedUtc = DateTime.UtcNow.ToString("O");
                Campaign.UpdatedUtc = Campaign.CreatedUtc;
                SceneVersion++;
            }
        }

        /// <summary>
        /// True when the player may know about <paramref name="regionId"/>: it was visited, or the
        /// id is empty/unknown (world-wide records). Regions authored ahead of time are not.
        /// </summary>
        public bool IsRegionDiscovered(string regionId)
        {
            lock (_sync)
            {
                return string.IsNullOrEmpty(regionId) || !Regions.TryGetValue(regionId, out RegionRecord region) ||
                       !region.Unvisited;
            }
        }

        /// <summary>Visited regions only (what the player and player-facing prompts may see).</summary>
        public List<RegionRecord> DiscoveredRegions()
        {
            lock (_sync) return Regions.Values.Where(r => !r.Unvisited).ToList();
        }

        /// <summary>Situations of visited regions (or world-wide ones) only.</summary>
        public List<SituationRecord> DiscoveredSituations()
        {
            lock (_sync) return Situations.Values.Where(s => IsRegionDiscovered(s.RegionId)).ToList();
        }

        public void BumpSceneVersion()
        {
            lock (_sync)
            {
                Campaign.Revision++;
                SceneVersion++;
            }
        }

        public RegionRecord CurrentRegion
        {
            get
            {
                lock (_sync)
                {
                    if (!string.IsNullOrEmpty(Campaign.CurrentRegionId) &&
                        Regions.TryGetValue(Campaign.CurrentRegionId, out RegionRecord reg))
                        return reg;
                    return Regions.Values.FirstOrDefault();
                }
            }
        }

        public CharacterRecord Player
        {
            get
            {
                lock (_sync)
                {
                    Characters.TryGetValue(Campaign.PlayerEntityId, out CharacterRecord p);
                    return p;
                }
            }
        }

        public DurableEvent RecordEvent(
            string kind,
            string summary,
            string actorId = "",
            string targetId = "",
            bool revealableToPlayer = true,
            IEnumerable<string> explicitWitnesses = null)
        {
            lock (_sync)
            {
                string regionId = Campaign.CurrentRegionId;
                var witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (explicitWitnesses != null)
                {
                    foreach (string w in explicitWitnesses)
                        if (!string.IsNullOrWhiteSpace(w)) witnesses.Add(w);
                }
                else if (revealableToPlayer && !string.IsNullOrEmpty(regionId))
                {
                    foreach (CharacterRecord ch in Characters.Values)
                    {
                        if (!ch.IsDefeated && string.Equals(ch.RegionId, regionId, StringComparison.OrdinalIgnoreCase))
                            witnesses.Add(ch.Id);
                    }
                }

                var ev = new DurableEvent
                {
                    Sequence = Events.Count + 1,
                    Id = "evt." + (Events.Count + 1).ToString("D4"),
                    WorldMinute = Campaign.WorldMinutes,
                    Kind = kind ?? "event",
                    RegionId = regionId,
                    ActorId = actorId ?? "",
                    TargetId = targetId ?? "",
                    Summary = summary ?? "",
                    RevealableToPlayer = revealableToPlayer,
                    WitnessIds = witnesses.ToList()
                };
                Events.Add(ev);
                Campaign.Revision++;

                foreach (string witnessId in ev.WitnessIds)
                {
                    AppendKnowledgeInternal(witnessId, ev.Id, "witnessed", ev.Summary, isBelief: false);
                }

                return ev;
            }
        }

        public void AppendKnowledge(string characterId, string eventId, string source, string summary, bool isBelief)
        {
            lock (_sync)
            {
                AppendKnowledgeInternal(characterId, eventId, source, summary, isBelief);
            }
        }

        private void AppendKnowledgeInternal(string characterId, string eventId, string source, string summary, bool isBelief)
        {
            if (string.IsNullOrWhiteSpace(characterId) || string.IsNullOrWhiteSpace(summary)) return;
            if (!Knowledge.TryGetValue(characterId, out CharacterKnowledge kn))
            {
                kn = new CharacterKnowledge { CharacterId = characterId };
                Knowledge[characterId] = kn;
            }
            kn.Entries.Add(new KnowledgeEntry
            {
                EventId = eventId ?? "",
                WorldMinute = Campaign.WorldMinutes,
                Source = string.IsNullOrWhiteSpace(source) ? "memory" : source,
                Summary = summary.Length > 320 ? summary.Substring(0, 320) : summary,
                IsBelief = isBelief
            });
            while (kn.Entries.Count > 32)
                kn.Entries.RemoveAt(0);
        }

        public EpisodeRecord EnsureActiveEpisode(string situationId, string title, string fingerprint)
        {
            lock (_sync)
            {
                foreach (EpisodeRecord existing in Episodes.Values)
                {
                    if (!existing.IsClosed &&
                        (string.Equals(existing.SituationId, situationId, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(existing.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase)))
                        return existing;
                }
                string id = "ep." + (Episodes.Count + 1).ToString("D3");
                var created = new EpisodeRecord
                {
                    Id = id,
                    SituationId = situationId ?? "",
                    Title = string.IsNullOrWhiteSpace(title) ? "Active Challenge" : title,
                    Fingerprint = string.IsNullOrWhiteSpace(fingerprint) ? id : fingerprint,
                    OpenedMinute = Campaign.WorldMinutes,
                    IsClosed = false
                };
                Episodes[id] = created;
                return created;
            }
        }

        public int CloseEpisodeAndAward(string episodeId, bool objectiveCompleted, bool discoveryMade, params string[] contributorIds)
        {
            lock (_sync)
            {
                if (!Episodes.TryGetValue(episodeId, out EpisodeRecord ep) || ep.IsClosed)
                    return 0;
                foreach (string cid in contributorIds)
                {
                    if (string.IsNullOrWhiteSpace(cid)) continue;
                    ep.Contributors.Add(cid);
                    if (objectiveCompleted) ep.ObjectiveContributors.Add(cid);
                    if (discoveryMade) ep.DiscoveryContributors.Add(cid);
                }
                ep.IsClosed = true;
                ep.ClosedMinute = Campaign.WorldMinutes;

                int playerAward = 0;
                foreach (string cid in ep.Contributors)
                {
                    if (!Characters.TryGetValue(cid, out CharacterRecord entity)) continue;
                    int xp = ProgressionKernel.AwardEpisodeXp(entity, ep, AwardLedger, ChallengeCooldowns);
                    if (string.Equals(cid, Campaign.PlayerEntityId, StringComparison.OrdinalIgnoreCase))
                        playerAward = xp;
                }
                Campaign.Revision++;
                return playerAward;
            }
        }

        public void AdvanceTime(int minutes)
        {
            if (minutes <= 0) return;
            lock (_sync)
            {
                Campaign.WorldMinutes += minutes;
                Campaign.Revision++;
            }
        }

        /// <summary>Builds a strictly scoped view for an NPC so private/unwitnessed facts never leak.</summary>
        public JObject BuildCharacterAuthorizedView(string characterId)
        {
            lock (_sync)
            {
                if (!Characters.TryGetValue(characterId, out CharacterRecord self))
                    return new JObject { ["error"] = "character_not_found" };

                Regions.TryGetValue(self.RegionId, out RegionRecord region);
                var nearby = new JArray();
                foreach (CharacterRecord other in Characters.Values)
                {
                    if (other.Id != self.Id && string.Equals(other.RegionId, self.RegionId, StringComparison.OrdinalIgnoreCase))
                    {
                        nearby.Add(new JObject
                        {
                            ["id"] = other.Id,
                            ["name"] = other.Name,
                            ["role"] = other.Role,
                            ["mood"] = other.Mood,
                            ["defeated"] = other.IsDefeated
                        });
                    }
                }

                var memories = new JArray();
                if (Knowledge.TryGetValue(characterId, out CharacterKnowledge kn))
                {
                    int start = Math.Max(0, kn.Entries.Count - 10);
                    for (int i = start; i < kn.Entries.Count; i++)
                    {
                        KnowledgeEntry e = kn.Entries[i];
                        memories.Add(new JObject
                        {
                            ["source"] = e.Source,
                            ["belief"] = e.IsBelief,
                            ["summary"] = e.Summary
                        });
                    }
                }

                var relObj = new JObject();
                foreach (KeyValuePair<string, RelationshipState> kv in self.Relationships)
                {
                    relObj[kv.Key] = new JObject
                    {
                        ["trust"] = kv.Value.Trust,
                        ["fear"] = kv.Value.Fear,
                        ["note"] = kv.Value.Note
                    };
                }

                var inv = new JArray();
                foreach (string itemId in self.InventoryItemIds)
                {
                    if (Items.TryGetValue(itemId, out ItemRecord item))
                        inv.Add(new JObject { ["id"] = item.Id, ["name"] = item.Name });
                }

                return new JObject
                {
                    ["worldTheme"] = Campaign.WorldTheme,
                    ["worldPremise"] = Campaign.Premise,
                    ["worldTime"] = FormatWorldTime(Campaign.WorldMinutes),
                    ["self"] = new JObject
                    {
                        ["id"] = self.Id,
                        ["name"] = self.Name,
                        ["role"] = self.Role,
                        ["personality"] = new JArray(self.Personality),
                        ["goals"] = new JArray(self.Goals),
                        ["mood"] = self.Mood,
                        ["inventory"] = inv,
                        ["relationships"] = relObj
                    },
                    ["region"] = region == null ? null : new JObject
                    {
                        ["id"] = region.Id,
                        ["name"] = region.Name,
                        ["summary"] = region.Summary
                    },
                    ["nearbyPeople"] = nearby,
                    ["memories"] = memories
                };
            }
        }

        /// <summary>Builds a revealable-only view for player-facing narration (never includes hidden secrets).</summary>
        public JObject BuildRevealableNarratorView(int recentEventCount = 8)
        {
            lock (_sync)
            {
                RegionRecord reg = CurrentRegion;
                CharacterRecord player = Player;
                var visibleEvents = new JArray();
                for (int i = Events.Count - 1; i >= 0 && visibleEvents.Count < recentEventCount; i--)
                {
                    if (Events[i].RevealableToPlayer)
                        visibleEvents.Insert(0, Events[i].Summary);
                }

                var locals = new JArray();
                if (reg != null)
                {
                    foreach (CharacterRecord c in Characters.Values)
                    {
                        if (c.Id != Campaign.PlayerEntityId && string.Equals(c.RegionId, reg.Id, StringComparison.OrdinalIgnoreCase))
                            locals.Add($"{c.Name} ({c.Role}, mood: {c.Mood}{(c.IsDefeated ? ", incapacitated" : "")})");
                    }
                }

                var activeSituations = new JArray();
                foreach (SituationRecord sit in Situations.Values)
                {
                    if (!IsRegionDiscovered(sit.RegionId)) continue; // authored ahead, not visited
                    if (activeSituations.Count >= 6) break;
                    if (sit.Status == SituationStatus.Active || sit.Status == SituationStatus.Changed)
                        activeSituations.Add($"{sit.Title}: {sit.Description}");
                }

                return new JObject
                {
                    ["theme"] = Campaign.WorldTheme,
                    ["premise"] = Campaign.Premise,
                    ["companionName"] = Campaign.CompanionName,
                    ["playerName"] = player?.Name ?? Campaign.PlayerName,
                    ["time"] = FormatWorldTime(Campaign.WorldMinutes),
                    ["region"] = reg?.Name ?? "",
                    ["regionSummary"] = reg?.Summary ?? "",
                    ["inhabitants"] = locals,
                    ["situations"] = activeSituations,
                    ["recentEvents"] = visibleEvents
                };
            }
        }

        public static string FormatWorldTime(long totalMinutes)
        {
            long day = totalMinutes / (24 * 60) + 1;
            long rem = totalMinutes % (24 * 60);
            if (rem < 0) rem += 24 * 60;
            long hour = rem / 60;
            long min = rem % 60;
            return $"Day {day}, {hour:D2}:{min:D2}";
        }

        public static string SlugId(string prefix, string rawName, int fallbackIndex = 1)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(rawName))
            {
                foreach (char c in rawName.Trim().ToLowerInvariant())
                {
                    if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                        sb.Append(c);
                    else if (sb.Length > 0 && sb[sb.Length - 1] != '-')
                        sb.Append('-');
                }
            }
            string slug = sb.ToString().Trim('-');
            if (string.IsNullOrEmpty(slug)) slug = "entry-" + fallbackIndex;
            if (slug.Length > 28) slug = slug.Substring(0, 28).TrimEnd('-');
            string prefixDot = prefix + ".";
            return prefixDot + slug;
        }

        public static string UniqueSlugId<T>(string prefix, string rawName, IDictionary<string, T> existing, int fallbackIndex = 1)
        {
            string baseId = SlugId(prefix, rawName, fallbackIndex);
            if (existing == null || !existing.ContainsKey(baseId)) return baseId;
            int n = 2;
            while (existing.ContainsKey(baseId + "-" + n)) n++;
            return baseId + "-" + n;
        }

        /// <summary>
        /// Strips raw tool-call XML/JSON artifacts, thinking blocks, and code fences from
        /// untrusted LLM prose so HUD banners, event logs, and TTS speech stay clean.
        /// </summary>
        public static string SanitizeAssistantProse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string text = raw;
            text = RemoveSpanCaseInsensitive(text, "<tool_call>", "</tool_call>");
            text = RemoveSpanCaseInsensitive(text, "<think>", "</think>");
            text = RemoveSpanCaseInsensitive(text, "<function=", "</function>");
            text = RemoveSpanCaseInsensitive(text, "```", "```");

            // Also strip dangling unclosed <tool_call> or <function= tails
            int danglingTool = text.IndexOf("<tool_call", StringComparison.OrdinalIgnoreCase);
            if (danglingTool >= 0) text = text.Substring(0, danglingTool);
            int danglingFn = text.IndexOf("<function=", StringComparison.OrdinalIgnoreCase);
            if (danglingFn >= 0) text = text.Substring(0, danglingFn);

            var sb = new StringBuilder(text.Length);
            bool prevSpace = false;
            foreach (char c in text)
            {
                if (c == '\r') continue;
                if (char.IsControl(c) && c != '\n' && c != '\t') continue;
                // Replace common mojibake-prone smart punctuation & checkbox glyphs cleanly for IMGUI/TTS
                if (c == '\u2014' || c == '\u2013') { sb.Append(" - "); prevSpace = true; continue; }
                if (c == '\u2018' || c == '\u2019') { sb.Append('\''); prevSpace = false; continue; }
                if (c == '\u201C' || c == '\u201D') { sb.Append('"'); prevSpace = false; continue; }
                if (c == '\u25A1' || c == '\u2610' || c == '\u2611' || c == '\u2713') continue;
                if (c == ' ' || c == '\t')
                {
                    if (!prevSpace) sb.Append(' ');
                    prevSpace = true;
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
            }
            return sb.ToString().Trim();
        }

        private static string RemoveSpanCaseInsensitive(string input, string openTag, string closeTag)
        {
            string current = input;
            int guard = 0;
            while (guard++ < 16)
            {
                int start = current.IndexOf(openTag, StringComparison.OrdinalIgnoreCase);
                if (start < 0) break;
                int end = current.IndexOf(closeTag, start + openTag.Length, StringComparison.OrdinalIgnoreCase);
                if (end < 0)
                {
                    current = current.Substring(0, start);
                    break;
                }
                current = current.Remove(start, (end + closeTag.Length) - start);
            }
            return current;
        }

        public static ColorRgbData SeededColor(string label, uint seed, float minVal = 0.42f, float maxVal = 0.85f)
        {
            byte[] bytes;
            using (SHA256 sha = SHA256.Create())
                bytes = sha.ComputeHash(Encoding.UTF8.GetBytes((label ?? "box").ToLowerInvariant() + ":" + seed));
            float h = ((bytes[0] << 8 | bytes[1]) % 360) / 360f;
            float s = 0.45f + (bytes[2] / 255f) * 0.35f;
            float v = minVal + (bytes[3] / 255f) * (maxVal - minVal);
            HsvToRgb(h, s, v, out float r, out float g, out float b);
            return new ColorRgbData(r, g, b);
        }

        private static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
        {
            int i = (int)Math.Floor(h * 6f);
            float f = h * 6f - i;
            float p = v * (1f - s);
            float q = v * (1f - f * s);
            float t = v * (1f - (1f - f) * s);
            switch (i % 6)
            {
                case 0: r = v; g = t; b = p; break;
                case 1: r = q; g = v; b = p; break;
                case 2: r = p; g = v; b = t; break;
                case 3: r = p; g = q; b = v; break;
                case 4: r = t; g = p; b = v; break;
                default: r = v; g = p; b = q; break;
            }
        }

        // ---------------- Atomic Save & Load ----------------

        private const string SnapshotsSubfolder = "snapshots";
        private const int MaxSnapshotsPerSlot = 20;

        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Include
        };

        public void SaveToDisk(string folderOverride = null)
        {
            lock (_sync)
            {
                string root = string.IsNullOrWhiteSpace(folderOverride) ? SaveFolder : folderOverride;
                if (string.IsNullOrWhiteSpace(root))
                    throw new InvalidOperationException("SaveFolder is not set.");
                SaveFolder = ResolveStorySlotFolder(root);
                Campaign.Revision = Math.Max(1, Campaign.Revision + 1);
                Campaign.UpdatedUtc = DateTime.UtcNow.ToString("O");

                WriteBundleAtPath(SaveFolder);

                string snapshotsRoot = Path.Combine(SaveFolder, SnapshotsSubfolder);
                Directory.CreateDirectory(snapshotsRoot);
                string snapshotId = BuildUniqueSnapshotId(snapshotsRoot, Campaign.Revision);
                string snapshotStaging = Path.Combine(snapshotsRoot, ".tmp-" + Guid.NewGuid().ToString("N"));
                try
                {
                    WriteBundleAtPath(snapshotStaging);
                    Directory.Move(snapshotStaging, Path.Combine(snapshotsRoot, snapshotId));
                }
                finally
                {
                    if (Directory.Exists(snapshotStaging))
                    {
                        try { Directory.Delete(snapshotStaging, recursive: true); }
                        catch (Exception) { }
                    }
                }

                PruneSnapshots(snapshotsRoot, MaxSnapshotsPerSlot);
            }
        }

        private void WriteBundleAtPath(string targetRoot)
        {
            Directory.CreateDirectory(targetRoot);
            Directory.CreateDirectory(Path.Combine(targetRoot, "rules"));
            Directory.CreateDirectory(Path.Combine(targetRoot, "world", "regions"));
            Directory.CreateDirectory(Path.Combine(targetRoot, "characters"));
            Directory.CreateDirectory(Path.Combine(targetRoot, "items"));
            Directory.CreateDirectory(Path.Combine(targetRoot, "situations"));
            Directory.CreateDirectory(Path.Combine(targetRoot, "knowledge"));
            Directory.CreateDirectory(Path.Combine(targetRoot, "events"));

            WriteAtomicJson(Path.Combine(targetRoot, "campaign.json"), Campaign);
            WriteAtomicJson(Path.Combine(targetRoot, "rules", "manifest.json"), Manifest);

            CleanDirectoryJson(Path.Combine(targetRoot, "world", "regions"), Regions.Keys);
            foreach (RegionRecord reg in Regions.Values)
                WriteAtomicJson(Path.Combine(targetRoot, "world", "regions", SafeFileName(reg.Id) + ".json"), reg);

            CleanDirectoryJson(Path.Combine(targetRoot, "characters"), Characters.Keys);
            foreach (CharacterRecord ch in Characters.Values)
                WriteAtomicJson(Path.Combine(targetRoot, "characters", SafeFileName(ch.Id) + ".json"), ch);

            CleanDirectoryJson(Path.Combine(targetRoot, "items"), Items.Keys);
            foreach (ItemRecord item in Items.Values)
                WriteAtomicJson(Path.Combine(targetRoot, "items", SafeFileName(item.Id) + ".json"), item);

            CleanDirectoryJson(Path.Combine(targetRoot, "situations"), Situations.Keys);
            foreach (SituationRecord sit in Situations.Values)
                WriteAtomicJson(Path.Combine(targetRoot, "situations", SafeFileName(sit.Id) + ".json"), sit);

            CleanDirectoryJson(Path.Combine(targetRoot, "knowledge"), Knowledge.Keys);
            foreach (CharacterKnowledge kn in Knowledge.Values)
                WriteAtomicJson(Path.Combine(targetRoot, "knowledge", SafeFileName(kn.CharacterId) + ".json"), kn);

            var sb = new StringBuilder();
            foreach (DurableEvent ev in Events)
                sb.AppendLine(JsonConvert.SerializeObject(ev, Formatting.None));
            WriteAtomicText(Path.Combine(targetRoot, "events", "0001.ndjson"), sb.ToString());

            var checkpoint = new JObject
            {
                ["schemaVersion"] = 1,
                ["revision"] = Campaign.Revision,
                ["rngState"] = Rng.State,
                ["episodes"] = JToken.FromObject(Episodes.Values.ToList()),
                ["awardLedger"] = JToken.FromObject(AwardLedger.ToList()),
                ["challengeCooldowns"] = JToken.FromObject(ChallengeCooldowns),
                ["actionLedger"] = JToken.FromObject(ActionLedger.Values.ToList())
            };
            WriteAtomicText(Path.Combine(targetRoot, "checkpoint.json"), checkpoint.ToString(Formatting.Indented));
        }

        public static string ResolveStorySlotFolder(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
                throw new ArgumentException("Save folder path cannot be empty.", nameof(folderPath));
            string full = Path.GetFullPath(folderPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            DirectoryInfo parent = Directory.GetParent(full);
            if (parent != null &&
                string.Equals(parent.Name, SnapshotsSubfolder, StringComparison.OrdinalIgnoreCase) &&
                parent.Parent != null &&
                File.Exists(Path.Combine(parent.Parent.FullName, "campaign.json")))
            {
                return parent.Parent.FullName;
            }
            return full;
        }

        private static string BuildUniqueSnapshotId(string snapshotsRoot, int revision)
        {
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff");
            string baseId = $"{stamp}-r{Math.Max(1, revision):D4}";
            if (!Directory.Exists(Path.Combine(snapshotsRoot, baseId)))
                return baseId;
            int suffix = 2;
            while (Directory.Exists(Path.Combine(snapshotsRoot, baseId + "-" + suffix)))
                suffix++;
            return baseId + "-" + suffix;
        }

        private static void PruneSnapshots(string snapshotsRoot, int maxSnapshots)
        {
            if (!Directory.Exists(snapshotsRoot)) return;
            var dirs = Directory.GetDirectories(snapshotsRoot)
                .Where(d => !Path.GetFileName(d).StartsWith(".", StringComparison.Ordinal))
                .OrderByDescending(Path.GetFileName, StringComparer.Ordinal)
                .ToList();
            for (int i = maxSnapshots; i < dirs.Count; i++)
            {
                try { Directory.Delete(dirs[i], recursive: true); }
                catch (Exception) { }
            }
        }

        public static WorldRepository LoadFromDisk(string saveFolder)
        {
            if (string.IsNullOrWhiteSpace(saveFolder) || !Directory.Exists(saveFolder))
                throw new DirectoryNotFoundException("Save folder does not exist: " + saveFolder);

            string full = Path.GetFullPath(saveFolder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string slotRoot = ResolveStorySlotFolder(full);
            var repo = new WorldRepository { SaveFolder = slotRoot };

            repo.Campaign = JsonConvert.DeserializeObject<CampaignData>(
                File.ReadAllText(Path.Combine(full, "campaign.json"), Encoding.UTF8))
                ?? throw new InvalidDataException("Invalid campaign.json");

            repo.Manifest = JsonConvert.DeserializeObject<RulesManifest>(
                File.ReadAllText(Path.Combine(full, "rules", "manifest.json"), Encoding.UTF8))
                ?? throw new InvalidDataException("Invalid manifest.json");
            ProgressionKernel.ValidateManifest(repo.Manifest);

            foreach (string file in Directory.GetFiles(Path.Combine(full, "world", "regions"), "*.json"))
            {
                RegionRecord reg = JsonConvert.DeserializeObject<RegionRecord>(File.ReadAllText(file, Encoding.UTF8));
                if (reg != null) repo.Regions[reg.Id] = reg;
            }
            foreach (string file in Directory.GetFiles(Path.Combine(full, "characters"), "*.json"))
            {
                CharacterRecord ch = JsonConvert.DeserializeObject<CharacterRecord>(File.ReadAllText(file, Encoding.UTF8));
                if (ch != null) repo.Characters[ch.Id] = ch;
            }
            foreach (string file in Directory.GetFiles(Path.Combine(full, "items"), "*.json"))
            {
                ItemRecord it = JsonConvert.DeserializeObject<ItemRecord>(File.ReadAllText(file, Encoding.UTF8));
                if (it != null) repo.Items[it.Id] = it;
            }
            foreach (string file in Directory.GetFiles(Path.Combine(full, "situations"), "*.json"))
            {
                SituationRecord sit = JsonConvert.DeserializeObject<SituationRecord>(File.ReadAllText(file, Encoding.UTF8));
                if (sit != null) repo.Situations[sit.Id] = sit;
            }
            foreach (string file in Directory.GetFiles(Path.Combine(full, "knowledge"), "*.json"))
            {
                CharacterKnowledge kn = JsonConvert.DeserializeObject<CharacterKnowledge>(File.ReadAllText(file, Encoding.UTF8));
                if (kn != null) repo.Knowledge[kn.CharacterId] = kn;
            }

            string eventsPath = Path.Combine(full, "events", "0001.ndjson");
            if (File.Exists(eventsPath))
            {
                foreach (string line in File.ReadAllLines(eventsPath, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    DurableEvent ev = JsonConvert.DeserializeObject<DurableEvent>(line);
                    if (ev != null) repo.Events.Add(ev);
                }
            }

            string checkpointPath = Path.Combine(full, "checkpoint.json");
            if (File.Exists(checkpointPath))
            {
                JObject cp = JObject.Parse(File.ReadAllText(checkpointPath, Encoding.UTF8));
                uint rngState = (uint?)cp["rngState"] ?? repo.Campaign.Seed;
                repo.Rng = new DeterministicRng(rngState);
                if (cp["episodes"] is JArray eps)
                {
                    foreach (JToken tok in eps)
                    {
                        EpisodeRecord ep = tok.ToObject<EpisodeRecord>();
                        if (ep != null) repo.Episodes[ep.Id] = ep;
                    }
                }
                if (cp["awardLedger"] is JArray awards)
                {
                    foreach (JToken tok in awards)
                        repo.AwardLedger.Add((string)tok);
                }
                if (cp["challengeCooldowns"] is JObject cds)
                {
                    foreach (JProperty prop in cds.Properties())
                        repo.ChallengeCooldowns[prop.Name] = (long)prop.Value;
                }
                if (cp["actionLedger"] is JArray actions)
                {
                    foreach (JToken tok in actions)
                    {
                        ActionLedgerEntry entry = tok.ToObject<ActionLedgerEntry>();
                        if (entry != null) repo.ActionLedger[entry.ActionKey] = entry;
                    }
                }
            }
            else
            {
                repo.Rng = new DeterministicRng(repo.Campaign.Seed);
            }

            repo.SceneVersion = 1;
            return repo;
        }

        public static List<SaveSlotSummary> ListSaveSlots(string persistentDataRoot, string savesDirectoryOverride = null)
        {
            var bySaveId = new Dictionary<string, SaveSlotSummary>(StringComparer.OrdinalIgnoreCase);
            string savesDir = string.IsNullOrWhiteSpace(savesDirectoryOverride)
                ? Path.Combine(persistentDataRoot, "RpgSaves")
                : Path.GetFullPath(savesDirectoryOverride);
            if (!Directory.Exists(savesDir)) return new List<SaveSlotSummary>();

            foreach (string dir in Directory.GetDirectories(savesDir))
            {
                if (!TryReadBundleSummary(dir, out CampaignData c, out string regName))
                    continue;

                string slotKey = string.IsNullOrWhiteSpace(c.SaveId) ? Path.GetFileName(dir) : c.SaveId;
                List<SaveHistoryEntry> history = BuildSlotHistory(dir, c, regName);
                var candidate = new SaveSlotSummary
                {
                    SaveId = slotKey,
                    FolderPath = dir,
                    PlayerName = c.PlayerName,
                    WorldTheme = c.WorldTheme,
                    CurrentRegionName = regName,
                    WorldMinutes = c.WorldMinutes,
                    UpdatedUtc = c.UpdatedUtc,
                    History = history
                };
                candidate.AllSlotFolders.Add(Path.GetFullPath(dir));

                if (bySaveId.TryGetValue(slotKey, out SaveSlotSummary existing))
                {
                    if (string.CompareOrdinal(candidate.UpdatedUtc, existing.UpdatedUtc) > 0)
                    {
                        MergeHistoryInto(candidate.History, existing.History);
                        foreach (string p in existing.AllSlotFolders)
                            candidate.AllSlotFolders.Add(p);
                        bySaveId[slotKey] = candidate;
                    }
                    else
                    {
                        MergeHistoryInto(existing.History, candidate.History);
                        foreach (string p in candidate.AllSlotFolders)
                            existing.AllSlotFolders.Add(p);
                    }
                }
                else
                {
                    bySaveId[slotKey] = candidate;
                }
            }

            List<SaveSlotSummary> list = bySaveId.Values.ToList();
            list.Sort((a, b) => string.CompareOrdinal(b.UpdatedUtc, a.UpdatedUtc));
            return list;
        }

        private static bool TryReadBundleSummary(string bundleDir, out CampaignData campaign, out string regionName)
        {
            campaign = null;
            regionName = "";
            string campaignFile = Path.Combine(bundleDir, "campaign.json");
            string checkpointFile = Path.Combine(bundleDir, "checkpoint.json");
            if (!File.Exists(campaignFile) || !File.Exists(checkpointFile))
                return false;
            try
            {
                campaign = JsonConvert.DeserializeObject<CampaignData>(File.ReadAllText(campaignFile, Encoding.UTF8));
                if (campaign == null) return false;
                regionName = campaign.CurrentRegionId ?? "";
                string regPath = Path.Combine(bundleDir, "world", "regions", SafeFileName(campaign.CurrentRegionId) + ".json");
                if (File.Exists(regPath))
                {
                    RegionRecord r = JsonConvert.DeserializeObject<RegionRecord>(File.ReadAllText(regPath, Encoding.UTF8));
                    if (r != null && !string.IsNullOrEmpty(r.Name))
                        regionName = r.Name;
                }
                return true;
            }
            catch (Exception)
            {
                campaign = null;
                regionName = "";
                return false;
            }
        }

        private static List<SaveHistoryEntry> BuildSlotHistory(string slotDir, CampaignData latestCampaign, string latestRegionName)
        {
            var entries = new List<SaveHistoryEntry>();
            string snapshotsDir = Path.Combine(slotDir, SnapshotsSubfolder);
            if (Directory.Exists(snapshotsDir))
            {
                foreach (string snapDir in Directory.GetDirectories(snapshotsDir))
                {
                    string snapName = Path.GetFileName(snapDir);
                    if (snapName.StartsWith(".", StringComparison.Ordinal)) continue;
                    if (!TryReadBundleSummary(snapDir, out CampaignData sc, out string sReg)) continue;
                    entries.Add(new SaveHistoryEntry
                    {
                        SnapshotId = snapName,
                        FolderPath = snapDir,
                        Revision = sc.Revision,
                        CurrentRegionName = sReg,
                        WorldMinutes = sc.WorldMinutes,
                        UpdatedUtc = sc.UpdatedUtc,
                        IsLatest = false
                    });
                }
            }

            entries.Sort(CompareHistoryNewestFirst);

            if (entries.Count == 0 ||
                entries[0].Revision != latestCampaign.Revision ||
                !string.Equals(entries[0].UpdatedUtc, latestCampaign.UpdatedUtc, StringComparison.Ordinal))
            {
                entries.Insert(0, new SaveHistoryEntry
                {
                    SnapshotId = "latest",
                    FolderPath = slotDir,
                    Revision = latestCampaign.Revision,
                    CurrentRegionName = latestRegionName,
                    WorldMinutes = latestCampaign.WorldMinutes,
                    UpdatedUtc = latestCampaign.UpdatedUtc,
                    IsLatest = true
                });
            }
            else
            {
                entries[0].IsLatest = true;
            }

            return entries;
        }

        private static void MergeHistoryInto(List<SaveHistoryEntry> target, List<SaveHistoryEntry> extra)
        {
            var seenPaths = new HashSet<string>(target.Select(h => Path.GetFullPath(h.FolderPath)), StringComparer.OrdinalIgnoreCase);
            foreach (SaveHistoryEntry item in extra)
            {
                string full = Path.GetFullPath(item.FolderPath);
                if (seenPaths.Add(full))
                    target.Add(item);
            }
            target.Sort(CompareHistoryNewestFirst);
            for (int i = 0; i < target.Count; i++)
                target[i].IsLatest = i == 0;
        }

        private static int CompareHistoryNewestFirst(SaveHistoryEntry a, SaveHistoryEntry b)
        {
            int byTime = string.CompareOrdinal(b.UpdatedUtc, a.UpdatedUtc);
            if (byTime != 0) return byTime;
            return b.Revision.CompareTo(a.Revision);
        }

        public static bool DeleteSaveSlot(SaveSlotSummary slot)
        {
            if (slot == null) return false;
            bool any = false;
            if (slot.AllSlotFolders.Count > 0)
            {
                foreach (string folder in slot.AllSlotFolders)
                {
                    if (DeleteSaveSlot(folder))
                        any = true;
                }
            }
            if (DeleteSaveSlot(slot.FolderPath))
                any = true;
            return any;
        }

        public static bool DeleteSaveSlot(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                return false;
            string full = ResolveStorySlotFolder(folderPath);
            if (!Directory.Exists(full) || !File.Exists(Path.Combine(full, "campaign.json")))
                return false;
            Directory.Delete(full, recursive: true);
            return true;
        }

        private static void CleanDirectoryJson(string directory, IEnumerable<string> activeIds)
        {
            var keep = new HashSet<string>(activeIds.Select(id => SafeFileName(id) + ".json"), StringComparer.OrdinalIgnoreCase);
            foreach (string existing in Directory.GetFiles(directory, "*.json"))
            {
                if (!keep.Contains(Path.GetFileName(existing)))
                    File.Delete(existing);
            }
        }

        private static string SafeFileName(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "unnamed";
            var sb = new StringBuilder(id.Length);
            foreach (char c in id)
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_')
                    sb.Append(c);
                else
                    sb.Append('_');
            }
            return sb.ToString();
        }

        private static void WriteAtomicJson(string path, object value)
        {
            WriteAtomicText(path, JsonConvert.SerializeObject(value, JsonSettings));
        }

        private static void WriteAtomicText(string path, string content)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, content, new UTF8Encoding(false));
            if (File.Exists(path))
            {
                File.Replace(temp, path, null);
            }
            else
            {
                File.Move(temp, path);
            }
        }
    }
}
