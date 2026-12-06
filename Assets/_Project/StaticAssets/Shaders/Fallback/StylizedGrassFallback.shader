// Open stand-in for the Staggart "Stylized Grass" shader, used in the public repository where that paid
// package is not included. Materials are remapped to this shader at publish time
// (OpenSource/publish_transform.py, "materials" step). It reads the same material properties: albedo and
// alpha cutoff, colour and hue variation, ambient occlusion, translucency, ambient wind, and BitCraft's
// HexTerrain colour blending (which uses our own InterpolateHexTerrainLayers.hlsl).
Shader "BitCraft/Fallback/Stylized Grass"
{
    Properties
    {
        [MainTexture] _BaseMap ("Albedo", 2D) = "white" {}
        _Cutoff ("Alpha Cutoff", Range(0, 1)) = 0.5
        [MaterialEnum(Both,0,Front,1,Back,2)] _Cull ("Render faces", Float) = 0
        [MainColor] _BaseColor ("Color", Color) = (0.49, 0.89, 0.12, 1)
        _HueVariation ("Hue Variation (Alpha = Intensity)", Color) = (1, 0.63, 0, 0.15)
        [Toggle] _UseHexTerrainColor ("Use HexTerrain Color", Float) = 1
        _ColorMapStrength ("Colormap Strength", Range(0, 1)) = 0
        _ColorMapHeight ("Colormap Height", Range(0, 1)) = 1
        _OcclusionStrength ("Ambient Occlusion", Range(0, 1)) = 0.25
        _VertexDarkening ("Random Darkening", Range(0, 1)) = 0.1
        _TranslucencyDirect ("Translucency (Direct)", Range(0, 1)) = 1
        _WindAmbientStrength ("Wind Strength", Range(0, 1)) = 0.2
        _WindSpeed ("Wind Speed", Float) = 3
        _WindDirection ("Wind Direction", Vector) = (1, 0, 0, 0)
        _WindVertexRand ("Vertex randomization", Range(0, 1)) = 0.6
        _WindObjectRand ("Object randomization", Range(0, 1)) = 0.5
        _WindSwinging ("Swinging", Range(0, 1)) = 0.15
        _FadeOut ("Alpha FadeOut", Range(0, 1)) = 0
    }

    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" "RenderType" = "TransparentCutout" "Queue" = "AlphaTest" }
        Cull [_Cull]

        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode" = "UniversalForward" }

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile_fog
            #pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE
            #pragma multi_compile_fragment _ _SHADOWS_SOFT
            #pragma multi_compile_fragment _ LOD_FADE_CROSSFADE

            #include "GrassFallbackCommon.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #include "Assets/_Project/StaticAssets/Shaders/Lib/InterpolateHexTerrainLayers.hlsl"
            #if defined(LOD_FADE_CROSSFADE)
                #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
            #endif

            // Globals set by BitCraft's HexTerrain.
            float3 _HexTerrainSamplingOffset;
            float3 _FloatingOriginOffset;
            TEXTURE2D_ARRAY(_HexTerrainTextures); SAMPLER(sampler_HexTerrainTextures);
            TEXTURE2D_ARRAY(_HexTerrainTextures2);
            TEXTURE2D(_HexTerrainTextureMap); float4 _HexTerrainTextureMap_TexelSize;
            TEXTURE2D(_HexTerrainTextureParameters); float4 _HexTerrainTextureParameters_TexelSize;
            SAMPLER(s_point_repeat_sampler);

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 positionWS : TEXCOORD1;
                float3 normalWS : TEXCOORD2;
                half4  foliageMeta : TEXCOORD3; // x = hueWeight, y = albedoScale, z = translucencyScale, w = terrainBlend
                float  fogFactor : TEXCOORD4;
                UNITY_VERTEX_INPUT_INSTANCE_ID
                UNITY_VERTEX_OUTPUT_STEREO
            };

            half3 SampleTerrainColor(float3 positionWS)
            {
                float4 albedo;
                float3 normal;
                float3 absolutePositionWS = GetAbsolutePositionWS(positionWS);
                interpolateHexTerrainLayers_float(
                    float3(_HexTerrainSamplingOffset.x, 0.0, _HexTerrainSamplingOffset.y) + absolutePositionWS - _FloatingOriginOffset,
                    _HexTerrainTextureMap, _HexTerrainTextureMap_TexelSize.xy, s_point_repeat_sampler,
                    _HexTerrainTextures, _HexTerrainTextures, _HexTerrainTextures2, _HexTerrainTextures2, s_point_repeat_sampler,
                    _HexTerrainTextureParameters, _HexTerrainTextureParameters_TexelSize.xy,
                    albedo, normal);
                return (half3)albedo.rgb;
            }

            Varyings Vert(Attributes input)
            {
                Varyings o = (Varyings)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, o);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                float objectRand = ComputeObjectRand();
                float3 positionWS = ApplyWind(TransformObjectToWorld(input.positionOS.xyz), input.color.r, objectRand);

                o.positionWS = positionWS;
                o.positionCS = TransformWorldToHClip(positionWS);
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                o.fogFactor = ComputeFogFactor(o.positionCS.z);

                half mask = (half)input.color.r;
                half hueWeight = (half)objectRand * _HueVariation.a;
                half albedoScale = lerp(1.0h - _OcclusionStrength, 1.0h, mask) * (1.0h - (half)objectRand * _VertexDarkening);
                half translucencyScale = _TranslucencyDirect * mask;
                half terrainBlend = 0.0h;
                if (_UseHexTerrainColor > 0.5h && _ColorMapStrength > 0.001h && _HexTerrainTextureMap_TexelSize.z > 1.0)
                {
                    half heightMask = smoothstep(_ColorMapHeight, 1.0h + _ColorMapHeight, sqrt(max((half)input.color.a, 0.0h)));
                    terrainBlend = _ColorMapStrength * (1.0h - heightMask);
                }
                o.foliageMeta = half4(hueWeight, albedoScale, translucencyScale, terrainBlend);
                return o;
            }

            half4 Frag(Varyings input, bool frontFace : SV_IsFrontFace) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);

                half4 tex = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, input.uv);
                half alpha = tex.a * _BaseColor.a;
                clip(alpha - _Cutoff);

                #if defined(LOD_FADE_CROSSFADE)
                    LODFadeCrossFade(input.positionCS);
                #endif

                half3 albedo = tex.rgb * _BaseColor.rgb;
                albedo = lerp(albedo, _HueVariation.rgb, input.foliageMeta.x) * input.foliageMeta.y;
                if (input.foliageMeta.w > 0.001h)
                {
                    albedo = lerp(albedo, SampleTerrainColor(input.positionWS), input.foliageMeta.w);
                }

                float3 normalWS = normalize(input.normalWS) * (frontFace ? 1.0 : -1.0);
                Light light = GetMainLight(TransformWorldToShadowCoord(input.positionWS));
                half ndotl = saturate((half)dot(normalWS, light.direction) * 0.5h + 0.5h);
                half translucency = 0.0h;
                if (input.foliageMeta.z > 0.001h)
                {
                    float3 viewDir = normalize(GetWorldSpaceViewDir(input.positionWS));
                    translucency = saturate((half)dot(-viewDir, light.direction)) * input.foliageMeta.z;
                }
                half3 direct = light.color * (ndotl + translucency) * light.shadowAttenuation;
                half3 color = albedo * (direct + SampleSH(normalWS));
                color = MixFog(color, input.fogFactor);
                return half4(color, 1.0h);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile_vertex _ _CASTING_PUNCTUAL_LIGHT_SHADOW
            #pragma multi_compile_fragment _ LOD_FADE_CROSSFADE

            #include "GrassFallbackCommon.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"
            #if defined(LOD_FADE_CROSSFADE)
                #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
            #endif

            float3 _LightDirection;
            float3 _LightPosition;

            struct A { float4 positionOS : POSITION; float3 normalOS : NORMAL; float4 color : COLOR; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct V { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };

            V Vert(A input)
            {
                V o = (V)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, o);
                float objectRand = ComputeObjectRand();
                float3 positionWS = ApplyWind(TransformObjectToWorld(input.positionOS.xyz), input.color.r, objectRand);
                float3 normalWS = TransformObjectToWorldNormal(input.normalOS);
                #if _CASTING_PUNCTUAL_LIGHT_SHADOW
                    float3 lightDir = normalize(_LightPosition - positionWS);
                #else
                    float3 lightDir = _LightDirection;
                #endif
                float4 positionCS = TransformWorldToHClip(ApplyShadowBias(positionWS, normalWS, lightDir));
                #if UNITY_REVERSED_Z
                    positionCS.z = min(positionCS.z, UNITY_NEAR_CLIP_VALUE * positionCS.w);
                #else
                    positionCS.z = max(positionCS.z, UNITY_NEAR_CLIP_VALUE * positionCS.w);
                #endif
                o.positionCS = positionCS;
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            half4 Frag(V input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                clip(SampleGrassAlpha(input.uv) - _Cutoff);
                #if defined(LOD_FADE_CROSSFADE)
                    LODFadeCrossFade(input.positionCS);
                #endif
                return 0;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }
            ZWrite On
            ColorMask R

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile_fragment _ LOD_FADE_CROSSFADE

            #include "GrassFallbackCommon.hlsl"
            #if defined(LOD_FADE_CROSSFADE)
                #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
            #endif

            struct A { float4 positionOS : POSITION; float4 color : COLOR; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct V { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };

            V Vert(A input)
            {
                V o = (V)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, o);
                float objectRand = ComputeObjectRand();
                o.positionCS = TransformWorldToHClip(ApplyWind(TransformObjectToWorld(input.positionOS.xyz), input.color.r, objectRand));
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                return o;
            }

            half Frag(V input) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                clip(SampleGrassAlpha(input.uv) - _Cutoff);
                #if defined(LOD_FADE_CROSSFADE)
                    LODFadeCrossFade(input.positionCS);
                #endif
                return input.positionCS.z;
            }
            ENDHLSL
        }

        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode" = "DepthNormals" }
            ZWrite On

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile_fragment _ LOD_FADE_CROSSFADE

            #include "GrassFallbackCommon.hlsl"
            #if defined(LOD_FADE_CROSSFADE)
                #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/LODCrossFade.hlsl"
            #endif

            struct A { float4 positionOS : POSITION; float3 normalOS : NORMAL; float4 color : COLOR; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct V { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; float3 normalWS : TEXCOORD1; UNITY_VERTEX_INPUT_INSTANCE_ID };

            V Vert(A input)
            {
                V o = (V)0;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_TRANSFER_INSTANCE_ID(input, o);
                float objectRand = ComputeObjectRand();
                o.positionCS = TransformWorldToHClip(ApplyWind(TransformObjectToWorld(input.positionOS.xyz), input.color.r, objectRand));
                o.uv = TRANSFORM_TEX(input.uv, _BaseMap);
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                return o;
            }

            half4 Frag(V input, bool frontFace : SV_IsFrontFace) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(input);
                clip(SampleGrassAlpha(input.uv) - _Cutoff);
                #if defined(LOD_FADE_CROSSFADE)
                    LODFadeCrossFade(input.positionCS);
                #endif
                return half4(normalize(input.normalWS) * (frontFace ? 1.0 : -1.0), 0.0);
            }
            ENDHLSL
        }
    }
    FallBack Off
}
