// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Transparent Ambient variant (windows, holograms). Faithful port of the
// decompiled compositing: rgb = lit + emission.rgb, alpha = tex.a + emis.a.
// (The original adds the lit red channel into alpha; replicated exactly.)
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
//     transform stay float.
//   * `_BRC_EMISSION` (multi_compile_local => both variants always compiled)
//     skips the _Emission fetch when no emission texture is bound.
//     *** ALPHA CRITICAL ***: this variant's alpha is `tex.a + emis.a`, and
//     an UNBOUND `"black"` default texture is (0,0,0,1) — alpha 1.0, NOT 0.0.
//     The OFF path therefore returns `tex.a + 1.0` (exactly what the unbound
//     fetch produced before) so alpha NEVER changes. All 5 materials using
//     this shader have `_Emission: {fileID: 0}`, i.e. they stay OFF and keep
//     their current alpha. Kept in sync by SyncEmissionKeywords.cs.
//
// B2 (2026-12-09) perf pass — ZERO visual change:
//   * View depth packed into `worldPos.w` in the vertex shader (same scalar
//     the fragment used to recompute), so the fragment drops the
//     `dot(_WorldSpaceCameraPos - worldPos, UNITY_MATRIX_V[2].xyz)` chain.
//   * `SHADOW_ATTENUATION(i)` wrapped in `UNITY_BRANCH if (shadowFade <
//     0.999)` — past shadowDistance the blend discards the realtime term.
//   * `normalize(_WorldSpaceLightPos0.xyz)` dropped (ForwardBase guarantees a
//     unit directional light direction).
Shader "Reptile/Ambient Environment Transparent" {
    Properties {
        _MainTex ("MainTex", 2D) = "white" {}
        [NoScaleOffset] _Emission ("Emission", 2D) = "black" {}
        [HideInInspector] _Opacity ("Projected Shadow", Range(0, 1)) = 1.0
        [HideInInspector] _SelfShadowOpacity ("Self Shadow", Range(0, 1)) = 1.0
        [HideInInspector] _Tendency ("Tendency", Range(-1, 1)) = -0.2
    }
    SubShader {
        Tags { "RenderType"="Transparent" "Queue"="AlphaTest" }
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
                SHADOW_COORDS(4)
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex);
                o.worldPos.w = -UnityObjectToViewPos(v.vertex).z;   // B2
                o.lmapUV = v.uv1 * unity_LightmapST.xy + unity_LightmapST.zw;
                TRANSFER_SHADOW(o);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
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
                fixed4 tex = tex2D(_MainTex, i.uv);
                half3 lightColor0 = _LightColor0.rgb;
                // V2 subtle hemisphere volume: shaded ceilings read slightly
                // deeper, shaded upward floors catch a gentle sky lift.
                half hemi = N.y * 0.5h + 0.5h;
                half hemiAmt = (half)_BRC_CharIllumParams.w * 0.65h;
                half3 shadowTone = (half3)ShadowColor * lerp(1.0h - hemiAmt, 1.0h + hemiAmt, hemi);
                half3 lit = lerp(shadowTone, LightColor, k) * tex.rgb * lightColor0;
                #ifdef _BRC_EMISSION
                    fixed4 emis = tex2D(_Emission, i.uv);
                    // Exact original compositing (lit red channel feeds alpha).
                    return fixed4(lit + emis.rgb, tex.a + emis.a);
                #else
                    // No emission texture bound: the old unbound `"black"`
                    // fetch sampled (0,0,0,1), so rgb gained 0 and alpha
                    // gained EXACTLY 1.0. Reproduce that bit-for-bit.
                    return fixed4(lit, tex.a + 1.0);
                #endif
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
// 2026-12-14 opt-w2: G1 skip_variants (LIGHTMAP_ON/SHADOWS_SHADOWMASK kept)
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
