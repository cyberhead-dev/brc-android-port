// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Screen-space procedural swirl (UI graffiti walls). Near-verbatim port of
// exports/shaders-ref/Unlit_SwirlShader/programs.glsl:
//   18-iteration domain warp over pixel coordinates, cosine phase -> palette
//   lookup in _ColorTex at (wrappedPhase, _PaletteIndex), alpha from _MainTex.
// Uses VPOS pixel coordinates (GLES3-safe, no framebuffer fetch).
//
// B2 (2026-12-09) perf pass — ZERO visual change: every `_Time`-only term
// (`t = frac(_Time.x*0.244)*6.28`) plus the `_ScreenParams`/`_Scalar5`/
// `_Scalar6`/`_LineRotation` uniforms are evaluated ONCE in the vertex shader
// and passed down, instead of being recomputed in every fragment (the 18-tap
// warp loop body stays untouched, and `unit_`/`amp`/`lr` are frame constants
// so interpolation returns the same value).
Shader "Unlit/SwirlShader" {
    Properties {
        [PerRendererData] _MainTex ("Sprite Texture", 2D) = "white" {}
        [Header(Colors)] _ColorTex ("Color Ramp", 2D) = "white" {}
        _PaletteIndex ("Palette Offset", Range(0, 1)) = 0.0
        _ColorOffset ("Color Offset", Float) = 0.0
        [Header(UV)] _LineRotation ("Line Rotation", Range(0, 1)) = 0.5
        [Header(Distortion)] _Scalar5 ("Stretch Along Distortion", Float) = 0.01
        _Scalar6 ("Scale", Float) = 0.01
    }
    SubShader {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        LOD 200

        Pass {
            Cull Back
            ZWrite Off
            ZTest LEqual
            Blend SrcAlpha OneMinusSrcAlpha
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            sampler2D _ColorTex;
            float _PaletteIndex;
            float _ColorOffset;
            float _LineRotation;
            float _Scalar5;
            float _Scalar6;

            struct appdata {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                // Frame-constant warp uniforms: x = unit_, y = t,
                // z = amp.x, w = amp.y (B2: hoisted out of frag).
                float4 warp : TEXCOORD1;
                // x,y = lr (hoisted UV-rotation basis, B2).
                float2 lr : TEXCOORD2;
            };
            // Pixel-shader input subset (no SV_POSITION): declaring VPOS
            // alongside a passthrough SV_POSITION is rejected by the D3D11
            // compiler ("duplicate system value semantic"). Linking is by
            // semantic, so this subset binds fine on D3D11/GLES3/Vulkan.
            struct fin {
                float2 uv : TEXCOORD0;
                float4 warp : TEXCOORD1;
                float2 lr : TEXCOORD2;
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                // B2: all of this depends only on material/screen uniforms.
                float unit_ = _ScreenParams.x / _Scalar6;
                unit_ = max(_ScreenParams.y * 0.005, unit_);
                o.warp = float4(unit_, frac(_Time.x * 0.244) * 6.28,
                    11.08 / _Scalar5, 18.3 / _Scalar5);
                o.lr = _LineRotation * float2(1.0, -1.0) + float2(0.0, 1.0);
                return o;
            }

            fixed4 frag (fin i, UNITY_VPOS_TYPE fragCoord : VPOS) : SV_Target {
                // Pixel-space domain (matches gl_FragCoord usage in the decompile).
                float2 fuv = fragCoord.xy / i.warp.x;
                float t = i.warp.y;
                float2 amp = i.warp.zw;

                float2 p = fuv;
                for (int k = 1; k < 19; k++) {
                    float fk = (float)k;
                    float sx = sin(fk * 3.0 * p.y + t);
                    float cy = cos(fk * 3.0 * p.x + t);
                    float nx = amp.x * sx + p.x;
                    float ny = amp.y * cy + p.y;
                    p = fk * 4.0 + float2(nx, ny);
                }
                float2 lr = i.lr;
                float phase = cos(dot(lr * p, float2(1.0, 1.0))) * 10.97 + _ColorOffset;
                float wrapped = phase >= -phase ? frac(abs(phase)) : -frac(abs(phase));
                // G2 (2026-12-14 opt-w2): only the final palette/alpha fetch narrows
                // to half. The palette lookup is an LDR ramp (8-bit channels are
                // exactly representable in fp16) and the sprite alpha is 8-bit, so
                // this is bit-identical on GLES3/Vulkan. The 18-iteration warp, the
                // cosine phase and the palette wrap coordinate stay float — they
                // decide WHICH texel is sampled and must not lose precision.
                half3 pal = (half3)tex2D(_ColorTex, float2(wrapped, _PaletteIndex)).rgb;
                half alpha = (half)tex2D(_MainTex, i.uv).a;
                return fixed4(pal, alpha);
            }
            ENDCG
        }
    }
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-14 opt-w2: G2 half final palette + alpha fetch
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
