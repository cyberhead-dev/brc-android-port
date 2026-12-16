// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Same reverse-engineered cel math as Reptile/celShaderWithOutline, plus
// GPU-instancing support (UNITY_SETUP_INSTANCE_ID / multi_compile_instancing).
// Source: exports/shaders-ref/Reptile_celShaderWithOutlineGPUInstancing/.
//
// B2 (2026-12-09) perf pass — ZERO visual change:
//   * `ApplyHueShift` + the ramp/albedo/_Color/shadow maths run in half/fixed
//     (positions, UVs, shadow coords and the dither `i.pos.xy` stay float).
//   * The dead `float4 worldPos` interpolator is gone (never read).
//   * `normalize(_WorldSpaceLightPos0.xyz)` dropped — ForwardBase guarantees a
//     unit directional light direction.
Shader "Reptile/celShaderWithOutlineGPUInstancing" {
    Properties {
        _MainTex ("Texture", 2D) = "white" {}
        [NoScaleOffset] _RampTex ("Ramp", 2D) = "white" {}
        _Color ("Color", Color) = (1,1,1,1)
        _HueShift ("Shift Hue", Color) = (0,0,0,0)
        _ShadowBrightness ("Shadow Brightness", Range(0, 1)) = 0.2
        _CellShadeTendency ("CellShade Tendency", Range(-1, 1)) = 0
        _OutlineExtrusion ("Outline Extrusion", Float) = 0.01
        _OutlineColor ("Outline Color", Color) = (0,0,0,1)
    }
    SubShader {
        Tags { "RenderType"="Opaque" }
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
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #include "UnityCG.cginc"
            #include "Lighting.cginc"
            #include "AutoLight.cginc"

            sampler2D _MainTex;
            sampler2D _RampTex;
            fixed4 _Color;
            fixed3 _HueShift;
            float _ShadowBrightness;
            float _CellShadeTendency;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 worldNormal : TEXCOORD1;
                LIGHTING_COORDS(2,3)
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            v2f vert (appdata v) {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                TRANSFER_VERTEX_TO_FRAGMENT(o);
                return o;
            }

            half3 ApplyHueShift (half3 c, half3 h) {
                c = h.xxx * (c.yzx - c) + c;
                c = h.yyy * (c.yzx - c) + c;
                c = h.zzz * (c.zyx - c) + c;
                return c;
            }

            fixed4 frag (v2f i) : SV_Target {
                UNITY_SETUP_INSTANCE_ID(i);
                // LOD crossfade dither before any texture fetch. The instance id
                // is set up first so an instanced unity_LODFade array read picks
                // up this instance's fade value.
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                half3 lightDir = (half3)_WorldSpaceLightPos0.xyz;   // already unit
                half ndl = dot(normalize(i.worldNormal), lightDir) + (half)_CellShadeTendency;
                half3 ramp = (half3)tex2D(_RampTex, float2(saturate(ndl), 0.5)).rgb;
                half3 albedo = (half3)tex2D(_MainTex, i.uv).rgb;
                albedo = ApplyHueShift(albedo, (half3)_HueShift);
                // Ref programs.glsl (all variants): NO _LightColor0 term —
                // col = ramp * hue-shifted albedo * _Color.
                half3 col = ramp * albedo * (half3)_Color.rgb;
                half atten = (half)LIGHT_ATTENUATION(i);
                half shadow = clamp(max(atten, (half)_ShadowBrightness), 0.0, 1.0);
                col *= shadow;
                return fixed4(col, 1.0);
            }
            ENDCG
        }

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
            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct v2f {
                V2F_SHADOW_CASTER;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            v2f vert (appdata v) {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }
            fixed4 frag (v2f i) : SV_Target {
                // Fade the cast shadow in step with the lit pass so a
                // crossfading LOD does not leave a hard shadow behind.
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }

        Pass {
            Cull Front
            ZWrite On
            ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #pragma multi_compile_instancing
            #pragma multi_compile _ LOD_FADE_CROSSFADE
            #include "UnityCG.cginc"

            float _OutlineExtrusion;
            fixed4 _OutlineColor;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct v2f {
                float4 pos : SV_POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            v2f vert (appdata v) {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_TRANSFER_INSTANCE_ID(v, o);
                float3 camObj = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1.0)).xyz;
                float dist = distance(camObj, v.vertex.xyz);
                float extr = (dist < 1.65) ? _OutlineExtrusion * 0.3 : _OutlineExtrusion;
                float3 extruded = v.vertex.xyz + normalize(v.normal) * extr * v.color.r;
                o.pos = UnityObjectToClipPos(float4(extruded, 1.0));
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                // The black outline shell has to dither with the lit pass or it
                // pops as a hard black halo during the crossfade (same reason as
                // the Reptile/Ambient Character outline pass).
                UNITY_SETUP_INSTANCE_ID(i);
                UNITY_APPLY_DITHER_CROSSFADE(i.pos.xy);
                return _OutlineColor;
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
// 2026-12-14 opt-w2: G1 skip_variants (+ LIGHTMAP_ON/SHADOWS_SHADOWMASK, unused here)
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
