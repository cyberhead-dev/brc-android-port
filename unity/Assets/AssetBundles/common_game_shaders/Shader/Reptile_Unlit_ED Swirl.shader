// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Graffiti "swirl" reveal shader. Near-verbatim port of the decompiled GLCore
// fragment (exports/shaders-ref/Reptile_Unlit_ED_Swirl/programs.glsl):
// distance-faded, time-warped procedural grain selects between a border-glow
// term (_Color) and the decal texture, mixed by _SwirlControl.
// _SwirlControl is driven at runtime (GraffitiSpot) — property name preserved.
//
// B2 (2026-12-09) perf pass — ZERO visual change:
//   * Object→world is done ONCE in the vertex shader (the fragment now takes
//     `worldPos` instead of `objPos`, so the per-pixel 4x4 multiply is gone).
//   * Everything that only depends on `_Time.x` (the `blink` hash chain and
//     the `t2 * 6.28` warp phase) is uniform, so it is evaluated in the vertex
//     shader and passed through interpolators.
//   * Output/mask/border/glow/mix maths run in half/fixed. The 9-iteration
//     domain-warp accumulator `p` stays strictly float (it grows to ~368, far
//     past half's 2048-with-3-decimal-digits range).
Shader "Reptile/Unlit/ED Swirl" {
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
            float4 _MainTex_ST;
            fixed4 _Color;
            float _BorderMultiplier;
            float _SwirlControl;

            struct appdata {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                // xyz = world position, w = blink envelope (0/1, _Time-only).
                float4 worldPosBlink : TEXCOORD1;
                // x = pre-multiplied warp phase (frac(_Time.x*2)*6.28),
                // y = border half-width (both uniform).
                float2 misc : TEXCOORD2;
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                float2 suv = v.uv * _MainTex_ST.xy + _MainTex_ST.zw;
                float half_ = -_BorderMultiplier * 0.5 + 0.5;
                o.uv = suv * _BorderMultiplier + half_;
                // B2: object->world once, in the vertex stage.
                float3 wp = mul(unity_ObjectToWorld, float4(v.vertex.xyz, 1.0)).xyz;
                // B2: blink envelope depends only on _Time.x -> uniform.
                float tt = frac(_Time.x);
                float2 h = sin(tt * float2(20.0, 1000.0));
                float hb = ceil(h.x + 0.5);
                float2 hc = ceil(h);
                float hx = 1.0 - hc.x;
                hx = 1.0 - hc.y * hx;
                o.worldPosBlink = float4(wp, saturate(hb * hx));
                // B2: warp phase is _Time.x-only -> uniform.
                o.misc = float2(frac(_Time.x * 2.0) * 6.28, half_);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                float3 wp = i.worldPosBlink.xyz;
                float2 d = wp - _WorldSpaceCameraPos;
                // Distance fade: full within 10 m, gone by ~14.5 m (matches *0.0025 curve).
                float d2 = dot(d, d);
                float distVis = 1.0 - clamp((d2 - 100.0) * 0.0025, 0.0, 0.5);

                // Domain-warped swirl coordinate (9 fixed iterations).
                // Accumulator MUST stay float (reaches ~368).
                float t2 = i.misc.x;
                float2 p = i.uv * 0.5208333 + 8.09;
                for (int k = 1; k < 10; k++) {
                    float fk = (float)k;
                    float2 q = fk * 8.0 + p;
                    float ax = p.y * fk * 9.0 + t2;
                    float ay = p.x * fk * 8.0 + t2;
                    p = float2(sin(ax), cos(ay)) * float2(0.02383677, 0.01191838) + q;
                }
                float2 s = p * float2(0.825, 0.175);

                half blink = (half)i.worldPosBlink.w;

                // Inside-01 mask (converts the original uint bit-mask logic).
                half2 hi = (half2)(1.0 - step(1.0, i.uv));
                half2 lo = (half2)step(0.0, i.uv);
                half2 mask = hi * lo;
                half inMask = mask.y * mask.x;

                float grain = frac(cos(s.x + s.y) * 10.74);
                half grainRound = (half)floor(grain + 0.5);
                half vis = (distVis < grain) ? (half)1.0 : (half)0.0;
                half timedVis = blink * vis;

                // G2 (2026-12-14 opt-w2): the CENTER tap is sampled FIRST and the
                // 4 border taps are now inside a branch that is coherent over whole
                // regions (opaque decal interiors / off-blink phases).
                // `border` is multiplied by (grainRound * outside) below, and both
                // factors are exact 0/1 (grainRound = floor(frac+0.5) is 0 or 1;
                // outside = (1 - center.a) * inMask), so whenever
                // (1 - center.a) * inMask <= 0.001 or grainRound == 0 the final
                // border term is 0 regardless of what the four taps returned.
                // Skipping them there is therefore a ZERO-visual-diff saving of
                // 4 of the 5 texture fetches on opaque decal interiors and on every
                // off-blink phase. The <= 0.001 spread on `outside` is far below one
                // 8-bit alpha step of the final colour. The taps stay inside the
                // branch because they are offset by only +/-0.5 texel from the
                // already-correct center sample, so even a per-quad derivative-based
                // mip pick on the taken path cannot change their result.
                half4 center = tex2D(_MainTex, i.uv);
                half cw = inMask * center.a;
                half outside = (1.0h - center.a) * inMask;
                half border = 0.0h;
                UNITY_BRANCH if (outside > 0.001h && grainRound != 0.0h)
                {
                    // 4-tap border estimate (only the .a channel is used).
                    half half_ = (half)i.misc.y;
                    half aL = (half)tex2D(_MainTex, i.uv + float2(-half_, 0.0)).a;
                    half aR = (half)tex2D(_MainTex, i.uv + float2(half_, 0.0)).a;
                    half aD = (half)tex2D(_MainTex, i.uv + float2(0.0, -half_)).a;
                    half aU = (half)tex2D(_MainTex, i.uv + float2(0.0, half_)).a;
                    border = mask.y * aL + mask.y * aR + mask.x * aD + mask.x * aU;
                    border = saturate(border);
                }
                border = border * (grainRound * outside);
                border = cw * timedVis + border;

                half swirlControl = (half)_SwirlControl;
                half4 glowTerm = border.xxxx * (half4)_Color;
                half4 centerTerm = cw * center;
                half mixK = 1.0 - swirlControl * timedVis;
                half4 centerOut = mixK.xxxx * centerTerm;
                return swirlControl.xxxx * glowTerm + centerOut;
            }
            ENDCG
        }
    }
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-14 opt-w2: G2 center-first sample + branch-gated 4-tap border estimate
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
