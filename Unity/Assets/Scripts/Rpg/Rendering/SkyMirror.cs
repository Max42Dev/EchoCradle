using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// What shiny things mirror: a small picture of the sky of now, all around. Drawn anew every few game
    /// minutes, one of its six sides per frame, so it costs next to nothing.
    /// </summary>
    public sealed class SkyMirror : IDisposable
    {
        private const int Size = 128, Sides = 6;
        private const double Every = 4.0, Jump = 30.0;
        private readonly RenderTexture _picture;
        private readonly Camera _eye;
        private double _drawnAt = double.NegativeInfinity;
        private int _side = Sides;

        public SkyMirror(Transform parent)
        {
            _picture = new RenderTexture(Size, Size, 0, RenderTextureFormat.ARGBHalf)
            {
                name = "Sky mirror", dimension = TextureDimension.Cube, useMipMap = true, autoGenerateMips = false, filterMode = FilterMode.Trilinear
            };
            var holder = new GameObject("Sky Mirror");
            holder.transform.SetParent(parent, false);
            _eye = holder.AddComponent<Camera>();
            _eye.enabled = false;
            _eye.cullingMask = 0;
            _eye.clearFlags = CameraClearFlags.Skybox;
            _eye.nearClipPlane = 0.1f;
            _eye.farClipPlane = 10f;
            _eye.allowHDR = true;
            _eye.allowMSAA = false;
            UniversalAdditionalCameraData data = _eye.GetUniversalAdditionalCameraData();
            data.renderShadows = false;
            data.renderPostProcessing = false;
            data.requiresColorOption = CameraOverrideOption.Off;
            data.requiresDepthOption = CameraOverrideOption.Off;
        }

        /// <summary>Call once per frame after the sky is set.</summary>
        public void Show(double minutes)
        {
            if (Math.Abs(minutes - _drawnAt) > Jump)
            {
                _eye.RenderToCubemap(_picture, (1 << Sides) - 1);
                Finish(minutes);
            }
            else if (_side < Sides)
            {
                _eye.RenderToCubemap(_picture, 1 << _side);
                if (++_side == Sides) Finish(_drawnAt);
            }
            else if (Math.Abs(minutes - _drawnAt) > Every)
            {
                _drawnAt = minutes;
                _side = 0;
            }
            RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
            RenderSettings.customReflectionTexture = _picture;
            RenderSettings.reflectionIntensity = 1f;
        }

        /// <summary>Back to the plain sky of the menu.</summary>
        public void Hide()
        {
            RenderSettings.defaultReflectionMode = DefaultReflectionMode.Skybox;
            RenderSettings.customReflectionTexture = null;
            RenderSettings.reflectionIntensity = 1f;
        }

        public void Dispose()
        {
            Hide();
            if (_eye != null) SurfaceLibrary.Destroy(_eye.gameObject);
            _picture.Release();
            SurfaceLibrary.Destroy(_picture);
        }

        private void Finish(double minutes)
        {
            _picture.GenerateMips();
            _drawnAt = minutes;
            _side = Sides;
        }
    }
}
