using System;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The art style of a world: how its pictures are drawn. It is apart from the world style, which says what exists
    /// there: "lush green hills" in a picture prompt turned a shovel into a village.
    /// </summary>
    public static class ArtDirector
    {
        /// <summary>The picture model reads 77 word pieces; the thing itself needs most of them.</summary>
        private const int MaxChars = 80;

        private static readonly JObject Schema = new JObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JArray("art_style"),
            ["properties"] = new JObject
            {
                ["art_style"] = new JObject { ["type"] = "string", ["minLength"] = 10, ["maxLength"] = MaxChars }
            }
        };

        public static string StyleOf(CampaignData campaign) =>
            string.IsNullOrWhiteSpace(campaign.ArtStyle) ? "natural colours" : SceneAppearance.Clip(campaign.ArtStyle, MaxChars);

        /// <summary>Has the style written when this world has none for its theme. Without an answer the old one stays.</summary>
        public static async Task EnsureAsync(OrchestratorClient client, CampaignData campaign, CancellationToken token)
        {
            string theme = campaign.WorldTheme;
            if (client == null || !string.IsNullOrWhiteSpace(campaign.ArtStyle) && campaign.ArtStyleTheme == theme) return;
            try
            {
                JArray messages = PromptLibrary.Game.Load("image/art_style").Render(new PromptValues()
                    .Set("world.style", theme).Set("world.style.long", campaign.WorldStyleLong ?? ""));
                JObject answer = await client.StructuredJsonAsync(messages, Schema, 80, 0.5f, 120000, token,
                    OrchestratorPriority.Blocking, OrchestratorReasoning.Off);
                string style = ((string)answer?["art_style"] ?? "").Trim().TrimEnd('.', ',');
                if (style.Length == 0) return;
                campaign.ArtStyle = style;
                campaign.ArtStyleTheme = theme;
                Debug.Log("ART_STYLE " + style);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { Debug.LogWarning("ART_STYLE not written: " + error.Message); }
        }
    }
}
