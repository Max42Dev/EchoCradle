using System;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>The colours of the air of a place, ready for blending from one place to the next.</summary>
    public struct SkyAir
    {
        public Color Top, Horizon, Sun;
        public float Haze, Clouds, Wind, Mist, Warm, Vivid, Contrast;

        public static SkyAir Of(SkyRecipe r) => new SkyAir
        {
            Top = SurfaceBaker.ToColor(r.Top), Horizon = SurfaceBaker.ToColor(r.Horizon), Sun = SurfaceBaker.ToColor(r.Sun),
            Haze = r.Haze, Clouds = r.Clouds, Wind = r.Wind, Mist = r.Mist, Warm = r.Warm, Vivid = r.Vivid, Contrast = r.Contrast
        };

        public static SkyAir Lerp(SkyAir a, SkyAir b, float t) => new SkyAir
        {
            Top = Color.Lerp(a.Top, b.Top, t), Horizon = Color.Lerp(a.Horizon, b.Horizon, t), Sun = Color.Lerp(a.Sun, b.Sun, t),
            Haze = Mathf.Lerp(a.Haze, b.Haze, t), Clouds = Mathf.Lerp(a.Clouds, b.Clouds, t),
            Wind = Mathf.Lerp(a.Wind, b.Wind, t), Mist = Mathf.Lerp(a.Mist, b.Mist, t), Warm = Mathf.Lerp(a.Warm, b.Warm, t),
            Vivid = Mathf.Lerp(a.Vivid, b.Vivid, t), Contrast = Mathf.Lerp(a.Contrast, b.Contrast, t)
        };
    }

    /// <summary>The one light that casts shadows at a moment: the strongest sun or moon.</summary>
    public struct SkyLight
    {
        /// <summary>Towards the sun or moon.</summary>
        public Vector3 Direction;
        public Color Color;
        public float Intensity;
    }

    /// <summary>
    /// Where everything in the sky stands and what light it gives, computed only from the sky of the world, its
    /// seed and the game time: the same save always shows the same sky.
    /// </summary>
    public static class SkyState
    {
        private const float MinutesPerDay = GameClock.MinutesPerDay;

        /// <summary>Angle on the daily circle: 0 rises in the east, pi/2 highest, pi sets in the west.</summary>
        public static float DayAngle(double minutes, float daylight)
        {
            double x = minutes % MinutesPerDay;
            if (x < 0) x += MinutesPerDay;
            double up = MinutesPerDay * daylight, rise = (MinutesPerDay - up) / 2;
            if (x >= rise && x <= rise + up) return (float)(Math.PI * (x - rise) / up);
            return (float)(Math.PI + Math.PI * ((x - rise - up + MinutesPerDay) % MinutesPerDay) / (MinutesPerDay - up));
        }

        /// <summary>Unit vector towards a body; +x is east, +z is north.</summary>
        public static Vector3 Direction(Heavens heavens, int index, uint seed, double minutes)
        {
            SkyBody body = heavens.Bodies[index];
            float h = body.Height * Mathf.Deg2Rad;
            if (body.Fixed)
            {
                float b = body.Bearing * Mathf.Deg2Rad;
                return new Vector3(Mathf.Sin(b) * Mathf.Cos(h), Mathf.Sin(h), Mathf.Cos(b) * Mathf.Cos(h));
            }
            double behind = 0;
            if (body.IsSun) behind = index * 100.0; // A second sun follows the first one.
            else if (body.Cycle > 0f)
            {
                double phase = minutes / MinutesPerDay / body.Cycle + (TerrainNoise.Hash(index, 77, seed) % 1000u) / 1000.0;
                behind = MinutesPerDay * (phase - Math.Floor(phase));
            }
            float angle = DayAngle(minutes - behind, Mathf.Clamp(heavens.Daylight, 0.25f, 0.8f));
            return new Vector3(Mathf.Cos(angle), Mathf.Sin(angle) * Mathf.Sin(h), -Mathf.Sin(angle) * Mathf.Cos(h));
        }

        /// <summary>Axis a body turns around: at a right angle to its direction at any time.</summary>
        public static Vector3 Axis(SkyBody body, Vector3 direction)
        {
            float h = body.Height * Mathf.Deg2Rad;
            return body.Fixed ? Vector3.ProjectOnPlane(Vector3.up, direction).normalized : new Vector3(0f, Mathf.Cos(h), Mathf.Sin(h));
        }

        public static float Elevation(Vector3 direction) => Mathf.Asin(Mathf.Clamp(direction.y, -1f, 1f)) * Mathf.Rad2Deg;

        /// <summary>Index of the sun that stands highest; -1 in a world without one.</summary>
        public static int HighestSun(Heavens heavens, uint seed, double minutes)
        {
            int best = -1;
            float top = -2f;
            for (int i = 0; i < heavens.Bodies.Count; i++)
            {
                if (!heavens.Bodies[i].IsSun) continue;
                float y = Direction(heavens, i, seed, minutes).y;
                if (y > top) { top = y; best = i; }
            }
            return best;
        }

        /// <summary>0 = night, 1 = day.</summary>
        public static float Day(Heavens heavens, uint seed, double minutes)
        {
            int sun = HighestSun(heavens, seed, minutes);
            return sun < 0 ? heavens.Daylight : Smooth(-9f, 13f, Elevation(Direction(heavens, sun, seed, minutes)));
        }

        public static SkyLight Light(Heavens heavens, SkyAir air, uint seed, double minutes)
        {
            var best = new SkyLight { Direction = new Vector3(0.38f, 0.74f, -0.55f).normalized, Color = Color.white };
            int sun = HighestSun(heavens, seed, minutes);
            // Without a sun the light of the place has no visible source.
            if (sun < 0)
            {
                best.Color = Color.Lerp(air.Sun, Color.white, 0.55f);
                best.Intensity = (1.1f - 0.45f * air.Clouds) * heavens.Daylight;
            }
            Vector3 sunAt = sun < 0 ? Vector3.zero : Direction(heavens, sun, seed, minutes);
            for (int i = 0; i < heavens.Bodies.Count; i++)
            {
                SkyBody body = heavens.Bodies[i];
                Vector3 at = Direction(heavens, i, seed, minutes);
                float elevation = Elevation(at), strength;
                Color color;
                if (body.IsSun)
                {
                    strength = (1.25f - 0.45f * air.Clouds) * Smooth(0f, 16f, elevation);
                    float low = 1f - Smooth(2f, 28f, elevation);
                    color = Color.Lerp(SurfaceBaker.ToColor(body.Color), air.Sun, 0.5f);
                    color = Color.Lerp(Color.Lerp(color, Color.white, 0.55f), Warm(color), low * 0.6f);
                }
                else
                {
                    float full = sun < 0 ? 1f : (1f - Vector3.Dot(at, sunAt)) * 0.5f;
                    strength = 0.42f * (0.25f + 0.75f * full) * (1f - 0.6f * air.Clouds) * Smooth(1f, 16f, elevation);
                    color = Color.Lerp(SurfaceBaker.ToColor(body.Color), new Color(0.62f, 0.74f, 1f), 0.6f);
                }
                if (strength > best.Intensity) best = new SkyLight { Direction = at, Color = color, Intensity = strength };
            }
            return best;
        }

        /// <summary>Light of a low sun: the same hue, moved towards red.</summary>
        public static Color Warm(Color c)
        {
            var warm = new Color(c.r, c.g * 0.52f, c.b * 0.25f);
            return warm * (1f / Mathf.Max(0.2f, warm.maxColorComponent));
        }

        public static float Smooth(float from, float to, float x)
        {
            float t = Mathf.Clamp01((x - from) / (to - from));
            return t * t * (3f - 2f * t);
        }
    }
}
