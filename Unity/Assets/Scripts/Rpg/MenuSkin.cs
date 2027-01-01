using System;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// A menu frame painted by the image model in the style of the world. The picture is transparent outside and in
    /// the middle, where the text goes. Corners keep their form at every size; the edges between them are repeated.
    /// The sizes are a contract with <c>orchestrator/visual_workers/menu_frames.py</c>.
    /// </summary>
    public sealed class MenuFrame : IDisposable
    {
        private readonly int _width, _height, _rail, _corner;
        private readonly Texture2D _whole, _top, _bottom, _left, _right;

        /// <summary>Dark colour of the frame, for the ground behind the text.</summary>
        public Color Ground { get; }

        /// <summary>A frame for boxes of any size.</summary>
        public static MenuFrame Panel(byte[] png) => new MenuFrame(png, 480, 480, 60, 100);

        /// <summary>A frame for buttons, text fields and bars.</summary>
        public static MenuFrame Button(byte[] png) => new MenuFrame(png, 496, 176, 42, 64);

        private MenuFrame(byte[] png, int width, int height, int rail, int corner)
        {
            _width = width;
            _height = height;
            _rail = rail;
            _corner = corner;
            _whole = new Texture2D(2, 2, TextureFormat.RGBA32, true);
            try
            {
                if (!_whole.LoadImage(png) || _whole.width != width || _whole.height != height)
                    throw new ArgumentException($"A menu frame must be a picture of {width} x {height} pixels.");
                Color32[] pixels = _whole.GetPixels32();
                Ground = Check(pixels);
                Smooth(_whole);
                int wide = width - 2 * corner, high = height - 2 * corner;
                // Texture rows start at the bottom.
                _bottom = Edge(pixels, corner, 0, wide, rail, true);
                _top = Edge(pixels, corner, height - rail, wide, rail, true);
                _left = Edge(pixels, 0, corner, rail, high, false);
                _right = Edge(pixels, width - rail, corner, rail, high, false);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>The middle must be free and the frame must be there; returns the ground colour.</summary>
        private Color Check(Color32[] pixels)
        {
            long r = 0, g = 0, b = 0;
            int solid = 0;
            for (int y = 0; y < _height; y++)
                for (int x = 0; x < _width; x++)
                {
                    Color32 p = pixels[y * _width + x];
                    bool middle = x >= _rail + 4 && x < _width - _rail - 4 && y >= _rail + 4 && y < _height - _rail - 4;
                    if (middle && p.a != 0) throw new ArgumentException("The middle of a menu frame must be transparent.");
                    if (p.a < 250) continue;
                    solid++;
                    r += p.r;
                    g += p.g;
                    b += p.b;
                }
            int ring = _width * _height - (_width - 2 * _rail) * (_height - 2 * _rail);
            if (solid < ring / 2) throw new ArgumentException("A menu frame must not be empty.");
            // The same hue, dark enough for white text.
            Color.RGBToHSV(new Color(r / 255f / solid, g / 255f / solid, b / 255f / solid), out float hue, out float saturation, out _);
            Color ground = Color.HSVToRGB(hue, Mathf.Min(saturation * 1.3f, 0.6f), 0.11f);
            ground.a = 0.95f; // A bright scene behind it must not wash out the text.
            return ground;
        }

        private Texture2D Edge(Color32[] pixels, int left, int bottom, int width, int height, bool horizontal)
        {
            var part = new Color32[width * height];
            for (int y = 0; y < height; y++) Array.Copy(pixels, (bottom + y) * _width + left, part, y * width, width);
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, true);
            texture.SetPixels32(part);
            Smooth(texture);
            // Every second repetition is mirrored, so no seam shows.
            if (horizontal) texture.wrapModeU = TextureWrapMode.Mirror;
            else texture.wrapModeV = TextureWrapMode.Mirror;
            return texture;
        }

        private static void Smooth(Texture2D texture)
        {
            texture.wrapMode = TextureWrapMode.Clamp;
            texture.filterMode = FilterMode.Trilinear;
            texture.hideFlags = HideFlags.HideAndDontSave;
            texture.Apply(true);
        }

        /// <summary>How often an edge picture is repeated: an odd number, so that it ends as it begins at the next corner.</summary>
        public static int Repeats(float length, float picture)
        {
            if (length <= 0f || picture <= 0f) return 1;
            return 2 * Mathf.Max(0, Mathf.RoundToInt((length / picture - 1f) * 0.5f)) + 1;
        }

        /// <summary>Size of the picture on the screen: as wished, but the corners always fit.</summary>
        public float Scale(Rect rect, float wished) => Mathf.Min(wished, Mathf.Min(rect.width, rect.height) / (2f * _corner));

        /// <summary>The free middle of a frame drawn at this scale.</summary>
        public Rect Inside(Rect rect, float scale)
        {
            float rail = _rail * scale;
            return new Rect(rect.x + rail, rect.y + rail, rect.width - 2f * rail, rect.height - 2f * rail);
        }

        public void DrawGround(Rect rect, float scale, Color color)
        {
            // It reaches under the frame, but never out of its rounded corners.
            float inset = _rail * 0.6f * scale;
            MenuSkin.Fill(new Rect(rect.x + inset, rect.y + inset, rect.width - 2f * inset, rect.height - 2f * inset), color);
        }

        public void Draw(Rect rect, float scale)
        {
            float corner = _corner * scale, rail = _rail * scale;
            float u = (float)_corner / _width, v = (float)_corner / _height;
            GUI.DrawTextureWithTexCoords(new Rect(rect.x, rect.y, corner, corner), _whole, new Rect(0f, 1f - v, u, v));
            GUI.DrawTextureWithTexCoords(new Rect(rect.xMax - corner, rect.y, corner, corner), _whole, new Rect(1f - u, 1f - v, u, v));
            GUI.DrawTextureWithTexCoords(new Rect(rect.x, rect.yMax - corner, corner, corner), _whole, new Rect(0f, 0f, u, v));
            GUI.DrawTextureWithTexCoords(new Rect(rect.xMax - corner, rect.yMax - corner, corner, corner), _whole, new Rect(1f - u, 0f, u, v));

            float wide = rect.width - 2f * corner, high = rect.height - 2f * corner;
            if (wide > 0f)
            {
                var repeat = new Rect(0f, 0f, Repeats(wide, _top.width * scale), 1f);
                GUI.DrawTextureWithTexCoords(new Rect(rect.x + corner, rect.y, wide, rail), _top, repeat);
                GUI.DrawTextureWithTexCoords(new Rect(rect.x + corner, rect.yMax - rail, wide, rail), _bottom, repeat);
            }
            if (high > 0f)
            {
                var repeat = new Rect(0f, 0f, 1f, Repeats(high, _left.height * scale));
                GUI.DrawTextureWithTexCoords(new Rect(rect.x, rect.y + corner, rail, high), _left, repeat);
                GUI.DrawTextureWithTexCoords(new Rect(rect.xMax - rail, rect.y + corner, rail, high), _right, repeat);
            }
        }

        public void Dispose()
        {
            foreach (Texture2D texture in new[] { _whole, _top, _bottom, _left, _right })
            {
                if (texture == null) continue;
                if (Application.isPlaying) UnityEngine.Object.Destroy(texture);
                else UnityEngine.Object.DestroyImmediate(texture);
            }
        }
    }

    /// <summary>The frames of one world, and how panels, buttons and bars are drawn with them.</summary>
    public sealed class MenuSkin : IDisposable
    {
        private const float PanelScale = 0.22f, ButtonScale = 0.2f, PanelOverhang = 6f;
        private readonly MenuFrame _panel, _button;

        public MenuSkin(byte[] panelPng, byte[] buttonPng)
        {
            _panel = MenuFrame.Panel(panelPng);
            try { _button = MenuFrame.Button(buttonPng); }
            catch
            {
                _panel.Dispose();
                throw;
            }
        }

        /// <summary>The frame lies a little outside the box, so texts keep their place.</summary>
        public void DrawPanel(Rect rect)
        {
            var outer = new Rect(rect.x - PanelOverhang, rect.y - PanelOverhang, rect.width + 2f * PanelOverhang, rect.height + 2f * PanelOverhang);
            float scale = _panel.Scale(outer, PanelScale);
            _panel.DrawGround(outer, scale, _panel.Ground);
            _panel.Draw(outer, scale);
        }

        /// <summary>A box inside a panel: only a lighter ground, so that frames do not pile up.</summary>
        public void DrawCard(Rect rect) => Fill(rect, new Color(1f, 1f, 1f, 0.08f));

        /// <param name="tint">A colour with a meaning (God Mode, recording); white = none.</param>
        public void DrawButton(Rect rect, bool hover, bool enabled, Color tint)
        {
            Color ground = _button.Ground;
            if (tint != Color.white) ground = Color.Lerp(ground, tint, 0.45f);
            if (hover && enabled) ground = Color.Lerp(ground, Color.white, 0.22f);
            ground.a = 0.94f;
            Color before = GUI.color;
            if (!enabled) GUI.color = new Color(before.r, before.g, before.b, before.a * 0.5f);
            float scale = _button.Scale(rect, ButtonScale);
            _button.DrawGround(rect, scale, ground);
            _button.Draw(rect, scale);
            GUI.color = before;
        }

        public void DrawBar(Rect rect, float share, Color color)
        {
            float scale = _button.Scale(rect, ButtonScale);
            _button.DrawGround(rect, scale, _button.Ground);
            Rect inside = _button.Inside(rect, scale * 0.8f); // A little under the frame: no gap at its edge.
            inside.width *= Mathf.Clamp01(share);
            Fill(inside, color);
            _button.Draw(rect, scale);
        }

        public static void Fill(Rect rect, Color color) =>
            GUI.DrawTexture(rect, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f, color * GUI.color, 0f, 0f);

        public void Dispose()
        {
            _panel.Dispose();
            _button.Dispose();
        }
    }
}
