Shader "EchoCradle/Growth"
{
    // Grass and everything like it; see PlaceGrowth. The blades are put on the ground here.
    Properties
    {
        _Heights ("Heights", 2D) = "black" {}
        _Roots ("Root colour, a = height", 2D) = "black" {}
        _Tips ("Tip colour", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry+10" }
        Cull Off
        HLSLINCLUDE
        #include "PlaceLit.hlsl"
        TEXTURE2D_FLOAT(_Heights); SAMPLER(sampler_Heights);
        TEXTURE2D(_Roots); SAMPLER(sampler_Roots);
        TEXTURE2D(_Tips);

        void Move(Attributes v, inout Varyings o)
        {
            float3 patch = float3(UNITY_MATRIX_M._m03, UNITY_MATRIX_M._m13, UNITY_MATRIX_M._m23);
            float3 root = patch + float3(v.positionOS.x, 0, v.positionOS.z);
            // Places lie on a grid of 150 m, so the position in the place follows from the position in the world.
            float2 place = root.xz - round(patch.xz / 150.0) * 150.0;
            float2 at = (place + 75.5) / 151.0;
            float4 low = SAMPLE_TEXTURE2D_LOD(_Roots, sampler_Roots, at, 0), top = SAMPLE_TEXTURE2D_LOD(_Tips, sampler_Roots, at, 0);
            float far = distance(root.xz, GetCameraPositionWS().xz);
            float high = low.a * 1.5 * lerp(0.55, 1.2, v.color.r) * (0.75 + 0.5 * EchoNoise((place + 300) * 0.35));
            // Thinner and shorter where little grows and far away.
            high *= smoothstep(0, 0.25, low.a * 1.5 * 6 - v.uv.y * 0.5) * (1 - smoothstep(24 + 14 * v.uv.y, 31 + 14 * v.uv.y, far));
            if (high < 0.02) { o.positionWS = float3(0, -9999, 0); return; }
            root.y += SAMPLE_TEXTURE2D_LOD(_Heights, sampler_Heights, (place + 76.5) / 153.0, 0).r - 0.02;
            float y = v.positionOS.y;
            float3 facing = v.normalOS, side = float3(facing.z, 0, -facing.x);
            // Farther blades are wider, else they flicker.
            float wide = lerp(0.008, 0.02, saturate(high * 1.6)) * lerp(0.8, 1.4, v.color.g) * (1 + far * 0.05);
            float3 push = EchoWind(root) * 0.75 + facing * lerp(0.1, 0.55, v.color.b);
            for (int k = 0; k < 8; k++)
            {
                float3 away = root - _Walkers[k].xyz;
                float near = length(away.xz);
                push += float3(away.x, 0, away.z) / max(near, 0.05) * 1.7 * (1 - smoothstep(0.15, max(_Walkers[k].w, 0.16), near)) * step(0.01, _Walkers[k].w) * step(abs(away.y), 1.5);
            }
            float bend = min(length(push), 1.6);
            push = bend > 0.001 ? push / max(length(push), 0.001) * bend : 0;
            float along = y * high;
            o.positionWS = root + side * (v.uv.x * wide * (1 - y * 0.65)) + push * along * y * 0.75;
            o.positionWS.y += along * sqrt(saturate(1 - 0.35 * bend * bend * y));
            // Lit like the ground it stands on, with a little of its own side.
            o.normalWS = normalize(float3(0, 1, 0) + facing * 0.45 * (v.uv.x * 0.6 + 0.4));
            o.color = float4(lerp(low.rgb, top.rgb, y * y) * lerp(0.82, 1.15, v.color.a), y);
        }

        Look Describe(Varyings i)
        {
            Look o = (Look)0;
            float y = i.color.a;
            o.albedo = i.color.rgb;
            o.normalWS = normalize(i.normalWS);
            o.smoothness = 0.12 + 0.12 * y;
            o.occlusion = lerp(0.35, 1, saturate(y * 1.6));
            o.albedo *= lerp(0.6, 1, saturate(y * 1.8));
            o.through = 0.75 * y;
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
