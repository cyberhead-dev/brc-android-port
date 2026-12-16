// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// "Dream" swirl (hideout dream sequences). Object-space polar distortion with
// an 18-iteration domain warp, ring/line scaling, twist by object Y, palette
// lookup in _MainTex at (wrappedPhase, _PaletteIndex), bottom black-gradient
// fade and _MovementAlpha-driven alpha. Port of
// exports/shaders-ref/Unlit_DreamSwirlShader/programs.glsl (atan/acos replace
// the original polynomial approximations with identical range behavior).
// _MovementAlpha is driven at runtime (SwirlSkyUpdater) — name preserved.
//
// B2 (2026-12-09) perf pass — ZERO visual change: every `_Time.x`-only term
// (`t`, `tphase`, the rotation/distortion scroll offsets) and the pure uniform
// terms (`amp`, `mult`, the black-gradient alpha factor) are evaluated in the
// vertex shader and passed through two interpolators. The 18-iteration warp
// accumulator `p`, the polar normalisation and the palette wrap stay float.
Shader "Unlit/DreamSwirlShader" {
    Properties {
        [Header(Colors)] _MainTex ("Color Ramp", 2D) = "white" {}
        _PaletteIndex ("Palette Offset", Range(0, 1)) = 0.0
        _ColorOffset ("Color Offset", Float) = 0.0
        [Header(UV)] [Toggle] _Rings ("Rings", Float) = 0.0
        [IntRange] _LineMultiplier ("Line multiplier", Range(1, 10)) = 3.0
        _Twist ("Twist", Float) = 0.0
        _Scalar5 ("Stretch Along Distortion", Range(-5, 5)) = 2.0
        _Scalar6 ("Distortion Scale", Range(0, 5)) = 1.0
        [Header(Animation)] _TimeScalar ("Speed", Range(0, 1)) = 0.5
        _DistortionSpeed ("Distortion Component", Float) = 0.844
        _DistortionFlow ("Distortion Flow", Float) = 1.0
        _RotationSpeed ("Rotation Component", Float) = 2.0
        _ColorRotation ("Color Component", Float) = 1.0
        [Header(Fade)] _BlackGradientApply ("BlackGradientAtBottom", Float) = 0.0
        _MovementAlpha ("MovementAlpha", Float) = 0.0
    }
    SubShader {
        Tags { "Queue"="Transparent-1" "RenderType"="Transparent" }
        LOD 200

        Pass {
            Cull Front
            ZWrite On
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            float _PaletteIndex;
            float _ColorOffset;
            float _Rings;
            float _LineMultiplier;
            float _Twist;
            float _Scalar5;
            float _Scalar6;
            float _TimeScalar;
            float _DistortionSpeed;
            float _DistortionFlow;
            float _RotationSpeed;
            float _ColorRotation;
            float _BlackGradientApply;
            float _MovementAlpha;

            struct appdata {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float3 objNormal : TEXCOORD0;
                float4 objPos : TEXCOORD1;
                // x = t, y = tphase, z = amp, w = black-gradient alpha factor.
                float4 misc0 : TEXCOORD2;
                // x = rotation offset, y = distortion-flow offset,
                // z,w = ring/line multiplier (all B2: hoisted out of frag).
                float4 misc1 : TEXCOORD3;
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.objNormal = v.normal;
                o.objPos = v.vertex;
                // B2: frame-constant terms, evaluated once per vertex.
                float t = _Time.x * _TimeScalar;
                o.misc0 = float4(t,
                    frac(t * _DistortionSpeed) * 6.2831853,
                    _Scalar5 * 0.01108,
                    _BlackGradientApply * _BlackGradientApply - _BlackGradientApply + 1.0);
                o.misc1 = float4((t * _RotationSpeed) * 0.1,
                    (t * _DistortionFlow) * 0.1,
                    (1.0 - _Rings) * _LineMultiplier,
                    _Rings * _LineMultiplier);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target {
                float3 n = normalize(i.objNormal);
                // Polar coords of the object-space normal (atan/acos form of
                // the decompiled polynomial approximations).
                float phi = atan2(n.y, n.x) * 0.15915494 + 0.5;
                float theta = acos(clamp(n.z, -1.0, 1.0)) * 0.31830989 + 0.5;

                float t = i.misc0.x;
                float u = phi + i.misc1.x;
                float v = theta * _Scalar6 + _MainTex_ST.z + i.misc1.y;

                // 18-iteration domain warp.
                float tphase = i.misc0.y;
                float amp = i.misc0.z;
                float ampY = i.objPos.z * _Scalar5 * 0.0183;
                float2 p = float2(u, v);
                for (int k = 1; k < 19; k++) {
                    float fk = (float)k;
                    float sx = sin(fk * 3.0 * p.y + tphase);
                    float cy = cos(fk * 3.0 * p.x + tphase);
                    float nx = amp * sx + p.x;
                    float ny = ampY * cy + p.y;
                    p = fk * 4.0 + float2(nx, ny);
                }

                // Ring/line scaling + twist.
                float2 mult = i.misc1.zw;
                float2 q = p * 6.2831853 * mult + i.objPos.y * _Twist;
                float phase = cos(q.y + q.x) + _ColorOffset;
                float uprime = t * _ColorRotation + phase;
                float wrapped = uprime >= -uprime ? frac(abs(uprime)) : -frac(abs(uprime));

                half4 pal = (half4)tex2D(_MainTex, float2(wrapped, _PaletteIndex));

                // Bottom black-gradient fade (object X < 0 side). Ref composites
                // rgb and alpha with DIFFERENT factors: rgb *= 1-BGA*(1-g),
                // alpha *= BGA*BGA-BGA+1 (g-independent). All shipped mats use
                // BGA=0 (both factors = 1), so this is latent-only.
                // G2 (2026-12-14 opt-w2): the gradient/alpha tail runs in half —
                // `g` is a 0..1 ramp, BGA is a 0/1-typical uniform (the factor is
                // exactly 1.0 at BGA=0 either way), and every palette channel is an
                // 8-bit value that fp16 represents exactly. The `_MovementAlpha`
                // reveal term is the only inexact input: it rounds to <= 5e-4, i.e.
                // <= 0.13 of one 8-bit alpha step (sub-LSB). The domain-warp
                // accumulator, the palette wrap coordinate and the `atan2/acos`
                // polar mapping stay float (narrowing those would shift the pattern).
                half g = saturate((half)i.objPos.x * 10.0h);
                half gf = 1.0h - (half)_BlackGradientApply * (1.0h - g);
                pal.rgb *= gf;
                pal.a *= (half)i.misc0.w;

                // Alpha: trunc-based reveal driven by _MovementAlpha.
                half a = clamp(pal.a + (1.0h - trunc(pal.a)) * (half)_MovementAlpha, 0.0h, 1.0h);
                return fixed4(pal.rgb, a);
            }
            ENDCG
        }
    }
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-14 opt-w2: G2 half palette/black-gradient/alpha tail
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
