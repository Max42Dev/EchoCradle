using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Shadows of a moving sun without trembling edges. URP draws shadows of one sun only; this draws those of
    /// the sun one game minute later as well and fades from one to the other in the screen-space shadow picture,
    /// so neither ever moves while it is seen. Works on top of URP's own "Screen Space Shadows".
    /// </summary>
    public sealed class FadingShadows : ScriptableRendererFeature
    {
        /// <summary>The sun one game minute later. It must be on and cast shadows, but gives no light of its own.</summary>
        public static Light Next { get; set; }
        /// <summary>0 = only the sun of now, 1 = only the next one.</summary>
        public static float Fade { get; set; }
        /// <summary>Towards the sun, moving smoothly; used for the light itself.</summary>
        public static Vector3 Towards { get; set; }

        private const string ShaderName = "Hidden/EchoCradle/FadingShadows";
        private const int MaxCascades = 4;
        private Material _material;
        private DrawPass _draw;
        private MixPass _mix;

        private sealed class Shared : ContextItem
        {
            public TextureHandle Map;
            public readonly Matrix4x4[] ToShadow = new Matrix4x4[MaxCascades + 1];
            public bool Ready;
            public override void Reset() { Map = TextureHandle.nullHandle; Ready = false; }
        }

        public override void Create()
        {
            // URP sets the camera up again after its own shadows, so this must come before them.
            _draw = new DrawPass { renderPassEvent = RenderPassEvent.BeforeRenderingShadows };
            // URP's own picture is made one step earlier and replaced.
            _mix = new MixPass { renderPassEvent = RenderPassEvent.AfterRenderingPrePasses + 2 };
        }

        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (Next == null || !Next.isActiveAndEnabled || renderingData.lightData.mainLightIndex < 0 ||
                !renderingData.shadowData.supportsMainLightShadows) return;
            if (_material == null)
            {
                Shader shader = Shader.Find(ShaderName);
                if (shader == null) return;
                _material = CoreUtils.CreateEngineMaterial(shader);
            }
            _mix.Setup(_material);
            renderer.EnqueuePass(_draw);
            renderer.EnqueuePass(_mix);
        }

        protected override void Dispose(bool disposing) => CoreUtils.Destroy(_material);

        private sealed class DrawPass : ScriptableRenderPass
        {
            private sealed class Data
            {
                public readonly RendererListHandle[] Casters = new RendererListHandle[MaxCascades];
                public readonly ShadowSliceData[] Slices = new ShadowSliceData[MaxCascades];
                public readonly Vector4[] Bias = new Vector4[MaxCascades];
                public VisibleLight Light;
                public int Count;
                public Vector3 Eye;
            }

            public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
            {
                Shared shared = frame.GetOrCreate<Shared>();
                shared.Reset();
                var rendering = frame.Get<UniversalRenderingData>();
                var lights = frame.Get<UniversalLightData>();
                var shadows = frame.Get<UniversalShadowData>();
                int index = -1;
                for (int i = 0; i < lights.visibleLights.Length; i++)
                    if (lights.visibleLights[i].light == Next) index = i;
                if (index < 0 || index == lights.mainLightIndex) return;
                CullingResults culled = rendering.cullResults;
                if (!culled.GetShadowCasterBounds(index, out Bounds _)) return;

                int count = Mathf.Min(MaxCascades, shadows.mainLightShadowCascadesCount);
                int width = shadows.mainLightShadowmapWidth, height = shadows.mainLightShadowmapHeight;
                int tile = ShadowUtils.GetMaxTileResolutionInAtlas(width, height, count);
                if (count == 2) height /= 2;
                using (IUnsafeRenderGraphBuilder builder = graph.AddUnsafePass("Shadows of the next minute", out Data data))
                {
                    data.Light = lights.visibleLights[index];
                    data.Count = count;
                    data.Eye = frame.Get<UniversalCameraData>().worldSpaceCameraPos;
                    var settings = new ShadowDrawingSettings(culled, index)
                        { useRenderingLayerMaskTest = UniversalRenderPipeline.asset.useRenderingLayers };
                    for (int c = 0; c < count; c++)
                    {
                        if (!ShadowUtils.ExtractDirectionalLightMatrix(ref culled, shadows, index, c, width, height, tile,
                                data.Light.light.shadowNearPlane, out _, out data.Slices[c])) return;
                        // URP keeps no bias for a second sun, so this uses the one of the first.
                        data.Bias[c] = ShadowUtils.GetShadowBias(ref data.Light, lights.mainLightIndex, shadows, data.Slices[c].projectionMatrix, data.Slices[c].resolution);
                        data.Casters[c] = graph.CreateShadowRendererList(ref settings);
                        builder.UseRendererList(data.Casters[c]);
                        shared.ToShadow[c] = data.Slices[c].shadowTransform;
                    }
                    Matrix4x4 none = Matrix4x4.zero;
                    none.m22 = SystemInfo.usesReversedZBuffer ? 1f : 0f;
                    for (int c = count; c <= MaxCascades; c++) shared.ToShadow[c] = none;
                    var description = new RenderTextureDescriptor(width, height, RenderTextureFormat.Shadowmap, 16);
                    shared.Map = UniversalRenderer.CreateRenderGraphTexture(graph, description, "_NextShadowmap", true, FilterMode.Bilinear);
                    shared.Ready = true;
                    builder.UseTexture(shared.Map, AccessFlags.Write);
                    TextureHandle map = shared.Map;
                    builder.AllowPassCulling(false);
                    builder.AllowGlobalStateModification(true);
                    builder.SetRenderFunc((Data d, UnsafeGraphContext context) =>
                    {
                        CommandBuffer cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                        cmd.SetRenderTarget((RenderTargetIdentifier)map, RenderBufferLoadAction.DontCare, RenderBufferStoreAction.Store);
                        cmd.ClearRenderTarget(true, false, Color.black);
                        cmd.SetGlobalVector("_WorldSpaceCameraPos", d.Eye);
                        for (int c = 0; c < d.Count; c++)
                        {
                            ShadowSliceData slice = d.Slices[c];
                            ShadowUtils.SetupShadowCasterConstantBuffer(cmd, ref d.Light, d.Bias[c]);
                            cmd.SetGlobalDepthBias(1f, 2.5f); // As URP does.
                            cmd.SetViewport(new Rect(slice.offsetX, slice.offsetY, slice.resolution, slice.resolution));
                            cmd.SetViewProjectionMatrices(slice.viewMatrix, slice.projectionMatrix);
                            cmd.DrawRendererList(d.Casters[c]);
                        }
                        cmd.DisableScissorRect();
                        cmd.SetGlobalDepthBias(0f, 0f);
                    });
                }
            }
        }

        private sealed class MixPass : ScriptableRenderPass
        {
            private static readonly int Result = Shader.PropertyToID("_ScreenSpaceShadowmapTexture"), NextMap = Shader.PropertyToID("_NextShadowmap"),
                ToShadow = Shader.PropertyToID("_NextWorldToShadow"), FadeId = Shader.PropertyToID("_NextFade"), InvVP = Shader.PropertyToID("_FadeInvVP"),
                LightAt = Shader.PropertyToID("_MainLightPosition");
            private Material _material;

            private sealed class Data
            {
                public Material Material;
                public TextureHandle Map;
                public Matrix4x4[] ToShadow;
                public Matrix4x4 InvVP;
                public float Fade;
                public Vector3 Towards;
            }

            public void Setup(Material material)
            {
                _material = material;
                ConfigureInput(ScriptableRenderPassInput.Depth);
            }

            public override void RecordRenderGraph(RenderGraph graph, ContextContainer frame)
            {
                if (!frame.Contains<Shared>()) return;
                Shared shared = frame.Get<Shared>();
                if (!shared.Ready) return;
                var camera = frame.Get<UniversalCameraData>();
                var resources = frame.Get<UniversalResourceData>();
                RenderTextureDescriptor description = camera.cameraTargetDescriptor;
                description.depthStencilFormat = GraphicsFormat.None;
                description.msaaSamples = 1;
                description.graphicsFormat = GraphicsFormat.R8_UNorm;
                TextureHandle target = UniversalRenderer.CreateRenderGraphTexture(graph, description, "_FadedShadows", false);
                using (IRasterRenderGraphBuilder builder = graph.AddRasterRenderPass("Fade shadows", out Data data))
                {
                    data.Material = _material;
                    data.Map = shared.Map;
                    data.ToShadow = shared.ToShadow;
                    data.Fade = Fade;
                    data.Towards = Towards;
                    data.InvVP = (GL.GetGPUProjectionMatrix(camera.GetProjectionMatrix(), true) * camera.GetViewMatrix()).inverse;
                    builder.SetRenderAttachment(target, 0, AccessFlags.WriteAll);
                    builder.UseTexture(shared.Map);
                    builder.UseTexture(resources.cameraDepthTexture);
                    if (resources.mainShadowsTexture.IsValid()) builder.UseTexture(resources.mainShadowsTexture);
                    builder.AllowGlobalStateModification(true);
                    builder.SetGlobalTextureAfterPass(target, Result);
                    builder.SetRenderFunc((Data d, RasterGraphContext context) =>
                    {
                        d.Material.SetTexture(NextMap, d.Map);
                        d.Material.SetMatrixArray(ToShadow, d.ToShadow);
                        d.Material.SetMatrix(InvVP, d.InvVP);
                        d.Material.SetFloat(FadeId, d.Fade);
                        Blitter.BlitTexture(context.cmd, Vector2.one, d.Material, 0);
                        // The light itself turns smoothly; that never trembles.
                        context.cmd.SetGlobalVector(LightAt, new Vector4(d.Towards.x, d.Towards.y, d.Towards.z, 0f));
                    });
                }
            }
        }
    }
}
