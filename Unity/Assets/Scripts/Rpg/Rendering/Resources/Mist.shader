Shader "Hidden/EchoCradle/Mist"
{
    // Air that is seen: mist in the hollows, beams of sunlight between shadows, a glow around lamps.
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        ZTest Always ZWrite Off Cull Off
        HLSLINCLUDE
        #pragma target 4.5
        #define _MAIN_LIGHT_SHADOWS_CASCADE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Shadows.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        float4x4 _MistInvVP;
        float4 _MistAir;        // x = mist 0..1, y = brightness of the sun's beams
        float4 _MistColor;      // Light from the sky, linear.
        float4 _MistEye;
        float4 _MistSize;       // xy = size of the small picture
        float4 _WindAir;
        float4 _LampsAt[12], _LampsColor[12];
        static const float Reach = 75;

        float Hash3(float3 p) { return frac(sin(dot(p, float3(127.1, 311.7, 74.7))) * 43758.5453); }
        float Noise3(float3 p)
        {
            float3 i = floor(p), f = frac(p); f = f * f * (3 - 2 * f);
            float4 a = float4(Hash3(i), Hash3(i + float3(1, 0, 0)), Hash3(i + float3(0, 1, 0)), Hash3(i + float3(1, 1, 0)));
            float4 b = float4(Hash3(i + float3(0, 0, 1)), Hash3(i + float3(1, 0, 1)), Hash3(i + float3(0, 1, 1)), Hash3(i + 1));
            float4 c = lerp(a, b, f.z);
            return lerp(lerp(c.x, c.y, f.x), lerp(c.z, c.w, f.x), f.y);
        }
        ENDHLSL

        Pass
        {
            Name "March"
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            half4 Frag(Varyings i) : SV_Target
            {
                float raw = SampleSceneDepth(i.texcoord);
                float3 end = ComputeWorldSpacePosition(i.texcoord, raw, _MistInvVP), eye = _MistEye.xyz;
                float3 way = end - eye;
                float whole = length(way);
                way /= whole;
                float far = min(whole, Reach);
                float noise = InterleavedGradientNoise(i.positionCS.xy, 0);
                float towards = dot(way, _MainLightPosition.xyz);
                // Mist throws light mostly forward: beams are seen against the sun.
                float phase = 0.35 + 1.6 * pow(saturate(towards * 0.5 + 0.5), 6);
                float3 light = 0;
                float clear = 1;
                const int Steps = 22;
                float before = 0;
                [loop] for (int s = 0; s < Steps; s++)
                {
                    float u = (s + 1.0) / Steps, t1 = far * u * u, t = lerp(before, t1, noise);
                    float3 at = eye + way * t;
                    float drift = Noise3(at * 0.13 + float3(_WindAir.x, 0.05, _WindAir.z) * -_Time.y * (0.1 + 0.5 * _WindAir.w));
                    float lies = exp(-max(at.y + 1.5, 0) / 3.2);
                    float thick = 0.0012 + _MistAir.x * (0.075 * lies * (0.25 + 1.5 * drift * drift) + 0.004);
                    float part = 1 - exp(-thick * (t1 - before));
                    float sun = MainLightRealtimeShadow(TransformWorldToShadowCoord(at));
                    float edge = saturate((Reach - t) / 20);
                    light += clear * part * edge * (_MainLightColor.rgb * sun * phase * _MistAir.y + _MistColor.rgb);
                    clear *= 1 - part * edge;
                    before = t1;
                }
                for (int k = 0; k < 12; k++)
                {
                    if (_LampsColor[k].a <= 0) continue;
                    // All light of a lamp on the way from the eye to the wall, in one formula.
                    float3 to = _LampsAt[k].xyz - eye;
                    float mid = dot(to, way), side = max(length(to - way * mid), 0.12);
                    float sum = (atan((whole - mid) / side) - atan(-mid / side)) / side;
                    light += _LampsColor[k].rgb * sum * (0.006 + 0.022 * _MistAir.x) * exp(-side * side / max(_LampsAt[k].w * _LampsAt[k].w * 0.2, 0.1));
                }
                return half4(light, clear);
            }
            ENDHLSL
        }
        Pass
        {
            Name "Add"
            Blend One SrcAlpha, Zero One
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            half4 Frag(Varyings i) : SV_Target
            {
                // Smooth out the grain, but not across the edges of things.
                float here = LinearEyeDepth(SampleSceneDepth(i.texcoord), _ZBufferParams);
                half4 sum = 0; float all = 0;
                for (int y = -2; y <= 2; y++)
                for (int x = -2; x <= 2; x++)
                {
                    float2 uv = i.texcoord + float2(x, y) / _MistSize.xy;
                    float there = LinearEyeDepth(SampleSceneDepth(uv), _ZBufferParams);
                    float w = exp(-(x * x + y * y) * 0.22) * (1e-3 + saturate(1 - abs(there - here) / (0.06 * here + 0.2)));
                    sum += SAMPLE_TEXTURE2D_X_LOD(_BlitTexture, sampler_LinearClamp, uv, 0) * w;
                    all += w;
                }
                return sum / all;
            }
            ENDHLSL
        }
    }
}
