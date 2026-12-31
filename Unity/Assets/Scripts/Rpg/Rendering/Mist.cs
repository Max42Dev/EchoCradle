using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace EchoCradle.Rpg
{
    /// <summary>Mist, sunbeams and the glow around lamps: computed at half size, then laid over the picture.</summary>
    public sealed class Mist : ScriptableRendererFeature
    {
        /// <summary>Off in the menu.</summary>
        public static bool On { get; set; }
        /// <summary>x = mist 0..1, y = strength of the sunbeams.</summary>
        public static Vector4 Air { get; set; }
        /// <summary>Light from the sky, linear.</summary>
        public static Vector4 Light { get; set; }

        private Material _material;
        private MistPass _pass;

        public override void Create() => _pass = new MistPass { renderPassEvent = RenderPassEvent.AfterRenderingTransparents };

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            // Cameras without finishing (the mirror of the sky) need no mist either.
            if (!On || !renderingData.cameraData.postProcessEnabled) return;
            if (_material == null)
            {
                Shader shader = Shader.Find("Hidden/EchoCradle/Mist");
                if (shader == null) return;
                _material = CoreUtils.CreateEngineMaterial(shader);
            }
            _pass.Setup(_material);
            renderer.EnqueuePass(_pass);
        }

        protected override void Dispose(bool disposing) => CoreUtils.Destroy(_material);

        private sealed class MistPass : ScriptableRenderPass
        {
            private static readonly int InvVP = Shader.PropertyToID("_MistInvVP"), AirId = Shader.PropertyToID("_MistAir"), ColorId = Shader.PropertyToID("_MistColor"),
                EyeId = Shader.PropertyToID("_MistEye"), SizeId = Shader.PropertyToID("_MistSize");
            private Material _material;

            private sealed class Data
            {
                public Material Material;
                public TextureHandle Source;
                public Matrix4x4 InvVP;
                public Vector4 Eye, Size;
            }

            public void Setup(Material material)
            {
                _material = material;
                ConfigureInput(ScriptableRenderPassInput.Depth);
            }

            public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
            {
                var camera = frame.Get<UniversalCameraData>();
                var resources = frame.Get<UniversalResourceData>();
                RenderTextureDescriptor description = camera.cameraTargetDescriptor;
                description.width = Mathf.Max(1, description.width / 2);
                description.height = Mathf.Max(1, description.height / 2);
                description.depthStencilFormat = GraphicsFormat.None;
                description.msaaSamples = 1;
                description.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;
                TextureHandle small = UniversalRenderer.CreateRenderGraphTexture(graph, description, "_Mist", false, FilterMode.Bilinear);
                using (IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass("Mist", out Data data))
                {
                    data.Material = _material;
                    data.InvVP = (GL.GetGPUProjectionMatrix(camera.GetProjectionMatrix(), true) * camera.GetViewMatrix()).inverse;
                    data.Eye = camera.worldSpaceCameraPos;
                    data.Size = new Vector4(description.width, description.height, 0f, 0f);
                    builder.SetRenderAttachment(small, 0, AccessFlags.WriteAll);
                    builder.UseTexture(resources.cameraDepthTexture);
                    if (resources.mainShadowsTexture.IsValid()) builder.UseTexture(resources.mainShadowsTexture);
                    builder.SetRenderFunc((Data d, RasterGraphContext context) =>
                    {
                        d.Material.SetMatrix(InvVP, d.InvVP);
                        d.Material.SetVector(EyeId, d.Eye);
                        d.Material.SetVector(SizeId, d.Size);
                        d.Material.SetVector(AirId, Air);
                        d.Material.SetVector(ColorId, Light);
                        Blitter.BlitTexture(context.cmd, Vector2.one, d.Material, 0);
                    });
                }
                using (IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass("Mist over the picture", out Data data))
                {
                    data.Material = _material;
                    data.Source = small;
                    builder.UseTexture(small);
                    builder.UseTexture(resources.cameraDepthTexture);
                    builder.SetRenderAttachment(resources.activeColorTexture, 0);
                    builder.SetRenderFunc((Data d, RasterGraphContext context) => Blitter.BlitTexture(context.cmd, d.Source, Vector2.one, d.Material, 1));
                }
            }
        }
    }
}
