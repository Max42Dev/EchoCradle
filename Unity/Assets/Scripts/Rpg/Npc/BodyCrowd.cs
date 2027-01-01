using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Keeps bodies out of each other: everybody is a circle on the ground, and who overlaps is pushed
    /// apart, the lighter one more. Who walks into somebody slips past on the right instead of standing nose to nose.
    /// </summary>
    public sealed class BodyCrowd
    {
        public struct Body
        {
            public Vector2 At;
            /// <summary>Where it wants to go, metres per second.</summary>
            public Vector2 Velocity;
            public float Radius, Kilograms, Height;
            /// <summary>Gives way to nobody.</summary>
            public bool Stays;
        }

        private const int Rounds = 4;
        private const float TallestStep = 1.6f, Slip = 0.5f;

        private Body[] _bodies = new Body[16];
        private Vector2[] _from = new Vector2[16];

        public int Count { get; private set; }
        public void Clear() => Count = 0;
        public Vector2 PositionOf(int index) => _bodies[index].At;
        public Vector2 PushOn(int index) => _bodies[index].At - _from[index];

        public int Add(Body body)
        {
            if (Count == _bodies.Length)
            {
                System.Array.Resize(ref _bodies, Count * 2);
                System.Array.Resize(ref _from, Count * 2);
            }
            _bodies[Count] = body;
            _from[Count] = body.At;
            return Count++;
        }

        /// <param name="most">Metres a body may be moved at most in this step, so that nobody jumps.</param>
        public void Separate(float most)
        {
            for (int round = 0; round < Rounds; round++)
            {
                bool any = false;
                for (int i = 0; i < Count; i++)
                    for (int j = i + 1; j < Count; j++) any |= Part(ref _bodies[i], ref _bodies[j], i, j);
                if (!any) break;
            }
            for (int i = 0; i < Count; i++) _bodies[i].At = _from[i] + Vector2.ClampMagnitude(_bodies[i].At - _from[i], most);
        }

        private static bool Part(ref Body a, ref Body b, int i, int j)
        {
            if (a.Stays && b.Stays || Mathf.Abs(a.Height - b.Height) > TallestStep) return false;
            Vector2 way = a.At - b.At;
            float apart = a.Radius + b.Radius, distance = way.magnitude, inside = apart - distance;
            if (inside <= 0.001f) return false;
            // In exactly the same spot: every pair its own direction, always the same one.
            if (distance < 0.01f) way = new Vector2(Mathf.Cos(i * 2.4f + j), Mathf.Sin(i * 2.4f + j));
            way.Normalize();
            float closing = Vector2.Dot(b.Velocity - a.Velocity, way);
            Vector2 push = way * inside;
            if (closing > 0.3f) push += new Vector2(way.y, -way.x) * (inside * Slip);
            float share = a.Stays ? 0f : b.Stays ? 1f : b.Kilograms / (a.Kilograms + b.Kilograms);
            a.At += push * share;
            b.At -= push * (1f - share);
            return true;
        }

        public static float RadiusOf(CharacterRecord somebody) => Mathf.Clamp((somebody.Scale.X + somebody.Scale.Z) * 0.25f, 0.25f, 0.65f);

        /// <summary>From the size of the body; a grown person has about 75.</summary>
        public static float KilogramsOf(CharacterRecord somebody) => Mathf.Max(1f, somebody.Scale.X * somebody.Scale.Y * somebody.Scale.Z * 70f);
    }
}
