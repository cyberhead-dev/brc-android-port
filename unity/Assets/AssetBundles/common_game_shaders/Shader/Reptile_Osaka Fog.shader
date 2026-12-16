// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Depth-based fog sheet (Osaka): fog factor from (linearSceneDepth - viewDepth)
// * _fogDepth, smoothstepped, outputting _FogColor. Needs the camera depth
// texture (forward renderer supplies _CameraDepthTexture when the camera's
// depthTextureMode requests Depth; on Android keep the main camera on
// DepthTextureMode.Depth — cheap single resolve, see docs/SHADERS.md).
//
// B2 (2026-12-09): the saturate + smoothstep fog band and the colour mix run
// in half. `sceneDepth`, `viewDepth` and the `_CameraDepthTexture` sample stay
// float (depth precision must not be narrowed).
Shader "Reptile/Osaka Fog" {
    Properties {
        _fogDepth ("Depth", Range(0, 0.05)) = 1.0
        _FogColor ("Color", Color) = (1,1,1,1)
    }
    SubShader {
        Tags { "Queue"="Transparent-1" "RenderType"="Transparent" }
        LOD 200

        Pass {
            Cull Back
            // G9 (2026-12-14 opt-w2): ZWrite On -> Off. This is a 9%-alpha
            // Transparent sheet: writing depth made it occlude every later
            // transparent/decals behind it (and its own sorting) while contributing
            // almost no colour. Transparent passes must not pollute the depth buffer;
            // the blend state and the fog math are untouched.
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            float _fogDepth;
            fixed4 _FogColor;

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

            struct appdata {
                float4 vertex : POSITION;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float viewDepth : TEXCOORD0;
                float4 screenPos : TEXCOORD1;
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.screenPos = ComputeScreenPos(o.pos);
                o.viewDepth = o.pos.w;
                COMPUTE_EYEDEPTH(o.viewDepth);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                float2 suv = i.screenPos.xy / i.screenPos.w;
                float sceneDepth = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, suv));
                // B2: the saturate + smoothstep band + colour mix run in half
                // (sceneDepth / viewDepth stay float).
                half d = saturate((sceneDepth - i.viewDepth) * _fogDepth);
                half k = d * d * (3.0 - 2.0 * d);
                return k.xxxx * _FogColor;
            }
            ENDCG
        }
    }
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-14 opt-w2: G9 ZWrite On -> Off on the transparent fog sheet
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
