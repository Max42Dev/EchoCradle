Shader "EchoCradle/PlaceSurface"
{
    // One computed surface on a wall, roof or bridge. Texture coordinates are metres.
    Properties
    {
        _MainTex ("Colour", 2D) = "grey" {}
        _Detail ("Detail", 2D) = "bump" {}
        _Glow ("Glow", Float) = 0
        _NightGlow ("Light behind it at night", Color) = (0, 0, 0, 0)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        HLSLINCLUDE
        #include "PlaceLit.hlsl"
        TEXTURE2D(_MainTex); SAMPLER(sampler_MainTex);
        TEXTURE2D(_Detail);
        CBUFFER_START(UnityPerMaterial)
        float4 _MainTex_ST, _NightGlow;
        float _Glow;
        CBUFFER_END

        void Move(Attributes v, inout Varyings o) { o.uv.xy = v.uv * _MainTex_ST.xy + _MainTex_ST.zw; }

        Look Describe(Varyings i)
        {
            float4 c = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv.xy), d = SAMPLE_TEXTURE2D(_Detail, sampler_MainTex, i.uv.xy);
            Look o = (Look)0;
            o.albedo = c.rgb;
            float3 n = float3(d.rg * 2 - 1, 0);
            n.z = sqrt(saturate(1 - dot(n.xy, n.xy)));
            o.normalWS = EchoNormal(i, n);
            o.smoothness = d.b;
            o.metallic = d.a;
            o.occlusion = 0.55 + 0.45 * c.a;
            o.glow = c.rgb * _Glow;
            float house = EchoHash(floor(float2(UNITY_MATRIX_M._m03, UNITY_MATRIX_M._m23) * 3.7));
            o.glow += _NightGlow.rgb * _Night * (0.6 + 0.8 * house) * (0.75 + 0.5 * EchoNoise(i.uv.xy * 9));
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
