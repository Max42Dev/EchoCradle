using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The menus of a running game wear the style of its world: two frames (panel, button) painted once by the image
    /// model and kept in the save. The language model first says what a frame of this world is made of; the style
    /// alone gives nearly the same frame for every world. Until they are ready, or without an image model, the plain menus are used.
    /// </summary>
    public sealed partial class EchoCradleGameController
    {
        private static readonly Color HealthColor = new Color(0.72f, 0.13f, 0.13f, 0.95f);

        private const int MaxLookChars = 140; // The picture model reads about 75 words in all.

        private MenuSkin _skin, _styledFor;
        private string _skinKey = "";
        private GUIStyle _plainButtonStyle;

        /// <summary>The menus show the style of the world (play-test evidence).</summary>
        public bool MenusAreStyled => _skin != null;

        /// <summary>Opens a panel (automated play-tests).</summary>
        public void OpenTab(HudTab tab) => _activeTab = tab;

        /// <summary>Loads the frames of this world, or has them painted. A new world style gets new frames; old ones stay in the save.</summary>
        private async Task EnsureMenuSkinAsync(WorldRepository repo)
        {
            string key = "";
            try
            {
                if (repo == null || string.IsNullOrEmpty(repo.SaveFolder)) return;
                string styleShort = GameStore.ShortStyle(repo.Campaign);
                string styleLong = string.IsNullOrWhiteSpace(repo.Campaign.WorldStyleLong) ? repo.Campaign.WorldTheme : repo.Campaign.WorldStyleLong;
                key = SceneAppearance.Sha256Hex(Encoding.UTF8.GetBytes(
                    "menu-2|" + repo.Campaign.Seed + "|" + styleShort + "|" + styleLong)).Substring(0, 16);
                if (key == _skinKey) return; // Shown, or being made.
                _skinKey = key;
                uint seed = SceneAppearance.DeriveSeed(repo.Campaign.Seed, key);
                string path = Path.Combine(repo.SaveFolder, "menu", key);
                var values = new PromptValues().Set("world.style.short", styleShort)
                    .Set("self.appearance", await MenuLookAsync(path + "-look.txt", styleLong));
                (string panelText, string panelNot) = MenuPrompt("image/menu_panel", values);
                (string buttonText, string buttonNot) = MenuPrompt("image/menu_button", values);
                byte[] panel = await MenuPictureAsync(path + "-panel.png", "panel", panelText, panelNot, seed);
                byte[] button = await MenuPictureAsync(path + "-button.png", "button", buttonText, buttonNot, seed);
                if (_repo != repo || _skinKey != key) return;
                var skin = new MenuSkin(panel, button);
                _skin?.Dispose();
                _skin = skin;
                Debug.Log("MENU_SKIN shown key=" + key);
            }
            catch (OperationCanceledException) when (_appCts.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (_skinKey == key) _skinKey = ""; // The next place tries again.
                Debug.LogWarning("MENU_SKIN not available, plain menus stay: " +
                                 (error is OrchestratorException known ? known.Code : error.Message));
            }
        }

        private static readonly JObject LookSchema = new JObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["required"] = new JArray("frame"),
            ["properties"] = new JObject
            {
                ["frame"] = new JObject { ["type"] = "string", ["minLength"] = 10, ["maxLength"] = MaxLookChars }
            }
        };

        /// <summary>What a frame of this world is made of, in a few words.</summary>
        private async Task<string> MenuLookAsync(string path, string styleLong)
        {
            if (File.Exists(path)) return File.ReadAllText(path);
            OrchestratorClient client = _owner?.Client ?? throw new InvalidOperationException("no language model");
            JArray messages = PromptLibrary.Game.Load("image/menu_look").Render(new PromptValues().Set("world.style.long", styleLong));
            JObject answer = await client.StructuredJsonAsync(messages, LookSchema, 80, 0.5f, 120000, _appCts.Token,
                OrchestratorPriority.Blocking, OrchestratorReasoning.Off);
            string look = SceneAppearance.Clip(((string)answer?["frame"] ?? "").Trim(), MaxLookChars);
            if (look.Length == 0) throw new InvalidOperationException("no description of the frame");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, look);
            return look;
        }

        private static (string text, string negative) MenuPrompt(string id, PromptValues values)
        {
            PromptTemplate template = PromptLibrary.Game.Load(id);
            return (SceneAppearance.NormalizePrompt(template.RenderText("text", values)), template.RenderText("negative", values));
        }

        private async Task<byte[]> MenuPictureAsync(string path, string frame, string text, string negative, uint seed)
        {
            if (File.Exists(path)) return await Task.Run(() => File.ReadAllBytes(path), _appCts.Token);
            OrchestratorClient client = _owner?.Client ?? throw new InvalidOperationException("no image model");
            OrchestratorVisualResult result = await client.GenerateImageAsync(text, seed, negative, token: _appCts.Token, frame: frame);
            byte[] png = result.Payload;
            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string staged = path + ".tmp";
                File.WriteAllBytes(staged, png);
                if (File.Exists(path)) File.Delete(path);
                File.Move(staged, path);
            }, _appCts.Token);
            try { await client.ReleaseArtifactAsync(result.ArtifactId, _appCts.Token); }
            catch (OrchestratorException) { } // It expires by itself.
            return png;
        }

        private void DropMenuSkin()
        {
            _skin?.Dispose();
            _skin = null;
            _skinKey = "";
        }

        /// <summary>With a skin the frame is drawn apart from the text, so the styles lose their own background.</summary>
        private void AdaptStylesToSkin()
        {
            _plainButtonStyle = new GUIStyle(GUI.skin.button);
            if (_skin == null) return;
            foreach (GUIStyle style in new[] { _plainButtonStyle, _boxStyle, _buttonStyle, _titleStyle, _tagStyle, _bannerStyle, _inputStyle, _dropdownItemStyle, _statusStyle })
                foreach (GUIStyleState state in new[] { style.normal, style.hover, style.active, style.focused, style.onNormal, style.onHover, style.onActive, style.onFocused })
                {
                    state.background = null;
                    state.textColor = Color.white;
                }
            _feedStyle.normal.textColor = new Color(0.93f, 0.93f, 0.93f);
            _bannerStyle.padding = new RectOffset(14, 14, 9, 9); // Long messages stay clear of the frame.
        }

        private void DrawBox(Rect rect)
        {
            if (_skin == null) GUI.Box(rect, "");
            else if (Event.current.type == EventType.Repaint) _skin.DrawPanel(rect);
        }

        private void DrawBox(Rect rect, string text, GUIStyle style)
        {
            if (_skin != null && Event.current.type == EventType.Repaint) _skin.DrawPanel(rect);
            GUI.Box(rect, text, style);
        }

        /// <summary>A box inside a panel.</summary>
        private void DrawCard(Rect rect)
        {
            if (_skin == null) GUI.Box(rect, "");
            else if (Event.current.type == EventType.Repaint) _skin.DrawCard(rect);
        }

        /// <summary>A small line of text over the scene: a dark ground without a frame.</summary>
        private void DrawNote(Rect rect, string text, GUIStyle style)
        {
            if (_skin != null && Event.current.type == EventType.Repaint) MenuSkin.Fill(rect, new Color(0f, 0f, 0f, 0.8f));
            GUI.Label(rect, text, style);
        }

        /// <summary>A name above somebody in the world: a small frame.</summary>
        private void DrawTag(Rect rect, string text)
        {
            DrawButtonFrame(rect, false);
            GUI.Box(rect, text, _tagStyle);
        }

        private bool DrawButton(Rect rect, string text, GUIStyle style = null)
        {
            DrawButtonFrame(rect, rect.Contains(Event.current.mousePosition) && !_cursorCaptured);
            return GUI.Button(rect, text, style ?? _plainButtonStyle);
        }

        private string DrawTextField(Rect rect, string text, int maxLength, GUIStyle style)
        {
            DrawButtonFrame(rect, false);
            return GUI.TextField(rect, text, maxLength, style);
        }

        private void DrawButtonFrame(Rect rect, bool hover)
        {
            if (_skin != null && Event.current.type == EventType.Repaint)
                _skin.DrawButton(rect, hover, GUI.enabled, GUI.backgroundColor);
        }

        private void DrawHealthBar(Rect rect, string text, float share)
        {
            if (Event.current.type == EventType.Repaint)
            {
                if (_skin != null) _skin.DrawBar(rect, share, HealthColor);
                else
                {
                    MenuSkin.Fill(rect, new Color(0f, 0f, 0f, 0.6f));
                    MenuSkin.Fill(new Rect(rect.x, rect.y, rect.width * Mathf.Clamp01(share), rect.height), HealthColor);
                }
            }
            GUI.Label(rect, text, _barStyle);
        }
    }
}
