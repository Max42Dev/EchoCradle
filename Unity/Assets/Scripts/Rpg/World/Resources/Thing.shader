Shader "EchoCradle/Thing"
{
    // Every generated 3D model: objects and characters. The maps come from the model file.
    Properties
    {
        _MainTex ("Colour", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
        _Surface ("G = roughness, B = metal", 2D) = "white" {}
        _Roughness ("Roughness", Float) = 0.85
        _Metal ("Metal", Float) = 0
        _GlowTex ("Glow", 2D) = "white" {}
        _GlowColor ("Glow colour", Color) = (0, 0, 0, 0)
        _Rim ("Rim", Float) = 0.35
        _Grain ("Fine unevenness", Float) = 0
        _Low ("Lowest point of the model", Float) = 0
        _Through ("Light through it", Float) = 0
        _Sway ("Sways in the wind, metres at the top", Float) = 0
        _Tall ("Height of the model", Float) = 1
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        HLSLINCLUDE
        #include "PlaceLit.hlsl"
        TEXTURE2D(_MainTex); SAMPLER(sampler_MainTex);
        TEXTURE2D(_Surface); TEXTURE2D(_GlowTex);
        CBUFFER_START(UnityPerMaterial)
        float4 _Color, _GlowColor;
        float _Roughness, _Metal, _Rim, _Through, _Sway, _Tall, _Low, _Grain;
        CBUFFER_END

        void Move(Attributes v, inout Varyings o)
        {
            if (_Sway <= 0) return;
            float high = saturate((v.positionOS.y - _Low) / max(_Tall, 0.001));
            float3 root = float3(UNITY_MATRIX_M._m03, UNITY_MATRIX_M._m13, UNITY_MATRIX_M._m23);
            float3 push = EchoWind(lerp(root, o.positionWS, 0.35)) * _Sway * high * high;
            o.positionWS += push - float3(0, dot(push, push) * 0.3, 0);
        }

        Look Describe(Varyings i)
        {
            Look o = (Look)0;
            half3 s = SAMPLE_TEXTURE2D(_Surface, sampler_MainTex, i.uv.xy).rgb;
            o.albedo = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv.xy).rgb * _Color.rgb;
            o.normalWS = normalize(i.normalWS);
            o.smoothness = 1 - saturate(s.g * _Roughness);
            if (_Grain > 0)
            {
                // Generated models have one plain colour per part. Fine unevenness in real metres makes them a material.
                float3 p = i.local * length(float3(UNITY_MATRIX_M._m00, UNITY_MATRIX_M._m10, UNITY_MATRIX_M._m20));
                float3 k = pow(abs(normalize(i.up)), 4); k /= k.x + k.y + k.z;
                float sharp = saturate(1 - i.positionCS.w / 22);
                float fine = EchoNoise(p.zy * 38) * k.x + EchoNoise(p.xz * 38) * k.y + EchoNoise(p.xy * 38) * k.z;
                float wide = EchoNoise(p.zy * 2.3) * k.x + EchoNoise(p.xz * 2.3) * k.y + EchoNoise(p.xy * 2.3) * k.z;
                float n = (fine - 0.5) * sharp;
                float3 dx = ddx(i.positionWS), dy = ddy(i.positionWS);
                float3 r1 = cross(dy, o.normalWS), r2 = cross(o.normalWS, dx);
                float det = dot(dx, r1);
                float3 slope = sign(det) * (ddx(n) * r1 + ddy(n) * r2);
                o.normalWS = normalize(abs(det) * o.normalWS - slope * 0.0035 * _Grain);
                o.albedo *= 1 + (n * 0.14 + (wide - 0.5) * 0.2) * _Grain;
                o.smoothness = saturate(o.smoothness + (0.5 - wide) * 0.16 * _Grain);
            }
            o.metallic = saturate(s.b * _Metal);
            o.occlusion = 1;
            o.glow = SAMPLE_TEXTURE2D(_GlowTex, sampler_MainTex, i.uv.xy).rgb * _GlowColor.rgb;
            o.through = _Through;
            o.rim = _Rim;
            return o;
        }
        ENDHLSL

        Pass
        {
            Name "Forward"
            Tags { "LightMode"="UniversalForward" }
            HLSLPROGRAM
            #include_with_pragmas "PlacePragmas.hlsl"
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment Frag
            #define PASS_FORWARD
            #include "PlacePasses.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode"="ShadowCaster" }
            ColorMask 0
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment Frag
            #define PASS_SHADOW
            #include "PlacePasses.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ColorMask R
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment Frag
            #define PASS_DEPTH
            #include "PlacePasses.hlsl"
            ENDHLSL
        }
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode"="DepthNormals" }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma multi_compile_instancing
            #pragma vertex Vert
            #pragma fragment Frag
            #define PASS_NORMALS
            #include "PlacePasses.hlsl"
            ENDHLSL
        }
    }
}
