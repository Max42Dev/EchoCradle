Shader "EchoCradle/PlaceLiquid"
{
    // Any liquid: water, lava, acid. Vertex colour alpha = depth (0 at the shore).
    Properties
    {
        _Color ("Colour", Color) = (0.1, 0.3, 0.35, 0.8)
        _Glow ("Glow", Float) = 0
        _Speed ("Speed", Float) = 1
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        CGPROGRAM
        #pragma surface surf Standard alpha:premul vertex:vert
        #pragma target 3.0
        fixed4 _Color; float _Glow, _Speed;
        float4 _Place;
        struct Input { float3 local; float4 color : COLOR; float3 viewDir; float4 screenPos; };
        void vert(inout appdata_full v, out Input o)
        {
            UNITY_INITIALIZE_OUTPUT(Input, o);
            o.local = v.vertex.xyz;
        }
        float2 wave(float2 p, float2 d, float k, float t) { return d * cos(dot(p, d) * k + t); }
        void surf(Input IN, inout SurfaceOutputStandard o)
        {
            float2 p = IN.local.xz + _Place.xz;
            float t = _Time.y * _Speed;
            p += 0.35 * sin(p.yx * 0.7 + t * 0.4);
            float swell = 0.6 + 0.4 * sin(p.x * 0.31 + 1.7 * sin(p.y * 0.23));
            float2 n = wave(p, float2(0.8, 0.6), 1.3, t * 1.1) + wave(p, float2(-0.5, 0.86), 2.9, t * 1.6)
                     + 0.8 * wave(p + 0.4 * sin(p.yx * 2.3), float2(0.2, -0.98), 5.1, t * 2.3) + 0.6 * wave(p, float2(-0.95, -0.3), 8.7, t * 2.9);
            // Calmer far away, where single waves are smaller than a pixel.
            n *= swell * saturate(14 / max(IN.screenPos.w, 1));
            float depth = saturate(IN.color.a);
            float crest = saturate(0.5 + 0.22 * (n.x + n.y));
            o.Normal = normalize(float3(n * 0.05, 1));
            float foam = (1 - smoothstep(0.03, 0.16, depth)) * smoothstep(0.35, 0.75, crest);
            o.Albedo = lerp(_Color.rgb * (0.75 + 0.35 * crest), lerp(_Color.rgb, 1, 0.7), foam * 0.6);
            o.Smoothness = 0.93 * (1 - 0.6 * foam);
            o.Metallic = 0;
            float rim = pow(1 - saturate(IN.viewDir.z), 3);
            o.Alpha = saturate(lerp(0.12, _Color.a, smoothstep(0, 0.7, depth)) + rim * 0.35 + foam * 0.3) * smoothstep(0, 0.03, depth);
            o.Emission = _Color.rgb * _Glow * (0.25 + 0.35 * crest);
        }
        ENDCG
    }
}
