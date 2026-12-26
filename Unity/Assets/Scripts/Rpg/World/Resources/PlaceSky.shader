Shader "EchoCradle/PlaceSky"
{
    Properties
    {
        _Top ("Top", Color) = (0.3, 0.5, 0.8, 1)
        _Horizon ("Horizon", Color) = (0.8, 0.85, 0.9, 1)
        _Sun ("Sun", Color) = (1, 0.95, 0.85, 1)
        _Clouds ("Clouds", Range(0, 1)) = 0.4
    }
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" }
        Cull Off ZWrite Off
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"
            fixed4 _Top, _Horizon, _Sun; float _Clouds; float4 _SunDirection;
            struct v2f { float4 pos : SV_POSITION; float3 dir : TEXCOORD0; };
            v2f vert(appdata_base v) { v2f o; o.pos = UnityObjectToClipPos(v.vertex); o.dir = v.vertex.xyz; return o; }
            float hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
            float noise(float2 p)
            {
                float2 i = floor(p), f = frac(p); f = f * f * (3 - 2 * f);
                return lerp(lerp(hash(i), hash(i + float2(1, 0)), f.x), lerp(hash(i + float2(0, 1)), hash(i + 1), f.x), f.y);
            }
            float cloud(float2 p) { float s = 0, a = 0.5; for (int k = 0; k < 5; k++) { s += a * noise(p); p = p * 2.03 + 11.3; a *= 0.5; } return s; }
            fixed4 frag(v2f i) : SV_Target
            {
                float3 d = normalize(i.dir);
                float3 c = lerp(_Horizon.rgb, _Top.rgb, pow(saturate(d.y * 1.15), 0.6));
                float s = saturate(dot(d, _SunDirection.xyz));
                c += _Sun.rgb * (0.22 * pow(s, 12) + 0.9 * smoothstep(0.9990, 0.9996, s));
                if (d.y > 0.02)
                {
                    float2 p = d.xz / (d.y + 0.12) * 1.3 + _Time.y * 0.004;
                    float n = cloud(p), low = 1 - _Clouds * 0.75;
                    float m = smoothstep(low, low + 0.25, n) * smoothstep(0.02, 0.25, d.y);
                    float3 white = lerp(_Horizon.rgb, _Sun.rgb, 0.55) * (0.8 + 0.35 * (n - low));
                    c = lerp(c, white, m * 0.85);
                }
                return fixed4(c, 1);
            }
            ENDCG
        }
    }
}
