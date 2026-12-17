# Bomb Rush Cyberfunk — Android ARM64 Port (Community)

An unofficial, **non-commercial**, **bring-your-own-game** Android port of
*Bomb Rush Cyberfunk*. You install a small thin APK, then convert **your own**
legally owned DRM-free GOG Windows copy into Android-ready assets on your PC in
a couple of minutes — **no Unity Editor, no `adb`, no root, no storage
permissions.**

> **Unofficial project.** Not affiliated with, endorsed by, or supported by
> **Team Reptile B.V.** *Bomb Rush Cyberfunk*, its characters, art, audio, text
> and levels belong to Team Reptile and its licensors. This repository contains
> **no game data** whatsoever. You must own the game. See [`NOTICE`](NOTICE).

---

## Table of Contents

- [What this project is](#what-this-project-is)
- [Requirements & supported GOG builds](#requirements--supported-gog-builds)
- [End-User Quick Start](#end-user-quick-start)
- [Build From Scratch](#build-from-scratch)
- [Key Features](#key-features)
- [Repository Structure](#repository-structure)
- [License](#license)
- [Links](#links)

---

## What this project is

Bomb Rush Cyberfunk shipped as a Unity `2021.3.27f1`, Mono, **Built-in Render
Pipeline** Windows title whose ~1.6 GB of content lives in **86 AssetBundles**
compiled for Direct3D 11 (DXBC shaders, DXT/BC textures). None of that can run
on an Android `arm64-v8a` device.

This project supplies the missing pieces — and *only* the missing pieces:

| Piece | Where it lives | What it is |
|---|---|---|
| **Android player layer** | `unity/Assets/Scripts/AndroidPort/` | 29 C# files that adapt the game to Android: asset loading, storage, input, touch controls, lifecycle, SAF import, save backup/restore UI, setup UI |
| **Editor build tooling** | `unity/Assets/Editor/AndroidPort/` | 15 C# files that configure the Android target, rebuild the 86 bundles, and build the APK |
| **Rootless asset importer** | `unity/AndroidJava/` | 3 pure-framework Android Java classes implementing the Storage Access Framework import and save backup/restore |
| **Re-authored shaders** | `unity/Assets/AssetBundles/common_game_shaders/Shader/` | **48 clean-room GLES3/Vulkan shaders** (42 game + 6 third-party interface) |
| **Screen-space shadows** | `unity/Assets/Shaders/` | Original `Hidden/BRC-ScreenSpaceShadows` implementation |
| **Unity-free converter** | `tools/brc-android-convert/` | Python package that re-targets *your* GOG bundles for the Android player |
| **Helper scripts** | `scripts/` | 5 public scripts: `build-from-gog.sh`, `brc-android-convert.sh`, `generate-release-keystore.sh`, `run-assetripper.sh`, `decompile-managed.sh` (reference: [`scripts/README.md`](scripts/README.md)) |

Everything else — every texture, mesh, audio clip, animation, font, level and
localized string — is generated **on your machine from your own copy**.

---

## Requirements & supported GOG builds

**You need:**

- A legally owned **DRM-free GOG Windows** copy of Bomb Rush Cyberfunk.
- An Android device running **Android 7.0 (API 24)** or newer, `arm64-v8a`,
  with **Vulkan** or **OpenGL ES 3.0**.
- *(End-user path)* A Windows, macOS, or Linux PC to run the converter — **no Python required** when using the standalone OS binary zips (`Python 3.11+` only if using the small source zip).
- *(Builder path)* **Unity Editor `2021.3.27f1` (changeset `ca3ffb99bcc6`)** with
  Android Build Support and **AssetRipper 2.0.0**.

**Supported conversion sources:**

| GOG build | Unity engine | Status |
|---|---|---|
| **`1.0.20385`** | `2021.3.20f1` | ✅ Primary (Patch 3) — Track B patchset baseline & Track A converter source |
| **`1.0.19975`** | `2021.3.27f1` | ✅ Fully supported (Track A converter) — same bundle layout, CAB names and shader set |

Other builds may work but are untested; the converter validates bundle names,
CAB identities and the shader ABI before touching anything.

---

## End-User Quick Start

### 1. Download from [Releases](../../releases)

Grab **`brc-android-v1.1.1.apk`** plus **one** converter zip for your PC:

| Artifact | Size | Python needed? | What it is |
|---|---:|:---:|---|
| **`brc-android-v1.1.1.apk`** | ~27.8 MiB | — | Thin ARM64 player (`versionCode 3`) — **no game data inside** |
| **`brc-android-convert-1.2.0-win64.zip`** *(recommended for Windows)* | ~27 MiB | **No** | Self-contained Windows executable + bundled donor pack — just unzip and run |
| **`brc-android-convert-1.2.0-linux-x86_64.zip`** *(recommended for Linux)* | ~51 MiB | **No** | Self-contained Linux x86_64 executable + bundled donor pack — just unzip and run |
| **`brc-android-convert-1.2.0-macos-x86_64.zip`** | ~33 MiB | **No** | Self-contained macOS x86_64 executable + bundled donor pack — just unzip and run (also runs on Apple Silicon via Rosetta 2) |
| `brc-android-convert-1.2.0.zip` *(Python source fallback)* | ~5.4 MiB | **Yes (3.11+)** | Cross-platform Python source + `run-converter.sh`/`.bat` launchers + donor pack (downloads 5 deps into a local `.venv` on first run; useful for other architectures like ARM Linux or inspecting the source) |
| `brc-android-donor-pack.zip` *(optional)* | 5.27 MiB | — | Standalone engine-shader pack — **already bundled inside all converter zips above**, so you don't need to download it separately |
| `SHA256SUMS.txt` | — | — | Checksums to verify your downloads |

```bash
sha256sum -c SHA256SUMS.txt --ignore-missing      # Linux / macOS
certutil -hashfile <file> SHA256                  # Windows
```

> Any file whose name contains `DEBUG-STAGING-DO-NOT-PUBLISH` is an internal
> staging build, not a release. Only install `brc-android-v1.1.1.apk`.
>
> **Upgrading from v1.1.0 or v1.0.0?** Install `brc-android-v1.1.1.apk` directly
> over it — all saves and all 85 imported bundles are preserved with **zero
> re-conversion or re-import** (`common_game_shaders` updates automatically from
> inside the APK).

### 2. Convert your GOG copy on your PC

**If you downloaded a standalone OS binary zip (recommended — no Python):**

```bash
# Windows (inside the unzipped folder)
brc-android-convert.exe --gog "C:\GOG\Bomb Rush Cyberfunk" --out .\converted --verify

# Linux / macOS (inside the unzipped folder)
./brc-android-convert --gog "/path/to/Bomb Rush Cyberfunk" --out ./converted --verify
```

**If you downloaded the small Python source zip (`brc-android-convert-1.2.0.zip`):**

```bash
# Windows
run-converter.bat --gog "C:\GOG\Bomb Rush Cyberfunk" --out .\converted --verify

# Linux / macOS
./run-converter.sh --gog "/path/to/Bomb Rush Cyberfunk" --out ./converted --verify
```

Both options auto-discover their bundled donor pack and produce **identical**
output: **85 converted bundles + 9 `.fods` + `brc_asset_version.json`** — the
exact `Assets/` + `Languages/` tree the player expects. (`common_game_shaders`
is already inside the APK, so it is not in the output — the version stamp
records that as `"commonGameShadersBundledInApk": true`.)

Want one file instead of a folder? Add `--zip brc-android-assets.zip`.

### 3. Import on your Android device — no `adb`

1. Copy the converted folder (or `brc-android-assets.zip`) to the device.
2. Install and launch the APK. The first-run setup screen detects that assets
   are missing.
3. Tap **Import folder** (or **Import ZIP**) and pick the folder/zip in the
   system file picker.
4. Wait for the progress bar, then press **Continue**.

The player validates 85 external bundles + `common_game_shaders` +
`English.fods` + the version stamp in **under 5 ms** and boots straight into the
game. Zero storage permissions, zero root, zero `adb`.

Full walkthrough, troubleshooting and `--adb-push` for power users:
**[`docs/INSTALL.md`](docs/INSTALL.md)**.

---

## Build From Scratch

The public **Track B** plan is a 100 % clean-room build: you extract a pristine
Unity project from your own GOG copy with AssetRipper, overlay the clean-room
trees in `unity/`, apply the Track B patchset, and rebuild everything locally
with your own Unity Editor.

### Main from-source workflow — one command

```bash
./build-from-gog.sh "/path/to/Bomb Rush Cyberfunk"
```

This is the **only command you need**. It runs the entire chain headlessly —
AssetRipper export → clean-room overlay → zero-fuzz `git apply` of the Track B
patches → Unity `2021.3.27f1` Android compile → shader/asset pipeline + the 86
AssetBundles → the thin ARM64 APK → the ready-to-import Android data — and
leaves **three ready-to-use artifacts** in `./builds/`:

| Output | What it is |
|---|---|
| `brc-playtest.apk` | The thin `arm64-v8a` player (~27 MiB, no game data inside) |
| `brc-android-data/` | Ready-to-import `Assets/` (85 bundles + `brc_asset_version.json`) + `Languages/` (9 `.fods`) |
| `brc-android-assets.zip` | The same tree as one uncompressed ZIP for **one-tap** import via the in-app SAF importer |

Then: install the APK, copy the folder or ZIP to the device, and pick it in the
first-run setup screen (**Import folder** / **Import ZIP**) — exactly the same
flow the end-user path uses, with no `adb`, no root and no storage permissions.

Useful flags: `--lane release|playtest|dev`, `--no-zip`, `--compile-only`,
`--skip-bundles`, `--export-dir DIR`, `--export-donor-pack`, `--out-dir DIR`,
`--work-dir DIR`. `--gog DIR` is accepted as an alternative to the positional
path, and `./build-from-gog.sh --help` lists everything.

`./build-from-gog.sh` is a thin wrapper around `scripts/build-from-gog.sh` — the
two forms are equivalent.

### Optional helper scripts & manual step-by-step workflow

The detailed stages below are the **same pipeline broken apart**, for modding,
debugging, or running a single stage by hand. Each helper is documented in
**[`scripts/README.md`](scripts/README.md)** together with the manual
step-by-step recipe:

| Helper | Use it when you want to… |
|---|---|
| `./scripts/run-assetripper.sh` | run the AssetRipper export interactively (GUI) |
| `./scripts/decompile-managed.sh` | produce reference C# from `Assembly-CSharp*.dll` (modding / inspection) |
| `./scripts/brc-android-convert.sh` | convert GOG bundles **without Unity** (the end-user path) |
| `./scripts/generate-release-keystore.sh` | create your permanent release keystore |

```text
GOG install  ──AssetRipper──▶  unity-project/  ──overlay unity/──▶  patched project
                                                                          │
                                     ┌────────────────────────────────────┴──────────────────────────┐
                                     ▼                                                               ▼
                        86 Android AssetBundles                                        thin ARM64 IL2CPP APK
                        (+ brc-android-data/ + .zip)                                   (+ embedded common_game_shaders)
```

- Full step-by-step workflow (optional, manual): **[`docs/BUILDING.md`](docs/BUILDING.md)**
- Script reference & manual recipe: **[`scripts/README.md`](scripts/README.md)**
- Patchset status and the exact file manifest:
  **[`patches/README.md`](patches/README.md)**
- Technical deep dive: **[`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)**
- IP / provenance matrix: **[`docs/CLEANROOM.md`](docs/CLEANROOM.md)**

### Current status of the Track B patchset

Transparently: the clean-room trees under `unity/`, the 11-patch Track B patchset
(`patches/*.patch` against GOG `1.0.20385`, **107 files** — 96 `Assembly-CSharp`
+ 9 `ProjectSettings` + `Packages/manifest.json` +
`coreAssetBundleCollection.asset` — refreshed for v1.1.1 and verified zero-fuzz
via `./build-from-gog.sh --compile-only` and clean Unity `2021.3.27f1` Android
compile), `./build-from-gog.sh` (backed by
`scripts/build-from-gog.sh`), the converter, and all documentation are
**complete and audited** (29/29 clean-room checks). The remaining release-side
steps are tracked in `RELEASE_CHECKLIST.md`:

1. **Sign & publish the v1.1.1 APK** — run `./scripts/build-release-apk.sh`
   interactively with the maintainer's permanent release key (same key as
   v1.1.0/v1.0.0, `CN=BRC Android Release`), test the in-place upgrade over
   v1.1.0 / v1.0.0, then push this repository and publish GitHub Release
   `v1.1.1`.
2. **`D4-02` clean-install QA** — full uninstall → signed install → first-run
   setup → SAF import → all 8 stages → controller/haptics → save/relaunch on a
   genuinely clean device.
3. **Frozen binary CI runs** — the Windows and macOS PyInstaller **onedir** zips
   are built by the `build-converter-binaries` GitHub Actions matrix
   (`packaging/github-workflow.yml`); the refreshed Linux zip is already staged.

---

## Key Features

**Runtime**

- **Android ARM64 IL2CPP**, `arm64-v8a` only, **Vulkan** primary with
  **OpenGL ES 3** fallback, `minSdk 24`, `targetSdk 33`.
- **48 re-authored shaders** for GLES3/Vulkan: cel + outline character family,
  nine `Reptile/Ambient Environment*` world-lighting variants with
  `unity_ShadowMask` support, graffiti swirl/marker effects, dissolve,
  water/Osaka atmosphere, panoramic skyboxes, minimap, lens flare.
- **`Hidden/BRC-ScreenSpaceShadows`** — an original Built-in RP screen-space
  shadow collector with cascade-adaptive 9/5-tap quincunx PCF, 0-tap
  quad-derivative depth normals with silhouette fallback, 4-step contact
  shadows with an already-shadowed early-out, backface shadow-fetch skip, and a
  dual GLES3/Vulkan program set.
- **Shadow & Illumination V2** — dynamic character illumination
  (`Reptile/Ambient Character`) and a vertex-normal backface terminator across
  the 6 `Reptile/Ambient Environment*` shaders eliminate the truck dot-lattice
  and booth flicker; Ultra keeps full `4096 / 4-cascade / 50 m / 8× MSAA`
  quality while tiny-prop and crowd shadow pruning trims GPU cost.
- **On-screen touch controls + dual Graffiti input** — a customizable overlay
  (`TOUCH OVERLAY: AUTO / ALWAYS ON / OFF`, `WITH CONTROLLER: DISABLE TOUCH /
  ALLOW TOUCH`, opacity, size, look sensitivity) under **Options → Game → Touch
  Controls** alongside Save Backup/Restore. Spray graffiti either by dragging
  directly across spray nodes like PC mouse movement (even when the touch overlay
  is off or a controller is connected) or with the compact bottom-left Graffiti
  stick; the gameplay overlay has no separate WALK button (stick tilt controls
  walk/run speed, physical gamepad L3 walk is unchanged), and fixed-step touch
  buttons (JUMP, SLIDE, TRICK 1/2/3, STYLE, DANCE, SPRAY start) deliver to both
  `Update` and `FixedUpdate` checks.
- **Split Frame Rate setting** — **Frame Rate** (`60 FPS` / display max) is its
  own row in **Options → Video**, separate from **Resolution**.
- **`DynamicBone` 120 Hz interpolation** — the stock 60 Hz Verlet solver is left
  bit-identical while zero-allocation per-particle render interpolation removes
  the choppiness on 120 Hz panels.
- **Gamepad-first input** — Rewired stays the live path; an Android shim plus a
  legacy-`Input` fallback cover unknown controllers, D-pad phone navigation,
  L3-walk, remap persistence and analog-trigger slide.
- **Thin-APK asset loading** — `common_game_shaders` is loaded straight out of
  the APK (stored uncompressed, ABI `855d139bfe5014e3`; v1.0.0's
  `56aec816bd002be3` remains accepted) and wins over any stale on-device copy.
- **Zero-reimport in-place upgrade** — `versionCode 3` plus the unchanged
  backward-compatible shader ABI means installing `brc-android-v1.1.1.apk` over
  v1.1.0 or v1.0.0 keeps all saves and all 85 imported bundles with no asset
  re-conversion or re-import.
- **Atomic saves** — `StorageAndroid` writes temp-file-then-replace with `.bak`
  recovery, so a killed process never corrupts a save.
- **Zero-permission SAF importer** — `BrcSafImporter.java` +
  `BrcSafPickerActivity.java` implement both **folder** and **ZIP** import into
  `persistentDataPath` with zip-slip protection and live progress, using only
  framework APIs (API 24+), no AndroidX, no Maven dependencies.

**Converter (`brc-android-convert` v1.2.0)**

- Rewrites shaders, transcodes textures and retunes audio headers **without the
  Unity Editor** and **without modifying your GOG install**.
- **5.27 MiB self-contained donor pack** replaces the old 1.09 GiB donor
  directory; auto-discovered next to the package, in the working directory, or
  in this repository's `release/github-release/`. Refreshed for v1.1.0 and
  unchanged in v1.1.1 (`5,529,863 B`, `abi 855d139bfe5014e3`).
- **ASTC** transcoding (4×4 for graffiti/UI/normals, 6×6 for world textures,
  lossless `RGBA32` for tiny LUTs) with rebuilt mip chains.
- `_BRC_EMISSION` keyword sync, GPU-instancing allowlist, and **safe
  render-only mesh readability clearing** while preserving **818/818**
  EasyDecal meshes.
- Deterministic, resumable, parallel (`ThreadPoolExecutor`), verified
  (`--verify`), packaged (`--zip`) and deployable (`--adb-push`, md5-verified,
  atomic rename).

---

## Repository Structure

```text
.
├── build-from-gog.sh                         # ONE-command from-source build (APK + data + zip)
├── unity/                                    # clean-room Unity overlay
│   ├── Assets/
│   │   ├── Scripts/AndroidPort/              # 29 C# runtime files (+ .meta)
│   │   ├── Editor/AndroidPort/               # 15 C# Editor files (+ .meta)
│   │   ├── Resources/AndroidPort/            # bundle + language manifests
│   │   ├── AssetBundles/common_game_shaders/ # 48 shaders + variant collection
│   │   ├── Shaders/                          # Hidden_BRC-ScreenSpaceShadows.shader
│   │   └── link.xml                          # IL2CPP preservation
│   └── AndroidJava/                          # BrcSafImporter / BrcSafPickerActivity
├── tools/brc-android-convert/                # Unity-free GOG → Android converter
├── scripts/                                  # 5 public scripts + README.md (manual workflow)
├── patches/                                  # Track B patchset (11 patches, 107 files)
│   └── README.md
├── docs/
│   ├── INSTALL.md                            # end-user installation guide
│   ├── BUILDING.md                           # clean-room build-from-scratch guide
│   ├── ARCHITECTURE.md                       # technical architecture
│   └── CLEANROOM.md                          # IP / provenance matrix
├── .github/                                  # issue & PR templates
├── CHANGELOG.md
├── CONTRIBUTING.md
├── LICENSE                                   # PolyForm Noncommercial License 1.0.0
├── NOTICE                                    # legal & attribution notice
└── README.md
```

**What is *not* here:** no `.dll`, `.so`, `.apk`, `.aab`, `.obb`, `.ogg`,
`.wav`, `.mp3`, `.png`, `.jpg`, `.tga`, `.ttf`, `.otf`, `.unity`, `.asset`,
`.fods`, `.zip`, `.jks`, `.keystore` or `.p12` files. No decompiled game
sources. (The maintainer workspace's `scripts/stage-release.sh` — not shipped in
this repository — enforces this with a strict automated audit on every staging
run; see [`docs/CLEANROOM.md`](docs/CLEANROOM.md).)

---

## License

All original code, shaders, scripts and tooling in this repository are licensed
under the **PolyForm Noncommercial License 1.0.0** — see [`LICENSE`](LICENSE).

You may use, modify and redistribute this work for any **noncommercial**
purpose, provided you pass along the license and the [`NOTICE`](NOTICE).
Commercial use is not granted.

Bomb Rush Cyberfunk itself is **not** licensed under these terms. It remains the
property of Team Reptile B.V.; see [`NOTICE`](NOTICE) for the full attribution
and third-party dependency list.

---

## Links

- **End-user install guide** — [`docs/INSTALL.md`](docs/INSTALL.md)
- **Build from scratch** — [`docs/BUILDING.md`](docs/BUILDING.md)
- **Architecture** — [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md)
- **Clean-room & IP matrix** — [`docs/CLEANROOM.md`](docs/CLEANROOM.md)
- **Patch manifest** — [`patches/README.md`](patches/README.md)
- **Changelog** — [`CHANGELOG.md`](CHANGELOG.md)
- **Contributing** — [`CONTRIBUTING.md`](CONTRIBUTING.md)
- **Releases** — [`../../releases`](../../releases)

---

*This is a fan project. If you enjoy Bomb Rush Cyberfunk, buy it — and buy the
soundtrack too.*
