# Track B Patchset — Manifest & Status

This directory holds the **Track B** clean-room patchset for the Bomb Rush
Cyberfunk Android port.

**Status: ✅ Generated & Verified (2026-12-17, v1.1.1 hotfix refresh — baseline: GOG `1.0.20385` Patch 3, AssetRipper 2.0.0).**

This directory holds **11 unified patch files covering 107 modified game files**
(96 `Assembly-CSharp` files incl. 9 Patch 3 GOG Galaxy `#if !UNITY_ANDROID`
guards, 9 `ProjectSettings/*` files, `Packages/manifest.json`, and
`Assets/MonoBehaviour/coreAssetBundleCollection.asset`), verified with
**zero-fuzz `git apply --check`** on a fresh AssetRipper 2.0.0 `1.0.20385`
export and a clean Unity `2021.3.27f1` Android batchmode compile (**0
`error CS`**, **0 `Shader error`** after `FixWindowsOnlyPlugins.Apply`).
The v1.1.1 hotfix refreshed **2** of those files (`GraffitiGame.cs` in
`02-input.patch` and `ProjectSettings.asset` in `09-projectsettings.patch`) —
same 11 patches / 107 files.

None of the original source files are redistributed here: they are derived from
a decompilation of Team Reptile's commercial `Assembly-CSharp.dll`. See
[`../docs/CLEANROOM.md`](../docs/CLEANROOM.md) for the full IP reasoning.

---

## Why diffs and not whole files

`Assembly-CSharp.dll` is Team Reptile's proprietary game code. The port modifies
96 of its decompiled C# files.

- Publishing those 96 files verbatim would redistribute Team Reptile's code.
- Publishing only the **unified diff against a baseline you regenerate from your
  own copy** means the patchset contains **none** of the original code — only
  the lines we changed plus context. Without your own legally owned GOG install
  the patches are inert text.

The same logic applies to the 9 `ProjectSettings/*` files, `Packages/manifest.json`
and the single `MonoBehaviour` asset (`coreAssetBundleCollection.asset`).

---

## Why the baseline must be a fresh AssetRipper export

The patch baseline is **a fresh AssetRipper 2.0.0 export of GOG `1.0.20385`
(Patch 3)** — **not** the `ilspycmd` output in a `decompiled/` folder, and not
somebody else's export.

| | AssetRipper export | `ilspycmd` decompilation |
|---|---|---|
| What it produces | A **Unity project** that compiles | A **C# reference** for reading |
| File names | Asset export names (`Reptile/Player.cs`) | Assembly-relative (`Reptile/Player.cs` — similar) |
| C# shape | AssetRipper's own emitter | ILSpy's emitter |
| Formatting | AssetRipper style | ILSpy style |
| Compiles as a project | ✅ yes | ❌ no (`<Foo>d__` iterators, no `.meta`, no GUIDs) |

They are **different decompilers**. A diff between an AssetRipper file and an
`ilspycmd` file is 100 % noise — every line differs. The patch must diff
**AssetRipper-vs-AssetRipper**:

```text
fresh AssetRipper export  ──▶  overlay clean-room trees  ──▶  port the changes
            │                                                       │
            └───────────────── diff ────────────────────────────────┘
```

Only a diff taken between those two points applies cleanly to a third party's
own fresh export.

### A warning about determinism

AssetRipper exports are **not byte-deterministic** across runs or versions. A
patch generated against maintainer A's export may not apply cleanly to
maintainer B's export if the AssetRipper version differs. Builders should:

1. Pin AssetRipper **2.0.0** (`ScriptExportMode=Hybrid`, `BundledAssetsExportMode=GroupByBundleName`, `ScriptContentLevel=Level2`, `ScriptLanguageVersion=CSharp9_0`, `ShaderExportMode=Dummy`).
2. Generate the baseline from the same GOG build (**`1.0.20385`** Patch 3).
3. Apply in order with `git apply --check "$p" && git apply "$p"` (or use `scripts/build-from-gog.sh`).

---

## Patch Files (11 patches, 107 files — GOG `1.0.20385` baseline)

| Patch | Files | Scope |
|---|---:|---|
| `01-platform.patch` | 12 | `APlatform`, `Bootstrap`, `Core`, `GogGalaxyManager` + 8 Patch 3 GOG Galaxy files (`#if !UNITY_ANDROID`) |
| `02-input.patch` | 10 | `GameInput`, `InputSelectionRowController`, `InputSettings`, `OptionsMenuInputTab`, `RewiredControllerHandler`, `RewiredStructUtility`, `SettingsData`, `GraffitiGame`, `OptionsMenu`, `PauseMenu` |
| `03-asset-loading.patch` | 10 | `Assets`, `BaseModule`, `StageManager`, `SwitchStageInstruction`, `UnloadSceneInstruction`, `AnimationAssetManager`, `CharacterLoader`, `GamePrefabLoader`, `MoveStyleLoader`, `SplashScreen` |
| `04-rendering-lifecycle.patch` | 10 | `AmbientManager`, `CharacterVisual`, `ExplosionMaterialData`, `Explosive`, `MapPin`, `Mapcontroller`, `PlayerPhoneCameras`, `SkyboxRotate`, `SunFlareGPU`, `SunGlare` |
| `05-animation.patch` | 2 | `DynamicBone`, `DynamicBoneCollider` |
| `06-storage-localization.patch` | 4 | `AStorage`, `FodsDocumentLoader`, `TextMeshProButtonGlyphFormatter`, `TextMeshProGameTextLocalizer` |
| `07-frame-pacing.patch` | 45 | `Boostpack`, `AudioManager`, `BaseGroundDetection`, `BasicEnemy`, `BirdBehaviour`, `Bullet`, `Car`, `CarVisualAudio`, `CarsMoveHandler`, `Collectable`, `GameplayCamera`, `GameplayUI`, `GrindLine`, `GrindLineAnimate`, `GroundDetection`, `MissileEnemy`, `MoveAlongHandler`, `MovementMotor`, `NPC`, `OptionsMenuVideoTab`, `Phone/MusicPlayerVisualizer`, `Pickup`, `Player`, `PoliceCaptainSniper`, `SniperCop`, `StageChunk`, `Statusbar`, `StreetLife`, `StreetLifeBehaviour`, `StreetLifeCluster`, `TransformMoveAlongHandler`, `UIManager`, `VideoSettings`, `VideoSettingsManager`, `WantedManager`, `WorldHandler`, `BouncingBoxWidget`, `CuffMissileEnemy`, `EnemyNavmeshMovement`, `GrindAbility`, `Phone/AppBombEater`, `Phone/MusicPlayerStatusPanel`, `Phone/UnreadIndicator`, `ScoreEncounter`, `WallrunLineAbility` |
| `08-rewired.patch` | 3 | `Rewired/InputManager`, `Rewired/Utils/ExternalTools`, `Rewired/Integration/UnityUI/RewiredStandaloneInputModule` |
| `09-projectsettings.patch` | 9 | `AudioManager`, `GraphicsSettings` (deterministic Android edits only, preserving export GUIDs), `MemorySettings`, `Physics2DSettings`, `ProjectSettings`, `ProjectVersion.txt` (`2021.3.27f1`), `QualitySettings`, `TimeManager`, `UnityConnectSettings` |
| `10-packages.patch` | 1 | `Packages/manifest.json` (`packages-lock.json` is regenerated by Unity) |
| `11-corecollection.patch` | 1 | `Assets/MonoBehaviour/coreAssetBundleCollection.asset` (`common_game_shaders` first; `GameVersion.asset` is already `1.0.20385`) |

> Note: `DanceAbility.cs`, `GrindNode.cs`, `RotateObject.cs`, `VertAbility.cs`,
> and `GameVersion.asset` are already up to date in GOG `1.0.20385` and require
> no patch. `EditorBuildSettings.asset` is intentionally unpatched so each
> export retains its own `Bootstrap.unity` GUID.

## Historical reference — `1.0.19975` file list (73 files, superseded)

This is the original Track A `1.0.19975` list, kept for historical context only.
The shipped patchset targets **`1.0.20385`** and covers the **96** modified
`Assembly-CSharp` files summarised in the patch table above; four files in this
list (`DanceAbility.cs`, `GrindNode.cs`, `RotateObject.cs`, `VertAbility.cs`)
are already up to date in `1.0.20385` and need no patch.

Paths are relative to `unity-project/Assets/Scripts/`.

| # | File |
|---:|---|
| 1 | `Assembly-CSharp/Boostpack.cs` |
| 2 | `Assembly-CSharp/DynamicBoneCollider.cs` |
| 3 | `Assembly-CSharp/DynamicBone.cs` |
| 4 | `Assembly-CSharp/Reptile/AmbientManager.cs` |
| 5 | `Assembly-CSharp/Reptile/APlatform.cs` |
| 6 | `Assembly-CSharp/Reptile/Assets.cs` |
| 7 | `Assembly-CSharp/Reptile/AStorage.cs` |
| 8 | `Assembly-CSharp/Reptile/AudioManager.cs` |
| 9 | `Assembly-CSharp/Reptile/BaseGroundDetection.cs` |
| 10 | `Assembly-CSharp/Reptile/BaseModule.cs` |
| 11 | `Assembly-CSharp/Reptile/BasicEnemy.cs` |
| 12 | `Assembly-CSharp/Reptile/BirdBehaviour.cs` |
| 13 | `Assembly-CSharp/Reptile/Bootstrap.cs` |
| 14 | `Assembly-CSharp/Reptile/Bullet.cs` |
| 15 | `Assembly-CSharp/Reptile/Car.cs` |
| 16 | `Assembly-CSharp/Reptile/CarsMoveHandler.cs` |
| 17 | `Assembly-CSharp/Reptile/CarVisualAudio.cs` |
| 18 | `Assembly-CSharp/Reptile/CharacterVisual.cs` |
| 19 | `Assembly-CSharp/Reptile/Collectable.cs` |
| 20 | `Assembly-CSharp/Reptile/Core.cs` |
| 21 | `Assembly-CSharp/Reptile/DanceAbility.cs` |
| 22 | `Assembly-CSharp/Reptile/ExplosionMaterialData.cs` |
| 23 | `Assembly-CSharp/Reptile/Explosive.cs` |
| 24 | `Assembly-CSharp/Reptile/FodsDocumentLoader.cs` |
| 25 | `Assembly-CSharp/Reptile/GameInput.cs` |
| 26 | `Assembly-CSharp/Reptile/GameplayCamera.cs` |
| 27 | `Assembly-CSharp/Reptile/GameplayUI.cs` |
| 28 | `Assembly-CSharp/Reptile/GrindLineAnimate.cs` |
| 29 | `Assembly-CSharp/Reptile/GrindLine.cs` |
| 30 | `Assembly-CSharp/Reptile/GrindNode.cs` |
| 31 | `Assembly-CSharp/Reptile/GroundDetection.cs` |
| 32 | `Assembly-CSharp/Reptile/InputSelectionRowController.cs` |
| 33 | `Assembly-CSharp/Reptile/InputSettings.cs` |
| 34 | `Assembly-CSharp/Reptile/Mapcontroller.cs` |
| 35 | `Assembly-CSharp/Reptile/MapPin.cs` |
| 36 | `Assembly-CSharp/Reptile/MissileEnemy.cs` |
| 37 | `Assembly-CSharp/Reptile/MoveAlongHandler.cs` |
| 38 | `Assembly-CSharp/Reptile/MovementMotor.cs` |
| 39 | `Assembly-CSharp/Reptile/NPC.cs` |
| 40 | `Assembly-CSharp/Reptile/OptionsMenuInputTab.cs` |
| 41 | `Assembly-CSharp/Reptile/OptionsMenuVideoTab.cs` |
| 42 | `Assembly-CSharp/Reptile/Phone/MusicPlayerVisualizer.cs` |
| 43 | `Assembly-CSharp/Reptile/Pickup.cs` |
| 44 | `Assembly-CSharp/Reptile/Player.cs` |
| 45 | `Assembly-CSharp/Reptile/PlayerPhoneCameras.cs` |
| 46 | `Assembly-CSharp/Reptile/PoliceCaptainSniper.cs` |
| 47 | `Assembly-CSharp/Reptile/RewiredControllerHandler.cs` |
| 48 | `Assembly-CSharp/Reptile/RewiredStructUtility.cs` |
| 49 | `Assembly-CSharp/Reptile/RotateObject.cs` |
| 50 | `Assembly-CSharp/Reptile/SettingsData.cs` |
| 51 | `Assembly-CSharp/Reptile/SkyboxRotate.cs` |
| 52 | `Assembly-CSharp/Reptile/SniperCop.cs` |
| 53 | `Assembly-CSharp/Reptile/StageChunk.cs` |
| 54 | `Assembly-CSharp/Reptile/StageManager.cs` |
| 55 | `Assembly-CSharp/Reptile/Statusbar.cs` |
| 56 | `Assembly-CSharp/Reptile/StreetLifeBehaviour.cs` |
| 57 | `Assembly-CSharp/Reptile/StreetLifeCluster.cs` |
| 58 | `Assembly-CSharp/Reptile/StreetLife.cs` |
| 59 | `Assembly-CSharp/Reptile/SunFlareGPU.cs` |
| 60 | `Assembly-CSharp/Reptile/SunGlare.cs` |
| 61 | `Assembly-CSharp/Reptile/SwitchStageInstruction.cs` |
| 62 | `Assembly-CSharp/Reptile/TextMeshProButtonGlyphFormatter.cs` |
| 63 | `Assembly-CSharp/Reptile/TextMeshProGameTextLocalizer.cs` |
| 64 | `Assembly-CSharp/Reptile/TransformMoveAlongHandler.cs` |
| 65 | `Assembly-CSharp/Reptile/UIManager.cs` |
| 66 | `Assembly-CSharp/Reptile/UnloadSceneInstruction.cs` |
| 67 | `Assembly-CSharp/Reptile/VertAbility.cs` |
| 68 | `Assembly-CSharp/Reptile/VideoSettings.cs` |
| 69 | `Assembly-CSharp/Reptile/VideoSettingsManager.cs` |
| 70 | `Assembly-CSharp/Reptile/WantedManager.cs` |
| 71 | `Assembly-CSharp/Reptile/WorldHandler.cs` |
| 72 | `Assembly-CSharp/Rewired/InputManager.cs` |
| 73 | `Assembly-CSharp/Rewired/Utils/ExternalTools.cs` |

### Why each file is touched (grouped)

| Group | Files | Reason |
|---|---|---|
| **Platform seam** | `APlatform`, `Bootstrap`, `Core` | `CreatePlatformInstance()` returns `PlatformAndroid`; `Bootstrap` selects `AndroidAssets` + the setup screen; `Core` sets `targetFrameRate`, uses `StorageAndroid`, real save-flush deadline |
| **Asset loading** | `Assets`, `AStorage`, `StageManager`, `SwitchStageInstruction`, `UnloadSceneInstruction`, `BaseModule`, `AnimationAssetManager`, `CharacterLoader`, `GamePrefabLoader`, `MoveStyleLoader`, `SplashScreen` | Bundle-manifest enumeration, APK-bundled shader priority, diff-based stage retention, map re-application |
| **Input** | `GameInput`, `InputSettings`, `SettingsData`, `RewiredStructUtility`, `RewiredControllerHandler`, `Rewired/InputManager`, `Rewired/Utils/ExternalTools`, `InputSelectionRowController`, `OptionsMenuInputTab`, `DanceAbility`, `GraffitiGame`, `OptionsMenu`, `PauseMenu`, `Rewired/Integration/UnityUI/RewiredStandaloneInputModule` | Android gamepad shim, Y-invert self-heal, D-pad bleed guards, split-axis persistence, Dance on D-pad Down, per-frame allocation removal |
| **Rendering / lifecycle** | `AndroidLifecycle` consumers: `AmbientManager`, `CharacterVisual`, `PlayerPhoneCameras`, `SunFlareGPU`, `SunGlare`, `Explosive`, `ExplosionMaterialData`, `SkyboxRotate`, `RotateObject`, `MapPin`, `Mapcontroller` | Shader globals, `allowHDR`/PPv2 sweeps, phone RT release, sun-occlusion cadence, stage-light bias |
| **Animation** | `DynamicBone`, `DynamicBoneCollider`, `CharacterVisual` | 120 Hz interpolation, collider world cache |
| **Storage** | `AStorage`, `Core` | Atomic writes, `.bak` recovery, stream ownership, pause-flush |
| **Localization** | `FodsDocumentLoader`, `TextMeshProGameTextLocalizer`, `TextMeshProButtonGlyphFormatter` | Readable-path resolution for `persistentDataPath/Languages/`, glyph labels |
| **Frame pacing / CPU** | `GrindLine`, `GrindLineAnimate`, `GrindNode`, `AudioManager`, `Boostpack`, `Statusbar`, `Player`, `Pickup`, `Collectable`, `MovementMotor`, `GroundDetection`, `BaseGroundDetection`, `GameplayCamera`, `GameplayUI`, `UIManager`, `VideoSettings`, `VideoSettingsManager`, `OptionsMenuVideoTab`, `Phone/MusicPlayerVisualizer`, `StreetLife*`, `Car*`, `CarsMoveHandler`, `TransformMoveAlongHandler`, `MoveAlongHandler`, `NPC`, `BasicEnemy`, `WantedManager`, `BirdBehaviour`, `PoliceCaptainSniper`, `SniperCop`, `MissileEnemy`, `Bullet`, `VertAbility`, `WorldHandler`, `BouncingBoxWidget`, `CuffMissileEnemy`, `EnemyNavmeshMovement`, `GrindAbility`, `Phone/AppBombEater`, `Phone/MusicPlayerStatusPanel`, `Phone/UnreadIndicator`, `ScoreEncounter`, `WallrunLineAbility` | Zero-allocation hot paths, distance budgets, culling, LOD crossfade, bug fixes |

---

## Manifest — 9 modified `ProjectSettings/` files

| # | File | What changed |
|---:|---|---|
| 1 | `ProjectSettings/AudioManager.asset` | Android audio overrides, voice budget |
| 2 | `ProjectSettings/GraphicsSettings.asset` | `m_ScreenSpaceShadows.m_Mode = 2` → `Hidden/BRC-ScreenSpaceShadows`; lightmap variant stripping (`m_LightmapStripping: 1`, only `Plain` + `ShadowMask` kept); fog stripping; duplicate shader removal; `keepLoadedShadersAlive` |
| 3 | `ProjectSettings/MemorySettings.asset` | Android memory budget |
| 4 | `ProjectSettings/Physics2DSettings.asset` | `m_SimulationMode: 2` |
| 5 | `ProjectSettings/ProjectSettings.asset` | IL2CPP + `arm64-v8a`; Vulkan + GLES3; `minSdk 24` / `targetSdk 33`; package `red.cyberhead.brc`; landscape-only; `Il2CppCodeGeneration`; `mobileMTRendering: Android: 1`; `bakeCollisionMeshes: 1`; `androidBlitType: 2`; analytics off; splash off |
| 6 | `ProjectSettings/QualitySettings.asset` | Ultra `8×/VeryHigh/4 cascades/50 m/{0.12,0.30,0.58}`; High `4×/High/4/35 m/{0.12,0.32,0.60}`; Medium `2×/High/2/25 m`; Low; `realtimeReflectionProbes: 0` everywhere; `m_PerPlatformDefaultQuality[Android] = 2` |
| 7 | `ProjectSettings/TimeManager.asset` | `Maximum Allowed Timestep: 0.033333335` (max 2 physics catch-up steps) |
| 8 | `ProjectSettings/UnityConnectSettings.asset` | `submitAnalytics: 0`, `enableOpenGLProfilerGPURecorders: 0` |
| 9 | `ProjectSettings/ProjectVersion.txt` | Pinned to `2021.3.27f1` |

---

## Manifest — 1 modified `Packages/` file

| # | File | What changed |
|---:|---|---|
| 1 | `Packages/manifest.json` | Trimmed to the packages actually used (`com.unity.textmeshpro`, `com.unity.postprocessing`, `com.unity.timeline`, `com.unity.ai.navigation`, `com.unity.probuilder`, `com.unity.ugui`, …). `packages-lock.json` is regenerated by Unity and is not patched. |

---

## Manifest — 1 modified `MonoBehaviour/` asset

| # | File | What changed |
|---:|---|---|
| 1 | `Assets/MonoBehaviour/coreAssetBundleCollection.asset` | `assetBundleNames` reordered so **`common_game_shaders` is first**, guaranteeing the canonical shaders resolve before any consumer bundle loads. `GameVersion.asset` is already `1.0.20385` in the baseline and needs no patch. |

---

## How to generate the patchset (maintainers)

```bash
set -euo pipefail
GOG="/path/to/Bomb Rush Cyberfunk"      # your own legally owned copy
OUT=./patches

# ---------------------------------------------------------------------------
# 1. Fresh pristine baseline
# ---------------------------------------------------------------------------
rm -rf /tmp/brc-baseline && mkdir -p /tmp/brc-baseline
./scripts/run-assetripper.sh            # export to exports/assetripper-out
mv exports/assetripper-out/ExportedProject /tmp/brc-baseline/unity-project

# ---------------------------------------------------------------------------
# 2. Overlay ONLY the clean-room trees (no game files change yet)
# ---------------------------------------------------------------------------
BASE=/tmp/brc-baseline/unity-project
cp -a unity/Assets/Scripts/AndroidPort/.   "$BASE/Assets/Scripts/AndroidPort/"
cp -a unity/Assets/Editor/AndroidPort/.    "$BASE/Assets/Editor/AndroidPort/"
cp -a unity/Assets/Resources/AndroidPort/. "$BASE/Assets/Resources/AndroidPort/"
cp -a unity/Assets/AssetBundles/common_game_shaders/Shader/. \
      "$BASE/Assets/AssetBundles/common_game_shaders/Shader/"
# … (full list in ../docs/BUILDING.md Step 2)

# ---------------------------------------------------------------------------
# 3. Establish the "ours" tree
#    Copy the maintainers' patched unity-project/ (or reproduce the changes)
# ---------------------------------------------------------------------------
OURS=./unity-project

# ---------------------------------------------------------------------------
# 4. Emit one patch per logical group
# ---------------------------------------------------------------------------
declare -A GROUPS=(
  [01-platform]="Assets/Scripts/Assembly-CSharp/Reptile/APlatform.cs
                 Assets/Scripts/Assembly-CSharp/Reptile/Bootstrap.cs
                 Assets/Scripts/Assembly-CSharp/Reptile/Core.cs"
  [02-input]="Assets/Scripts/Assembly-CSharp/Reptile/GameInput.cs
              Assets/Scripts/Assembly-CSharp/Reptile/InputSettings.cs"
  # … the remaining Assembly-CSharp files, grouped per the patch table above
)

for name in "${!GROUPS[@]}"; do
  files=()
  for f in ${GROUPS[$name]}; do files+=("$f"); done
  diff -ruN --label "a/$f" --label "b/$f" \
       "$BASE" "$OURS" -- 2>/dev/null \
    | sed "s|$BASE/||g; s|$OURS/||g" \
    > "$OUT/${name}.patch" || true
done

# ProjectSettings / Packages / MonoBehaviour
diff -ruN "$BASE/ProjectSettings" "$OURS/ProjectSettings" \
  > "$OUT/09-projectsettings.patch" || true
diff -u "$BASE/Packages/manifest.json" "$OURS/Packages/manifest.json" \
  > "$OUT/10-packages.patch" || true
diff -u "$BASE/Assets/MonoBehaviour/coreAssetBundleCollection.asset" \
       "$OURS/Assets/MonoBehaviour/coreAssetBundleCollection.asset" \
  > "$OUT/11-corecollection.patch" || true
```

Verify, in a **third** fresh export (never the one you diffed against):

```bash
rm -rf /tmp/brc-verify && ./scripts/run-assetripper.sh     # third export
cd /tmp/brc-verify/ExportedProject
for p in /abs/path/to/patches/*.patch; do
  echo "== $p"
  git apply --check -3 "$p" || echo "  FAILED"
done
```

A patchset is only shippable when every patch applies with **zero fuzz** to a
third fresh export.

---

## Remaining work

### ☑ v1.1.1 hotfix patchset refresh — DONE (2026-12-17)

- [x] Refreshed **2** files for the APK-only v1.1.1 touch-controls hotfix (same
      **107 files / 11 patches**):
      `Assets/Scripts/Assembly-CSharp/Reptile/GraffitiGame.cs` in
      `02-input.patch` (dual Graffiti touch exclusion in
      `UpdateAndroidTouchDrag`) and `ProjectSettings/ProjectSettings.asset` in
      `09-projectsettings.patch` (`AndroidBundleVersionCode: 3`).
- [x] Verified all **11/11 patches zero-fuzz** on a fresh AssetRipper 2.0.0
      export of GOG `1.0.20385`; the refreshed C# compiled clean
      (`0 error CS` / `0 Shader error`) in the v1.1.1 playtest build.

### ☑ v1.1.0 patchset refresh — DONE (2026-12-16)

- [x] Refresh **20** already-patched files (`Core`, `GameInput`, `CharacterVisual`,
      `Mapcontroller`, 14 frame-pacing files, `ProjectSettings.asset`,
      `QualitySettings.asset`) and add **18** new `Assembly-CSharp` files across
      `02-input`, `03-asset-loading`, `07-frame-pacing` and `08-rewired`
      (89 → **107 files**, `TOTAL_PATCHES=11` unchanged).
- [x] Regenerate all 11 patches against a fresh `1.0.20385` export;
      `git apply --check` 11/11 zero fuzz; Unity `2021.3.27f1` Android
      compile **0 `error CS` / 0 `Shader error`**.

### ☑ Patchset generation — DONE (2026-12-14)

- [x] Produce a fresh AssetRipper 2.0.0 export of GOG **`1.0.20385`**.
- [x] Snapshot it as the pristine baseline before any overlay.
- [x] Emit unified diffs for the **96** `Assembly-CSharp` files into
      `patches/01-…08-*.patch`.
- [x] Emit `09-projectsettings.patch`, `10-packages.patch`,
      `11-corecollection.patch`.
- [x] Add **`scripts/build-from-gog.sh`** chaining headless AssetRipper →
      overlay → `git apply patches/*.patch` → Unity Android build → `apksigner`.
- [x] Verify every patch applies with `git apply --check` (0 fuzz) against an
      independent fresh export and compiles with `0 error CS` in Unity `2021.3.27f1`.
- [x] Re-run the maintainer staging audit and confirm a 100 % pass.

### ☐ `D4-01` release keystore signing (pending)

See the `RELEASE_CHECKLIST.md` published alongside every GitHub Release, and
[`../docs/BUILDING.md`](../docs/BUILDING.md) §5.2.

---

## Applying the patchset

```bash
cd unity-project
for p in ../patches/*.patch; do
  printf '== %s\n' "$p"
  git apply --check -3 "$p" && git apply -3 "$p" || echo "  FAILED: $p"
done
```

Then rebind GUIDs (`Assets → Reimport All`) and continue with
[`../docs/BUILDING.md`](../docs/BUILDING.md) Step 4.

---

## File count checksum

```text
Assembly-CSharp files modified : 96  (87 ported + 9 Patch 3 GOG Galaxy guards)
ProjectSettings files modified :  9
Packages files modified        :  1  (manifest.json)
MonoBehaviour assets modified  :  1  (coreAssetBundleCollection.asset)
                                ──
                        total  : 107 files across 11 patch files (TOTAL_PATCHES=11)
```

If you ever add or remove a modified file, update **both** this manifest and the
patch count in the PR description — the maintainers' staging audit asserts
`TOTAL_PATCHES` (it lives in `scripts/stage-release.sh`, which is not part of
this repository).
