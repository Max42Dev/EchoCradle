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
        Tags { "RenderType"="Opaque" }
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows vertex:vert
        #pragma target 3.5
        UNITY_DECLARE_TEX2DARRAY(_Colors);
        UNITY_DECLARE_TEX2DARRAY(_Details);
        #ifdef SHADER_TARGET_SURFACE_ANALYSIS
        #define SAMPLE_SLICE(tex, at, dx, dy) UNITY_SAMPLE_TEX2DARRAY(tex, at)
        #else
        #define SAMPLE_SLICE(tex, at, dx, dy) tex.SampleGrad(sampler##tex, at, dx, dy)
        #endif
        sampler2D _Weights0, _Weights1, _Weights2;
        float4 _Place;          // xz = position of the place centre, w = metres per tile
        float4 _Info[12];       // x = natural, y = glow

        struct Input { float3 local; float3 up; };

        void vert(inout appdata_full v, out Input o)
        {
            UNITY_INITIALIZE_OUTPUT(Input, o);
            o.local = v.vertex.xyz;
            o.up = v.normal;
            v.tangent = float4(normalize(cross(v.normal, float3(0, 0, 1))), -1);
        }

        float2 hash2(float2 p) { return frac(sin(float2(dot(p, float2(127.1, 311.7)), dot(p, float2(269.5, 183.3)))) * 43758.5453); }

        // Random pieces of the tile on a triangle grid: no visible repetition.
        void pieces(float2 uv, out float3 w, out float2 a, out float2 b, out float2 c)
        {
            float2 s = mul(float2x2(1.0, 0.0, -0.57735027, 1.15470054), uv * 1.7);
            float2 id = floor(s);
            float3 t = float3(frac(s), 0); t.z = 1.0 - t.x - t.y;
            if (t.z > 0) { w = t.zyx; a = id; b = id + float2(0, 1); c = id + float2(1, 0); }
            else { w = float3(-t.z, 1.0 - t.y, 1.0 - t.x); a = id + 1; b = id + float2(1, 0); c = id + float2(0, 1); }
            a = hash2(a); b = hash2(b); c = hash2(c);
        }

        void layer(int slot, float weight, float2 uv, float2 dx, float2 dy, float3 w, float2 a, float2 b, float2 c,
                   inout float4 color, inout float4 detail, inout float glow, inout float total)
        {
            if (weight < 0.02) return;
            float4 col, det;
            if (_Info[slot].x > 0.5)
            {
                float4 c0 = SAMPLE_SLICE(_Colors, float3(uv + a, slot), dx, dy);
                float4 c1 = SAMPLE_SLICE(_Colors, float3(uv + b, slot), dx, dy);
                float4 c2 = SAMPLE_SLICE(_Colors, float3(uv + c, slot), dx, dy);
                float3 k = pow(max(w, 1e-3), 5) * (0.3 + float3(c0.a, c1.a, c2.a));
                k /= k.x + k.y + k.z;
                col = c0 * k.x + c1 * k.y + c2 * k.z;
                det = SAMPLE_SLICE(_Details, float3(uv + a, slot), dx, dy) * k.x
                    + SAMPLE_SLICE(_Details, float3(uv + b, slot), dx, dy) * k.y
                    + SAMPLE_SLICE(_Details, float3(uv + c, slot), dx, dy) * k.z;
            }
            else
            {
                col = SAMPLE_SLICE(_Colors, float3(uv, slot), dx, dy);
                det = SAMPLE_SLICE(_Details, float3(uv, slot), dx, dy);
            }
            // The higher surface shows first: grass grows out of the gaps of a stone path.
            float k2 = weight * weight * (0.15 + col.a);
            color += col * k2; detail += det * k2; glow += _Info[slot].y * k2; total += k2;
        }

        void surf(Input IN, inout SurfaceOutputStandard o)
        {
            float3 p = IN.local;
            float2 place = (p.xz + 75.5) / 151.0;
            float4 w0 = tex2D(_Weights0, place), w1 = tex2D(_Weights1, place), w2 = tex2D(_Weights2, place);
            // Steep ground is seen from the side, so its picture is not stretched.
            float3 up = abs(normalize(IN.up));
            float2 metres = up.y > 0.6 ? p.xz + _Place.xz : up.x > up.z ? p.zy + _Place.zy : p.xy + _Place.xy;
            float2 uv = metres / _Place.w;
            float2 dx = ddx(p.xz) / _Place.w, dy = ddy(p.xz) / _Place.w;
            if (up.y <= 0.6) { dx = float2(length(ddx(p)), 0) / _Place.w; dy = float2(0, length(ddy(p))) / _Place.w; }
            float3 w; float2 a, b, c;
            pieces(uv, w, a, b, c);
            float4 color = 0, detail = 0; float glow = 0, total = 1e-5;
            [unroll] for (int i = 0; i < 4; i++)
            {
                layer(i, w0[i], uv, dx, dy, w, a, b, c, color, detail, glow, total);
                layer(i + 4, w1[i], uv, dx, dy, w, a, b, c, color, detail, glow, total);
                layer(i + 8, w2[i], uv, dx, dy, w, a, b, c, color, detail, glow, total);
            }
            color /= total; detail /= total; glow /= total;
            // Large soft changes of brightness, as on real ground.
            float2 big = p.xz + _Place.xz;
            float tone = sin(big.x * 0.11 + 2 * sin(big.y * 0.07)) * sin(big.y * 0.13 + 2 * sin(big.x * 0.05));
            o.Albedo = color.rgb * (1 + 0.07 * tone);
            float3 n = float3(detail.rg * 2 - 1, 0);
            n.z = sqrt(saturate(1 - dot(n.xy, n.xy)));
            o.Normal = normalize(n);
            o.Smoothness = detail.b;
            o.Metallic = detail.a;
            o.Occlusion = 0.55 + 0.45 * color.a;
            o.Emission = color.rgb * glow;
        }
        ENDCG
    }
    Fallback "Diffuse"
}
