# Architecture

A technical overview of how the Android port is put together. Read this if you
want to understand *why* the conversion works, or if you are debugging it.

---

## Table of Contents

- [1. Rendering: Built-in RP + PPv2 + 49 shaders](#1-rendering-built-in-rp--ppv2--49-shaders)
- [2. Asset loading: thin APK + external bundles](#2-asset-loading-thin-apk--external-bundles)
- [3. Input: Rewired + Android shim](#3-input-rewired--android-shim)
- [4. Animation: DynamicBone 120 Hz interpolation](#4-animation-dynamicbone-120-hz-interpolation)
- [5. Storage: atomic saves](#5-storage-atomic-saves)
- [6. On-device UX: setup screen + SAF importer](#6-on-device-ux-setup-screen--saf-importer)
- [7. The converter, `brc-android-convert` v1.2.0](#7-the-converter-brc-android-convert-v120)
- [8. Build pipeline](#8-build-pipeline)

---

## 1. Rendering: Built-in RP + PPv2 + 49 shaders

### Pipeline

The game uses the **Built-in Render Pipeline**, not URP/HDRP, with the **Unity
Post Processing Stack v2** (`Unity.Postprocessing.Runtime`) and a custom
screen-space shadow path. All three must be reproduced.

### The 48 clean-room shaders

`unity/Assets/AssetBundles/common_game_shaders/Shader/` holds 48 shaders written
from scratch for **OpenGL ES 3.0 / Vulkan**. They are behavioural
re-implementations, not ports of source code — the original shipped compiled
DXBC bytecode only.

| Family | Count | Notes |
|---|---:|---|
| `Reptile/Ambient Environment*` | 9 | World lighting core: Environment, Cutout, Glass, Transparent, Decal, plus 3 `No Lightmap` variants and `UV Move`. Samples baked shadow masks through UV1 × `unity_LightmapST`. |
| `Reptile/Ambient Character*` / cel family | 8 | Character shading: `Ambient Character`, `CelShader`, `celShaderAlphaCutoff`, `celShaderWithOutline` + `Rim` + `GPUInstancing`. The outline pass keeps `Cull Front` / `ZWrite On`. |
| Graffiti / dissolve | 9 | `Unlit/SwirlShader`, `DreamSwirlShader`, `MarkerShineShader`, `Shader Forge/DisolveEffect*` (3), `Reptile/Unlit_ED Swirl`, `Empty ED Swirl`, `Custom/Outline` |
| Effects | 6 | `ExplosionShader`, `Water`, `Osaka Blink`, `Osaka Fog`, `ReptileLensFlare`, `SunFlareReplacement` / `SunFlareSimple` |
| Sky | 2 | `Skybox/Panoramic`, `Skybox/XboxSeriesPanoramic` — include the HDR decode `w * (a - 1) + 1` |
| UI / utility | 8 | `Minimap`, `MapPins`, `Light`, `AlwaysVisible`, `Sprite Sheet Animation`, `collectableShader`, `collectableShineShader`, `ScreenWorldSpace` |
| Third-party interfaces | 6 | EasyDecal ×2, Graphy ×2, ProBuilder ×2 — thin re-implementations of documented interfaces |

Shared properties across the Ambient family:

- `#pragma multi_compile_local _ _BRC_EMISSION` — a null `_Emission` texture
  fetch is skipped, which matters on the ~85 % of surfaces that have no emission
  map.
- `LOD_FADE_CROSSFADE` + `UNITY_APPLY_DITHER_CROSSFADE` for smooth LOD swaps.
- Half/fixed precision on fragment-local lighting math, full `float` on
  positions, UVs, shadow coordinates and depth.
- Dual programs (`[9, 18]` = GLES3Plus + Vulkan) in a single bundle payload.

### `Hidden/BRC-ScreenSpaceShadows`

`unity/Assets/Shaders/Hidden_BRC-ScreenSpaceShadows.shader` replaces Unity's
built-in screen-space shadow collection. It implements the exact four
subshader/pass contract the Built-in RP requires (`HardShadow`,
`HardShadow_FORCE_INV_PROJECTION_IN_PS`, `PCF_SOFT`,
`PCF_SOFT_FORCE_INV_PROJECTION_IN_PS`) with the V2 collector:

- 0-tap quad-derivative depth-normal reconstruction with a silhouette-safe
  fallback, plus receiver-side normal bias scaled per cascade texel.
- Cascade-adaptive PCF — 9-tap on cascades 0–1, 5-tap quincunx on cascades 2–3,
  with a narrowed 10% cascade blend ring.
- 4-step screen-space contact shadows with an already-shadowed early-out and
  distance fade-out.
- Backface shadow-fetch skips on the lightmapped `Ambient Environment*`
  shaders and a vertex-normal backface terminator.
- Dual GLES3/Vulkan program set.

Dynamic character illumination lives in `Reptile/Ambient Character` (per-pixel
world shadow receiving through the raw shadow map, stage-palette cel rim and
hemisphere shadow volume). Ultra keeps full `4096 / 4-cascade / 50 m / 8× MSAA`
quality while tiny-prop and crowd shadow pruning trims GPU cost.

It is wired through `GraphicsSettings.asset`:
`m_ScreenSpaceShadows.m_Mode = 2` (custom) → this shader.

### Cascade tuning

`ProjectSettings/QualitySettings.asset` drives the cascade splits, tuned so the
first cascade is not wasted behind the camera:

| Preset | MSAA | Shadow res | Cascades | Distance | Split |
|---|---:|---|---:|---:|---|
| Ultra | 8× | Very High (4096) | 4 | 50 m | `0.12 / 0.30 / 0.58` |
| High | 4× | High (2048) | 4 | 35 m | `0.12 / 0.32 / 0.60` |
| Medium | 2× | High (2048) | 2 | 25 m | `0.25` |
| Low | 0× | Medium | 1 | 25 m | — |

Runtime bias is normalised per stage (`shadowBias ≈ 0.04`,
`shadowNormalBias ≈ 0.18`) and hard-shadow lights are upgraded to soft at stage
init so grazing-angle geometry stops shimmering.

---

## 2. Asset loading: thin APK + external bundles

```text
APK  assets/Assets/common_game_shaders      ← 1.09 MB, Stored (0% compression)
     assets/bin/Data/…                      ← Unity runtime + our AndroidPort only
     (NO .fods, NO textures, NO meshes, NO music, NO levels)

device  /sdcard/Android/data/red.cyberhead.brc/files/
        ├── Assets/        85 converted bundles + brc_asset_version.json
        ├── Languages/     9 × .fods  (user-supplied)
        └── SaveData/      …
```

### Why `common_game_shaders` lives in the APK

The 48 shaders are tightly coupled to the APK's C# — the outline pass name, the
GPU-instancing variant collection and the screen-space shadow shader all change
together. Shipping them **inside** the APK means:

- the converter never has to ship or download a shader binary;
- a stale on-device copy can never shadow a newer APK;
- users cannot hit a shader/APK version mismatch.

`AndroidContent.ShouldPreferApkShaders()` gives the APK copy priority, with a
`Assets/.use_external_shaders` marker as a developer escape hatch and automatic
fallback when the APK copy is somehow missing.

### `AndroidAssets` / `AndroidContent` / `Assets`

- `AndroidAssets : Assets` enumerates `persistentDataPath/Assets/` (dev overrides
  win by bundle name), loads plain files synchronously and bundles
  asynchronously via `UnityWebRequestAssetBundle`.
- `AndroidContent` extracts the 9 `.fods` on first boot when they ship inside the
  APK, resolves readable paths, and validates the installed set in <5 ms:
  85 external bundles + `common_game_shaders` + `English.fods` +
  `brc_asset_version.json` with `bundleCount == 86` and
  `shaderAbiVersion == 855d139bfe5014e3` (v1.0.0's `56aec816bd002be3` remains
  accepted for seamless in-place upgrades).
- `IsIgnoredBundleFile()` filters `*.manifest`, `*.meta`, dot files, `.json`
  and `.tmp` so converter metadata never registers as a phantom 87th bundle.

---

## 3. Input: Rewired + Android shim

The original game reads input through **Rewired**. That stays the live path.
The port adds:

- `GameInput` — Android-only self-healing around Rewired:
  - canonical Y-invert restoration for full-axis left-stick bindings,
  - pause/slide/boost D-pad bleed guards (a hat-axis deflection can otherwise
    look like an analog trigger),
  - split-axis save/load persistence so a D-Pad-Down Dance remap survives a
    relaunch,
  - touch-camera gating (a touchscreen drag must not orbit the camera).
- `AndroidGamepadInput` — a legacy-`Input` fallback used when Rewired has no
  joystick or the pad is unrecognised: button map (`ButtonStart = 10`,
  `ButtonLT = 6`, `ButtonRT = 7`, `ButtonL3 = 8`), radial deadzone, D-pad-as-
  phone-cursor with frame-stable edges, cached axis-name strings (zero
  allocations per frame), rumble via `Handheld.Vibrate`.
- `VirtualAndroidInput` / `IAndroidInputSource` — the injection seam behind the
  on-screen touch overlay (`AndroidTouchOverlay` / `AndroidTouchSettings`):
  floating stick, look pad, context-aware buttons, `TOUCH OVERLAY: AUTO /
  ALWAYS ON / OFF`, `WITH CONTROLLER: DISABLE TOUCH / ALLOW TOUCH`, opacity, size
  and look sensitivity under **Options → Game → Touch Controls**. Button edges
  use two-phase exactly-once tracking — `FixedUpdate` polls deduplicate per
  `Time.fixedTimeAsDouble` step; `Update`/`LateUpdate` polls deduplicate per
  `Time.frameCount` — so fixed-step checks (JUMP, SLIDE, TRICK, STYLE, DANCE,
  spray start) see a touch press on non-ground surfaces without double-firing
  across multiple fixed steps or paused menus. There is no dedicated touch WALK
  button: analog stick tilt already controls walk/run speed.
- Graffiti touch input (`GraffitiGame` + `AndroidTouchOverlay`) supports **both**
  direct touch line-dragging (fingers projected through the spray camera onto
  active spray nodes, working even with the touch overlay off or a controller
  connected) and a compact bottom-left on-screen Graffiti stick (`StickGraffiti`,
  clear of all left-side spray targets at 16:9 / 20:9 / 21:9 / 4:3); overlay
  touch ownership (`IsTouchCapturedByOverlay` / `IsFingerOwnedByOverlay`) keeps
  stick touches from hijacking swipe aim.

Per-frame cost is zero-allocation by construction: no `GetJoystickNames()`
string churn, no per-frame dictionary lookups.

---

## 4. Animation: DynamicBone 120 Hz interpolation

`DynamicBone` (hair, cuffs, cloth) runs a stock **60 Hz Verlet solver**. On a
120 Hz panel that means visible stepping.

The port keeps the solver **bit-identical** (`m_Position` / `m_PrevPosition`
unchanged) and adds zero-allocation per-particle render interpolation:

- `m_SimPrevPos` / `m_SimCurrPos` / `m_RenderPosition` / `m_HasInterpState`;
- root particle 0 pins to the live animated transform;
- children interpolate with `alpha = Clamp01(m_Time * m_UpdateRate)` and are
  re-projected onto `m_RestLength * m_ObjectScale`;
- all reset / uncull paths collapse the segment so it cannot streak.

`DynamicBoneManager` centralises simulation: distance culling, struct particle
arrays, a per-frame world cache for `DynamicBoneCollider`, and full-rate
simulation for visible non-player chains.

---

## 5. Storage: atomic saves

`StorageAndroid : StorageWindows` keeps the game's `SaveData/*.br*` format but
makes every write crash-safe:

1. serialise to a temp file next to the destination;
2. `Flush(true)` to force it to disk;
3. `File.Replace` with a `.bak` sidecar;
4. on failure, restore from `.bak` and re-stage.

Two Android-specific realities are handled explicitly:

- **The serializer closes the stream.** Both shipped serializers (`RawDataSerializer`,
  `CompressedGameSaveDataSerializer`) dispose the caller's `FileStream`, so a
  naive `Flush` throws `ObjectDisposedException`. The port detects this and
  reopens the staged file without truncating (`FileMode.Open`) to keep the
  durability guarantee.
- **FUSE/sdcardfs quirks.** `File.Replace` can throw `IOException` /
  `NotImplementedException`; the fallback only runs when both files still exist,
  so a partially completed replace can never destroy the only good save.

`AStorage` adds a `queueLock` + `AutoResetEvent` so the transaction thread is
safe against `OnApplicationPause` flushes.

---

## 6. On-device UX: setup screen + SAF importer

### Setup screen

`Bootstrap` calls `AndroidSetupScreen.WaitUntilAssetsReadyAsync()` before
`LoadSceneAssets(intro)`. When the assets are already valid, it returns in **0
frames** — no flash, no delay. When they are missing or mismatched, it presents
a gamepad + touch card with **Import folder** / **Import ZIP** buttons and live
progress.

### SAF importer

`BrcSafImporter.java` + `BrcSafPickerActivity.java` are **pure framework**
(API 24+, no AndroidX, no Maven dependencies, builds fully offline):

- **Folder** — `ACTION_OPEN_DOCUMENT_TREE` + `DocumentsContract` tree walk.
- **ZIP** — `ACTION_OPEN_DOCUMENT` + `ZipInputStream` with zip-slip protection.
- Every file is written as `<name>.brctmp` then renamed, so a cancel or a crash
  never publishes a partial file.
- Progress (`filesCopied` / `filesTotal` / `bytesCopied` / `currentFile`) is
  polled from C# through `AndroidSafImporter.PollStatus()`.
- `BrcSafPickerActivity` is **not exported**, so no other app can drive it.

That is why the APK declares **no** storage permission — the SAF grant is
per-file/per-tree and lives entirely inside the system picker.

### Options → Game / Video additions

- **Touch Controls** sits in **Options → Game** alongside **Back Up Saves** /
  **Restore Saves**, with debounced gamepad navigation.
- **Frame Rate** (`60 FPS` / display max) is its own row in **Options → Video**,
  separate from **Resolution**.

---

## 7. The converter, `brc-android-convert` v1.2.0

A standalone Python package that re-targets the **stock GOG Windows bundles**
for the already-shipped Android player.

### Why it can work at all

The Android player is built with Unity **`2021.3.27f1`** — the exact same engine
as GOG `1.0.19975`. That gives **byte-level TypeTree compatibility**, so a
Windows bundle can be re-serialised for Android without a Unity Editor. GOG
`1.0.20385` (`2021.3.20f1`) shares the bundle layout, CAB names and shader set,
so it works too.

### Pipeline (per bundle)

| Stage | What happens |
|---|---|
| **Shaders** | Every embedded `Shader` whose name is one of the 48 canonical CGS exports is stripped and the material repointed at `common_game_shaders` by `{CAB, pathID}`. Engine/UPM shaders are transplanted from the donor pack with full variant sets. |
| **Textures** | Decode BC7/DXT1/DXT5/BC4/BC5/RGBA/R8 → RGBA8, re-encode to **ASTC 4×4** (graffiti, UI, SDF fonts, normals), **ASTC 6×6** (world albedo), or lossless **RGBA32** (tiny LUTs). Mip chains are rebuilt; `Alpha8` PPv2 LUTs become exact `RGBA32`. |
| **Audio** | `AudioClip` headers are retuned for the mobile RAM budget while the FSB5 Vorbis payload stays **byte-identical**. |
| **Materials** | `_BRC_EMISSION` is synced 1:1 with the `_Emission` PPtr, and GPU instancing is enabled on a 25-material allowlist. |
| **Meshes** | Render-only meshes are cleared (`m_IsReadable = False`) — but **818/818 EasyDecal `Decal Mesh*` stay readable**, along with every `MeshCollider`, `SkinnedMeshRenderer` and particle-shape mesh, because EasyDecal's `BoxProjector` reads vertices at runtime. |
| **Stamp** | `brc_asset_version.json` records bundle counts, per-bundle hashes, the shader ABI and `commonGameShadersBundledInApk`. |

### The donor pack

The old workflow needed a **1.09 GiB** directory of Android-built bundles just to
borrow the engine shaders. v1.2.0 replaces that with a **5.27 MiB** zip
containing:

- 51 Unity built-in / UPM `Shader` typetrees (`Standard` with 433 combos,
  `Particles/Standard Unlit`, `Skybox/*`, `Nature/Terrain/*`,
  `Legacy Shaders/*`, `TextMeshPro/*`, `Hidden/PostProcessing/*` ×24),
- 12 PPv2 `ComputeShader`s,
- 2 deduplicated override copies for the 36-combo
  `Particles/Standard Unlit` (`_ALPHATEST_ON`) variant set,
- the CGS catalogue (CAB name, ABI `855d139bfe5014e3`, 48 canonical
  `{name → pathID}` entries),
- a false-only mesh-readability map (8 combined bundles + 7,480 mesh names).

Binary typetree fields are stored as raw `.bin` blobs with a tagged encoder, so
the round-trip is **bit-identical** to the source object bytes. `m_Dependencies`
PPtrs are re-resolved **against the target file** on transplant, so an Android
donor's `Resources/unity_builtin_extra` reference (external #18) becomes the GOG
bundle's #16.

The exporter **hard-fails** if any canonical CGS name or any `Reptile/*` shader
would be packed. Only engine shaders are redistributed.

### Verification

`verify_output.py` re-derives every mip chain's size and compares it against the
real payload, checks shader coverage per bundle, checks that every material's
`m_ValidKeywords` is covered by a compiled variant combo, checks combined-mesh
readability, and checks the version stamp hashes. A clean 86-bundle run reports
**963 PASS / 0 FAIL**.

---

## 8. Build pipeline

```text
BRC/Android/Rebuild All 86 AssetBundles for Android
  └─ AssetBundleBuild[] (explicit, name-keyed)  ──▶ builds/AndroidAssetBundles/
      • 86 bundles with exact depot names
      • ChunkBasedCompression, BuildTarget.Android
      • 12 scene bundles carry BuildPlayer-<Scene>
      • scene .meta guard: scenes must be unmarked on disk
  └─ --export-donor-pack                        ──▶ brc-android-donor-pack.zip

BRC/Android/Build Playtest APK
  └─ ConfigureForAndroid(development: false)
      • IL2CPP / arm64-v8a / Vulkan+GLES3 / minSdk 24 / targetSdk 33
      • Il2CppCodeGeneration.OptimizeSize
      • cascaded + 32-bit shadow maps (all tiers)
  └─ IPostGenerateGradleAndroidProject (AndroidManifestGameMode)
      • isGame, appCategory="game", game_mode_config.xml
      • strip .fods, add noCompress entries, remove INTERNET
  └─ verify boot.config has no gfx-disable-mt-rendering=1
                                                ──▶ builds/brc-playtest.apk (~27.8 MiB)
```

The bundle-name map is **explicit** rather than derived from the in-memory
AssetDatabase: in batchmode the bundle-name reverse index is empty, which
silently produces a null manifest otherwise.

Builds are reproducible: two independent builds of the same input produce
byte-identical bundles.

The whole pipeline is available as one headless command:
`scripts/build-from-gog.sh` chains the AssetRipper 2.0.0 export, the clean-room
overlay, the Track B patches, the 86-bundle rebuild, the APK build and an
optional `apksigner` verification. See [`BUILDING.md`](BUILDING.md).
