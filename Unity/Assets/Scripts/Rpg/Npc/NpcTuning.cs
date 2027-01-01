using System.IO;
using System.Text;
using EchoCradle.Prompts;
using Newtonsoft.Json;

namespace EchoCradle.Rpg
{
    /// <summary>Numbers of the NPC behaviour (<c>Assets/Data/Npc.json</c>). Metres, seconds, metres per second.</summary>
    public sealed class NpcTuning
    {
        [JsonProperty(Required = Required.Always)] public float DecisionSeconds { get; private set; }
        /// <summary>So many NPCs may wait for their next decision at the same time.</summary>
        [JsonProperty(Required = Required.Always)] public int DecisionsAtOnce { get; private set; }
        /// <summary>So many talks between NPCs may be written at the same time.</summary>
        [JsonProperty(Required = Required.Always)] public int TalksAtOnce { get; private set; }
        /// <summary>Talking and walking to a thing may take longer than one decision.</summary>
        [JsonProperty(Required = Required.Always)] public float LongestErrandSeconds { get; private set; }
        [JsonProperty(Required = Required.Always)] public double MinShare { get; private set; }
        [JsonProperty(Required = Required.Always)] public float WanderRadius { get; private set; }
        [JsonProperty(Required = Required.Always)] public float WanderSpeed { get; private set; }
        [JsonProperty(Required = Required.Always)] public float WalkSpeed { get; private set; }
        [JsonProperty(Required = Required.Always)] public float RunSpeed { get; private set; }
        [JsonProperty(Required = Required.Always)] public float FollowDistance { get; private set; }
        [JsonProperty(Required = Required.Always)] public float TalkDistance { get; private set; }
        [JsonProperty(Required = Required.Always)] public float StrikeDistance { get; private set; }
        [JsonProperty(Required = Required.Always)] public float SecondsBetweenBlows { get; private set; }
        [JsonProperty(Required = Required.Always)] public float FleeDistance { get; private set; }
        /// <summary>The same two do not greet or start a talk again for this long.</summary>
        [JsonProperty(Required = Required.Always)] public float GreetAgainSeconds { get; private set; }
        [JsonProperty(Required = Required.Always)] public float TalkAgainSeconds { get; private set; }
        /// <summary>NPCs go along with each other for this long, and not again for <see cref="VisitAgainSeconds"/>; with the player as long as they like.</summary>
        [JsonProperty(Required = Required.Always)] public float LongestCompanySeconds { get; private set; }
        /// <summary>A thing looked at is no goal again for this long.</summary>
        [JsonProperty(Required = Required.Always)] public float VisitAgainSeconds { get; private set; }
        /// <summary>Nobody attacks the player for this long after a knockout.</summary>
        [JsonProperty(Required = Required.Always)] public float MercySeconds { get; private set; }
        [JsonProperty(Required = Required.Always)] public float RememberSeconds { get; private set; }
        /// <summary>What was said to an NPC ("follow me") counts for longer.</summary>
        [JsonProperty(Required = Required.Always)] public float RememberTalkSeconds { get; private set; }

        public static NpcTuning Load() => JsonConvert.DeserializeObject<NpcTuning>(
            File.ReadAllText(Path.Combine(PromptLibrary.ProjectRoot(), "Assets", "Data", "Npc.json"), Encoding.UTF8));
    }
}
