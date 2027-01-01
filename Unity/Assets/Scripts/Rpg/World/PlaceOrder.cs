using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Which models a square still lacks.</summary>
    public struct ModelNeed
    {
        /// <summary>Things are missing (people perhaps too).</summary>
        public bool Things;
        /// <summary>Only people or creatures are missing.</summary>
        public bool People;
        /// <summary>All were made before and only have to be loaded.</summary>
        public bool Stored;
    }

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

        /// <summary>
        /// The square whose models are made next, or -1: a place the player waits for, then what only has to be
        /// loaded, then things, and people last (their models seldom fit beside the language model).
        /// </summary>
        /// <param name="needs">In the order of the squares.</param>
        /// <param name="firstIsWanted">The player waits for the first square.</param>
        public static int NextModels(IReadOnlyList<ModelNeed> needs, bool firstIsWanted)
        {
            int things = -1, people = -1, stored = -1;
            for (int i = 0; i < needs.Count; i++)
            {
                ModelNeed need = needs[i];
                if (!need.Things && !need.People) continue;
                if (i == 0 && firstIsWanted) return 0;
                if (need.Stored && stored < 0) stored = i;
                if (need.Things && things < 0) things = i;
                if (need.People && people < 0) people = i;
            }
            return stored >= 0 ? stored : things >= 0 ? things : people;
        }
    }
}
