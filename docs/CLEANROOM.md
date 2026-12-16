# Clean-Room & IP Provenance Matrix

This document states, precisely and verifiably, **what is published where** and
**where every byte came from**. It exists so that a reader, a lawyer, or a
skeptical moderator can audit the project without reading the source.

---

## The three distribution channels

| | **(a) Public Source Repository**<br/>this repository | **(b) GitHub Releases**<br/>binary artifacts | **(c) User-Supplied GOG Install**<br/>never distributed |
|---|---|---|---|
| **What it is** | Track B clean-room source | Track A thin APK + converter + donor pack | The user's own legally owned game |
| **Published by us** | ✅ yes | ✅ yes | ❌ **never** |
| **Contains game art/audio/text/levels** | ❌ none | ❌ none | ✅ all of it |
| **Contains compiled game code** | ❌ none | ⚠️ the Android player (`libil2cpp.so`) | ✅ the original Windows build |
| **Contains decompiled game C#** | ❌ none (only diffs, see below) | ❌ none | — |
| **Contains Unity engine binaries** | ❌ none | ⚠️ `libunity.so` (Unity runtime) | ✅ the Windows equivalent |
| **Contains Team Reptile shaders** | ❌ none — 48 clean-room re-implementations | ❌ none | ✅ compiled DXBC inside the bundles |
| **Contains Unity built-in/UPM shaders** | ❌ none | ⚠️ `brc-android-donor-pack.zip` (5.27 MiB) | ❌ n/a |
| **Requires the user to own the game** | to build anything | ✅ yes | — |
| **Size** | ~1.5 MiB of text | ~32 MiB | ~10 GB |

---

## (a) Public Source Repository — **zero binaries, zero commercial assets**

Every file in this repository is either (i) original work by this project, (ii) a
plain-text **diff** against a baseline the user regenerates locally, or
(iii) documentation.

### What is here

| Path | Origin | License |
|---|---|---|
| `unity/Assets/Scripts/AndroidPort/` (29 `.cs`) | **Original work** | PolyForm Noncommercial 1.0.0 |
| `unity/Assets/Editor/AndroidPort/` (15 `.cs`) | **Original work** | PolyForm Noncommercial 1.0.0 |
| `unity/AndroidJava/` (3 `.java`) | **Original work** | PolyForm Noncommercial 1.0.0 |
| `unity/Assets/Resources/AndroidPort/*.txt` | **Original work** (bundle-name manifest) | PolyForm Noncommercial 1.0.0 |
| `unity/Assets/link.xml` | **Original work** | PolyForm Noncommercial 1.0.0 |
| `unity/Assets/AssetBundles/common_game_shaders/Shader/` (48 `.shader`) | **Original clean-room re-implementations** | PolyForm Noncommercial 1.0.0 |
| `common_game_shaders/BRCGameplayShaders.shadervariants` | **Original work** (keyword combinations) | PolyForm Noncommercial 1.0.0 |
| `unity/Assets/Shaders/Hidden_BRC-ScreenSpaceShadows.shader` | **Original work** | PolyForm Noncommercial 1.0.0 |
| `tools/brc-android-convert/` | **Original work** | PolyForm Noncommercial 1.0.0 |
| `build-from-gog.sh` (repository root) | **Original work** — the one-command from-source entrypoint (thin wrapper around `scripts/build-from-gog.sh`) | PolyForm Noncommercial 1.0.0 |
| `scripts/` (5 public scripts: `build-from-gog.sh`, `brc-android-convert.sh`, `generate-release-keystore.sh`, `run-assetripper.sh`, `decompile-managed.sh` + `README.md`) | **Original work** | PolyForm Noncommercial 1.0.0 |
| `patches/*.patch` | **Diffs** against a user-regenerated baseline | PolyForm Noncommercial 1.0.0 |
| `docs/`, `README.md`, `NOTICE`, etc. | **Original work** | PolyForm Noncommercial 1.0.0 |

### What is **not** here (enforced by automation)

> **Maintainer-only tool.** `scripts/stage-release.sh` lives in the maintainer
> workspace and is **not** shipped in this repository. It runs a hard audit on
> every staging run and **exits non-zero** if any of the following appear:

- **Forbidden extensions:** `.dll`, `.so`, `.apk`, `.aab`, `.obb`, `.ogg`,
  `.wav`, `.mp3`, `.png`, `.jpg`, `.jpeg`, `.tga`, `.psd`, `.ttf`, `.otf`,
  `.unity`, `.asset`, `.fods`, `.zip`, `.tar*`, `.jks`, `.keystore`, `.p12`
- **Decompiled game code:** any `Assembly-CSharp` / `Assembly-CSharp-firstpass`
  `.cs` file
- **Personal data leakage:** absolute developer home-directory paths, the
  internal device serial used during development, scratch temporary paths, and
  the developer workspace's private agent/config files. The exact needles are
  listed in `scripts/stage-release.sh` in the maintainer workspace (which is
  itself never staged) so that this document stays needle-free.
- **Wrong counts:** the audit asserts exactly 29 + 15 `.cs`, 3 `.java`,
  48 `.shader`, 11 `patches/*.patch`, 5 public `scripts/` files, the presence of
  the root `build-from-gog.sh` wrapper and `scripts/README.md`, and the presence
  of every required document

### Why "diffs, not files" for the modified game code

The port necessarily modifies 96 `Assembly-CSharp` `.cs` files (87 ported + 9
Patch 3 GOG Galaxy Android guards, plus 9 `ProjectSettings`, `Packages/manifest.json`,
and `coreAssetBundleCollection.asset`). Those files are
derived from a decompilation of Team Reptile's commercial
`Assembly-CSharp.dll`.

Publishing them verbatim would redistribute Team Reptile's code. Publishing only
the **delta** against a baseline the user regenerates from *their own* copy keeps
this repository clean-room: without the user's own GOG install, the patches are
inert text.

See [`../patches/README.md`](../patches/README.md) for the full manifest and the
current status.

---

## (b) GitHub Releases — binaries, engine-only

| Artifact | Size | Contains | Provenance | License |
|---|---|---:|---|---|
| `brc-android-v1.1.0.apk` | **27.84 MiB** | Unity runtime + this project's `AndroidPort` layer + embedded `common_game_shaders` | Built from the repo + the maintainers' own GOG copy | PolyForm Noncommercial 1.0.0 for our layer; Unity ToS for the runtime |
| `brc-android-convert-1.2.0.zip` | **~5.3 MiB** | The Python converter + launcher scripts + the donor pack | **Original work** | PolyForm Noncommercial 1.0.0 |
| `brc-android-donor-pack.zip` | **5.27 MiB** | 51 Unity built-in/UPM compiled shaders + 12 PPv2 compute shaders + CGS catalogue + mesh map | Extracted from a Unity `2021.3.27f1` Android build | **Unity Companion License** (+ TMP / PPv2 package licences) |
| `SHA256SUMS.txt` | <1 KiB | Checksums | **Original work** | PolyForm Noncommercial 1.0.0 |

### What is inside the thin APK — audited

A byte-level audit of `assets/bin/Data/` inside the APK established that once the
9 `.fods` are stripped:

- **0** GOG-sourced textures
- **0** GOG-sourced meshes
- **0** GOG-sourced fonts
- **0** GOG-sourced levels
- **0** GOG-sourced graffiti
- **0** GOG-sourced music
- **0** GOG-sourced text

The only remaining media is **15 tiny UI sound effects (455 KB)** inside
`sharedassets0.resource`, which are Unity-side UI stubs that the game requires at
boot. Their removal is tracked as a future tightening item.

`assets/Assets/common_game_shaders` (1,091,796 B, `md5 09b6127c…`, ABI
`855d139bfe5014e3`) is **our own**
48 re-implemented shaders — no Team Reptile bytecode.

Everything else the game needs at runtime — the 85 data bundles and the 9 `.fods`
— is generated locally from the user's own GOG copy by
`brc-android-convert`.

### Why the donor pack is engine-only

`brc-android-donor-pack.zip` exists because the Android player must be able to
compile/interpret the Unity built-in shaders that the *user's own* converted
assets reference (`Standard`, `Particles/*`, `Skybox/*`, `Nature/Terrain/*`,
`Legacy Shaders/*`, `TextMeshPro/*`, `Hidden/PostProcessing/*`, the PPv2 compute
shaders). Those shaders belong to Unity, not to Bomb Rush Cyberfunk.

The exporter enforces this **in code**: it hard-fails if any of the 48 canonical
`common_game_shaders` names or any `Reptile/*` shader would be packed. The
package is 5.27 MiB precisely because it contains *only* engine shaders — a
"real" donor directory that also carries game shaders weighs ~1.09 GiB.

Use of those compiled engine shaders is governed by the **Unity Companion
License** as it applies to assets you are entitled to use with your Unity
installation. Nothing here grants rights to Unity's software.

---

## (c) User-Supplied GOG Install — **never distributed by us**

| Item | Location (inside the user's copy) | Handled how |
|---|---|---|
| 86 AssetBundles | `Bomb Rush Cyberfunk_Data/StreamingAssets/Assets/` | Read-only by the converter; output goes to `--out` |
| 9 `.fods` localizations | `Bomb Rush Cyberfunk_Data/StreamingAssets/Languages/` | Copied verbatim to `Languages/` |
| Decompiled C# | `Bomb Rush Cyberfunk_Data/Managed/*.dll` | Read by `ilspycmd` for *reference only*; never published |
| Unity project export | produced by AssetRipper | Stays on the builder's machine |

The converter **never writes into the GOG install**. It validates first, then
emits into `--out`.

---

## Data-flow summary

```text
        Team Reptile              Unity                  This project            You
  ┌────────────────────┐  ┌───────────────────┐  ┌──────────────────────┐  ┌──────────────┐
  │ GOG game data      │  │ Unity engine      │  │ AndroidPort layer    │  │ Your device  │
  │ (art, audio, text, │  │ + built-in/UPM    │  │ 48 clean-room shaders│  │ + your saves │
  │  levels, scripts)  │  │   shaders         │  │ converter + tooling  │  │              │
  └─────────┬──────────┘  └─────────┬─────────┘  └──────────┬───────────┘  └──────────────┘
            │                       │                       │
   never    │              engine   │            fully      │
  published │             shaders   │          published    │
            │                       ▼                       ▼
            │            ┌────────────────────┐  ┌──────────────────────┐
            │            │ donor pack (5.27M) │  │ source repo (text)   │
            │            │ APK runtime        │  │ GitHub Releases      │
            │            └─────────┬──────────┘  └──────────┬───────────┘
            │                      │                        │
            └──────────┬───────────┴────────────┬───────────┘
                       ▼                        ▼
              ┌─────────────────────────────────────────────┐
              │        YOUR machine, YOUR build             │
              │  converted bundles + thin APK on YOUR device │
              └─────────────────────────────────────────────┘
```

Nothing crosses from the left column to the right column automatically. Ever.

---

## Audit ritual (for maintainers)

Run these from the **maintainer workspace** (the script is not part of the
public repository):

```bash
./scripts/stage-release.sh            # sync + export + package + audit
./scripts/stage-release.sh --audit-only
```

The audit prints every forbidden hit with its path and exits non-zero on any
failure. A release is only published after a **100 % pass**.

Additionally, before publishing:

```bash
grep -rIl --exclude-dir=.git -e 'Assembly-CSharp' release/github-repo/    # only docs
find release/github-repo -type f | wc -l                                  # sanity
```

---

## If you are a rights holder

If you believe any content in this project exceeds acceptable use, please open
an issue or contact the maintainers directly and it will be removed promptly.
This is a non-commercial fan project with no revenue, no ads and no bundled game
data.
