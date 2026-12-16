// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// "Empty" graffiti swirl: fully procedural (no texture sampling — only
// _MainTex_TexelSize is read for the edge-ring thickness). Port of
// exports/shaders-ref/Reptile_Unlit_Empty_ED_Swirl/programs.glsl.
// Output = mask * _Color * _SwirlControl.
//
// B2 (2026-12-09) perf pass — ZERO visual change:
//   * Object→world moved into the vertex shader (fragment takes `worldPos`).
//   * The `_Time.x`-only warp phase (`frac(_Time.x * 0.2) * 6.28`) is uniform,
//     so it is evaluated in the vertex shader and passed through the
//     interpolator instead of 18 per-pixel `frac`/`mul` pairs.
//   * Final mask/ring/colour mix narrowed to half; the 9-iteration warp
//     accumulator `p` and the `pow()` ring shaping stay strictly float.
Shader "Reptile/Unlit/Empty ED Swirl" {
    Properties {
        _MainTex ("Texture", 2D) = "white" {}
        _Color ("Swirl Color", Color) = (0.957, 0.827, 0.259, 1.0)
        _BorderMultiplier ("Border Multiplier", Float) = 1.05
        _SwirlControl ("Swirl Control", Float) = 1.0
    }
    SubShader {
        Tags { "IGNOREPROJECTOR"="true" "PreviewType"="Plane" "Queue"="Transparent+1" "RenderType"="Transparent" }
        LOD 200

        Pass {
            Cull Off
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha
            Offset -1, -1
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_TexelSize;
            float4 _MainTex_ST;
            fixed4 _Color;
            float _SwirlControl;

            struct appdata {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                // xyz = world position, w = warp phase (frac(_Time.x*0.2)*6.28).
                float4 worldPosPhase : TEXCOORD1;
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv * _MainTex_ST.xy + _MainTex_ST.zw;
                // B2: object->world and the _Time-only warp phase once, in vert.
                float3 wp = mul(unity_ObjectToWorld, float4(v.vertex.xyz, 1.0)).xyz;
                o.worldPosPhase = float4(wp, frac(_Time.x * 0.2) * 6.28);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                float3 wp = i.worldPosPhase.xyz;
                float2 dv = wp - _WorldSpaceCameraPos;
                float d2 = dot(dv, dv);
                float distFade = clamp((d2 - 100.0) * 0.0025, 0.0, 0.5);

                float t = i.worldPosPhase.w;
                float2 p = i.uv * 0.34246576 + 8.09;
                for (int k = 1; k < 10; k++) {
                    float fk = (float)k;
                    float2 q = fk * 8.0 + p;
                    float ax = p.y * fk * 9.0 + t;
                    float ay = p.x * fk * 8.0 + t;
                    p = float2(sin(ax), cos(ay)) * float2(0.03575515, 0.01191838) + q;
                }
                float2 s = p * float2(0.825, 0.175);
                float grain = frac(cos(s.x + s.y) * 10.74);

                // G2 (2026-12-14 opt-w2): the ring/edge shaping is LEFT IN FLOAT on
                // purpose. `ring = ceil(1 - min(sum, 1))` / `edgeMask = ceil(1 - ...)`
                // are knife-edge binary tests: a 1-ulp difference in the `pow()`
                // results flips the whole mask, so narrowing this chain to half
                // (where the exponent `_MainTex_TexelSize.zw * 0.015` is ~1e-5, i.e.
                // below one fp16 mantissa step) would change pixels. Only the truly
                // redundant work is removed: `abs(centered)` and the per-axis
                // exponent are hoisted (identical inputs to both `pow()` pairs —
                // |a*b| == |a|*b exactly for b > 0, and aa.y >= 0.75 > 0) instead of
                // being recomputed for the edge term.
                float2 e = _MainTex_TexelSize.zw * float2(0.015625, 0.01953125);
                // Texel-scaled edge rings (log2/exp2 power shaping).
                float2 centered = i.uv * 2.0 - 1.0;
                float2 ac = abs(centered);
                float2 ringShape = pow(ac, e);
                float ring = min(ringShape.x + ringShape.y, 1.0);
                ring = ceil(1.0 - ring);

                float2 aa = (1.0 - distFade.xx) + float2(0.0, 0.25);
                float2 edge = pow(ac * aa.yy, e);
                float edgeMask = ceil(1.0 - min(edge.x + edge.y, 1.0));

                float grainRound = floor(grain + 0.5);
                float vis = (distFade < grain) ? 1.0 : 0.0;
                // Ref: mask base is (ring - edgeMask), output carries the
                // ring once: out = m * ring * _Color * _SwirlControl.
                float mBase = ring - edgeMask;
                float m = vis * (1.0 - mBase) + mBase * grainRound;
                // B2: 0/1 masks -> half for the colour mix (exact: 0/1 are
                // representable, and the product m*ring is a 0/1 gate).
                half maskMix = (half)(m * ring);
                half swirlControl = (half)_SwirlControl;
                return maskMix.xxxx * ((half4)_Color * swirlControl);
            }
            ENDCG
        }
    }
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-14 opt-w2: G2 hoisted abs()/exponent for the two pow pairs (pow chain stays float)
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
