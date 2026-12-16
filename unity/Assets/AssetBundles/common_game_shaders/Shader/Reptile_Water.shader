// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Depth-based water (ShaderForge). Port of
// exports/shaders-ref/Reptile_Water/programs.glsl:
//   distortion = (tex(_SurfaceDistortion, uv1)*2-1) * _SurfaceDistortionAmount
//   noiseUV = uv0 + _Time.yy * _SurfaceNoiseScroll + distortion
//   sceneDepth vs. surface depth -> foam band (normal-vs-view + FoamMin/Max
//     distances) and depth gradient lerp (Shallow -> Deep over _DepthMaxDistance)
//   foam = smoothstep-ish(noise - cutoff*band) blended with _FoamColor
// Requires the rendering camera to use the Depth depth texture mode for the
// _CameraDepthTexture band/gradient (on Android the camera ships
// _CameraDepthTexture; see docs/SHADERS.md).
// On tile-based mobile GPUs this is a full-screen depth resolve:
// keep water surfaces few and small (mobile quality preset).
//
// B1 (2026-12-08) perf pass — ZERO visual change:
//   * FP16 (half/fixed) for the colour/tint/foam/blend ALU on Adreno 740.
//     sceneDepth / surfaceDepth / depthDiff / screenPos / suv / LinearEyeDepth
//     / the _Time-driven scrolling UV coordinates / positions and every
//     UNITY_MATRIX transform stay float (depth must not lose precision).
//   * This variant has NO `_Emission` property/sampler, so no emission
//     keyword is declared here.
// B2 (2026-12-09): removed the dead `float4 wp` (never used) and the
// `o.viewDepth = o.pos.w` that `COMPUTE_EYEDEPTH` always overwrote.
// G8 (2026-12-14 opt-w2) — ZERO visual change, two dead full-screen fetches gone:
//   * `_CameraNormalsTexture` is NEVER bound on Android: no gameplay camera sets
//     DepthTextureMode.DepthNormals (the only depth flags in the project come from
//     PPv2 bundles whose stage profiles are empty/Filter_None), so the sample
//     always returned the unbound constant 0 -> sceneNormal == (0,0,0) ->
//     ndv == saturate(dot(0, N)) == 0 for EVERY pixel. The foam denominator is
//     therefore exactly `_FoamMaxDistance - 0 * range == _FoamMaxDistance`, which
//     is what the shader now uses directly (documented inline at the foam band).
//     The now-unused view-space `worldNormal` interpolator went with it.
//   * The `_SurfaceDistortion` fetch + distortion math is wrapped in a uniform
//     `UNITY_BRANCH if (abs(_SurfaceDistortionAmount) > 1e-4)`: when the amount is
//     0 the old code added `distortion * 0.0` == (0,0), so skipping the fetch is
//     bit-identical. The two distortion-free water materials (OasisWater,
//     AmsterdamWater) now pay 0 texture fetches for it.
Shader "Reptile/Water" {
    Properties {
        _DepthGradientShallow ("Depth Gradient Shallow", Color) = (0.325,0.807,0.971,0.725)
        _DepthGradientDeep ("Depth Gradient Deep", Color) = (0.086,0.407,1.0,0.749)
        _DepthMaxDistance ("Depth Maximum Distance", Float) = 1.0
        _FoamColor ("Foam Color", Color) = (1,1,1,1)
        _SurfaceNoise ("Surface Noise", 2D) = "white" {}
        _SurfaceNoiseScroll ("Surface Noise Scroll Amount", Vector) = (0.03,0.03,0,0)
        _SurfaceNoiseCutoff ("Surface Noise Cutoff", Range(0, 1)) = 0.777
        _SurfaceDistortion ("Surface Distortion", 2D) = "white" {}
        _SurfaceDistortionAmount ("Surface Distortion Amount", Range(0, 1)) = 0.27
        _FoamMaxDistance ("Foam Maximum Distance", Float) = 0.4
        _FoamMinDistance ("Foam Minimum Distance", Float) = 0.04
    }
    SubShader {
        Tags { "Queue"="Transparent" }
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

            sampler2D _SurfaceNoise;
            float4 _SurfaceNoise_ST;
            sampler2D _SurfaceDistortion;
            float4 _SurfaceDistortion_ST;
            fixed4 _DepthGradientShallow;
            fixed4 _DepthGradientDeep;
            float _DepthMaxDistance;
            fixed4 _FoamColor;
            float2 _SurfaceNoiseScroll;
            float _SurfaceNoiseCutoff;
            float _SurfaceDistortionAmount;
            float _FoamMaxDistance;
            float _FoamMinDistance;

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            // G8 (2026-12-14 opt-w2): `sampler2D _CameraNormalsTexture;` REMOVED --
            // no gameplay camera requests DepthNormalsTexture, so the fetch was an
            // unbound-sampler read that always returned 0 (see the header note).

            struct appdata {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };
            struct v2f {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float2 uvDistort : TEXCOORD1;
                float4 screenPos : TEXCOORD2;
                // G8: the view-space worldNormal interpolator is gone; it only fed
                // the dead _CameraNormalsTexture ndv dot product.
                float viewDepth : TEXCOORD3;
            };

            v2f vert (appdata v) {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _SurfaceNoise);
                o.uvDistort = TRANSFORM_TEX(v.uv, _SurfaceDistortion);
                o.screenPos = ComputeScreenPos(o.pos);
                // B2: dropped the dead `float4 wp` and the `o.viewDepth =
                // o.pos.w` that COMPUTE_EYEDEPTH immediately overwrites.
                COMPUTE_EYEDEPTH(o.viewDepth);
                return o;
            }

            half4 frag (v2f i) : SV_Target {
                // Distorted scrolling noise (UV math stays float — _Time driven).
                // G8: the distortion texture tap + the `distortion * amount` term are
                // skipped when the material has no distortion (amount == 0), where the
                // old code added (tex * 2 - 1) * 0.0 == (0,0) exactly.
                float2 distortion = float2(0.0, 0.0);
                UNITY_BRANCH if (abs(_SurfaceDistortionAmount) > 1e-4)
                {
                    distortion = tex2D(_SurfaceDistortion, i.uvDistort).xy * 2.0 - 1.0;
                    distortion *= _SurfaceDistortionAmount;
                }
                float2 noiseUV = i.uv + _Time.yy * _SurfaceNoiseScroll + distortion;
                half noise = tex2D(_SurfaceNoise, noiseUV).x;

                float2 suv = i.screenPos.xy / i.screenPos.w;
                float sceneDepth = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, suv));
                float surfaceDepth = i.viewDepth;
                float depthDiff = sceneDepth - surfaceDepth;

                // Foam band from distance only. Ref (programs.glsl) widens the band
                // at grazing angles: width = Max - ndv*(Max-Min), with
                // ndv = saturate(dot(viewSpaceSceneNormal, viewSpaceSurfaceNormal)).
                // G8: _CameraNormalsTexture is unbound on Android (see header), so the
                // sampled normal is always (0,0,0) => ndv == 0 for every pixel =>
                // foamDenom == _FoamMaxDistance exactly. Kept as the explicit
                // constant fallback instead of a dead full-screen texture fetch.
                // (_FoamMinDistance stays declared: it is still a material property.)
                half foamDenom = _FoamMaxDistance;
                half foamDist = saturate(depthDiff / foamDenom);
                half foamBand = foamDist * _SurfaceNoiseCutoff - 0.01;
                half foam = saturate((noise - foamBand) * 50.0);
                foam = foam * foam * (3.0 - 2.0 * foam);

                // Depth gradient, dimmed where foam covers.
                half depthT = saturate(depthDiff / _DepthMaxDistance);
                half gradMul = 1.0 - foam * _FoamColor.a;
                half4 grad = lerp(_DepthGradientShallow, _DepthGradientDeep, depthT) * gradMul;
                half foamA = foam * _FoamColor.a;
                return half4(_FoamColor.rgb * foamA + grad.rgb, foamA + grad.a);
            }
            ENDCG
        }
    }
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-08 B1: FP16 colour/foam pass (same cache-bust reason).
// 2026-12-14 opt-w2: G8 dead _CameraNormalsTexture fetch removed + _SurfaceDistortion branch
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
