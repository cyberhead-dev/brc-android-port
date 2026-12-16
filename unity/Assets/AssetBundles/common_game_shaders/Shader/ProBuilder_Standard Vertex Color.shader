// Re-authored for Android (OpenGL ES 3.0+ / Vulkan), Unity 2021.3.27f1 Built-in RP.
// ProBuilder build-preview material shader: Standard PBR tinted by vertex
// color (ProBuilder bakes AO/selection tints into COLOR). Package-free
// replacement for the AssetRipper dummy so preview meshes render on device.
//
// B2 (2026-12-09): `exclude_path:deferred exclude_path:prepass nometa
// noforwardadd` — Android runs Built-in Forward only and every stage point
// light is NotImportant, so those variants were dead weight in the bundle.
Shader "ProBuilder/Standard Vertex Color" {
    Properties {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo (RGB)", 2D) = "white" {}
        _Glossiness ("Smoothness", Range(0, 1)) = 0.5
        _Metallic ("Metallic", Range(0, 1)) = 0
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
        fixed4 _Color;
        half _Glossiness;
        half _Metallic;

        struct Input {
            float2 uv_MainTex;
            float4 color : COLOR;
        };

        void surf (Input IN, inout SurfaceOutputStandard o) {
            fixed4 tex = tex2D(_MainTex, IN.uv_MainTex);
            o.Albedo = tex.rgb * _Color.rgb * IN.color.rgb;
            o.Alpha = tex.a * _Color.a * IN.color.a;
            o.Metallic = _Metallic;
            o.Smoothness = _Glossiness;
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
