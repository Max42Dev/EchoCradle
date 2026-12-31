using System;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A few real lights that stand at the lamps nearest to the viewer. They fade in and out, never pop.</summary>
    public sealed class LampLights : IDisposable
    {
        private const int Count = 12;
        private const float Sight = 70f;
        private static readonly int LampsAt = Shader.PropertyToID("_LampsAt"), LampsColor = Shader.PropertyToID("_LampsColor");
        private readonly Light[] _lights = new Light[Count];
        private readonly Lamp[] _nearest = new Lamp[Count], _shown = new Lamp[Count];
        private readonly float[] _far = new float[Count], _power = new float[Count];
        private readonly Vector4[] _at = new Vector4[Count], _color = new Vector4[Count];
        private float _last = -1f;

        public LampLights(Transform parent)
        {
            for (int i = 0; i < Count; i++)
            {
                var holder = new GameObject("Lamp Light");
                holder.transform.SetParent(parent, false);
                Light light = holder.AddComponent<Light>();
                light.type = LightType.Point;
                light.shadows = LightShadows.None;
                light.enabled = false;
                _lights[i] = light;
            }
        }

        /// <param name="dark">0 = day, 1 = night.</param>
        public void Show(Vector3 eye, float dark)
        {
            float now = Time.realtimeSinceStartup, step = _last < 0f ? 1f : Mathf.Clamp01((now - _last) * 1.5f);
            _last = now;
            FindNearest(eye, dark);
            for (int i = 0; i < Count; i++)
            {
                bool wanted = _shown[i] != null && Array.IndexOf(_nearest, _shown[i]) >= 0;
                _power[i] = Mathf.MoveTowards(_power[i], wanted ? 1f : 0f, step);
                if (_power[i] <= 0f) _shown[i] = null;
            }
            foreach (Lamp lamp in _nearest)
            {
                if (lamp == null || Array.IndexOf(_shown, lamp) >= 0) continue;
                int free = Array.IndexOf(_shown, null);
                if (free < 0) break;
                _shown[free] = lamp;
                _power[free] = step;
            }
            for (int i = 0; i < Count; i++)
            {
                Light light = _lights[i];
                Lamp lamp = _shown[i];
                light.enabled = lamp != null && dark > 0.01f;
                _at[i] = _color[i] = Vector4.zero;
                if (!light.enabled) continue;
                light.transform.position = lamp.Position;
                light.color = lamp.Color;
                light.range = lamp.Reach * 1.6f;
                light.intensity = _power[i] * dark * Mathf.Lerp(1.6f, 4.2f, Mathf.Clamp01(lamp.Reach / 12f));
                Color c = lamp.Color.linear * (_power[i] * dark);
                _at[i] = new Vector4(light.transform.position.x, light.transform.position.y, light.transform.position.z, lamp.Reach);
                _color[i] = new Vector4(c.r, c.g, c.b, 1f);
            }
            Shader.SetGlobalVectorArray(LampsAt, _at);
            Shader.SetGlobalVectorArray(LampsColor, _color);
        }

        public void Hide()
        {
            for (int i = 0; i < Count; i++) { _shown[i] = null; _power[i] = 0f; _lights[i].enabled = false; _color[i] = Vector4.zero; }
            Shader.SetGlobalVectorArray(LampsColor, _color);
        }

        public void Dispose()
        {
            foreach (Light light in _lights) if (light != null) SurfaceLibrary.Destroy(light.gameObject);
        }

        private void FindNearest(Vector3 eye, float dark)
        {
            for (int i = 0; i < Count; i++) { _nearest[i] = null; _far[i] = Sight * Sight; }
            if (dark <= 0.01f) return;
            for (int k = 0; k < Lamp.All.Count; k++)
            {
                Lamp lamp = Lamp.All[k];
                float far = (lamp.Position - eye).sqrMagnitude;
                if (far >= _far[Count - 1]) continue;
                int i = Count - 1;
                for (; i > 0 && _far[i - 1] > far; i--) { _far[i] = _far[i - 1]; _nearest[i] = _nearest[i - 1]; }
                _far[i] = far;
                _nearest[i] = lamp;
            }
        }
    }
}
