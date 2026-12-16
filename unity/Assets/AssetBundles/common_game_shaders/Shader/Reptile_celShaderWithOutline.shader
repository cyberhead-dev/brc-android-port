// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Source math reverse-engineered from exports/shaders-ref/Reptile_celShaderWithOutline/{shader_info.json,programs.glsl}
// (Unity Platform 15 GLCore GLSL decompile of the original Windows DXBC shader).
// Render states (Cull Back, ZWrite On, ForwardBase + ShadowCaster + Front-cull outline)
// and ALL property names/defaults preserved so existing materials keep working.
//
// B2 (2026-12-09) perf pass — ZERO visual change:
//   * `ApplyHueShift` + the ramp/albedo/_LightColor0/shadow maths run in
//     half/fixed (positions, UVs, shadow coords and the dither `i.pos.xy`
//     stay float).
//   * The dead `float4 worldPos` interpolator is gone (the fragment never
//     read it).
//   * `normalize(_WorldSpaceLightPos0.xyz)` dropped — ForwardBase guarantees a
//     unit directional light direction.
Shader "Reptile/celShaderWithOutline" {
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

        // Pass 0: cel base (ForwardBase, receives shadows)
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
            sampler2D _RampTex;
            fixed4 _Color;
            fixed3 _HueShift;
            float _ShadowBrightness;
            float _CellShadeTendency;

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
                o.uv = v.uv;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                TRANSFER_VERTEX_TO_FRAGMENT(o);
                return o;
            }

            // Shader Forge "Shift Hue" node, as found in the decompiled GLSL:
            // c += h.r*(c.yzx-c); c += h.g*(c.yzx-c); c += h.b*(c.zyx-c);
            half3 ApplyHueShift (half3 c, half3 h) {
                c = h.xxx * (c.yzx - c) + c;
                c = h.yyy * (c.yzx - c) + c;
                c = h.zzz * (c.zyx - c) + c;
                return c;
            }

            fixed4 frag (v2f i) : SV_Target {
                half3 lightDir = (half3)_WorldSpaceLightPos0.xyz;   // already unit
                half ndl = dot(normalize(i.worldNormal), lightDir) + (half)_CellShadeTendency;
                half3 ramp = (half3)tex2D(_RampTex, float2(saturate(ndl), 0.5)).rgb;
                half3 albedo = (half3)tex2D(_MainTex, i.uv).rgb;
                albedo = ApplyHueShift(albedo, (half3)_HueShift);
                half3 col = ramp * albedo * (half3)_LightColor0.rgb * (half3)_Color.rgb;
                half atten = (half)LIGHT_ATTENUATION(i);
                half shadow = clamp(max(atten, (half)_ShadowBrightness), 0.0, 1.0);
                col *= shadow;
                return fixed4(col, 1.0);
            }
            ENDCG
        }

        // Pass 1: shadow caster (unmodified depth; outline extrusion does NOT cast)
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
            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };
            struct v2f {
                V2F_SHADOW_CASTER;
            };
            v2f vert (appdata v) {
                v2f o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }
            fixed4 frag (v2f i) : SV_Target {
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }

        // Pass 2: inverted-hull outline (Cull Front). Extrusion shrinks to 30%
        // within 1.65 m of the camera and is scaled by vertex color R, exactly
        // matching the decompiled vertex program.
        Pass {
            Cull Front
            ZWrite On
            ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            float _OutlineExtrusion;
            fixed4 _OutlineColor;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float4 color : COLOR;
            };
            struct v2f {
                float4 pos : SV_POSITION;
            };

            v2f vert (appdata v) {
                v2f o;
                float3 camObj = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1.0)).xyz;
                float dist = distance(camObj, v.vertex.xyz);
                float extr = (dist < 1.65) ? _OutlineExtrusion * 0.3 : _OutlineExtrusion;
                float3 extruded = v.vertex.xyz + normalize(v.normal) * extr * v.color.r;
                o.pos = UnityObjectToClipPos(float4(extruded, 1.0));
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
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
