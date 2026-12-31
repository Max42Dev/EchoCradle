Shader "EchoCradle/PlaceGround"
{
    // Up to 12 computed surfaces, mixed by three weight pictures. Texture coordinates are world metres.
    Properties
    {
        _Colors ("Colours", 2DArray) = "" {}
        _Details ("Details", 2DArray) = "" {}
        _Weights0 ("Weights 0-3", 2D) = "black" {}
        _Weights1 ("Weights 4-7", 2D) = "black" {}
        _Weights2 ("Weights 8-11", 2D) = "black" {}
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        HLSLINCLUDE
        #include "PlaceLit.hlsl"
        #define SLICE(tex, at, slot, dx, dy) SAMPLE_TEXTURE2D_ARRAY_GRAD(tex, sampler##tex, at, slot, dx, dy)
        TEXTURE2D_ARRAY(_Colors); SAMPLER(sampler_Colors);
        TEXTURE2D_ARRAY(_Details); SAMPLER(sampler_Details);
        TEXTURE2D(_Weights0); TEXTURE2D(_Weights1); TEXTURE2D(_Weights2); SAMPLER(sampler_Weights0);
        TEXTURE2D(_Tracks); SAMPLER(sampler_Tracks);
        float4 _TracksAt;       // xy = middle, z = metres, w = on
        float4 _Place;          // xz = position of the place centre, w = metres per tile
        float4 _Info[12];       // x = natural, y = glow, z = soft enough for footprints

        void Move(Attributes v, inout Varyings o)
        {
            o.tangentWS = float4(normalize(cross(o.normalWS, float3(0, 0, 1))), -1);
        }


        // Random pieces of the tile on a triangle grid: no visible repetition.
        void pieces(float2 uv, out float3 w, out float2 a, out float2 b, out float2 c)
        {
            float2 s = mul(float2x2(1.0, 0.0, -0.57735027, 1.15470054), uv * 1.7);
            float2 id = floor(s);
            float3 t = float3(frac(s), 0); t.z = 1.0 - t.x - t.y;
            if (t.z > 0) { w = t.zyx; a = id; b = id + float2(0, 1); c = id + float2(1, 0); }
            else { w = float3(-t.z, 1.0 - t.y, 1.0 - t.x); a = id + 1; b = id + float2(1, 0); c = id + float2(0, 1); }
            a = EchoHash2(a); b = EchoHash2(b); c = EchoHash2(c);
        }

        void layer(int slot, float weight, float2 uv, float2 dx, float2 dy, float3 w, float2 a, float2 b, float2 c,
                   inout float4 color, inout float4 detail, inout float2 glow, inout float total)
        {
            if (weight < 0.02) return;
            float4 col, det;
            if (_Info[slot].x > 0.5)
            {
                float4 c0 = SLICE(_Colors, (uv + a), slot, dx, dy);
                float4 c1 = SLICE(_Colors, (uv + b), slot, dx, dy);
                float4 c2 = SLICE(_Colors, (uv + c), slot, dx, dy);
                float3 k = pow(max(w, 1e-3), 5) * (0.3 + float3(c0.a, c1.a, c2.a));
                k /= k.x + k.y + k.z;
                col = c0 * k.x + c1 * k.y + c2 * k.z;
                det = SLICE(_Details, (uv + a), slot, dx, dy) * k.x
                    + SLICE(_Details, (uv + b), slot, dx, dy) * k.y
                    + SLICE(_Details, (uv + c), slot, dx, dy) * k.z;
            }
            else
            {
                col = SLICE(_Colors, (uv), slot, dx, dy);
                det = SLICE(_Details, (uv), slot, dx, dy);
            }
            // The higher surface shows first: grass grows out of the gaps of a stone path.
            float k2 = weight * weight * (0.15 + col.a);
            color += col * k2; detail += det * k2; glow += _Info[slot].yz * k2; total += k2;
        }

        Look Describe(Varyings i)
        {
            float3 p = i.local;
            float2 place = (p.xz + 75.5) / 151.0;
            float4 w0 = SAMPLE_TEXTURE2D(_Weights0, sampler_Weights0, place), w1 = SAMPLE_TEXTURE2D(_Weights1, sampler_Weights0, place), w2 = SAMPLE_TEXTURE2D(_Weights2, sampler_Weights0, place);
            // Steep ground is seen from the side, so its picture is not stretched.
            float3 up = abs(normalize(i.up));
            float2 metres = up.y > 0.6 ? p.xz + _Place.xz : up.x > up.z ? p.zy + _Place.zy : p.xy + _Place.xy;
            float2 uv = metres / _Place.w;
            float2 dx = ddx(p.xz) / _Place.w, dy = ddy(p.xz) / _Place.w;
            if (up.y <= 0.6) { dx = float2(length(ddx(p)), 0) / _Place.w; dy = float2(0, length(ddy(p))) / _Place.w; }
            float3 w; float2 a, b, c;
            pieces(uv, w, a, b, c);
            float4 color = 0, detail = 0; float2 glow = 0; float total = 1e-5;
            [unroll] for (int s = 0; s < 4; s++)
            {
                layer(s, w0[s], uv, dx, dy, w, a, b, c, color, detail, glow, total);
                layer(s + 4, w1[s], uv, dx, dy, w, a, b, c, color, detail, glow, total);
                layer(s + 8, w2[s], uv, dx, dy, w, a, b, c, color, detail, glow, total);
            }
            color /= total; detail /= total; glow /= total;
            // Large soft changes of brightness, as on real ground.
            float2 big = p.xz + _Place.xz;
            float tone = sin(big.x * 0.11 + 2 * sin(big.y * 0.07)) * sin(big.y * 0.13 + 2 * sin(big.x * 0.05));
            Look o = (Look)0;
            o.albedo = color.rgb * (1 + 0.07 * tone);
            float3 n = float3(detail.rg * 2 - 1, 0);
            n.z = sqrt(saturate(1 - dot(n.xy, n.xy)));
            float2 spot = (i.positionWS.xz - _TracksAt.xy) / max(_TracksAt.z, 1) + 0.5;
            if (_TracksAt.w > 0 && glow.y > 0.05 && all(spot > 0.01) && all(spot < 0.99))
            {
                const float e = 1.0 / 512;
                float deep = SAMPLE_TEXTURE2D_GRAD(_Tracks, sampler_Tracks, spot, 0, 0).r;
                float2 slope = float2(SAMPLE_TEXTURE2D_GRAD(_Tracks, sampler_Tracks, spot + float2(e, 0), 0, 0).r - SAMPLE_TEXTURE2D_GRAD(_Tracks, sampler_Tracks, spot - float2(e, 0), 0, 0).r,
                                      SAMPLE_TEXTURE2D_GRAD(_Tracks, sampler_Tracks, spot + float2(0, e), 0, 0).r - SAMPLE_TEXTURE2D_GRAD(_Tracks, sampler_Tracks, spot - float2(0, e), 0, 0).r);
                n.xy += slope * float2(1, -1) * 0.9 * glow.y;
                n = normalize(n);
                o.albedo *= 1 - 0.38 * deep * glow.y;
            }
            o.normalWS = EchoNormal(i, n);
            o.smoothness = detail.b;
            o.metallic = detail.a;
            o.occlusion = 0.55 + 0.45 * color.a;
            o.glow = color.rgb * glow.x;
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
