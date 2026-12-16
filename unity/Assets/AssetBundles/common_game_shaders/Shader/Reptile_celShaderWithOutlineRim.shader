// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Source math reverse-engineered from exports/shaders-ref/Reptile_celShaderWithOutlineRim/.
// Base pass uses a FRESNEL-style ramp lookup: ramp(dot(worldNormal, viewDir)
// + _CellShadeTendency) — the decompiled vertex program passes the view vector
// (camera minus world pos) as TEXCOORD1, and the fragment normalizes it.
// Render states and ALL property names/defaults preserved.
//
// B2 (2026-12-09) perf pass — ZERO visual change: `ApplyHueShift` and the
// ramp/albedo/_LightColor0/_Color maths run in half/fixed. The view direction
// and world normal stay float and are normalised per pixel (the rim band is a
// geometric quantity); only the dot result and the colour chain narrow.
Shader "Reptile/celShaderWithOutlineRim" {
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

        // Pass 0: rim-lit cel base (matches decompiled frag: NO shadowmap sample)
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
            // Verified: this pass uses NO AutoLight.cginc symbol (no
            // LIGHT_ATTENUATION / SHADOW_ATTENUATION / LIGHTING_COORDS /
            // TRANSFER_VERTEX_TO_FRAGMENT), never samples a lightmap, a baked
            // shadowmask or _ShadowMapTexture, and reads only the always-bound
            // forward-base globals (_WorldSpaceLightPos0 is unused here too — the
            // ramp is driven by the fresnel term — and _LightColor0 comes from
            // Lighting.cginc). Matches the GT note in the header: the decompiled
            // fragment has NO shadowmap sample. Every fwdbase variant was an
            // identical clone of the base program.
            #include "UnityCG.cginc"
            #include "Lighting.cginc"

            sampler2D _MainTex;
            sampler2D _RampTex;
            fixed4 _Color;
            fixed3 _HueShift;
            float _CellShadeTendency;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 worldNormal : TEXCOORD1;
                float3 viewDir : TEXCOORD2;
            };

            v2f vert (appdata v) {
                v2f o;
                float4 wp = mul(unity_ObjectToWorld, v.vertex);
                o.pos = mul(UNITY_MATRIX_VP, wp);
                o.uv = v.uv;
                o.worldNormal = UnityObjectToWorldNormal(v.normal);
                o.viewDir = _WorldSpaceCameraPos - wp.xyz;
                return o;
            }

            half3 ApplyHueShift (half3 c, half3 h) {
                c = h.xxx * (c.yzx - c) + c;
                c = h.yyy * (c.yzx - c) + c;
                c = h.zzz * (c.zyx - c) + c;
                return c;
            }

            fixed4 frag (v2f i) : SV_Target {
                half3 albedo = (half3)tex2D(_MainTex, i.uv).rgb;
                albedo = ApplyHueShift(albedo, (half3)_HueShift);
                albedo *= (half3)_LightColor0.rgb;
                half rim = (half)dot(normalize(i.worldNormal), normalize(i.viewDir));
                half3 ramp = (half3)tex2D(_RampTex, float2(saturate(rim + (half)_CellShadeTendency), 0.5)).rgb;
                return fixed4(ramp * albedo * (half3)_Color.rgb, 1.0);
            }
            ENDCG
        }

        // Pass 1: shadow caster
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

        // Pass 2: inverted-hull outline (same distance-based extrusion as siblings)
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
// 2026-12-14 opt-w2: G1 dropped the unused multi_compile_fwdbase variant cross product
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
