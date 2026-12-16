// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Alpha-tested cel variant: discards where _MainTex.a < _AlphaCutoff, then the
// same +0.5-biased NdotL -> _RampTex lookup as Reptile/CelShader, with the
// cutout-aware shadow caster from exports/shaders-ref/Reptile_celShaderAlphaCutoff/.
//
// B2 (2026-12-09) perf pass — ZERO visual change: ramp/albedo/_LightColor0/
// _Color/shadow maths run in half/fixed (positions, UVs, shadow coords stay
// float) and `normalize(_WorldSpaceLightPos0.xyz)` is dropped (ForwardBase
// already supplies a unit directional light direction).
//
// Shadow & Dynamic Illumination V2 (2026-12-15, minimal & clean):
//   * The existing LIGHT_ATTENUATION(i) path is KEPT: it already samples the
//     upgraded V2 screen-space shadow buffer (depth-normal receiver bias +
//     tier-adaptive PCF + contact shadows), so no _BRC_RawShadowMap harmony is
//     needed here.
//   * Added a subtle hemisphere shadow floor from _BRC_CharIllumParams.w so
//     bmxSpokesMat never goes harsh black: floorLift = w*0.35*hemi, and the
//     final clamp uses max(atten, max(_ShadowBrightness, floorLift)). When w
//     == 0 (unset/Editor) floorLift == 0 and max() reduces to the exact stock
//     expression (identity).
Shader "Reptile/celShaderAlphaCutoff" {
    Properties {
        _MainTex ("Texture", 2D) = "white" {}
        [NoScaleOffset] _RampTex ("Ramp", 2D) = "white" {}
        _Color ("Color", Color) = (1,1,1,1)
        _ShadowBrightness ("Shadow Brightness", Range(0, 1)) = 0.2
        _AlphaCutoff ("Alpha Cutoff", Range(0, 1)) = 0.5
    }
    SubShader {
        // Ref FORWARDBASE pass QUEUE is Transparent (opaque-blend cutout in
        // the transparent queue) — matched exactly.
        Tags { "RenderType"="TransparentCutout" "Queue"="Transparent" }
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

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _RampTex;
            fixed4 _Color;
            float _ShadowBrightness;
            float _AlphaCutoff;

            // V2 subtle hemisphere shadow floor (identity when unset: w == 0
            // gives floorLift == 0, so the clamp below is the stock expression).
            // x charShadowStrength, y charSelfShadowOffset, z charRimStrength,
            // w hemiBounceStrength (only .w is read here).
            uniform float4 _BRC_CharIllumParams;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 worldNormal : TEXCOORD1;
                LIGHTING_COORDS(2,3)
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                TRANSFER_VERTEX_TO_FRAGMENT(o);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                fixed4 tex = tex2D(_MainTex, i.uv);
                clip(tex.a - _AlphaCutoff);
                half3 lightDir = (half3)_WorldSpaceLightPos0.xyz;   // already unit
                half3 Nc = normalize(i.worldNormal);
                half ndl = dot(Nc, lightDir) + 0.5;
                half3 ramp = (half3)tex2D(_RampTex, float2(saturate(ndl), 0.5)).rgb;
                half3 col = ramp * (half3)tex.rgb * (half3)_LightColor0.rgb * (half3)_Color.rgb;
                half atten = (half)LIGHT_ATTENUATION(i);
                // V2 subtle hemisphere floor: up-facing spokes keep a gentle
                // lift so they never go harsh black; identity at w == 0.
                half hemiC = saturate(Nc.y * 0.5h + 0.5h);
                half floorLift = (half)_BRC_CharIllumParams.w * 0.35h * hemiC;
                col *= clamp(max(atten, max((half)_ShadowBrightness, floorLift)), 0.0, 1.0);
                return fixed4(col, tex.a);
            }
            ENDCG
        }

        // Cutout-aware shadow caster: same alpha test as the base pass.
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
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float _AlphaCutoff;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                V2F_SHADOW_CASTER;
                float2 uv : TEXCOORD1;
            };
            v2f vert (appdata v) {
                v2f o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                return o;
            }
            fixed4 frag (v2f i) : SV_Target {
                clip(tex2D(_MainTex, i.uv).a - _AlphaCutoff);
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
// 2026-12-14 opt-w2: G1 skip_variants (+ LIGHTMAP_ON/SHADOWS_SHADOWMASK, unused here)
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
// 2026-12-15 Shadow & Dynamic Illumination V2: subtle hemisphere shadow floor
//   (same cache-bust).
