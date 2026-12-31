using System;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Footprints and impacts in soft ground around the player. A small picture of their depth follows the
    /// player; the ground reads it. The oldest prints fade.
    /// </summary>
    public sealed class GroundTracks : IDisposable
    {
        private const int Size = 512, Most = 160;
        private const float Metres = 32f, Lasts = 120f;
        private static readonly int Picture = Shader.PropertyToID("_Tracks"), At = Shader.PropertyToID("_TracksAt"), Walkers = Shader.PropertyToID("_Walkers");

        private struct Print
        {
            public Vector2 At, Front;
            public float Length, Width, Depth, Born;
        }

        private readonly Texture2D _texture = new Texture2D(Size, Size, TextureFormat.R8, false, true) { name = "Tracks", wrapMode = TextureWrapMode.Clamp };
        private readonly byte[] _pixels = new byte[Size * Size];
        private readonly Print[] _prints = new Print[Most];
        private readonly Vector4[] _walkers = new Vector4[8];
        private int _next, _walkerCount;
        private float _walked;
        private Vector2 _last;
        private bool _left;

        public GroundTracks() => Draw(Vector2.zero, 0f);

        /// <summary>Call every frame with the player's feet; a print appears every step.</summary>
        public void Walk(Vector3 feet, Vector3 front, bool onGround, float now)
        {
            var at = new Vector2(feet.x, feet.z);
            float moved = Vector2.Distance(at, _last);
            _last = at;
            if (!onGround || moved > 3f) { _walked = 0f; return; }
            _walked += moved;
            if (_walked < 0.72f) return;
            _walked = 0f;
            _left = !_left;
            var ahead = new Vector2(front.x, front.z).normalized;
            var side = new Vector2(ahead.y, -ahead.x) * (_left ? -0.11f : 0.11f);
            Add(at + side, ahead, 0.29f, 0.115f, 0.75f, now);
        }

        /// <summary>Something hit the ground.</summary>
        public void Impact(Vector3 point, float radius, float now) => Add(new Vector2(point.x, point.z), Vector2.up, radius * 2f, radius * 2f, 1f, now);

        /// <summary>The world moved under the player: another place is the middle now.</summary>
        public void Shift(Vector3 by)
        {
            var step = new Vector2(by.x, by.z);
            for (int i = 0; i < Most; i++) _prints[i].At += step;
            _last += step;
            Draw(_last, float.NaN);
        }

        public void Clear()
        {
            Array.Clear(_prints, 0, Most);
            Draw(_last, 0f);
        }

        public void BeginWalkers()
        {
            _walkerCount = 0;
            Array.Clear(_walkers, 0, _walkers.Length);
        }

        /// <summary>Somebody whose legs push the grass aside.</summary>
        public void Walker(Vector3 feet, float radius)
        {
            if (_walkerCount < _walkers.Length) _walkers[_walkerCount++] = new Vector4(feet.x, feet.y, feet.z, radius);
        }

        public void EndWalkers() => Shader.SetGlobalVectorArray(Walkers, _walkers);

        public void Dispose()
        {
            Shader.SetGlobalVector(At, Vector4.zero);
            SurfaceLibrary.Destroy(_texture);
        }

        private float _drawnAt;

        private void Add(Vector2 at, Vector2 front, float length, float width, float depth, float now)
        {
            _prints[_next] = new Print { At = at, Front = front, Length = length, Width = width, Depth = depth, Born = now };
            _next = (_next + 1) % Most;
            Draw(at, now);
        }

        private void Draw(Vector2 middle, float now)
        {
            if (float.IsNaN(now)) now = _drawnAt;
            _drawnAt = now;
            Array.Clear(_pixels, 0, _pixels.Length);
            const float perMetre = Size / Metres;
            foreach (Print p in _prints)
            {
                if (p.Depth <= 0f) continue;
                float left = p.Depth * Mathf.Clamp01((Lasts - (now - p.Born)) / (Lasts * 0.4f));
                Vector2 c = (p.At - middle) * perMetre + Vector2.one * (Size * 0.5f);
                float reach = Mathf.Max(p.Length, p.Width) * 0.75f * perMetre + 1f;
                if (left <= 0f || c.x < reach || c.y < reach || c.x > Size - reach - 1 || c.y > Size - reach - 1) continue;
                bool foot = p.Length > p.Width;
                for (int y = (int)(c.y - reach); y <= c.y + reach; y++)
                for (int x = (int)(c.x - reach); x <= c.x + reach; x++)
                {
                    var d = new Vector2(x + 0.5f - c.x, y + 0.5f - c.y) / perMetre;
                    float along = Vector2.Dot(d, p.Front) / (p.Length * 0.5f), across = (d.x * p.Front.y - d.y * p.Front.x) / (p.Width * 0.5f);
                    // A foot is narrow in the middle; an impact is round.
                    if (foot) across /= 1f - 0.35f * Mathf.Exp(-12f * (along + 0.25f) * (along + 0.25f));
                    float r = Mathf.Sqrt(along * along + across * across), deep = Mathf.Clamp01((1.15f - r) / 0.45f) * left;
                    int i = y * Size + x;
                    _pixels[i] = (byte)Mathf.Max(_pixels[i], deep * 255f);
                }
            }
            _texture.SetPixelData(_pixels, 0);
            _texture.Apply(false);
            Shader.SetGlobalTexture(Picture, _texture);
            Shader.SetGlobalVector(At, new Vector4(middle.x, middle.y, Metres, 1f));
        }
    }
}
