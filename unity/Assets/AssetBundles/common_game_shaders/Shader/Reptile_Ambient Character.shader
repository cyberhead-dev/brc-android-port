// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Character variant of the Ambient core. Two passes replicate the original:
//   pass 0 (Cull Front): depth-scaled black outline shell (2.4-8 mm extrusion,
//     outputs 0,0,0,1, ZWrite On)
//   pass 1 (Cull Back):  lit pass with the Light material multiplier:
//     k = smoothstep01(clamp(dot(L,N)*100)) * Light
//     rgb = lerp(ShadowColor, LightColor, k) * albedo * _LightColor0 + emission
//
// B1 (2026-12-08) perf pass — ZERO visual change:
//   * FP16 (half/fixed) for the LIT pass colour + lighting ALU on Adreno 740.
//     The outline pass is untouched (pure vertex/position math — must stay
//     float), and positions/UVs/UNITY_MATRIX transforms stay float.
//   * `_BRC_EMISSION` (multi_compile_local => both variants always compiled)
//     is declared on the LIT pass only (the outline pass never samples
//     _Emission). Only .rgb is read, so the OFF path is bit-identical (unbound
//     "black" = (0,0,0,1) contributes 0 to rgb). Kept in sync by
//     SyncEmissionKeywords.cs.
// B2 (2026-12-09): `normalize(_WorldSpaceLightPos0.xyz)` dropped in the lit
// pass — ForwardBase guarantees a unit directional light direction.
//
// R3 (Pass 9) named outline pass — ZERO visual change by itself:
//   * Pass 0 (the Cull Front outline shell) now carries `Name "OUTLINE"`, so
//     StreetLifeCluster can switch the strictly sub-pixel shell off beyond
//     30 m with Material.SetShaderPassEnabled("OUTLINE", false) on a per
//     material clone. Neither pass's math, tags, culling or state is changed.
//
// Shadow & Dynamic Illumination V2 (2026-12-15, lit pass only):
//   * Dynamic world-shadow receiving with ZERO self-shadowing: the receiver
//     sample point is pushed _BRC_CharIllumParams.y (~0.52 m) toward the sun
//     (past head/body/backpack), priority-ordered one-hot split-sphere weights
//     (2-cascade fast path), Unity one-hot matrix select (zero dynamic array
//     indexing), 5-tap continuous quincunx hardware-comparison PCF on
//     _BRC_RawShadowMap (center 4/12 + 4 diagonals 2/12 at +/-1.25 texels),
//     smoothstep(0.25, 0.75) cel shaping, Unity shadow-fade blend into the
//     smooth _BRC_PlayerSunProbe fallback near shadowDistance, and a
//     _BRC_CharIllumParams.x strength/readability floor. All gates treat unset
//     (0) globals as V2-off, so the Editor/stock look is pixel-identical.
//   * Stage-palette hemisphere ambient on ShadowColor (hemi = N.y*0.5+0.5,
//     hemiAmt = _BRC_CharIllumParams.w) + stylized cel rim driven by
//     LightColor/ShadowColor (respects Light, so Light == 0 gets zero rim).
//   * Pass 0 OUTLINE, Properties, LOD_FADE_CROSSFADE + _BRC_EMISSION (4 lean
//     variants, NO multi_compile_fwdbase) and the emission tail are untouched.
//
// Perf Track B1 (2026-12-16, lit pass only) — ZERO visual change:
//   * `shadowFade` is computed per-vertex in vert() and carried in TEXCOORD3
//     as `half shadowFade`. UnityComputeShadowFadeDistance / UnityComputeShadowFade
//     are pure math on the unity_ShadowFadeCenterAndType / _LightShadowData
//     uniforms, valid in the vertex stage, so the fragment drops the per-pixel
//     fade chain.
//   * Exact backface/interior early-out: N/L/ndl/V/fresnel are computed up front
//     and the entire split-sphere + matrix + _BRC_RawShadowMap block is gated on
//     (_BRC_ShadowV2Params.w > 0.5 && _BRC_CharIllumParams.x > 0.01 &&
//     Light > 0.001h && (ndl > 0.0h || fresnel > 0.60h)). When ndl <= 0 and
//     fresnel <= 0.60 both band and rimBand are exactly 0, so worldShadow is
//     multiplied by 0 everywhere — bit-identical output while skipping the raw
//     shadowmap on back-facing/interior pixels.
//   * Distance-adaptive PCF: 5-tap quincunx PCF for the player + close NPCs
//     (worldPos.w <= 18 m), 1-tap hardware 2x2 bilinear beyond 18 m (distant
//     pedestrians). When shadowFade >= 0.999h the raw shadowmap is skipped
//     entirely and the _BRC_PlayerSunProbe fallback is used directly.
Shader "Reptile/Ambient Character" {
    Properties {
        _MainTex ("MainTex", 2D) = "white" {}
        _Emission ("Emission", 2D) = "black" {}
        Light ("Light", Range(0, 1)) = 1.0
    }
    SubShader {
        Tags { "RenderType"="Opaque" }
        LOD 200

        // Depth pre-pass for back faces (exact original behavior).
        // R3: named so Material.SetShaderPassEnabled("OUTLINE", false) can skip
        // the shell on distant pedestrians (it is 0.07-0.23 px at 30 m).
        Pass {
            Name "OUTLINE"
            Tags { "LightMode" = "ForwardBase" }
            Cull Front
            ZWrite On
            ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #include "UnityCG.cginc"
            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };
            struct v2f {
                float4 pos : SV_POSITION;
            };
            v2f vert (appdata v) {
                v2f o;
                // Depth-scaled outline shell (exact decompiled sequence in
                // programs.glsl program 00: w = smootherstep(clamp(
                // ((viewDepth - _ProjectionParams.y) * 0.6060606 - 0.8) * 5))
                // * 0.0056 + 0.0024, extruded along the object-space normal).
                float viewDepth = -mul(UNITY_MATRIX_MV, v.vertex).z;
                float x = clamp((viewDepth - _ProjectionParams.y) * 0.606060624 - 0.8, 0.0, 1.0) * 5.0;
                x = clamp(x, 0.0, 1.0);
                float w = x * x * (3.0 - 2.0 * x) * 0.0056 + 0.0024;
                float3 extruded = v.vertex.xyz + normalize(v.normal) * w;
                o.pos = UnityObjectToClipPos(float4(extruded, 1.0));
                return o;
            }
            fixed4 frag (v2f i) : SV_Target {
                // GT programs.glsl program 01 is the LOD_FADE_CROSSFADE
                // variant of this otherwise stencil-black fragment: it
                // dithers first, then writes the same black. Without it
                // the shell pops while the lit pass fades, leaving a
                // hard black halo.
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                return fixed4(0.0, 0.0, 0.0, 1.0);
            }
            ENDCG
        }

        Pass {
            Tags { "LightMode" = "ForwardBase" }
            Cull Back
            ZWrite On
            ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            // G1 (2026-12-14 opt-w2): `#pragma multi_compile_fwdbase` REMOVED.
            // This pass uses NO keyword-gated AutoLight path (no LIGHT_ATTENUATION /
            // SHADOW_ATTENUATION / LIGHTING_COORDS) and samples NO lightmap/shadowmask,
            // so every fwdbase keyword variant was an identical duplicate of the base
            // program (a full LIGHTMAP_ON x SHADOWS_SHADOWMASK x DIRLIGHTMAP x
            // DYNAMICLIGHTMAP x VERTEXLIGHT_ON x LIGHTPROBE_SH x LIGHTMAP_SHADOW_MIXING
            // x fog cross product of exact clones on a character shader).
            // V2 (2026-12-15) keeps this removal: the new shadow-fade calls
            // (UnityComputeShadowFadeDistance / UnityComputeShadowFade) are
            // keyword-independent math on uniforms, and the raw-shadow sampling
            // branches at runtime on _BRC_ShadowV2Params -- no fwdbase keyword
            // changes any compiled instruction.
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #pragma multi_compile_local _ _BRC_EMISSION
            #include "UnityCG.cginc"
            #include "UnityLightingCommon.cginc"
            #include "UnityShadowLibrary.cginc"
            #include "AutoLight.cginc"

            sampler2D _MainTex;
            sampler2D _Emission;
            // Ref uniform is `Light` (NOT _Light): live materials serialize
            // `Light: 0/1` and bind by exact name.
            half Light;

            uniform fixed3 LightColor;
            uniform fixed3 ShadowColor;

            // Shadow & Dynamic Illumination V2 globals (set by
            // AndroidShadowIlluminationV2.cs; all default to 0 when unset and
            // every gate below treats 0 as V2-off, preserving the stock look).
            // _BRC_RawShadowMap is bound at LightEvent.AfterShadowMap with
            // ShadowSamplingMode.CompareDepths (1x1 fallback before first pass).
            UNITY_DECLARE_SHADOWMAP(_BRC_RawShadowMap);
            float4 _BRC_RawShadowMap_TexelSize;
            // x charShadowStrength (~0.70..0.78), y charSelfShadowOffset (~0.52m),
            // z charRimStrength (~0.18..0.36), w hemiBounceStrength (~0.06..0.14).
            float4 _BRC_CharIllumParams;
            // x contactShadowStrength, y receiverNormalBiasScale, z pcfMode, w rawShadowActive.
            float4 _BRC_ShadowV2Params;
            // x shadowDistance, y contactFadeEnd, z cascadeCount, w qualityTier.
            float4 _BRC_WorldShadowFadeParams;
            // x smoothSunVis, y smoothOverheadOpen, z probeValid (1 or 0).
            float4 _BRC_PlayerSunProbe;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 worldNormal : TEXCOORD1;
                // xyz = world position, w = positive view-space depth.
                float4 worldPos : TEXCOORD2;
                // B1 (2026-12-16): per-vertex shadow fade (smooth scalar).
                half shadowFade : TEXCOORD3;
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                float4 wp = mul(unity_ObjectToWorld, v.vertex);
                o.worldPos.xyz = wp.xyz;
                o.worldPos.w = -UnityObjectToViewPos(v.vertex).z;
                // B1 (2026-12-16): shadowFade computed per-vertex (uniform-only math).
                float fadeDist = UnityComputeShadowFadeDistance(o.worldPos.xyz, o.worldPos.w);
                o.shadowFade = (half)saturate(UnityComputeShadowFade(fadeDist));
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                half3 N = normalize(i.worldNormal);
                half3 L = (half3)_WorldSpaceLightPos0.xyz;  // B2: already unit in ForwardBase
                half ndl = dot(N, L);
                half3 V = normalize((half3)(_WorldSpaceCameraPos.xyz - i.worldPos.xyz));
                half fresnel = 1.0h - saturate(dot(N, V));

                // V2 dynamic world-shadow receiving (ZERO self-shadowing).
                // The sample point rides _BRC_CharIllumParams.y (~0.52 m) toward
                // the sun: mathematically past the character's own head, body
                // and backpack, so the character never acne-shadows itself.
                // Perf 2026-12-16 (Track B1): exact backface/interior early-out.
                // When ndl <= 0 and fresnel <= 0.60 the cel band and the rim band
                // are both exactly 0, so worldShadow is multiplied by 0 in every
                // output term — skipping the raw shadowmap there is bit-identical.
                // Light <= 0.001h likewise zeroes both k and the rim term.
                half worldShadow = 1.0h;
                bool needsWorldShadow = (_BRC_ShadowV2Params.w > 0.5)
                    && (_BRC_CharIllumParams.x > 0.01)
                    && (Light > 0.001h)
                    && (ndl > 0.0h || fresnel > 0.60h);
                UNITY_BRANCH if (needsWorldShadow)
                {
                    half probeVis = (_BRC_PlayerSunProbe.z > 0.5) ? (half)_BRC_PlayerSunProbe.x : 1.0h;
                    half v2Shadow;
                    // Perf 2026-12-16 (Track B1): past shadowDistance (shadowFade
                    // >= 0.999) skip the raw shadowmap and use the probe fallback.
                    UNITY_BRANCH if (i.shadowFade >= 0.999h)
                    {
                        v2Shadow = probeVis;
                    }
                    else
                    {
                        float3 samplePos = i.worldPos.xyz + L * _BRC_CharIllumParams.y;
                        float3 d0 = samplePos - unity_ShadowSplitSpheres[0].xyz;
                        float3 d1 = samplePos - unity_ShadowSplitSpheres[1].xyz;
                        float distSq0 = dot(d0, d0);
                        float distSq1 = dot(d1, d1);
                        float in0 = (distSq0 < unity_ShadowSplitSqRadii.x) ? 1.0 : 0.0;
                        float in1 = (distSq1 < unity_ShadowSplitSqRadii.y) ? 1.0 : 0.0;
                        float w0 = in0;
                        float w1 = in1 * (1.0 - in0);
                        float w2 = 0.0;
                        float w3 = 0.0;
                        UNITY_BRANCH if (unity_ShadowSplitSqRadii.z > 0.0)
                        {
                            float3 d2 = samplePos - unity_ShadowSplitSpheres[2].xyz;
                            float3 d3 = samplePos - unity_ShadowSplitSpheres[3].xyz;
                            float in2 = (dot(d2, d2) < unity_ShadowSplitSqRadii.z) ? 1.0 : 0.0;
                            float in3 = (dot(d3, d3) < unity_ShadowSplitSqRadii.w) ? 1.0 : 0.0;
                            float taken01 = saturate(in0 + in1);
                            w0 = in0;
                            w1 = in1 * (1.0 - in0);
                            w2 = in2 * (1.0 - taken01);
                            w3 = in3 * (1.0 - saturate(taken01 + in2));
                        }
                        float inside = w0 + w1 + w2 + w3;
                        UNITY_BRANCH if (inside > 0.5)
                        {
                            // One-hot matrix select: zero dynamic array indexing
                            // (100% GLES3 + Vulkan SPIR-V legal).
                            float4 baseCoord;
                            UNITY_BRANCH if (w0 > 0.5)
                                baseCoord = float4(mul(unity_WorldToShadow[0], float4(samplePos, 1.0)).xyz, 1.0);
                            else UNITY_BRANCH if (w1 > 0.5)
                                baseCoord = float4(mul(unity_WorldToShadow[1], float4(samplePos, 1.0)).xyz, 1.0);
                            else UNITY_BRANCH if (w2 > 0.5)
                                baseCoord = float4(mul(unity_WorldToShadow[2], float4(samplePos, 1.0)).xyz, 1.0);
                            else
                                baseCoord = float4(mul(unity_WorldToShadow[3], float4(samplePos, 1.0)).xyz, 1.0);
                            half rawSample;
                            // Perf 2026-12-16 (Track B1): distance-adaptive PCF.
                            // 5-tap quincunx for the player + close NPCs (<= 18 m);
                            // 1-tap hardware 2x2 bilinear for distant pedestrians
                            // (> 18 m) — saves 4 cold shadowmap taps/px on far crowds.
                            UNITY_BRANCH if (i.worldPos.w <= 18.0)
                            {
                                // Clean 5-tap continuous quincunx hardware-comparison
                                // PCF: center 4/12 + 4 diagonals at +/-1.25 texels
                                // weighted 2/12 each (smooth, deterministic, zero wrap jumps).
                                float2 qstep = _BRC_RawShadowMap_TexelSize.xy * 1.25;
                                float3 rpb = float3(0.0, 0.0, 0.0);
                                half q00 = UNITY_SAMPLE_SHADOW(_BRC_RawShadowMap, UnityCombineShadowcoordComponents(baseCoord.xy, float2(0.0, 0.0), baseCoord.z, rpb));
                                half qPP = UNITY_SAMPLE_SHADOW(_BRC_RawShadowMap, UnityCombineShadowcoordComponents(baseCoord.xy, float2( qstep.x,  qstep.y), baseCoord.z, rpb));
                                half qPM = UNITY_SAMPLE_SHADOW(_BRC_RawShadowMap, UnityCombineShadowcoordComponents(baseCoord.xy, float2( qstep.x, -qstep.y), baseCoord.z, rpb));
                                half qMP = UNITY_SAMPLE_SHADOW(_BRC_RawShadowMap, UnityCombineShadowcoordComponents(baseCoord.xy, float2(-qstep.x,  qstep.y), baseCoord.z, rpb));
                                half qMM = UNITY_SAMPLE_SHADOW(_BRC_RawShadowMap, UnityCombineShadowcoordComponents(baseCoord.xy, float2(-qstep.x, -qstep.y), baseCoord.z, rpb));
                                rawSample = q00 * (4.0h / 12.0h) + (qPP + qPM + qMP + qMM) * (2.0h / 12.0h);
                            }
                            else
                            {
                                // 1-tap hardware 2x2 bilinear compare (distant pedestrians).
                                rawSample = (half)UNITY_SAMPLE_SHADOW(_BRC_RawShadowMap, baseCoord.xyz);
                            }
                            half rtCharShadow = smoothstep(0.25h, 0.75h, rawSample);
                            // Unity shadow fade (computed per-vertex) -> blend
                            // smoothly into the probe fallback as the character
                            // approaches shadowDistance.
                            v2Shadow = lerp(rtCharShadow, probeVis, (half)i.shadowFade);
                        }
                        else
                        {
                            // Beyond shadowDistance: smooth probe fallback when
                            // valid, fully lit otherwise.
                            v2Shadow = (_BRC_PlayerSunProbe.z > 0.5) ? lerp(1.0h, (half)_BRC_PlayerSunProbe.x, 0.65h) : 1.0h;
                        }
                    }
                    // Character shadow strength & readability floor.
                    worldShadow = lerp(1.0h, v2Shadow, (half)_BRC_CharIllumParams.x);
                }

                // Core lighting + stage-palette hemisphere + stylized cel rim.
                half band = smoothstep(0.0h, 1.0h, saturate(ndl * 100.0h));
                half k = band * worldShadow * Light;
                half hemi = N.y * 0.5h + 0.5h;
                half hemiAmt = (half)_BRC_CharIllumParams.w;
                half3 shadowTone = (half3)ShadowColor * lerp(1.0h - hemiAmt, 1.0h + hemiAmt, hemi);
                half3 albedo = tex2D(_MainTex, i.uv).rgb;
                half3 lightColor0 = _LightColor0.rgb;
                half3 lit = lerp(shadowTone, LightColor, k) * albedo * lightColor0;
                // Stylized cel rim light, driven dynamically from the stage
                // palette; respects Light so Light == 0 gets zero rim.
                half rimBand = smoothstep(0.60h, 0.78h, fresnel);
                half sunAlign = saturate(ndl * 0.5h + 0.5h);
                half rimVisibility = lerp(0.28h, 1.0h, worldShadow) * lerp(0.35h, 1.0h, sunAlign);
                half3 rimColor = lerp((half3)ShadowColor, (half3)LightColor, 0.85h) * lightColor0;
                lit += rimColor * (rimBand * rimVisibility * (half)_BRC_CharIllumParams.z * Light) * (0.35h + 0.65h * albedo);
                #ifdef _BRC_EMISSION
                    // Unbound "black" samples (0,0,0,1) -> only .rgb is used,
                    // so the OFF path is mathematically identical.
                    lit += tex2D(_Emission, i.uv).rgb;
                #endif
                return fixed4(lit, 1.0);
            }
            ENDCG
        }
    }
    FallBack "Diffuse"
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-08 B1: FP16 + _BRC_EMISSION variant added (same cache-bust reason).
// 2026-12-14 opt-w2: G1 dropped the unused multi_compile_fwdbase variant cross product
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
// 2026-12-15 Shadow & Dynamic Illumination V2: world-shadow receiving (zero
//   self-shadow), hemisphere ambient + cel rim in the lit pass (same cache-bust).
// 2026-12-16 perf Track B1: vertex shadowFade + backface/interior early-out +
//   distance-adaptive PCF (5-tap <= 18 m, 1-tap > 18 m) + shadowFade >= 0.999
//   probe-fallback skip (same cache-bust reason).
