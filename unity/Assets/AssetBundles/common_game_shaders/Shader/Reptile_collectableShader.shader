// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Collectable (pickup) shader. Base pass: world-position-driven blink
// (floor(sin(wp.x*0.5 - wp.y + _Time.w*_OutlineExtrusionAnimateSpeed) + 0.06))
// lerps the hue-shifted albedo towards white, then the standard
// NdotL -> _RampTex cel lookup. Outline pass extrudes along the normal with a
// sinusoidally animated width in [_OutlineExtrusionMin, _OutlineExtrusionMax]
// (30% width within 1.65 m of the camera), scaled by vertex color R.
// Source: exports/shaders-ref/Reptile_collectableShader/.
//
// B2 (2026-12-09) perf pass — ZERO visual change: the hue-shift/ramp/albedo/
// shadow chain narrows to half/fixed and `normalize(_WorldSpaceLightPos0.xyz)`
// is dropped (ForwardBase already supplies a unit directional light
// direction). `worldPos` stays float because the blink term feeds a `sin()`
// whose argument reaches hundreds of radians — half would quantise it.
Shader "Reptile/collectableShader" {
    Properties {
        _MainTex ("Texture", 2D) = "white" {}
        [NoScaleOffset] _RampTex ("Ramp", 2D) = "white" {}
        _Color ("Color", Color) = (1,1,1,1)
        _HueShift ("Shift Hue", Color) = (0,0,0,0)
        _ShadowBrightness ("Shadow Brightness", Range(0, 1)) = 0.2
        _CellShadeTendency ("CellShade Tendency", Range(-1, 1)) = 0
        _OutlineExtrusionMin ("Outline Extrusion Min", Float) = 0.01
        _OutlineExtrusionMax ("Outline Extrusion Max", Float) = 0.02
        _OutlineExtrusionAnimateSpeed ("Outline Extrusion Animate Speed", Float) = 1.0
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
            #include "UnityCG.cginc"
            #include "Lighting.cginc"
            #include "AutoLight.cginc"

            sampler2D _MainTex;
            sampler2D _RampTex;
            fixed4 _Color;
            fixed3 _HueShift;
            float _ShadowBrightness;
            float _CellShadeTendency;
            float _OutlineExtrusionAnimateSpeed;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                half3 worldNormal : TEXCOORD1;
                float4 worldPos : TEXCOORD2;
                LIGHTING_COORDS(3,4)
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex);
                TRANSFER_VERTEX_TO_FRAGMENT(o);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                // World-space blink: 0 or 1, lerps albedo towards white.
                // Stays float: the sin() argument is world-scale (hundreds of
                // radians) and half would quantise it visibly.
                float blink = floor(sin(i.worldPos.x * 0.5 - i.worldPos.y
                    + _Time.w * _OutlineExtrusionAnimateSpeed) + 0.06);
                blink = max(blink, 0.0);
                half3 albedo = (half3)tex2D(_MainTex, i.uv).rgb;
                half3 shifted = albedo;
                shifted = (half3)_HueShift.xxx * (shifted.yzx - shifted) + shifted;
                shifted = (half3)_HueShift.yyy * (shifted.yzx - shifted) + shifted;
                shifted = (half3)_HueShift.zzz * (shifted.zyx - shifted) + shifted;
                albedo = (half)blink * (1.0 - shifted) + shifted;
                half3 lightDir = (half3)_WorldSpaceLightPos0.xyz;   // already unit
                half ndl = dot(normalize(i.worldNormal), lightDir) + (half)_CellShadeTendency;
                half3 ramp = (half3)tex2D(_RampTex, float2(saturate(ndl), 0.5)).rgb;
                half3 col = ramp * albedo * (half3)_Color.rgb;
                half atten = (half)LIGHT_ATTENUATION(i);
                col *= clamp(max(atten, (half)_ShadowBrightness), 0.0, 1.0);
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

        Pass {
            Cull Front
            ZWrite On
            ZTest LEqual
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            float _OutlineExtrusionMin;
            float _OutlineExtrusionMax;
            float _OutlineExtrusionAnimateSpeed;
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
                // Animated width: 0.5+0.5*sin pulsing between Min and Max.
                float pulse = sin(_Time.w * _OutlineExtrusionAnimateSpeed) * 0.5 + 0.5;
                float extr = lerp(_OutlineExtrusionMin, _OutlineExtrusionMax, pulse);
                float3 camObj = mul(unity_WorldToObject, float4(_WorldSpaceCameraPos, 1.0)).xyz;
                float dist = distance(camObj, v.vertex.xyz);
                if (dist < 1.65) extr *= 0.3;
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
