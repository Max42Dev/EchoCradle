using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>What is saved of a border between two places. The place that is written first decides it.</summary>
    public sealed class PlaceBorder
    {
        /// <summary>The ten squares along it, from west to east or from south to north.</summary>
        public List<MapLegend> Squares { get; set; } = new List<MapLegend>();
        /// <summary>World height of the surface of every lake that crosses it, in the same order.</summary>
        public List<float> Levels { get; set; } = new List<float>();
    }

    /// <summary>
    /// The finished land and liquid along one border of a place, a value every metre. Both places compute them from
    /// the saved <see cref="PlaceBorder"/> alone, so they always meet.
    /// </summary>
    public sealed class PlaceEdge
    {
        public const int Count = PlaceGround.Half * 2 + 1;
        /// <summary>At the corners, where four places meet, every border is the plain land of the area map.</summary>
        private const float Corner = 12f;

        /// <summary>World height of the ground, by position along the border from -75.</summary>
        public readonly float[] Height = new float[Count];
        /// <summary>0..1: how much of a lake is here, and how deep the map says it is.</summary>
        public readonly float[] Wet = new float[Count], Depth = new float[Count];
        /// <summary>World height of the liquid surface of the lake nearest to this point; null on a border without a lake.</summary>
        public float[] Level { get; private set; }
        /// <summary>Which lake is nearest, counted from the start; only where <see cref="Level"/> is set.</summary>
        public readonly int[] Lake = new int[Count];
        public int Lakes { get; private set; }
        /// <summary>The levels of the lakes are known.</summary>
        public bool Settled { get; private set; }
        public string Liquid { get; private set; } = "";

        /// <param name="border">Null: nothing is decided, the border is the plain land.</param>
        /// <param name="middle">World position of the middle of the border.</param>
        /// <param name="upright">The border runs from south to north.</param>
        public static PlaceEdge Of(WorldAtlas atlas, PlaceBorder border, Vector2 middle, bool upright)
        {
            var edge = new PlaceEdge { Settled = true };
            var land = new float[Count];
            Vector2 World(int i) => middle + (upright ? new Vector2(0f, i - PlaceGround.Half) : new Vector2(i - PlaceGround.Half, 0f));
            for (int i = 0; i < Count; i++) land[i] = edge.Height[i] = atlas.LandHeight(World(i).x, World(i).y);
            if (border == null) return edge;

            MapLegend At(int x, int z) => border.Squares[Mathf.Clamp(upright ? z : x, 0, GridMap.Size - 1)];
            for (int i = 0; i < Count; i++)
            {
                float t = i - PlaceGround.Half;
                // Across the border every square counts the same, so any place inside 0-9 will do.
                (float offset, float wet, float depth) = PlaceGroundBuilder.Blend(At, upright ? 0f : t, upright ? t : 0f, World(i).x, World(i).y, atlas.Seed);
                float corner = CornerAt(i);
                edge.Height[i] += offset * corner;
                edge.Wet[i] = wet * corner;
                edge.Depth[i] = depth;
            }
            edge.FindLakes(border, land);
            if (edge.Lakes > 0) edge.Shores(land, World);
            return edge;
        }

        private static float CornerAt(int i) => TerrainNoise.Step(0f, Corner, PlaceGround.Half - Mathf.Abs(i - PlaceGround.Half));

        private void FindLakes(PlaceBorder border, float[] land)
        {
            var spans = new List<(int from, int to)>();
            for (int i = 0; i < Count; i++)
            {
                if (Wet[i] <= 0.5f) continue;
                int from = i;
                while (i + 1 < Count && Wet[i + 1] > 0.5f) i++;
                spans.Add((from, i));
            }
            Lakes = spans.Count;
            if (Lakes == 0)
            {
                Array.Clear(Wet, 0, Count); // Too little for a lake.
                return;
            }
            Settled = border.Levels.Count == Lakes;
            List<float> levels = Settled ? border.Levels
                : spans.Select(s => PlaceGroundBuilder.LiquidLevel(Enumerable.Range(s.from, s.to - s.from + 1).Select(i => land[i]))).ToList();
            Level = new float[Count];
            for (int i = 0; i < Count; i++)
            {
                int Away(int k) => Mathf.Max(0, Mathf.Max(spans[k].from - i, i - spans[k].to));
                for (int k = 1; k < Lakes; k++) if (Away(k) < Away(Lake[i])) Lake[i] = k;
                Level[i] = levels[Lake[i]];
            }
            // The shore of a lake counts only where it is connected with it.
            var keep = new bool[Count];
            foreach ((int from, int to) in spans)
            {
                for (int k = to; k >= 0 && (k >= from || Wet[k] >= PlaceGroundBuilder.ShoreWet); k--) keep[k] = true;
                for (int k = to; k < Count && Wet[k] >= PlaceGroundBuilder.ShoreWet; k++) keep[k] = true;
            }
            for (int i = 0; i < Count; i++) if (!keep[i]) Wet[i] = 0f;
            MapLegend lake = border.Squares.Find(s => s.Shape == "basin" && s.Liquid.Length > 0);
            if (lake != null) Liquid = lake.Liquid;
        }

        private void Shores(float[] land, Func<int, Vector2> world)
        {
            var banks = new Banks(Count, 1);
            for (int i = 0; i < Count; i++) if (Wet[i] > 0.5f) banks.Shore(i, Level[i]);
            banks.Spread();
            for (int i = 0; i < Count; i++)
                Height[i] = TerrainNoise.Lerp(land[i], PlaceGroundBuilder.GroundAt(Wet[i], Depth[i], Level[i], banks.Keep(i, Height[i]), world(i)), CornerAt(i));
        }
    }
}
