using System;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Fireflies, dust, snow, embers: whatever the map says floats in the air of a place.</summary>
    public sealed class AirMotes : IDisposable
    {
        private const int Count = 2600;
        private static readonly int ColorId = Shader.PropertyToID("_MoteColor"), MoteId = Shader.PropertyToID("_Mote");
        private readonly GameObject _holder;
        private readonly MeshRenderer _renderer;
        private readonly Material _material;
        private readonly Mesh _mesh;
        private AirRecipe _shown;
        private float _power, _last = -1f;

        public AirMotes(Transform parent)
        {
            var random = new System.Random(5);
            float R() => (float)random.NextDouble();
            var vertices = new Vector3[Count * 4];
            var uv = new Vector2[Count * 4];
            var colors = new Color[Count * 4];
            var triangles = new int[Count * 6];
            for (int i = 0; i < Count; i++)
            {
                var at = new Vector3(R(), R(), R());
                var numbers = new Color(R(), R(), R(), R());
                for (int k = 0; k < 4; k++)
                {
                    vertices[i * 4 + k] = at;
                    uv[i * 4 + k] = new Vector2((k & 1) * 2 - 1, (k >> 1) * 2 - 1);
                    colors[i * 4 + k] = numbers;
                }
                int t = i * 6, v = i * 4;
                triangles[t] = v; triangles[t + 1] = v + 2; triangles[t + 2] = v + 1;
                triangles[t + 3] = v + 1; triangles[t + 4] = v + 2; triangles[t + 5] = v + 3;
            }
            _mesh = new Mesh { name = "Motes", vertices = vertices, uv = uv, colors = colors, triangles = triangles, bounds = new Bounds(Vector3.zero, Vector3.one * 1e5f) };
            _material = new Material(Shader.Find("EchoCradle/Motes"));
            _holder = new GameObject("Air Motes");
            _holder.transform.SetParent(parent, false);
            _holder.AddComponent<MeshFilter>().sharedMesh = _mesh;
            _renderer = _holder.AddComponent<MeshRenderer>();
            _renderer.sharedMaterial = _material;
            _renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            _renderer.enabled = false;
        }

        /// <param name="air">Of the place where the viewer is; null = clear.</param>
        public void Show(AirRecipe air, float day)
        {
            float now = Time.realtimeSinceStartup, step = _last < 0f ? 1f : Mathf.Clamp01((now - _last) * 0.4f);
            _last = now;
            float wanted = air == null ? 0f : air.When == "night" ? 1f - day : air.When == "day" ? day : 1f;
            // One kind goes before the next one comes.
            if (_shown != air && _power <= 0f) _shown = air;
            _power = Mathf.MoveTowards(_power, _shown == air ? wanted : 0f, step);
            _renderer.enabled = _shown != null && _power > 0.001f;
            if (!_renderer.enabled) return;
            Color c = SurfaceBaker.ToColor(_shown.Color).linear;
            _material.SetVector(ColorId, new Vector4(c.r, c.g, c.b, _shown.Glow));
            _material.SetVector(MoteId, new Vector4(_shown.Size, _shown.Amount * _power, Array.IndexOf(AirRecipe.Ways, _shown.Moves), 0f));
        }

        public void Dispose()
        {
            SurfaceLibrary.Destroy(_holder);
            SurfaceLibrary.Destroy(_material);
            SurfaceLibrary.Destroy(_mesh);
        }
    }
}
