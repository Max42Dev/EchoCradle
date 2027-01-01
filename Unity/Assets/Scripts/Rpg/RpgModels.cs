using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace EchoCradle.Rpg
{
    public sealed class CampaignData
    {
        public int SchemaVersion { get; set; } = 1;
        public string SaveId { get; set; } = "";
        public uint Seed { get; set; }
        public int TimelineEpoch { get; set; } = 1;
        public int Revision { get; set; } = 1;
        public long WorldMinutes { get; set; } = 480; // 08:00 Day 1
        public string PlayerName { get; set; } = "";
        public string CompanionName { get; set; } = "Echo";
        /// <summary>The world the player asked for, in the player's words.</summary>
        public string WorldTheme { get; set; } = "";
        /// <summary>How every picture of this world is drawn: no places, no things. Written by <see cref="ArtDirector"/>.</summary>
        public string ArtStyle { get; set; } = "";
        /// <summary>The <see cref="WorldTheme"/> the art style was written for; after a change a new one is written.</summary>
        public string ArtStyleTheme { get; set; } = "";
        /// <summary>The same style in a paragraph (texts); empty uses <see cref="WorldTheme"/>.</summary>
        public string WorldStyleLong { get; set; } = "";
        public string Tone { get; set; } = "grounded adventure";
        /// <summary>The plot hook everyone in the world knows; not about the player.</summary>
        public string Premise { get; set; } = "";
        /// <summary>Why the player character is here and what it carries; other characters do not know it.</summary>
        public string PlayerStory { get; set; } = "";
        public string PlayerConcept { get; set; } = "";
        public string CurrentRegionId { get; set; } = "";
        public string PlayerEntityId { get; set; } = "player.main";
        public int DirectorEventCursor { get; set; }
        public string CreatedUtc { get; set; } = "";
        public string UpdatedUtc { get; set; } = "";
    }

    public sealed class RulesManifest
    {
        public int SchemaVersion { get; set; } = 1;
        public string ManifestId { get; set; } = "manifest.main";
        public int Revision { get; set; } = 1;
        public List<AttributeDefinition> Attributes { get; set; } = new List<AttributeDefinition>();
        /// <summary>The attribute that stands for bodily strength in this world; empty in worlds made without one.</summary>
        public string StrengthAttributeId { get; set; } = "";
        public List<SkillDefinition> Skills { get; set; } = new List<SkillDefinition>();
        public List<ResourceDefinition> Resources { get; set; } = new List<ResourceDefinition>();
        public Dictionary<string, string> Aliases { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class AttributeDefinition
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
    }

    public sealed class SkillDefinition
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string GoverningAttributeId { get; set; } = "";
        public List<string> ActionTags { get; set; } = new List<string>();
        public bool AllowUntrained { get; set; } = true;
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum RecoveryProfile
    {
        Rest,
        Supply,
        Event
    }

    public sealed class ResourceDefinition
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string GoverningAttributeId { get; set; } = "";
        public bool IsIntegrity { get; set; }
        public RecoveryProfile Recovery { get; set; } = RecoveryProfile.Rest;
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum EntityKind
    {
        Player,
        Npc,
        Monster
    }

    /// <summary>
    /// How a character's body is built, independent of NPC/monster: a humanoid gets the character
    /// toolchain (standing figure, rig and animations), a creature (beast, serpent, swarm, slime,
    /// plant...) is generated and placed like an object and stays static.
    /// </summary>
    public enum BodyShape
    {
        Humanoid,
        Creature
    }

    public sealed class Vec3Data
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }

        public Vec3Data() { }

        public Vec3Data(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    public sealed class ColorRgbData
    {
        public float R { get; set; } = 0.5f;
        public float G { get; set; } = 0.6f;
        public float B { get; set; } = 0.7f;

        public ColorRgbData() { }

        public ColorRgbData(float r, float g, float b)
        {
            R = r;
            G = g;
            B = b;
        }
    }

    public sealed class SkillState
    {
        public bool Discovered { get; set; }
        public bool Available { get; set; }
        public string AccessEvidence { get; set; } = "";
        public int Rank { get; set; }
        public bool Usable { get; set; } = true;
        public int PracticeAttempts { get; set; }
        public List<string> PracticeEpisodes { get; set; } = new List<string>();
        public int InstructionHoursSinceRank { get; set; }
        public bool MilestoneSinceRank { get; set; }
    }

    public sealed class ResourcePoolState
    {
        public int Current { get; set; }
        public int Maximum { get; set; }
        public long LastShortRestMinute { get; set; } = -10000;
        public long LastFullRestMinute { get; set; } = -10000;
    }

    public sealed class ProgressionState
    {
        public int Level { get; set; } = 1;
        public int Xp { get; set; }
        public int AttributePoints { get; set; }
        public int LearningPoints { get; set; }
        public Dictionary<string, int> Attributes { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, SkillState> Skills { get; set; } = new Dictionary<string, SkillState>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ResourcePoolState> Resources { get; set; } = new Dictionary<string, ResourcePoolState>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class RelationshipState
    {
        public int Trust { get; set; }
        public int Fear { get; set; }
        public string Note { get; set; } = "";
    }

    public sealed class CharacterRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public string Id { get; set; } = "";
        public int Revision { get; set; } = 1;
        public EntityKind Kind { get; set; } = EntityKind.Npc;
        public BodyShape Body { get; set; } = BodyShape.Humanoid;
        public string Name { get; set; } = "";
        public string Role { get; set; } = "";
        /// <summary>What one sees of them, for the picture; empty for the player and in older saves.</summary>
        public string Look { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Personality { get; set; } = new List<string>();
        public List<string> Goals { get; set; } = new List<string>();
        public string Mood { get; set; } = "calm";
        public bool IsHostile { get; set; }
        public bool IsDefeated { get; set; }
        public string RegionId { get; set; } = "";
        public Vec3Data Position { get; set; } = new Vec3Data(0f, 0f, 0f);
        /// <summary>Heading in degrees (0 = +Z, clockwise seen from above); the player's is restored on load.</summary>
        public float FacingYaw { get; set; }
        public Vec3Data Scale { get; set; } = new Vec3Data(0.9f, 1.8f, 0.7f);
        public ColorRgbData Color { get; set; } = new ColorRgbData(0.35f, 0.65f, 0.85f);
        public List<string> InventoryItemIds { get; set; } = new List<string>();
        public Dictionary<string, RelationshipState> Relationships { get; set; } = new Dictionary<string, RelationshipState>(StringComparer.OrdinalIgnoreCase);
        public ProgressionState Progression { get; set; } = new ProgressionState();
    }

    public sealed class KnowledgeEntry
    {
        public string EventId { get; set; } = "";
        public long WorldMinute { get; set; }
        /// <summary>Where the character was when learning it.</summary>
        public string RegionId { get; set; } = "";
        public string Source { get; set; } = "witnessed";
        public string Summary { get; set; } = "";
        public bool IsBelief { get; set; }
    }

    public sealed class CharacterKnowledge
    {
        public string CharacterId { get; set; } = "";
        /// <summary>Everything the character learned; never trimmed.</summary>
        public List<KnowledgeEntry> Entries { get; set; } = new List<KnowledgeEntry>();
        public RollingSummary Summary { get; set; } = new RollingSummary();
    }

    /// <summary>
    /// Short version of the first <see cref="Covered"/> entries of a list that keeps growing. The
    /// entries themselves stay stored; prompts use this text plus the entries after it.
    /// </summary>
    public sealed class RollingSummary
    {
        public string Text { get; set; } = "";
        public int Covered { get; set; }
    }

    public sealed class ConversationTurn
    {
        /// <summary>Game time when it was said.</summary>
        public long WorldMinute { get; set; }
        /// <summary>Where it was said; empty for the interview, which is before the game world.</summary>
        public string RegionId { get; set; } = "";
        /// <summary>Name of that place at the time.</summary>
        public string Place { get; set; } = "";
        public bool FromPlayer { get; set; }
        public string Text { get; set; } = "";
    }

    /// <summary>Every word said between one player and one partner (a character, the narrator, ...).</summary>
    public sealed class ConversationRecord
    {
        public const string NarratorId = "narrator";
        public const string GodId = "god";
        public const string InterviewId = "interview";

        /// <summary>See <see cref="WorldRepository.TalkId"/>: a character ID or one of the constants above, for further players with theirs.</summary>
        public string Id { get; set; } = "";
        public List<ConversationTurn> Turns { get; set; } = new List<ConversationTurn>();
        public RollingSummary Summary { get; set; } = new RollingSummary();
    }

    /// <summary>The story beyond the event journal: what is planned, and the short version of what happened.</summary>
    public sealed class StoryRecord
    {
        public int SchemaVersion { get; set; } = 1;
        /// <summary>Created in the background and not told to the player.</summary>
        public string Hidden { get; set; } = "";
        /// <summary>Short version of the events the player knows about.</summary>
        public RollingSummary Revealed { get; set; } = new RollingSummary();
    }

    /// <summary>An earlier version of a situation, kept when it changes.</summary>
    public sealed class SituationChange
    {
        public long WorldMinute { get; set; }
        public string Description { get; set; } = "";
        public SituationStatus Status { get; set; }
    }

    /// <summary>A record that left the world (used up, deleted), kept with the save.</summary>
    public sealed class RemovedRecord
    {
        public long WorldMinute { get; set; }
        public string Kind { get; set; } = "";
        public Newtonsoft.Json.Linq.JObject Record { get; set; }
    }

    /// <summary>How big an item is and its form; <see cref="ItemMeasures"/> says what that means in the bag.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum ItemSize
    {
        /// <summary>Nobody said it (older save, bad answer): a sensible size is used.</summary>
        Unknown,
        Tiny,
        Small,
        Medium,
        Large,
        Huge,
        /// <summary>Thin, about as long as a forearm.</summary>
        Rod,
        /// <summary>Thin, as long as a leg or longer.</summary>
        Pole
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum ItemWeight
    {
        /// <summary>Nobody said it (older save, bad answer): a sensible weight is used.</summary>
        Unknown,
        VeryLight,
        Light,
        Normal,
        Heavy,
        VeryHeavy
    }

    /// <summary>Where an item lies in the player's bag: its upper left square, and whether it is turned on its side.</summary>
    public sealed class BagSpot
    {
        public int X { get; set; }
        public int Y { get; set; }
        public bool Turned { get; set; }
    }

    public sealed class ItemRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Tags { get; set; } = new List<string>();
        public int CheckModifier { get; set; }
        public bool Consumable { get; set; }
        public int RestoreAmount { get; set; }
        public string RestoreResourceId { get; set; } = "";
        public string OwnerEntityId { get; set; } = ""; // empty if lying in region
        public string RegionId { get; set; } = "";
        public Vec3Data Position { get; set; } = new Vec3Data();
        public ColorRgbData Color { get; set; } = new ColorRgbData(0.85f, 0.72f, 0.25f);
        public ItemSize Size { get; set; }
        public ItemWeight Weight { get; set; }
        /// <summary>Set while the player carries it. Items on the same spot are one pile.</summary>
        public BagSpot Bag { get; set; }
    }

    public sealed class PropRecord
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public string Description { get; set; } = "";
        public string InteractionHint { get; set; } = "";
        public string LinkedSkillId { get; set; } = "";
        public int Difficulty { get; set; } = 10;
        public bool IsSolid { get; set; } = true;
        public bool IsResolved { get; set; }
        public Vec3Data Position { get; set; } = new Vec3Data();
        public Vec3Data Scale { get; set; } = new Vec3Data(1.5f, 1.5f, 1.5f);
        public ColorRgbData Color { get; set; } = new ColorRgbData(0.5f, 0.5f, 0.55f);
    }

    public sealed class RegionRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public string Id { get; set; } = "";
        public int Revision { get; set; } = 1;
        public uint Seed { get; set; }
        public string Name { get; set; } = "";
        public string Summary { get; set; } = "";
        /// <summary>Which 150 m square of the world this is (see <see cref="WorldAtlas"/>).</summary>
        public int PlaceX { get; set; }
        public int PlaceY { get; set; }
        /// <summary>The map the ground is computed from. Null: flat ground (small tests).</summary>
        public GridMap Map { get; set; }
        /// <summary>Metres from the middle of the place, like all positions here; Y counts from the ground.</summary>
        public Vec3Data SpawnPoint { get; set; } = new Vec3Data();
        public List<PropRecord> Props { get; set; } = new List<PropRecord>();
        /// <summary>Things of the map that do not stand any more where the place was built.</summary>
        public List<MovedThing> MovedThings { get; set; } = new List<MovedThing>();
        /// <summary>
        /// Written ahead of time (the squares around the player) and not entered yet. Such a region, its people, items and situations are hidden from
        /// everything player-facing (journal, narrator, prompts, God Mode) until the first visit.
        /// </summary>
        public bool Unvisited { get; set; }
    }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum SituationStatus
    {
        Proposed,
        Active,
        Changed,
        Resolved,
        Abandoned
    }

    public sealed class SituationRecord
    {
        public int SchemaVersion { get; set; } = 1;
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string RegionId { get; set; } = "";
        public SituationStatus Status { get; set; } = SituationStatus.Active;
        public List<string> ParticipantIds { get; set; } = new List<string>();
        public List<string> Clues { get; set; } = new List<string>();
        public string Stakes { get; set; } = "";
        public string ResolutionSummary { get; set; } = "";
        public List<SituationChange> Earlier { get; set; } = new List<SituationChange>();

        /// <summary>Changes text and status and keeps the previous version.</summary>
        public void Change(string description, SituationStatus status, long worldMinute)
        {
            Earlier.Add(new SituationChange { WorldMinute = worldMinute, Description = Description, Status = Status });
            Description = description;
            Status = status;
        }
    }

    public sealed class EpisodeRecord
    {
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public string SituationId { get; set; } = "";
        public long OpenedMinute { get; set; }
        public long ClosedMinute { get; set; } = -1;
        public bool IsClosed { get; set; }
        public HashSet<string> Contributors { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ObjectiveContributors { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> DiscoveryContributors { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class DurableEvent
    {
        public int Sequence { get; set; }
        public string Id { get; set; } = "";
        public long WorldMinute { get; set; }
        public string Kind { get; set; } = "";
        public string RegionId { get; set; } = "";
        public string ActorId { get; set; } = "";
        public string TargetId { get; set; } = "";
        /// <summary>What a person would remember: plain words, no dice or points.</summary>
        public string Summary { get; set; } = "";
        /// <summary>The full text (whole talk, dice, points) when <see cref="Summary"/> is only a short line; otherwise empty.</summary>
        public string Detail { get; set; } = "";
        public bool RevealableToPlayer { get; set; } = true;
        public List<string> WitnessIds { get; set; } = new List<string>();
    }

    public sealed class ActionLedgerEntry
    {
        public string ActionKey { get; set; } = "";
        public string RequestDigest { get; set; } = "";
        public string ResultJson { get; set; } = "";
        public int CommittedRevision { get; set; }
    }
}
