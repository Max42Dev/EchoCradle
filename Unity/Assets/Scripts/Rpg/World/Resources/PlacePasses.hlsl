// One vertex and fragment program per pass: define PASS_FORWARD, PASS_SHADOW, PASS_DEPTH or PASS_NORMALS first.
float3 _LightDirection, _LightPosition;

Varyings Vert(Attributes v)
{
    Varyings o = (Varyings)0;
    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_TRANSFER_INSTANCE_ID(v, o);
    o.local = v.positionOS.xyz;
    o.up = v.normalOS;
    o.uv = float4(v.uv, 0, 0);
    o.color = v.color;
    o.positionWS = TransformObjectToWorld(v.positionOS.xyz);
    o.normalWS = TransformObjectToWorldNormal(v.normalOS);
    o.tangentWS = float4(TransformObjectToWorldDir(v.tangentOS.xyz), v.tangentOS.w * GetOddNegativeScale());
    Move(v, o);
#ifdef PASS_SHADOW
    o.positionCS = ApplyShadowClamping(TransformWorldToHClip(ApplyShadowBias(o.positionWS, o.normalWS, _LightDirection)));
#else
    o.positionCS = TransformWorldToHClip(o.positionWS);
#endif
#ifdef PASS_FORWARD
    o.fog = ComputeFogFactor(o.positionCS.z);
#endif
    return o;
}

#ifdef PASS_FORWARD
half4 Frag(Varyings i) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(i);
    Look k = Describe(i);
    InputData d = (InputData)0;
    d.positionWS = i.positionWS;
    d.positionCS = i.positionCS;
    d.normalWS = k.normalWS;
    d.viewDirectionWS = GetWorldSpaceNormalizeViewDir(i.positionWS);
    d.shadowCoord = TransformWorldToShadowCoord(i.positionWS);
    d.normalizedScreenSpaceUV = GetNormalizedScreenSpaceUV(i.positionCS);
    d.shadowMask = half4(1, 1, 1, 1);
    d.bakedGI = SampleSH(d.normalWS);
    SurfaceData s = (SurfaceData)0;
    s.albedo = k.albedo;
    s.metallic = k.metallic;
    s.smoothness = k.smoothness;
    s.occlusion = k.occlusion;
    s.emission = k.glow;
    s.alpha = 1;
    half4 c = UniversalFragmentPBR(d, s);
    if (k.through + k.rim > 0)
    {
        Light sun = GetMainLight(d.shadowCoord, i.positionWS, d.shadowMask);
        half3 light = sun.color * sun.shadowAttenuation;
        half behind = pow(saturate(dot(d.viewDirectionWS, -normalize(sun.direction + d.normalWS * 0.35))), 4);
        c.rgb += k.albedo * light * k.through * (behind * 0.9 + 0.3 * saturate(-dot(d.normalWS, sun.direction)));
        half edge = pow(1 - saturate(dot(d.normalWS, d.viewDirectionWS)), 4);
        c.rgb += edge * k.rim * k.occlusion * (d.bakedGI * 0.9 + light * 0.22 * saturate(0.4 + dot(d.normalWS, sun.direction)));
    }
    c.rgb = MixFog(c.rgb, InitializeInputDataFog(float4(i.positionWS, 1), i.fog));
    return half4(c.rgb, 1);
}
#elif defined(PASS_NORMALS)
half4 Frag(Varyings i) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(i);
    return half4(NormalizeNormalPerPixel(i.normalWS), 0);
}
#else
half4 Frag(Varyings i) : SV_Target { return i.positionCS.z; }
#endif
