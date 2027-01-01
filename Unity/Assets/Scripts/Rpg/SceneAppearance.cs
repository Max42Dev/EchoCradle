using System;
using System.Security.Cryptography;
using System.Text;
using EchoCradle.Prompts;

namespace EchoCradle.Rpg
{
    public enum AppearanceKind
    {
        Object,
        /// <summary>Humanoid NPC, monster or player: standing figure, rigged and animated.</summary>
        Character,
        /// <summary>Non-humanoid NPC or monster: generated and fitted like an object, static.</summary>
        Creature
    }

    /// <summary>One generated-appearance request. Entities with the same key share one asset.</summary>
    public sealed class AppearanceRequest
    {
        public string Key { get; }
        public AppearanceKind Kind { get; }
        public string Prompt { get; }
        public string NegativePrompt { get; }
        public uint Seed { get; }
        /// <summary>Short human label for HUD/logs (the entity's name). Not part of the key.</summary>
        public string DisplayName { get; }

        public AppearanceRequest(string key, AppearanceKind kind, string prompt, string negativePrompt,
            uint seed, string displayName)
        {
            Key = key ?? throw new ArgumentNullException(nameof(key));
            Kind = kind;
            Prompt = prompt ?? throw new ArgumentNullException(nameof(prompt));
            NegativePrompt = negativePrompt ?? "";
            Seed = seed;
            DisplayName = displayName ?? "";
        }
    }

    /// <summary>
    /// Deterministic appearance prompts, keys and seeds for world entities (Golden Rule 4). The wording
    /// is in the prompt files <c>image/*</c>; editing it changes the keys, so pictures and models are made
    /// again. An edit of only the negative part applies to new things.
    /// Only stable record fields feed the prompt (never mood, position or resolved state),
    /// so a rebuild or reload yields the same key and reuses the stored asset.
    /// </summary>
    public static class SceneAppearance
    {
        /// <summary>Bump when the way keys or values are computed changes; old assets then stop matching.</summary>
        public const string RecipeVersion = "scene-appearance/v2";

        private const int MaxNameChars = 60;
        private const int MaxDetailChars = 140;

        public static AppearanceRequest ForProp(PropRecord prop, CampaignData campaign)
        {
            if (prop == null) throw new ArgumentNullException(nameof(prop));
            return BuildObject(prop.Label, prop.Description, campaign);
        }

        /// <summary>A small thing to carry. Without the world's style: "lush green hills" turned a shovel into a village.</summary>
        public static AppearanceRequest ForItem(ItemRecord item, CampaignData campaign)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            return ForThing(item.Name, FirstClause(item.Description), campaign);
        }

        /// <summary>
        /// Something the map of a place names: a plant, a rock, a well.
        /// Its picture is made without the world's style: a strong style turns every sack into its emblem.
        /// </summary>
        public static AppearanceRequest ForThing(string name, string look, CampaignData campaign)
        {
            string label = Clip((name ?? "").Trim().ToLowerInvariant(), MaxNameChars);
            return Create("image/thing", string.IsNullOrWhiteSpace(label) ? "object" : label, Clip((look ?? "").Trim().ToLowerInvariant(), MaxDetailChars), AppearanceKind.Object, campaign, name);
        }

        public static AppearanceRequest ForCharacter(CharacterRecord character, CampaignData campaign)
        {
            if (character == null) throw new ArgumentNullException(nameof(character));
            if (campaign == null) throw new ArgumentNullException(nameof(campaign));
            // Personal names do not help an image model; monster names are usually descriptive.
            string subject = character.Kind == EntityKind.Monster || character.IsHostile
                ? Join(Clip(character.Name, MaxNameChars), Clip(character.Role, MaxNameChars))
                : Clip(character.Role, MaxNameChars);
            if (string.IsNullOrWhiteSpace(subject)) subject = Clip(character.Name, MaxNameChars);
            if (string.IsNullOrWhiteSpace(subject)) subject = "adventurer";
            // The player is always humanoid; a creature body never gets the standing-figure prompt.
            bool creature = character.Kind != EntityKind.Player && character.Body == BodyShape.Creature;
            return Create(creature ? "image/creature" : "image/character", character.Name, subject,
                creature ? AppearanceKind.Creature : AppearanceKind.Character, campaign, character.Name);
        }

        private static AppearanceRequest BuildObject(string name, string description, CampaignData campaign)
        {
            if (campaign == null) throw new ArgumentNullException(nameof(campaign));
            string label = Clip(name, MaxNameChars);
            if (string.IsNullOrWhiteSpace(label)) label = "object";
            string detail = FirstClause(description);
            // Descriptions often just repeat the label; skip the duplicate.
            if (string.Equals(NormalizePrompt(detail), NormalizePrompt(label), StringComparison.Ordinal)) detail = "";
            return Create("image/object", label, Clip(detail, MaxDetailChars), AppearanceKind.Object, campaign, name);
        }

        /// <param name="appearance">What the picture shows besides the name; may be empty.</param>
        private static AppearanceRequest Create(string promptId, string name, string appearance, AppearanceKind kind,
            CampaignData campaign, string displayName)
        {
            PromptTemplate template = PromptLibrary.Game.Load(promptId);
            PromptValues values = new PromptValues().Set("self.name", name).Set("self.appearance", appearance)
                .Set("world.style.short", GameStore.ShortStyle(campaign));
            string prompt = NormalizePrompt(template.RenderText("text", values));
            string key = ComputeKey(prompt, kind, campaign.Seed);
            return new AppearanceRequest(key, kind, prompt, template.RenderText("negative", values),
                DeriveSeed(campaign.Seed, key), displayName);
        }

        /// <summary>Lower-case, printable, single-spaced. CLIP lower-cases anyway, so meaning is kept.</summary>
        public static string NormalizePrompt(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var sb = new StringBuilder(text.Length);
            bool space = false;
            foreach (char raw in text)
            {
                char c = char.ToLowerInvariant(raw);
                bool keep = char.IsLetterOrDigit(c) || c == ',' || c == '.' || c == '\'' || c == '-' ||
                            c == '(' || c == ')' || c == '&' || c == '/';
                if (!keep)
                {
                    space = sb.Length > 0;
                    continue;
                }
                if (space && sb.Length > 0)
                {
                    // Never leave " ," artifacts.
                    if (c != ',' && c != '.') sb.Append(' ');
                    space = false;
                }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        /// <summary>sha256 over (recipe, kind, campaign seed, normalized prompt), lower-case hex.</summary>
        public static string ComputeKey(string normalizedPrompt, AppearanceKind kind, uint campaignSeed)
        {
            string material = RecipeVersion + "|" + kind.ToString().ToLowerInvariant() +
                              "|" + campaignSeed + "|" + (normalizedPrompt ?? "");
            return Sha256Hex(Encoding.UTF8.GetBytes(material));
        }

        /// <summary>Generation seed from the campaign seed plus the key; never 0.</summary>
        public static uint DeriveSeed(uint campaignSeed, string key)
        {
            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(Encoding.UTF8.GetBytes("seed|" + campaignSeed + "|" + (key ?? "")));
            uint value = (uint)(digest[0] | digest[1] << 8 | digest[2] << 16 | digest[3] << 24);
            return value == 0 ? 1u : value;
        }

        public static string Sha256Hex(byte[] bytes)
        {
            byte[] digest;
            using (SHA256 sha = SHA256.Create())
                digest = sha.ComputeHash(bytes ?? Array.Empty<byte>());
            var sb = new StringBuilder(64);
            foreach (byte b in digest) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        private static string FirstClause(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string t = text.Trim();
            int cut = t.IndexOfAny(new[] { '.', '!', '?', ';', '\n' });
            return cut > 0 ? t.Substring(0, cut) : t;
        }

        /// <summary>At most <paramref name="max"/> characters, cut between words where possible.</summary>
        public static string Clip(string text, int max)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string t = text.Trim();
            if (t.Length <= max) return t;
            int space = t.LastIndexOf(' ', max);
            return t.Substring(0, space > max / 2 ? space : max);
        }

        private static string Join(params string[] parts)
        {
            var sb = new StringBuilder();
            foreach (string part in parts)
            {
                if (string.IsNullOrWhiteSpace(part)) continue;
                if (sb.Length > 0) sb.Append(", ");
                sb.Append(part.Trim());
            }
            return sb.ToString();
        }
    }
}
