Shader "Hidden/EchoCradle/FadingShadows"
{
    // Shadows of the sun now and of the sun one game minute later, faded into each other.
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            ZTest Always ZWrite Off Cull Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH
            #define _MAIN_LIGHT_SHADOWS_CASCADE
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/EntityLighting.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/ImageBasedLighting.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            TEXTURE2D_SHADOW(_NextShadowmap);
            float4x4 _NextWorldToShadow[5];
            float4x4 _FadeInvVP;
            float _NextFade;

            half4 Frag(Varyings i) : SV_Target
            {
                float depth = LoadSceneDepth(i.positionCS.xy);
                #if !UNITY_REVERSED_Z
                depth = depth * 2.0 - 1.0;
                #endif
                float3 at = ComputeWorldSpacePosition(i.texcoord.xy, depth, _FadeInvVP);
                half now = MainLightRealtimeShadow(TransformWorldToShadowCoord(at));
                float4 coord = float4(mul(_NextWorldToShadow[ComputeCascadeIndex(at)], float4(at, 1)).xyz, 0);
                half next = SampleShadowmap(TEXTURE2D_ARGS(_NextShadowmap, sampler_LinearClampCompare), coord,
                    GetMainLightShadowSamplingData(), GetMainLightShadowParams(), false);
                return lerp(now, next, _NextFade);
            }
            ENDHLSL
        }
    }
}
