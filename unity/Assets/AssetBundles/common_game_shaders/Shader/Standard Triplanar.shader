// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// Triplanar-mapped Standard surface (osaka_assets rock/concrete). World-space
// triplanar sampling of albedo/bump with _MapScale, blended by world normal
// dominance; metallic/glossiness/occlusion multipliers preserved.
// As a Surface shader, FORWARDADD/DEFERRED/SHADOWCASTER variants compile
// cleanly for GLES3/Vulkan (#pragma target 3.0).
//
// B2 (2026-12-09) perf pass — ZERO visual change:
//   * The 3x `pow(abs(wn), 4.0)` triplanar weights (9 scalar `pow()` per
//     pixel, evaluated twice) become a single `n2 = wn*wn; an = n2*n2;
//     an /= sum` computed once in `surf` and passed to `TriplanarSample`.
//     `pow(x,4) == x*x*x*x` exactly for the [-1,1] normal components, and the
//     blend weights are the same normalised triple.
//   * `exclude_path:deferred exclude_path:prepass nometa noforwardadd`:
//     Built-in Forward only on Android, and every stage point light is
//     `NotImportant` (baked into the lightmap/shadowmask), so the ForwardAdd /
//     Deferred / Prepass / Meta variants are dead weight in the bundle.
Shader "Standard Triplanar" {
    Properties {
        _Color ("", Color) = (1,1,1,1)
        _MainTex ("", 2D) = "white" {}
        _Glossiness ("", Range(0, 1)) = 0.5
        _Metallic ("", Range(0, 1)) = 0.0
        _BumpScale ("", Float) = 1.0
        _BumpMap ("", 2D) = "bump" {}
        _OcclusionStrength ("", Range(0, 1)) = 1.0
        _OcclusionMap ("", 2D) = "white" {}
        _MapScale ("", Float) = 1.0
    }
    SubShader {
        Tags { "RenderType"="Opaque" }
        LOD 200

        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows exclude_path:deferred exclude_path:prepass nometa noforwardadd
        #pragma target 3.0
        #pragma skip_variants POINT SPOT POINT_COOKIE DIRECTIONAL_COOKIE DYNAMICLIGHTMAP_ON DIRLIGHTMAP_COMBINED LIGHTMAP_SHADOW_MIXING FOG_LINEAR FOG_EXP FOG_EXP2
        // G1 (2026-12-14 opt-w2): strip the provably-dead multi_compile_fwdbase
        // keyword cross product. KEPT: DIRECTIONAL, SHADOWS_SCREEN, LIGHTMAP_ON,
        // SHADOWS_SHADOWMASK, LOD_FADE_CROSSFADE, INSTANCING_ON, _BRC_EMISSION -- and
        // also VERTEXLIGHT_ON / LIGHTPROBE_SH, because the generated Standard lighting
        // for a surface shader genuinely consumes vertex lights (ForceVertex stage point
        // lights) and probe SH; stripping those WOULD change shading.
        // STRIPPED (already dead in this project): POINT/SPOT/POINT_COOKIE/
        // DIRECTIONAL_COOKIE (noforwardadd -> no ForwardAdd pass exists) and
        // DYNAMICLIGHTMAP_ON / DIRLIGHTMAP_COMBINED / LIGHTMAP_SHADOW_MIXING / FOG_*
        // (GraphicsSettings already strips them; listed so the intent cannot regress).
        // SHADOWS_DEPTH / SHADOWS_CUBE are NOT skipped: the generated ShadowCaster pass
        // uses them (`multi_compile_shadowcaster`).

        sampler2D _MainTex;
        sampler2D _BumpMap;
        sampler2D _OcclusionMap;
        fixed4 _Color;
        half _Glossiness;
        half _Metallic;
        float _BumpScale;
        half _OcclusionStrength;
        float _MapScale;

        struct Input {
            float3 worldPos;
            float3 worldNormal;
            INTERNAL_DATA
        };

        // World-space triplanar sample with normal-dominance blending. The
        // weights are precomputed once by the caller (B2: was 3x pow(wn,4)).
        fixed4 TriplanarSample (sampler2D tex, float3 wp, half3 an) {
            fixed4 cx = tex2D(tex, wp.zy * _MapScale);
            fixed4 cy = tex2D(tex, wp.xz * _MapScale);
            fixed4 cz = tex2D(tex, wp.xy * _MapScale);
            return cx * an.x + cy * an.y + cz * an.z;
        }

        void surf (Input IN, inout SurfaceOutputStandard o) {
            float3 wn = normalize(WorldNormalVector(IN, float3(0.0, 0.0, 1.0)));
            // B2: x^4 == (x*x)^2, so one multiply chain replaces 3 pow() calls.
            half3 n2 = (half3)(wn * wn);
            half3 an = n2 * n2;
            an /= (an.x + an.y + an.z);
            fixed4 albedo = TriplanarSample(_MainTex, IN.worldPos, an) * _Color;
            // Tangent-space normal blend across the three planes (standard
            // triplanar approximation; exact for axis-aligned rock faces).
            float3 tX = UnpackNormal(tex2D(_BumpMap, IN.worldPos.zy * _MapScale));
            float3 tY = UnpackNormal(tex2D(_BumpMap, IN.worldPos.xz * _MapScale));
            float3 tZ = UnpackNormal(tex2D(_BumpMap, IN.worldPos.xy * _MapScale));
            float3 tn = normalize(tX * an.x + tY * an.y + tZ * an.z);
            o.Normal = normalize(lerp(float3(0.0, 0.0, 1.0), tn, _BumpScale));
            o.Albedo = albedo.rgb;
            // Scalar metal/gloss multipliers (this shader has no _MetallicMap
            // or _Smoothness property — earlier revisions referenced them and
            // failed compilation with "undeclared identifier").
            o.Metallic = _Metallic;
            o.Smoothness = _Glossiness;
            half occ = TriplanarSample(_OcclusionMap, IN.worldPos, an).r;
            o.Occlusion = lerp(1.0, occ, _OcclusionStrength);
            o.Alpha = albedo.a;
        }
        ENDCG
    }
}

// 2026-12-07 shadowmask-v2: LIGHTMAP_ON / SHADOWS_SHADOWMASK variants are
// retained by the project's GraphicsSettings custom lightmap stripping
// (Baked Non-Directional + Baked Shadowmask). This comment busts Unity's
// per-source shader build cache so the Android payload recompiles with them.
// 2026-12-14 opt-w2: G1 skip_variants (surface shader; VERTEXLIGHT_ON/LIGHTPROBE_SH kept)
//   (cache-bust: forces Unity to recompile this source instead of
//   reusing the per-source cached payload.)
