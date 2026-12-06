// Shared by the passes of "BitCraft/Fallback/Stylized Grass". See StylizedGrassFallback.shader.
#ifndef BITCRAFT_GRASS_FALLBACK_COMMON
#define BITCRAFT_GRASS_FALLBACK_COMMON

#include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

CBUFFER_START(UnityPerMaterial)
    float4 _BaseMap_ST;
    half4 _BaseColor, _HueVariation;
    half _Cutoff, _UseHexTerrainColor, _ColorMapStrength, _ColorMapHeight, _OcclusionStrength, _VertexDarkening;
    half _TranslucencyDirect, _FadeOut;
    half _WindAmbientStrength, _WindSpeed, _WindVertexRand, _WindObjectRand, _WindSwinging;
    float4 _WindDirection;
CBUFFER_END

TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);

float Hash13(float3 p)
{
    p = frac(p * 0.1031);
    p += dot(p, p.zyx + 31.32);
    return frac((p.x + p.y) * p.z);
}

float ComputeObjectRand()
{
    float3 objectPos = TransformObjectToWorld(float3(0.0, 0.0, 0.0));
    return Hash13(floor(objectPos * 10.0));
}

float2 GetWindDirXZ()
{
    float2 wd = _WindDirection.xz;
    float lenSq = dot(wd, wd);
    return (lenSq > 1e-6) ? (wd * rsqrt(lenSq)) : float2(1.0, 0.0);
}

// Simple ambient sway. The vertex colour's red channel masks bending (0 at the root, 1 at the tip).
// Used identically across all four passes so shadows and depth stay in phase with rendered foliage;
// early-outs on root vertices or non-wind materials.
// Authored materials use Staggart Stylized Grass _WindSpeed values (commonly 3-7, which originally
// scrolled a world-space wind noise map rather than direct radians/sec), so scale by 0.25 for a
// natural ~3.5-8s sway cycle.
float3 ApplyWind(float3 positionWS, float mask, float objectRand)
{
    if (_WindAmbientStrength <= 0.001h || mask <= 0.001)
    {
        return positionWS;
    }

    float vertexRand = Hash13(positionWS * 7.3) * (float)_WindVertexRand * 0.25;
    float phase = _Time.y * ((float)_WindSpeed * 0.25) + objectRand * (float)_WindObjectRand * 6.2831 + vertexRand + dot(positionWS.xz, float2(0.13, 0.17));
    float swing = (float)_WindSwinging;
    float sway = sin(phase) * (1.0 - swing) + sin(phase * 1.7) * swing;
    float2 dirXZ = GetWindDirXZ();
    positionWS.xz += dirXZ * (sway * (float)_WindAmbientStrength * mask * 0.5);
    return positionWS;
}

half SampleGrassAlpha(float2 uv)
{
    return SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, uv).a * _BaseColor.a;
}

#endif
