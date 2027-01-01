using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The map pictures of the square the player is in and of its eight neighbours, as far as the player has been
    /// there. Each is painted once on a worker thread, and again only when its ground is another one.
    /// </summary>
    public sealed class SquareMaps : IDisposable
    {
        private sealed class Square
        {
            public RegionRecord Region;
            public PlaceGround Ground;
            public Task<(PlaceGround ground, Color32[] pixels)> Painting;
            public Texture2D Picture;
        }

        private readonly Dictionary<(int, int), Square> _squares = new Dictionary<(int, int), Square>();
        private readonly List<(int, int)> _left = new List<(int, int)>();

        /// <summary>Counts up whenever another picture can be seen.</summary>
        public int Version { get; private set; }

        /// <summary>The player has been there. A place that was only built ahead is not explored.</summary>
        public static bool IsExplored(RegionRecord region, RegionRecord here) => region != null && (region == here || !region.Unvisited);

        /// <summary>The picture of a square; null = not explored, or not painted yet.</summary>
        public Texture2D PictureOf(int x, int y) => _squares.TryGetValue((x, y), out Square square) ? square.Picture : null;

        /// <summary>The place a picture shows; null without a picture.</summary>
        public RegionRecord RegionOf(int x, int y) => PictureOf(x, y) == null ? null : _squares[(x, y)].Region;

        public PlaceGround GroundOf(int x, int y) => _squares.TryGetValue((x, y), out Square square) ? square.Ground : null;

        /// <summary>The smallest block of squares around the player with everything explored in it.</summary>
        public RectInt Explored(RegionRecord here)
        {
            Vector2Int low = new Vector2Int(here.PlaceX, here.PlaceY), high = low;
            foreach ((int x, int y) in _squares.Keys)
            {
                low = Vector2Int.Min(low, new Vector2Int(x, y));
                high = Vector2Int.Max(high, new Vector2Int(x, y));
            }
            return new RectInt(low, high - low + Vector2Int.one);
        }

        /// <summary>Starts what is missing, shows at most one finished picture and drops what is far away. Main thread.</summary>
        public void Update(WorldRepository repo)
        {
            RegionRecord here = repo.CurrentRegion;
            if (here == null) return;
            foreach ((int, int) key in _squares.Keys)
                if (Mathf.Abs(key.Item1 - here.PlaceX) > 1 || Mathf.Abs(key.Item2 - here.PlaceY) > 1) _left.Add(key);
            foreach ((int, int) key in _left) Drop(key);
            _left.Clear();

            bool shown = false;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                (int, int) key = (here.PlaceX + dx, here.PlaceY + dy);
                RegionRecord region = repo.RegionAt(key.Item1, key.Item2);
                if (!IsExplored(region, here)) continue;
                if (_squares.TryGetValue(key, out Square square) && square.Region != region)
                {
                    Drop(key);
                    square = null;
                }
                if (square == null) _squares[key] = square = new Square { Region = region };
                if (square.Painting == null)
                {
                    PlaceGround ground = repo.ReadyGroundOf(region);
                    if (square.Ground == null || ground != null && ground != square.Ground) square.Painting = PaintAsync(repo, region);
                }
                else if (square.Painting.IsCompleted && !shown) shown = Show(square);
            }
        }

        private static Task<(PlaceGround, Color32[])> PaintAsync(WorldRepository repo, RegionRecord region) => Task.Run(() =>
        {
            PlaceGround ground = repo.GroundOf(region);
            return (ground, PlaceMapPainter.Paint(ground));
        });

        private bool Show(Square square)
        {
            Task<(PlaceGround ground, Color32[] pixels)> painting = square.Painting;
            if (painting.IsFaulted) // It stays "painting": the same ground would fail again.
            {
                if (square.Ground == null) Debug.LogWarning("MAP not drawn for " + square.Region.Name + ": " + painting.Exception?.GetBaseException());
                square.Ground = square.Ground ?? PlaceGround.Flat;
                return false;
            }
            square.Painting = null;
            square.Ground = painting.Result.ground;
            SurfaceLibrary.Destroy(square.Picture);
            square.Picture = new Texture2D(PlaceMapPainter.Size, PlaceMapPainter.Size, TextureFormat.RGBA32, true)
                { name = "Map " + square.Region.Name, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear, hideFlags = HideFlags.HideAndDontSave };
            square.Picture.SetPixels32(painting.Result.pixels);
            square.Picture.Apply(true, true);
            Version++;
            return true;
        }

        private void Drop((int, int) key)
        {
            SurfaceLibrary.Destroy(_squares[key].Picture);
            _squares.Remove(key);
            Version++;
        }

        public void Dispose()
        {
            foreach (Square square in _squares.Values) SurfaceLibrary.Destroy(square.Picture);
            _squares.Clear();
            Version++;
        }
    }
}
