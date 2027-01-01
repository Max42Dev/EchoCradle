using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Keeps mouse look turning without limit for both kinds of pointer. A local mouse is
    /// relative: the hidden cursor is pulled back to the centre before it reaches the window
    /// edge. Remote desktops (DCV, RDP, VNC) usually send absolute positions instead, so the
    /// mouse deltas stop once the viewer's pointer reaches the edge of its screen (about one
    /// turn at the default sensitivity). Such a pointer is recognised because it jumps straight
    /// back after a recentre; from then on, holding it at the left or right edge keeps turning.
    /// Plain C# (no scene or OS access) so it is unit-testable; the controller warps the cursor.
    /// </summary>
    public sealed class MouseLookPointer
    {
        /// <summary>A relative pointer is recentred once it is this far (fraction of the window) from the centre.</summary>
        public const float RecenterFraction = 0.25f;
        /// <summary>Width (fraction of the window) of the band at the left and right edges that keeps turning.</summary>
        public const float EdgeFraction = 0.08f;
        /// <summary>A single-frame jump of this much (fraction of the window width) right after a recentre is an absolute pointer.</summary>
        public const float JumpFraction = 0.15f;
        /// <summary>How long after a recentre a jump back counts.</summary>
        public const float DetectSeconds = 1f;

        private bool _hasLast;
        private Vector2 _last;
        private bool _checking;
        private Vector2 _warpFrom;
        private float _warpTime;

        /// <summary>The pointer reports absolute positions (remote desktop); stays set for the session.</summary>
        public bool IsAbsolute { get; private set; }

        /// <summary>Forget the last position (mouse look starts again; the cursor was free meanwhile).</summary>
        public void Restart()
        {
            _hasLast = false;
            _checking = false;
        }

        /// <summary>
        /// Feeds this frame's cursor position (window pixels, origin bottom-left). Returns true
        /// when the caller should warp the cursor to the window centre now.
        /// </summary>
        public bool Step(Vector2 position, Vector2 window, float time)
        {
            if (!Inside(position, window))
            {
                Restart();
                return false;
            }
            if (_checking && _hasLast)
            {
                if (time - _warpTime > DetectSeconds) _checking = false;
                else if ((position - _last).magnitude > JumpFraction * window.x &&
                         (position - _warpFrom).magnitude < (_last - _warpFrom).magnitude * 0.5f)
                {
                    IsAbsolute = true;
                    _checking = false;
                }
            }
            _last = position;
            _hasLast = true;
            if (IsAbsolute) return false;

            Vector2 offset = position - window * 0.5f;
            if (Mathf.Abs(offset.x) <= RecenterFraction * window.x && Mathf.Abs(offset.y) <= RecenterFraction * window.y)
                return false;
            _checking = true;
            _warpFrom = position;
            _warpTime = time;
            _last = window * 0.5f;
            return true;
        }

        /// <summary>
        /// A confined cursor is always inside. A minimised window reports far-away positions, which
        /// say nothing about the kind of pointer.
        /// </summary>
        private static bool Inside(Vector2 position, Vector2 window) =>
            position.x >= -1f && position.y >= -1f && position.x <= window.x + 1f && position.y <= window.y + 1f;

        /// <summary>
        /// -1..1: how far an absolute pointer is pushed into the left (negative) or right
        /// (positive) edge band; 0 for a relative pointer or away from the edges.
        /// </summary>
        public float EdgeTurn(Vector2 position, Vector2 window)
        {
            if (!IsAbsolute || window.x <= 0f || !Inside(position, window)) return 0f;
            float band = EdgeFraction * window.x;
            if (position.x < band) return -Mathf.Clamp01((band - position.x) / band);
            float right = window.x - band;
            return position.x > right ? Mathf.Clamp01((position.x - right) / band) : 0f;
        }
    }
}
