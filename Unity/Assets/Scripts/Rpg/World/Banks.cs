using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Lets the land slope gently to every lake: near a shore no ground stands like a wall above the liquid, and the
    /// liquid does not stand above the ground. Points lie a metre apart.
    /// </summary>
    public sealed class Banks
    {
        private const float Up = 0.3f, Down = 0.15f;
        private readonly int _width, _depth;
        private readonly float[] _most, _least;

        public Banks(int width, int depth)
        {
            (_width, _depth) = (width, depth);
            _most = new float[width * depth];
            _least = new float[width * depth];
            for (int i = 0; i < _most.Length; i++) (_most[i], _least[i]) = (float.MaxValue, float.MinValue);
        }

        public void Shore(int index, float level) => (_most[index], _least[index]) = (level + 0.4f, level + 0.3f);

        /// <summary>Carries the limits from the shores over the land, there and back.</summary>
        public void Spread()
        {
            for (int z = 0; z < _depth; z++)
            for (int x = 0; x < _width; x++) { From(x, z, -1, 0); From(x, z, 0, -1); From(x, z, -1, -1); From(x, z, 1, -1); }
            for (int z = _depth - 1; z >= 0; z--)
            for (int x = _width - 1; x >= 0; x--) { From(x, z, 1, 0); From(x, z, 0, 1); From(x, z, 1, 1); From(x, z, -1, 1); }
            if (_depth > 1) // A row may need the other direction too.
                for (int z = 0; z < _depth; z++)
                {
                    for (int x = _width - 2; x >= 0; x--) From(x, z, 1, 0);
                    for (int x = 1; x < _width; x++) From(x, z, -1, 0);
                }
        }

        private void From(int x, int z, int dx, int dz)
        {
            int nx = x + dx, nz = z + dz;
            if (nx < 0 || nz < 0 || nx >= _width || nz >= _depth) return;
            int i = z * _width + x, j = nz * _width + nx;
            float length = dx != 0 && dz != 0 ? 1.4142f : 1f;
            if (_most[j] < float.MaxValue) _most[i] = Mathf.Min(_most[i], _most[j] + Up * length);
            if (_least[j] > float.MinValue) _least[i] = Mathf.Max(_least[i], _least[j] - Down * length);
        }

        /// <summary>The height the land may have here.</summary>
        public float Keep(int index, float height) => _least[index] > _most[index] ? 0.5f * (_least[index] + _most[index])
            : Mathf.Clamp(height, _least[index], _most[index]);
    }
}
