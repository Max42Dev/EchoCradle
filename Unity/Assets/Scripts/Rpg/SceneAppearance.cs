using System;
using System.Security.Cryptography;
using System.Text;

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
    /// Deterministic appearance prompts, keys and seeds for world entities (Golden Rule 4).
    /// Only stable record fields feed the prompt (never mood, position or resolved state),
    /// so a rebuild or reload yields the same key and reuses the stored asset.
    /// </summary>
    public static class SceneAppearance
    {
        /// <summary>Bump when the prompt template changes; old assets then stop matching.</summary>
        public const string RecipeVersion = "scene-appearance/v2";

        public const string ObjectSuffix =
            "single object, centered, plain white background, three-quarter view, game asset";

        public const string ExitSubject = "gateway arch, doorway entrance structure";

        public const string ExitSuffix =
            "single structure, centered, plain white background, front view, game asset";

        /// <summary>Free arms and legs and no stand: such a figure can be rigged (see the image job's pose).</summary>
        public const string CharacterSuffix =
            "full body fantasy game character, wearing detailed clothes, trousers and boots, standing, legs apart, " +
            "empty hands, front view, plain white background";

        public const string CreatureSuffix =
            "single creature, full body, centered, plain white background, three-quarter view, game asset";

        public const string CreatureNegative =
            "text, watermark, logo, multiple creatures, person, humanoid, cropped, cut off, scenery, landscape, busy background";

        public const string ObjectNegative =
            "text, watermark, logo, multiple objects, cropped, cut off, people, scenery, landscape, busy background";

        public const string CharacterNegative =
            "pedestal, base, stand, platform, weapon, staff, frame, wreath, long robe, skirt, character sheet, " +
            "multiple people, multiple views, modern clothes, jeans, nude, bare skin, grass, ground, text, watermark, " +
            "logo, cropped, cut off, scenery, landscape, busy background";

        private const int MaxNameChars = 60;
        private const int MaxDetailChars = 140;
        private const int MaxThemeChars = 60;

        public static AppearanceRequest ForProp(PropRecord prop, CampaignData campaign)
        {
            if (prop == null) throw new ArgumentNullException(nameof(prop));
            return BuildObject(prop.Label, prop.Description, campaign);
        }

        public static AppearanceRequest ForItem(ItemRecord item, CampaignData campaign)
        {
            if (item == null) throw new ArgumentNullException(nameof(item));
            return BuildObject(item.Name, item.Description, campaign);
        }

        /// <summary>Exits and portals become a generated gateway described from the exit label.</summary>
        public static AppearanceRequest ForExit(RegionExit exit, CampaignData campaign)
        {
            if (exit == null) throw new ArgumentNullException(nameof(exit));
            if (campaign == null) throw new ArgumentNullException(nameof(campaign));
            string label = Clip(exit.Label, MaxNameChars);
            if (string.IsNullOrWhiteSpace(label)) label = "path onward";
            string theme = Clip(campaign.WorldTheme, MaxThemeChars);
            string prompt = NormalizePrompt(Join(label, ExitSubject, Styled(theme), ExitSuffix));
            return Create(prompt, ObjectNegative, AppearanceKind.Object, campaign.Seed, exit.Label);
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
            string theme = Clip(campaign.WorldTheme, MaxThemeChars);
            // The player is always humanoid; a creature body never gets the standing-figure prompt.
            if (character.Kind != EntityKind.Player && character.Body == BodyShape.Creature)
                return Create(NormalizePrompt(Join(subject, Styled(theme), CreatureSuffix)), CreatureNegative,
                    AppearanceKind.Creature, campaign.Seed, character.Name);
            string prompt = NormalizePrompt(Join(subject, Styled(theme), CharacterSuffix));
            return Create(prompt, CharacterNegative, AppearanceKind.Character, campaign.Seed, character.Name);
        }

        private static AppearanceRequest BuildObject(string name, string description, CampaignData campaign)
        {
            if (campaign == null) throw new ArgumentNullException(nameof(campaign));
            string label = Clip(name, MaxNameChars);
            if (string.IsNullOrWhiteSpace(label)) label = "object";
            string detail = FirstClause(description);
            // Descriptions often just repeat the label; skip the duplicate.
            if (string.Equals(NormalizePrompt(detail), NormalizePrompt(label), StringComparison.Ordinal)) detail = "";
            string theme = Clip(campaign.WorldTheme, MaxThemeChars);
            string prompt = NormalizePrompt(Join(label, Clip(detail, MaxDetailChars), Styled(theme), ObjectSuffix));
            return Create(prompt, ObjectNegative, AppearanceKind.Object, campaign.Seed, name);
        }

        private static AppearanceRequest Create(string normalizedPrompt, string negative, AppearanceKind kind,
            uint campaignSeed, string displayName)
        {
            string key = ComputeKey(normalizedPrompt, kind, campaignSeed);
            return new AppearanceRequest(key, kind, normalizedPrompt, negative, DeriveSeed(campaignSeed, key),
                displayName);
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

        private static string Styled(string theme) => string.IsNullOrWhiteSpace(theme) ? "" : theme + " style";

        private static string FirstClause(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string t = text.Trim();
            int cut = t.IndexOfAny(new[] { '.', '!', '?', ';', '\n' });
            return cut > 0 ? t.Substring(0, cut) : t;
        }

        private static string Clip(string text, int max)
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
