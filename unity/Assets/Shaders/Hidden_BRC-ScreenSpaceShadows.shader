// BRC custom screen-space shadow collector for Unity 2021.3.27f1 (Built-in RP).
// Derived from Unity's built-in "Hidden/Internal-ScreenSpaceShadows" source
// (DefaultResourcesExtra/Internal-ScreenSpaceShadows.shader, MIT license, (c) Unity Technologies).
// Pass contract (SubShader/Pass count, Tags, ZTest/ZWrite/Cull, #pragma
// multi_compile_shadowcollector keywords SHADOWS_SPLIT_SPHERES / SHADOWS_SINGLE_CASCADE)
// matches Unity's Hidden/Internal-ScreenSpaceShadows exactly so the C++ engine
// selects the intended pass for Hard / Soft, 1- / 2- / 4-cascade StableFit / CloseFit
// on both Vulkan SPIR-V and OpenGL ES 3.
//
// ONE targeted quality upgrade vs stock: both Soft (PCF_SOFT) passes sample with
// BRCSampleShadowmap_PCF9TapCentered -- a C1-continuous centered 3x3 kernel of 9
// hardware bilinear (2x2) comparison taps anchored directly on coord.xy (NO
// floor()/tent-center snapping; fully deterministic, zero speckle/noise/shimmer).
// Adjacent taps are BRC_SOFT_RADIUS (1.25) texels apart, so the 2x2 hardware
// bilinear footprints overlap continuously: zero dead gaps, zero texel-wrap
// discontinuities, and a smooth ~3.5-4 texel penumbra at the same 9-tap cost.
//
// Kernel math note (2026-12-14): the previous widened 5x5 tent kept an unscaled
// floor(tentCenter + 0.5) snap lattice while scaling the fetch offsets by 1.35x,
// so every shadowmap texel boundary produced a -0.35-texel backward jump in all
// 9 taps (a periodic sawtooth along diagonal shadow edges, amplified by the cel
// smoothstep in the Ambient shaders). The centered kernel has no snap: every tap
// position is a continuous function of coord.xy anchored on the receiver's own
// shadow coordinate. coord.xy, stepUV and coord.z stay float so a 4096x4096
// shadowmap keeps sub-texel precision; only the separable tent weights live in
// half (corners 1/16, edges 2/16, center 4/16 -> sum == 1.0 exactly).
//
// Depth safety: world/shadow-coordinate reconstruction (computeCameraSpacePosFromDepth*,
// getShadowCoord with its warp-coherent one-hot cascade selection) and the
// UNITY_SAMPLE_SHADOW comparison sampler are stock Unity conventions, so Vulkan
// (1.0 near / 0.0 far) and OpenGL ES 3 (0.0 near / 1.0 far) depth handling is
// identical to the built-in collector -- no depth-inversion or acne risk.
// SHADOWS_NATIVE and non-native (PCF3x3NoHardwareSupport) fallbacks behave as stock.
// Output formula preserved: lerp(_LightShadowData.x, 1.0, shadow).
//
// ---------------------------------------------------------------------------
// Pass 7 / P7-03: two zero-visual-diff GPU optimizations (this file only).
// ---------------------------------------------------------------------------
// 1) Sky/far-plane early-out (both frag_hard and frag_pcfSoft). The camera depth is
//    sampled ONCE in the fragment shader and fed to the world reconstruction, so
//    the old in-helper SAMPLE_DEPTH_TEXTURE is gone. Reversed-Z APIs (Vulkan/D3D
//    style: near = 1, far = 0 -> UNITY_REVERSED_Z) test "<= 0.0", GL-style APIs
//    (GLES3: near = 0, far = 1) test ">= 1.0".
//    WHY IT IS PIXEL-IDENTICAL: a sky fragment previously reconstructed the far-plane
//    world position, got cascadeWeights == (0,0,0,0), so getShadowCoord() collapsed to
//    xyz = (0,0,0) with z = 1.0 under UNITY_REVERSED_Z (the old `noCascadeWeights`
//    fix in getShadowCoord) or z = 0.0 on GL. SHADOWS_NATIVE is defined on every
//    platform except GLES2.0 (HLSLSupport.cginc:363), so both cases are a hardware
//    SampleCmpLevelZero where the reference depth sits on the "always passes" end of
//    the compare (reversed-Z ref 1.0 >= any stored depth, GL ref 0.0 <= any stored
//    depth). Every one of the 9 PCF taps therefore returned 1.0, their weights sum to
//    exactly 1.0, and frag then applied lerp(_LightShadowData.r, 1.0, 1.0) == 1.0.
//    Returning that constant skips the cascade transform plus the shadowmap fetches
//    with zero change to the collected shadow value (1.0 == fully lit).
//    The STEREO_CUBEMAP_RENDER_ON branch (editor ODS/360 capture, which reads world
//    positions from _ODSWorldTexture and never sampled depth) is left byte-identical
//    to stock, so the early-out is compiled only into the depth-reconstructing path.
// 2) Beyond-shadowDistance early-out (both frag functions, before GET_SHADOW_COORDINATES).
//    dot(cascadeWeights, 1) == 0 means no cascade covers the fragment, which produced
//    exactly the same (0,0,0)+(1.0 or 0.0) always-passing comparison described above,
//    hence the same 1.0 -- but only after the shadow coordinate transform and 9 PCF
//    taps. Guarded with !SHADOWS_SINGLE_CASCADE because getShadowCoord_SingleCascade()
//    does not use cascade weights at all (it always samples cascade 0 with z = 0).
//    The seam is untouched: adjacent cascades legitimately overlap (sum == 2), and the
//    test is `dot < 0.5`, i.e. only the "no cascade at all" case early-outs.
//
// ---------------------------------------------------------------------------
// Shadow pipeline fixes (2026-12-14, this file only)
// ---------------------------------------------------------------------------
// 3) BRCSampleShadowmap_PCF9TapCentered replaces the old snapped 5x5 tent (and its
//    now-removed triangle-filter weight helper). Centered C1-continuous 9-tap
//    kernel, see the header note above. The 9-tap footprint, the UNITY_SAMPLE_SHADOW
//    comparison sampler and the lerp(_LightShadowData.x, 1.0, shadow) output are
//    unchanged.
// 4) getShadowCoord() selects the single active cascade matrix with warp-coherent
//    UNITY_BRANCH instead of always doing 4x mul(unity_WorldToShadow[0..3], wpos):
//    cascadeWeights is strictly one-hot (both callers early-out when dot < 0.5 under
//    !SHADOWS_SINGLE_CASCADE, and SHADOWS_SINGLE_CASCADE calls
//    getShadowCoord_SingleCascade), so the old 4-way weighted sum was only ever
//    multiplying three zero matrices. No dynamic array indexing -> 100% GLES3 +
//    Vulkan SPIR-V legal.
// 5) Sphere-based cascade blending for SHADOWS_SPLIT_SPHERES (StableFit) in
//    frag_pcfSoft. Fragments in the outer ~10% of the active split-sphere radius
//    (ratioSq 0.81 -> 1.0) blend the next cascade's 9-tap shadow in over a
//    UNITY_BRANCH (only the thin ring pays the second kernel). A cascade only
//    blends when the next sphere exists (unity_ShadowSplitSqRadii[k+1] > 0): on
//    2-cascade Medium/Custom tiers radii 2/3 are 0, so cascade 1 never blends into
//    a non-existent cascade 2. Cascade 3 is last and never blends.
// 6) Perspective fast path in computeCameraSpacePosFromDepthAndVSInfo: when
//    unity_OrthoParams.w < 0.5 (every gameplay camera) return i.ray *
//    Linear01Depth(zdepth) directly, skipping the ortho UNITY_REVERSED_Z flip and
//    two lerps; the orthographic branch is unchanged for ortho cameras.
// The pass/subshader contract and the lerp(_LightShadowData.x, 1.0, shadow) output
// are all unchanged.
//
// ---------------------------------------------------------------------------
// Wave 2 / Stream 3 — G5 shadow-collector cleanup (2026-12-14, this file only)
// ---------------------------------------------------------------------------
// 7) v2f drops `orthoPosNear` / `orthoPosFar` (2 x float3 = 6 interpolated floats
//    per 1080p pixel) and vert() drops their two `mul(unity_CameraInvProjection,
//    ...)` matrix multiplies plus the `clipPos.y *= _ProjectionParams.x` flip that
//    existed only to build them (o.pos and o.uv.zw are computed BEFORE that flip,
//    so neither changes). The perspective fast path never read them.
// 8) computeCameraSpacePosFromDepthAndVSInfo's rare orthographic fallback now
//    returns computeCameraSpacePosFromDepthAndInvProjMat(i, zdepth) -- the exact
//    helper the two *_FORCE_INV_PROJECTION_IN_PS passes already use, declared
//    ABOVE it in this CGINCLUDE. It reconstructs from i.uv.zw (already computed)
//    and applies its own UNITY_REVERSED_Z flip, so ortho cameras stay correct;
//    NO gameplay camera takes this branch (unity_OrthoParams.w == 0).
// 9) getCascadeWeightsAndBlend_splitSpheres gains a uniform UNITY_BRANCH
//    (unity_ShadowSplitSqRadii.z <= 0.0) fast path for 2-cascade tiers
//    (Medium / Custom — the Android default): only fromCenter0/fromCenter1 are
//    built and only their two `dot` products are taken, halving cascade-weight
//    ALU. Every output (one-hot weights, blendFactor, nextWeights) is identical
//    to what the 4-cascade path produced for those radii (cascades 2/3 could
//    never contain a fragment when their sq radii are 0). When this cleanup
//    landed the 4-cascade path (High / Ultra) kept the previous math verbatim;
//    note 10 below then corrects its non-nested one-hot weights.
// 10) 4-cascade non-nested split-sphere one-hot fix (2026-12-15): StableFit
//    split spheres are not strictly nested, so `inSphere` can be (1,0,1,0);
//    the old `saturate(weights.yzw - weights.xyz)` subtraction produced two
//    set bits (two cascades sampled/blended at once). getCascadeWeights_splitSpheres
//    and the 4-cascade path of getCascadeWeightsAndBlend_splitSpheres now use
//    strict priority-ordered one-hot weights, and the blend target falls back
//    to the next containing sphere when the immediate next sphere does not
//    contain the fragment (0->2 for (1,0,1,0), 1->3).
// The 9-tap centered kernel (BRCSampleShadowmap_PCF9TapCentered), the 4-SubShader
// pass contract and the lerp(_LightShadowData.x, 1.0, shadow) output are untouched.
//
// ---------------------------------------------------------------------------
// Shadow & Dynamic Illumination V2 (2026-12-15, this file only)
// ---------------------------------------------------------------------------
// V2-1) Depth-normal reconstruction (BRCReconstructWorldNormalFromDepth):
//    4 explicit neighbor depth fetches (i.uv.xy +/- texel) + analytic neighbor
//    rays (i.ray +/- ddx/ddy(i.ray), smooth across silhouettes). 2026-12-16:
//    uses symmetric central differences (vposR-vposL / vposU-vposD) when both
//    neighbors lie on the same continuous plane (silhouette-safe threshold
//    max(3*min(eL,eR), 0.05) falls back to the closer one-sided difference),
//    eliminating 1-px depth-quantization tie-flip moire on flat oblique faces.
//    Camera-facing enforce (dot(vnorm, -vposC) > 0, Unity view space looks
//    along -Z) -> normalize (1e-10 guard) -> world via unity_CameraToWorld.
//    Perspective gameplay only (unity_OrthoParams.w < 0.5).
// V2-2) Cascade-texel-scaled receiver-side normal offset
//    (BRCApplyReceiverNormalBias): texelWorld = sqrt(sqRadius)*2*shadowTexel
//    for the active cascade (0.02 m fallback), slope-aware offset
//    clamp(texelWorld * biasScale * (0.35 + 0.85*slopeSin), 0.006, 0.14) with
//    biasScale = _BRC_ShadowV2Params.y (> 0.01, else 1.25 fallback), applied to
//    wpos BEFORE getShadowCoord (and reused for the blend tap). Replaces heavy
//    caster-side shadowNormalBias on outdoor stages (no split-normal edge
//    tearing) and scales with each cascade's exact resolution. 2026-12-16:
//    both the outward bias (smoothstep(-0.05, 0.05, ndl)) and the ultra-graze
//    sun step (bell over [-0.02, 0.12]) are smooth ramps, no hard ndl cliffs.
// V2-3) Linear-in-radius cascade blending + tier-adaptive C1 kernels: the
//    outer-10% quadratic ratioSq ramp becomes a linear-in-radius ramp over the
//    outer 15% (ratio = sqrt(distSq/sqRadius), blend = (ratio-0.85)/0.15).
//    New BRCSampleShadowmap_PCF13TapUltra (Ultra, _BRC_ShadowV2Params.z >= 1.5):
//    13-tap continuous quincunx-plus (center 12/64 + 4 inner-cardinal 6/64 +
//    4 diagonal 4/64 + 4 outer-cardinal 3/64 = 64/64 exact in fp16, ~5-texel
//    velvety penumbra). High/Medium/Custom/default keep the crisp centered
//    9-tap; the secondary cascade-blend tap always uses the 9-tap.
// V2-4) Screen-space contact shadows (Ultra & High only,
//    BRCComputeContactShadow): 6-step clip-space raymarch (0.32 m along sun
//    from wpos + N*0.02 + L*0.025), perspective-correct clip lerp +
//    ComputeScreenPos UVs (exact Y-flip on Vulkan & GLES3), LinearEyeDepth
//    compare (rayEyeDepth = clipP.w == positive eye depth), hit window
//    0.018..0.22 m with thickness/distance/border fades, combined as
//    shadow = min(shadow, lerp(1, contactVis, _BRC_ShadowV2Params.x)).
//    Skipped on Low (pcfMode < 0.5), beyond contactFadeEnd
//    (_BRC_WorldShadowFadeParams.y), ortho, or back-facing
//    (NdotL < -0.03, with a smoothstep(-0.03, 0.06, NdotL) grazing fade).
// V2-5) 2026-12-16 stability pass: removed the noisy depth-normal backface
//    terminator from frag_pcfSoft (it caused moire dots / flicker at grazing
//    angles; the exact FP32 interpolated-vertex-normal terminator now lives in
//    Reptile_Ambient Environment*.shader, gated on _BRC_ShadowV2Params.w).
// Globals (set by AndroidShadowIlluminationV2.cs, safe when unset/zero):
//    _BRC_ShadowV2Params (x contactStrength, y normalBiasScale, z pcfMode,
//    w reserved), _BRC_WorldShadowFadeParams (x shadowDistance, y contactFadeEnd,
//    z cascadeCount, w qualityTier). frag_hard keeps the stock 1-tap path
//    (Low fast, no derivatives); all V2 work lives in frag_pcfSoft (#pragma
//    target 3.0, ddx/ddy legal on Vulkan SPIR-V & GLES3).

// ---------------------------------------------------------------------------
// Track A — Shadow V2 performance optimizations A1-A3 (2026-12-16, shader side)
// ---------------------------------------------------------------------------
// A1) Contact-shadow already-shadowed early-out + 4-step early-break march:
//    frag_pcfSoft computes minPossibleContact = lerp(_LightShadowData.r, 1.0h,
//    1.0h - _BRC_ShadowV2Params.x) — the lowest value the contact term can ever
//    produce — and runs the contact block ONLY when shadow > minPossibleContact
//    + 0.002h (plus the previous strength/pcfMode/sun/fade/depth/NdotL gates).
//    Since min(shadow, contactShadow) == shadow whenever shadow <=
//    minPossibleContact, this is an exact identity and skips the projection
//    matmuls + every depth tap on already-shadowed pixels. sunNdlV2 =
//    dot(worldNormalV2, sunDirV2) is computed once in frag_pcfSoft and reused
//    by BRCApplyReceiverNormalBias and BRCComputeContactShadow (no duplicate
//    dot()). The march is 4 steps (t = (s + 0.5) * 0.25, step = 0.08 m) and
//    breaks as soon as contact <= 0.05h (occlusion saturated).
//    AndroidShadowIlluminationV2.cs tightens contactFadeEnd to 16 m Ultra /
//    13 m High (was 22 / 16 m).
// A2) Hybrid 0-tap derivative depth-normal fast path with silhouette fallback:
//    frag_pcfSoft reconstructs vpos and takes ddx/ddy(vpos), ddx/ddy(i.uv.xy)
//    and ddx/ddy(i.ray) BEFORE the sky early-out (uniform quad control flow:
//    legal on Vulkan SPIR-V and GLES3). BRCReconstructWorldNormalFromDepth
//    uses cross(ddx(vpos), ddy(vpos)) directly on ~94% of pixels (0 depth
//    taps); only when |dxV.z| or |dyV.z| exceeds max(0.15, viewDepth * 0.045)
//    does it fetch the 4 neighbor depths with SAMPLE_DEPTH_TEXTURE_LOD
//    (explicit LOD 0, legal inside divergent branches) and run the previous
//    central-difference / closer-one-sided selector, so silhouettes and
//    grazing edges stay identical to the 4-tap path.
// A3) Cascade-adaptive C1 PCF + tighter 5-tap cascade-blend ring:
//    BRCSampleShadowmap_PCF5TapQuincunx (center 6/16 + 4 diagonals at
//    +/-1.05 texels x 5/32 = 1.0 exact in fp16, C1-continuous, zero snap) is
//    added. Under split-sphere cascades the close foreground (cascadeWeights.x
//    + .y > 0.5: cascades 0 & 1, 0-15 m, warp-coherent UNITY_BRANCH) keeps the
//    centered 9-tap kernel, while the mid/far cascades (2 & 3, 15-50 m) use
//    the 5-tap quincunx. SHADOWS_SINGLE_CASCADE keeps the 9-tap (Low's
//    pcfMode < 0.5 takes the 5-tap). The outer cascade-blend ring narrows
//    from 15% to 10% (0.90 -> 1.0) and skips sqrt() on the inner 90%
//    (ratioSq > 0.81 guard); the secondary blend tap uses the 5-tap quincunx.
//    BRCSampleShadowmap_PCF13TapUltra is retired (unused).
// The 4-SubShader pass contract and the lerp(_LightShadowData.x, 1.0, shadow)
// output are unchanged.

// Collects cascaded shadows into screen space buffer
Shader "Hidden/BRC-ScreenSpaceShadows" {
Properties {
    _ShadowMapTexture ("", any) = "" {}
    _ODSWorldTexture("", 2D) = "" {}
}

CGINCLUDE

UNITY_DECLARE_SHADOWMAP(_ShadowMapTexture);
float4 _ShadowMapTexture_TexelSize;
#define SHADOWMAPSAMPLER_AND_TEXELSIZE_DEFINED
sampler2D _ODSWorldTexture;

// Shadow & Dynamic Illumination V2 globals (set by
// AndroidShadowIlluminationV2.cs; all default to 0 when unset, and every
// consumer below treats 0 as "V2 inactive" so the Editor/stock path is
// pixel-identical).
//   _BRC_ShadowV2Params: x contactShadowStrength (0..0.8),
//     y receiverNormalBiasScale (~1.35), z pcfMode (A3 2026-12-16:
//     >= 0.5 enables the contact-shadow pass and the 9-tap kernel on
//     single-cascade tiers; 0 = Low: no contact pass, 5-tap on single
//     cascade), w reserved.
//   _BRC_WorldShadowFadeParams: x shadowDistance, y contactFadeEnd,
//     z cascadeCount, w qualityTier.
float4 _BRC_ShadowV2Params;
float4 _BRC_WorldShadowFadeParams;
// Unit world-space direction TOWARD the active stage directional sun
// (xyz = unit vector, w = 1 when active, 0 when unset/no sun).
// Unity does NOT bind _WorldSpaceLightPos0 in the ScreenSpaceShadows pass,
// so AndroidShadowIlluminationV2.cs pushes this explicitly.
float4 _BRC_SunDir;
// Native depth-texture texel size (1/w, 1/h, w, h); Unity fills the
// _TexelSize uniform for _CameraDepthTexture automatically.
float4 _CameraDepthTexture_TexelSize;

#include "UnityCG.cginc"
#include "UnityShadowLibrary.cginc"

// Configuration


// Should receiver plane bias be used? This estimates receiver slope using derivatives,
// and tries to tilt the PCF kernel along it. However, since we're doing it in screenspace
// from the depth texture, the derivatives are wrong on edges or intersections of objects,
// leading to possible shadow artifacts. So it's disabled by default.
// See also UnityGetReceiverPlaneDepthBias in UnityShadowLibrary.cginc.
//#define UNITY_USE_RECEIVER_PLANE_BIAS


// Blend between shadow cascades to hide the transition seams?
#define UNITY_USE_CASCADE_BLENDING 0
#define UNITY_CASCADE_BLEND_DISTANCE 0.1

// BRC 2026-12-14: centered 9-tap soft-shadow kernel step radius in shadowmap
// texels. Adjacent 1.25-texel-spaced 2x2 hardware bilinear taps overlap with
// zero dead gaps, giving a smooth ~3.5-4 texel penumbra.
#define BRC_SOFT_RADIUS 1.25

/**
* BRC 2026-12-14: C1-continuous centered 9-tap (3x3 hardware bilinear PCF)
* soft-shadow kernel. Anchored directly on coord.xy -- NO floor(tentCenter + 0.5)
* snapping -- so every tap is a continuous function of the fragment's shadow
* coordinate: zero texel-boundary wrap jump, zero dead gaps, zero speckle/shimmer.
* Tap spacing is BRC_SOFT_RADIUS (1.25) texels; each UNITY_SAMPLE_SHADOW is a
* hardware 2x2 bilinear comparison covering +-1 texel around its coordinate, so
* adjacent taps overlap continuously and the outer taps reach +-2.25 texels
* (~3.5-4 texel effective penumbra). Separable tent weights in half: corners
* 1/16, edges 2/16, center 4/16 -> sum == 1.0 exactly.
* coord.xy, stepUV and coord.z stay float (4096x4096 sub-texel precision).
*/
half BRCSampleShadowmap_PCF9TapCentered(float4 coord, float3 receiverPlaneDepthBias)
{
    half shadow = 1;

#ifdef SHADOWMAPSAMPLER_AND_TEXELSIZE_DEFINED

    #ifndef SHADOWS_NATIVE
        // when we don't have hardware PCF sampling, fallback to a simple 3x3 sampling with averaged results.
        return UnitySampleShadowmap_PCF3x3NoHardwareSupport(coord, receiverPlaneDepthBias);
    #endif

    float2 stepUV = _ShadowMapTexture_TexelSize.xy * BRC_SOFT_RADIUS;

    // 9 hardware comparison taps (each bilinearly filters a 2x2 texel footprint).
    half sMM = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(-stepUV.x, -stepUV.y), coord.z, receiverPlaneDepthBias));
    half s0M = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(      0.0, -stepUV.y), coord.z, receiverPlaneDepthBias));
    half sPM = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2( stepUV.x, -stepUV.y), coord.z, receiverPlaneDepthBias));
    half sM0 = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(-stepUV.x,      0.0), coord.z, receiverPlaneDepthBias));
    half s00 = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(      0.0,      0.0), coord.z, receiverPlaneDepthBias));
    half sP0 = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2( stepUV.x,      0.0), coord.z, receiverPlaneDepthBias));
    half sMP = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(-stepUV.x, stepUV.y), coord.z, receiverPlaneDepthBias));
    half s0P = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(      0.0, stepUV.y), coord.z, receiverPlaneDepthBias));
    half sPP = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2( stepUV.x, stepUV.y), coord.z, receiverPlaneDepthBias));

    // Separable tent weights in half: center 4/16, edges 2/16 (x4), corners 1/16 (x4).
    // Sum = 0.25 + 4*0.125 + 4*0.0625 = 1.0 exactly (all exact powers of two in fp16).
    shadow  = 0.25h * s00;
    shadow += 0.125h * (s0M + s0P + sM0 + sP0);
    shadow += 0.0625h * (sMM + sPM + sMP + sPP);
#endif

    return shadow;
}

/**
* A3 (2026-12-16): C1-continuous centered 5-tap quincunx kernel.
* Anchored directly on coord.xy with NO floor()/snap: every tap position is a
* continuous function of the fragment's shadow coordinate (zero texel-boundary
* wrap jump, zero speckle/shimmer/sawtooth). One center tap + 4 diagonal taps
* at (+/-1.05, +/-1.05) shadowmap texels. Each UNITY_SAMPLE_SHADOW is a
* hardware 2x2 bilinear comparison, so the diagonal 2x2 footprints overlap the
* center footprint continuously (zero dead gaps, zero texel-wrap snap).
* Weights are exact in fp16 and sum to 1.0:
* center 6/16 (0.375h) + 4 diagonals x 5/32 (0.15625h) = 16/16.
* coord.xy, stepUV and coord.z stay float (4096x4096 sub-texel precision);
* only the weights live in half.
*/
half BRCSampleShadowmap_PCF5TapQuincunx(float4 coord, float3 receiverPlaneDepthBias)
{
    half shadow = 1;

#ifdef SHADOWMAPSAMPLER_AND_TEXELSIZE_DEFINED

    #ifndef SHADOWS_NATIVE
        // when we don't have hardware PCF sampling, fallback to a simple 3x3 sampling with averaged results.
        return UnitySampleShadowmap_PCF3x3NoHardwareSupport(coord, receiverPlaneDepthBias);
    #endif

    float2 stepUV = _ShadowMapTexture_TexelSize.xy * 1.05;

    half s00 = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(0.0, 0.0), coord.z, receiverPlaneDepthBias));
    half sMM = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(-stepUV.x, -stepUV.y), coord.z, receiverPlaneDepthBias));
    half sPM = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2( stepUV.x, -stepUV.y), coord.z, receiverPlaneDepthBias));
    half sMP = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2(-stepUV.x,  stepUV.y), coord.z, receiverPlaneDepthBias));
    half sPP = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, UnityCombineShadowcoordComponents(coord.xy, float2( stepUV.x,  stepUV.y), coord.z, receiverPlaneDepthBias));

    shadow  = 0.375h * s00;
    shadow += 0.15625h * (sMM + sPM + sMP + sPP);
#endif

    return shadow;
}

// BRCSampleShadowmap_PCF13TapUltra was retired by Track A / A3 (2026-12-16):
// the cascade-adaptive 9-tap (close foreground) / 5-tap quincunx (mid/far +
// blend ring) kernels replace it, so no unused 13-tap helper remains here.


struct appdata {
    float4 vertex : POSITION;
    float2 texcoord : TEXCOORD0;
#ifdef UNITY_STEREO_INSTANCING_ENABLED
    float3 ray0 : TEXCOORD1;
    float3 ray1 : TEXCOORD2;
#else
    float3 ray : TEXCOORD1;
#endif
    UNITY_VERTEX_INPUT_INSTANCE_ID
};

struct v2f {

    float4 pos : SV_POSITION;

    // xy uv / zw screenpos
    float4 uv : TEXCOORD0;
    // View space ray, for perspective case
    float3 ray : TEXCOORD1;
    // G5 (2026-12-14): orthoPosNear/orthoPosFar (2 x float3 = 6 interpolated
    // floats on every 1080p shadow-collector pixel) are GONE. The perspective
    // fast path below never used them, and the rare orthographic fallback now
    // reconstructs from i.uv.zw via computeCameraSpacePosFromDepthAndInvProjMat.
    UNITY_VERTEX_INPUT_INSTANCE_ID
    UNITY_VERTEX_OUTPUT_STEREO
};

v2f vert (appdata v)
{
    v2f o;
    UNITY_SETUP_INSTANCE_ID(v);
    UNITY_TRANSFER_INSTANCE_ID(v, o);
    UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
    float4 clipPos;
#if defined(STEREO_CUBEMAP_RENDER_ON)
    clipPos = mul(UNITY_MATRIX_VP, mul(unity_ObjectToWorld, v.vertex));
#else
    clipPos = UnityObjectToClipPos(v.vertex);
#endif
    o.pos = clipPos;
    o.uv.xy = v.texcoord;

    // unity_CameraInvProjection at the PS level.
    o.uv.zw = ComputeNonStereoScreenPos(clipPos);

    // Perspective case
#ifdef UNITY_STEREO_INSTANCING_ENABLED
    o.ray = unity_StereoEyeIndex == 0 ? v.ray0 : v.ray1;
#else
    o.ray = v.ray;
#endif

    // G5 (2026-12-14): the two `mul(unity_CameraInvProjection, ...)` matrix
    // multiplies (and their orthoPosNear/orthoPosFar writes) are gone. They only
    // fed the orthographic reconstruction, which now uses i.uv.zw
    // (ComputeNonStereoScreenPos output, already computed above) through
    // computeCameraSpacePosFromDepthAndInvProjMat in the pixel shader.
    // The `clipPos.y *= _ProjectionParams.x` flip below them existed ONLY for
    // those ortho positions (o.pos and o.uv.zw are computed before it), so it is
    // gone too -- identical output for the perspective path and for o.pos/o.uv.

    return o;
}

// ------------------------------------------------------------------
//  Helpers
// ------------------------------------------------------------------
UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);

/**
* V2 (2026-12-15, updated 2026-12-16; A2 hybrid 0-tap fast path 2026-12-16):
* depth-normal reconstruction. The caller passes the fragment interpolants
* (v2f i), the center camera-space position (vposC, +Z forward: vpos.z > 0 in
* front, camera at the origin (0,0,0), so -vposC always points from the
* surface toward the camera) and the quad derivatives of vpos and the
* interpolants (dxV = ddx(vpos), dyV = ddy(vpos), uvStepX = ddx(i.uv.xy),
* uvStepY = ddy(i.uv.xy), rayDX = ddx(i.ray), rayDY = ddy(i.ray)) — all
* computed in frag_pcfSoft BEFORE the sky early-out so ddx/ddy execute in
* uniform quad control flow (legal on Vulkan SPIR-V and GLES3).
*
* FAST PATH (~94% of pixels, ZERO extra depth taps): on a continuous surface
* dxV/dyV are the per-pixel screen-space plane tangents, so cross(dxV, dyV)
* gives the same plane normal the 4-tap central difference produced, with no
* depth fetches. Neighbor depths are only needed at silhouettes, where a pixel
* quad straddles a depth discontinuity and the derivative is polluted:
* detected when |dxV.z| or |dyV.z| exceeds max(0.15 m, vposC.z * 0.045).
*
* SILHOUETTE FALLBACK (~6% of pixels): fetch the 4 immediate neighbor depths
* with explicit LOD 0 — SAMPLE_DEPTH_TEXTURE_LOD is legal inside the divergent
* branch on Vulkan SPIR-V and GLES3, whereas an implicit-LOD sample is not —
* paired with the analytic neighbor rays (i.ray -/+ rayDX / rayDY). eL/eR/eD/eU
* are meter depth deltas; symmetric central differences (vposR-vposL /
* vposU-vposD) apply when both neighbors lie on one continuous plane and
* eliminate 1-px depth-quantization tie-flip moire on flat oblique faces
* (15-35 m). A silhouette is a jump when max(e) > max(3*min(e), 0.05 m), where
* the closer one-sided neighbor wins instead. All three X difference forms
* point +X and all three Y forms point +Y, so winding stays consistent.
*
* The difference vectors are crossed with consistent camera-facing winding
* (a valid normal satisfies dot(vnorm, -vposC) > 0), guarded against
* degenerate crosses (1e-10), normalized, and transformed to world space via
* unity_CameraToWorld. Also outputs the camera-space view normal
* (outViewNormal, free for the contact march: no extra matrix multiply) and
* the screen-space Y orientation (outUvYSign = +0.5 when ddy(i.uv.y) and
* ddy(i.ray.y) agree, -0.5 when mirrored, for exact clip->UV mapping).
* Callers gate this to the perspective gameplay path
* (unity_OrthoParams.w < 0.5, uniform UNITY_BRANCH); requires derivatives, so
* the real body only compiles at SHADER_TARGET >= 30 (both PCF_SOFT passes
* carry #pragma target 3.0 on Vulkan SPIR-V and GLES3; lower targets get a
* stub that callers never reach).
*/
#if SHADER_TARGET >= 30
float3 BRCReconstructWorldNormalFromDepth(v2f i, float3 vposC, float3 dxV, float3 dyV, float2 uvStepX, float2 uvStepY, float3 rayDX, float3 rayDY, out float3 outViewNormal, out float outUvYSign)
{
    outUvYSign = (uvStepY.y * rayDY.y >= 0.0) ? 0.5 : -0.5;

    // A2 (2026-12-16): hybrid 0-tap derivative fast path. On a continuous
    // surface ddx(vpos)/ddy(vpos) ARE the plane tangents, so the cross product
    // is the normal for free (0 depth fetches). Only a silhouette (view-depth
    // jump across the pixel quad) needs the 4 neighbor depths.
    float3 dX = dxV;
    float3 dY = dyV;
    float silLimit = max(0.15, vposC.z * 0.045);
    UNITY_BRANCH if (abs(dxV.z) > silLimit || abs(dyV.z) > silLimit)
    {
        // Explicit LOD 0: legal inside divergent branches on Vulkan SPIR-V and
        // GLES3 (no implicit screen-space gradients required).
        float zL = SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(i.uv.xy - uvStepX, 0.0, 0.0));
        float zR = SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(i.uv.xy + uvStepX, 0.0, 0.0));
        float zD = SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(i.uv.xy - uvStepY, 0.0, 0.0));
        float zU = SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(i.uv.xy + uvStepY, 0.0, 0.0));
        float3 vposL = (i.ray - rayDX) * Linear01Depth(zL);
        float3 vposR = (i.ray + rayDX) * Linear01Depth(zR);
        float3 vposD = (i.ray - rayDY) * Linear01Depth(zD);
        float3 vposU = (i.ray + rayDY) * Linear01Depth(zU);
        float eL = abs(vposL.z - vposC.z);
        float eR = abs(vposR.z - vposC.z);
        float eD = abs(vposD.z - vposC.z);
        float eU = abs(vposU.z - vposC.z);
        // 2026-12-16: central difference on continuous planes (cancels depth
        // quantization tie-flips); closer one-sided difference across silhouettes.
        // All X forms point +X and all Y forms point +Y (consistent winding).
        float silThreshX = max(3.0 * min(eL, eR), 0.05);
        float silThreshY = max(3.0 * min(eD, eU), 0.05);
        dX = (max(eL, eR) <= silThreshX)
            ? (vposR - vposL)
            : ((eR < eL) ? (vposR - vposC) : (vposC - vposL));
        dY = (max(eD, eU) <= silThreshY)
            ? (vposU - vposD)
            : ((eU < eD) ? (vposU - vposC) : (vposC - vposD));
    }
    float3 vnorm = cross(dX, dY);
    UNITY_BRANCH if (dot(vnorm, -vposC) < 0.0)
        vnorm = -vnorm;
    float n2 = max(dot(vnorm, vnorm), 1e-10);
    vnorm *= rsqrt(n2);
    outViewNormal = vnorm;
    return normalize(mul((float3x3)unity_CameraToWorld, vnorm));
}
#else
float3 BRCReconstructWorldNormalFromDepth(v2f i, float3 vposC, float3 dxV, float3 dyV, float2 uvStepX, float2 uvStepY, float3 rayDX, float3 rayDY, out float3 outViewNormal, out float outUvYSign)
{
    outViewNormal = float3(0.0, 1.0, 0.0);
    outUvYSign = 0.5;
    return float3(0.0, 1.0, 0.0);
}
#endif

/**
* V2 (2026-12-15, fixed 2026-12-16): cascade-texel-scaled receiver-side normal offset.
* Derives the active cascade's exact world-space texel size from its StableFit
* split-sphere radius. Both 2-cascade and 4-cascade atlases pack each cascade
* tile into half the atlas width, so the texel factor is 4.0 except for the
* single-cascade path (2.0); 0.02 m fallback when no sphere covers the fragment.
* Pushes the receiver along its world normal by a slope-aware amount:
* offset = clamp(texelWorld * biasScale * (0.35 + 0.85*slopeSin), 0.006, 0.14)
* with biasScale = _BRC_ShadowV2Params.y when set (> 0.01), else 1.25.
* ndl uses the explicit sun direction (from _BRC_SunDir, pushed by
* AndroidShadowIlluminationV2.cs because Unity does NOT bind
* _WorldSpaceLightPos0 in the ScreenSpaceShadows pass). 2026-12-16: the hard
* ndl cliffs were replaced by smooth ramps -- outward bias scaled by
* biasMask = smoothstep(-0.05, 0.05, ndl), and a smooth graze bell
* smoothstep(-0.02, 0.03, ndl) * (1 - smoothstep(0.03, 0.12, ndl)) stepping
* gently along the sun so ultra-grazing sunlit faces stay acne-free without
* shifting normal faces, and depth-normal noise cannot pop the offset. True
* back-faces stay for the geometric terminator. This replaces heavy
* caster-side shadowNormalBias on outdoor stages (no split-normal edge
* tearing) and scales automatically with each cascade's exact resolution.
* A1 (2026-12-16): ndl is passed in (sunNdlV2 = dot(worldNormal, sunDir)
* computed once in frag_pcfSoft and reused by the contact-shadow gate/march)
* instead of recomputing the dot product here.
*/
float3 BRCApplyReceiverNormalBias(float3 wpos, float3 worldNormal, float3 sunDir, float sqRadius, float ndl)
{
#if defined(SHADOWS_SINGLE_CASCADE)
    float cascadeTexelFactor = 2.0;
#else
    // Both 2-cascade and 4-cascade atlases pack each cascade tile into half the atlas width.
    float cascadeTexelFactor = 4.0;
#endif
    float texelWorld = (sqRadius > 0.0) ? (sqrt(sqRadius) * cascadeTexelFactor * _ShadowMapTexture_TexelSize.x) : 0.02;
    float slopeSin = sqrt(saturate(1.0 - ndl * ndl));
    float biasScale = (_BRC_ShadowV2Params.y > 0.01) ? _BRC_ShadowV2Params.y : 1.25;
    float offsetMeters = clamp(texelWorld * biasScale * (0.35 + 0.85 * slopeSin), 0.006, 0.14);
    float3 biasedPos = wpos;
    // 2026-12-16: smooth ramps replace the hard ndl cliffs (no per-pixel pop).
    float biasMask = smoothstep(-0.05, 0.05, ndl);
    biasedPos += worldNormal * (offsetMeters * biasMask);
    float graze = smoothstep(-0.02, 0.03, ndl) * (1.0 - smoothstep(0.03, 0.12, ndl));
    biasedPos += sunDir * (texelWorld * 0.6 * graze);
    return biasedPos;
}

/**
* V2 (2026-12-15, fixed 2026-12-16; A1 4-step early-break 2026-12-16):
* screen-space contact shadows (Ultra & High only).
* Takes camera-space +Z-forward coordinates directly (vposRaw from the
* collector's vpos, vnormCam from BRCReconstructWorldNormalFromDepth) so it
* NEVER uses the broken fullscreen-quad UNITY_MATRIX_VP. Perspective clip
* endpoints come from unity_CameraProjection after converting +Z-forward
* camera space to the OpenGL -Z-forward form that matrix expects; screen UVs
* use the exact Y orientation (uvYSign from the depth-normal reconstruction:
* +0.5 normal, -0.5 mirrored Vulkan RT) instead of ComputeScreenPos. Scene
* eye depth comes from _CameraDepthTexture via LinearEyeDepth (exact on
* UNITY_REVERSED_Z and GL); the ray eye depth is clipP.w, which equals the
* positive eye depth under Unity perspective projection. The ray starts from
* the UNBIASED vpos (not the receiver-biased wpos). A step hits when
* 0.018 < rayEye - sceneEye < 0.22; each hit fades gently toward the 0.22 m
* thickness limit, with march distance and screen-border distance.
* A1 (2026-12-16): ALL early-outs (strength <= 0.01, Low pcfMode < 0.5, unset
* sun, beyond contactFadeEnd, too close, orthographic cameras, back-facing
* receivers NdotL < -0.03, and the already-shadowed shadow <=
* minPossibleContact + 0.002h skip) now live in frag_pcfSoft BEFORE this
* call, so already-shadowed pixels pay zero projection matmuls and zero depth
* taps. sunNdl is the caller's shared dot(worldNormal, sunDir) (no duplicate
* dot()). The march is 4 steps (t = (s + 0.5) * 0.25, step = 0.08 m — 2.5x
* finer than the 0.018..0.22 m thickness window) and breaks once the
* accumulated occlusion bottoms out (contact <= 0.05h). 2026-12-16: the
* occlusion is multiplied by smoothstep(-0.03h, 0.06h, (half)sunNdl) so
* contact shadows fade smoothly to identity near grazing angles (no per-pixel
* pop). A smooth distance fade-out over the outer 35% of contactFadeEnd
* removes any pop-out line. Returns 1.0 (fully lit) when skipped; the caller
* combines with shadow = min(shadow, lerp(1, contactVis,
* _BRC_ShadowV2Params.x)). Single return at the end; explicit LOD 0 inside
* the loop (no implicit gradients inside varying branches).
*/
half BRCComputeContactShadow(float3 vposRaw, float3 vnormCam, float3 sunDir, float viewDepth, float uvYSign, float sunNdl)
{
    half contact = 1.0h;
    float contactFadeEnd = _BRC_WorldShadowFadeParams.y;
    float3 sunDirCam = normalize(mul(sunDir, (float3x3)unity_CameraToWorld));
    float3 rayStart = vposRaw + vnormCam * 0.02 + sunDirCam * 0.025;
    float3 rayEnd = rayStart + sunDirCam * 0.32;
    float4 clipStart = mul(unity_CameraProjection, float4(rayStart.x, rayStart.y, -rayStart.z, 1.0));
    float4 clipEnd = mul(unity_CameraProjection, float4(rayEnd.x, rayEnd.y, -rayEnd.z, 1.0));
    // A1 (2026-12-16): 4-step march (step = 0.08 m) with early break once the
    // accumulated occlusion saturates (contact <= 0.05h).
    for (int s = 0; s < 4; s++)
    {
        float t = (float(s) + 0.5) * 0.25;
        float4 clipP = lerp(clipStart, clipEnd, t);
        if (clipP.w > 0.05)
        {
            float wInv = 1.0 / clipP.w;
            float2 ndc = clipP.xy * wInv;
            float2 uv = float2(ndc.x * 0.5 + 0.5, ndc.y * uvYSign + 0.5);
            if (uv.x >= 0.002 && uv.x <= 0.998 && uv.y >= 0.002 && uv.y <= 0.998)
            {
                // Explicit LOD 0: no implicit screen-space gradients inside the loop.
                float sampledDepth = SAMPLE_DEPTH_TEXTURE_LOD(_CameraDepthTexture, float4(uv, 0.0, 0.0));
                float sceneEyeDepth = LinearEyeDepth(sampledDepth);
                float rayEyeDepth = clipP.w;
                float depthDelta = rayEyeDepth - sceneEyeDepth;
                UNITY_BRANCH if (depthDelta > 0.018 && depthDelta < 0.22)
                {
                    float thick = saturate((depthDelta - 0.018) / (0.22 - 0.018));
                    float thickFade = 1.0 - thick;
                    float marchDist = t * 0.32;
                    float distFade = 1.0 - saturate(marchDist / 0.32) * 0.5;
                    float borderX = min(uv.x - 0.002, 0.998 - uv.x);
                    float borderY = min(uv.y - 0.002, 0.998 - uv.y);
                    float border = saturate(min(borderX, borderY) / 0.02);
                    half hitOcc = (half)(thickFade * distFade * border);
                    contact = min(contact, 1.0h - hitOcc);
                    if (contact <= 0.05h)
                        break;
                }
            }
        }
    }
    float fadeRange = max(contactFadeEnd * 0.35, 0.001);
    float distFadeOut = 1.0 - saturate((viewDepth - (contactFadeEnd - fadeRange)) / fadeRange);
    // 2026-12-16: smooth grazing-angle fade (identity at NdotL <= -0.03,
    // full at >= 0.06) so contact occlusion never pops per pixel.
    half grazeFade = smoothstep(-0.03h, 0.06h, (half)sunNdl);
    contact = lerp(1.0h, contact, (half)distFadeOut);
    contact = lerp(1.0h, contact, grazeFade);
    return contact;
}

// sizes of cascade projections, relative to first one
float4 unity_ShadowCascadeScales;

//
// Keywords based defines
//
#if defined (SHADOWS_SPLIT_SPHERES)
    #define GET_CASCADE_WEIGHTS(wpos, z)    getCascadeWeights_splitSpheres(wpos)
#else
    #define GET_CASCADE_WEIGHTS(wpos, z)    getCascadeWeights( wpos, z )
#endif

#if defined (SHADOWS_SINGLE_CASCADE)
    #define GET_SHADOW_COORDINATES(wpos,cascadeWeights) getShadowCoord_SingleCascade(wpos)
#else
    #define GET_SHADOW_COORDINATES(wpos,cascadeWeights) getShadowCoord(wpos,cascadeWeights)
#endif

/**
 * Gets the cascade weights based on the world position of the fragment.
 * Returns a float4 with only one component set that corresponds to the appropriate cascade.
 */
inline fixed4 getCascadeWeights(float3 wpos, float z)
{
    fixed4 zNear = float4( z >= _LightSplitsNear );
    fixed4 zFar = float4( z < _LightSplitsFar );
    fixed4 weights = zNear * zFar;
    return weights;
}

/**
 * Gets the cascade weights based on the world position of the fragment and the poisitions of the split spheres for each cascade.
 * Returns a float4 with only one component set that corresponds to the appropriate cascade.
 */
inline fixed4 getCascadeWeights_splitSpheres(float3 wpos)
{
    float3 fromCenter0 = wpos.xyz - unity_ShadowSplitSpheres[0].xyz;
    float3 fromCenter1 = wpos.xyz - unity_ShadowSplitSpheres[1].xyz;
    float3 fromCenter2 = wpos.xyz - unity_ShadowSplitSpheres[2].xyz;
    float3 fromCenter3 = wpos.xyz - unity_ShadowSplitSpheres[3].xyz;
    float4 distances2 = float4(dot(fromCenter0,fromCenter0), dot(fromCenter1,fromCenter1), dot(fromCenter2,fromCenter2), dot(fromCenter3,fromCenter3));
    fixed4 inSphere = float4(distances2 < unity_ShadowSplitSqRadii);
    // Non-nested StableFit split spheres can give inSphere = (1,0,1,0);
    // the old `saturate(weights.yzw - weights.xyz)` subtraction left TWO
    // cascade bits set there. Use strict priority-ordered one-hot weights:
    // the lowest containing cascade index always wins.
    fixed4 weights;
    weights.x = inSphere.x;
    weights.y = inSphere.y * (1.0 - inSphere.x);
    fixed taken01 = saturate(inSphere.x + inSphere.y);
    weights.z = inSphere.z * (1.0 - taken01);
    fixed taken012 = saturate(taken01 + inSphere.z);
    weights.w = inSphere.w * (1.0 - taken012);
    return weights;
}

#if defined(SHADOWS_SPLIT_SPHERES) && !defined(SHADOWS_SINGLE_CASCADE)
/**
 * BRC 2026-12-14: split-sphere (StableFit) cascade weights plus a blend factor
 * into the NEXT cascade for the outer 10% of the active sphere radius
 * (A3 2026-12-16: narrowed from 15% to 10%, linear-in-radius ratio 0.90 -> 1.0,
 * and sqrt() is only evaluated on the ring — ratioSq > 0.81 — so the inner 90%
 * of every sphere skips the sqrt). Returns the same one-hot weights as
 * getCascadeWeights_splitSpheres.
 * - blendFactor is 0 unless the active cascade has a valid following sphere
 *   (nextSqRadius > 0). On 2-cascade tiers (Medium / Custom) unity_ShadowSplitSqRadii[2..3]
 *   are 0, so cascade 1 NEVER blends into a non-existent cascade 2; cascade 3 is
 *   the last cascade and never blends either.
 * - nextWeights is the one-hot weight of that following cascade. The split
 *   spheres have distinct centers and are NOT strictly nested on the
 *   near/camera side, so a near-camera fragment can be inside Sphere 0 with
 *   ratio > 0.90 while lying OUTSIDE Sphere 1. We therefore keep the raw
 *   per-sphere membership `inSphere` (distances2 < unity_ShadowSplitSqRadii)
 *   and only blend when the fragment is actually inside the next sphere too
 *   (dot(nextWeights, inSphere) > 0.5). This prevents fragments outside the
 *   next sphere from sampling outside the next cascade's atlas tile, and also
 *   guards 2-cascade tiers (unused radii / nextWeights==0 means inSphere==0;
 *   distances2 >= 0 while unity_ShadowSplitSqRadii == 0, so inSphere is 0).
 */
inline fixed4 getCascadeWeightsAndBlend_splitSpheres(float3 wpos, out half blendFactor, out fixed4 nextWeights)
{
    blendFactor = 0.0h;
    nextWeights = fixed4(0.0, 0.0, 0.0, 0.0);

    float3 fromCenter0 = wpos.xyz - unity_ShadowSplitSpheres[0].xyz;
    float3 fromCenter1 = wpos.xyz - unity_ShadowSplitSpheres[1].xyz;
    float distSq0 = dot(fromCenter0, fromCenter0);
    float distSq1 = dot(fromCenter1, fromCenter1);

    fixed4 weights;

    // G5 (2026-12-14): uniform 2-cascade fast path. The default Android tier
    // (Medium / Custom) renders 2 cascades, so unity_ShadowSplitSqRadii.z and .w
    // are 0 and cascades 2/3 can never contain the fragment (distances2 >= 0).
    // Skip their two sphere-distance `dot` products entirely: halves the
    // cascade-weight ALU on the tier that matters most. The 4-cascade path below
    // is byte-for-byte the previous math (High / Ultra).
    UNITY_BRANCH if (unity_ShadowSplitSqRadii.z <= 0.0)
    {
        // weights.x = cascade 0 membership, weights.y = cascade 1 ONLY
        // (strict priority-ordered one-hot, same ordering as the general path).
        // inSphere01 keeps the RAW per-sphere membership, exactly like inSphere
        // below, so the blend guard tests the real sphere-1 containment.
        fixed4 inSphere01 = fixed4(distSq0 < unity_ShadowSplitSqRadii.x,
                                   distSq1 < unity_ShadowSplitSqRadii.y,
                                   0.0, 0.0);
        weights = fixed4(inSphere01.x, saturate(inSphere01.y - inSphere01.x), 0.0, 0.0);

        // Cascade 0 blends into cascade 1 exactly like the 4-cascade path
        // (blend only when the fragment is really inside sphere 1 and sphere 1
        // exists). Cascade 1 is the last cascade on this tier -> never blends.
        // A3 (2026-12-16): linear-in-radius ramp over the outer 10%; sqrt() is
        // only evaluated on the ring (ratioSq > 0.81), the inner 90% skips it.
        UNITY_BRANCH if (weights.x > 0.5)
        {
            UNITY_BRANCH if (inSphere01.y > 0.5 && unity_ShadowSplitSqRadii.y > 0.0)
            {
                float ratioSq = distSq0 / max(unity_ShadowSplitSqRadii.x, 1e-6);
                if (ratioSq > 0.81)
                {
                    float ratio = sqrt(ratioSq);
                    blendFactor = (half)saturate((ratio - 0.90) * (1.0 / 0.10));
                    nextWeights = fixed4(0.0, 1.0, 0.0, 0.0);
                }
            }
        }
    }
    else
    {
        float3 fromCenter2 = wpos.xyz - unity_ShadowSplitSpheres[2].xyz;
        float3 fromCenter3 = wpos.xyz - unity_ShadowSplitSpheres[3].xyz;
        float4 distances2 = float4(distSq0, distSq1, dot(fromCenter2, fromCenter2), dot(fromCenter3, fromCenter3));
        fixed4 inSphere = float4(distances2 < unity_ShadowSplitSqRadii);
        // Strict priority-ordered one-hot weights: non-nested split spheres can
        // give inSphere = (1,0,1,0), where the old `saturate(yzw - xyz)`
        // subtraction left TWO bits set. Lowest cascade index always wins.
        weights.x = inSphere.x;
        weights.y = inSphere.y * (1.0 - inSphere.x);
        fixed taken01 = saturate(inSphere.x + inSphere.y);
        weights.z = inSphere.z * (1.0 - taken01);
        fixed taken012 = saturate(taken01 + inSphere.z);
        weights.w = inSphere.w * (1.0 - taken012);

        UNITY_BRANCH if (weights.x > 0.5 || weights.y > 0.5 || weights.z > 0.5)
        {
            float sqRadius;
            float distSq;
            if (weights.x > 0.5)
            {
                sqRadius = unity_ShadowSplitSqRadii.x;
                distSq = distances2.x;
                // Prefer cascade 1; on non-nested split spheres the fragment can
                // be inside sphere 0 but outside sphere 1 while still inside
                // sphere 2 (inSphere (1,0,1,0)) — fall back to cascade 2.
                if (inSphere.y > 0.5 && unity_ShadowSplitSqRadii.y > 0.0)
                {
                    nextWeights = fixed4(0.0, 1.0, 0.0, 0.0);
                }
                else if (inSphere.z > 0.5 && unity_ShadowSplitSqRadii.z > 0.0)
                {
                    nextWeights = fixed4(0.0, 0.0, 1.0, 0.0);
                }
            }
            else if (weights.y > 0.5)
            {
                sqRadius = unity_ShadowSplitSqRadii.y;
                distSq = distances2.y;
                // Prefer cascade 2; fall back to cascade 3 when sphere 2 does
                // not contain the fragment but sphere 3 does.
                if (inSphere.z > 0.5 && unity_ShadowSplitSqRadii.z > 0.0)
                {
                    nextWeights = fixed4(0.0, 0.0, 1.0, 0.0);
                }
                else if (inSphere.w > 0.5 && unity_ShadowSplitSqRadii.w > 0.0)
                {
                    nextWeights = fixed4(0.0, 0.0, 0.0, 1.0);
                }
            }
            else
            {
                sqRadius = unity_ShadowSplitSqRadii.z;
                distSq = distances2.z;
                if (inSphere.w > 0.5 && unity_ShadowSplitSqRadii.w > 0.0)
                {
                    nextWeights = fixed4(0.0, 0.0, 0.0, 1.0);
                }
            }

            // Guard for 2-cascade tiers (Medium / Custom): unused split-sphere radii are 0,
            // and for non-nested split spheres: only blend if the fragment is inside the next sphere.
            // A3 (2026-12-16): linear-in-radius ramp over the outer 10%; sqrt() is
            // only evaluated on the ring (ratioSq > 0.81), the inner 90% skips it.
            float nextSqRadius = dot(nextWeights, unity_ShadowSplitSqRadii);
            UNITY_BRANCH if (dot(nextWeights, inSphere) > 0.5 && nextSqRadius > 0.0)
            {
                float ratioSq = distSq / max(sqRadius, 1e-6);
                if (ratioSq > 0.81)
                {
                    float ratio = sqrt(ratioSq);
                    // Outer 10% of the sphere radius: 0.90 -> 1.0 maps to 0 -> 1.
                    blendFactor = (half)saturate((ratio - 0.90) * (1.0 / 0.10));
                }
            }
        }
    }
    return weights;
}
#endif

/**
 * Returns the shadowmap coordinates for the given fragment based on the world position and z-depth.
 * These coordinates belong to the shadowmap atlas that contains the maps for all cascades.
 * BRC 2026-12-14: cascadeWeights is strictly one-hot whenever getShadowCoord runs:
 * this function is only bound under !SHADOWS_SINGLE_CASCADE, and both frag_hard
 * and frag_pcfSoft early-out when dot(cascadeWeights, 1) < 0.5 before the call
 * (the split-sphere blender also only passes a one-hot nextWeights). A
 * warp-coherent UNITY_BRANCH on the active weight selects the single active
 * cascade matrix instead of always computing all four 4x4 multiplies; there is
 * no dynamic array indexing, so it is 100% GLES3 + Vulkan SPIR-V legal.
 */
inline float4 getShadowCoord( float4 wpos, fixed4 cascadeWeights )
{
    // Single return: avoids Unity's HLSLcc "potentially uninitialized variable"
    // false positive on function-level early returns while still executing
    // exactly one 4x4 cascade transform per fragment (strict x->y->z->w priority).
    float4 coord = float4(0.0, 0.0, 0.0, 0.0);
    UNITY_BRANCH if (cascadeWeights.x > 0.5)
        coord = mul(unity_WorldToShadow[0], wpos);
    else if (cascadeWeights.y > 0.5)
        coord = mul(unity_WorldToShadow[1], wpos);
    else if (cascadeWeights.z > 0.5)
        coord = mul(unity_WorldToShadow[2], wpos);
    else
        coord = mul(unity_WorldToShadow[3], wpos);
    return float4(coord.xyz, 1.0);
}

/**
 * Same as the getShadowCoord; but optimized for single cascade
 */
inline float4 getShadowCoord_SingleCascade( float4 wpos )
{
    return float4( mul (unity_WorldToShadow[0], wpos).xyz, 0);
}

/**
* Get camera space coord from depth and inv projection matrices
* P7-03: the camera depth is sampled once in the fragment shader (for the sky early-out)
* and passed in here, so this path no longer fetches _CameraDepthTexture a second time.
* The value is native depth (0..1); the UNITY_REVERSED_Z flip below is unchanged.
*/
inline float3 computeCameraSpacePosFromDepthAndInvProjMat(v2f i, float zdepth)
{
    #if defined(UNITY_REVERSED_Z)
        zdepth = 1 - zdepth;
    #endif

    // View position calculation for oblique clipped projection case.
    // this will not be as precise nor as fast as the other method
    // (which computes it from interpolated ray & depth) but will work
    // with funky projections.
    float4 clipPos = float4(i.uv.zw, zdepth, 1.0);
    clipPos.xyz = 2.0f * clipPos.xyz - 1.0f;
    float4 camPos = mul(unity_CameraInvProjection, clipPos);
    camPos.xyz /= camPos.w;
    camPos.z *= -1;
    return camPos.xyz;
}

/**
* Get camera space coord from depth and info from VS
* P7-03: takes the already-sampled native depth (see the fragment shaders), so the
* Linear01Depth feed and the ortho/world reconstruction are unchanged but the
* _CameraDepthTexture fetch is no longer duplicated.
*/
inline float3 computeCameraSpacePosFromDepthAndVSInfo(v2f i, float zdepth)
{
    // BRC 2026-12-14: perspective fast path. Gameplay cameras are always
    // perspective (unity_OrthoParams.w == 0), where the math below reduces to
    // exactly i.ray * Linear01Depth(zdepth) -- skip the ortho UNITY_REVERSED_Z
    // flip and the two lerps. Single return avoids Unity's HLSLcc "potentially
    // uninitialized variable" false positive on function-level early returns.
    float3 camPos = float3(0.0, 0.0, 0.0);
    UNITY_BRANCH if (unity_OrthoParams.w < 0.5)
    {
        camPos = i.ray * Linear01Depth(zdepth);
    }
    else
    {
        // G5 (2026-12-14): rare orthographic fallback (editor/ortho capture cameras).
        // The two orthoPosNear/orthoPosFar varyings are gone, so reconstruct from the
        // inverse projection matrix and i.uv.zw -- the exact same helper the
        // HardShadow_FORCE_INV_PROJECTION_IN_PS / PCF_SOFT_FORCE_INV_PROJECTION_IN_PS
        // passes use (declared above, so no forward declaration is needed). It is
        // exact for oblique/clipped ortho projections and self-contained (it applies
        // its own UNITY_REVERSED_Z flip). NO gameplay camera takes this path.
        camPos = computeCameraSpacePosFromDepthAndInvProjMat(i, zdepth);
    }
    return camPos;
}

inline float3 computeCameraSpacePosFromDepth(v2f i, float zdepth);

/**
 *  Hard shadow
 */
fixed4 frag_hard (v2f i) : SV_Target
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i); // required for sampling the correct slice of the shadow map render texture array
    float4 wpos;
    float3 vpos;

#if defined(STEREO_CUBEMAP_RENDER_ON)
    wpos.xyz = tex2D(_ODSWorldTexture, i.uv.xy).xyz;
    wpos.w = 1.0f;
    vpos = mul(unity_WorldToCamera, wpos).xyz;
#else
    // P7-03: single depth fetch -- shared by the sky early-out and the world-space
    // reconstruction (which used to sample _CameraDepthTexture itself).
    float zdepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv.xy);
    // P7-03: sky/far-plane early-out. Stock resolved this to cascadeWeights == 0 ->
    // shadow coord (0,0,1) reversed-Z / (0,0,0) GL -> always-passing hardware compare ->
    // 1.0 -> lerp(_LightShadowData.r, 1.0, 1.0) == 1.0. Identical result, no taps.
    #if defined(UNITY_REVERSED_Z)
        UNITY_BRANCH if (zdepth <= 0.0) return fixed4(1.0, 1.0, 1.0, 1.0);
    #else
        UNITY_BRANCH if (zdepth >= 1.0) return fixed4(1.0, 1.0, 1.0, 1.0);
    #endif
    vpos = computeCameraSpacePosFromDepth(i, zdepth);
    wpos = mul (unity_CameraToWorld, float4(vpos,1));
#endif
    fixed4 cascadeWeights = GET_CASCADE_WEIGHTS (wpos, vpos.z);
    // P7-03: beyond-shadowDistance early-out (see header note). No cascade covers this
    // fragment -> stock returned 1.0 after the cascade transform + the shadowmap fetch.
#if !defined(SHADOWS_SINGLE_CASCADE)
    UNITY_BRANCH if (dot(cascadeWeights, fixed4(1.0, 1.0, 1.0, 1.0)) < 0.5)
        return fixed4(1.0, 1.0, 1.0, 1.0);
#endif
    float4 shadowCoord = GET_SHADOW_COORDINATES(wpos, cascadeWeights);

    //1 tap hard shadow
    fixed shadow = UNITY_SAMPLE_SHADOW(_ShadowMapTexture, shadowCoord);
    shadow = lerp(_LightShadowData.r, 1.0, shadow);

    fixed4 res = shadow;
    return res;
}

/**
 *  Soft Shadow (SM 3.0) -- BRC V2 (2026-12-15) + Track A (2026-12-16):
 *  cascade-adaptive C1-continuous PCF (close foreground 9-tap / mid-far
 *  cascades 5-tap quincunx; single-cascade 9-tap, Low 5-tap) + linear-in-
 *  radius split-sphere cascade blending on the outer 10% ring + cascade-
 *  texel-scaled receiver-side normal offset + screen-space contact shadows
 *  (Ultra & High only, 4-step early-break march, already-shadowed early-out).
 *  frag_hard keeps the stock 1-tap path (no derivatives).
 */
fixed4 frag_pcfSoft(v2f i) : SV_Target
{
    UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i); // required for sampling the correct slice of the shadow map render texture array
    float4 wpos;
    float3 vpos;

#if defined(STEREO_CUBEMAP_RENDER_ON)
    wpos.xyz = tex2D(_ODSWorldTexture, i.uv.xy).xyz;
    wpos.w = 1.0f;
    vpos = mul(unity_WorldToCamera, wpos).xyz;
#else
    // P7-03: single depth fetch -- shared by the sky early-out and the world-space
    // reconstruction (which used to sample _CameraDepthTexture itself).
    float zdepth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, i.uv.xy);
    // A2 (2026-12-16): reconstruct vpos and take the quad derivatives BEFORE the
    // sky early-out. ddx/ddy require uniform quad control flow on Vulkan SPIR-V
    // and GLES3: a quad straddling a sky/geometry silhouette must not have some
    // lanes return before the derivative instructions. The derivative values are
    // only consumed on the geometry path below. SHADER_TARGET < 30 (only the
    // un-pragmad frag_hard passes compile this source at lower targets) gets
    // inert defaults and the BRCReconstructWorldNormalFromDepth stub.
    vpos = computeCameraSpacePosFromDepth(i, zdepth);
#if SHADER_TARGET >= 30 && !defined(STEREO_CUBEMAP_RENDER_ON)
    float3 dxV = ddx(vpos);
    float3 dyV = ddy(vpos);
    float2 uvStepX = ddx(i.uv.xy);
    float2 uvStepY = ddy(i.uv.xy);
    float3 rayDX = ddx(i.ray);
    float3 rayDY = ddy(i.ray);
#else
    float3 dxV = float3(0.0, 0.0, 0.0);
    float3 dyV = float3(0.0, 0.0, 0.0);
    float2 uvStepX = float2(0.0, 0.0);
    float2 uvStepY = float2(0.0, 0.0);
    float3 rayDX = float3(0.0, 0.0, 0.0);
    float3 rayDY = float3(0.0, 0.0, 0.0);
#endif
    // P7-03: sky/far-plane early-out. Stock resolved this to cascadeWeights == 0 ->
    // shadow coord (0,0,1) reversed-Z / (0,0,0) GL -> always-passing hardware compare ->
    // 1.0 -> lerp(_LightShadowData.r, 1.0, 1.0) == 1.0. Identical result, no taps.
    #if defined(UNITY_REVERSED_Z)
        UNITY_BRANCH if (zdepth <= 0.0) return fixed4(1.0, 1.0, 1.0, 1.0);
    #else
        UNITY_BRANCH if (zdepth >= 1.0) return fixed4(1.0, 1.0, 1.0, 1.0);
    #endif

    // sample the cascade the pixel belongs to
    wpos = mul(unity_CameraToWorld, float4(vpos,1));
#endif
#if defined(SHADOWS_SPLIT_SPHERES) && !defined(SHADOWS_SINGLE_CASCADE)
    // BRC 2026-12-14: split-sphere (StableFit) weights + linear-in-radius
    // outer-10% blend into the next cascade (A3 2026-12-16: narrowed from 15%).
    // blendFactor stays 0 when there is no valid next sphere (cascade 3, or
    // cascade 1 on 2-cascade tiers where radii 2/3 are 0).
    half cascadeBlend = 0.0h;
    fixed4 nextCascadeWeights = fixed4(0.0, 0.0, 0.0, 0.0);
    fixed4 cascadeWeights = getCascadeWeightsAndBlend_splitSpheres(wpos.xyz, cascadeBlend, nextCascadeWeights);
#else
    fixed4 cascadeWeights = GET_CASCADE_WEIGHTS(wpos, vpos.z);
#endif
    // P7-03: beyond-shadowDistance early-out (see header note). No cascade covers this
    // fragment -> stock returned 1.0 after the cascade transform + the 9-tap PCF.
    // SHADOWS_SINGLE_CASCADE is excluded: getShadowCoord_SingleCascade() ignores
    // cascadeWeights, so the weights say nothing about what would have been sampled.
#if !defined(SHADOWS_SINGLE_CASCADE)
    UNITY_BRANCH if (dot(cascadeWeights, fixed4(1.0, 1.0, 1.0, 1.0)) < 0.5)
        return fixed4(1.0, 1.0, 1.0, 1.0);
#endif
    // V2 (2026-12-15, fixed 2026-12-16): cascade-texel-scaled receiver-side normal offset.
    // Reconstruct the world normal from depth (perspective gameplay only),
    // then shift wpos along it BEFORE getShadowCoord (and reuse the shifted
    // wpos for the blend tap). Ortho/stereo keep the stock coordinate.
    // sunDirV2 is the explicit sun direction (Unity does NOT bind
    // _WorldSpaceLightPos0 in this pass); worldNormalV2/viewNormalV2/uvYSignV2
    // are reused below by the terminator and contact shadows.
    float3 sunDirV2 = (_BRC_SunDir.w > 0.5) ? _BRC_SunDir.xyz : float3(0.0, 1.0, 0.0);
#if !defined(STEREO_CUBEMAP_RENDER_ON)
    float3 worldNormalV2 = float3(0.0, 1.0, 0.0);
    float3 viewNormalV2 = float3(0.0, 1.0, 0.0);
    float uvYSignV2 = 0.5;
    float sunNdlV2 = 0.0;
    UNITY_BRANCH if (unity_OrthoParams.w < 0.5)
    {
        // A2 (2026-12-16): hybrid 0-tap derivative normal (4 depth taps only
        // around silhouettes) -- see BRCReconstructWorldNormalFromDepth.
        worldNormalV2 = BRCReconstructWorldNormalFromDepth(i, vpos, dxV, dyV, uvStepX, uvStepY, rayDX, rayDY, viewNormalV2, uvYSignV2);
        // A1 (2026-12-16): one dot() shared by the receiver bias ramps and the
        // contact-shadow gate / march (no duplicate dot()).
        sunNdlV2 = dot(worldNormalV2, sunDirV2);
        float sqRadiusV2 = 0.0;
    #if defined(SHADOWS_SPLIT_SPHERES) && !defined(SHADOWS_SINGLE_CASCADE)
        sqRadiusV2 = dot(cascadeWeights, unity_ShadowSplitSqRadii);
    #endif
        wpos.xyz = BRCApplyReceiverNormalBias(wpos.xyz, worldNormalV2, sunDirV2, sqRadiusV2, sunNdlV2);
    }
#endif
    float4 coord = GET_SHADOW_COORDINATES(wpos, cascadeWeights);

    float3 receiverPlaneDepthBias = 0.0;
#ifdef UNITY_USE_RECEIVER_PLANE_BIAS
    // Reveiver plane depth bias: need to calculate it based on shadow coordinate
    // as it would be in first cascade; otherwise derivatives
    // at cascade boundaries will be all wrong. So compute
    // it from cascade 0 UV, and scale based on which cascade we're in.
    float3 coordCascade0 = getShadowCoord_SingleCascade(wpos);
    float biasMultiply = dot(cascadeWeights,unity_ShadowCascadeScales);
    receiverPlaneDepthBias = UnityGetReceiverPlaneDepthBias(coordCascade0.xyz, biasMultiply);
#endif

    // A3 (2026-12-16): cascade-adaptive C1-continuous kernels on ALL APIs --
    // deterministic, zero speckle/noise/shimmer, no texel-wrap sawtooth.
    // Split-sphere layouts: the close foreground (cascades 0 & 1, 0-15 m,
    // >98% warp-coherent) keeps the crisp centered 9-tap kernel; the mid/far
    // cascades (2 & 3, 15-50 m) use the 5-tap quincunx kernel (4 fewer
    // hardware comparisons per pixel on the majority of the screen). Single-
    // cascade layouts keep the 9-tap kernel and take the lighter 5-tap on Low
    // (pcfMode < 0.5).
    half shadow;
#if defined(SHADOWS_SINGLE_CASCADE)
    UNITY_BRANCH if (_BRC_ShadowV2Params.z >= 0.5)
        shadow = BRCSampleShadowmap_PCF9TapCentered(coord, receiverPlaneDepthBias);
    else
        shadow = BRCSampleShadowmap_PCF5TapQuincunx(coord, receiverPlaneDepthBias);
#else
    UNITY_BRANCH if (cascadeWeights.x + cascadeWeights.y > 0.5)
        shadow = BRCSampleShadowmap_PCF9TapCentered(coord, receiverPlaneDepthBias);
    else
        shadow = BRCSampleShadowmap_PCF5TapQuincunx(coord, receiverPlaneDepthBias);
#endif
    shadow = lerp(_LightShadowData.r, 1.0f, shadow);

#if defined(SHADOWS_SPLIT_SPHERES) && !defined(SHADOWS_SINGLE_CASCADE)
    // BRC V2: sphere-based cascade blending for StableFit (linear-in-radius
    // outer 10% since A3). Only the thin ring enters the branch (blendFactor >
    // 0.001), so most pixels skip the second kernel. The helper already
    // guaranteed nextCascadeWeights is one-hot and that the next sphere exists,
    // so 2-cascade tiers never blend cascade 1 into a zero-radius cascade 2.
    // A3 (2026-12-16): the secondary tap is the 5-tap quincunx kernel (5 taps
    // instead of 9) and samples with the same receiver-biased wpos.
    UNITY_BRANCH if (cascadeBlend > 0.001h)
    {
        float4 nextCoord = getShadowCoord(wpos, nextCascadeWeights);
        half nextShadow = BRCSampleShadowmap_PCF5TapQuincunx(nextCoord, receiverPlaneDepthBias);
        nextShadow = lerp(_LightShadowData.r, 1.0f, nextShadow);
        shadow = lerp(shadow, nextShadow, cascadeBlend);
    }
#endif

    // V2 (2026-12-15, updated 2026-12-16): screen-space contact shadows
    // (Ultra & High only). The geometric backface terminator that used to
    // live here (driven by the depth-reconstructed worldNormalV2) was removed
    // 2026-12-16: on flat oblique faces the 1-px depth-normal flips with
    // depth-buffer quantization/MSAA resolve and produced moire dots and
    // frame-to-frame flicker at grazing angles. The exact, view-independent
    // geometric backface terminator now runs in Reptile_Ambient
    // Environment*.shader using the true interpolated mesh vertex normal in
    // FP32, gated on _BRC_ShadowV2Params.w.
    // Contact shadows use the POSITIVE viewDepthV2 = vpos.z (+Z forward) and
    // the UNBIASED vpos; unset strength/sun are identity.
    // A1 (2026-12-16): already-shadowed early-out. contactShadow is always
    // >= minPossibleContact = lerp(_LightShadowData.r, 1.0, 1.0 - strength),
    // so when shadow <= minPossibleContact the contact block cannot change
    // min(shadow, contactShadow): skip the projection matmuls + all 4 depth
    // taps. The +0.002h margin absorbs fp16 rounding.
#if !defined(STEREO_CUBEMAP_RENDER_ON)
    half minPossibleContact = lerp((half)_LightShadowData.r, 1.0h, 1.0h - (half)_BRC_ShadowV2Params.x);
    UNITY_BRANCH if (unity_OrthoParams.w < 0.5
        && _BRC_ShadowV2Params.x > 0.01
        && _BRC_ShadowV2Params.z >= 0.5
        && _BRC_SunDir.w > 0.5
        && _BRC_WorldShadowFadeParams.y > 0.01
        && vpos.z > 0.05
        && vpos.z <= _BRC_WorldShadowFadeParams.y
        && sunNdlV2 >= -0.03
        && shadow > minPossibleContact + 0.002h)
    {
        float viewDepthV2 = vpos.z;
        half contactVis = BRCComputeContactShadow(vpos, viewNormalV2, sunDirV2, viewDepthV2, uvYSignV2, sunNdlV2);
        half contactShadow = lerp((half)_LightShadowData.r, 1.0h, lerp(1.0h, contactVis, (half)_BRC_ShadowV2Params.x));
        shadow = min(shadow, contactShadow);
    }
#endif

    // Blend between shadow cascades if enabled
    //
    // Legacy range-based path: not working yet with split spheres, and no need
    // when 1 cascade (kept disabled; split spheres use the block above instead).
#if UNITY_USE_CASCADE_BLENDING && !defined(SHADOWS_SPLIT_SPHERES) && !defined(SHADOWS_SINGLE_CASCADE)
    half4 z4 = (float4(vpos.z,vpos.z,vpos.z,vpos.z) - _LightSplitsNear) / (_LightSplitsFar - _LightSplitsNear);
    half alpha = dot(z4 * cascadeWeights, half4(1,1,1,1));

    UNITY_BRANCH
        if (alpha > 1 - UNITY_CASCADE_BLEND_DISTANCE)
        {
            // get alpha to 0..1 range over the blend distance
            alpha = (alpha - (1 - UNITY_CASCADE_BLEND_DISTANCE)) / UNITY_CASCADE_BLEND_DISTANCE;

            // sample next cascade
            cascadeWeights = fixed4(0, cascadeWeights.xyz);
            coord = GET_SHADOW_COORDINATES(wpos, cascadeWeights);

#ifdef UNITY_USE_RECEIVER_PLANE_BIAS
            biasMultiply = dot(cascadeWeights,unity_ShadowCascadeScales);
            receiverPlaneDepthBias = UnityGetReceiverPlaneDepthBias(coordCascade0.xyz, biasMultiply);
#endif

            half shadowNextCascade = UnitySampleShadowmap_PCF3x3(coord, receiverPlaneDepthBias);
            shadowNextCascade = lerp(_LightShadowData.r, 1.0f, shadowNextCascade);
            shadow = lerp(shadow, shadowNextCascade, alpha);
        }
#endif

    return shadow;
}
ENDCG


// ----------------------------------------------------------------------------------------
// Subshader for hard shadows:
// Just collect shadows into the buffer. Used on pre-SM3 GPUs and when hard shadows are picked.

SubShader {
    Tags{ "ShadowmapFilter" = "HardShadow" }
    Pass {
        ZWrite Off ZTest Always Cull Off

        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag_hard
        #pragma multi_compile_shadowcollector

        inline float3 computeCameraSpacePosFromDepth(v2f i, float zdepth)
        {
            return computeCameraSpacePosFromDepthAndVSInfo(i, zdepth);
        }
        ENDCG
    }
}

// ----------------------------------------------------------------------------------------
// Subshader for hard shadows:
// Just collect shadows into the buffer. Used on pre-SM3 GPUs and when hard shadows are picked.
// This version does inv projection at the PS level, slower and less precise however more general.

SubShader {
    Tags{ "ShadowmapFilter" = "HardShadow_FORCE_INV_PROJECTION_IN_PS" }
    Pass{
        ZWrite Off ZTest Always Cull Off

        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag_hard
        #pragma multi_compile_shadowcollector

        inline float3 computeCameraSpacePosFromDepth(v2f i, float zdepth)
        {
            return computeCameraSpacePosFromDepthAndInvProjMat(i, zdepth);
        }
        ENDCG
    }
}

// ----------------------------------------------------------------------------------------
// Subshader that does soft PCF filtering while collecting shadows.
// Requires SM3 GPU.

Subshader {
    Tags {"ShadowmapFilter" = "PCF_SOFT"}
    Pass {
        ZWrite Off ZTest Always Cull Off

        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag_pcfSoft
        #pragma multi_compile_shadowcollector
        #pragma target 3.0

        inline float3 computeCameraSpacePosFromDepth(v2f i, float zdepth)
        {
            return computeCameraSpacePosFromDepthAndVSInfo(i, zdepth);
        }
        ENDCG
    }
}

// ----------------------------------------------------------------------------------------
// Subshader that does soft PCF filtering while collecting shadows.
// Requires SM3 GPU.
// This version does inv projection at the PS level, slower and less precise however more general.

Subshader{
    Tags{ "ShadowmapFilter" = "PCF_SOFT_FORCE_INV_PROJECTION_IN_PS" }
    Pass{
        ZWrite Off ZTest Always Cull Off

        CGPROGRAM
        #pragma vertex vert
        #pragma fragment frag_pcfSoft
        #pragma multi_compile_shadowcollector
        #pragma target 3.0

        inline float3 computeCameraSpacePosFromDepth(v2f i, float zdepth)
        {
            return computeCameraSpacePosFromDepthAndInvProjMat(i, zdepth);
        }
        ENDCG
    }
}

Fallback Off
}

// 2026-12-14 opt-w2: G5 shadow-collector cleanup (see header notes 7-9) -- same
// cache-bust reason as the common_game_shaders set: forces Unity to recompile this
// source instead of reusing the per-source cached payload.
// 2026-12-15 split-sphere one-hot fix (header note 10) -- cache-bust comment.
// 2026-12-15 Shadow & Dynamic Illumination V2 (header V2-1..V2-4): depth-normal
// reconstruction + cascade-texel receiver bias + linear-in-radius blending +
// tier-adaptive 13-tap Ultra kernel + screen-space contact shadows -- cache-bust.
// 2026-12-16 Track A (A1-A3): already-shadowed contact early-out + 4-step
// early-break march, hybrid 0-tap ddx/ddy depth-normal fast path with silhouette
// fallback, cascade-adaptive 9-tap/5-tap quincunx PCF + tighter 10% blend ring
// with ring-only sqrt -- cache-bust.
