#ifndef ECHOCRADLE_PLACE_LIT
#define ECHOCRADLE_PLACE_LIT
// What all shaders of the game share. A shader includes this, writes "Move" (vertices) and "Describe"
// (the look of a pixel), and then includes PlacePasses.hlsl once per pass.
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

struct Attributes
{
    float4 positionOS : POSITION;
    float3 normalOS : NORMAL;
    float4 tangentOS : TANGENT;
    float2 uv : TEXCOORD0;
    float4 color : COLOR;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct Varyings
{
    float4 positionCS : SV_POSITION;
    float3 positionWS : TEXCOORD0;
    float3 normalWS : TEXCOORD1;
    float4 tangentWS : TEXCOORD2;
    float3 local : TEXCOORD3;      // Position in the object, metres of the object.
    float4 uv : TEXCOORD4;         // zw = free for the shader.
    float4 color : TEXCOORD5;
    float3 up : TEXCOORD6;         // Normal in the object.
    float fog : TEXCOORD7;
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct Look
{
    half3 albedo;
    half3 normalWS;
    half smoothness, metallic, occlusion;
    half3 glow;
    half through;  // Light that shines through leaves, blades, skin.
    half rim;      // Light around the edge.
};

// Set by SkyView for the whole scene.
float4 _WindAir;   // xz = direction, w = strength 0..1
float _Night;      // 0 = day, 1 = night
float4 _Walkers[8];// xyz = feet of somebody who presses the grass down, w = how far around

float2 EchoHash2(float2 p) { return frac(sin(float2(dot(p, float2(127.1, 311.7)), dot(p, float2(269.5, 183.3)))) * 43758.5453); }
float EchoHash(float2 p) { return frac(sin(dot(p, float2(127.1, 311.7))) * 43758.5453); }
float EchoNoise(float2 p)
{
    float2 i = floor(p), f = frac(p); f = f * f * (3 - 2 * f);
    return lerp(lerp(EchoHash(i), EchoHash(i + float2(1, 0)), f.x), lerp(EchoHash(i + float2(0, 1)), EchoHash(i + 1), f.x), f.y);
}

// Sideways push of the wind at a point: long gusts that run over the land, and a quick flutter.
float3 EchoWind(float3 at)
{
    float2 way = _WindAir.xz;
    float gust = EchoNoise(at.xz * 0.06 - way * _Time.y * (0.35 + 0.9 * _WindAir.w));
    float flutter = sin(_Time.y * 3.1 + dot(at.xz, float2(1.7, 2.3))) * 0.25 + sin(_Time.y * 5.3 + dot(at.xz, float2(3.1, -1.9))) * 0.12;
    float push = _WindAir.w * (0.25 + 1.1 * gust * gust + flutter * (0.3 + gust));
    return float3(way.x * push, 0, way.y * push);
}

half3 EchoNormal(Varyings i, half3 n)
{
    float3 normal = normalize(i.normalWS), tangent = normalize(i.tangentWS.xyz);
    float3 bitangent = cross(normal, tangent) * i.tangentWS.w;
    return normalize(tangent * n.x + bitangent * n.y + normal * n.z);
}
#endif
