Shader "EchoCradle/Motes"
{
    // Small things in the air around the viewer; every position is computed here from the time.
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent+20" "RenderType"="Transparent" }
        Pass
        {
            Tags { "LightMode"="UniversalForward" }
            Blend One OneMinusSrcAlpha
            ZWrite Off Cull Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            float4 _WindAir;
            CBUFFER_START(UnityPerMaterial)
            float4 _MoteColor; // a = glow
            float4 _Mote;      // x = size, y = share that is there, z = way: 0 drift 1 fall 2 rise 3 swarm
            CBUFFER_END
            struct In { float4 positionOS : POSITION; float2 uv : TEXCOORD0; float4 color : COLOR; };
            struct Out { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; half4 color : TEXCOORD1; };

            Out Vert(In v)
            {
                Out o = (Out)0;
                const float3 Box = float3(26, 13, 26);
                float3 eye = GetCameraPositionWS();
                float4 r = v.color;
                float t = _Time.y, way = _Mote.z;
                float3 wind = float3(_WindAir.x, 0, _WindAir.z) * _WindAir.w * 3.2;
                float3 move = wind * (way < 2.5 ? 0.5 + 0.7 * r.x : 0.05);
                if (way > 0.5 && way < 1.5) move.y = -(0.7 + 0.8 * r.y) * (0.6 + _Mote.x * 14);
                else if (way > 1.5 && way < 2.5) move.y = 0.35 + 0.8 * r.y;
                float3 wander = float3(sin(t * (0.5 + r.x) + r.y * 40), 0.6 * sin(t * (0.4 + r.y) + r.z * 40), cos(t * (0.45 + r.z) + r.x * 40));
                float3 p = v.positionOS.xyz * Box + move * t + wander * (way > 2.5 ? 1.1 : 0.35);
                p = (frac((p - eye) / Box) - 0.5) * Box;
                float far = length(p);
                float3 at = eye + p;
                // At least one pixel wide, and paler instead.
                float size = _Mote.x * (0.6 + 0.8 * r.w), least = far * 0.0011, shown = max(size, least);
                float there = step(r.x * 0.999, _Mote.y) * saturate((12.5 - far) / 4) * saturate((far - 0.5) * 2) * saturate(size / shown * 1.5);
                if (way > 2.5) there *= smoothstep(0.1, 0.7, sin(t * (0.8 + r.z * 1.4) + r.w * 40)); // They blink.
                float3 right = UNITY_MATRIX_V[0].xyz, up = UNITY_MATRIX_V[1].xyz;
                float halo = _MoteColor.a > 0 ? 3.2 : 1;
                at += (right * v.uv.x + up * v.uv.y) * shown * halo;
                Light sun = GetMainLight(TransformWorldToShadowCoord(at));
                half3 lit = SampleSH(float3(0, 1, 0)) + sun.color * 0.5;
                o.color = half4(_MoteColor.rgb * lerp(lit, 1 + _MoteColor.a * 2.2, saturate(_MoteColor.a)), there);
                o.positionCS = there > 0.003 ? TransformWorldToHClip(at) : float4(2, 2, 2, 1);
                o.uv = v.uv;
                return o;
            }

            half4 Frag(Out i) : SV_Target
            {
                float r = length(i.uv);
                bool glows = _MoteColor.a > 0;
                float body = glows ? 1 - smoothstep(0.12, 0.34, r) : 1 - smoothstep(0.55, 1, r);
                float halo = glows ? 0.1 * pow(saturate(1 - r), 2) : 0;
                return half4(i.color.rgb * (body + halo) * i.color.a, glows ? 0 : body * i.color.a * 0.75);
            }
            ENDHLSL
        }
    }
}
