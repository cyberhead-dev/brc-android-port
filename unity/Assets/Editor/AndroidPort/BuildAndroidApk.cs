// BRC Android port: ARM64 APK build entry points.
// Menu: BRC/Android/Build Development APK (ARM64, IL2CPP, Vulkan + GLES3)
//       BRC/Android/Build Playtest APK  (shipping-shaped player, debug-signed)
//       BRC/Android/Build Release APK   (D4-01 permanent release keystore)
// Batchmode (dev):
//   Unity -batchmode -nographics -quit -projectPath unity-project \
//     -buildTarget Android -executeMethod BuildAndroidApk.BuildDevelopmentApk \
//     -logFile logs/unity-android-build.log
// Batchmode (release, after exporting the four BRC_KEYSTORE_* variables):
//   Unity -batchmode -nographics -quit -projectPath unity-project \
//     -buildTarget Android -executeMethod BuildAndroidApk.BuildReleaseApk \
//     -logFile logs/unity-release-build.log
// Output: builds/brc-dev.apk, builds/brc-playtest.apk, builds/brc-release.apk
// (code + Bootstrap scene only; 86 gameplay bundles ship separately in
// builds/AndroidAssetBundles/ and are pushed to persistentDataPath for fast
// iteration — see docs/SHADERS.md + AndroidAssets).
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Build;          // Il2CppCodeGeneration (UnityEditor.Build.Il2CppCodeGeneration)
using UnityEditor.Build.Reporting;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

public static class BuildAndroidApk
{
    public const string PackageId = "red.cyberhead.brc";
    public const int MinSdk = 24;      // Android 7.0 — task requirement (>= 24)
    public const int TargetSdk = 33;  // Unity 2021.3 highest stably supported

    [MenuItem("BRC/Android/Build Development APK (ARM64, IL2CPP, Vulkan + GLES3)")]
    public static void BuildDevelopmentApkMenu() { BuildDevelopmentApk(); }

    [MenuItem("BRC/Android/Build Playtest APK (ARM64, IL2CPP, Vulkan + GLES3, no dev watermark/overlays)")]
    public static void BuildPlaytestApkMenu() { BuildPlaytestApk(); }

    [MenuItem("BRC/Android/Build Release APK (D4-01 permanent release keystore)")]
    public static void BuildReleaseApkMenu() { BuildReleaseApk(); }

    public static void BuildDevelopmentApk()
    {
        ConfigureForAndroid(true);

        string outApk = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "builds", "brc-dev.apk"));
        Directory.CreateDirectory(Path.GetDirectoryName(outApk));

        string[] scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        if (scenes.Length == 0)
        {
            FailBuild("[BRC/Android] No enabled scenes in EditorBuildSettings; aborting APK build.");
            return;
        }
        Debug.Log("[BRC/Android] APK scenes: " + string.Join(", ", scenes));

        var opts = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = outApk,
            target = BuildTarget.Android,
            targetGroup = BuildTargetGroup.Android,
            options = BuildOptions.Development | BuildOptions.AllowDebugging,
        };
        Debug.Log($"[BRC/Android] Building DEVELOPMENT APK -> {outApk} " +
            $"(target {opts.target}, options {opts.options}) ...");

        BuildReport report = BuildPipeline.BuildPlayer(opts);
        if (report == null)
        {
            FailBuild("[BRC/Android] BuildPipeline.BuildPlayer returned a null report; aborting APK build.");
            return;
        }
        Debug.Log($"[BRC/Android] Build result: {report.summary.result} " +
            $"in {report.summary.totalTime.TotalSeconds:F1}s, " +
            $"size {report.summary.totalSize} bytes -> {outApk}");
        if (report.summary.result != BuildResult.Succeeded)
        {
            Debug.LogError("[BRC/Android] APK build FAILED. See full log + triage mapping in docs/PORT_STATUS.md.");
            foreach (var step in report.steps)
                if (step.messages.Any(m => m.type == LogType.Error || m.type == LogType.Exception))
                    foreach (var msg in step.messages)
                        Debug.LogError($"[BRC/Android][{step.name}] {msg.type}: {msg.content}");
            FailBuild("[BRC/Android] APK build FAILED (BuildResult != Succeeded).");
            return;
        }

        var fi = new FileInfo(outApk);
        if (!fi.Exists || fi.Length == 0)
        {
            FailBuild($"[BRC/Android] APK build reported success but the output APK is missing/empty: {outApk}");
            return;
        }
        VerifyApkBootConfigMultithreaded(outApk);
        VerifyApkGameMode(outApk, true);
        VerifyApkThinPackaging(outApk, true);

        Debug.Log($"[BRC/Android] APK OK: {fi.Length / (1024.0 * 1024.0):F1} MB. " +
            $"Install: ./scripts/android-deploy.sh builds/brc-dev.apk {PackageId}");
    }

    /// <summary>
    /// CLEAN playtest build: identical platform settings to the dev APK
    /// (IL2CPP/ARM64/GLES3/min24/target33/red.cyberhead.brc/landscape/Minimal
    /// stripping) but a TRUE non-development build:
    /// <list type="bullet">
    /// <item>no Development Build watermark (engine-level, dev-builds only),</item>
    /// <item><see cref="Reptile.AndroidPort.AndroidFpsOverlay"/> hidden — its
    /// <c>DefaultVisible</c> const is false without DEVELOPMENT_BUILD,</item>
    /// <item><see cref="Reptile.AndroidPort.AndroidInputProbe"/> hidden — its
    /// OnGUI is gated on the FPS overlay's <c>Visible</c> flag,</item>
    /// <item>IL2CPP <see cref="Il2CppCompilerConfiguration.Master"/> compiler
    /// config (Track 2 / T2.4): Master is Unity's "shipping version"
    /// configuration and enables every optimisation the C++ toolchain offers
    /// (on top of Release's -O2/-O3 it adds the link-time/cross-module work),
    /// which is exactly what the frame-time-sensitive 120 Hz playtest build
    /// wants; the dev APK keeps <see cref="Il2CppCompilerConfiguration.Debug"/>
    /// so its symbols/debugger stay usable. Stripping stays Minimal with the
    /// existing link.xml wholesale-preserve cover (do NOT tighten).</item>
    /// <item>IL2CPP code generation <see cref="Il2CppCodeGeneration.OptimizeSize"/>
    /// (Pass 9 / P9-03, promoted 2026-12-09 after the RP6 on-device A/B:
    /// 105.23 -> 109.81 avg fps, p90 16.64 -> 8.32 ms, dropped frames
    /// 12.46% -> 8.63%, libil2cpp.so -12.20 MiB / -29.4%); the dev APK keeps
    /// <see cref="Il2CppCodeGeneration.OptimizeSpeed"/>.</item>
    /// </list>
    /// Output: builds/brc-playtest.apk. Batchmode:
    ///   Unity -batchmode -nographics -quit -projectPath unity-project \
    ///     -buildTarget Android -executeMethod BuildAndroidApk.BuildPlaytestApk \
    ///     -logFile logs/unity-playtest-build.log
    /// </summary>
    public static void BuildPlaytestApk()
    {
        // ONE clean configuration pass for the shipping-shaped player: this
        // sets IL2CPP Master, development=false, forceInternetPermission=false,
        // no-callstack Log/Warning, blitType=Auto, maxAspectRatio=2.4, … — the
        // old code called ConfigureForAndroidDev() (which wrote dev/debug/
        // Internet=true to ProjectSettings.asset and saved it) and only then
        // flipped the flags back.
        ConfigureForAndroid(false);
        Debug.Log("[BRC/Android] Playtest overrides: " +
            $"compiler={PlayerSettings.GetIl2CppCompilerConfiguration(BuildTargetGroup.Android)}, " +
            $"stripping={PlayerSettings.GetManagedStrippingLevel(BuildTargetGroup.Android)} (Minimal kept; link.xml covers game/reflection assemblies), " +
            $"dev={EditorUserBuildSettings.development}, dbg={EditorUserBuildSettings.allowDebugging}, " +
            $"internet={PlayerSettings.Android.forceInternetPermission}, " +
            $"blit={PlayerSettings.Android.blitType}, maxAspect={PlayerSettings.Android.maxAspectRatio:0.##}, " +
            $"stackTrace(log/warn)={PlayerSettings.GetStackTraceLogType(LogType.Log)}/{PlayerSettings.GetStackTraceLogType(LogType.Warning)}, " +
            $"openGLGpuRecorders={PlayerSettings.enableOpenGLProfilerGPURecorders}. " +
            "Watermark/overlays off by construction (non-dev player).");

        string outApk = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "builds", "brc-playtest.apk"));
        BuildShippingApk(outApk, "PLAYTEST");
    }

    /// <summary>
    /// D4-01 release-signed APK. Same shipping-shaped player configuration as
    /// <see cref="BuildPlaytestApk"/> (non-development, IL2CPP Master,
    /// OptimizeSize, no INTERNET permission), but signed with the permanent
    /// release keystore read from the environment:
    /// <list type="bullet">
    /// <item><c>BRC_KEYSTORE_PATH</c> — absolute path to the release keystore
    /// (stored OUTSIDE this repository and backed up; losing it permanently
    /// prevents in-place upgrades for every existing install),</item>
    /// <item><c>BRC_KEYSTORE_PASS</c> — keystore password,</item>
    /// <item><c>BRC_KEY_ALIAS</c> — key alias (e.g. <c>brc-android</c>),</item>
    /// <item><c>BRC_KEY_PASS</c> — key password.</item>
    /// </list>
    /// All four unset = deliberate debug-key fallback (loudly logged; never
    /// publish that artifact). A partial configuration fails the build rather
    /// than silently producing a debug-signed APK. Passwords are held in memory
    /// only: <see cref="ConfigureForAndroid"/> clears the serialized keystore
    /// fields before every build and <see cref="ClearCustomKeystoreSettings"/>
    /// clears them again afterwards, so no password is persisted to
    /// <c>ProjectSettings.asset</c>.
    /// <para>Output: <c>builds/brc-release.apk</c>. Batchmode:</para>
    /// <code>
    /// Unity -batchmode -nographics -quit -projectPath unity-project \
    ///   -buildTarget Android -executeMethod BuildAndroidApk.BuildReleaseApk \
    ///   -logFile logs/unity-release-build.log
    /// </code>
    /// </summary>
    public static void BuildReleaseApk()
    {
        // Shipping-shaped player first. ConfigureForAndroid() resets the
        // custom-keystore fields so this lane can never inherit a key from a
        // previous release build.
        ConfigureForAndroid(false);

        ReleaseSigningMode signingMode = ApplyReleaseSigningFromEnvironment();
        if (signingMode == ReleaseSigningMode.Invalid)
            return;

        try
        {
            string outApk = Path.GetFullPath(Path.Combine(
                Application.dataPath, "..", "..", "builds", "brc-release.apk"));
            BuildShippingApk(outApk, signingMode == ReleaseSigningMode.CustomKeystore
                ? "RELEASE-SIGNED"
                : "RELEASE-DEBUG-FALLBACK");

            if (signingMode == ReleaseSigningMode.DebugFallback)
            {
                Debug.LogWarning("[BRC/Android] D4-01: the RELEASE APK above is DEBUG-SIGNED " +
                    "(Unity debug key). Do NOT publish it. Set BRC_KEYSTORE_PATH / " +
                    "BRC_KEYSTORE_PASS / BRC_KEY_ALIAS / BRC_KEY_PASS and rebuild to sign with " +
                    "the permanent release key (see scripts/generate-release-keystore.sh).");
            }
        }
        finally
        {
            ClearCustomKeystoreSettings();
        }
    }

    /// <summary>
    /// Shared player-building body for the two shipping-shaped lanes
    /// (<see cref="BuildPlaytestApk"/> and <see cref="BuildReleaseApk"/>):
    /// builds the enabled scenes, asserts the APK is non-empty and re-runs the
    /// boot.config / game-mode / thin-packaging guards. Callers must apply
    /// <see cref="ConfigureForAndroid"/> (and, for release, the keystore
    /// signing) first.
    /// </summary>
    private static void BuildShippingApk(string outApk, string label)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outApk));

        string[] scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        if (scenes.Length == 0)
        {
            FailBuild("[BRC/Android] No enabled scenes in EditorBuildSettings; aborting APK build.");
            return;
        }
        Debug.Log("[BRC/Android] APK scenes: " + string.Join(", ", scenes));

        var opts = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = outApk,
            target = BuildTarget.Android,
            targetGroup = BuildTargetGroup.Android,
            options = BuildOptions.None,
        };
        Debug.Log($"[BRC/Android] Building {label} APK -> {outApk} " +
            $"(target {opts.target}, options {opts.options}) ...");

        BuildReport report = BuildPipeline.BuildPlayer(opts);
        if (report == null)
        {
            FailBuild("[BRC/Android] BuildPipeline.BuildPlayer returned a null report; aborting APK build.");
            return;
        }
        Debug.Log($"[BRC/Android] Build result: {report.summary.result} " +
            $"in {report.summary.totalTime.TotalSeconds:F1}s, " +
            $"size {report.summary.totalSize} bytes -> {outApk}");
        if (report.summary.result != BuildResult.Succeeded)
        {
            Debug.LogError("[BRC/Android] APK build FAILED. See full log + triage mapping in docs/PORT_STATUS.md.");
            foreach (var step in report.steps)
                if (step.messages.Any(m => m.type == LogType.Error || m.type == LogType.Exception))
                    foreach (var msg in step.messages)
                        Debug.LogError($"[BRC/Android][{step.name}] {msg.type}: {msg.content}");
            FailBuild("[BRC/Android] APK build FAILED (BuildResult != Succeeded).");
            return;
        }

        var fi = new FileInfo(outApk);
        if (!fi.Exists || fi.Length == 0)
        {
            FailBuild($"[BRC/Android] APK build reported success but the output APK is missing/empty: {outApk}");
            return;
        }
        VerifyApkBootConfigMultithreaded(outApk);
        VerifyApkGameMode(outApk, false);
        VerifyApkThinPackaging(outApk, false);

        Debug.Log($"[BRC/Android] APK OK: {fi.Length / (1024.0 * 1024.0):F1} MB. " +
            $"Install: ./scripts/android-deploy.sh builds/{Path.GetFileName(outApk)} {PackageId}");
    }

    private enum ReleaseSigningMode
    {
        /// <summary>No keystore variables were set: Unity debug key fallback.</summary>
        DebugFallback,
        /// <summary>All four variables were set and validated.</summary>
        CustomKeystore,
        /// <summary>Partial/invalid configuration; the caller must not build.</summary>
        Invalid,
    }

    /// <summary>
    /// Reads the D4-01 release-keystore variables and applies them to
    /// <see cref="PlayerSettings.Android"/> in memory. Never logs passwords.
    /// Returns <see cref="ReleaseSigningMode.DebugFallback"/> only when all
    /// four variables are absent (the documented fallback); a partial set is a
    /// configuration error and fails the build.
    /// </summary>
    private static ReleaseSigningMode ApplyReleaseSigningFromEnvironment()
    {
        string keystorePath = System.Environment.GetEnvironmentVariable("BRC_KEYSTORE_PATH");
        string keystorePass = System.Environment.GetEnvironmentVariable("BRC_KEYSTORE_PASS");
        string keyAlias = System.Environment.GetEnvironmentVariable("BRC_KEY_ALIAS");
        string keyPass = System.Environment.GetEnvironmentVariable("BRC_KEY_PASS");

        bool anySet =
            !string.IsNullOrEmpty(keystorePath) || !string.IsNullOrEmpty(keystorePass) ||
            !string.IsNullOrEmpty(keyAlias) || !string.IsNullOrEmpty(keyPass);
        bool allSet =
            !string.IsNullOrEmpty(keystorePath) && !string.IsNullOrEmpty(keystorePass) &&
            !string.IsNullOrEmpty(keyAlias) && !string.IsNullOrEmpty(keyPass);

        if (!anySet)
        {
            Debug.LogWarning("[BRC/Android] D4-01 signing: no release keystore environment variables set. " +
                "This build will be DEBUG-SIGNED with Unity's debug key. Set BRC_KEYSTORE_PATH / " +
                "BRC_KEYSTORE_PASS / BRC_KEY_ALIAS / BRC_KEY_PASS to sign with the permanent release key " +
                "(scripts/generate-release-keystore.sh creates one outside the repository).");
            return ReleaseSigningMode.DebugFallback;
        }

        if (!allSet)
        {
            var missing = new System.Collections.Generic.List<string>();
            if (string.IsNullOrEmpty(keystorePath)) missing.Add("BRC_KEYSTORE_PATH");
            if (string.IsNullOrEmpty(keystorePass)) missing.Add("BRC_KEYSTORE_PASS");
            if (string.IsNullOrEmpty(keyAlias)) missing.Add("BRC_KEY_ALIAS");
            if (string.IsNullOrEmpty(keyPass)) missing.Add("BRC_KEY_PASS");
            FailBuild("[BRC/Android] D4-01 signing: partial keystore configuration; missing " +
                string.Join(", ", missing) + ". Set all four variables (and the same four for every " +
                "future release) or unset all four for a deliberate debug fallback.");
            return ReleaseSigningMode.Invalid;
        }

        string fullKeystorePath;
        try
        {
            fullKeystorePath = Path.GetFullPath(keystorePath.Trim());
        }
        catch (System.Exception e)
        {
            FailBuild("[BRC/Android] D4-01 signing: BRC_KEYSTORE_PATH is not a valid path: " + e.Message);
            return ReleaseSigningMode.Invalid;
        }

        if (!File.Exists(fullKeystorePath))
        {
            FailBuild("[BRC/Android] D4-01 signing: keystore not found at BRC_KEYSTORE_PATH=" +
                fullKeystorePath + ". Generate it with scripts/generate-release-keystore.sh.");
            return ReleaseSigningMode.Invalid;
        }

        var keystoreInfo = new FileInfo(fullKeystorePath);
        if (keystoreInfo.Length == 0)
        {
            FailBuild("[BRC/Android] D4-01 signing: keystore is empty: " + fullKeystorePath);
            return ReleaseSigningMode.Invalid;
        }

        string alias = keyAlias.Trim();
        if (alias.Length == 0)
        {
            FailBuild("[BRC/Android] D4-01 signing: BRC_KEY_ALIAS is empty.");
            return ReleaseSigningMode.Invalid;
        }

        // Apply in memory only. ConfigureForAndroid() already called
        // AssetDatabase.SaveAssets() with the keystore fields cleared, so the
        // secrets below are not serialized by that save; the build pipeline
        // reads the live PlayerSettings values.
        PlayerSettings.Android.useCustomKeystore = true;
        PlayerSettings.Android.keystoreName = fullKeystorePath;
        PlayerSettings.Android.keystorePass = keystorePass;
        PlayerSettings.Android.keyaliasName = alias;
        PlayerSettings.Android.keyaliasPass = keyPass;

        if (!PlayerSettings.Android.useCustomKeystore ||
            string.IsNullOrEmpty(PlayerSettings.Android.keystoreName) ||
            string.IsNullOrEmpty(PlayerSettings.Android.keyaliasName))
        {
            FailBuild("[BRC/Android] D4-01 signing: PlayerSettings did not accept the custom keystore " +
                $"(useCustomKeystore={PlayerSettings.Android.useCustomKeystore}, " +
                $"keystoreName='{PlayerSettings.Android.keystoreName}', " +
                $"keyaliasName='{PlayerSettings.Android.keyaliasName}').");
            return ReleaseSigningMode.Invalid;
        }

        Debug.Log("[BRC/Android] D4-01 signing: CUSTOM RELEASE KEYSTORE enabled " +
            $"(path={fullKeystorePath}, size={keystoreInfo.Length} bytes, alias={alias}). " +
            "Passwords were read from the environment and are never logged.");

        string repoRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
        if (fullKeystorePath.StartsWith(repoRoot, System.StringComparison.Ordinal))
        {
            Debug.LogWarning("[BRC/Android] D4-01 signing: the keystore lives INSIDE the repository/workspace. " +
                "Move it outside, restrict its permissions, and back it up in two secure offline locations.");
        }

        return ReleaseSigningMode.CustomKeystore;
    }

    /// <summary>
    /// Clears the in-memory custom-keystore fields and persists the cleared
    /// values, so a release build can never leave obfuscated keystore
    /// passwords in <c>ProjectSettings.asset</c> or leak a release key into a
    /// later dev/playtest build.
    /// </summary>
    private static void ClearCustomKeystoreSettings()
    {
        PlayerSettings.Android.useCustomKeystore = false;
        PlayerSettings.Android.keystoreName = string.Empty;
        PlayerSettings.Android.keystorePass = string.Empty;
        PlayerSettings.Android.keyaliasName = string.Empty;
        PlayerSettings.Android.keyaliasPass = string.Empty;
        AssetDatabase.SaveAssets();
    }

    /// <summary>
    /// Backwards-compatible entry point for batchmode/CLI callers that still
    /// invoke <c>-executeMethod BuildAndroidApk.ConfigureForAndroidDev</c>
    /// (verified 2026-12-09: no script in <c>scripts/</c> does, but the public
    /// API is kept so external automation cannot break).
    /// </summary>
    public static void ConfigureForAndroidDev()
    {
        ConfigureForAndroid(true);
    }

    /// <summary>
    /// Applies the complete Android player configuration in ONE pass so a build
    /// never has to write dev-only values to `ProjectSettings.asset`, save, and
    /// then flip them back.
    /// </summary>
    /// <param name="development">
    /// <c>true</c> for the interactive/iteration dev APK (IL2CPP Debug,
    /// development + script debugging, INTERNET permission, ScriptOnly stack
    /// traces on every channel); <c>false</c> for the shipping-shaped playtest
    /// APK (IL2CPP Master, non-development, no INTERNET permission, no
    /// callstacks for Log/Warning, no OpenGL GPU recorders).
    /// </param>
    public static void ConfigureForAndroid(bool development)
    {
        // Active target must be Android before touching Android PlayerSettings.
#if UNITY_2021_3_OR_NEWER
        EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android);
#else
        EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTarget.Android);
#endif

        // Scripting: IL2CPP is mandatory for arm64-v8a.
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetApiCompatibilityLevel(BuildTargetGroup.Android, ApiCompatibilityLevel.NET_Standard_2_0);
        PlayerSettings.SetManagedStrippingLevel(BuildTargetGroup.Android, ManagedStrippingLevel.Minimal);
        // Dev APK keeps Debug symbols for the debugger; the playtest APK is the
        // shipping-shaped one and gets IL2CPP Master (Track 2 / T2.4).
        PlayerSettings.SetIl2CppCompilerConfiguration(BuildTargetGroup.Android,
            development ? Il2CppCompilerConfiguration.Debug : Il2CppCompilerConfiguration.Master);

        // IL2CPP code generation (Pass 9 / P9-03 — PROMOTED 2026-12-09):
        // playtest/release builds use OptimizeSize; the dev APK keeps
        // OptimizeSpeed so interactive iteration stays cheap.
        // RP6 on-device A/B (120 Hz panel, same workload/scene set):
        //   OptimizeSpeed (baseline): 105.23 avg fps, p90 16.64 ms, dropped 12.46%
        //   OptimizeSize  (promoted): 109.81 avg fps, p90  8.32 ms, dropped  8.63%
        //   libil2cpp.so 43,551,232 -> 30,754,536 B (-12.20 MiB / -29.4%),
        //   APK -2.88 MB. Equal-or-faster frame time + a much smaller native
        //   binary, so OptimizeSize wins on every axis (smaller install,
        //   fewer touched pages, tighter i-cache locality).
        // Unity 2021.3 exposes this ONLY as
        // EditorUserBuildSettings.il2CppCodeGeneration — PlayerSettings has no
        // such API (verified by reflection probe logs/pass9-probe.log); the
        // enum lives in UnityEditor.Build (OptimizeSpeed=0, OptimizeSize=1).
        EditorUserBuildSettings.il2CppCodeGeneration = development
            ? Il2CppCodeGeneration.OptimizeSpeed
            : Il2CppCodeGeneration.OptimizeSize;
        Debug.Log($"[BRC/Android] IL2CPP code generation: {EditorUserBuildSettings.il2CppCodeGeneration} " +
            (development
                ? "(dev APK keeps OptimizeSpeed for fast iteration)."
                : "(playtest/release uses OptimizeSize — Pass 9 A/B: 105.23 -> 109.81 avg fps, " +
                  "p90 16.64 -> 8.32 ms, dropped 12.46% -> 8.63%, libil2cpp.so -12.20 MiB / -29.4%)."));

        // Architecture: ARM64 only (arm64-v8a), ARMv7 + x86 off.
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;

        // Graphics: Vulkan first, OpenGLES3 fallback. Adreno 740 gets Vulkan's
        // 32-bit float reversed-Z depth buffer (eliminates the 0.029 mm-class
        // billboard/window/door z-fighting that GLES3's 24-bit depth cannot
        // represent); GLES3 is kept as the automatic fallback for drivers
        // without a usable Vulkan implementation.
        PlayerSettings.SetGraphicsAPIs(BuildTarget.Android,
            new[] { GraphicsDeviceType.Vulkan, GraphicsDeviceType.OpenGLES3 });
        PlayerSettings.openGLRequireES31 = false;
        PlayerSettings.openGLRequireES31AEP = false;
        PlayerSettings.openGLRequireES32 = false;

        // Multithreaded rendering: `mobileMTRendering: {}` in
        // ProjectSettings.asset is an EMPTY map, so Unity's Android player
        // defaults it to OFF and writes `gfx-disable-mt-rendering=1` into
        // assets/bin/Data/boot.config — the GfxDevice then runs on the main
        // thread ("Direct" single-threaded mode: 0 UnityGfxDevice* threads,
        // UnityMain measured at 8.49-8.99 ms vs the 8.33 ms 120 Hz budget
        // during Brink Terminal camera rotation). Turn it ON explicitly for
        // Android and verify the Editor took the value — a silent Set no-op
        // would ship the single-threaded defect again.
        PlayerSettings.SetMobileMTRendering(BuildTargetGroup.Android, true);
        bool mtRenderingEnabled = PlayerSettings.GetMobileMTRendering(BuildTargetGroup.Android);
        if (!mtRenderingEnabled)
        {
            FailBuild("[BRC/Android] PlayerSettings.SetMobileMTRendering(Android, true) did not stick " +
                "(GetMobileMTRendering returned false); aborting so no single-threaded APK ships.");
            return;
        }
        Debug.Log("[BRC/Android] Android multithreaded rendering ENABLED " +
            "(the empty `mobileMTRendering: {}` default previously produced gfx-disable-mt-rendering=1 " +
            "in boot.config = single-threaded Direct GfxDevice; GetMobileMTRendering(Android) verified true).");

        // Cascaded shadow maps + 32-bit shadow maps must be ON for every
        // Android graphics tier. AssetRipper carried the desktop-tier entries
        // over verbatim and the Android tiers default to
        // useCascadedShadowMaps: 0 / prefer32BitShadowMaps: 0, which silently
        // disables cascades at runtime (shadows then smear/peter-pan beyond
        // the first ~10 m at grazing angles) and leaves only an 8-bit-ish
        // depth encoding for the comparison (grazing-angle self-shadow
        // triangles on thin geometry). Flip ONLY those two flags and keep
        // every other tier setting field-for-field.
        foreach (GraphicsTier graphicsTier in new[] { GraphicsTier.Tier1, GraphicsTier.Tier2, GraphicsTier.Tier3 })
        {
            TierSettings tierSettings = EditorGraphicsSettings.GetTierSettings(BuildTargetGroup.Android, graphicsTier);
            bool csmWasOn = tierSettings.cascadedShadowMaps;
            bool shadow32WasOn = tierSettings.prefer32BitShadowMaps;
            tierSettings.cascadedShadowMaps = true;
            tierSettings.prefer32BitShadowMaps = true;
            EditorGraphicsSettings.SetTierSettings(BuildTargetGroup.Android, graphicsTier, tierSettings);
            Debug.Log($"[BRC/Android] Android {graphicsTier} tier settings: cascadedShadowMaps " +
                $"{csmWasOn} -> {tierSettings.cascadedShadowMaps}, prefer32BitShadowMaps " +
                $"{shadow32WasOn} -> {tierSettings.prefer32BitShadowMaps} (all other tier settings preserved).");
        }

        // SDK levels.
        PlayerSettings.Android.minSdkVersion = (AndroidSdkVersions)MinSdk;
        PlayerSettings.Android.targetSdkVersion = (AndroidSdkVersions)TargetSdk;
        PlayerSettings.Android.preferredInstallLocation = AndroidPreferredInstallLocation.Auto;

        // Identity (was empty `{}` — Gradle needs a real package id).
        PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, PackageId);
        PlayerSettings.Android.bundleVersionCode = 2;
        // bundleVersion stays 1.0.20385 (synced with GOG Patch 3).

        // Orientation: landscape-only (AutoRotation + landscape masks).
        PlayerSettings.defaultInterfaceOrientation = UIOrientation.AutoRotation;
        PlayerSettings.allowedAutorotateToLandscapeLeft = true;
        PlayerSettings.allowedAutorotateToLandscapeRight = true;
        PlayerSettings.allowedAutorotateToPortrait = false;
        PlayerSettings.allowedAutorotateToPortraitUpsideDown = false;

        // Permissions / misc. INTERNET is a dev-only convenience: the playtest
        // (shipping-shaped) build must NOT request it — the game is fully
        // offline (local bundles + local saves) and Play's data-safety review
        // flags needless network permissions.
        PlayerSettings.Android.forceInternetPermission = development;
        PlayerSettings.Android.forceSDCardPermission = false;
        // E1/E4: a handheld game must not keep ticking (and burning battery /
        // thermals) while it is in the background, and it reads no
        // accelerometer — the sensor used to be sampled at 60 Hz for nothing.
        // Both are re-asserted on every lane so a manual Editor toggle or a
        // re-exported ProjectSettings can never silently undo them.
        PlayerSettings.runInBackground = false;
        PlayerSettings.accelerometerFrequency = 0;
        PlayerSettings.Android.startInFullscreen = true;

        // 20:9 / 21:9 handheld panels (Retroid Pocket 6 is 1920x1080 16:9, but
        // AYN/Ayaneo-class devices go to 2.4:1). Setting maxAspectRatio forces
        // Unity's `androidSupportedAspectRatio = 2` mode (its setter calls
        // SetAndroidSupportedAspectRatio(2)) and stores the 2.4 cap, so the
        // player never letterboxes into a 16:9 box on wider screens.
        // AndroidBlitType.Auto = 2: let the driver pick direct-to-backbuffer
        // vs offscreen+blit (Always = 0 forced an extra full-screen blit).
        PlayerSettings.Android.blitType = AndroidBlitType.Auto;
        PlayerSettings.Android.maxAspectRatio = 2.4f;

        // Stack traces: the playtest player logs with no callstacks for the
        // two highest-volume channels (Log/Warning); Assert/Error stay
        // ScriptOnly so crash reports remain actionable. Dev builds keep
        // ScriptOnly on every channel for the profiler/debugger workflow.
        StackTraceLogType verboseTrace = development ? StackTraceLogType.ScriptOnly : StackTraceLogType.None;
        PlayerSettings.SetStackTraceLogType(LogType.Log, verboseTrace);
        PlayerSettings.SetStackTraceLogType(LogType.Warning, verboseTrace);
        PlayerSettings.SetStackTraceLogType(LogType.Assert, StackTraceLogType.ScriptOnly);
        PlayerSettings.SetStackTraceLogType(LogType.Error, StackTraceLogType.ScriptOnly);

        // ProfilerRecorder-based GPU timings are an editor/OpenGL profiling
        // aid; they must not be compiled into the shipping-shaped playtest
        // player (they cost per-frame recorders on GLES3 fallback devices).
        if (!development)
        {
            PlayerSettings.enableOpenGLProfilerGPURecorders = false;
        }

        // Development build + script debugging flags for the next BuildPlayer.
        EditorUserBuildSettings.development = development;
        EditorUserBuildSettings.allowDebugging = development;
        EditorUserBuildSettings.connectProfiler = false;
        EditorUserBuildSettings.buildWithDeepProfilingSupport = false;

        // D4-01 signing-lane hygiene: dev/playtest builds are debug-signed by
        // design. Clear any custom-keystore values here so a build can never
        // inherit a release key from a previous BuildReleaseApk run, and so the
        // SaveAssets() below persists an empty (secret-free) keystore block.
        // BuildReleaseApk() re-applies the environment keystore in memory AFTER
        // this method returns. The conditional keeps a clean project from
        // being re-serialized with Unity's empty-path marker on every build.
        if (PlayerSettings.Android.useCustomKeystore ||
            !string.IsNullOrEmpty(PlayerSettings.Android.keystoreName) ||
            !string.IsNullOrEmpty(PlayerSettings.Android.keystorePass) ||
            !string.IsNullOrEmpty(PlayerSettings.Android.keyaliasName) ||
            !string.IsNullOrEmpty(PlayerSettings.Android.keyaliasPass))
        {
            PlayerSettings.Android.useCustomKeystore = false;
            PlayerSettings.Android.keystoreName = string.Empty;
            PlayerSettings.Android.keystorePass = string.Empty;
            PlayerSettings.Android.keyaliasName = string.Empty;
            PlayerSettings.Android.keyaliasPass = string.Empty;
        }

        // Launcher icon (docs/ANDROID_APP_ICON.md): when the art drop-in folder
        // exists, wire Legacy + Round + Adaptive slots on EVERY build lane so an
        // APK can never silently ship Unity's stock icon. No-ops (one log line)
        // when the folder has no art; throws BuildFailedException on a partial
        // or invalid set so a broken icon cannot reach the APK.
        AndroidAppIcon.ApplyIfPresent();

        AssetDatabase.SaveAssets();

        // Echo-back so the batchmode log is a self-contained audit record.
        Debug.Log("[BRC/Android] PlayerSettings configured for " + (development ? "DEV" : "PLAYTEST") + " APK: " +
            $"backend={PlayerSettings.GetScriptingBackend(BuildTargetGroup.Android)}, " +
            $"compiler={PlayerSettings.GetIl2CppCompilerConfiguration(BuildTargetGroup.Android)}, " +
            $"codegen={EditorUserBuildSettings.il2CppCodeGeneration}, " +
            $"arch={PlayerSettings.Android.targetArchitectures}, " +
            $"gfx={string.Join(",", PlayerSettings.GetGraphicsAPIs(BuildTarget.Android).Select(a => a.ToString()).ToArray())}, " +
            $"mtRendering={PlayerSettings.GetMobileMTRendering(BuildTargetGroup.Android)}, " +
            $"minSdk={(int)PlayerSettings.Android.minSdkVersion}, " +
            $"targetSdk={(int)PlayerSettings.Android.targetSdkVersion}, " +
            $"pkg={PlayerSettings.GetApplicationIdentifier(BuildTargetGroup.Android)}, " +
            $"orientation={PlayerSettings.defaultInterfaceOrientation} " +
            $"(land L/R={PlayerSettings.allowedAutorotateToLandscapeLeft}/{PlayerSettings.allowedAutorotateToLandscapeRight}, " +
            $"portrait={PlayerSettings.allowedAutorotateToPortrait}/{PlayerSettings.allowedAutorotateToPortraitUpsideDown}), " +
            $"stripping={PlayerSettings.GetManagedStrippingLevel(BuildTargetGroup.Android)}, " +
            $"internet={PlayerSettings.Android.forceInternetPermission}, " +
            $"blit={PlayerSettings.Android.blitType}, " +
            $"maxAspect={PlayerSettings.Android.maxAspectRatio:0.##}, " +
            $"stackTrace(log/warn/error)={PlayerSettings.GetStackTraceLogType(LogType.Log)}/" +
            $"{PlayerSettings.GetStackTraceLogType(LogType.Warning)}/{PlayerSettings.GetStackTraceLogType(LogType.Error)}, " +
            $"openGLGpuRecorders={PlayerSettings.enableOpenGLProfilerGPURecorders}, " +
            $"dev={EditorUserBuildSettings.development}, dbg={EditorUserBuildSettings.allowDebugging}. " +
            "link.xml present (Assembly-CSharp/firstpass, DOTween/Pro/DemiLib, EasyDecal.Runtime, PPv2, Rewired_Core).");
    }

    /// <summary>
    /// Post-build assertion: the APK must NOT force single-threaded GfxDevice
    /// rendering. Inspects `assets/bin/Data/boot.config` inside the zip and
    /// fails the build when the entry is missing or still carries
    /// `gfx-disable-mt-rendering=1` (emitted while
    /// `PlayerSettings.GetMobileMTRendering(Android)` was false).
    ///
    /// Uses <see cref="System.IO.Compression.ZipArchive"/> over a plain
    /// <see cref="FileStream"/> — that type is built into .NET Standard 2.0 /
    /// .NET 4.x, so no .NET-Framework-only
    /// `System.IO.Compression.FileSystem`/`ZipFile` assembly reference is
    /// required in Unity 2021.3 Editor C#.
    /// </summary>
    private static void VerifyApkBootConfigMultithreaded(string apkPath)
    {
        const string entryName = "assets/bin/Data/boot.config";
        string bootConfig = null;

        try
        {
            using (var stream = new FileStream(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var archive = new System.IO.Compression.ZipArchive(
                       stream, System.IO.Compression.ZipArchiveMode.Read))
            {
                System.IO.Compression.ZipArchiveEntry entry = archive.GetEntry(entryName);
                if (entry != null)
                {
                    using (var reader = new StreamReader(entry.Open()))
                        bootConfig = reader.ReadToEnd();
                }
            }
        }
        catch (System.Exception e)
        {
            FailBuild($"[BRC/Android] boot.config assertion could not inspect {entryName} inside " +
                $"{apkPath}: {e.Message}");
            return;
        }

        if (bootConfig == null)
        {
            FailBuild($"[BRC/Android] boot.config assertion FAILED: {entryName} is missing from {apkPath} " +
                "(cannot prove multithreaded rendering).");
            return;
        }

        Debug.Log($"[BRC/Android] boot.config inside {Path.GetFileName(apkPath)}:\n{bootConfig.TrimEnd()}");

        if (bootConfig.IndexOf("gfx-disable-mt-rendering=1", System.StringComparison.Ordinal) >= 0)
        {
            FailBuild("[BRC/Android] boot.config assertion FAILED: gfx-disable-mt-rendering=1 is present — " +
                "the player would run single-threaded despite SetMobileMTRendering(Android, true). " +
                "Check ProjectSettings.asset `mobileMTRendering` (must contain Android: 1).");
            return;
        }

        Debug.Log("[BRC/Android] boot.config assertion PASSED: no gfx-disable-mt-rendering=1 " +
            "(Android multithreaded rendering active).");
    }

    /// <summary>
    /// Post-build assertion for the Android "Game Mode" manifest work
    /// (P7-11): the APK must ship
    /// <list type="bullet">
    /// <item>the compiled <c>res/xml/game_mode_config.xml</c> resource, and</item>
    /// <item>an <c>AndroidManifest.xml</c> whose binary-XML string pool still
    /// contains <c>isGame</c>, <c>appCategory</c> and the
    /// <c>android.app.game_mode_config</c> meta-data name (proves the
    /// <c>AndroidManifestGameMode</c> post-processor ran and the manifest
    /// merger did not drop the attributes), and — for release/playtest —
    /// <b>no</b> <c>android.permission.INTERNET</c> declaration.</item>
    /// </list>
    /// Both UTF-8 and UTF-16LE string-pool encodings are accepted (aapt2
    /// uses UTF-8; older aapt builds used UTF-16). This is a structural
    /// guard only — the authoritative <c>aapt2 dump xmltree</c> proof runs in
    /// the P7-12 gate.
    /// </summary>
    private static void VerifyApkGameMode(string apkPath, bool developmentBuild)
    {
        const string manifestEntryName = "AndroidManifest.xml";
        const string gameModeConfigEntryName = "res/xml/game_mode_config.xml";

        byte[] manifestBytes = null;
        bool resourcePresent = false;
        long resourceLength = 0;

        try
        {
            using (var stream = new FileStream(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var archive = new System.IO.Compression.ZipArchive(
                       stream, System.IO.Compression.ZipArchiveMode.Read))
            {
                System.IO.Compression.ZipArchiveEntry manifestEntry = archive.GetEntry(manifestEntryName);
                if (manifestEntry != null)
                {
                    using (var buffer = new MemoryStream())
                    {
                        using (Stream entryStream = manifestEntry.Open())
                            entryStream.CopyTo(buffer);
                        manifestBytes = buffer.ToArray();
                    }
                }

                System.IO.Compression.ZipArchiveEntry resourceEntry = archive.GetEntry(gameModeConfigEntryName);
                if (resourceEntry != null)
                {
                    resourcePresent = true;
                    resourceLength = resourceEntry.Length;
                }
            }
        }
        catch (System.Exception e)
        {
            FailBuild($"[BRC/Android] game-mode APK assertion could not inspect {apkPath}: {e.Message}");
            return;
        }

        if (manifestBytes == null)
        {
            FailBuild($"[BRC/Android] game-mode APK assertion FAILED: {manifestEntryName} is missing from {apkPath}.");
            return;
        }

        if (!resourcePresent || resourceLength == 0)
        {
            FailBuild($"[BRC/Android] game-mode APK assertion FAILED: {gameModeConfigEntryName} is missing/empty " +
                $"in {apkPath} (AndroidManifestGameMode did not write the Game Mode resource).");
            return;
        }

        bool hasIsGame = ContainsEncodedString(manifestBytes, "isGame");
        bool hasAppCategory = ContainsEncodedString(manifestBytes, "appCategory");
        bool hasGameModeMetaData = ContainsEncodedString(manifestBytes, "android.app.game_mode_config");
        bool hasInternetPermission = ContainsEncodedString(manifestBytes, "android.permission.INTERNET");

        if (!hasIsGame || !hasAppCategory || !hasGameModeMetaData)
        {
            FailBuild("[BRC/Android] game-mode APK assertion FAILED: compiled manifest string pool missing " +
                $"isGame={hasIsGame}, appCategory={hasAppCategory}, game_mode_config={hasGameModeMetaData} " +
                $"(check the {nameof(AndroidManifestGameMode)} post-processor + Gradle manifest merge).");
            return;
        }

        if (!developmentBuild && hasInternetPermission)
        {
            FailBuild("[BRC/Android] game-mode APK assertion FAILED: release/playtest manifest still declares " +
                "android.permission.INTERNET (AndroidManifestGameMode must strip the Auto-injected permission).");
            return;
        }

        Debug.Log("[BRC/Android] game-mode APK assertion PASSED: isGame + appCategory attributes and the " +
            "android.app.game_mode_config meta-data are in the compiled manifest; " +
            $"{gameModeConfigEntryName} shipped ({resourceLength} bytes), INTERNET permission=" +
            (developmentBuild ? (hasInternetPermission ? "present (development)" : "absent") : "absent") + ".");
    }

    /// <summary>
    /// Post-build thin-APK packaging assertion (Phase D1-02 / D1-03 / D3-03).
    /// Verifies inside the packaged APK:
    /// <list type="bullet">
    /// <item><c>assets/Assets/common_game_shaders</c> exists, is non-empty AND is
    /// stored uncompressed (<c>Stored</c>). In <see cref="System.IO.Compression.ZipArchive"/>
    /// a 1.27 MB LZ4 AssetBundle reports <c>CompressedLength == Length</c> only
    /// when the entry is truly stored, which is the exact <c>Stored</c> check
    /// (a deflated LZ4 payload would differ).</item>
    /// <item>On non-development builds (unless <c>BRC_KEEP_FODS=1</c>): zero
    /// entries end with <c>.fods</c>.</item>
    /// <item><c>assets/Assets/</c> contains ONLY <c>common_game_shaders</c>
    /// (no accidental stage bundles).</item>
    /// <item>The compiled manifest string pool contains
    /// <c>BrcSafPickerActivity</c> (proves the D3-03 post-processor ran).</item>
    /// </list>
    /// </summary>
    private static void VerifyApkThinPackaging(string apkPath, bool development)
    {
        bool keepFods = development
            || string.Equals(System.Environment.GetEnvironmentVariable("BRC_KEEP_FODS"),
                "1", System.StringComparison.Ordinal);

        try
        {
            using (var stream = new FileStream(apkPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var archive = new System.IO.Compression.ZipArchive(
                       stream, System.IO.Compression.ZipArchiveMode.Read))
            {
                // D1-03: common_game_shaders must exist, be non-empty, Stored.
                System.IO.Compression.ZipArchiveEntry shadersEntry =
                    archive.GetEntry("assets/Assets/common_game_shaders");
                if (shadersEntry == null)
                {
                    FailBuild("[BRC/Android] thin-APK assertion FAILED: " +
                        "assets/Assets/common_game_shaders is missing from " + apkPath +
                        " (D1-03 staging did not run).");
                    return;
                }
                if (shadersEntry.Length <= 0)
                {
                    FailBuild("[BRC/Android] thin-APK assertion FAILED: " +
                        "assets/Assets/common_game_shaders is empty in " + apkPath + ".");
                    return;
                }
                // Exact Stored check: a stored entry reports identical
                // compressed/uncompressed lengths. A deflated 1.27 MB LZ4
                // bundle would never round-trip byte-identical.
                if (shadersEntry.CompressedLength != shadersEntry.Length)
                {
                    FailBuild("[BRC/Android] thin-APK assertion FAILED: " +
                        "assets/Assets/common_game_shaders is compressed (" +
                        shadersEntry.CompressedLength + " != " + shadersEntry.Length +
                        ") in " + apkPath + " — aaptOptions.noCompress must cover it (Stored).");
                    return;
                }
                Debug.Log("[BRC/Android] thin-APK: assets/Assets/common_game_shaders present (" +
                    shadersEntry.Length + " bytes, Stored).");

                // D1-02: no .fods in thin (non-dev) APKs unless BRC_KEEP_FODS=1.
                if (!development && !keepFods)
                {
                    System.Collections.Generic.List<string> fodsEntries =
                        new System.Collections.Generic.List<string>();
                    foreach (var entry in archive.Entries)
                    {
                        if (entry.FullName.EndsWith(".fods", System.StringComparison.OrdinalIgnoreCase))
                        {
                            fodsEntries.Add(entry.FullName);
                        }
                    }
                    if (fodsEntries.Count > 0)
                    {
                        FailBuild("[BRC/Android] thin-APK assertion FAILED: " + fodsEntries.Count +
                            " .fods entr(ies) shipped in thin APK " + apkPath +
                            " (first: " + fodsEntries[0] + "; D1-02 strip did not run).");
                        return;
                    }
                    Debug.Log("[BRC/Android] thin-APK: 0 .fods entries (D1-02 strip verified).");
                }
                else
                {
                    Debug.Log("[BRC/Android] thin-APK: .fods presence allowed (development=" +
                        development + ", BRC_KEEP_FODS=" +
                        (System.Environment.GetEnvironmentVariable("BRC_KEEP_FODS") ?? "(unset)") + ").");
                }

                // D1-03: assets/Assets/ must contain ONLY common_game_shaders.
                System.Collections.Generic.List<string> unexpectedAssets =
                    new System.Collections.Generic.List<string>();
                foreach (var entry in archive.Entries)
                {
                    if (!entry.FullName.StartsWith("assets/Assets/",
                            System.StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (entry.FullName.EndsWith("/", System.StringComparison.Ordinal))
                    {
                        continue; // Directory entry.
                    }
                    if (entry.FullName == "assets/Assets/common_game_shaders")
                    {
                        continue;
                    }
                    unexpectedAssets.Add(entry.FullName);
                }
                if (unexpectedAssets.Count > 0)
                {
                    FailBuild("[BRC/Android] thin-APK assertion FAILED: " +
                        unexpectedAssets.Count + " unexpected entr(ies) under assets/Assets/ in " +
                        apkPath + " (first: " + unexpectedAssets[0] +
                        " — only common_game_shaders may ship in the thin APK).");
                    return;
                }
                Debug.Log("[BRC/Android] thin-APK: assets/Assets/ contains only common_game_shaders.");

                // D3-03: manifest string pool must contain BrcSafPickerActivity.
                System.IO.Compression.ZipArchiveEntry manifestEntry =
                    archive.GetEntry("AndroidManifest.xml");
                if (manifestEntry == null)
                {
                    FailBuild("[BRC/Android] thin-APK assertion FAILED: AndroidManifest.xml " +
                        "is missing from " + apkPath + ".");
                    return;
                }
                byte[] manifestBytes;
                using (var buffer = new MemoryStream())
                {
                    using (Stream entryStream = manifestEntry.Open())
                        entryStream.CopyTo(buffer);
                    manifestBytes = buffer.ToArray();
                }
                bool hasSafActivity = ContainsEncodedString(manifestBytes, "BrcSafPickerActivity");
                if (!hasSafActivity)
                {
                    FailBuild("[BRC/Android] thin-APK assertion FAILED: compiled manifest " +
                        "string pool is missing BrcSafPickerActivity in " + apkPath +
                        " (D3-03 manifest patch did not run).");
                    return;
                }
                Debug.Log("[BRC/Android] thin-APK: BrcSafPickerActivity present in packaged manifest.");
            }
        }
        catch (System.Exception e)
        {
            FailBuild("[BRC/Android] thin-APK assertion could not inspect " + apkPath + ": " + e.Message);
            return;
        }

        Debug.Log("[BRC/Android] thin-APK packaging assertion PASSED for " +
            Path.GetFileName(apkPath) + " (development=" + development + ").");
    }

    private static bool ContainsEncodedString(byte[] data, string value)
    {
        return ContainsBytes(data, Encoding.UTF8.GetBytes(value)) ||
               ContainsBytes(data, Encoding.Unicode.GetBytes(value));
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (haystack == null || needle == null || needle.Length == 0 || haystack.Length < needle.Length)
            return false;

        int lastStart = haystack.Length - needle.Length;
        for (int i = 0; i <= lastStart; i++)
        {
            if (haystack[i] != needle[0])
                continue;

            int j = 1;
            while (j < needle.Length && haystack[i + j] == needle[j])
                j++;
            if (j == needle.Length)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Fails the current build/abort branch. In batchmode this throws
    /// <see cref="UnityEditor.Build.BuildFailedException"/>, which makes Unity
    /// exit with a non-zero code (the CI/automation signal). In the
    /// interactive Editor it only logs the error, so a MenuItem invocation
    /// returns normally instead of unwinding an exception through the UI.
    /// </summary>
    private static void FailBuild(string message)
    {
        Debug.LogError(message);
        if (Application.isBatchMode)
            throw new UnityEditor.Build.BuildFailedException(message);
    }
}
