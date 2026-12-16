// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Glass variant: standard ambient core PLUS an animated glint-stripe term.
// Ported term-by-term from the decompiled fragment:
//   stripe = clamp01(floor(sin(dot(viewDir, N)*5 + (wp.x - wp.y)) + (0.4, 0.1)))
//   k2 = (1 - tex.a) * _Color.a
//   rgb = ((k2*stripe.y*_LightColor0)*shimmer + (k2*stripe.x*tex*_Color)*shimmer
//          + tex) * _LightColor0, shimmer = max(sin(uv.y), 0.5)*0.5
//   out.rgb = rgb * k + emission; out.a = tex.a * _Color.a
// atten is the lightmapped shadow term: the realtime shadow and the baked
// shadowmask (unity_ShadowMask via UV1 * unity_LightmapST) are each cel
// anti-aliased through a smoothstep(0.35, 0.65) cel band (Android visual
// improvement: the Windows GT hard-stepped at 0.5, which aliased the shadow
// edge into a razor-sharp stair-stepped boundary on mobile shadowmaps),
// then blended by Unity's shadow fade (DistanceShadowmask):
//   atten = L_rt + fade * (L_bk - L_rt)
//
// B1 (2026-12-08) perf pass — ZERO visual change:
//   * FP16 (half/fixed) for colour + lighting ALU on Adreno 740. Positions,
//     UVs, lightmap UVs, shadow coords, worldPos and every UNITY_MATRIX
//     transform stay float. NOTE: the glint stripe `sin()` argument is driven
//     by world position (|wp| can reach hundreds of metres), so that floor()
//     chain is deliberately kept float — half would wreck the pattern. The
//     resulting stripe mask is an integer (0..2), so casting it to half for
//     the colour ALU is exact.
//   * `_BRC_EMISSION` (multi_compile_local => both variants always compiled)
//     skips the _Emission fetch when no emission texture is bound. Only .rgb
//     is read, so the OFF path is bit-identical (unbound "black" = (0,0,0,1)
//     contributes 0 to rgb). Kept in sync by SyncEmissionKeywords.cs.
//
// B2 (2026-12-09) perf pass — ZERO visual change:
//   * View depth packed into `worldPos.w` in the vertex shader (same scalar
//     the fragment used to recompute), so the fragment drops the
//     `dot(_WorldSpaceCameraPos - worldPos, UNITY_MATRIX_V[2].xyz)` chain.
//   * `SHADOW_ATTENUATION(i)` wrapped in `UNITY_BRANCH if (shadowFade <
//     0.999)` — past shadowDistance the blend discards the realtime term.
//   * `normalize(_WorldSpaceLightPos0.xyz)` dropped (ForwardBase guarantees a
//     unit directional light direction).
Shader "Reptile/Ambient Environment Glass" {
    Properties {
        _MainTex ("MainTex", 2D) = "white" {}
        _Color ("Color", Color) = (1,1,1,1)
        [NoScaleOffset] _Emission ("Emission", 2D) = "black" {}
        [HideInInspector] _Opacity ("Projected Shadow", Range(0, 1)) = 1.0
        [HideInInspector] _SelfShadowOpacity ("Self Shadow", Range(0, 1)) = 1.0
        [HideInInspector] _Tendency ("Tendency", Range(-1, 1)) = -0.2
    }
    SubShader {
        Tags { "RenderType"="Transparent" "Queue"="Transparent+1" }
        LOD 200

        Pass {
            Tags { "LightMode" = "ForwardBase" }
            Cull Back
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_fwdbase
            #pragma skip_variants POINT SPOT POINT_COOKIE DIRECTIONAL_COOKIE DYNAMICLIGHTMAP_ON DIRLIGHTMAP_COMBINED VERTEXLIGHT_ON LIGHTPROBE_SH LIGHTMAP_SHADOW_MIXING FOG_LINEAR FOG_EXP FOG_EXP2
            // G1 (2026-12-14 opt-w2): strip the provably-dead multi_compile_fwdbase
            // keyword cross product. KEPT because they are LIVE here:
            //   * DIRECTIONAL -- the one stage sun; AutoLight only defines
            //     LIGHT_ATTENUATION under POINT/SPOT/DIRECTIONAL/*_COOKIE and ForwardBase
            //     always takes the DIRECTIONAL branch.
            //   * SHADOWS_SCREEN -- its realtime screen-space shadow.
            //   * LIGHTMAP_ON + SHADOWS_SHADOWMASK -- this file reads no lightmap itself,
            //     BUT LIGHTING_COORDS/LIGHT_ATTENUATION route through AutoLight.cginc's
            //     UNITY_SHADOW_COORDS / UNITY_TRANSFER_SHADOW / UNITY_SHADOW_ATTENUATION /
            //     UnityComputeForwardShadows, which all branch on these two keywords. Keeping
            //     them keeps the lightmapped-renderer variant bit-identical.
            //   * LOD_FADE_CROSSFADE, INSTANCING_ON, _BRC_EMISSION.
            // STRIPPED (each provably unreferenced by this program):
            //   * POINT / SPOT / POINT_COOKIE / DIRECTIONAL_COOKIE -- no ForwardAdd pass
            //     survives in any bundle (every stage point light is ForceVertex).
            //   * DYNAMICLIGHTMAP_ON / DIRLIGHTMAP_COMBINED / LIGHTMAP_SHADOW_MIXING /
            //     FOG_LINEAR / FOG_EXP / FOG_EXP2 -- already stripped project-wide by
            //     GraphicsSettings (m_LightmapKeep* / m_FogKeep* = 0, non-directional
            //     lightmaps + shadowmask only); listed so the intent cannot regress.
            //   * VERTEXLIGHT_ON / LIGHTPROBE_SH -- no unity_4LightPos* / ShadeSH9 /
            //     unity_SH* reference in this program (ambient comes from the global
            //     LightColor / ShadowColor driven by Reptile.AmbientManager).
            // SHADOWS_DEPTH / SHADOWS_CUBE are NOT skipped: they are the live variants of
            // the ShadowCaster pass (`multi_compile_shadowcaster`).
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma multi_compile_local _ _BRC_EMISSION
            #include "UnityCG.cginc"
            #include "Lighting.cginc"
            #include "AutoLight.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            sampler2D _Emission;
            half _Opacity;
            half _SelfShadowOpacity;
            half _Tendency;

            uniform fixed3 LightColor;
            uniform fixed3 ShadowColor;
            // V2 (2026-12-15) subtle world hemisphere ambient volume. Only .w
            // (hemiBounceStrength) is read here; when unset (0) shadowTone ==
            // ShadowColor exactly (identity).
            uniform float4 _BRC_CharIllumParams;
            // V2 (2026-12-16) exact geometric backface terminator enable flag
            // (.w > 0.5 when the Android shadow collector is active).
            uniform float4 _BRC_ShadowV2Params;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
                float2 uv1 : TEXCOORD1;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 worldNormal : TEXCOORD1;
                // xyz = world position, w = positive view-space depth (B2).
                float4 worldPos : TEXCOORD2;
                float2 lmapUV : TEXCOORD3;
                half3 viewDir : TEXCOORD4;
                SHADOW_COORDS(5)
            };

            v2f vert (appdata v) {
                v2f o;
                float4 wp = mul(unity_ObjectToWorld, v.vertex);
                o.pos = mul(UNITY_MATRIX_VP, wp);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.worldPos = wp;
                o.worldPos.w = -UnityObjectToViewPos(v.vertex).z;   // B2
                o.lmapUV = v.uv1 * unity_LightmapST.xy + unity_LightmapST.zw;
                o.viewDir = normalize(_WorldSpaceCameraPos - wp.xyz);
                TRANSFER_SHADOW(o);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                // G12 (2026-12-14 opt-w2): dither first, exactly like the sibling
                // Ambient shaders, so a cross-fading glass prop dissolves in step
                // with its LOD instead of popping at the cull boundary.
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                // Cel anti-aliased shadow attenuation: the realtime shadow and
                // the baked shadowmask are each mapped through a tight
                // smoothstep(0.35, 0.65) band (was a hard `> 0.5` step, which
                // aliased; 0.35..0.65 keeps the crisp cel shadow edge while
                // anti-aliasing residual quantization) and then blended by the
                // shadow fade (DistanceShadowmask).
                float zDist = i.worldPos.w;                  // B2: packed in vert
                float fadeDist = UnityComputeShadowFadeDistance(i.worldPos.xyz, zDist);
                float shadowFade = UnityComputeShadowFade(fadeDist);
                // V2 exact geometric backface terminator using true FP32 mesh normal:
                // cleanly shadows back-facing _Tendency=-0.2 walls (Row 2 -0.0142,
                // StandVinyls -0.0053/-0.0066) with zero depth-buffer noise/flicker,
                // while keeping grazing sunlit faces (truck rear +0.0081, Row 3 +0.0142)
                // 100% sunlit. Gated on _BRC_ShadowV2Params.w so unset/disabled-shadow
                // paths remain stock.
                // Perf 2026-12-16 (Track B2): compute the backface terminator BEFORE
                // SHADOW_ATTENUATION. When V2 is active and rawNdl <= -0.003 the
                // terminator smoothstep(-0.003, 0.003, rawNdl) is exactly 0, so
                // realtimeLit is 0 and the screen-space shadow fetch is skipped
                // (exact mathematical identity — saves 1 full-res fetch on ~35-45%
                // of world pixels).
                float3 Nf = normalize(i.worldNormal);
                float rawNdl = dot(Nf, _WorldSpaceLightPos0.xyz);
                half realtimeLit = 1.0h;
                if (_BRC_ShadowV2Params.w > 0.5 && rawNdl <= -0.003)
                {
                    realtimeLit = 0.0h;
                }
                else
                {
                    // B2: skip the _ShadowMapTexture fetch past shadowDistance.
                    float rtAtten = 1.0;
                    UNITY_BRANCH if (shadowFade < 0.999)
                    {
                        rtAtten = SHADOW_ATTENUATION(i);
                    }
                    realtimeLit = smoothstep(0.35, 0.65, rtAtten);
                    if (_BRC_ShadowV2Params.w > 0.5)
                    {
                        realtimeLit *= (half)smoothstep(-0.003, 0.003, rawNdl);
                    }
                }
                // Non-lightmapped objects have no baked occlusion and no
                // mapped UV1, so never sample unity_ShadowMask there.
                half bakedLit = 1.0;
                #if defined(LIGHTMAP_ON) && defined(SHADOWS_SHADOWMASK)
                    bakedLit = smoothstep(0.35, 0.65, UnitySampleBakedOcclusion(i.lmapUV, i.worldPos.xyz));
                #endif
                half atten = realtimeLit + shadowFade * (bakedLit - realtimeLit);
                half3 N = (half3)Nf;
                half ndl = (half)rawNdl - _Tendency;
                half band = smoothstep(0.0, 1.0, saturate(ndl * 100.0));
                half k = atten * _Opacity * band * _SelfShadowOpacity;

                // World-position-driven sin() -> MUST stay float (see header).
                float2 stripeF = floor(sin(dot(i.viewDir, N) * 5.0
                    + (i.worldPos.x - i.worldPos.y)) + float2(0.4, 0.1));
                // Integer mask (0..2): exactly representable in half.
                half2 stripe = (half2)max(stripeF, 0.0);
                fixed4 tex = tex2D(_MainTex, i.uv);
                half k2 = (1.0 - tex.a) * _Color.a;
                half shimmer = max(sin(i.uv.y), 0.5) * 0.5;
                half3 lightColor0 = _LightColor0.rgb;
                half3 rgb = (k2 * stripe.y * lightColor0) * shimmer
                    + (k2 * stripe.x * tex.rgb * _Color.rgb) * shimmer
                    + tex.rgb;
                rgb *= lightColor0;
                // V2 subtle hemisphere volume: shaded ceilings read slightly
                // deeper, shaded upward floors catch a gentle sky lift.
                half hemi = N.y * 0.5h + 0.5h;
                half hemiAmt = (half)_BRC_CharIllumParams.w * 0.65h;
                half3 shadowTone = (half3)ShadowColor * lerp(1.0h - hemiAmt, 1.0h + hemiAmt, hemi);
                half3 outRgb = rgb * lerp(shadowTone, LightColor, k);
                #ifdef _BRC_EMISSION
                    // Unbound "black" samples (0,0,0,1) -> only .rgb is used,
                    // so the OFF path is mathematically identical.
                    outRgb += tex2D(_Emission, i.uv).rgb;
                #endif
                return fixed4(outRgb, tex.a * _Color.a);
            }
            ENDCG
        }
    }
    FallBack "Transparent/Diffuse"
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-08 B1: FP16 + _BRC_EMISSION variant added (same cache-bust reason).
// 2026-12-14 shadow-fix: wider smoothstep(0.25, 0.75) cel shadow band (same cache-bust reason).
// 2026-12-14 opt-w2: G1 skip_variants + G12 LOD_FADE_CROSSFADE dither
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
// 2026-12-15 crisp-cel: tightened smoothstep(0.35, 0.65) cel shadow band (same cache-bust reason).
// 2026-12-15 Shadow & Dynamic Illumination V2: subtle hemisphere ambient volume
//   (same cache-bust).
// 2026-12-16 backface-v2: exact FP32 vertex-normal geometric backface terminator
//   gated on _BRC_ShadowV2Params.w (same cache-bust reason).
// 2026-12-16 perf Track B2: rawNdl computed before SHADOW_ATTENUATION and the
//   screen-space shadow fetch skipped on back-facing geometry (rawNdl <= -0.003
//   when V2 active); rawNdl reused for ndl (same cache-bust reason).
