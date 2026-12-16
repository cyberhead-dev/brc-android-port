// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// EasyDecal standard decal (graffiti layers): Standard PBR surface with
// cutout. Ref ground truth (programs.glsl):
//   albedo rgb = tex * _Color * vertexColor.rgb * _Color (double _Color,
//     ShaderForge node wiring — output-neutral at shipped _Color=white),
//   alpha/cutoff = tex.a * _Color.a * vertexColor.a - _Cutoff,
//   metallicMap sampled at _MainTex_ST coords, bump+occlusion at _BumpMap_ST.
// As a Surface shader, FORWARDBASE/FORWARDADD/DEFERRED variants compile
// cleanly for GLES3/Vulkan (#pragma target 3.0; alphatest keeps overdraw low).
//
// B2 (2026-12-09): `exclude_path:deferred exclude_path:prepass nometa
// noforwardadd` — Android runs Built-in Forward only and every stage point
// light is NotImportant (baked into the lightmap/shadowmask), so those
// variants were dead weight in the bundle.
Shader "Easy Decal/ED Standard (Metallic, Vertex Alpha, Cutoff)" {
    Properties {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo (RGB)", 2D) = "white" {}
        _MetallicMap ("Metallic (R) Smoothness (A)", 2D) = "white" {}
        _BumpMap ("Normalmap", 2D) = "bump" {}
        _Occlusion ("Ambient Occlusion (R)", 2D) = "white" {}
        _Metallic ("Metallic Multiplier", Range(0, 1)) = 1.0
        _Smoothness ("Smoothness Multiplier", Range(0, 1)) = 1.0
        _Cutoff ("Cutoff", Range(0.01, 1)) = 0.1
    }
    SubShader {
        Tags { "FORCENOSHADOWCASTING"="true" "Queue"="AlphaTest" "RenderType"="TransparentCutout" }
        LOD 200
        Offset -1, -1

        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows alphatest:_Cutoff exclude_path:deferred exclude_path:prepass nometa noforwardadd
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
        sampler2D _MetallicMap;
        sampler2D _BumpMap;
        sampler2D _Occlusion;
        fixed4 _Color;
        half _Metallic;
        half _Smoothness;
        // NOTE: no `half _Cutoff` declaration here — `alphatest:_Cutoff`
        // above auto-generates the cutoff uniform; redeclaring it fails
        // compilation ("redefinition of '_Cutoff'").

        struct Input {
            float2 uv_MainTex;
            float2 uv_MetallicMap;
            float2 uv_BumpMap;
            float2 uv_Occlusion;
            float4 color : COLOR;
        };

        void surf (Input IN, inout SurfaceOutputStandard o) {
            fixed4 tex = tex2D(_MainTex, IN.uv_MainTex);
            o.Albedo = tex.rgb * _Color.rgb * _Color.rgb * IN.color.rgb;
            o.Alpha = tex.a * _Color.a * IN.color.a;
            fixed4 metal = tex2D(_MetallicMap, IN.uv_MainTex);
            o.Metallic = metal.r * _Metallic;
            o.Smoothness = metal.a * _Smoothness;
            o.Normal = UnpackNormal(tex2D(_BumpMap, IN.uv_BumpMap));
            half occ = tex2D(_Occlusion, IN.uv_BumpMap).r;
            o.Occlusion = occ;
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
