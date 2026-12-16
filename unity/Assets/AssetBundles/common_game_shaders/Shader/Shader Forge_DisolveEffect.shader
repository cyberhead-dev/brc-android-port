// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Dissolve effect (ShaderForge). Decompiled core:
//   dissolve = luma(_DisolveTex) * TEXCOORD0.z - 0.5; discard if < 0
//   (TEXCOORD0.z is a per-vertex dissolve driver; the _Cutoff property is kept
//   for material compatibility but the shipped driver is the vertex channel,
//   exactly as in the decompile)
//   col = tex2D(_Ramp, NdotL) * _Color   (+ shadowmap * atten in the ADD pass)
// Source: exports/shaders-ref/Shader_Forge_DisolveEffect/.
//
// B2 (2026-12-09) perf pass — ZERO visual change:
//   * FP16 lighting (NdotL x LIGHT_ATTENUATION + ramp/_Color chain) in both
//     lit passes; the dissolve luma/clip test stays float (a clip threshold
//     must not quantise).
//   * `_DisolveTex_ST` (TRANSFORM_TEX) is applied once in the vertex shader in
//     all three passes instead of per pixel.
//   * The dead `float4 worldPos` interpolator (never read) is gone.
//   * ForwardBase drops `normalize(_WorldSpaceLightPos0.xyz)` (already unit);
//     ForwardAdd keeps it (positional lights are NOT pre-normalised).
// G1 (2026-12-14 opt-w2): the ForwardAdd pass is REMOVED. Every stage point light
//   is ForceVertex and every stage has exactly ONE directional light, so a
//   ForwardAdd pass never executes for this shader — it was dead variant weight
//   (the `multi_compile_fwdadd` POINT/SPOT/POINT_COOKIE/DIRECTIONAL_COOKIE set).
//   The `normalize` note above is kept for history only.
Shader "Shader Forge/DisolveEffect" {
    Properties {
        _DisolveTex ("DisolveTex", 2D) = "white" {}
        _Color ("Color", Color) = (0.5,0.5,0.5,1)
        _Ramp ("Ramp", 2D) = "white" {}
        [HideInInspector] _Cutoff ("Alpha cutoff", Range(0, 1)) = 0.5
    }
    SubShader {
        Tags { "Queue"="AlphaTest" "RenderType"="TransparentCutout" }
        LOD 200

        Pass {
            Tags { "LightMode" = "ForwardBase" }
            Cull Back
            ZWrite On
            ZTest LEqual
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
            #include "UnityCG.cginc"
            #include "Lighting.cginc"
            #include "AutoLight.cginc"

            sampler2D _DisolveTex;
            float4 _DisolveTex_ST;
            sampler2D _Ramp;
            float4 _Ramp_ST;
            fixed4 _Color;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float4 color : COLOR;
                float4 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float4 uv : TEXCOORD0;
                float3 worldNormal : TEXCOORD1;
                // B2: _DisolveTex_ST applied once in the vertex shader
                // (replaces the dropped, never-read worldPos interpolator).
                float2 disolveUV : TEXCOORD2;
                LIGHTING_COORDS(3,4)
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.disolveUV = v.uv.xy * _DisolveTex_ST.xy + _DisolveTex_ST.zw;
                TRANSFER_VERTEX_TO_FRAGMENT(o);
                return o;
            }

            float DissolveMask (float2 duv, float progress) {
                float3 d = tex2D(_DisolveTex, duv).rgb;
                return dot(d, float3(0.3, 0.59, 0.11)) * progress - 0.5;
            }

            fixed4 frag (v2f i) : SV_Target {
                clip(DissolveMask(i.disolveUV, i.uv.z));
                half3 N = normalize(i.worldNormal);
                // B2: shadow multiplies NdotL BEFORE the ramp lookup; FP16
                // lighting ALU, `_WorldSpaceLightPos0` already unit here.
                half ndl = dot(N, (half3)_WorldSpaceLightPos0.xyz) * (half)LIGHT_ATTENUATION(i);
                half3 ramp = (half3)tex2D(_Ramp, ndl * _Ramp_ST.xy + _Ramp_ST.zw).rgb;
                half3 col = ramp * (half3)_Color.rgb;
                return fixed4(col, 1.0);
            }
            ENDCG
        }


        // Cutout-aware shadow caster.
        Pass {
            Tags { "LightMode" = "ShadowCaster" }
            Cull Back
            ZWrite On
            ZTest LEqual
            Offset 1, 1
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"

            sampler2D _DisolveTex;
            float4 _DisolveTex_ST;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float4 uv : TEXCOORD0;
            };
            struct v2f {
                V2F_SHADOW_CASTER;
                float4 uv : TEXCOORD1;
                float2 disolveUV : TEXCOORD2;   // B2: _DisolveTex_ST applied in vert
            };
            v2f vert (appdata v) {
                v2f o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                o.uv = v.uv;
                o.disolveUV = v.uv.xy * _DisolveTex_ST.xy + _DisolveTex_ST.zw;
                return o;
            }
            fixed4 frag (v2f i) : SV_Target {
                float3 d = tex2D(_DisolveTex, i.disolveUV).rgb;
                clip(dot(d, float3(0.3, 0.59, 0.11)) * i.uv.z - 0.5);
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
// 2026-12-14 opt-w2: G1 skip_variants + dead ForwardAdd pass removed
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
