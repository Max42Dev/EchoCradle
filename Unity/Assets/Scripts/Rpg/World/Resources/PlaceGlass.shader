Shader "EchoCradle/PlaceGlass"
{
    // Window glass of a building: seen through, lightly tinted, mirrors the sky. The panes are thin boxes, so each
    // side has its own face. Only the forward pass: glass casts no shadow and is not in the depth picture.
    Properties
    {
        _NightGlow ("Light behind it at night", Color) = (0, 0, 0, 0)
    }
    SubShader
    {
        // After liquids, which write depth; before motes.
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent+10" "RenderType"="Transparent" }
        Pass
        {
            Tags { "LightMode"="UniversalForward" }
            Blend One OneMinusSrcAlpha, Zero One
            ZWrite Off
            HLSLPROGRAM
            #include_with_pragmas "PlacePragmas.hlsl"
            #pragma vertex VertGlass
            #pragma fragment FragGlass
            #define _SURFACE_TYPE_TRANSPARENT
            #include "PlaceLit.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"
            CBUFFER_START(UnityPerMaterial)
            float4 _NightGlow;
            CBUFFER_END

            struct Pane { float4 positionCS : SV_POSITION; float3 positionWS : TEXCOORD0; float3 normalWS : TEXCOORD1; float2 uv : TEXCOORD2; float outside : TEXCOORD3; float fog : TEXCOORD4; };

            Pane VertGlass(Attributes v)
            {
                Pane o;
                o.positionWS = TransformObjectToWorld(v.positionOS.xyz);
                o.normalWS = TransformObjectToWorldNormal(v.normalOS);
                o.uv = v.uv;
                // A building is built around its middle: the outer face looks away from it.
                o.outside = step(0, dot(v.positionOS.xz, v.normalOS.xz));
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.fog = ComputeFogFactor(o.positionCS.z);
                return o;
            }

            half4 FragGlass(Pane i) : SV_Target
            {
                float3 view = GetWorldSpaceNormalizeViewDir(i.positionWS);
                // Old glass is not quite flat: what it mirrors bends a little.
                float2 bend = float2(EchoNoise(i.uv * 2.3), EchoNoise(i.uv * 2.3 + 17)) - 0.5;
                float3 normal = normalize(normalize(i.normalWS) + float3(bend.x, bend.y, -bend.x) * 0.05);

                float fresnel = 0.04 + 0.96 * pow(1 - saturate(dot(normal, view)), 5);
                float mirror = 2 * fresnel / (1 + fresnel); // Both faces of the pane.
                Light sun = GetMainLight(TransformWorldToShadowCoord(i.positionWS), i.positionWS, half4(1, 1, 1, 1));
                half3 light = sun.color * sun.shadowAttenuation;
                half3 sky = GlossyEnvironmentReflection(reflect(-view, normal), 0.05, 1);
                half glint = pow(saturate(dot(normal, normalize(sun.direction + view))), 700) * 8;
                // From inside the pane mirrors the dim room, not the sky.
                half3 c = (sky * mirror + glint * light) * lerp(0.15, 1, i.outside);

                const half Tint = 0.14;
                c += half3(0.30, 0.42, 0.44) * Tint * (SampleSH(normal) + light * 0.3 * saturate(dot(normal, sun.direction)));
                half solid = 1 - (1 - mirror) * (1 - Tint);

                // Somebody lives here: a lamp lights the room behind the window, and the pane glows a little with it.
                // From inside one still looks out into the night.
                float house = EchoHash(floor(float2(UNITY_MATRIX_M._m03, UNITY_MATRIX_M._m23) * 3.7));
                half3 lamp = _NightGlow.rgb * _Night * (0.6 + 0.8 * house);
                float2 uv = GetNormalizedScreenSpaceUV(i.positionCS);
                float deep = LinearEyeDepth(SampleSceneDepth(uv), _ZBufferParams) - i.positionCS.w;
                half room = i.outside * (1 - smoothstep(6, 14, deep)); // Not what stands behind the house.
                c += SampleSceneColor(uv) * lamp * room * 6;
                half haze = step(0.001, dot(lamp, 1)) * _Night * lerp(0.03, 0.3, i.outside);
                c += lamp * haze;
                solid = lerp(solid, 1, haze);

                // What is behind already has its own fog: only the share of the glass is added.
                c = MixFogColor(c, unity_FogColor.rgb * solid, InitializeInputDataFog(float4(i.positionWS, 1), i.fog));
                return half4(c, solid);
            }
            ENDHLSL
        }
    }
}
