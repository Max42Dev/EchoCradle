using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The finishing of the picture: brightness and colours, glow around bright things, darker corners, blur
    /// behind somebody the player talks to. The mood of a place comes from its map (<see cref="SkyAir"/>).
    /// </summary>
    public sealed class SceneLook
    {
        private readonly VolumeProfile _profile;
        private readonly GameObject _holder;
        private readonly ColorAdjustments _color;
        private readonly WhiteBalance _balance;
        private readonly DepthOfField _blur;
        private readonly Bloom _bloom;

        public SceneLook(Transform parent)
        {
            _holder = new GameObject("Scene Look");
            _holder.transform.SetParent(parent, false);
            _profile = ScriptableObject.CreateInstance<VolumeProfile>();
            Volume volume = _holder.AddComponent<Volume>();
            volume.isGlobal = true;
            volume.priority = 10f;
            volume.sharedProfile = _profile;
            _profile.Add<Tonemapping>().mode.Override(TonemappingMode.Neutral);
            _color = _profile.Add<ColorAdjustments>();
            _balance = _profile.Add<WhiteBalance>();
            _bloom = _profile.Add<Bloom>();
            _bloom.threshold.Override(1.05f);
            _bloom.intensity.Override(0.55f);
            _bloom.scatter.Override(0.68f);
            _bloom.highQualityFiltering.Override(true);
            Vignette corners = _profile.Add<Vignette>();
            corners.intensity.Override(0.2f);
            corners.smoothness.Override(0.5f);
            _blur = _profile.Add<DepthOfField>();
            _blur.mode.Override(DepthOfFieldMode.Off);
            Show(default, 1f);
        }

        /// <summary>A camera that shows all of it.</summary>
        public static void Prepare(Camera camera)
        {
            camera.allowHDR = true;
            UniversalAdditionalCameraData data = camera.GetUniversalAdditionalCameraData();
            data.renderPostProcessing = true;
            data.dithering = true;
        }

        /// <param name="day">0 = night, 1 = day.</param>
        public void Show(SkyAir air, float day)
        {
            _color.postExposure.Override(Mathf.Lerp(0.5f, 0.35f, day));
            _color.contrast.Override(9f + 22f * air.Contrast);
            _color.saturation.Override(8f + 34f * air.Vivid);
            _balance.temperature.Override(28f * air.Warm);
            _bloom.intensity.Override(Mathf.Lerp(0.85f, 0.5f, day));
        }

        /// <summary>Everything far behind <paramref name="metres"/> gets soft; 0 = all sharp.</summary>
        public void Focus(float metres)
        {
            if (metres <= 0f) { _blur.mode.Override(DepthOfFieldMode.Off); return; }
            _blur.mode.Override(DepthOfFieldMode.Gaussian);
            _blur.gaussianStart.Override(metres + 2.5f);
            _blur.gaussianEnd.Override(metres + 24f);
            _blur.gaussianMaxRadius.Override(1.1f);
            _blur.highQualitySampling.Override(true);
        }

        public void Dispose()
        {
            SurfaceLibrary.Destroy(_holder);
            SurfaceLibrary.Destroy(_profile);
        }
    }
}
