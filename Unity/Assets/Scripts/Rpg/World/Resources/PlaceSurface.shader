Shader "EchoCradle/PlaceSurface"
{
    // One computed surface on a wall, roof or bridge. Texture coordinates are metres.
    Properties
    {
        _MainTex ("Colour", 2D) = "grey" {}
        _Detail ("Detail", 2D) = "bump" {}
        _Glow ("Glow", Float) = 0
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows addshadow
        #pragma target 3.0
        sampler2D _MainTex, _Detail;
        float _Glow;
        struct Input { float2 uv_MainTex; };
        void surf(Input IN, inout SurfaceOutputStandard o)
        {
            float4 c = tex2D(_MainTex, IN.uv_MainTex), d = tex2D(_Detail, IN.uv_MainTex);
            o.Albedo = c.rgb;
            float3 n = float3(d.rg * 2 - 1, 0);
            n.z = sqrt(saturate(1 - dot(n.xy, n.xy)));
            o.Normal = normalize(n);
            o.Smoothness = d.b; o.Metallic = d.a;
            o.Occlusion = 0.55 + 0.45 * c.a;
            o.Emission = c.rgb * _Glow;
        }
        ENDCG
    }
    Fallback "Diffuse"
}
