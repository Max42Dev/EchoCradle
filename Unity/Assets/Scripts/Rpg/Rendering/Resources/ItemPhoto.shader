Shader "Hidden/EchoCradle/ItemPhoto"
{
    // A photo of a generated model for the bag. Its light is its own, so a picture made at night is as clear as one
    // made at noon. Reads the maps of "EchoCradle/Thing".
    Properties
    {
        _MainTex ("Colour", 2D) = "white" {}
        _Surface ("G = roughness, B = metal", 2D) = "white" {}
        _GlowTex ("Glow", 2D) = "white" {}
    }
    HLSLINCLUDE
    #include "UnityCG.cginc"
    sampler2D _MainTex, _Surface, _GlowTex;
    ENDHLSL
    SubShader
    {
        Pass
        {
            Cull Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            float4x4 _ToPhoto, _ToClip;
            float4 _Color, _GlowColor;
            float _Roughness, _Metal;

            struct Varyings { float4 clip : SV_POSITION; float2 uv : TEXCOORD0; float3 normal : TEXCOORD1; };

            Varyings Vert(appdata_base v)
            {
                Varyings o;
                float4 at = mul(_ToPhoto, float4(v.vertex.xyz, 1));
                o.clip = mul(_ToClip, at);
                o.uv = v.texcoord.xy;
                o.normal = mul((float3x3)_ToPhoto, v.normal); // Turned and evenly scaled only.
                return o;
            }

            // What a shiny thing reflects: a bright window above left, a dark floor.
            float3 Room(float3 d, float rough)
            {
                float3 c = lerp(float3(0.10, 0.09, 0.09), float3(0.62, 0.68, 0.78), smoothstep(-0.5, 0.9, d.y));
                float window = saturate(dot(d, normalize(float3(-0.45, 0.65, -0.6))));
                return c + float3(1.5, 1.4, 1.2) * pow(window, lerp(60, 3, rough)) * lerp(1, 0.25, rough);
            }

            float4 Frag(Varyings i) : SV_Target
            {
                float3 look = float3(0, 0, -1); // Towards the camera.
                float3 n = normalize(i.normal);
                if (n.z > 0) n = -n;
                float3 albedo = tex2D(_MainTex, i.uv).rgb * _Color.rgb;
                float3 s = tex2D(_Surface, i.uv).rgb;
                float rough = saturate(s.g * _Roughness), metal = saturate(s.b * _Metal);
                float3 keyFrom = normalize(float3(-0.5, 0.7, -0.65)), fillFrom = normalize(float3(0.8, 0.1, -0.5));
                float3 light = float3(1.25, 1.18, 1.05) * saturate(dot(n, keyFrom)) + float3(0.28, 0.33, 0.42) * saturate(dot(n, fillFrom))
                             + lerp(float3(0.16, 0.14, 0.13), float3(0.42, 0.45, 0.5), n.y * 0.5 + 0.5);
                float3 shine = lerp(0.04, albedo, metal) + (1 - rough) * 0.25 * pow(1 - saturate(dot(n, look)), 5);
                float3 c = albedo * light * (1 - metal) + shine * Room(reflect(-look, n), rough);
                // A light edge keeps dark things apart from the dark bag.
                c += pow(1 - saturate(dot(n, look)), 3) * float3(0.22, 0.24, 0.28);
                c += tex2D(_GlowTex, i.uv).rgb * _GlowColor.rgb;
                return float4(saturate(c), 1);
            }
            ENDHLSL
        }
        Pass
        {
            // Smoothed edges are mixed with the empty ground; the menu wants the pure colour and how much of it.
            // A soft light line around the thing keeps thin and dark things visible in the dark bag.
            Cull Off ZWrite Off ZTest Always
            HLSLPROGRAM
            #pragma vertex vert_img
            #pragma fragment Frag
            float4 _MainTex_TexelSize;
            float4 Frag(v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);
                float near = 0;
                for (int k = 0; k < 12; k++)
                {
                    float2 way;
                    sincos(k * 0.5236, way.x, way.y);
                    near = max(near, max(tex2D(_MainTex, i.uv + way * _MainTex_TexelSize.xy * 1.5).a, 0.6 * tex2D(_MainTex, i.uv + way * _MainTex_TexelSize.xy * 3).a));
                }
                float halo = near * 0.6 * (1 - c.a), a = c.a + halo;
                return float4((c.rgb + float3(0.60, 0.56, 0.46) * halo) / max(a, 0.004), a);
            }
            ENDHLSL
        }
    }
}
