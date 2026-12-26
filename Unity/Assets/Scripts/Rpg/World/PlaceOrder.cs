using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>In which order the squares around the player are prepared.</summary>
    public static class PlaceOrder
    {
        /// <summary>The up to eight neighbours, the one the player is closest to first.</summary>
        /// <param name="local">The player's position inside the current place.</param>
        public static List<(int x, int y)> Around(int placeX, int placeY, Vector3 local)
        {
            var order = new List<(int x, int y)>();
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                if ((dx != 0 || dy != 0) && WorldAtlas.Inside(placeX + dx, placeY + dy)) order.Add((placeX + dx, placeY + dy));
            float Distance((int x, int y) p)
            {
                // To the border of the square; a corner counts as a little farther.
                float half = WorldAtlas.PlaceSize * 0.5f;
                float cx = (p.x - placeX) * WorldAtlas.PlaceSize, cz = (p.y - placeY) * WorldAtlas.PlaceSize;
                float ox = Mathf.Max(0f, Mathf.Abs(local.x - cx) - half), oz = Mathf.Max(0f, Mathf.Abs(local.z - cz) - half);
                return Mathf.Sqrt(ox * ox + oz * oz) + (p.x != placeX && p.y != placeY ? 5f : 0f);
            }
            order.Sort((a, b) =>
            {
                int byDistance = Distance(a).CompareTo(Distance(b));
                return byDistance != 0 ? byDistance : (a.y * 1000 + a.x).CompareTo(b.y * 1000 + b.x);
            });
            return order;
        }
    }
}
