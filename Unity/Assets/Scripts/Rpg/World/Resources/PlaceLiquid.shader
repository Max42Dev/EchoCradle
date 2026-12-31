Shader "EchoCradle/PlaceLiquid"
{
    // Any liquid: water, lava, acid. Vertex colour alpha = depth (0 at the shore, 1 = 1.6 m).
    Properties
    {
        _Color ("Colour", Color) = (0.1, 0.3, 0.35, 0.8)
        _Glow ("Glow", Float) = 0
        _Speed ("Speed", Float) = 1
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Pass
        {
            Tags { "LightMode"="UniversalForward" }
            ZWrite On
            HLSLPROGRAM
            #include_with_pragmas "PlacePragmas.hlsl"
            #pragma vertex VertLiquid
            #pragma fragment FragLiquid
            #define _SURFACE_TYPE_TRANSPARENT
            #include "PlaceLit.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"
            CBUFFER_START(UnityPerMaterial)
            float4 _Color, _Place;
            float _Glow, _Speed;
            CBUFFER_END

            // Gerstner waves: points move in circles, so crests are sharp and hollows wide. Same sum for every place.
            void Wave(float2 at, float2 way, float length, float height, float t, inout float3 push, inout float2 slope, inout float crest)
            {
                float k = 6.28319 / length, f = dot(at, way) * k + t * sqrt(9.8 * k) * 0.55;
                float s, c; sincos(f, s, c);
                push += float3(way.x * c * height * 0.8, s * height, way.y * c * height * 0.8);
                slope += way * (k * height * c);
                crest += s * height;
            }
            void Waves(float2 at, float calm, out float3 push, out float2 slope, out float crest)
            {
                push = 0; slope = 0; crest = 0;
                float t = _Time.y * _Speed, high = (0.012 + 0.05 * _WindAir.w) * calm;
                float2 w = normalize(_WindAir.xz + 1e-4), side = float2(-w.y, w.x);
                Wave(at, w, 9.1, high, t, push, slope, crest);
                Wave(at, normalize(w + side * 0.6), 5.3, high * 0.6, t, push, slope, crest);
                Wave(at, normalize(w - side * 0.9), 3.1, high * 0.35, t, push, slope, crest);
                crest /= max(high * 1.95, 1e-4);
            }

            struct Flow { float4 positionCS : SV_POSITION; float3 positionWS : TEXCOORD0; float2 at : TEXCOORD1; float depth : TEXCOORD2; float fog : TEXCOORD3; };

            Flow VertLiquid(Attributes v)
            {
                Flow o;
                o.positionWS = TransformObjectToWorld(v.positionOS.xyz);
                o.at = v.positionOS.xz + _Place.xz;
                o.depth = v.color.a;
                float3 push; float2 slope; float crest;
                Waves(o.at, saturate(v.color.a * 1.6), push, slope, crest);
                // Neighbouring places meet at the same points, so only the height may change there.
                o.positionWS.y += push.y;
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.fog = ComputeFogFactor(o.positionCS.z);
                return o;
            }

            float2 Ripple(float2 p, float2 d, float k, float t) { return d * cos(dot(p, d) * k + t); }

            // Light bundled by the waves on the ground below: two moving nets, only where both are bright.
            float Net(float2 p, float t)
            {
                float2 q = p; float c = 0;
                for (int k = 0; k < 3; k++)
                {
                    q += float2(sin(q.y * 1.7 + t * 0.9 + k * 1.3), cos(q.x * 1.5 - t * 0.8 + k * 2.1)) * 0.55;
                    c += 1 / (0.12 + abs(sin(q.x * 1.3 + t * 0.35) + cos(q.y * 1.4 - t * 0.3)));
                }
                return pow(saturate(c * 0.085), 2.2);
            }

            // What the mirrored ray meets on the screen; a = 0 when it leaves the picture.
            float Behind(float3 at, out float2 uv, out float depth)
            {
                float4 clip = TransformWorldToHClip(at);
                uv = clip.xy / max(clip.w, 1e-4) * 0.5 + 0.5;
                #if UNITY_UV_STARTS_AT_TOP
                uv.y = 1 - uv.y;
                #endif
                depth = clip.w;
                return clip.w - LinearEyeDepth(SAMPLE_TEXTURE2D_X_LOD(_CameraDepthTexture, sampler_PointClamp, uv, 0).r, _ZBufferParams);
            }

            half4 Mirror(float3 from, float3 way, float noise)
            {
                float step = 0.3, before = 0, now = step * (0.4 + noise);
                [loop] for (int k = 0; k < 30; k++)
                {
                    float2 uv; float depth;
                    float behind = Behind(from + way * now, uv, depth);
                    if (depth <= 0.05 || any(uv < 0) || any(uv > 1)) break;
                    if (behind > 0)
                    {
                        // Between the last two points: halve the way until the exact spot is found.
                        float a = before, b = now;
                        for (int h = 0; h < 6; h++)
                        {
                            float middle = (a + b) * 0.5;
                            if (Behind(from + way * middle, uv, depth) > 0) b = middle; else a = middle;
                        }
                        behind = Behind(from + way * b, uv, depth);
                        // Only a real surface counts, not the empty space behind something near.
                        if (behind < 0.08 + 0.02 * depth)
                        {
                            float2 edge = smoothstep(0, 0.12, uv) * (1 - smoothstep(0.88, 1, uv));
                            return half4(SAMPLE_TEXTURE2D_X_LOD(_CameraOpaqueTexture, sampler_LinearClamp, uv, 0).rgb, edge.x * edge.y * smoothstep(0.05, 0.3, b));
                        }
                    }
                    step *= 1.17;
                    before = now;
                    now += step;
                }
                return 0;
            }

            half4 FragLiquid(Flow i) : SV_Target
            {
                float t = _Time.y * _Speed;
                float2 p = i.at + 0.35 * sin(i.at.yx * 0.7 + t * 0.4);
                float3 push; float2 slope; float crest;
                Waves(i.at, saturate(i.depth * 1.6), push, slope, crest);
                float away = max(i.positionCS.w, 1);
                float2 n = Ripple(p, float2(0.8, 0.6), 1.3, t * 1.1) + Ripple(p, float2(-0.5, 0.86), 2.9, t * 1.6)
                         + 0.8 * Ripple(p + 0.4 * sin(p.yx * 2.3), float2(0.2, -0.98), 5.1, t * 2.3) + 0.6 * Ripple(p, float2(-0.95, -0.3), 8.7, t * 2.9);
                // Calmer far away, where single waves are smaller than a pixel.
                n *= saturate(14 / away) * (0.3 + 0.7 * _WindAir.w);
                float3 normal = normalize(float3(-slope.x - n.x * 0.045, 1, -slope.y - n.y * 0.045));
                float3 view = GetWorldSpaceNormalizeViewDir(i.positionWS);
                float2 uv = GetNormalizedScreenSpaceUV(i.positionCS);

                Light sun = GetMainLight(TransformWorldToShadowCoord(i.positionWS), i.positionWS, half4(1, 1, 1, 1));
                half3 light = sun.color * sun.shadowAttenuation, air = SampleSH(float3(0, 1, 0));

                // The ground seen through the liquid, bent by the waves; nothing that stands in front of it.
                float2 bent = uv + normal.xz * 0.045 * saturate(4 / away);
                float surface = i.positionCS.w;
                float below = LinearEyeDepth(SampleSceneDepth(bent), _ZBufferParams) - surface;
                if (below < 0.02) { bent = uv; below = max(0, LinearEyeDepth(SampleSceneDepth(uv), _ZBufferParams) - surface); }
                half3 through = SampleSceneColor(bent);
                float3 ground = i.positionWS - view * below * (surface > 0 ? length(i.positionWS - GetCameraPositionWS()) / surface : 1);
                float sunk = max(0, i.positionWS.y - ground.y);
                float net = Net(ground.xz * 1.1 + normal.xz * 2, t) * saturate(sunk * 3) * exp(-sunk * 0.7) * saturate(30 / away);
                through += through * light * net * 1.6;

                // The liquid's own colour takes over with depth; _Color.a says how clear it is.
                float thick = below * (0.35 + 1.5 * _Color.a);
                half3 own = _Color.rgb * (air * 0.8 + light * 0.32 * saturate(sun.direction.y + 0.1));
                half3 body = lerp(through * lerp(1, saturate(_Color.rgb * 2.2 + 0.25), saturate(thick * 0.8)), own, saturate(1 - exp(-thick * 0.75)));

                float fresnel = 0.02 + 0.98 * pow(1 - saturate(dot(normal, view)), 5);
                float3 bounce = reflect(-view, normal);
                // A steep wave would mirror flat over the water and pick up single spots of the shore.
                bounce.y = max(abs(bounce.y), 0.75 * abs(view.y));
                bounce = normalize(bounce);
                half3 sky = GlossyEnvironmentReflection(bounce, 0.08, 1);
                half4 near = Mirror(i.positionWS, bounce, EchoHash(i.positionCS.xy));
                half3 mirrored = lerp(sky, near.rgb, near.a);
                half3 halfway = normalize(sun.direction + view);
                half glint = pow(saturate(dot(normal, halfway)), 900) * 6;

                float ragged = EchoNoise(p * 3.1 + t * 0.25) * 0.6 + EchoNoise(p * 7.3 - t * 0.4) * 0.4;
                // Thin lines that run ashore, measured from the real ground.
                float shore = 1 - smoothstep(0.02, 0.34, sunk);
                float foam = shore * smoothstep(0.5, 0.95, sin(sunk * 26 + t * 1.3 + ragged * 5) * 0.5 + 0.5) * (0.4 + 0.6 * ragged) * (0.35 + _WindAir.w)
                           + (1 - smoothstep(0, 0.05, sunk)) * 0.5 * ragged
                           + smoothstep(0.55, 1, crest) * smoothstep(0.45, 1, _WindAir.w) * smoothstep(0.5, 0.75, ragged);
                foam = saturate(foam) * (_Glow > 0 ? 0 : 0.75);

                half3 c = lerp(body, mirrored, _Glow > 0 ? fresnel * 0.3 : fresnel) + glint * light;
                c = lerp(c, lerp(_Color.rgb, 1, 0.75) * (air + light * 0.6), foam);
                if (_Glow > 0)
                {
                    // Lava: bright cracks between dark, slowly moving crusts.
                    float crust = EchoNoise(p * 0.8 + t * 0.1) * 0.6 + EchoNoise(p * 2.3 - t * 0.15) * 0.4;
                    c = lerp(_Color.rgb * _Glow * 2.4, _Color.rgb * 0.25 * _Glow, smoothstep(0.38, 0.62, crust)) + mirrored * fresnel * 0.2;
                }
                c = MixFog(c, InitializeInputDataFog(float4(i.positionWS, 1), i.fog));
                // No hard line where the liquid touches the ground.
                return half4(lerp(SampleSceneColor(uv), c, saturate(below * 9)), 1);
            }
            ENDHLSL
        }
    }
}
