using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// A piece of the world shown in a rectangle of the screen, north up. World metres: x to the east, y to the
    /// north, and the middle of square (0, 0) is the origin. Screen: pixels as the GUI counts them, y downwards.
    /// </summary>
    public readonly struct MapWindow
    {
        public readonly Rect Screen;
        public readonly Vector2 Centre;
        public readonly float PixelsPerMetre;

        public MapWindow(Rect screen, Vector2 centre, float pixelsPerMetre)
        {
            Screen = screen;
            Centre = centre;
            PixelsPerMetre = pixelsPerMetre;
        }

        /// <summary>Shows a block of squares as big as possible, with a strip of what lies around it; never more than three squares.</summary>
        public static MapWindow Around(Rect screen, RectInt squares)
        {
            float side = Mathf.Min(3f, Mathf.Max(squares.width, squares.height) + 0.3f);
            return new MapWindow(screen, (squares.center - Vector2.one * 0.5f) * WorldAtlas.PlaceSize, Mathf.Min(screen.width, screen.height) / (side * WorldAtlas.PlaceSize));
        }

        /// <summary>World metres of a point inside a square; x and z from the middle of the square.</summary>
        public static Vector2 WorldOf(int squareX, int squareY, float x, float z) =>
            new Vector2(squareX * WorldAtlas.PlaceSize + x, squareY * WorldAtlas.PlaceSize + z);

        public Vector2 ToScreen(Vector2 world) => new Vector2(
            Screen.center.x + (world.x - Centre.x) * PixelsPerMetre, Screen.center.y - (world.y - Centre.y) * PixelsPerMetre);

        /// <summary>Where a whole square of the world lies; it may reach out of the window.</summary>
        public Rect SquareOnScreen(int squareX, int squareY)
        {
            float side = WorldAtlas.PlaceSize * PixelsPerMetre;
            Vector2 middle = ToScreen(WorldOf(squareX, squareY, 0f, 0f));
            return new Rect(middle.x - side * 0.5f, middle.y - side * 0.5f, side, side);
        }

        /// <summary>The part of a picture inside the window, and which part of the texture that is. False = nothing of it.</summary>
        public bool Cut(Rect picture, out Rect seen, out Rect texture)
        {
            seen = Rect.MinMaxRect(Mathf.Max(picture.xMin, Screen.xMin), Mathf.Max(picture.yMin, Screen.yMin),
                Mathf.Min(picture.xMax, Screen.xMax), Mathf.Min(picture.yMax, Screen.yMax));
            texture = default;
            if (seen.width <= 0f || seen.height <= 0f) return false;
            texture = new Rect((seen.xMin - picture.xMin) / picture.width, (picture.yMax - seen.yMax) / picture.height, // Textures start at the bottom.
                seen.width / picture.width, seen.height / picture.height);
            return true;
        }

        /// <summary>The point and this many pixels around it are inside the window.</summary>
        public bool Shows(Vector2 point, float around) =>
            point.x >= Screen.xMin + around && point.x <= Screen.xMax - around && point.y >= Screen.yMin + around && point.y <= Screen.yMax - around;

        /// <summary>Turns a picture that points up so that it points where somebody looks (0 = north, 90 = east).</summary>
        public static Matrix4x4 Turned(Vector2 at, float facing) =>
            Matrix4x4.Translate(at) * Matrix4x4.Rotate(Quaternion.Euler(0f, 0f, facing)) * Matrix4x4.Translate(-at);
    }
}
