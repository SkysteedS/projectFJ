Shader "Custom/Effect/CelShotTrail"
{
    Properties
    {
        [HDR] _BaseColor ("Tint", Color) = (1, 1, 1, 1)
        [HDR] _CoreColor ("Core Color", Color) = (1, 1, 1, 1)
        [HDR] _EdgeColor ("Edge Color", Color) = (1, 0.82, 0.5, 1)
        _Intensity ("Intensity", Range(0, 8)) = 2
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "Queue" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
        }

        Pass
        {
            Name "CelShotTrailForward"
            Tags { "LightMode" = "UniversalForward" }

            Blend SrcAlpha One
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex Vert
            #pragma fragment Frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _BaseColor;
                half4 _CoreColor;
                half4 _EdgeColor;
                half _Intensity;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                half4 color : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                half4 color : COLOR;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.uv = input.uv;
                output.color = input.color;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float lateral = 1.0 - saturate(abs(input.uv.y * 2.0 - 1.0));

                // 窄的快速过渡带 = 清晰轮廓；中心再叠加一条更亮的硬芯。
                half bodyMask = smoothstep(0.26, 0.32, lateral);
                half coreMask = smoothstep(0.76, 0.82, lateral);
                half3 color = lerp(_EdgeColor.rgb, _CoreColor.rgb, coreMask);
                color *= _BaseColor.rgb * input.color.rgb * _Intensity;

                half alpha = saturate(_BaseColor.a * input.color.a * bodyMask);
                return half4(color, alpha);
            }
            ENDHLSL
        }
    }
}
