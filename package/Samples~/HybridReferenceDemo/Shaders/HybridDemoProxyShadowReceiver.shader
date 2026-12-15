// SPDX-License-Identifier: MIT

Shader "Hidden/Gaussian Splatting/HybridDemoProxyShadowReceiver"
{
    Properties
    {
        _ShadowStrength ("Shadow Strength", Range(0, 1)) = 0.65
    }

    SubShader
    {
        PackageRequirements { "com.unity.render-pipelines.universal": "12.0.0" }
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Blend SrcAlpha OneMinusSrcAlpha, Zero One
        ZWrite Off

        Pass
        {
            Tags { "LightMode"="UniversalForwardOnly" }

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile_fragment _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN
            #pragma multi_compile_fragment _ _SHADOWS_SOFT _SHADOWS_SOFT_LOW _SHADOWS_SOFT_MEDIUM _SHADOWS_SOFT_HIGH

            #define _SURFACE_TYPE_TRANSPARENT 1
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float _ShadowStrength;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionWS = TransformObjectToWorld(input.positionOS);
                output.positionCS = TransformWorldToHClip(output.positionWS);
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);
                Light sun = GetMainLight(shadowCoord, input.positionWS, half4(1, 1, 1, 1));
                return half4(0, 0, 0, (1 - sun.shadowAttenuation) * _ShadowStrength);
            }
            ENDHLSL
        }
    }

    SubShader
    {
        PackageRequirements { "com.unity.render-pipelines.high-definition": "14.0.0" }
        Tags { "RenderPipeline"="HDRenderPipeline" "Queue"="Transparent" "RenderType"="Transparent" }
        Blend SrcAlpha OneMinusSrcAlpha, Zero One
        ZWrite Off

        Pass
        {
            Tags { "LightMode"="ForwardOnly" }

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing
            #pragma multi_compile_fragment DIRECTIONAL_SHADOW_LOW DIRECTIONAL_SHADOW_MEDIUM DIRECTIONAL_SHADOW_HIGH

            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Common.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/CommonLighting.hlsl"
            #include "Packages/com.unity.render-pipelines.high-definition/Runtime/ShaderLibrary/ShaderVariables.hlsl"
            // HDRP's shadow include also compiles the punctual and area sampling helpers.
            #if UNITY_VERSION < 600000
                #define SHADOW_MEDIUM
            #elif defined(SHADER_STAGE_FRAGMENT)
                #define PUNCTUAL_SHADOW_MEDIUM
            #endif
            #if defined(SHADER_STAGE_FRAGMENT)
                #define AREA_SHADOW_MEDIUM
            #endif
            #include "Packages/com.unity.render-pipelines.high-definition/Runtime/Lighting/LightLoop/HDShadow.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float _ShadowStrength;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;
                float3 normalOS : NORMAL;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionRWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(input);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.positionRWS = TransformObjectToWorld(input.positionOS);
                output.positionCS = TransformWorldToHClip(output.positionRWS);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                return output;
            }

            float4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                if (_DirectionalShadowIndex < 0)
                    return 0;

                DirectionalLightData sun = _DirectionalLightDatas[_DirectionalShadowIndex];
                if (sun.shadowIndex < 0 || sun.shadowDimmer <= 0)
                    return 0;

                HDShadowContext shadows = InitShadowContext();
                float attenuation = GetDirectionalShadowAttenuation(shadows, input.positionCS.xy, input.positionRWS,
                    normalize(input.normalWS), sun.shadowIndex, -sun.forward);
                return float4(0, 0, 0, (1 - attenuation) * sun.shadowDimmer * _ShadowStrength);
            }
            ENDHLSL
        }
    }

    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        Blend SrcAlpha OneMinusSrcAlpha, Zero One
        ZWrite Off

        Pass
        {
            Tags { "LightMode"="ForwardBase" }

            CGPROGRAM
            #pragma target 3.5
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_instancing

            #include "UnityCG.cginc"

            float _ShadowStrength;
            float _GSProxyBiRPHasShadowMap;
            UNITY_DECLARE_SHADOWMAP(_GSProxyBiRPShadowMap);

            struct Varyings
            {
                float4 pos : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };

            Varyings Vert(appdata_base v)
            {
                Varyings output;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(output);
                output.pos = UnityObjectToClipPos(v.vertex);
                output.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                if (_GSProxyBiRPHasShadowMap < 0.5)
                    return 0;

                float3 offset0 = input.worldPos - unity_ShadowSplitSpheres[0].xyz;
                float3 offset1 = input.worldPos - unity_ShadowSplitSpheres[1].xyz;
                float3 offset2 = input.worldPos - unity_ShadowSplitSpheres[2].xyz;
                float3 offset3 = input.worldPos - unity_ShadowSplitSpheres[3].xyz;
                float4 distanceSq = float4(dot(offset0, offset0), dot(offset1, offset1),
                    dot(offset2, offset2), dot(offset3, offset3));
                bool4 inside = distanceSq < unity_ShadowSplitSqRadii;
                int cascade = inside.x ? 0 : inside.y ? 1 : inside.z ? 2 : inside.w ? 3 : 4;
                if (cascade == 4)
                    return 0;

                float4 shadowCoord = mul(unity_WorldToShadow[cascade], float4(input.worldPos, 1.0));
                if (any(shadowCoord.xyz < 0.0) || any(shadowCoord.xyz > 1.0))
                    return 0;

                half atten = UNITY_SAMPLE_SHADOW(_GSProxyBiRPShadowMap, shadowCoord.xyz);
                return half4(0, 0, 0, saturate((1.0 - atten) * _ShadowStrength));
            }
            ENDCG
        }
    }
    Fallback Off
}
