// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Alpha-tested Ambient variant: fixed 0.5 alpha discard (as in the decompiled
// GLSL), then the standard Reptile ambient lighting core, plus the ref's
// cutout ShadowCaster pass.
// atten is the lightmapped shadow term: the realtime shadow and the baked
// shadowmask (unity_ShadowMask via UV1 * unity_LightmapST) are each cel
// anti-aliased through a smoothstep(0.35, 0.65) cel band (Android visual
// improvement: the Windows GT hard-stepped at 0.5, which aliased the shadow
// edge into a razor-sharp stair-stepped boundary on mobile shadowmaps),
// then blended by Unity's shadow fade (DistanceShadowmask):
//   atten = L_rt + fade * (L_bk - L_rt)
// ForwardBase carries `Offset -1, -4` (Android depth-precision fix for the
// cutout fence/lattice winning the depth test against the retaining wall at
// sub-centimetre separation). GT shipped 0,0; ShadowCaster stays 0,0.
//
// B1 (2026-12-08) perf pass — ZERO visual change:
//   * FP16 (half/fixed) for colour + lighting ALU on Adreno 740. Positions,
//     UVs, lightmap UVs, shadow coords and every UNITY_MATRIX transform stay
//     float. The ShadowCaster pass is untouched (no colour/lighting ALU).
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
//     0.999)` — past shadowDistance the blend discards the realtime term, so
//     the `_ShadowMapTexture` fetch is skipped with no visual change.
//   * `normalize(_WorldSpaceLightPos0.xyz)` dropped (ForwardBase guarantees a
//     unit directional light direction).
//
// R2 (Pass 9) GPU-instancing support — ZERO visual change:
//   * ForwardBase: `#pragma multi_compile_instancing` + the standard Unity
//     instance-id plumbing. Under INSTANCING_ON the compiler injects
//     UNITY_INSTANCED_LIGHTMAPSTS / UNITY_INSTANCED_LOD_FADE, so
//     unity_ObjectToWorld / unity_WorldToObject / unity_LightmapST /
//     unity_LODFade resolve per instance — identical output, one draw call.
//   * ShadowCaster: same pragma + UNITY_SETUP_INSTANCE_ID(v) before
//     TRANSFER_SHADOW_CASTER_NORMALOFFSET (which reads unity_ObjectToWorld /
//     unity_WorldToObject). The `clip(tex2D(_MainTex, i.uv).a - 0.5)` alpha
//     test is untouched, so instanced cutout shadow casting stays exact.
//
// 2026-12-14: ShadowCaster gains `#pragma multi_compile _ LOD_FADE_CROSSFADE`
//   + UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy) so a cross-fading cutout prop's
//   cast shadow dithers out in step with its lit pass instead of popping at the
//   hard LOD cull (parity with ForwardBase and Reptile/CelShader). The
//   ShadowCaster v2f now carries UNITY_VERTEX_INPUT_INSTANCE_ID +
//   UNITY_TRANSFER_INSTANCE_ID(v, o) + UNITY_SETUP_INSTANCE_ID(i) so the
//   LOD_FADE_CROSSFADE variant reads THIS instance's unity_LODFade under GPU
//   instancing (`R2` above did not need the fragment instance id).
Shader "Reptile/Ambient Environment Cutout" {
    Properties {
        _MainTex ("MainTex", 2D) = "white" {}
        [NoScaleOffset] _Emission ("Emission", 2D) = "black" {}
        [HideInInspector] _Opacity ("Projected Shadow", Range(0, 1)) = 1.0
        [HideInInspector] _SelfShadowOpacity ("Self Shadow", Range(0, 1)) = 1.0
        [HideInInspector] _Tendency ("Tendency", Range(-1, 1)) = -0.2
    }
    SubShader {
        Tags { "RenderType"="TransparentCutout" "Queue"="AlphaTest" }
        LOD 200

        Pass {
            Tags { "LightMode" = "ForwardBase" }
            Cull Back
            ZWrite On
            ZTest LEqual
            Offset -1, -4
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
            #pragma multi_compile_instancing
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
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 worldNormal : TEXCOORD1;
                // xyz = world position, w = positive view-space depth (B2).
                float4 worldPos : TEXCOORD2;
                float2 lmapUV : TEXCOORD3;
                SHADOW_COORDS(4)
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            v2f vert (appdata v) {
                v2f o;
                // R2: latch this instance's id before any transform macro.
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                o.pos = UnityObjectToClipPos(v.vertex);
                // Ref vertex applies _MainTex_ST (programs.glsl).
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex);
                o.worldPos.w = -UnityObjectToViewPos(v.vertex).z;   // B2
                o.lmapUV = v.uv1 * unity_LightmapST.xy + unity_LightmapST.zw;
                TRANSFER_SHADOW(o);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                // R2: the LOD_FADE_CROSSFADE variants read the instanced
                // unity_LODFade array, so the instance id must be latched first.
                UNITY_SETUP_INSTANCE_ID(i);
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                // Alpha test BEFORE the shadow fetches (Windows GT ordering):
                // discarded cutout fence/grate fragments must not sample the
                // shadowmap or the shadowmask.
                fixed4 tex = tex2D(_MainTex, i.uv);
                clip(tex.a - 0.5);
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
                half3 lightColor0 = _LightColor0.rgb;
                // V2 subtle hemisphere volume: shaded ceilings read slightly
                // deeper, shaded upward floors catch a gentle sky lift.
                half hemi = N.y * 0.5h + 0.5h;
                half hemiAmt = (half)_BRC_CharIllumParams.w * 0.65h;
                half3 shadowTone = (half3)ShadowColor * lerp(1.0h - hemiAmt, 1.0h + hemiAmt, hemi);
                half3 lit = lerp(shadowTone, LightColor, k) * tex.rgb * lightColor0;
                #ifdef _BRC_EMISSION
                    // Unbound "black" samples (0,0,0,1) -> only .rgb is used,
                    // so the OFF path is mathematically identical.
                    lit += tex2D(_Emission, i.uv).rgb;
                #endif
                return fixed4(lit, 1.0);
            }
            ENDCG
        }

        // Cutout ShadowCaster (ref program 12: clip(tex.a - 0.5), black out).
        // NOTE: the ref caster vertex scales UVs by _MainTex_ST.xy ONLY
        // (ignores the ST offset) — replicated exactly.
        Pass {
            Tags { "LightMode" = "ShadowCaster" }
            Cull Back
            ZWrite On
            ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_shadowcaster
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct v2f {
                V2F_SHADOW_CASTER;
                float2 uv : TEXCOORD1;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            v2f vert (appdata v) {
                v2f o;
                // R2: TRANSFER_SHADOW_CASTER_NORMALOFFSET goes through
                // UnityClipSpaceShadowCasterPos -> unity_ObjectToWorld /
                // unity_WorldToObject, so the instance id must be latched first.
                UNITY_SETUP_INSTANCE_ID(v);
                // 2026-12-14: carry the instance id to the fragment so the
                // LOD_FADE_CROSSFADE dither reads this instance's unity_LODFade.
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                o.uv = v.uv * _MainTex_ST.xy;
                return o;
            }
            fixed4 frag (v2f i) : SV_Target {
                // 2026-12-14: dither the cast shadow in step with the lit pass
                // (reads the instanced unity_LODFade via the fragment instance id).
                UNITY_SETUP_INSTANCE_ID(i);
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                clip(tex2D(_MainTex, i.uv).a - 0.5);
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
    FallBack "Transparent/Cutout/Diffuse"
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-08 B1: FP16 + _BRC_EMISSION variant added (same cache-bust reason).
// 2026-12-14 shadow-fix: wider smoothstep(0.25, 0.75) cel shadow band + ShadowCaster LOD_FADE_CROSSFADE dither (same cache-bust reason).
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
