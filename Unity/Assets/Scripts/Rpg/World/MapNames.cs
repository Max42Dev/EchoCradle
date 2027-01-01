using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Puts names on a map where there is room: places first, then houses, then other big things.</summary>
    public static class MapNames
    {
        public struct Name
        {
            public string Text;
            public Rect Screen;
            public bool IsPlace;
        }

        /// <param name="measure">Size of a name on the screen; true = the name of a place.</param>
        public static List<Name> Lay(MapWindow window, IEnumerable<(RegionRecord region, PlaceGround ground)> squares, Func<string, bool, Vector2> measure)
        {
            const float gap = 2f;
            var names = new List<Name>();
            bool Put(string text, Vector2 at, float above, bool isPlace)
            {
                Vector2 size = measure(text, isPlace);
                foreach (float y in isPlace ? new[] { 0f } : new[] { above, -above - size.y }) // Below it, else above it.
                {
                    var rect = new Rect(at.x - size.x * 0.5f, at.y + y, size.x, size.y);
                    if (!window.Shows(rect.min, 0f) || !window.Shows(rect.max, 0f)) continue;
                    var wide = new Rect(rect.x - gap, rect.y - gap, rect.width + 2f * gap, rect.height + 2f * gap);
                    if (names.Any(n => n.Screen.Overlaps(wide))) continue;
                    names.Add(new Name { Text = text, Screen = rect, IsPlace = isPlace });
                    return true;
                }
                return false;
            }
            var all = squares.ToList();
            foreach ((RegionRecord region, PlaceGround _) in all)
            {
                Rect square = window.SquareOnScreen(region.PlaceX, region.PlaceY);
                Put(region.Name, new Vector2(square.center.x, square.y + 4f), 0f, true);
            }
            foreach (bool houses in new[] { true, false })
            foreach ((RegionRecord region, PlaceGround ground) in all)
            {
                var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // Of several equal ones, one gets the name.
                foreach (PlacedThing thing in ground.Things.Where(t => t.Asset.IsBuilding == houses && (houses || IsLandmark(t)))
                             .OrderByDescending(t => t.Box.Width * t.Box.Depth))
                {
                    if (done.Contains(thing.Asset.Name)) continue;
                    Vector2 at = window.ToScreen(MapWindow.WorldOf(region.PlaceX, region.PlaceY, thing.Box.Centre.x, thing.Box.Centre.y));
                    (Vector2 low, Vector2 high) = thing.Box.Cover();
                    if (Put(thing.Asset.Name, at, (high.y - low.y) * 0.5f * window.PixelsPerMetre + 1f, false)) done.Add(thing.Asset.Name);
                }
            }
            return names;
        }

        private static bool IsLandmark(PlacedThing thing) =>
            !thing.Grown && thing.Asset.Placed <= 2 && Mathf.Max(thing.Asset.Width, thing.Asset.Depth) >= 3f;
    }
}
