using System;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Shows the sky and lights the land. A light that turns a little every frame makes the edges of its shadows
    /// crawl. So there are two lights: each stands still while it is seen, one for this game minute and one for
    /// the next, and the light fades from the first to the second. A light only moves while it is dark.
    /// The change from sun to moon needs nothing more.
    /// </summary>
    public sealed class SkyView : IDisposable
    {
        private readonly Light[] _lights = new Light[2];
        private readonly Material _material, _menuSky;
        private readonly SkyMirror _mirror;
        /// <summary>Colours, glow and focus of the whole picture.</summary>
        public SceneLook Look { get; }
        private readonly LampLights _lamps;
        private readonly AirMotes _motes;
        /// <summary>What floats in the air here.</summary>
        public AirRecipe Air { get; set; }
        /// <summary>Where the viewer is: only the lamps near to it give light.</summary>
        public Vector3 Eye { get; set; }
        private readonly Vector4[] _dir = new Vector4[Heavens.MaxBodies], _axis = new Vector4[Heavens.MaxBodies],
            _color = new Vector4[Heavens.MaxBodies], _color2 = new Vector4[Heavens.MaxBodies], _ring = new Vector4[Heavens.MaxBodies];

        /// <summary>Light is computed in linear colours, where the same numbers look darker.</summary>
        private const float SunStrength = 1.9f;
        /// <summary>Too dark to see, but not so dark that Unity leaves the light out with its shadows.</summary>
        private const float Unseen = 0.02f;

        public SkyView(Transform parent)
        {
            for (int i = 0; i < _lights.Length; i++)
            {
                var holder = new GameObject(i == 0 ? "Sky Light" : "Sky Light (next)");
                holder.transform.SetParent(parent, false);
                Light light = holder.AddComponent<Light>();
                light.type = LightType.Directional;
                light.renderMode = LightRenderMode.ForcePixel;
                light.shadows = LightShadows.Soft;
                light.shadowStrength = 0.85f;
                light.shadowBias = 0.04f;
                light.shadowNormalBias = 0.5f;
                _lights[i] = light;
            }
            _menuSky = RenderSettings.skybox;
            _material = new Material(Shader.Find("EchoCradle/PlaceSky"));
            _mirror = new SkyMirror(parent);
            Look = new SceneLook(parent);
            _lamps = new LampLights(parent);
            _motes = new AirMotes(parent);
            ShowMenu();
        }

        /// <summary>Plain light while no world is open.</summary>
        public void ShowMenu()
        {
            _lights[0].transform.rotation = Quaternion.Euler(48f, -35f, 0f);
            _lights[0].color = new Color(1f, 0.97f, 0.92f);
            _lights[0].intensity = 1.15f;
            _lights[0].enabled = true;
            _lights[1].enabled = false;
            FadingShadows.Next = null;
            RenderSettings.skybox = _menuSky;
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Skybox;
            RenderSettings.fog = false;
            _mirror.Hide();
            Look.Show(default, 1f);
            Look.Focus(0f);
            _lamps.Hide();
            _motes.Show(null, 1f);
            Mist.On = false;
        }

        /// <param name="minutes">Game time with its fraction.</param>
        public void Show(Heavens heavens, SkyAir air, uint seed, double minutes)
        {
            double minute = Math.Floor(minutes);
            float next = (float)(minutes - minute);
            int even = (long)minute % 2 == 0 ? 0 : 1;
            SkyLight now = SkyState.Light(heavens, air, seed, minute), then = SkyState.Light(heavens, air, seed, minute + 1);
            // One light shines and the other only casts the shadows of the next minute: see FadingShadows.
            var shine = new SkyLight
            {
                Direction = now.Direction, Color = Color.Lerp(now.Color, then.Color, next), Intensity = Mathf.Lerp(now.Intensity, then.Intensity, next) * SunStrength
            };
            then.Intensity = Unseen;
            Set(_lights[even], shine);
            Set(_lights[1 - even], then);
            RenderSettings.sun = _lights[even];
            FadingShadows.Next = _lights[1 - even];
            FadingShadows.Fade = next;
            FadingShadows.Towards = Vector3.Slerp(now.Direction, then.Direction, next).normalized;

            int sun = SkyState.HighestSun(heavens, seed, minutes);
            Vector3 sunAt = sun < 0 ? Vector3.up : SkyState.Direction(heavens, sun, seed, minutes);
            float elevation = SkyState.Elevation(sunAt), day = SkyState.Day(heavens, seed, minutes);
            float dusk = sun < 0 ? 0f : Mathf.Exp(-Mathf.Pow((elevation - 1f) / 8f, 2f)) * (1f - 0.5f * air.Clouds);
            Color sunColor = sun < 0 ? air.Sun : Color.Lerp(SurfaceBaker.ToColor(heavens.Bodies[sun].Color), air.Sun, 0.5f);
            Color warm = SkyState.Warm(sunColor);
            // A little of the place's own air stays visible at night.
            Color top = Color.Lerp(Color.Lerp(SurfaceBaker.ToColor(heavens.NightTop), air.Top, 0.06f), air.Top, day);
            Color horizon = Color.Lerp(Color.Lerp(SurfaceBaker.ToColor(heavens.NightHorizon), air.Horizon, 0.08f), air.Horizon, day);
            horizon = Color.Lerp(horizon, Color.Lerp(horizon, warm, 0.7f) * 0.9f, dusk * 0.45f);

            _material.SetVector("_Top", top);
            _material.SetVector("_Horizon", horizon);
            _material.SetVector("_CloudColor", Color.Lerp(horizon, Color.Lerp(sunColor, warm, dusk), 0.55f * Mathf.Max(day, dusk * 0.5f)));
            _material.SetFloat("_Clouds", air.Clouds);
            _material.SetFloat("_Day", day);
            _material.SetVector("_Dusk", new Vector4(warm.r, warm.g, warm.b, dusk));
            _material.SetVector("_SunDirection", sunAt);
            Color band = SurfaceBaker.ToColor(heavens.BandColor);
            _material.SetVector("_Band", new Vector4(band.r, band.g, band.b, heavens.Band));
            _material.SetFloat("_Stars", heavens.Stars);
            // The stars turn once a day around the axis of the sky.
            float turn = sun < 0 ? 0f : (float)(minutes % GameClock.MinutesPerDay / GameClock.MinutesPerDay * 2.0 * Math.PI);
            Vector3 up = new Vector3(0f, 0.77f, -0.64f).normalized;
            _material.SetVector("_StarX", Vector3.right * Mathf.Cos(turn) + up * Mathf.Sin(turn));
            _material.SetVector("_StarY", up * Mathf.Cos(turn) - Vector3.right * Mathf.Sin(turn));
            _material.SetVector("_StarZ", Vector3.Cross(Vector3.right, up));

            int count = heavens.Bodies.Count;
            for (int i = 0; i < count; i++)
            {
                SkyBody body = heavens.Bodies[i];
                Vector3 at = SkyState.Direction(heavens, i, seed, minutes), axis = SkyState.Axis(body, at);
                Color c = SurfaceBaker.ToColor(body.Color), c2 = SurfaceBaker.ToColor(body.Color2);
                Color ring = body.Ring.Length > 0 ? SurfaceBaker.ToColor(body.Ring) : Color.black;
                if (body.IsSun) c = Color.Lerp(c, SkyState.Warm(c), 0.6f * (1f - SkyState.Smooth(0f, 22f, SkyState.Elevation(at))));
                _dir[i] = new Vector4(at.x, at.y, at.z, body.Size * 0.5f * Mathf.Deg2Rad);
                _axis[i] = new Vector4(axis.x, axis.y, axis.z, body.IsSun ? 1f : 0f);
                _color[i] = new Vector4(c.r, c.g, c.b, SkyState.Smooth(-10f, 1f, SkyState.Elevation(at)));
                _color2[i] = new Vector4(c2.r, c2.g, c2.b, body.Pattern == "craters" ? 1f : body.Pattern == "bands" ? 2f : 0f);
                _ring[i] = new Vector4(ring.r, ring.g, ring.b, body.Ring.Length > 0 ? 1f : 0f);
            }
            _material.SetFloat("_BodyCount", count);
            _material.SetFloat("_SelfLit", sun < 0 ? 1f : 0f);
            _material.SetVectorArray("_BodyDir", _dir);
            _material.SetVectorArray("_BodyAxis", _axis);
            _material.SetVectorArray("_BodyColor", _color);
            _material.SetVectorArray("_BodyColor2", _color2);
            _material.SetVectorArray("_BodyRing", _ring);

            RenderSettings.skybox = _material;
            Shader.SetGlobalFloat("_Night", 1f - day);
            // The wind turns slowly in the course of the day.
            float from = (float)(minutes % (GameClock.MinutesPerDay * 7) / GameClock.MinutesPerDay * 1.7 + seed % 7u);
            Shader.SetGlobalVector("_WindAir", new Vector4(Mathf.Sin(from), 0f, Mathf.Cos(from), air.Wind));
            // The sky may be any colour; the light is only tinted by it, so things keep their own colours.
            float lift = Mathf.Lerp(3.6f, 1.15f, day);
            RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = Tint(Color.Lerp(top, horizon, 0.5f)) * (0.62f * lift);
            RenderSettings.ambientEquatorColor = Tint(horizon) * (0.45f * lift);
            RenderSettings.ambientGroundColor = Tint(horizon) * (0.25f * lift);
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = horizon;
            // The air closes before the end of the built land (at least 150 m around the player).
            RenderSettings.fogStartDistance = Mathf.Lerp(70f, 5f, air.Haze);
            RenderSettings.fogEndDistance = Mathf.Lerp(148f, 90f, air.Haze);
            _mirror.Show(minutes);
            Look.Show(air, day);
            _lamps.Show(Eye, 1f - day);
            _motes.Show(Air, day);
            Color far = (Color.Lerp(top, horizon, 0.7f)).linear;
            Mist.On = true;
            Mist.Air = new Vector4(air.Mist, 0.16f, 0f, 0f);
            Mist.Light = new Vector4(far.r, far.g, far.b, 0f) * 0.55f;
        }

        public void Dispose()
        {
            FadingShadows.Next = null;
            foreach (Light light in _lights) if (light != null) SurfaceLibrary.Destroy(light.gameObject);
            _mirror.Dispose();
            Look.Dispose();
            _lamps.Dispose();
            _motes.Dispose();
            Mist.On = false;
            SurfaceLibrary.Destroy(_material);
        }

        private static void Set(Light light, SkyLight state)
        {
            light.transform.rotation = Quaternion.LookRotation(-state.Direction, Mathf.Abs(state.Direction.y) > 0.99f ? Vector3.forward : Vector3.up);
            light.color = state.Color;
            light.intensity = state.Intensity;
            light.enabled = light.intensity > 0f;
        }

        private static Color Tint(Color c) => Color.Lerp(c, Color.white * Mathf.Max(c.grayscale, 0.3f), 0.55f);
    }
}
