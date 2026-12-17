# Installing the Bomb Rush Cyberfunk Android Port

**End-User Guide** — Phase `D4-03`

This is the complete, hand-holding guide. You will:

1. Verify the files you downloaded.
2. Convert **your own** GOG copy into Android assets on your PC.
3. Copy them to your device and import them in-game.

No Unity Editor. No `adb`. No root. No storage permissions.

> **You must own the game.** This project ships **zero** Bomb Rush Cyberfunk
> game data. You need a legally acquired DRM-free **GOG Windows** copy.
> See [`../NOTICE`](../NOTICE).

---

## Table of Contents

- [1. Prerequisites](#1-prerequisites)
- [2. Download and verify the release](#2-download-and-verify-the-release)
- [3. Convert your GOG copy (PC)](#3-convert-your-gog-copy-pc)
- [4. Import on Android](#4-import-on-android)
- [5. Optional: `--adb-push` (power users)](#5-optional---adb-push-power-users)
- [6. Gamepad controls](#6-gamepad-controls)
- [7. Graphics & 120 Hz settings](#7-graphics--120-hz-settings)
- [8. Save files, location & backup](#8-save-files-location--backup)
- [9. Updating](#9-updating)
- [10. Troubleshooting](#10-troubleshooting)
- [11. Uninstalling](#11-uninstalling)

---

## 1. Prerequisites

### Your device

| Requirement | Detail |
|---|---|
| CPU | **`arm64-v8a`** (any modern 64-bit ARM SoC) |
| Android | **7.0 (API 24)** or newer; 8.0+ recommended |
| GPU | **Vulkan** driver (preferred) or **OpenGL ES 3.0** |
| RAM | 4 GB+ recommended (assets stay on disk, but textures stream into RAM) |
| Storage | **~1.6 GB free** for the converted assets |
| Input | A Bluetooth/USB **gamepad** (Xbox-style layout recommended) |

> ⚠️ **32-bit (`armeabi-v7a`) devices and x86 emulators are NOT supported.**
> The APK contains only `lib/arm64-v8a/`.

### Your PC (conversion only)

| Requirement | Detail |
|---|---|
| OS | Windows 10/11, macOS 12+, or any modern Linux |
| Python | **Not required** for the standalone OS binary zips (`win64`, `linux-x86_64`, `macos-x86_64`); **3.11+** only if using the small source zip (`brc-android-convert-1.2.0.zip`) |
| Disk | ~4 GB free (GOG copy + converted output) |
| RAM | 8 GB recommended |
| Time | ~2–3 minutes on a 16-core machine; ~10 minutes on 4 cores |

### Your game

A legally owned, DRM-free **GOG Windows** copy of Bomb Rush Cyberfunk:

- `1.0.20385` (Unity `2021.3.20f1`) — **primary** (Patch 3; converter + Track B baseline)
- `1.0.19975` (Unity `2021.3.27f1`) — **also fully supported** (Track A engine match)

You need the whole install folder, specifically
`Bomb Rush Cyberfunk_Data/StreamingAssets/Assets/` (86 bundles) and
`Bomb Rush Cyberfunk_Data/StreamingAssets/Languages/` (9 `.fods`). Steam builds
are not supported (different bundle layout).

---

## 2. Download and verify the release

Grab **`brc-android-v1.1.1.apk`** plus **one** converter zip from the **Releases** page:

| File | Size | Python needed? | Purpose |
|---|---:|:---:|---|
| **`brc-android-v1.1.1.apk`** | **~27.8 MiB** | — | Thin player (`versionCode 3`) — install on the Android device |
| **`brc-android-convert-1.2.0-<platform>.zip`** (`win64`, `linux-x86_64`, `macos-x86_64`) | **27–51 MiB** | **No** | **Recommended** self-contained executable + bundled donor pack — unzip and run |
| `brc-android-convert-1.2.0.zip` | **~5.4 MiB** | **Yes (3.11+)** | Smaller cross-platform Python source + `run-converter` launchers + donor pack (installs 5 deps into a local `.venv` on first run) |
| `brc-android-donor-pack.zip` | **5.27 MiB** | — | Standalone engine-shader pack (`abi 855d139bfe5014e3`, already inside every converter zip above) |
| `SHA256SUMS.txt` | — | — | Checksums for all of the above |

> A file named `…-DEBUG-STAGING-DO-NOT-PUBLISH.apk` is an **internal staging
> build**, not a release. Only install `brc-android-v1.1.1.apk` from the official
> Releases page, and verify its checksum.

> **Upgrading from v1.1.0 or v1.0.0?** Install `brc-android-v1.1.1.apk` directly
> over it — all saves and all 85 imported bundles are preserved with **zero
> re-conversion or re-import** (`common_game_shaders` updates automatically from
> inside the APK; the shader ABI stays `855d139bfe5014e3` and the v1.0.0 shader
> ABI `56aec816bd002be3` remains accepted).

### Verify checksums

Linux:

```bash
sha256sum -c SHA256SUMS.txt
```

macOS:

```bash
shasum -a 256 -c SHA256SUMS.txt
```

Windows (PowerShell):

```powershell
Get-Content SHA256SUMS.txt | ForEach-Object {
  $h,$f = $_ -split '\s+\*?',2
  if ((Get-FileHash $f -Algorithm SHA256).Hash.ToLower() -ne $h) { "MISMATCH: $f" } else { "OK: $f" }
}
```

Every line must report **OK**. If a hash mismatches, do not run the file —
re-download it.

### Unzip the converter

```bash
unzip brc-android-convert-1.2.0.zip
cd brc-android-convert-1.2.0
```

You should see:

```text
brc-android-convert/          # the Python package
  donor/brc-android-donor-pack.zip   # embedded 5.27 MiB pack (zero-config)
run-converter.sh              # Linux / macOS launcher
run-converter.bat             # Windows launcher
QUICKSTART.txt
```

---

## 3. Convert your GOG copy (PC)

### 3.1 Sanity-check the GOG install first

Linux / macOS:

```bash
./run-converter.sh --check-only --gog "/path/to/Bomb Rush Cyberfunk"
```

Windows:

```bat
run-converter.bat --check-only --gog "C:\GOG\Bomb Rush Cyberfunk"
```

The `--gog` path may point at **either** the game root (`Bomb Rush Cyberfunk/`)
**or** its `Bomb Rush Cyberfunk_Data/` folder. The validator checks:

- all 86 required bundle names exist in `StreamingAssets/Assets/`
- all 9 `.fods` files exist in `StreamingAssets/Languages/`
- the engine version is `2021.3.27f1` or `2021.3.20f1`

It prints a report and **never writes into your GOG install**.

### 3.2 Convert everything

Linux / macOS:

```bash
./run-converter.sh \
  --gog    "/path/to/Bomb Rush Cyberfunk" \
  --out    ./converted \
  --verify
```

Windows:

```bat
run-converter.bat --gog "C:\GOG\Bomb Rush Cyberfunk" --out .\converted --verify
```

What happens on first run:

1. A `.venv/` is created next to the launcher.
2. The five pinned dependencies are installed from `requirements.txt`
   (`UnityPy`, `Pillow`, `astc-encoder-py`, `lz4`, `texture2ddecoder`).
3. The **donor pack is auto-discovered** at
   `brc-android-convert/donor/brc-android-donor-pack.zip` — no flags, no
   downloads, no 1 GiB donor directory.
4. All 85 data bundles are converted in parallel, then verified.

### 3.3 What you get

```text
converted/
├── Assets/
│   ├── characters            …  85 converted bundles
│   ├── tower
│   ├── music
│   └── brc_asset_version.json     ← version / ABI stamp
└── Languages/
    └── *.fods (9 files)
```

- **85 bundles** (not 86 — `common_game_shaders` already ships inside the APK).
- **9 `.fods`** localization files.
- **`brc_asset_version.json`** with `bundleCount: 86`,
  `externalBundleCount: 85`,
  `commonGameShadersBundledInApk: true`, `shaderAbiVersion:
  "855d139bfe5014e3"` (v1.0.0's `56aec816bd002be3` is also accepted).

`--verify` re-derives every converted mip chain, checks every shader
transplant, every material keyword and every mesh-readability decision, and
prints a `PASS / FAIL` summary. A clean run on GOG `1.0.20385` produces
**963 PASS / 0 FAIL**.

### 3.4 Useful flags

| Flag | Effect |
|---|---|
| `--zip brc-android-assets.zip` | Package `Assets/` + `Languages/` into a single zip (best for phone transfer) |
| `--bundles common_assets,tower` | Convert only the named bundles (fast iteration) |
| `--workers 8` | Parallel bundle workers (default `min(cpu_count, 16)`) |
| `--quality fast\|medium\|thorough` | ASTC encoder effort (default `medium`) |
| `--max-texture-size 2048` | Downscale cap for non-protected world textures |
| `--force` | Ignore the incremental cache and reconvert everything |
| `--donor-pack <path>` | Point at a specific donor pack |
| `-v`, `--verbose` | Per-bundle detail |

Re-running is **safe and fast**: an unchanged source bundle is served from the
incremental cache in about two seconds.

### 3.5 Alternative: `pip install`

If you prefer a normal Python install instead of the launchers:

```bash
python3 -m venv .venv
source .venv/bin/activate          # Windows: .venv\Scripts\activate
pip install -r brc-android-convert/requirements.txt ./brc-android-convert/
brc-android-convert --gog "/path/to/Bomb Rush Cyberfunk" --out ./converted --verify
```

---

## 4. Import on Android

### 4.1 Install the APK

Copy `brc-android-v1.1.1.apk` to the device and open it (or `adb install`).
You may need to allow "Install unknown apps" for your file manager.

The APK requests exactly **one** permission: `VIBRATE`. No internet, no storage.

### 4.2 Move the converted assets to the device

Copy the whole `converted/` folder — or the single `brc-android-assets.zip` —
using a USB cable, an SD card, or any transfer app. Put it anywhere you can
reach in the system file picker (Downloads, Documents, SD card root…).

### 4.3 Launch the game and import

1. Start **Bomb Rush Cyberfunk**. On the first run the **setup screen** appears
   because the assets are not on the device yet.
2. Choose one of:
   - **Import folder** → pick the `converted/` folder (the one containing
     `Assets/` and `Languages/`).
   - **Import ZIP** → pick `brc-android-assets.zip`.
3. The system file picker opens. This is the Android **Storage Access
   Framework**; the app itself never gets broad storage access, which is why no
   permission is declared.
4. Watch the progress bar (file count, current file, bytes copied).
5. Press **Continue** when it reports success.

The importer copies into
`/sdcard/Android/data/red.cyberhead.brc/files/{Assets,Languages}/` using
atomic `.brctmp` → rename for every file, with zip-slip protection on the ZIP
path. If you cancel or the app dies mid-import, just re-run it — partial files
are never published.

### 4.4 Verify the install

The setup screen disappears once the player validates:

- 85 external bundles
- `English.fods`
- `brc_asset_version.json` with `bundleCount == 86` and
  `shaderAbiVersion == 855d139bfe5014e3` (v1.0.0's `56aec816bd002be3` is also
  accepted for seamless in-place upgrades)

That check takes **under 5 ms**. `common_game_shaders` is served directly from
the APK and takes priority over any stale on-device copy.

> Skipping the import is not an option — the game will keep showing the setup
> screen rather than booting into a broken state.

---

## 5. Optional: `--adb-push` (power users)

If you do have `adb` and USB debugging enabled, the converter can copy the
assets straight to the device — verified with md5, written atomically:

```bash
./run-converter.sh \
  --gog "/path/to/Bomb Rush Cyberfunk" \
  --out ./converted \
  --adb-push \
  --adb-serial <DEVICE_SERIAL>
```

Find your serial with `adb devices`. This is **entirely optional**; the in-app
SAF importer is the supported path and needs no PC tools at all.

`SaveData/` is never touched by a bundle push, so your progress is safe.

---

## 6. Gamepad controls

Gamepad-first, Xbox-style layout. Bindings match the original game and are
remappable in **Options → Input**.

| Action | Default |
|---|---|
| Move / Camera | Left / Right stick |
| Jump | **A** |
| Trick 1 / 2 / 3 | **X** / **Y** / **B** |
| Boost | **RT** |
| Slide | **LT** (full press) |
| Ride / Graffiti start | **LB** |
| Spray | **RB** |
| Phone open | **D-Pad Up** |
| Phone navigate | **D-Pad** |
| Dance | **D-Pad Down** |
| Pause | **START** |
| Walk modifier | **L3** |

Notes:

- Unknown controllers fall back to a legacy-`Input` mapping; known ones go
  through Rewired. Either way the D-pad drives the phone cursor and analog
  triggers work.
- Remaps persist across relaunches, including split-axis (half-axis) D-pad
  bindings.
- Rumble falls back to `Handheld.Vibrate()` when the controller is not exposed
  through Rewired.

**Optional touch controls:** **Options → Game → Touch Controls** configures the
on-screen overlay (`TOUCH OVERLAY: AUTO / ALWAYS ON / OFF`, `WITH CONTROLLER:
DISABLE TOUCH / ALLOW TOUCH`, opacity, size, look sensitivity). Graffiti
supports **two touch inputs**: drag directly across spray nodes like PC mouse
movement (even when the touch overlay is off or a controller is connected), or
steer with the compact bottom-left **Graffiti stick**. The gameplay touch
overlay has no separate WALK button — analog stick tilt already controls
walk/run speed (the physical gamepad **L3** walk modifier is unchanged).

---

## 7. Graphics & 120 Hz settings

Open **Options → Video**.

| Preset | MSAA | Shadow res | Cascades | Shadow distance |
|---|---:|---|---:|---:|
| **Ultra** | 8× | Very High (4096) | 4 | 50 m |
| **High** | 4× | High (2048) | 4 | 35 m |
| **Medium** *(default)* | 2× | High (2048) | 2 | 25 m |
| **Low** | 0× | Medium | 1 | 25 m |

- The preset is **data/save owned** — picking Ultra sticks across relaunches.
- **Resolution** and **Frame Rate** are separate rows in **Options → Video**.
  **Frame Rate** offers **60 FPS** (default) or the display maximum (e.g.
  `120 FPS` on a 120 Hz panel). The max setting is off by default because it
  roughly doubles GPU and thermal load — try it in a light stage like
  Millennium Square before committing.
- vSync is a separate toggle and is applied immediately.
- Turn the preset down if you see thermal throttling or stutter after 10–15
  minutes; a handheld at 120 Hz in Brink Terminal is the worst case.

---

## 8. Save files, location & backup

Saves live under the app's scoped external storage:

```text
/sdcard/Android/data/red.cyberhead.brc/files/SaveData/
```

| File | Contents |
|---|---|
| `GameProgress0.brp` | Main story progress |
| `GameProgress0_backup.brp` | Automatic backup of the above |
| `GameSettings.brs` | Video, audio and input settings |
| `SaveSlots.brss` | Slot index |
| `GamePlayerStats.brps` | Stats |
| `GameAchievements.bra` | Achievements |

Writes are atomic (`StorageAndroid` writes a temp file, fsyncs, then replaces
with a `.bak` sidecar and recovers it on a failed replace), so killing the app
mid-save will not corrupt your progress.

### Backing up

**In-game (recommended, no PC needed):** open **Options → Game → BACK UP
SAVES**. The system file picker lets you save a single
`brc-saves-YYYYMMDD-HHMMSS.zip` to Downloads, a USB drive or any document
provider. The zip contains the six save files plus a small manifest. No
storage permission is requested.

**Restore:** open **Options → Game → Restore Saves**, pick that zip. The game
copies the current saves to a sibling `SaveData-pre-restore-<timestamp>/`
folder, restores the zip atomically, and restarts so the restored progress is
loaded before any pause/quit autosave can overwrite it.

On **Android 10 and older**, a file manager or USB/MTP connection can also
browse `Android/data` and copy the folder directly. On **Android 11+** scoped
storage hides `Android/data` from the system file picker and MTP, so use the
in-game buttons above (or adb, below).

The player ships with `android:allowBackup="false"`, so Google/Auto Backup will
**not** restore these files. `GameProgress0_backup.brp` is an automatic
in-folder backup, not a user backup — it is deleted along with the rest on
uninstall.

Do it **before** uninstalling (uninstall deletes the whole app folder):

```bash
adb pull /sdcard/Android/data/red.cyberhead.brc/files/SaveData ./SaveData-backup
```

### Restoring

```bash
adb push ./SaveData-backup/. /sdcard/Android/data/red.cyberhead.brc/files/SaveData/
```

Reinstalling with `adb install -r` over an existing install keeps `SaveData/`
untouched. A plain uninstall does not.

---

## 9. Updating

### Upgrading from v1.1.0 or v1.0.0

Install **`brc-android-v1.1.1.apk`** directly over v1.1.0 or v1.0.0. The same
release signing key (`CN=BRC Android Release`) installs in place and **all saves
and all 85 imported bundles are preserved with zero re-conversion or re-import**
(`versionCode 3`, `versionName 1.0.20385`). `common_game_shaders` updates
automatically from inside the APK; the shader ABI stays `855d139bfe5014e3` and
the v1.0.0 shader ABI `56aec816bd002be3` remains accepted.

### Updating the APK

Install the new APK over the old one. **`SaveData/` is preserved** as long as
the signing key does not change. Upgrades that keep the same key install over
the top with no data loss.

> ⚠️ Pre-`D4-01` builds are debug-signed. Installing a *release-signed* build
> over a debug-signed one will be refused by Android ("App not installed")
> and requires an uninstall — back up `SaveData/` first with **Options → Game
> → Back Up Saves** (or adb on an APK that predates the in-game buttons; see
> §8).

### Updating the assets

Re-run the converter against the same or a newer GOG build, then re-import.
The importer overwrites `Assets/` and `Languages/` and leaves `SaveData/`
alone. Nothing needs to be deleted first.

---

## 10. Troubleshooting

### "App not installed"

- **ABI mismatch.** The device must be `arm64-v8a`. Check with
  `adb shell getprop ro.product.cpu.abi` — it must print `arm64-v8a`.
  Emulators with x86_64 images are unsupported.
- **Signature mismatch.** A different signing key is already installed.
  Back up `SaveData/`, uninstall, reinstall.
- **Corrupt download.** Re-check `SHA256SUMS.txt`.
- **Insufficient space.** You need ~60 MB free just for the APK install.

### Setup screen keeps appearing

The asset validation failed. Check:

- `files/Assets/` contains **85** bundles plus `brc_asset_version.json`.
- `files/Languages/English.fods` exists (all 9 `.fods` recommended).
- `brc_asset_version.json` reports `bundleCount: 86` and
  `shaderAbiVersion: "855d139bfe5014e3"` (v1.0.0's `56aec816bd002be3` is also
  accepted for seamless in-place upgrades).

If you converted with an older converter, `shaderAbiVersion` will differ and
the player refuses the set — reconvert with `brc-android-convert` **1.2.0**
(the 1.2.0 converter zips already embed the refreshed donor pack,
`abi 855d139bfe5014e3`).

### Converter says "donor pack not found"

The launcher auto-discovers the pack at
`brc-android-convert/donor/brc-android-donor-pack.zip`. If you moved things
around, pass it explicitly:

```bash
./run-converter.sh --gog ... --out ... --donor-pack ./brc-android-donor-pack.zip
```

or set `BRC_DONOR_PACK=/path/to/brc-android-donor-pack.zip`.

### Converter says "common_game_shaders missing from donor"

You are on a legacy workflow (a `builds/AndroidAssetBundles` donor directory).
Version 1.2.0 does not need it: delete `--android-donor-dir` /
`--shaders-bundle` from your command line and let the pack drive it.

### Pink or black materials in-game

A shader was not resolved. Causes:

- You used a **custom/self-built APK**. Rebuild it so
  `assets/Assets/common_game_shaders` is present, or extract it from the
  official APK with `--apk`:

  ```bash
  ./run-converter.sh --gog ... --out ... --apk ./brc-android-v1.1.1.apk --verify
  ```

- The asset set is stale relative to the APK. Reconvert with 1.2.0 and
  re-import.
- A graphical glitch on one specific surface: try the *OpenGL ES 3* fallback by
  disabling Vulkan for the app in developer options if your driver is suspect.

### Game launches, then closes

- Ensure at least one controller is connected or the touch path is available.
- Check `adb logcat | grep -i "brc\|unity"` for the failing subsystem.
- Free RAM: 4 GB devices with many background apps can be OOM-killed.

### D-Pad Down does not dance

Fixed in the current build. If it regresses, verify that **Options → Input**
shows Dance on D-Pad Down; a custom remap to a full-axis binding could shadow
it. Reset to defaults and re-check.

### Import fails partway through

- Ensure you picked the folder that **contains** `Assets/` (not `Assets/`
  itself, and not the parent of `converted/`).
- Ensure the ZIP was produced by the converter (`--zip`), not by zipping
  `converted/` with an extra top-level directory inside.
- Ensure you have ~1.6 GB free on the same volume as
  `Android/data/red.cyberhead.brc/`.
- Re-run the import; partial results are always safe to overwrite.

### 120 Hz feels hotter / shorter battery life

Expected. Switch back to 60 FPS in video options, or drop MSAA to 2×.

### Where do logs go?

The player writes `BRCCrashReport.txt` into `persistentDataPath` on a fatal
error. For deeper debugging use `adb logcat`.

---

## 11. Uninstalling

```bash
# 1. Back up your saves first (Options → Game → Back Up Saves, or adb below)
adb pull /sdcard/Android/data/red.cyberhead.brc/files/SaveData ./SaveData-backup

# 2. Remove the app
adb uninstall red.cyberhead.brc
```

Uninstalling removes the APK and the whole
`Android/data/red.cyberhead.brc/` tree, including `SaveData/`, `Assets/` and
`Languages/`. To free only the converted assets and keep your saves, delete
`files/Assets/` and `files/Languages/` instead.

Your GOG install and your PC-side converted output are never modified by any of
this.
