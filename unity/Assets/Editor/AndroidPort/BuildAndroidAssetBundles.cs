// BRC Android port: rebuild ALL 86 gameplay AssetBundles for Android (ARM64).
// Bundle names + internal asset load paths are preserved EXACTLY so the
// runtime AssetBundleLibrary (GetCollectionByName) keeps working unchanged.
//   source : unity-project/Assets/AssetBundles/<bundle>/... (AssetRipper layout)
//   output : builds/AndroidAssetBundles/<bundle> (+ .manifest sidecars)
//   options: ChunkBasedCompression (LZ4 — LoadFromFile/Async-safe from
//            persistentDataPath; see AndroidAssets persistentDataPath union)
//   target : BuildTarget.Android (GLES3/Vulkan shaders, ASTC textures)
// `StandaloneWindows64` is a marker file in the Windows depot, not a bundle,
// and is intentionally excluded (86 real bundles, verified against
// Bomb Rush Cyberfunk_Data/StreamingAssets/Assets/).
// Run via menu BRC/Android/Rebuild All 86 AssetBundles for Android, or:
//   unity -batchmode -quit -projectPath unity-project \
//     -executeMethod BuildAndroidAssetBundles.RebuildAll -logFile logs/android-bundles.log
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

public static class BuildAndroidAssetBundles
{
    // Exact bundle names from Bomb Rush Cyberfunk_Data/StreamingAssets/Assets/
    // (minus the StandaloneWindows64 marker file). Order is alphabetical for
    // deterministic manifest generation.
    public static readonly string[] BundleNames = new[]
    {
        "character_animation", "characters", "city_assets", "common_assets",
        "common_game_shaders", "core", "coreassets", "credits", "credits_movie",
        "downhill", "downhill_assets", "downhill_buildable_assets",
        "downhill_combined_meshes", "downhill_sequences", "downhill_skybox",
        "enemies", "enemy_animation", "finalboss_animation", "finalboss_assets",
        "graffiti", "hideout", "hideout_assets", "hideout_buildable_assets",
        "hideout_combined_meshes", "hideout_pyramid_skybox", "hideout_sequences",
        "in_game_assets", "intro", "intro_assets", "japanese_fonts", "mainmenu",
        "mall", "mall_assets", "mall_buildable_assets", "mall_combined_meshes",
        "mall_sequences", "minimap", "mocap_animation", "mocap_animation_two",
        "music", "newsfx", "osaka", "osaka_assets", "osaka_buildable_assets",
        "osaka_combined_meshes", "osaka_sequences", "osaka_skybox",
        "playeranimation", "prelude", "prelude_assets", "prelude_buildable_assets",
        "prelude_combined_meshes", "prelude_sequences", "pyramid", "pyramid_assets",
        "pyramid_buildable_assets", "pyramid_combined_meshes", "pyramid_sequences",
        "pyramid_skybox", "sfx", "sfx_ambience", "sfx_ambience_story", "sfx_story",
        "square", "square_assets", "square_buildable_assets", "square_combined_meshes",
        "square_sequences", "square_skybox", "stable_fonts", "stable_fonts_extended",
        "storyanimation", "tower", "tower_assets", "tower_buildable_assets",
        "tower_combined_meshes", "tower_sequences", "tower_skyboxes",
        "user_interface", "voices_dialogue",
        "voices_group1_tryce_devil_shine_chief",
        "voices_group2_futurism_irene_flesh_coil",
        "voices_group3_bel_shine_rave_mesh",
        "voices_group4_red_felix_faux_dj",
        "voices_group5_vinyl_solace_franks_medusa",
        "voices_group6_dotexe_dotexeboss",
    };

    private const string BundleRoot = "Assets/AssetBundles";

    // Scene payload map (1:1 by bundle name, verified against the Windows
    // depot with `strings`: depot `intro` carries BuildPlayer-intro, depot
    // `mainmenu` carries BuildPlayer-mainMenu, depot `mall` carries
    // BuildPlayer-Mall, depot `prelude` carries BuildPlayer-Prelude, etc.).
    // The 13th scene, Bootstrap.unity, is deliberately EXCLUDED: it stays in
    // EditorBuildSettings (the APK's boot scene) and must NOT be bundled.
    // Scene file paths preserve exact on-disk casing (Mall.unity,
    // Prelude.unity, mainMenu.unity) so the bundled scene names match what
    // SceneManager.LoadSceneAsync() requests at runtime
    // (Bootstrap derives them via Path.GetFileNameWithoutExtension, stages
    // via Stage.ToString()).
    public static readonly System.Collections.Generic.Dictionary<string, string> SceneBundleMap =
        new System.Collections.Generic.Dictionary<string, string>
        {
            { "intro",    "Assets/GameManagement/Scenes/intro.unity" },
            { "core",     "Assets/GameManagement/Scenes/core.unity" },
            { "mainmenu", "Assets/GameManagement/Scenes/mainMenu.unity" },
            { "credits",  "Assets/GameManagement/Scenes/credits.unity" },
            { "hideout",  "Assets/Stages/Hideout/hideout.unity" },
            { "mall",     "Assets/Stages/Mall/Mall.unity" },
            { "downhill", "Assets/Stages/Downhill/downhill.unity" },
            { "osaka",    "Assets/Stages/Osaka/osaka.unity" },
            { "pyramid",  "Assets/Stages/Pyramid/pyramid.unity" },
            { "square",   "Assets/Stages/Square/square.unity" },
            { "tower",    "Assets/Stages/Tower/tower.unity" },
            { "prelude",  "Assets/Stages/Prelude/Prelude.unity" },
        };

    [MenuItem("BRC/Android/Rebuild All 86 AssetBundles for Android")]
    public static void RebuildAllMenu() { RebuildAll(); }

    // NOTE (probe 2026-12-01): the NAME-BASED BuildPipeline overload
    // (BuildAssetBundles without an explicit AssetBundleBuild[]) was tried and
    // abandoned — in batchmode on this machine the AssetDatabase bundle-name
    // index is unreadable ("all bundle names in DB: 0" even with every
    // importer marked), so the builder reports "No AssetBundle has been set
    // for this build" and returns null. The explicit path below is canonical.
    public static void RebuildAll()
    {
        RebuildAllExplicit();
    }

    // Fail-fast guard: explicit scene builds require every mapped scene
    // .meta to be UNMARKED on disk at Editor launch (see RebuildAllExplicit
    // header). Reads the .meta text directly — the AssetDatabase query index
    // is unreliable in batchmode. Returns false (and logs the one-line fix)
    // if any scene is marked OR any .meta is missing/unreadable; a sceneless
    // scene bundle would silently ship without its BuildPlayer-<scene> payload.
    private static bool GuardScenesUnmarkedOnDisk()
    {
        var marked = new System.Collections.Generic.List<string>();
        foreach (var kv in SceneBundleMap)
        {
            string metaPath = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(Application.dataPath),
                kv.Value + ".meta");
            try
            {
                foreach (string line in System.IO.File.ReadAllLines(metaPath))
                {
                    string t = line.Trim();
                    if (t.StartsWith("assetBundleName:") && t.Length > "assetBundleName:".Length)
                    {
                        marked.Add(kv.Value + " (" + t + ")");
                        break;
                    }
                }
            }
            catch (System.Exception e)
            {
                Debug.LogError($"[BRC/Android] Could not read scene .meta {metaPath}: {e.Message}. " +
                    "Aborting bundle rebuild (every mapped scene must have a readable .meta).");
                return false;
            }
        }
        if (marked.Count > 0)
        {
            Debug.LogError("[BRC/Android] Bundle rebuild ABORTED: scene .meta files are marked on disk. " +
                "Explicit scene builds require them UNMARKED at Editor launch or BuildPipeline throws " +
                "'Cannot mark assets and scenes in one AssetBundle'. Marked: " + string.Join(", ", marked.ToArray()) +
                ". Fix (GUIDs untouched) and re-launch Unity: sed -i 's/^  assetBundleName: .*/  assetBundleName:/' " +
                "unity-project/Assets/GameManagement/Scenes/*.unity.meta unity-project/Assets/Stages/*/*.unity.meta");
            return false;
        }
        Debug.Log("[BRC/Android] Scene .meta guard PASSED: all 12 scenes unmarked on disk.");
        return true;
    }

    // Fail-fast scene payload check used by staging: the scene file and its
    // .meta must exist and be readable, and the scene must be importable.
    // Never warn-and-continue: a missing scene yields a bundle with no
    // BuildPlayer-<scene> payload (the exact defect fixed on 2026-12-01).
    private static bool ScenePayloadReadable(string scenePath, string bundle)
    {
        string projectRoot = Path.GetDirectoryName(Application.dataPath);
        string abs = Path.Combine(projectRoot, scenePath);
        string meta = abs + ".meta";
        if (!File.Exists(abs))
        {
            Debug.LogError($"[BRC/Android] Scene file missing for bundle '{bundle}': {scenePath}");
            return false;
        }
        if (!File.Exists(meta))
        {
            Debug.LogError($"[BRC/Android] Scene .meta missing for bundle '{bundle}': {scenePath}.meta");
            return false;
        }
        try
        {
            File.ReadAllText(meta); // readability probe (permissions/encoding)
        }
        catch (System.Exception e)
        {
            Debug.LogError($"[BRC/Android] Scene .meta unreadable for bundle '{bundle}': {meta}: {e.Message}");
            return false;
        }
        if (AssetImporter.GetAtPath(scenePath) == null)
        {
            Debug.LogError($"[BRC/Android] Scene not importable for bundle '{bundle}': {scenePath}");
            return false;
        }
        return true;
    }

    // Fails the current build/abort branch. Batchmode throws
    // BuildFailedException so Unity exits non-zero (CI signal); the
    // interactive Editor only logs the error so MenuItem invocations stay
    // non-crashing.
    private static void FailBuild(string message)
    {
        Debug.LogError(message);
        if (Application.isBatchMode)
            throw new UnityEditor.Build.BuildFailedException(message);
    }

    // ---------------------------------------------------------------
    // P8-06 preflight guards
    // ---------------------------------------------------------------

    private static string DescribeApis(UnityEngine.Rendering.GraphicsDeviceType[] apis)
    {
        return apis == null || apis.Length == 0
            ? "(auto/default)"
            : string.Join(", ", apis.Select(a => a.ToString()).ToArray());
    }

    private static bool SameApis(UnityEngine.Rendering.GraphicsDeviceType[] a,
        UnityEngine.Rendering.GraphicsDeviceType[] b)
    {
        if (a == null || b == null) return a == b;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    // Restores the dual-API Android list (Vulkan + OpenGLES3) after a
    // BRC_FORCE_GLES3=1 probe. Used by BRC_FORCE_GLES3's finally block when the
    // pre-probe list was empty (auto/default) and therefore cannot be restored
    // verbatim.
    private static readonly UnityEngine.Rendering.GraphicsDeviceType[] CanonicalAndroidApis =
    {
        UnityEngine.Rendering.GraphicsDeviceType.Vulkan,
        UnityEngine.Rendering.GraphicsDeviceType.OpenGLES3,
    };

    // Build-shape gate (P8-06): a canonical Android bundle rebuild must compile
    // BOTH the GLES3 GLSL and the Vulkan SPIR-V program blobs into every shader
    // that lands in a bundle. PlayerSettings are process-global, so a
    // BRC_FORCE_GLES3=1 probe that failed to restore its temporary pin would
    // silently produce a GLES3-only bundle set (no Vulkan payload -> broken
    // rendering on Vulkan devices). Refuse to build in that state.
    private static bool GuardAndroidGraphicsApis()
    {
        bool forceGles3 = System.Environment.GetEnvironmentVariable("BRC_FORCE_GLES3") == "1";
        var apis = UnityEditor.PlayerSettings.GetGraphicsAPIs(BuildTarget.Android);
        Debug.Log("[BRC/Android] Android graphics APIs: " + DescribeApis(apis) +
            (forceGles3 ? " (BRC_FORCE_GLES3=1 is set)." : "."));
        if (forceGles3)
        {
            Debug.LogWarning("[BRC/Android] Android dual-API guard SKIPPED: BRC_FORCE_GLES3=1 explicitly pins " +
                "OpenGLES3 for this probe. A bundle set built this way must never be shipped.");
            return true;
        }
        bool hasGles3 = apis != null && apis.Contains(UnityEngine.Rendering.GraphicsDeviceType.OpenGLES3);
        bool hasVulkan = apis != null && apis.Contains(UnityEngine.Rendering.GraphicsDeviceType.Vulkan);
        if (hasGles3 && hasVulkan)
        {
            Debug.Log("[BRC/Android] Android dual-API guard PASSED: OpenGLES3 + Vulkan are both enabled " +
                "(bundles carry GLES3 GLSL + Vulkan SPIR-V program payloads).");
            return true;
        }
        Debug.LogError("[BRC/Android] Android dual-API guard FAILED: graphics APIs are " + DescribeApis(apis) +
            " (expected Vulkan + OpenGLES3). Building now would ship bundles with NO " +
            (hasVulkan ? "GLES3" : "Vulkan") + " shader program payload. Run " +
            "BRC/Android/Build Development APK (BuildAndroidApk.ConfigureForAndroidDev) — an earlier " +
            "BRC_FORCE_GLES3=1 probe leaves the list pinned if its restore was skipped — then retry.");
        return false;
    }

    // Color gate (P8-06): the Tier B1 Ambient shaders gate their per-pixel
    // `_Emission` fetch behind the LOCAL `_BRC_EMISSION` keyword. A material
    // that binds an emission texture while the keyword is OFF renders dark
    // neon/windows; a shader that lost its
    // `#pragma multi_compile_local _ _BRC_EMISSION` would strip the ON variant
    // from every bundle (common_game_shaders holds no material to rescue it).
    // READ-ONLY: the fix is Tools/Android Port > Sync _BRC_EMISSION Keywords.
    private static bool GuardEmissionKeywords()
    {
        var emissionShaders = new HashSet<string>(SyncEmissionKeywords.EmissionShaders,
            System.StringComparer.Ordinal);
        int scanned = 0;
        int matched = 0;
        int on = 0;
        int off = 0;
        int errors = 0;
        var misconfigured = new System.Collections.Generic.List<string>();
        var missingKeyword = new HashSet<string>(System.StringComparer.Ordinal);

        foreach (string guid in AssetDatabase.FindAssets("t:Material"))
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", System.StringComparison.Ordinal))
                continue;
            Material mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat == null) continue;
            scanned++;

            Shader shader = mat.shader;
            if (shader == null || !emissionShaders.Contains(shader.name)) continue;
            matched++;

            bool hasEmissionTexture = mat.HasProperty("_Emission") && mat.GetTexture("_Emission") != null;
            UnityEngine.Rendering.LocalKeyword keyword =
                shader.keywordSpace.FindKeyword(SyncEmissionKeywords.Keyword);
            if (!keyword.isValid)
            {
                if (missingKeyword.Add(shader.name))
                {
                    Debug.LogError("[BRC/Android] Emission guard: " + shader.name +
                        " does not declare `#pragma multi_compile_local _ " + SyncEmissionKeywords.Keyword +
                        "` (first material: " + path + ").");
                }
                errors++;
                continue;
            }
            bool isOn = mat.IsKeywordEnabled(keyword);
            if (isOn) on++; else off++;
            if (hasEmissionTexture && !isOn)
            {
                errors++;
                if (misconfigured.Count < 20) misconfigured.Add(path);
            }
            else if (!hasEmissionTexture && isOn)
            {
                Debug.LogWarning("[BRC/Android] Emission guard: " + SyncEmissionKeywords.Keyword +
                    " is ON but no `_Emission` texture is bound: " + path +
                    " (wasted texture fetch, not a visual bug).");
            }
        }

        Debug.Log("[BRC/Android] Emission guard: scanned " + scanned + " material(s), " + matched +
            " Ambient material(s) -> " + SyncEmissionKeywords.Keyword + " ON=" + on + " OFF=" + off +
            " (" + errors + " error(s)).");
        if (errors == 0)
        {
            return true;
        }
        foreach (string p in misconfigured)
        {
            Debug.LogError("[BRC/Android] Emission guard: emissive material is missing " +
                SyncEmissionKeywords.Keyword + ": " + p);
        }
        if (misconfigured.Count == 20 && errors > 20)
        {
            Debug.LogError("[BRC/Android] Emission guard: ... and " + (errors - 20) + " more.");
        }
        Debug.LogError("[BRC/Android] Emission guard FAILED: " + errors + " error(s). " +
            "Run Tools/Android Port > Sync _BRC_EMISSION Keywords before rebuilding.");
        return false;
    }

    // Diagnostic: dumps CollectBundleBuilds staging (per-bundle counts,
    // scene entries, cross-bundle duplicates) WITHOUT building.
    // Batchmode: Unity ... -executeMethod BuildAndroidAssetBundles.DumpStaging
    public static void DumpStaging()
    {
        AssignBundleNames();
        AssetBundleBuild[] builds = CollectBundleBuilds(BundleNames);
        if (builds == null)
        {
            FailBuild("[BRC/Android] DumpStaging ABORTED: staging failed " +
                "(missing/unreadable scene or scene .meta; see errors above).");
            return;
        }
        var seen = new System.Collections.Generic.Dictionary<string, string>();
        int dupes = 0;
        foreach (var b in builds)
        {
            int scenes = 0;
            foreach (string p in b.assetNames)
            {
                if (p.EndsWith(".unity")) scenes++;
                string prev;
                if (seen.TryGetValue(p, out prev)) { dupes++; Debug.LogError($"[BRC/Android] DUPLICATE asset '{p}' in '{prev}' + '{b.assetBundleName}'"); }
                else seen[p] = b.assetBundleName;
            }
            if (scenes > 0 || b.assetNames.Length < 3)
                Debug.Log($"[BRC/Android] bundle '{b.assetBundleName}': {b.assetNames.Length} assets ({scenes} scenes): " +
                    string.Join(", ", b.assetNames));
        }
        Debug.Log($"[BRC/Android] DumpStaging: {builds.Length} bundles, {seen.Count} unique assets, {dupes} duplicates.");
    }

    private static bool VerifyManifest(AssetBundleManifest manifest, string outDir)
    {
        // Verify: every expected bundle present, no extras, and every expected
        // bundle file on disk is non-empty (a 0-byte/missing bundle loads as
        // corrupt at runtime). Any problem is a hard failure.
        string[] built = manifest.GetAllAssetBundles();
        var expected = new HashSet<string>(BundleNames);
        var got = new HashSet<string>(built);
        var missing = expected.Where(b => !got.Contains(b)).ToArray();
        var extra = got.Where(b => !expected.Contains(b)).ToArray();
        var fileProblems = new System.Collections.Generic.List<string>();
        long totalBytes = 0;
        foreach (string b in BundleNames)
        {
            string f = Path.Combine(outDir, b);
            var fi = new FileInfo(f);
            if (!fi.Exists)
            {
                fileProblems.Add(b + " (file missing)");
                continue;
            }
            if (fi.Length == 0)
            {
                fileProblems.Add(b + " (0 bytes)");
                continue;
            }
            totalBytes += fi.Length;
        }
        Debug.Log($"[BRC/Android] Built {built.Length}/{BundleNames.Length} bundles, " +
            $"{totalBytes / (1024.0 * 1024.0):F1} MB total.");
        if (missing.Length > 0)
            Debug.LogError("[BRC/Android] MISSING bundles: " + string.Join(", ", missing));
        if (extra.Length > 0)
            Debug.LogError("[BRC/Android] UNEXPECTED extra bundles: " + string.Join(", ", extra));
        if (fileProblems.Count > 0)
            Debug.LogError("[BRC/Android] MISSING/EMPTY bundle files on disk: " + string.Join(", ", fileProblems.ToArray()));
        if (missing.Length == 0 && extra.Length == 0 && fileProblems.Count == 0)
        {
            Debug.Log("[BRC/Android] Bundle names + files VERIFIED: exact 86/86 match with Windows depot, every file non-empty.");
            Debug.Log("[BRC/Android] Check the Editor log for shader compiler warnings " +
                "('" + "Shader warning" + "' / 'Shader error') — zero errors expected (see docs/SHADERS.md).");
            return true;
        }
        return false;
    }

    // Canonical full rebuild: 74 asset bundles via folder-glob explicit
    // entries + 12 scene bundles as SCENE-ONLY explicit entries (see
    // CollectBundleBuilds). Scene-only entries build WITH BuildPlayer-<scene>
    // payload plus auto-included scene deps; explicit scene+asset mixes are
    // illegal ("Cannot mark assets and scenes in one AssetBundle"), and an
    // explicitly-staged scene whose importer is marked gets silently dropped
    // (no file written) — hence GuardScenesUnmarkedOnDisk() + the never-mark-
    // scenes rule in AssignBundleNames. Every rebuild must be launched with
    // unmarked scene .metas (committed state is unmarked; a previous session's
    // quit-flush re-marks them — restore with:
    //   sed -i 's/^  assetBundleName: .*/  assetBundleName:/' \
    //     unity-project/Assets/GameManagement/Scenes/*.unity.meta \
    //     unity-project/Assets/Stages/*/*.unity.meta
    // (GUIDs untouched — only the assetBundleName line is edited.)
    public static void RebuildAllExplicit()
    {
        // Gate (P8-06): the Android API list must still be [Vulkan, OpenGLES3]
        // — a leaked BRC_FORCE_GLES3=1 pin would ship GLES3-only shader blobs.
        if (!GuardAndroidGraphicsApis())
        {
            FailBuild("[BRC/Android] Bundle rebuild ABORTED: Android graphics API list must contain both " +
                "Vulkan and OpenGLES3 (see error above).");
            return;
        }

        // Gate: no dummy AssetRipper shaders may remain in the bundle sources.
        if (!ValidateAndroidShaders.Validate(logOnly: true))
        {
            FailBuild("[BRC/Android] Bundle rebuild ABORTED: shader validation failed. " +
                "Run BRC/Android/Validate Shaders for Android and see docs/SHADERS.md.");
            return;
        }

        // Gate (P8-02): every bundle shader is canonical (single copy, unique
        // GUID, living in common_game_shaders) and every bundle material
        // resolves to a canonical / built-in / intentional UPM shader. A
        // duplicate shader GUID here splits shader RAM/PSOs and re-injects
        // cross-bundle dependencies into common_game_shaders.
        if (!DeduplicateBundleShaders.VerifyCanonicalShaders())
        {
            FailBuild("[BRC/Android] Bundle rebuild ABORTED: canonical shader verification failed " +
                "(see errors above). Run BRC/Android/Verify Canonical Bundle Shaders.");
            return;
        }

        // Gate (Tier B1): every emissive Ambient material must carry the
        // `_BRC_EMISSION` local keyword, and every Ambient shader must declare
        // it — otherwise neon/windows render dark (keyword missing on a bound
        // emission texture) or the ON variant is stripped from the bundles.
        if (!GuardEmissionKeywords())
        {
            FailBuild("[BRC/Android] Bundle rebuild ABORTED: `_BRC_EMISSION` keyword sync failed " +
                "(see errors above). Run Tools/Android Port > Sync _BRC_EMISSION Keywords.");
            return;
        }

        if (!GuardScenesUnmarkedOnDisk())
        {
            FailBuild("[BRC/Android] Bundle rebuild ABORTED: scene .meta guard failed (see error above).");
            return;
        }

        // Gate: EasyDecal writes runtime geometry into the 0-vertex
        // `Decal Mesh*.asset` templates (DynamicMesh.CopyGeometryData), so a
        // non-readable template silently blanks every graffiti indicator and
        // sprayed design. On-disk check (stale-index-proof) of all 818
        // templates before staging.
        if (!EasyDecalMeshReadability.Validate())
        {
            FailBuild("[BRC/Android] Bundle rebuild ABORTED: EasyDecal decal-mesh readability guard failed. " +
                "Run BRC/Android/Restore EasyDecal Mesh Readability, then rebuild (see errors above).");
            return;
        }

        AssignBundleNames();
        string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "builds", "AndroidAssetBundles"));
        Directory.CreateDirectory(outDir);
        Debug.Log($"[BRC/Android] Building {BundleNames.Length} bundles -> {outDir}");

        // Explicit per-bundle asset lists (NOT the AssetDatabase bundle-name
        // reverse map, which sits empty in batchmode): CollectBundleBuilds
        // stages folders for the 74 asset bundles and scenes-only for the 12
        // scene bundles. Requires the scene-.meta guard above.
        AssetBundleBuild[] builds = CollectBundleBuilds(BundleNames);
        if (builds == null)
        {
            FailBuild("[BRC/Android] Bundle rebuild ABORTED: staging failed " +
                "(missing/unreadable scene or scene .meta; see errors above).");
            return;
        }
        int staged = builds.Sum(b => b.assetNames.Length);
        Debug.Log($"[BRC/Android] Staged {staged} assets across {builds.Length} explicit bundle builds.");

        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
            outDir,
            builds,
            // P8-06/P8-08: StrictMode is DELIBERATELY NOT used. The PPv2
            // `PostProcessResources` dependency closure pulls in 12
            // `Assets/Shaders/UPM/com.unity.postprocessing@3.4.0/**.compute`
            // assets that declare `#pragma exclude_renderers gles gles3`
            // (AutoExposure, ExposureHistogram, GaussianDownsample, Histogram,
            // Lut3DBaker, MultiScaleVO*, Texture3DLerp, Vectorscope, Waveform).
            // For the GLES3 half of this dual-API Android build Unity reports
            // each of them as "Compute shader X was not imported correctly"
            // and counts them as build errors — a PRE-EXISTING benign condition
            // present in every green 86-bundle build before P8-06. StrictMode
            // turns those 12 notices into a hard `BuildPipeline.BuildAssetBundles
            // returned null` failure with 0 real shader/asset errors, so it
            // cannot be used here. Damage detection stays covered by
            // VerifyManifest (exact 86/86 names + every file non-empty), the
            // pre-build shader/canonical/emission/EasyDecal guards above, and
            // the post-build `error CS` / `Shader error` / `Not allowed to
            // access` log sweep in the offline proof pass.
            // NEVER add DisableLoadAssetByFileName /
            // DisableLoadAssetByFileNameWithExtension here: the runtime loads
            // bundle-internal assets by name.
            BuildAssetBundleOptions.ChunkBasedCompression,
            BuildTarget.Android);

        if (manifest == null)
        {
            FailBuild("[BRC/Android] BuildPipeline.BuildAssetBundles returned null. See Editor log.");
            return;
        }

        if (!VerifyManifest(manifest, outDir))
        {
            FailBuild("[BRC/Android] Bundle rebuild FAILED verification: " +
                "missing/extra bundles or missing/empty bundle files (see errors above).");
            return;
        }
    }

    // Assigns bundle names deterministically from top-level folders so every
    // asset under Assets/AssetBundles/<name>/ lands in bundle <name>.
    // The 12 streamed scenes are DELIBERATELY NEVER MARKED (neither in-memory
    // nor on disk): an explicitly-staged scene whose importer carries a bundle
    // mark is silently dropped from the explicit entry (Unity defers it to the
    // AssetDatabase name map, which is unreadable in batchmode, so no file is
    // written), while an unmarked scene builds with its auto-included deps.
    // CollectBundleBuilds stages scene bundles as [scene] only; same-bundle
    // folder marks do not block auto-inclusion (only separate-bundle marks
    // exclude). GuardScenesUnmarkedOnDisk fails fast if a previous session's
    // quit-flush re-marked the scene .metas — clear them and re-launch.
    // Scene .meta GUIDs are untouched — only importer.assetBundleName is set.
    public static void AssignBundleNames()
    {
        // Clear stale assignments first (AssetRipper layout must map 1:1).
        foreach (string ab in AssetDatabase.GetAllAssetBundleNames())
            AssetDatabase.RemoveAssetBundleName(ab, true);

        int assigned = 0;
        foreach (string bundle in BundleNames)
        {
            string folder = $"{BundleRoot}/{bundle}";
            if (!AssetDatabase.IsValidFolder(folder))
            {
                Debug.LogWarning($"[BRC/Android] Bundle folder missing in project: {folder} (skipped)");
                continue;
            }
            string[] guids = AssetDatabase.FindAssets("", new[] { folder });
            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (Directory.Exists(path)) continue; // folders carry no bundle payload
                var importer = AssetImporter.GetAtPath(path);
                if (importer == null) continue;
                if (importer.assetBundleName != bundle)
                {
                    importer.assetBundleName = bundle;
                    assigned++;
                }
            }
        }
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();
        Debug.Log($"[BRC/Android] Bundle names assigned: {assigned} folder assets across {BundleNames.Length} bundles (scenes stay unmarked by design).");
    }

    // Enumerates depot folders directly into explicit AssetBundleBuild entries
    // (Ordinal-sorted asset order for deterministic builds). The 12 scene
    // bundles are staged SCENE-ONLY ([scene.unity], no folder assets):
    // Unity forbids explicit scene+asset mixes ("Cannot mark assets and
    // scenes in one AssetBundle"), while a scene-only entry builds fine and
    // AUTO-INCLUDES everything the scene references (e.g. depot `intro` =
    // BuildPlayer-intro + Cubemap payload from the scene's skybox reference —
    // reproduced byte-deterministically: two independent scene-only builds of
    // `intro` both produced the identical 2,015,615-byte bundle). Folder
    // assets under a scene bundle's depot folder therefore ride along via
    // auto-include when scene-referenced (same-bundle marks do not block
    // inclusion — only separate-bundle marks exclude); the depot itself could
    // only have been built this way, so scene-only staging reproduces depot
    // membership by construction. Used by RebuildAll (all 86) and DumpStaging.
    public static AssetBundleBuild[] CollectBundleBuilds(string[] names)
    {
        var list = new System.Collections.Generic.List<AssetBundleBuild>();
        foreach (string bundle in names)
        {
            string scenePath;
            if (SceneBundleMap.TryGetValue(bundle, out scenePath))
            {
                if (!ScenePayloadReadable(scenePath, bundle))
                    return null; // fail fast: never stage a sceneless scene bundle
                list.Add(new AssetBundleBuild
                {
                    assetBundleName = bundle,
                    assetNames = new[] { scenePath }
                });
                continue;
            }
            string folder = $"{BundleRoot}/{bundle}";
            if (!AssetDatabase.IsValidFolder(folder))
            {
                Debug.LogWarning($"[BRC/Android] Bundle folder missing in project: {folder} (skipped)");
                continue;
            }
            var assetPaths = AssetDatabase.FindAssets("", new[] { folder })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(p => !Directory.Exists(p) && AssetImporter.GetAtPath(p) != null)
                .ToList();
            list.Add(new AssetBundleBuild
            {
                assetBundleName = bundle,
                assetNames = assetPaths.OrderBy(p => p, System.StringComparer.Ordinal).ToArray()
            });
        }
        return list.ToArray();
    }

    // Diagnostic/iteration helper: builds exactly ONE bundle named by the
    // BRC_SINGLE_BUNDLE environment variable (same options/target/output dir
    // as RebuildAll). Used to bisect build crashes without rebuilding all 86.
    // Batchmode: BRC_SINGLE_BUNDLE=characters Unity ... -executeMethod
    //   BuildAndroidAssetBundles.RebuildSingleFromEnv
    // If BRC_FORCE_GLES3=1, this entry point pins the Android graphics API list
    // to OpenGLES3 for the duration of the build and ALWAYS restores the
    // pre-probe list in a `finally` (see the wrapper below). Rationale: Unity
    // 2021.3.27f1 can SIGFPE-crash in SubProgramBlobWriter::Flush while
    // serializing multi-API shader program blobs for bundles; narrowing to
    // GLES3 isolates whether the Vulkan leg is the crasher. The pin is
    // process-global PlayerSettings state, so leaking it would make every
    // later 86-bundle rebuild ship GLES3-only shader blobs.
    public static void RebuildSingleFromEnv()
    {
        if (System.Environment.GetEnvironmentVariable("BRC_FORCE_GLES3") != "1")
        {
            RebuildSingleFromEnvCore();
            return;
        }

        var originalApis = UnityEditor.PlayerSettings.GetGraphicsAPIs(BuildTarget.Android);
        Debug.Log("[BRC/Android] BRC_FORCE_GLES3=1: temporarily pinning Android graphics APIs to OpenGLES3 only " +
            "(previous list: " + DescribeApis(originalApis) + "). The list is restored in a finally block.");
        UnityEditor.PlayerSettings.SetGraphicsAPIs(BuildTarget.Android,
            new[] { UnityEngine.Rendering.GraphicsDeviceType.OpenGLES3 });
        try
        {
            RebuildSingleFromEnvCore();
        }
        finally
        {
            // Restore the ORIGINAL dual-API list even when the build threw
            // (BuildFailedException on a failed single-bundle probe). If the
            // pre-probe list was empty (auto/default) it cannot be restored
            // verbatim, so the canonical [Vulkan, OpenGLES3] list is applied.
            var restoreApis = originalApis != null && originalApis.Length > 0
                ? originalApis
                : CanonicalAndroidApis;
            UnityEditor.PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, restoreApis);
            var restored = UnityEditor.PlayerSettings.GetGraphicsAPIs(BuildTarget.Android);
            Debug.Log("[BRC/Android] Restored Android graphics APIs after BRC_FORCE_GLES3 probe: " +
                DescribeApis(restored) + ".");
            if (!SameApis(restored, restoreApis))
            {
                Debug.LogError("[BRC/Android] Android graphics API restore FAILED (expected " +
                    DescribeApis(restoreApis) + ", got " + DescribeApis(restored) +
                    "). Re-run BRC/Android/Build Development APK so later bundle rebuilds keep Vulkan SPIR-V.");
            }
            else if (originalApis == null || originalApis.Length == 0)
            {
                Debug.LogWarning("[BRC/Android] Pre-probe Android graphics API list was empty (auto/default); " +
                    "applied the canonical [Vulkan, OpenGLES3] list instead.");
            }
        }
    }

    private static void RebuildSingleFromEnvCore()
    {
        string name = System.Environment.GetEnvironmentVariable("BRC_SINGLE_BUNDLE");
        if (string.IsNullOrEmpty(name))
        {
            FailBuild("[BRC/Android] BRC_SINGLE_BUNDLE is not set; nothing to build.");
            return;
        }
        if (System.Array.IndexOf(BundleNames, name) < 0
            && string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("BRC_DIRECT_PATHS")))
        {
            FailBuild($"[BRC/Android] Unknown bundle '{name}'. Expected one of the 86 exact depot names.");
            return;
        }
        if (!GuardScenesUnmarkedOnDisk())
        {
            FailBuild($"[BRC/Android] Single-bundle build for '{name}' ABORTED by scene .meta guard (see above). " +
                "Re-launch Unity after clearing scene marks if the scene must be staged.");
            return;
        }
        var apis = UnityEditor.PlayerSettings.GetGraphicsAPIs(BuildTarget.Android);
        Debug.Log("[BRC/Android] Android graphics APIs before build: " + DescribeApis(apis));
        AssignBundleNames();
        string outDir = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "builds", "AndroidAssetBundles"));
        Directory.CreateDirectory(outDir);
        // BRC_BUILD_TARGET overrides the bundle platform (default Android).
        // "StandaloneLinux64" control tells systemic-Android-serialization
        // apart from content bugs: if the same shader serializes fine for a
        // desktop target, the Android shader-blob writer on this Linux Editor
        // is the broken leg.
        BuildTarget platTarget = BuildTarget.Android;
        string platEnv = System.Environment.GetEnvironmentVariable("BRC_BUILD_TARGET");
        if (platEnv == "StandaloneLinux64") platTarget = BuildTarget.StandaloneLinux64;
        Debug.Log($"[BRC/Android] Building single bundle '{name}' -> {outDir} (target {platTarget})");
        string[] assetPaths;
        string mappedScene;
        if (SceneBundleMap.TryGetValue(name, out mappedScene))
        {
            // Scene bundle: stage the scene ONLY (mirrors CollectBundleBuilds).
            // Explicit scene+asset mixes are illegal ("Cannot mark assets and
            // scenes in one AssetBundle"); the scene auto-includes its deps.
            // BRC_DIRECT_PATHS below can still override for probing (at the
            // operator's own mixing risk).
            if (!ScenePayloadReadable(mappedScene, name))
            {
                FailBuild($"[BRC/Android] Single-bundle build for '{name}' ABORTED: " +
                    "scene payload missing/unreadable (see errors above).");
                return;
            }
            assetPaths = new[] { mappedScene };
            Debug.Log($"[BRC/Android] Scene bundle '{name}': staging scene only: {mappedScene}");
        }
        else
        {
            string[] databasePaths = AssetDatabase.GetAssetPathsFromAssetBundle(name);
            Debug.Log($"[BRC/Android] GetAssetPathsFromAssetBundle('{name}') -> {databasePaths.Length} assets; " +
                $"all bundle names in DB: {AssetDatabase.GetAllAssetBundleNames().Length}");
            string folder = $"{BundleRoot}/{name}";
            if (AssetDatabase.IsValidFolder(folder))
            {
                // ALWAYS enumerate the depot folder on top of the AssetDatabase
                // bundle-tag map (same folder enumeration as full-build
                // CollectBundleBuilds). In batchmode GetAssetPathsFromAssetBundle
                // can return only a partial set (e.g. just
                // BRCGameplayShaders.shadervariants for common_game_shaders),
                // silently dropping the rest of the folder's shaders.
                string[] folderPaths = AssetDatabase.FindAssets("", new[] { folder })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .Where(p => !string.IsNullOrEmpty(p)
                        && !Directory.Exists(p)
                        && !p.EndsWith(".meta", System.StringComparison.OrdinalIgnoreCase)
                        && AssetImporter.GetAtPath(p) != null)
                    .ToArray();
                assetPaths = databasePaths
                    .Concat(folderPaths)
                    .Where(p => !string.IsNullOrEmpty(p)
                        && !Directory.Exists(p)
                        && !p.EndsWith(".meta", System.StringComparison.OrdinalIgnoreCase))
                    .Distinct(System.StringComparer.Ordinal)
                    .OrderBy(p => p, System.StringComparer.Ordinal)
                    .ToArray();
                Debug.Log($"[BRC/Android] Folder enumeration under {folder} -> {folderPaths.Length} assets " +
                    $"(merged with {databasePaths.Length} AssetDatabase tag(s) -> {assetPaths.Length} unique assets)");
            }
            else
            {
                assetPaths = databasePaths
                    .Where(p => !string.IsNullOrEmpty(p)
                        && !Directory.Exists(p)
                        && !p.EndsWith(".meta", System.StringComparison.OrdinalIgnoreCase))
                    .Distinct(System.StringComparer.Ordinal)
                    .OrderBy(p => p, System.StringComparer.Ordinal)
                    .ToArray();
            }
        }
        assetPaths = assetPaths.OrderBy(p => p, System.StringComparer.Ordinal).ToArray();

        // Hard pre-build integrity guard for common_game_shaders: the single-
        // bundle AssetDatabase tag map silently dropped shader files in the
        // past, so verify EVERY .shader file on disk under
        // Assets/AssetBundles/common_game_shaders/Shader/ is staged before the
        // build runs. (Runs before the BRC_SLICE / BRC_ONLY_SUBSTRING
        // diagnostic filters so intentional single-shader probes still work.)
        if (name == "common_game_shaders")
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            string normalizedRoot = projectRoot.Replace('\\', '/').TrimEnd('/') + "/";
            string shaderFolderAssetPath = $"{BundleRoot}/common_game_shaders/Shader";
            string shaderFolderDisk = Path.Combine(projectRoot, shaderFolderAssetPath.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(shaderFolderDisk))
            {
                string message = $"[BRC/Android] common_game_shaders integrity guard FAILED: shader folder missing on disk: {shaderFolderDisk}";
                Debug.LogError(message);
                throw new System.InvalidOperationException(message);
            }
            string[] diskShaders = Directory.GetFiles(shaderFolderDisk, "*.shader", SearchOption.AllDirectories)
                .Select(p =>
                {
                    string normalized = p.Replace('\\', '/');
                    return normalized.StartsWith(normalizedRoot, System.StringComparison.Ordinal)
                        ? normalized.Substring(normalizedRoot.Length)
                        : normalized;
                })
                .OrderBy(p => p, System.StringComparer.Ordinal)
                .ToArray();
            var stagedSet = new HashSet<string>(assetPaths, System.StringComparer.Ordinal);
            string[] missingShaders = diskShaders.Where(p => !stagedSet.Contains(p)).ToArray();
            int stagedShaderCount = assetPaths.Count(p => p.EndsWith(".shader", System.StringComparison.OrdinalIgnoreCase));
            if (missingShaders.Length > 0)
            {
                string message = $"[BRC/Android] common_game_shaders integrity guard FAILED: " +
                    $"{missingShaders.Length}/{diskShaders.Length} .shader file(s) on disk are missing from assetPaths: " +
                    string.Join(", ", missingShaders) +
                    $" (staged .shader assets: {stagedShaderCount}, total staged assets: {assetPaths.Length})";
                Debug.LogError(message);
                throw new System.InvalidOperationException(message);
            }
            Debug.Log($"[BRC/Android] common_game_shaders integrity guard PASSED: " +
                $"{diskShaders.Length}/{diskShaders.Length} .shader files on disk staged " +
                $"({stagedShaderCount} .shader assets, {assetPaths.Length} total assets staged).");
        }

        // Bisection support: BRC_SLICE=min-max keeps only assetPaths[min..max)
        // over Ordinal-sorted paths (e.g. 0-20 of 40). Unset = whole bundle.
        // BRC_ONLY_SUBSTRING alternatively keeps only paths containing the
        // given Ordinal substring (e.g. a single shader filename). Both may
        // combine; slice applies first.
        string slice = System.Environment.GetEnvironmentVariable("BRC_SLICE");
        if (!string.IsNullOrEmpty(slice))
        {
            var parts = slice.Split('-');
            int lo = int.Parse(parts[0]), hi = int.Parse(parts[1]);
            lo = System.Math.Max(0, lo); hi = System.Math.Min(assetPaths.Length, hi);
            assetPaths = assetPaths.Skip(lo).Take(hi - lo).ToArray();
            Debug.Log($"[BRC/Android] BRC_SLICE={slice} -> {assetPaths.Length} assets: " +
                string.Join(", ", assetPaths.Select(p => System.IO.Path.GetFileName(p)).ToArray()));
        }
        string only = System.Environment.GetEnvironmentVariable("BRC_ONLY_SUBSTRING");
        if (!string.IsNullOrEmpty(only))
        {
            assetPaths = assetPaths.Where(p => p.Contains(only)).ToArray();
            Debug.Log($"[BRC/Android] BRC_ONLY_SUBSTRING={only} -> {assetPaths.Length} assets: " +
                string.Join(", ", assetPaths.Select(p => System.IO.Path.GetFileName(p)).ToArray()));
        }
        string direct = System.Environment.GetEnvironmentVariable("BRC_DIRECT_PATHS");
        if (!string.IsNullOrEmpty(direct))
        {
            assetPaths = direct.Split(',')
                .Select(p => p.Trim())
                .Where(p => !string.IsNullOrEmpty(p))
                .ToArray();
            Debug.Log($"[BRC/Android] BRC_DIRECT_PATHS -> {assetPaths.Length} assets: " +
                string.Join(", ", assetPaths));
        }
        // Diagnostic: BRC_FORCE_REIMPORT=1 force-reimports every staged asset
        // (bypasses possibly-corrupt cached import artifacts) before building.
        string forceReimport = System.Environment.GetEnvironmentVariable("BRC_FORCE_REIMPORT");
        if (forceReimport == "1")
        {
            foreach (string p in assetPaths)
                AssetDatabase.ImportAsset(p, ImportAssetOptions.ForceUpdate);
            Debug.Log($"[BRC/Android] Force-reimported {assetPaths.Length} staged assets.");
        }
        var build = new AssetBundleBuild
        {
            assetBundleName = name,
            assetNames = assetPaths
        };
        AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
            outDir,
            new[] { build },
            BuildAssetBundleOptions.ChunkBasedCompression,
            platTarget);
        if (manifest == null)
        {
            FailBuild($"[BRC/Android] Single-bundle build returned null manifest for '{name}'. See Editor log.");
            return;
        }
        string builtFile = Path.Combine(outDir, name);
        var builtInfo = new FileInfo(builtFile);
        if (!builtInfo.Exists || builtInfo.Length == 0)
        {
            FailBuild($"[BRC/Android] Single-bundle build reported a manifest for '{name}' but the output " +
                $"bundle is missing/empty: {builtFile}");
            return;
        }
        Debug.Log($"[BRC/Android] Single-bundle build done for '{name}' " +
            $"({builtInfo.Length / (1024.0 * 1024.0):F1} MB). Manifest bundles: " +
            string.Join(", ", manifest.GetAllAssetBundles()));
    }
}
