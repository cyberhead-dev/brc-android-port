# Building From Scratch — Track B Clean-Room Guide

**Audience:** developers and builders who want to produce the APK and the
AssetBundles themselves from their own GOG copy plus this repository's
clean-room source.

**Nothing in this repository is a compiled game binary.** You supply the game;
you build the outputs locally.

> Read [`CLEANROOM.md`](CLEANROOM.md) first for the provenance matrix, and
> [`../patches/README.md`](../patches/README.md) for the current state of the
> Track B patchset.

---

## Table of Contents

- [Overview](#overview)
- [Main From-Source Workflow (one command)](#main-from-source-workflow-one-command)
- [Prerequisites](#prerequisites)
- [Optional Helper Scripts & Manual Step-by-Step Workflow](#optional-helper-scripts--manual-step-by-step-workflow)
  - [Step 1 — Extract a pristine Unity project](#step-1--extract-a-pristine-unity-project)
  - [Step 2 — Overlay the clean-room trees](#step-2--overlay-the-clean-room-trees)
  - [Step 3 — Apply the Track B patchset](#step-3--apply-the-track-b-patchset)
  - [Step 4 — Rebuild the 86 Android AssetBundles](#step-4--rebuild-the-86-android-assetbundles)
  - [Step 5 — Build and sign the thin ARM64 APK](#step-5--build-and-sign-the-thin-arm64-apk)
  - [Step 6 — Package the ready-to-import Android data](#step-6--package-the-ready-to-import-android-data)
- [Verification](#verification)
- [Known limitations](#known-limitations)

---

## Overview

This guide documents the 100 % clean-room build of the Android player and its
assets. There are two ways to run it — the second one is optional:

| Path | How | Use it when |
|---|---|---|
| **Main from-source workflow** | [`./build-from-gog.sh "/path/to/Bomb Rush Cyberfunk"`](#main-from-source-workflow-one-command) | You just want the APK + importable Android data |
| Optional helper scripts / manual steps | one stage at a time — [see below](#optional-helper-scripts--manual-step-by-step-workflow) and [`../scripts/README.md`](../scripts/README.md) | You are modding, debugging, or changing individual stages |

```text
┌───────────────────────────┐
│ GOG Windows install        │  you own this — never modified
│ 1.0.20385 (Track B base)   │  (Track A converter also supports 1.0.19975)
└────────────┬───────────────┘
             │  AssetRipper 2.0.0
             ▼
┌───────────────────────────┐        ┌──────────────────────────┐
│ unity-project/  (pristine │        │  this repo: unity/       │
│ AssetRipper export)       │◀───────│  clean-room overlay      │
└────────────┬───────────────┘        └──────────────────────────┘
             │  patches/ (Track B)
             ▼
┌───────────────────────────┐
│ patched Unity project     │
└──────┬─────────────┬──────┘
       │             │
       │             └──▶ BuildAndroidApk  ──▶ brc-android-v1.1.1.apk
       │                                        (+ embedded common_game_shaders)
       ▼
BuildAndroidAssetBundles
       │
       ├──▶ 86 Android bundles  ──▶ brc-android-data/ + brc-android-assets.zip
       └──▶ brc-android-donor-pack.zip  (~5.3 MiB, shippable)
```

The order matters: the shader bundle must exist before the APK is built (the APK
embeds `common_game_shaders`), and the Android data package is derived from the
same 86-bundle build.

---

## Main From-Source Workflow (one command)

**This is the whole build.** One command runs every stage — headless AssetRipper
export → clean-room overlay → zero-fuzz `git apply` of the Track B patches →
Unity `2021.3.27f1` Android compile → shader/asset pipeline + the 86
AssetBundles → the APK → the ready-to-import Android data:

```bash
./build-from-gog.sh "/path/to/Bomb Rush Cyberfunk"
```

`--gog DIR` is an accepted alternative to the positional path, and
`./build-from-gog.sh --help` lists every option. The repository-root
`build-from-gog.sh` is a thin wrapper around `scripts/build-from-gog.sh` — the
two forms are equivalent.

It leaves **three ready-to-use artifacts** in `./builds/` (or `--out-dir DIR`):

| Artifact | Contents | How to use it |
|---|---|---|
| `brc-playtest.apk` | Thin `arm64-v8a` IL2CPP player (~27 MiB), `common_game_shaders` embedded, no game data | `adb install -r builds/brc-playtest.apk` (or copy it to the device) |
| `brc-android-data/` | `Assets/` — the **85 external data bundles** (86 on `--lane dev`) + `brc_asset_version.json` — and `Languages/` with the **9 `.fods`** files | Copy to the device, then **Import folder** in the first-run setup screen |
| `brc-android-assets.zip` | The same tree in one **STORED (uncompressed)** ZIP — bundles are already LZ4-compressed, so storing is fast and wastes no CPU | Copy to the device, then **Import ZIP** — one tap in the in-app SAF importer (omit with `--no-zip`) |

The version stamp is generated to satisfy the APK's own gate
(`AndroidContent.cs`): `bundleCount: 86`,
`externalBundleCount: 85` (86 on `--lane dev`),
`commonGameShadersBundledInApk: true` (false on `--lane dev`),
`converterVersion: "build-from-gog"`, and `shaderAbiVersion` read straight from
`unity/Assets/Scripts/AndroidPort/AndroidContent.cs`'s
`ExpectedShaderAbiVersion` — so a from-source build always passes the shader ABI
check cleanly. On `playtest`/`release` lanes `common_game_shaders` is marked
`"bundledInApk": true` and is **not** copied into `Assets/`, because the APK
already carries it; `--lane dev` ships all 86 bundles externally instead.

Useful flags:

| Flag | Effect |
|---|---|
| `--lane release\|playtest\|dev` | APK lane (default `playtest`); `release` uses `BRC_KEYSTORE_*` signing |
| `--no-zip` | Write only `brc-android-data/`, not `brc-android-assets.zip` |
| `--compile-only` | Stop after the Android compile gate |
| `--skip-bundles` | Reuse existing `AndroidAssetBundles/` instead of rebuilding |
| `--export-dir DIR` | Reuse an existing AssetRipper export (skips AssetRipper) |
| `--export-donor-pack` | Also export `brc-android-donor-pack.zip` |
| `--out-dir DIR` / `--work-dir DIR` | Where artifacts / generated project + logs go |

Device-side import (no `adb`, no root, no storage permissions) is documented in
[`INSTALL.md`](INSTALL.md).

---

## Prerequisites

### Game

| Item | Detail |
|---|---|
| Bomb Rush Cyberfunk | Legally owned **DRM-free GOG Windows** copy |
| Build | **`1.0.20385`** (Patch 3, Unity `2021.3.20f1`) — Track B baseline; `1.0.19975` (`2021.3.27f1`) is also supported for Track A asset conversion |
| Location | Anywhere on disk; the tooling only reads it |

The Track B patchset baseline is **`1.0.20385`** (the current GOG Patch 3
release), opened and built in Unity **`2021.3.27f1`**. Track A's Unity-free
asset converter supports both **`1.0.20385`** and **`1.0.19975`** with full
TypeTree compatibility.

### Toolchain

| Tool | Version | Purpose |
|---|---|---|
| **Unity Editor** | **`2021.3.27f1`**, changeset **`ca3ffb99bcc6`** | Bundle + APK build |
| Unity **Android Build Support** | same version, incl. SDK/NDK/OpenJDK | Android target |
| **AssetRipper** | 2.0.0 (GUI Free) | Export the GOG player into a Unity project |
| **ilspycmd** | latest | Decompile `Assembly-CSharp*.dll` for reference |
| **.NET SDK** | 6.0+ (for `ilspycmd`) | — |
| **Python** | **3.11+** | Converter / donor pack export |
| **Git** | any | Clone, apply patches |

Install the exact Unity version:

```bash
# Unity Hub CLI (adjust the path to your hub install)
unityhub -- --headless install \
  --version 2021.3.27f1 \
  --changeset ca3ffb99bcc6 \
  --module android
```

Disc space: budget **~25 GB** (AssetRipper export ~10 GB, Unity `Library/`
~8 GB, output bundles ~1.1 GB, APK ~30 MB).

---

## Optional Helper Scripts & Manual Step-by-Step Workflow

> **Optional — you do not need any of this for a normal build.** Everything
> below is the same pipeline `./build-from-gog.sh` runs, broken into individual
> stages so you can inspect, patch or re-run just one of them (modding,
> debugging, custom shaders, release signing).
>
> - Main build (one command): [`../build-from-gog.sh`](../build-from-gog.sh) — **above**
> - Every helper in `scripts/` (what it does, who needs it) and the same manual
>   recipe: **[`../scripts/README.md`](../scripts/README.md)**
> - The five public scripts: `build-from-gog.sh`, `brc-android-convert.sh`,
>   `generate-release-keystore.sh`, `run-assetripper.sh`, `decompile-managed.sh`

The commands below assume the **repository root** as the working directory.
Quote your GOG path.

---

### Step 1 — Extract a pristine Unity project

#### 1.1 Decompile the managed assemblies (reference only)

```bash
./scripts/decompile-managed.sh "/path/to/Bomb Rush Cyberfunk"
```

This runs `ilspycmd` over the GOG install's `Managed/Assembly-CSharp.dll` and
`Assembly-CSharp-firstpass.dll` (the script accepts the game root or its
`Bomb Rush Cyberfunk_Data/` folder), writing read-only reference C# into
`decompiled/`, and emits `docs/inventory.txt` with all 86 bundles.

> `decompiled/` is a **reference** for reading the original game logic. It is
> **not** a build input and it is **not** the baseline for the Track B patches —
> see [`../patches/README.md`](../patches/README.md) for why (ilspycmd and
> AssetRipper produce different, non-comparable C#).

#### 1.2 Export the Unity project with AssetRipper

```bash
./scripts/run-assetripper.sh --gog "/path/to/Bomb Rush Cyberfunk"   # web UI on :5050
```

In the AssetRipper UI:

| Setting | Value |
|---|---|
| Script Content Level | **Level 2** (full decompiled scripts) |
| C# Language Version | **9.0** |
| Bundled Assets Export | **GroupByBundleName** |
| Texture Export Format | **PNG** |
| Audio Export Format | Default |
| Shader Export Mode | **Dummy Shader** (2.0.0 Free) |

Then `File → Open Folder` and select `Bomb Rush Cyberfunk_Data`, and
`Export → Export All Files (Export Unity Project)`.

Flatten the result:

```bash
rm -rf unity-project
mv exports/assetripper-out/ExportedProject unity-project
```

Open `unity-project/` in Unity `2021.3.27f1` once and let it import fully. It
must compile with **0 errors** before you go further.

> **This export is your baseline.** If you intend to generate or verify the
> Track B patchset, **snapshot it now** (`cp -a unity-project unity-project.pristine`)
> before applying any overlay.

---

### Step 2 — Overlay the clean-room trees

Copy this repository's `unity/` tree onto the export. Every path below already
exists in the pristine export and is **replaced** with our clean-room version:

| From `unity/` | To `unity-project/` | Files |
|---|---|---|
| `Assets/Scripts/AndroidPort/` | `Assets/Scripts/AndroidPort/` | 29 `.cs` + 29 `.meta` |
| `Assets/Editor/AndroidPort/` | `Assets/Editor/AndroidPort/` | 15 `.cs` + 15 `.meta` |
| `Assets/Resources/AndroidPort/` | `Assets/Resources/AndroidPort/` | 2 manifests + 2 `.meta` |
| `Assets/link.xml` | `Assets/link.xml` | 1 + `.meta` |
| `Assets/AssetBundles/common_game_shaders/Shader/` | same | **48 `.shader`** + 48 `.meta` |
| `Assets/AssetBundles/common_game_shaders/BRCGameplayShaders.shadervariants` | same | 1 + `.meta` |
| `Assets/Shaders/Hidden_BRC-ScreenSpaceShadows.shader` | same | 1 + `.meta` |
| `AndroidJava/` | `AndroidJava/` | 3 `.java` |

```bash
# from the repository root (adjust UNITY_PROJECT)
UNITY_PROJECT=./unity-project

cp -a unity/Assets/Scripts/AndroidPort/.        "$UNITY_PROJECT/Assets/Scripts/AndroidPort/"
cp -a unity/Assets/Editor/AndroidPort/.         "$UNITY_PROJECT/Assets/Editor/AndroidPort/"
cp -a unity/Assets/Resources/AndroidPort/.      "$UNITY_PROJECT/Assets/Resources/AndroidPort/"
cp -a unity/AndroidJava/.                       "$UNITY_PROJECT/AndroidJava/"
cp -a unity/Assets/link.xml                     "$UNITY_PROJECT/Assets/link.xml"
cp -a unity/Assets/link.xml.meta                "$UNITY_PROJECT/Assets/link.xml.meta"
cp -a unity/Assets/AssetBundles/common_game_shaders/Shader/. \
      "$UNITY_PROJECT/Assets/AssetBundles/common_game_shaders/Shader/"
cp -a unity/Assets/AssetBundles/common_game_shaders/BRCGameplayShaders.shadervariants \
      "$UNITY_PROJECT/Assets/AssetBundles/common_game_shaders/"
cp -a unity/Assets/AssetBundles/common_game_shaders/BRCGameplayShaders.shadervariants.meta \
      "$UNITY_PROJECT/Assets/AssetBundles/common_game_shaders/"
cp -a unity/Assets/Shaders/Hidden_BRC-ScreenSpaceShadows.shader \
      "$UNITY_PROJECT/Assets/Shaders/"
cp -a unity/Assets/Shaders/Hidden_BRC-ScreenSpaceShadows.shader.meta \
      "$UNITY_PROJECT/Assets/Shaders/"
```

The `.meta` files carry the Unity GUIDs. Copying them keeps every material,
prefab and scene reference resolving — do **not** let Unity regenerate them.

#### 2.1 Delete duplicate shader copies

The pristine export contains **161 duplicate shader files for 48 names**
(AssetRipper copies each shader into every bundle that embeds it). Keep only the
canonical `common_game_shaders/Shader/` copy and repoint the materials:

`BRC/Android/Deduplicate Bundle Shaders` (Editor menu), backed by
`DeduplicateBundleShaders.cs`. It rewrites `.mat` / `.unity` / `.prefab`
references in place, deletes the duplicates, unifies identical copies and
verifies zero dangling GUIDs.

Then verify: `BRC/Android/Validate Shaders` →
`Shader validation PASSED: … 0 errors`. Any error here will produce pink
materials on device.

#### 2.2 Wire the shader catalogue

`BRC/Android/Generate Stage Shader Variants` writes
`BRCGameplayShaders.shadervariants` (the shader-variant collection that warms
gameplay shaders at boot). Regenerate it if you changed the shader set. It must
report **`Dependencies: []`** — no external bundle references.

---

### Step 3 — Apply the Track B patchset

> **Optional — `./build-from-gog.sh` already does this.** The one-command
> workflow performs Steps 1–6 (and optionally the `--export-donor-pack` export)
> in a single run:
>
> ```bash
> ./build-from-gog.sh "/path/to/Bomb Rush Cyberfunk"
> ```
>
> Use the manual sequence below only when you want to inspect or change a stage.

The overlay in Step 2 covers the **new** files. The **modified** game files —
96 `Assembly-CSharp` `.cs` files (87 ported + 9 Patch 3 GOG Galaxy `#if !UNITY_ANDROID`
guards), 9 `ProjectSettings/*` files, `Packages/manifest.json`, and
`Assets/MonoBehaviour/coreAssetBundleCollection.asset` — are carried by the
11 patches in `patches/`.

#### Current status

> ✅ **Generated & Verified (baseline: GOG `1.0.20385` / AssetRipper 2.0.0).**
> All 11 patches (`01-platform.patch` through `11-corecollection.patch`, 107 files)
> apply with **zero fuzz** (`git apply --check`) on an independent fresh
> `1.0.20385` export and compile cleanly for Android in Unity `2021.3.27f1`
> (`0 error CS`, `0 Shader error`, post-plugin-exclusion Tundra build green).

Applying the patchset manually:

```bash
cd unity-project
for p in ../patches/*.patch; do
  git apply --check "$p" && git apply "$p" || echo "FAILED: $p"
done
```

Or use **`./build-from-gog.sh`** to run the full headless AssetRipper →
overlay → patch → Unity Android build → APK → Android data chain in one command.

#### Why patches and not whole files?

The 96 modified `.cs` files are derived from a **decompiled** commercial
assembly. Shipping them verbatim would redistribute Team Reptile's code.
Shipping only the *delta* against a baseline the user regenerates from their own
copy keeps the repository clean-room. The same logic applies to the
`ProjectSettings`, `Packages` and `MonoBehaviour` assets.

See [`CLEANROOM.md`](CLEANROOM.md) and [`../patches/README.md`](../patches/README.md).

---

### Step 4 — Rebuild the 86 Android AssetBundles

#### 4.1 Configure the Android target

`BuildAndroidApk.ConfigureForAndroidDev()` applies and logs:

- IL2CPP scripting backend, **`arm64-v8a` only**
- graphics APIs **Vulkan + OpenGL ES 3**
- `minSdk 24`, `targetSdk 33`, package `red.cyberhead.brc`
- landscape-only autorotation
- managed stripping `Minimal` (`link.xml` carries the preservation list)
- `Il2CppCodeGeneration.OptimizeSize` for release-ish builds
- cascaded + 32-bit-preferring shadow maps for all graphics tiers

#### 4.2 Rebuild all bundles

Editor menu: **`BRC/Android/Rebuild All 86 AssetBundles for Android`**
(script: `BuildAndroidAssetBundles.RebuildAll()`).

Batchmode equivalent:

```bash
"$UNITY_EDITOR" -batchmode -nographics -quit \
  -projectPath unity-project \
  -buildTarget Android \
  -executeMethod BuildAndroidAssetBundles.RebuildAll \
  -logFile logs/android-bundles.log
```

Expected result in the log:

```text
Built 86/86 bundles, 1080.9 MB total
VERIFIED: exact 86/86 match with Windows depot, every file non-empty
```

The bundle **names must match the Windows depot exactly** — the runtime looks
them up by name and throws on a mismatch. All **12 streamed scene bundles** must
carry a `BuildPlayer-<Scene>` payload.

If you have a full reference set, verify it with the shipped converter and a
name check against the depot:

```bash
# the built set must contain exactly the 86 depot names (+ *.manifest sidecars)
find builds/AndroidAssetBundles -maxdepth 1 -type f \
     ! -name '*.manifest' ! -name 'AndroidAssetBundles' | wc -l    # 86

# every stage bundle must carry its scene payload
strings builds/AndroidAssetBundles/hideout | grep -m1 'BuildPlayer-hideout'

# the GOG install itself must expose the same 86 bundle names
./scripts/brc-android-convert.sh --check-only --gog "/path/to/Bomb Rush Cyberfunk"
```

> **Use `-nographics`.** On headless Linux hosts the GPU init is flaky and can
> abort at `[Vulkan init] Selected physical device (nil)`.

#### 4.3 Export the donor pack

The donor pack is the compact shippable bundle of **Unity built-in / UPM engine
shaders** needed by the converter:

```bash
python3 -m "brc-android-convert" \
  --export-donor-pack out/brc-android-donor-pack.zip \
  --android-donor-dir builds/AndroidAssetBundles
```

If you prefer the provided launcher (it picks the right interpreter):

```bash
./scripts/brc-android-convert.sh \
  --export-donor-pack out/brc-android-donor-pack.zip \
  --android-donor-dir builds/AndroidAssetBundles
```

Expected:

```text
Donor pack OK: 5529863 B, 51 shader(s), 12 compute shader(s), … CGS abi 855d139bfe5014e3
```

**~5.27 MiB** total. It contains **no** Bomb Rush Cyberfunk shader — the
exporter hard-fails if a canonical `common_game_shaders` name or any
`Reptile/*` shader would be packed. It holds only engine shaders
(`Standard`, `Particles/Standard Unlit`, `Skybox/*`, `Nature/Terrain/*`,
`Legacy Shaders/*`, `TextMeshPro/*`, `Hidden/PostProcessing/*`), the PPv2
compute shaders, the CGS catalogue and a false-only mesh-readability map.

---

### Step 5 — Build and sign the thin ARM64 APK

#### 5.1 Build

Editor menu: **`BRC/Android/Build Playtest APK`** or
**`BRC/Android/Build Development APK`**.

Batchmode:

```bash
"$UNITY_EDITOR" -batchmode -nographics -quit \
  -projectPath unity-project \
  -buildTarget Android \
  -executeMethod BuildAndroidApk.BuildPlaytestApk \
  -logFile logs/unity-playtest-build.log
```

The playtest build is IL2CPP `Master`, non-development, `Minimal` stripping, and
carries **no** debug watermark, fps overlay or input probe. It also:

- strips `StreamingAssets/Languages/*.fods` (the user supplies their own),
- embeds `builds/AndroidAssetBundles/common_game_shaders` into
  `assets/Assets/common_game_shaders` **stored uncompressed**,
- injects `android:isGame`, `appCategory="game"` and a game-mode XML,
- removes `INTERNET` from the manifest.

Expected log line:

```text
Build result: Succeeded in 12.6s
```

and a `~27.8 MiB` APK whose only permission is `VIBRATE`. The v1.1.1 build
stamps `versionCode 3` and accepts both the current shader ABI
(`855d139bfe5014e3`) and v1.0.0's (`56aec816bd002be3`) for seamless in-place
upgrades.

#### 5.2 Signing — `D4-01` (implemented; generate your own keystore)

> The release lane is implemented in `BuildAndroidApk.BuildReleaseApk` (menu
> **BRC/Android/Build Release APK**). It produces `builds/brc-release.apk` from
> the same shipping-shaped player as the playtest build, signed with a
> permanent keystore read from the environment:
>
> ```bash
> export BRC_KEYSTORE_PATH=/secure/brc-android-release.jks
> export BRC_KEYSTORE_PASS='…'
> export BRC_KEY_ALIAS=brc-android
> export BRC_KEY_PASS='…'
> ```
>
> - **All four unset** → loud warning and a debug-signed fallback (fine for
>   personal testing, never publish it).
> - **Partially set** → the build fails instead of silently falling back.
> - The keystore fields are applied in memory only and cleared before and
>   after the build, so passwords are never serialized into
>   `ProjectSettings.asset`.

Generate the permanent keystore **outside** git with the helper script:

```bash
./scripts/generate-release-keystore.sh
```

It creates `~/.brc-android/brc-android-release.jks` (4096-bit RSA, alias
`brc-android`, 10,000-day validity), refuses to overwrite an existing key, and
prints the fingerprint. Back the keystore **and both passwords** up in at least
two secure offline locations — losing them permanently prevents in-place
upgrades for every existing install.

Build and verify:

```bash
UNITY_EDITOR="$HOME/Unity/Hub/Editor/2021.3.27f1/Editor/Unity"
"$UNITY_EDITOR" -batchmode -nographics -quit \
  -projectPath unity-project -buildTarget Android \
  -executeMethod BuildAndroidApk.BuildReleaseApk \
  -logFile logs/unity-release-build.log

export JAVA_HOME="$HOME/Unity/Hub/Editor/2021.3.27f1/Editor/Data/PlaybackEngines/AndroidPlayer/OpenJDK"
export PATH="$JAVA_HOME/bin:$PATH"
APKSIGNER="$(find "$HOME/Unity/Hub/Editor/2021.3.27f1/Editor/Data/PlaybackEngines/AndroidPlayer/SDK/build-tools" \
  -name apksigner | sort -V | tail -1)"
"$APKSIGNER" verify --print-certs builds/brc-release.apk
```

The signer DN must be your release DN, **not** `CN=Android Debug`.

> **First release-signed install:** Android refuses a signature change over an
> existing app. Back up `SaveData/`, uninstall the debug-signed build, install
> the release-signed APK, and re-import the `Assets/` folder via the in-app SAF
> importer. Every same-key release after that upgrades in place.

Alternatively, re-sign a debug-signed build manually:

```bash
keytool -genkeypair -v \
  -keystore brc-android-release.jks -alias brc-android \
  -keyalg RSA -keysize 4096 -validity 10000

# then re-sign the build output (a debug-signed APK by default):
apksigner sign \
  --ks brc-android-release.jks --ks-key-alias brc-android \
  --out brc-android-v1.1.1.apk \
  builds/brc-playtest.apk

apksigner verify --print-certs brc-android-v1.1.1.apk
```

`apksigner` ships with the Android SDK build-tools inside the Unity Android
module.

#### 5.3 Verify the APK offline

```bash
# Signature — a local playtest build reports CN=Android Debug; your D4-01
# release build must report your release DN instead.
APKSIGNER="$(find "$HOME/Unity/Hub/Editor/2021.3.27f1/Editor/Data/PlaybackEngines/AndroidPlayer/SDK/build-tools" \
  -name apksigner | sort -V | tail -1)"
"$APKSIGNER" verify --print-certs builds/brc-playtest.apk
```

Quick manual checks (the `aapt2` / `apksigner` binaries ship with the Unity
Android module's build-tools):

```bash
unzip -l  builds/brc-playtest.apk | grep -c '\.fods'                  # 0
unzip -v  builds/brc-playtest.apk | grep common_game_shaders          # Stored, 0%
unzip -l  builds/brc-playtest.apk | grep 'lib/'                       # arm64-v8a only
aapt2 dump badging builds/brc-playtest.apk | grep -i 'native-code'    # arm64-v8a
aapt2 dump permissions builds/brc-playtest.apk                        # VIBRATE only
```

---

### Step 6 — Package the ready-to-import Android data

> **Optional — `./build-from-gog.sh` already does this** (Step 8 of that script)
> and prints the three artifacts at the end. Do it manually only when you built
> the bundles/APK yourself.

The Android player consumes its game data from `Application.persistentDataPath`:
`Assets/` (the 85 external data bundles + `brc_asset_version.json`) and
`Languages/` (the 9 `.fods` documents). Point `BUNDLES` at your 86-bundle build
and `GOG` at your install, then:

```bash
BUNDLES=builds/AndroidAssetBundles
GOG="/path/to/Bomb Rush Cyberfunk"
DATA=builds/brc-android-data

mkdir -p "$DATA/Assets" "$DATA/Languages"
cp -a "$BUNDLES"/. "$DATA/Assets/"
# keep only the 86 real bundles — drop the shared catalog + *.manifest sidecars
rm -f "$DATA/Assets/AndroidAssetBundles" "$DATA"/Assets/*.manifest
# playtest/release APKs embed common_game_shaders themselves
rm -f "$DATA/Assets/common_game_shaders"

cp -a "$GOG/Bomb Rush Cyberfunk_Data/StreamingAssets/Languages/"*.fods "$DATA/Languages/"
```

Then write `"$DATA/Assets/brc_asset_version.json"` with `bundleCount: 86`,
`externalBundleCount: 85`, `commonGameShadersBundledInApk: true`,
`converterVersion: "build-from-gog"`, `shaderAbiVersion` equal to
`ExpectedShaderAbiVersion` in
[`../unity/Assets/Scripts/AndroidPort/AndroidContent.cs`](../unity/Assets/Scripts/AndroidPort/AndroidContent.cs)
(`855d139bfe5014e3` for the current shader set; v1.0.0's
`56aec816bd002be3` also remains accepted for in-place upgrades), and a `bundles`
map of
`{"<bundle>": {"size": …, "sha256": …}}` for all 86 names
(`common_game_shaders` → `"bundledInApk": true`).

Finally zip the tree **uncompressed** (the bundles are already LZ4-compressed)
so it can be imported in one tap:

```bash
python3 - "$DATA" builds/brc-android-assets.zip <<'PY'
import os, sys, zipfile
src, out = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out, "w", compression=zipfile.ZIP_STORED) as zf:
    for root, dirs, files in os.walk(src):
        dirs.sort()
        for name in sorted(files):
            path = os.path.join(root, name)
            zf.write(path, os.path.relpath(path, src))
PY
```

Result: `builds/brc-android-data/` and `builds/brc-android-assets.zip` — copy
either to the device and import it from the first-run setup screen (see
[`INSTALL.md`](INSTALL.md)).

---

## Verification

| Gate | Command | Expectation |
|---|---|---|
| C# compiles | Unity opens project | 0 `error CS` |
| Shaders compile | `BRC/Android/Validate Shaders` | `PASSED: … 0 errors` |
| 86 bundles | `BRC/Android/Rebuild All 86 AssetBundles` | `Built 86/86`, names match depot |
| Scene payloads | `strings builds/AndroidAssetBundles/<stage>` | `BuildPlayer-<Scene>` present |
| Donor pack | `--export-donor-pack` | `5,529,863 B`, 51 shaders, 12 compute, abi `855d139bfe5014e3` |
| APK | `apksigner verify --print-certs` + the `unzip`/`aapt2` checks above | expected DN, `VIBRATE`-only, `arm64-v8a`, `Stored` shaders |
| Android data | `./build-from-gog.sh …` summary lines | `brc-android-data/` with 85 bundles + 9 `.fods` + `brc_asset_version.json`, and `brc-android-assets.zip` |
| End to end | install on a clean device + SAF import | 8 stages playable |

---

## Known limitations

- **Unity version is pinned.** `2021.3.27f1` is required: it is the Track B
  build target, and it is the exact engine match for the Track A converter's
  `1.0.19975` source. The Track B patch baseline is GOG **`1.0.20385`**
  (`2021.3.20f1`); the patchset and the bundle rebuild are both verified in
  `2021.3.27f1`. A newer LTS would need a full bundle rebuild *and* a
  re-verification of every asset type.
- **Android 15+ 16 KB page-size kernels** may reject the 4 KB-aligned
  `libunity.so` / `libil2cpp.so` produced by `2021.3.x`. Test on your target
  hardware.
- **Steam builds are not supported** — different bundle layout.
- **AssetRipper nondeterminism.** Two exports of the same input are not
  byte-identical. Always generate patches against *your own* fresh baseline, not
  someone else's.
- **`-nographics` is mandatory** on headless Linux CI.
- **`prelude_sequences`** contains two distinct Timeline assets whose names
  collide case-insensitively on Windows: `Other.asset` and
  `other.asset` (distinct GUIDs, distinct parents). Rename one (e.g.
  `other_SH040.asset`) before building on a case-insensitive filesystem; the
  GUIDs, not the filenames, carry the references.
