Shader "EchoCradle/PlaceSky"
{
    // The whole sky, computed: air, stars, suns, moons and planets with phases, clouds. Values come from SkyView.
    Properties
    {
        _Top ("Top", Vector) = (0.3, 0.5, 0.8, 1)
        _Horizon ("Horizon", Vector) = (0.8, 0.85, 0.9, 1)
        _CloudColor ("Cloud colour", Vector) = (0.9, 0.9, 0.9, 1)
        _Clouds ("Clouds", Range(0, 1)) = 0.4
        _Day ("Day", Range(0, 1)) = 1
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
            #pragma target 3.5
            #include "UnityCG.cginc"
            #define BODIES 6
            float4 _Top, _Horizon, _CloudColor;
            float _Clouds, _Day, _Stars, _BodyCount, _SelfLit;
            float4 _SunDirection, _Dusk, _Band, _StarX, _StarY, _StarZ;
            float4 _BodyDir[BODIES];    // w = radius in radians
            float4 _BodyAxis[BODIES];   // w = 1 for a sun
            float4 _BodyColor[BODIES];  // w = how much of its glow is above the horizon
            float4 _BodyColor2[BODIES]; // w = pattern: 0 plain, 1 craters, 2 bands
            float4 _BodyRing[BODIES];   // w = 1 with a ring

            struct v2f { float4 pos : SV_POSITION; float3 dir : TEXCOORD0; };
            v2f vert(appdata_base v) { v2f o; o.pos = UnityObjectToClipPos(v.vertex); o.dir = v.vertex.xyz; return o; }

            float hash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
            float hash3(float3 p) { return frac(sin(dot(p, float3(127.1, 311.7, 74.7))) * 43758.5453); }
            float noise(float2 p)
            {
                float2 i = floor(p), f = frac(p); f = f * f * (3 - 2 * f);
                return lerp(lerp(hash(i), hash(i + float2(1, 0)), f.x), lerp(hash(i + float2(0, 1)), hash(i + 1), f.x), f.y);
            }
            float noise3(float3 p)
            {
                float3 i = floor(p), f = frac(p); f = f * f * (3 - 2 * f);
                float a = lerp(lerp(hash3(i), hash3(i + float3(1, 0, 0)), f.x), lerp(hash3(i + float3(0, 1, 0)), hash3(i + float3(1, 1, 0)), f.x), f.y);
                float b = lerp(lerp(hash3(i + float3(0, 0, 1)), hash3(i + float3(1, 0, 1)), f.x), lerp(hash3(i + float3(0, 1, 1)), hash3(i + 1), f.x), f.y);
                return lerp(a, b, f.z);
            }
            float cloud(float2 p) { float s = 0, a = 0.5; for (int k = 0; k < 5; k++) { s += a * noise(p); p = p * 2.03 + 11.3; a *= 0.5; } return s; }
            float soft3(float3 p) { return 0.55 * noise3(p) + 0.3 * noise3(p * 2.1 + 7.7) + 0.15 * noise3(p * 4.3 + 3.1); }

            // One star per cell on the sides of a cube. Never smaller than a pixel, so turning stars do not blink.
            float3 stars(float3 d, float cells, float amount, float pixel)
            {
                float3 a = abs(d);
                float side; float2 uv;
                if (a.x >= a.y && a.x >= a.z) { side = d.x > 0 ? 0 : 1; uv = d.yz / a.x; }
                else if (a.y >= a.z) { side = d.y > 0 ? 2 : 3; uv = d.xz / a.y; }
                else { side = d.z > 0 ? 4 : 5; uv = d.xy / a.z; }
                float2 cell = floor(uv * cells);
                float2 key = cell + side * 131.7 + cells * 3.1;
                if (hash(key) > amount) return 0;
                float2 at = (cell + 0.2 + 0.6 * float2(hash(key + 17.3), hash(key + 41.9))) / cells;
                // Distance on the side of the cube, turned back into an angle.
                float away = length(uv - at) / sqrt(1 + dot(uv, uv));
                float h = hash(key + 5.5), size = 0.0011 * (0.6 + h);
                float seen = max(size, pixel * 1.1);
                float light = (0.25 + 0.75 * h * h) * saturate(0.35 + size * size / (seen * seen));
                float tint = hash(key + 77.7);
                return lerp(float3(1, 0.86, 0.7), float3(0.75, 0.85, 1), tint) * light * exp(-away * away / (seen * seen) * 1.6);
            }

            half4 frag(v2f i) : SV_Target
            {
                float3 d = normalize(i.dir);
                float pixel = max(length(fwidth(d)) * 0.7, 1e-5);
                float3 air = lerp(_Horizon.rgb, _Top.rgb, pow(saturate(d.y * 1.15), 0.6));
                // Dusk glows on the side of the sun.
                float side = saturate(dot(normalize(d.xz + 1e-4), normalize(_SunDirection.xz + 1e-4)) * 0.5 + 0.5);
                air = lerp(air, _Dusk.rgb * 0.95, _Dusk.a * 0.75 * side * side * side * exp(-max(d.y, 0) * 4.5) * smoothstep(-0.05, 0.03, d.y));
                // Everything beyond the air sinks into the haze of the horizon.
                float clear = smoothstep(0.005, 0.1, d.y);
                float night = smoothstep(0.55, 0.97, 1 - _Day); // Stars come out after the sun is gone.
                float3 c = air, back = air; // back = what the dark side of a moon looks like: air and glow, no stars.
                if (night > 0.01 && clear > 0)
                {
                    float3 s = float3(dot(d, _StarX.xyz), dot(d, _StarY.xyz), dot(d, _StarZ.xyz));
                    float across = dot(s, normalize(float3(0.45, 0.35, 0.82)));
                    float cloudy = soft3(s * 3.2);
                    float band = exp(-across * across * 22) * smoothstep(0.25, 0.8, cloudy) * (0.55 + 0.45 * soft3(s * 9));
                    float3 beyond = _Band.rgb * band * _Band.a * 0.75;
                    beyond += stars(s, 22, _Stars * 0.55, pixel);
                    beyond += stars(s, 60, _Stars * (0.35 + band * _Band.a), pixel) * 0.55;
                    c += beyond * night * clear;
                }
                for (int k = 0; k < BODIES; k++)
                {
                    if (k >= (int)_BodyCount) break;
                    float3 m = _BodyDir[k].xyz;
                    float facing = dot(d, m), radius = _BodyDir[k].w;
                    if (_BodyAxis[k].w > 0.5)
                    {
                        float away = acos(clamp(facing, -1, 1));
                        float glow = 0.2 * pow(saturate(facing), 14) + 0.2 * exp(-max(away - radius, 0) / (radius + 0.01));
                        float3 shine = _BodyColor[k].rgb * glow * _BodyColor[k].w * smoothstep(-0.12, 0.05, d.y);
                        c += shine; back += shine;
                        float disc = 1 - smoothstep(radius - pixel - radius * 0.06, radius + pixel, away);
                        c = lerp(c, lerp(_BodyColor[k].rgb, 1, 0.45) * 1.05, disc * smoothstep(-0.01, 0.06, d.y));
                        continue;
                    }
                    if (facing <= 0) continue;
                    float3 up = _BodyAxis[k].xyz, right = cross(up, m);
                    float2 p = float2(dot(d, right), dot(d, up)) / radius;
                    float r = length(p), edge = pixel / radius;
                    float2 q = float2(p.x * 0.94 + p.y * 0.34, (p.y * 0.94 - p.x * 0.34) / 0.28);
                    if (r > 2.3) continue;
                    float ball = 1 - smoothstep(1 - edge, 1 + edge, r);
                    float z = sqrt(saturate(1 - r * r));
                    float3 n = right * p.x + up * p.y - m * z;
                    // Lit by the first sun wherever it is: crescent, half and full come by themselves.
                    float lit = _SelfLit > 0.5 ? 0.35 + 0.65 * z : smoothstep(-0.08, 0.45, dot(n, _SunDirection.xyz));
                    float3 on = float3(p, z);
                    float3 body = _BodyColor[k].rgb;
                    float kind = _BodyColor2[k].w, spots;
                    if (kind > 1.5) spots = smoothstep(0.3, 0.7, noise(float2(on.y * 7 + 1.2 * noise3(on * 2.5), k * 9.7)));
                    else if (kind > 0.5) spots = smoothstep(0.42, 0.62, soft3(on * 2.6 + k * 5.3)) * 0.8 + 0.35 * smoothstep(0.62, 0.7, noise3(on * 8 + k));
                    else spots = 0.35 * soft3(on * 3 + k * 5.3);
                    body = lerp(body, _BodyColor2[k].rgb, saturate(spots)) * lit;
                    // By day only a pale picture; its dark side has the colour of the air.
                    float3 seen = lerp(back * 0.85 + body, back + body * 0.3, _Day);
                    c = lerp(c, seen, ball * clear);
                    if (_BodyRing[k].w > 0.5)
                    {
                        float outward = length(q);
                        float ring = smoothstep(1.3, 1.36, outward) * (1 - smoothstep(2.05, 2.15, outward)) * (0.55 + 0.45 * noise(float2(outward * 16, k)));
                        if (r < 1 && q.y > 0) ring *= 1 - ball; // Behind the ball.
                        float sunny = _SelfLit > 0.5 ? 1 : 0.35 + 0.65 * saturate(0.5 - 0.5 * dot(m, _SunDirection.xyz) + 0.3);
                        c = lerp(c, lerp(_BodyRing[k].rgb * sunny, back + _BodyRing[k].rgb * 0.25, _Day), ring * 0.8 * clear);
                    }
                }
                if (d.y > 0.02)
                {
                    float2 p = d.xz / (d.y + 0.12) * 1.3 + _Time.y * 0.004;
                    float n = cloud(p), low = 1 - _Clouds * 0.75;
                    float m = smoothstep(low, low + 0.25, n) * smoothstep(0.02, 0.25, d.y);
                    c = lerp(c, _CloudColor.rgb * (0.8 + 0.35 * (n - low)), m * 0.85);
                }
                // Dark smooth colours would show steps on a screen with 256 shades.
                c += (hash(i.pos.xy) - 0.5) / 255;
                // All colours above are mixed as they were written; the game computes light in linear colours.
                return half4(GammaToLinearSpace(max(c, 0)), 1);
            }
            ENDCG
        }
    }
}
