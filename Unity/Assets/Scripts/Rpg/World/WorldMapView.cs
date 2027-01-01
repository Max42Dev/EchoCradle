using System;
using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The minimap and the large map: the painted squares, and on top the player as an arrow, people and creatures
    /// as dots, and names. The caller draws the frames. Drawing belongs into OnGUI.
    /// </summary>
    public sealed class WorldMapView : IDisposable
    {
        private const float MinimapPixelsPerMetre = 2.4f;
        private static readonly Color Blank = new Color(0.085f, 0.085f, 0.095f), PersonColor = new Color(0.35f, 0.85f, 1f),
            CreatureColor = new Color(1f, 0.27f, 0.2f), FriendColor = new Color(0.45f, 1f, 0.5f), PlayerColor = new Color(1f, 0.93f, 0.35f), BorderColor = new Color(1f, 1f, 1f, 0.2f);

        public readonly SquareMaps Squares = new SquareMaps();
        public readonly List<MapMarker> Markers = new List<MapMarker>();
        private Texture2D _dot, _arrow;
        private GUIStyle _nameStyle, _placeStyle, _textStyle, _madeFrom;
        private List<MapNames.Name> _names = new List<MapNames.Name>();
        private (Rect, int, int, int) _namesFor;

        /// <summary>The player: world metres, and where it looks (0 = north, 90 = east).</summary>
        public Vector2 PlayerAt { get; set; }
        public float PlayerFacing { get; set; }

        /// <summary>The surroundings of the player; the picture moves, the arrow stays in the middle.</summary>
        public void DrawMinimap(Rect rect, GUIStyle textStyle)
        {
            if (Event.current.type != EventType.Repaint) return;
            Prepare(textStyle);
            var window = new MapWindow(rect, PlayerAt, MinimapPixelsPerMetre * Mathf.Max(1f, rect.width / 200f));
            DrawSquares(window);
            DrawMarkers(window, 9f);
            DrawArrow(window.ToScreen(PlayerAt), 20f, PlayerFacing);
            DrawName(new Rect(rect.center.x - 10f, rect.y + 1f, 20f, 16f), "N", _placeStyle);
        }

        /// <summary>The player's square and its explored neighbours, with names and a line that explains the signs.</summary>
        public void DrawLarge(Rect rect, RegionRecord here, GUIStyle textStyle)
        {
            if (Event.current.type != EventType.Repaint || here == null) return;
            Prepare(textStyle);
            const float line = 24f;
            float side = Mathf.Floor(Mathf.Min(rect.width, rect.height - 2f * line));
            var window = MapWindow.Around(new Rect(Mathf.Round(rect.center.x - side * 0.5f), rect.y + line, side, side), Squares.Explored(here));
            GUI.Label(new Rect(window.Screen.x + 10f, rect.y, side - 10f, line), "Map  -  north is up, M or Esc closes it", _textStyle);
            DrawSquares(window);
            for (int i = -1; i <= 2; i++) // The borders between the squares.
            {
                Rect square = window.SquareOnScreen(here.PlaceX + i, here.PlaceY + i);
                if (square.x > window.Screen.x && square.x < window.Screen.xMax)
                    MenuSkin.Fill(new Rect(Mathf.Round(square.x), window.Screen.y, 1f, side), BorderColor);
                if (square.yMax > window.Screen.y && square.yMax < window.Screen.yMax)
                    MenuSkin.Fill(new Rect(window.Screen.x, Mathf.Round(square.yMax), side, 1f), BorderColor);
            }
            DrawMarkers(window, 10f);
            LayNames(window, here);
            foreach (MapNames.Name name in _names) DrawName(name.Screen, name.Text, name.IsPlace ? _placeStyle : _nameStyle);
            DrawArrow(window.ToScreen(PlayerAt), 24f, PlayerFacing);

            float x = window.Screen.x + 18f, y = window.Screen.yMax + line * 0.5f + 1f;
            DrawArrow(new Vector2(x, y), 18f, 0f);
            x = Explain(x, y, "You");
            DrawDot(new Vector2(x, y), 10f, PersonColor);
            x = Explain(x, y, "People");
            DrawDot(new Vector2(x, y), 10f, CreatureColor);
            x = Explain(x, y, "Creatures");
            MenuSkin.Fill(new Rect(x - 6f, y - 6f, 12f, 12f), new Color(0.6f, 0.6f, 0.6f));
            MenuSkin.Fill(new Rect(x - 5f, y - 5f, 10f, 10f), Blank);
            Explain(x, y, "Not explored");
        }

        private float Explain(float x, float y, string text)
        {
            float width = _textStyle.CalcSize(new GUIContent(text)).x;
            GUI.Label(new Rect(x + 11f, y - 12f, width, 24f), text, _textStyle);
            return x + width + 32f;
        }

        private void DrawSquares(MapWindow window)
        {
            MenuSkin.Fill(window.Screen, Blank);
            float reach = window.Screen.width * 0.5f / window.PixelsPerMetre;
            int Square(float metres) => Mathf.RoundToInt(metres / WorldAtlas.PlaceSize);
            for (int y = Square(window.Centre.y - reach); y <= Square(window.Centre.y + reach); y++)
            for (int x = Square(window.Centre.x - reach); x <= Square(window.Centre.x + reach); x++)
            {
                Texture2D picture = Squares.PictureOf(x, y);
                if (picture != null && window.Cut(window.SquareOnScreen(x, y), out Rect seen, out Rect part)) GUI.DrawTextureWithTexCoords(seen, picture, part);
            }
        }

        private void DrawMarkers(MapWindow window, float size)
        {
            foreach (MapMarker marker in Markers)
            {
                Vector2 at = window.ToScreen(marker.At);
                if (window.Shows(at, size * 0.5f)) DrawDot(at, size, marker.IsPlayer ? FriendColor : marker.IsCreature ? CreatureColor : PersonColor);
            }
        }

        private void DrawDot(Vector2 at, float size, Color color)
        {
            Color before = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(new Rect(at.x - size * 0.5f, at.y - size * 0.5f, size, size), _dot);
            GUI.color = before;
        }

        private void DrawArrow(Vector2 at, float size, float facing)
        {
            Matrix4x4 before = GUI.matrix;
            Color color = GUI.color;
            GUI.matrix = before * MapWindow.Turned(at, facing);
            GUI.color = PlayerColor;
            GUI.DrawTexture(new Rect(at.x - size * 0.5f, at.y - size * 0.5f, size, size), _arrow);
            GUI.color = color;
            GUI.matrix = before;
        }

        private static void DrawName(Rect rect, string text, GUIStyle style)
        {
            Color before = GUI.contentColor;
            GUI.contentColor = new Color(0f, 0f, 0f, 0.85f);
            for (int i = 0; i < 4; i++)
                GUI.Label(new Rect(rect.x + (i < 2 ? -1f : 1f), rect.y + (i % 2 == 0 ? -1f : 1f), rect.width, rect.height), text, style);
            GUI.contentColor = before;
            GUI.Label(rect, text, style);
        }

        /// <summary>Only when the map moved or another picture came.</summary>
        private void LayNames(MapWindow window, RegionRecord here)
        {
            (Rect, int, int, int) wanted = (window.Screen, here.PlaceX, here.PlaceY, Squares.Version);
            if (_namesFor.Equals(wanted)) return;
            _namesFor = wanted;
            var shown = new List<(RegionRecord, PlaceGround)>();
            for (int y = here.PlaceY - 1; y <= here.PlaceY + 1; y++)
            for (int x = here.PlaceX - 1; x <= here.PlaceX + 1; x++)
                if (Squares.RegionOf(x, y) != null) shown.Add((Squares.RegionOf(x, y), Squares.GroundOf(x, y)));
            _names = MapNames.Lay(window, shown, (text, isPlace) => (isPlace ? _placeStyle : _nameStyle).CalcSize(new GUIContent(text)));
        }

        private void Prepare(GUIStyle textStyle)
        {
            if (_dot == null)
            {
                _dot = Sign("Map dot", p => 0.5f - p.magnitude);
                _arrow = Sign("Map arrow", p =>
                {
                    // Two long sides, and a notch at the back.
                    float side = (0.46f - p.y) * 0.4f - Mathf.Abs(p.x), back = p.y + 0.46f - 0.55f * (0.36f - Mathf.Abs(p.x));
                    return Mathf.Min(side * 0.93f, back * 0.88f);
                });
            }
            if (_madeFrom == textStyle) return;
            _madeFrom = textStyle;
            _textStyle = new GUIStyle(textStyle) { wordWrap = false, alignment = TextAnchor.MiddleLeft, fontSize = 13 };
            _nameStyle = new GUIStyle(textStyle) { wordWrap = false, alignment = TextAnchor.MiddleCenter, fontSize = 11, padding = new RectOffset(), margin = new RectOffset() };
            _placeStyle = new GUIStyle(_nameStyle) { fontSize = 14, fontStyle = FontStyle.Bold };
            _namesFor = default;
        }

        /// <summary>A white sign with a dark edge. <paramref name="inside"/>: how far a point is inside (the picture is 1 wide, 0 = middle, y up).</summary>
        private static Texture2D Sign(string name, Func<Vector2, float> inside)
        {
            const int size = 64;
            const float edge = 0.1f, soft = 1.5f / size;
            var pixels = new Color[size * size];
            for (int i = 0; i < pixels.Length; i++)
            {
                float deep = inside(new Vector2((i % size + 0.5f) / size - 0.5f, (i / size + 0.5f) / size - 0.5f));
                float white = Mathf.Clamp01((deep - edge) / soft);
                pixels[i] = new Color(white, white, white, Mathf.Clamp01(deep / soft));
            }
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, true) { name = name, filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            texture.SetPixels(pixels);
            texture.Apply(true, true);
            return texture;
        }

        public void Dispose()
        {
            Squares.Dispose();
            Markers.Clear();
            SurfaceLibrary.Destroy(_dot);
            SurfaceLibrary.Destroy(_arrow);
            _dot = _arrow = null;
        }
    }
}
