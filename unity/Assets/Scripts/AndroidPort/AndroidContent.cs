using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Android-safe <c>StreamingAssets</c> access + first-boot extraction.
	///
	/// The trap: on Android <c>Application.streamingAssetsPath</c> is
	/// <c>jar:file:///.../base.apk!/assets</c>. <c>File.Exists</c> and
	/// <c>Directory.GetFiles</c> ALWAYS fail there, and
	/// <c>AssetBundle.LoadFromFile</c> only works for entries stored
	/// <b>uncompressed</b> in the APK. Everything else must go through
	/// <see cref="UnityWebRequest"/> (APK-safe for <c>jar:</c> URIs) or be read from
	/// <c>Application.persistentDataPath</c>.
	///
	/// Strategy used by this port:
	/// <list type="bullet">
	/// <item>Language <c>.fods</c> files are small: extracted once per APK version
	/// from the APK into <c>persistentDataPath/Languages/</c> by
	/// <see cref="EnsureAndroidContentReady"/>, then read with plain
	/// <c>System.IO</c> (see <see cref="ResolveReadablePath"/>). Extraction is
	/// invalidated by <c>languages_version.txt</c> and its disk writes run on a
	/// worker thread (<c>Task.Run</c>), so neither an APK update nor
	/// 20&nbsp;MB of <c>File.WriteAllBytes</c> can stall the boot frame.</item>
	/// <item>AssetBundles in the APK load with
	/// <c>AssetBundle.LoadFromFileAsync</c> straight out of the (uncompressed, see
	/// <c>AndroidManifestGameMode</c> <c>aaptOptions.noCompress</c>) APK entry —
	/// the <c>jar:</c> path is handed to Unity's APK offset reader, so a 305&nbsp;MB
	/// bundle never has to be copied into RAM. Only a bundle that cannot be
	/// streamed falls back to <c>UnityWebRequestAssetBundle</c>.</item>
	/// <item>A <c>persistentDataPath/Assets/&lt;bundle&gt;</c> override always wins.
	/// The override doubles as the fast dev-iteration path: rebuilt Android bundles
	/// can be pushed with <c>adb push</c> instead of repackaging a 1&nbsp;GB+ APK
	/// (see <see cref="PersistentBundlesDir"/>).</item>
	/// </list>
	/// </summary>
	public static class AndroidContent
	{
		public const string AssetBundlesDirName = "Assets";

		/// <summary>
		/// Directory <c>Core</c> resolves localisation from
		/// (<c>persistentDataPath/Languages</c>). Shared by the extraction fast
		/// path and the D3 setup gate.
		/// </summary>
		public const string LanguagesDirName = "Languages";

		/// <summary>
		/// D1-03 — canonical clean-room shader bundle. The thin APK ships this one
		/// inside <c>assets/Assets/</c> (Gradle <c>aaptOptions.noCompress</c>) so a
		/// user can never pair a new APK with stale shader binaries.
		/// </summary>
		public const string ShaderBundleName = "common_game_shaders";

		/// <summary>
		/// D3-02 — shader ABI stamp expected from
		/// <c>brc_asset_version.json</c>. It is the first 16 hex chars of the
		/// SHA-256 of <c>common_game_shaders</c> (the BYO-GOG converter's
		/// <c>shaderAbiVersion</c>), so a re-authored shader bundle invalidates
		/// every externally converted data bundle.
		/// </summary>
		public const string ExpectedShaderAbiVersion = "855d139bfe5014e3";

		/// <summary>
		/// Shader ABI versions accepted by <see cref="IsCompatibleShaderAbiVersion"/>.
		/// v1.0.0 (<c>56aec816bd002be3</c>) and v1.1.0 (<c>855d139bfe5014e3</c>)
		/// share the exact same <c>CAB-88024da13c3242020d4bf107aaa3942e</c> shader
		/// bundle name, all 48 canonical shader PathIDs and identical 85 external
		/// data bundles, so v1.0.0 users upgrade to v1.1.0 in place with zero asset
		/// re-conversion or re-import.
		/// </summary>
		private static readonly string[] CompatibleShaderAbiVersions = new string[]
		{
			ExpectedShaderAbiVersion,
			"56aec816bd002be3"
		};

		/// <summary>
		/// True when <paramref name="foundAbi"/> matches any accepted shader ABI
		/// version (case-insensitive). See <see cref="CompatibleShaderAbiVersions"/>.
		/// </summary>
		public static bool IsCompatibleShaderAbiVersion(string foundAbi)
		{
			if (string.IsNullOrEmpty(foundAbi))
			{
				return false;
			}
			for (int i = 0; i < CompatibleShaderAbiVersions.Length; i++)
			{
				if (string.Equals(foundAbi, CompatibleShaderAbiVersions[i], StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>
		/// D1-03 dev escape hatch. When this file exists in
		/// <see cref="PersistentBundlesDir"/> the external
		/// <c>common_game_shaders</c> copy wins again (shader iteration without an
		/// APK rebuild). Created/removed manually; never written by the game.
		/// </summary>
		public const string ExternalShadersOverrideSentinel = ".use_external_shaders";

		/// <summary>D3-02 — BYO-GOG converter version/integrity document name.</summary>
		public const string AssetVersionFileName = "brc_asset_version.json";

		/// <summary>
		/// Canonical bundle count (86 = 85 converted data bundles + the APK's
		/// <c>common_game_shaders</c>). Matches
		/// <c>Resources/AndroidPort/assetbundle_manifest</c>.
		/// </summary>
		public const int ExpectedBundleCount = 86;

		/// <summary>Data bundles expected on external storage (all but the shaders).</summary>
		public const int ExpectedExternalBundleCount = ExpectedBundleCount - 1;

		/// <summary>Localisation documents the converter ships.</summary>
		public const int ExpectedLanguageCount = 9;

		/// <summary>
		/// Version stamp written next to the extracted <c>.fods</c> files. Its
		/// content is <c>Application.version</c>; a mismatch (fresh install or APK
		/// update) re-extracts the language set instead of silently keeping stale
		/// localisation data from the previous build.
		/// </summary>
		public const string LanguagesVersionFileName = "languages_version.txt";

		/// <summary>Extension of every localisation document shipped in StreamingAssets.</summary>
		private const string LanguageFileExtension = ".fods";

		/// <summary>Fallback language: always extracted and always kept resident.</summary>
		private const string EnglishLanguageName = "English";

		/// <summary>
		/// Languages shipped by this title. The extraction set is the union of this
		/// list and the <c>Resources/AndroidPort/languages_manifest</c> file, so a
		/// build that adds a language still extracts it.
		/// </summary>
		private static readonly string[] KnownShippedLanguages =
		{
			"Dutch", "English", "French", "German", "Italian", "Japanese", "Portuguese", "Russian", "Spanish"
		};

		/// <summary>Cached lines of <c>Resources/AndroidPort/assetbundle_manifest</c>.</summary>
		private static string[] s_cachedManifestBundleNames;

		/// <summary>Cached lines of <c>Resources/AndroidPort/languages_manifest</c>.</summary>
		private static string[] s_cachedManifestLanguageNames;

		/// <summary>
		/// BOOT-1 — cached listing of <see cref="PersistentBundlesDir"/>. The boot
		/// path used to call <c>Directory.GetFiles</c> on that directory twice in
		/// one registry build (<see cref="GetShippedBundleNames"/> and the Android
		/// bundle registry). On Android the directory lives on FUSE-backed external
		/// storage, so each enumeration is a real syscall round trip per entry for
		/// 86 bundles. One cache, invalidated whenever the directory can have
		/// changed (SAF import / setup completion), removes the duplicate walk.
		/// </summary>
		private static string[] s_cachedPersistentBundleFiles;

		/// <summary>Shared empty result so a missing directory never allocates.</summary>
		private static readonly string[] EmptyBundleFileList = new string[0];

#if UNITY_ANDROID
		/// <summary>
		/// Set when <see cref="GetAvailableLanguageNames"/> (the localiser's language
		/// list, which already enumerates the extracted files) noticed a language
		/// that the shipped manifest lists but the disk does not hold. Consumed by
		/// the NEXT <see cref="EnsureAndroidContentReady"/>, which then takes the slow
		/// path and repairs the gap. Costs nothing on the boot itself and keeps the
		/// version-stamped fast path free of any per-file scan.
		/// </summary>
		private static bool s_languagesNeedRepair;

		/// <summary>
		/// D1-02 thin APK state. The thin release APK strips
		/// <c>assets/Languages/*.fods</c> (they come from the user's BYO-GOG
		/// converter output), so the first extraction probe cannot succeed. Once a
		/// probe has failed, every remaining per-language
		/// <see cref="UnityWebRequest"/> is skipped for the rest of this process —
		/// the old code issued nine guaranteed 404s on every boot of a thin APK.
		/// </summary>
		private static bool s_apkLanguageFilesUnavailable;
#endif

		/// <summary>Subdirectory under persistentDataPath mirroring StreamingAssets/Assets.</summary>
		public static string PersistentBundlesDir => Path.Combine(Application.persistentDataPath, AssetBundlesDirName);

		/// <summary>True when <paramref name="bundleName"/> is the canonical shader bundle.</summary>
		public static bool IsShaderBundleName(string bundleName)
		{
			return !string.IsNullOrEmpty(bundleName)
				&& string.Equals(bundleName, ShaderBundleName, StringComparison.OrdinalIgnoreCase);
		}

		/// <summary>
		/// D1-03 dev override: true when the <c>.use_external_shaders</c> sentinel
		/// exists in <see cref="PersistentBundlesDir"/>, i.e. shader iteration is
		/// pinned to the externally pushed <c>common_game_shaders</c>.
		/// </summary>
		public static bool HasExternalShadersOverride()
		{
			try
			{
				return File.Exists(Path.Combine(PersistentBundlesDir, ExternalShadersOverrideSentinel));
			}
			catch (Exception)
			{
				return false;
			}
		}

		/// <summary>
		/// D1-03: true when the APK-embedded <c>common_game_shaders</c> should win
		/// over <c>persistentDataPath/Assets/common_game_shaders</c>. Always false
		/// outside the Android player (Editor/desktop loads plain files) and false
		/// while <see cref="HasExternalShadersOverride"/> pins the external copy.
		/// </summary>
		public static bool ShouldPreferApkShaders()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			return !HasExternalShadersOverride();
#else
			return false;
#endif
		}

		/// <summary>
		/// D1-03 — APK-internal <c>jar:</c> path of the shader bundle, or null when
		/// StreamingAssets is not APK-hosted.
		/// </summary>
		public static string GetApkShaderBundlePath()
		{
			string apkPath = CombineStreamingAssetsPath(AssetBundlesDirName, ShaderBundleName);
			return IsPlainFilePath(apkPath) ? null : apkPath;
		}

		/// <summary>
		/// Resolve a bundle to its external (plain file) path — the
		/// <c>persistentDataPath/Assets/</c> override first, then the registered
		/// fallback when that is a real file. Returns null when neither exists.
		/// This is the clean fallback used by <c>AndroidAssets</c> when D1-03's
		/// APK copy is missing (older/dev APK) or when the external override
		/// sentinel pins the external copy.
		/// </summary>
		public static string ResolveExternalBundleFilePath(string bundleName)
		{
			return ResolveExternalBundleFilePath(bundleName, null);
		}

		/// <summary>
		/// Resolve a bundle to its external (plain file) path — see the single
		/// argument overload. <paramref name="fallbackFilePath"/> is the path the
		/// bundle was registered with (an APK <c>jar:</c> path or a plain file).
		/// </summary>
		public static string ResolveExternalBundleFilePath(string bundleName, string fallbackFilePath)
		{
			if (string.IsNullOrEmpty(bundleName))
			{
				return null;
			}
			string devPath = Path.Combine(PersistentBundlesDir, bundleName);
			if (File.Exists(devPath))
			{
				return devPath;
			}
			if (IsPlainFilePath(fallbackFilePath) && File.Exists(fallbackFilePath))
			{
				return fallbackFilePath;
			}
			return null;
		}

		/// <summary>True when streamingAssetsPath points inside the APK.</summary>
		public static bool IsApkStreamingAssetsPath =>
			Application.streamingAssetsPath.StartsWith("jar:", StringComparison.Ordinal);

		/// <summary>True for plain filesystem paths (never a <c>jar:</c> URI).</summary>
		public static bool IsPlainFilePath(string path)
		{
			return !string.IsNullOrEmpty(path) && !path.StartsWith("jar:", StringComparison.Ordinal);
		}

		/// <summary>Join path segments onto streamingAssetsPath with '/' separators.</summary>
		public static string CombineStreamingAssetsPath(params string[] parts)
		{
			string result = Application.streamingAssetsPath;
			for (int i = 0; i < parts.Length; i++)
			{
				result = result + "/" + parts[i];
			}
			return result;
		}

		/// <summary>
		/// Resolve a bundle to a loadable URI. A <c>persistentDataPath/Assets/</c> dev
		/// override wins when present; otherwise the APK-internal <c>jar:</c> URI is
		/// returned. That URI is the LAST-RESORT load path: try
		/// <see cref="ResolveBundleFilePath"/> and <see cref="ResolveApkBundlePath"/>
		/// with <c>AssetBundle.LoadFromFileAsync</c> first (in-place streaming, no
		/// RAM copy), then <c>UnityWebRequestAssetBundle</c> for this URI.
		/// <para>
		/// D1-03: while <see cref="ShouldPreferApkShaders"/> is true the shader
		/// bundle's APK <c>jar:</c> URI is returned instead of a stale external
		/// copy, so even the compressed-entry fallback can never load old shaders.
		/// </para>
		/// </summary>
		public static string ResolveBundleUri(Bundle bundle)
		{
			if (bundle == null)
			{
				return null;
			}
			if (ShouldPreferApkShaders() && IsShaderBundleName(bundle.Name) && !IsPlainFilePath(bundle.FilePath))
			{
				string apkShaderPath = GetApkShaderBundlePath();
				if (apkShaderPath != null)
				{
					return apkShaderPath;
				}
			}
			string devPath = Path.Combine(PersistentBundlesDir, bundle.Name);
			if (File.Exists(devPath))
			{
				return new Uri(devPath).AbsoluteUri;
			}
			if (IsPlainFilePath(bundle.FilePath))
			{
				return new Uri(bundle.FilePath).AbsoluteUri;
			}
			return bundle.FilePath;
		}

		/// <summary>
		/// Resolve a bundle to a plain file path usable with
		/// <c>AssetBundle.LoadFromFile</c>, or null when the bundle only exists
		/// inside a compressed APK (use <see cref="ResolveBundleUri"/> + UWR instead).
		/// <para>
		/// D1-03: while <see cref="ShouldPreferApkShaders"/> is true the shader
		/// bundle resolves to null on purpose, so <c>AndroidAssets</c> tries the
		/// APK-embedded copy (via <see cref="ResolveApkBundlePath"/>) FIRST and
		/// only falls back to <see cref="ResolveExternalBundleFilePath"/> when the
		/// APK does not carry it (older/dev APK).
		/// </para>
		/// </summary>
		public static string ResolveBundleFilePath(Bundle bundle)
		{
			if (bundle == null)
			{
				return null;
			}
			if (ShouldPreferApkShaders() && IsShaderBundleName(bundle.Name))
			{
				return null;
			}
			return ResolveExternalBundleFilePath(bundle.Name, bundle.FilePath);
		}

		/// <summary>
		/// String-based variant of <see cref="ResolveBundleFilePath(Bundle)"/> for
		/// callers that only know a bundle name + its registered path.
		/// </summary>
		public static string ResolveBundleFilePath(string bundleName, string fallbackFilePath)
		{
			if (ShouldPreferApkShaders() && IsShaderBundleName(bundleName))
			{
				return null;
			}
			return ResolveExternalBundleFilePath(bundleName, fallbackFilePath);
		}

		/// <summary>
		/// Resolve a bundle to its APK-internal streaming path (the <c>jar:</c> URL
		/// of the StreamingAssets entry) when — and only when — the bundle is NOT a
		/// plain file. Call <see cref="ResolveBundleFilePath"/> first: a
		/// <c>persistentDataPath/Assets/</c> dev override is always a plain file and
		/// therefore always wins over this path.
		/// <para>
		/// Pass 9 / P9-07: Unity 2021.3 can stream the contents of an
		/// <b>uncompressed</b> APK entry through
		/// <c>AssetBundle.LoadFromFileAsync(jarPath)</c> (the APK offset reader).
		/// With <c>aaptOptions.noCompress</c> covering the bundle names (see
		/// <c>AndroidManifestGameMode</c>) this loads e.g. the 305&nbsp;MB
		/// <c>music</c> bundle with a ~1–2&nbsp;MB working set instead of the full
		/// copy <c>UnityWebRequestAssetBundle</c> performs. When the entry is
		/// compressed the async load returns a null bundle and the caller falls back
		/// to UWR.
		/// </para>
		/// <para>
		/// D1-03: the shader bundle resolves to
		/// <see cref="GetApkShaderBundlePath"/> while APK shaders are preferred,
		/// even when its registered <see cref="Bundle.FilePath"/> is a stale
		/// external file (the registry skips the external copy in that mode, but a
		/// bundle registered before the import path is rebuilt must still resolve
		/// to the APK copy).
		/// </para>
		/// </summary>
		public static string ResolveApkBundlePath(Bundle bundle)
		{
			if (bundle == null)
			{
				return null;
			}
			if (ShouldPreferApkShaders() && IsShaderBundleName(bundle.Name))
			{
				return GetApkShaderBundlePath();
			}
			string path = bundle.FilePath;
			if (string.IsNullOrEmpty(path) || IsPlainFilePath(path))
			{
				return null;
			}
			return path;
		}

		/// <summary>
		/// String-based variant of <see cref="ResolveApkBundlePath(Bundle)"/> for
		/// callers that only know a bundle name + its registered path.
		/// </summary>
		public static string ResolveApkBundlePath(string bundleName, string fallbackFilePath)
		{
			if (ShouldPreferApkShaders() && IsShaderBundleName(bundleName))
			{
				return GetApkShaderBundlePath();
			}
			if (string.IsNullOrEmpty(fallbackFilePath) || IsPlainFilePath(fallbackFilePath))
			{
				return null;
			}
			return fallbackFilePath;
		}

		/// <summary>
		/// Remap a <c>streamingAssetsPath</c>-rooted file to its extracted
		/// <c>persistentDataPath</c> shadow when one exists, otherwise return the
		/// input unchanged. Used by the language loader after
		/// <see cref="EnsureAndroidContentReady"/> has run.
		/// </summary>
		public static string ResolveReadablePath(string streamingAssetsFilePath)
		{
			if (string.IsNullOrEmpty(streamingAssetsFilePath) || !IsApkStreamingAssetsPath)
			{
				return streamingAssetsFilePath;
			}
			string relative = streamingAssetsFilePath.Replace(Application.streamingAssetsPath, string.Empty).TrimStart('/', '\\');
			string candidate = Path.Combine(Application.persistentDataPath, relative);
			if (File.Exists(candidate))
			{
				return candidate;
			}
			return streamingAssetsFilePath;
		}

		/// <summary>
		/// Returns true for non-bundle sidecar/metadata files (such as Unity
		/// <c>*.manifest</c>, <c>*.meta</c>, the BYO-GOG converter's
		/// <c>brc_asset_version.json</c>, or a transient <c>*.tmp</c> file) that
		/// must not be registered as loadable game AssetBundles.
		/// <para>
		/// The BYO-GOG pipeline drops <c>Assets/brc_asset_version.json</c> next
		/// to the 86 bundles; without the <c>.json</c> rule the loader would
		/// register it as a phantom bundle named <c>brc_asset_version</c> and
		/// fail to load it at scene setup.
		/// </para>
		/// </summary>
		public static bool IsIgnoredBundleFile(string filePath)
		{
			if (string.IsNullOrEmpty(filePath))
			{
				return true;
			}
			string fileName = Path.GetFileName(filePath);
			if (string.IsNullOrEmpty(fileName) || fileName[0] == '.')
			{
				return true;
			}
			if (fileName.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase) ||
				fileName.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ||
				fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
				fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			return fileName == "StandaloneWindows64" || fileName == "AndroidAssetBundles";
		}

		/// <summary>
		/// BOOT-1 — one cached <c>Directory.GetFiles</c> for
		/// <see cref="PersistentBundlesDir"/>, shared by every registry rebuild in
		/// this process. Callers must not mutate the returned array.
		/// </summary>
		public static string[] GetPersistentBundleFiles()
		{
			if (s_cachedPersistentBundleFiles == null)
			{
				try
				{
					s_cachedPersistentBundleFiles = Directory.Exists(PersistentBundlesDir)
						? Directory.GetFiles(PersistentBundlesDir)
						: EmptyBundleFileList;
				}
				catch (Exception)
				{
					s_cachedPersistentBundleFiles = EmptyBundleFileList;
				}
			}
			return s_cachedPersistentBundleFiles;
		}

		/// <summary>
		/// BOOT-1 — drop the cached <see cref="PersistentBundlesDir"/> listing.
		/// MUST be called after anything writes bundles into that directory (SAF
		/// import, setup screen, dev push while the app runs).
		/// </summary>
		public static void InvalidatePersistentBundleFiles()
		{
			s_cachedPersistentBundleFiles = null;
		}

		/// <summary>
		/// Bundle names shipped inside the APK, from the <c>Resources/AndroidPort</c>
		/// manifest (directory enumeration is impossible inside a compressed APK).
		/// The dev-override directory is unioned in when present.
		/// </summary>
		public static HashSet<string> GetShippedBundleNames()
		{
			HashSet<string> names = new HashSet<string>();
			string[] manifestNames = GetManifestBundleNames();
			for (int i = 0; i < manifestNames.Length; i++)
			{
				string name = manifestNames[i];
				if (name.Length > 0 && !IsIgnoredBundleFile(name))
				{
					names.Add(name);
				}
			}
			// BOOT-1: cached listing (see GetPersistentBundleFiles).
			string[] devFiles = GetPersistentBundleFiles();
			for (int i = 0; i < devFiles.Length; i++)
			{
				if (IsIgnoredBundleFile(devFiles[i]))
				{
					continue;
				}
				names.Add(Path.GetFileNameWithoutExtension(devFiles[i]));
			}
			return names;
		}

		/// <summary>
		/// D3-02 — cached canonical bundle names from
		/// <c>Resources/AndroidPort/assetbundle_manifest</c>. Loaded once per
		/// process (the setup gate and the bundle registry both read it), returned
		/// as an empty array when the resource is missing so callers never null-check.
		/// </summary>
		public static string[] GetManifestBundleNames()
		{
			if (s_cachedManifestBundleNames == null)
			{
				s_cachedManifestBundleNames = LoadManifestLines("AndroidPort/assetbundle_manifest");
			}
			return s_cachedManifestBundleNames;
		}

		/// <summary>
		/// D3-02 — cached language names from
		/// <c>Resources/AndroidPort/languages_manifest</c>.
		/// </summary>
		public static string[] GetManifestLanguageNames()
		{
			if (s_cachedManifestLanguageNames == null)
			{
				s_cachedManifestLanguageNames = LoadManifestLines("AndroidPort/languages_manifest");
			}
			return s_cachedManifestLanguageNames;
		}

		private static string[] LoadManifestLines(string resourcePath)
		{
			TextAsset manifest = Resources.Load<TextAsset>(resourcePath);
			if (manifest == null || string.IsNullOrEmpty(manifest.text))
			{
				return new string[0];
			}
			string[] lines = manifest.text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
			List<string> trimmed = new List<string>(lines.Length);
			for (int i = 0; i < lines.Length; i++)
			{
				string line = lines[i].Trim();
				if (line.Length > 0)
				{
					trimmed.Add(line);
				}
			}
			return trimmed.ToArray();
		}

		/// <summary>
		/// D3-02 — the subset of <c>brc_asset_version.json</c> this port needs.
		/// <see cref="JsonUtility"/> deserializes it with zero reflection (public
		/// fields only) and ignores every other key in the converter's document, so
		/// a 16&nbsp;KB stamp costs well under a millisecond.
		/// </summary>
		[Serializable]
		public struct AssetVersionHeader
		{
			/// <summary>Bundle files the converter wrote (expected 86).</summary>
			public int bundleCount;

			/// <summary>First 16 sha256 chars of <c>common_game_shaders</c>.</summary>
			public string shaderAbiVersion;

			/// <summary>BYO-GOG converter version that produced the assets.</summary>
			public string converterVersion;
		}

		/// <summary>
		/// D3-02 — snapshot of the external asset set for the D3-01 setup gate.
		/// Every check is a <c>stat()</c> (or one small JSON read) so re-checking
		/// during the setup screen is effectively free (&lt; 5&nbsp;ms).
		/// </summary>
		public struct ExternalAssetsStatus
		{
			/// <summary>Data bundles found in persistentDataPath/Assets (out of 85).</summary>
			public int ExternalBundlesFound;

			/// <summary>Data bundles expected (85 — all canonical bundles except the APK's shader bundle).</summary>
			public int ExternalBundlesExpected;

			/// <summary>True when the APK embeds <c>common_game_shaders</c> or an external copy exists.</summary>
			public bool HasBundledOrExternalShaders;

			/// <summary>Language documents found on disk (out of 9).</summary>
			public int LanguagesFound;

			/// <summary>Language documents expected (9).</summary>
			public int LanguagesExpected;

			/// <summary>True when <c>English.fods</c> is present and non-empty.</summary>
			public bool HasEnglishLanguage;

			/// <summary>True when <c>brc_asset_version.json</c> exists.</summary>
			public bool HasVersionManifest;

			/// <summary>True when the stamp's bundleCount is not 86.</summary>
			public bool VersionBundleCountMismatch;

			/// <summary>bundleCount read from the stamp (0 when absent).</summary>
			public int VersionBundleCount;

			/// <summary>True when the stamp's shader ABI differs from the APK's.</summary>
			public bool ShaderAbiMismatch;

			/// <summary>shaderAbiVersion read from the stamp (empty when absent).</summary>
			public string FoundShaderAbiVersion;

			/// <summary>First few missing bundle names, for setup-screen diagnostics.</summary>
			public string MissingSample;

			/// <summary>Everything the game cannot boot without is present.</summary>
			public bool CoreFilesReady
			{
				get
				{
					return ExternalBundlesFound >= ExternalBundlesExpected
						&& HasBundledOrExternalShaders
						&& HasEnglishLanguage;
				}
			}

			/// <summary>Core files present AND the version/shader ABI stamp is compatible.</summary>
			public bool IsFullyReady
			{
				get
				{
					return CoreFilesReady && !ShaderAbiMismatch && !VersionBundleCountMismatch;
				}
			}
		}

		/// <summary>
		/// D3-02 — fast integrity check of the external asset set. Reads the cached
		/// bundle/language manifests, stats the 85 data bundles + 9 languages, and
		/// (when present) parses <c>brc_asset_version.json</c>.
		/// <para>
		/// A MISSING stamp is not an error: legacy/dev installs built by
		/// <c>android-sync-bundles.sh</c> and the Unity Editor never write it, so
		/// <see cref="ExternalAssetsStatus.HasVersionManifest"/> stays false and
		/// both mismatch flags stay false (zero-friction boot for existing dev
		/// rigs). Only a present-but-incompatible stamp gates the setup screen.
		/// </para>
		/// </summary>
		public static ExternalAssetsStatus CheckExternalAssetsStatus()
		{
			ExternalAssetsStatus status = default(ExternalAssetsStatus);
			status.ExternalBundlesExpected = ExpectedExternalBundleCount;
			status.LanguagesExpected = ExpectedLanguageCount;
			status.FoundShaderAbiVersion = string.Empty;
			status.MissingSample = string.Empty;

			string[] bundleNames = GetManifestBundleNames();
			int bundlesFound = 0;
			int missingInSample = 0;
			string missingSample = string.Empty;
			for (int i = 0; i < bundleNames.Length; i++)
			{
				string bundleName = bundleNames[i];
				// The shader bundle is APK-side (D1-03); its presence is checked
				// separately below so a thin APK with only common_game_shaders
				// still reports 85/85 external data bundles.
				if (IsShaderBundleName(bundleName))
				{
					continue;
				}
				if (IsNonEmptyFile(Path.Combine(PersistentBundlesDir, bundleName)))
				{
					bundlesFound++;
				}
				else if (missingInSample < 3)
				{
					missingSample = (missingSample.Length == 0) ? bundleName : missingSample + ", " + bundleName;
					missingInSample++;
				}
			}
			status.ExternalBundlesFound = bundlesFound;
			status.MissingSample = missingSample;
			status.HasBundledOrExternalShaders =
				IsNonEmptyFile(Path.Combine(PersistentBundlesDir, ShaderBundleName)) || ApkHasShaderBundle();

			string languagesDir = Path.Combine(Application.persistentDataPath, LanguagesDirName);
			string[] languageNames = GetManifestLanguageNames();
			int languagesFound = 0;
			for (int i = 0; i < languageNames.Length; i++)
			{
				if (IsNonEmptyFile(Path.Combine(languagesDir, languageNames[i] + LanguageFileExtension)))
				{
					languagesFound++;
				}
			}
			status.LanguagesFound = languagesFound;
			status.HasEnglishLanguage = IsNonEmptyFile(Path.Combine(languagesDir, EnglishLanguageName + LanguageFileExtension));

			string versionPath = Path.Combine(PersistentBundlesDir, AssetVersionFileName);
			status.HasVersionManifest = File.Exists(versionPath);
			if (status.HasVersionManifest)
			{
				try
				{
					string json = File.ReadAllText(versionPath);
					AssetVersionHeader header = JsonUtility.FromJson<AssetVersionHeader>(json);
					status.VersionBundleCount = header.bundleCount;
					status.FoundShaderAbiVersion = header.shaderAbiVersion ?? string.Empty;
					status.VersionBundleCountMismatch = header.bundleCount != ExpectedBundleCount;
					status.ShaderAbiMismatch = !string.IsNullOrEmpty(status.FoundShaderAbiVersion)
						&& !IsCompatibleShaderAbiVersion(status.FoundShaderAbiVersion);
				}
				catch (Exception exception)
				{
					// A corrupt/unreadable stamp must not brick the boot: fall back
					// to the legacy "no stamp" behaviour (dev installs).
					status.HasVersionManifest = false;
					status.VersionBundleCount = 0;
					status.FoundShaderAbiVersion = string.Empty;
					status.VersionBundleCountMismatch = false;
					status.ShaderAbiMismatch = false;
					Debug.LogWarning("[Android] Could not read '" + AssetVersionFileName + "': " + exception.Message);
				}
			}
			return status;
		}

#if UNITY_ANDROID && !UNITY_EDITOR
		/// <summary>
		/// BOOT-1 cache: 0 = unknown, 1 = present, 2 = absent. The APK zip is
		/// opened at most ONCE per process — <see cref="CheckExternalAssetsStatus"/>
		/// is re-run by the first-run setup screen while the user imports files,
		/// and re-reading the central directory of a 27 MB APK on every pass would
		/// be pure I/O.
		/// </summary>
		private static int s_apkShaderBundleState;

		private static bool s_apkShaderProbeWarningLogged;

		/// <summary>
		/// D1-03/D3-02 — does this APK actually embed
		/// <c>assets/Assets/common_game_shaders</c>? A one-time central-directory
		/// lookup on <see cref="Application.dataPath"/> (the APK itself on Android)
		/// and cached for the process. If the ZIP reader itself fails the entry is
		/// treated as PRESENT (the jar: loader is the authority; the setup gate must
		/// not block a working install on a ZIP-reader quirk).
		/// </summary>
		private static bool ApkHasShaderBundle()
		{
			if (s_apkShaderBundleState != 0)
			{
				return s_apkShaderBundleState == 1;
			}
			try
			{
				string apkPath = Application.dataPath;
				if (string.IsNullOrEmpty(apkPath) || !File.Exists(apkPath))
				{
					s_apkShaderBundleState = 2;
					return false;
				}
				using (System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.OpenRead(apkPath))
				{
					System.IO.Compression.ZipArchiveEntry entry = archive.GetEntry("assets/" + AssetBundlesDirName + "/" + ShaderBundleName);
					s_apkShaderBundleState = (entry != null && entry.Length > 0) ? 1 : 2;
				}
			}
			catch (Exception exception)
			{
				if (!s_apkShaderProbeWarningLogged)
				{
					s_apkShaderProbeWarningLogged = true;
					Debug.LogWarning("[Android] Could not inspect the APK for '" + ShaderBundleName + "' (" + exception.GetType().Name + "); assuming it is bundled.");
				}
				s_apkShaderBundleState = 1;
			}
			return s_apkShaderBundleState == 1;
		}
#else
		/// <summary>Editor/desktop stub: no APK to inspect.</summary>
		private static bool ApkHasShaderBundle()
		{
			return false;
		}
#endif

		/// <summary>
		/// Language display names usable without touching the APK filesystem: the
		/// union of extracted <b>non-empty</b> persistent <c>.fods</c> files and the
		/// shipped Resources manifest (ordinal-deduplicated). A partial extraction
		/// (e.g. one file copied before a crash, or a 0-byte stub) therefore never
		/// strands the remaining languages — they stay listed, and the next boot's
		/// <see cref="EnsureAndroidContentReady"/> re-extracts them.
		/// </summary>
		public static string[] GetAvailableLanguageNames(string languagesSubdirectory)
		{
			List<string> names = new List<string>();
			HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
			HashSet<string> presentOnDisk = new HashSet<string>(StringComparer.Ordinal);
			string persistentDir = Path.Combine(Application.persistentDataPath, languagesSubdirectory);
			if (Directory.Exists(persistentDir))
			{
				string[] files = Directory.GetFiles(persistentDir);
				for (int i = 0; i < files.Length; i++)
				{
					if (!string.Equals(Path.GetExtension(files[i]), ".fods", StringComparison.OrdinalIgnoreCase))
					{
						continue;
					}
					if (IsNonEmptyFile(files[i]))
					{
						string onDisk = Path.GetFileNameWithoutExtension(files[i]);
						presentOnDisk.Add(onDisk);
						AddLanguageName(names, seen, onDisk);
					}
				}
			}
			TextAsset manifest = Resources.Load<TextAsset>("AndroidPort/languages_manifest");
			if (manifest != null)
			{
				string[] lines = manifest.text.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
				for (int i = 0; i < lines.Length; i++)
				{
					string language = lines[i].Trim();
					AddLanguageName(names, seen, language);
#if UNITY_ANDROID
					if (!string.IsNullOrEmpty(language) && IsKnownShippedLanguage(language) && !presentOnDisk.Contains(language))
					{
						// A language this title ships is absent/stubbed on disk: the
						// next boot must repair it. No extra I/O — this enumeration
						// already ran. Manifest-only extras are not required, so a
						// manifest/file mismatch can never trigger a repair loop.
						s_languagesNeedRepair = true;
					}
#endif
				}
			}
			return names.ToArray();
		}

		private static void AddLanguageName(List<string> names, HashSet<string> seen, string language)
		{
			if (string.IsNullOrEmpty(language))
			{
				return;
			}
			SystemLanguage parsed;
			if (Enum.TryParse(language, out parsed) && seen.Add(language))
			{
				names.Add(language);
			}
		}

		/// <summary>True for the languages this title always ships.</summary>
		private static bool IsKnownShippedLanguage(string language)
		{
			for (int i = 0; i < KnownShippedLanguages.Length; i++)
			{
				if (string.Equals(KnownShippedLanguages[i], language, StringComparison.Ordinal))
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>
		/// True only for an existing file with at least one byte. A 0-byte stub
		/// left by a crash mid-extraction is NOT a completed copy and must be
		/// re-extracted.
		/// </summary>
		private static bool IsNonEmptyFile(string path)
		{
			try
			{
				return File.Exists(path) && new FileInfo(path).Length > 0;
			}
			catch (IOException)
			{
				return false;
			}
			catch (UnauthorizedAccessException)
			{
				return false;
			}
		}

		/// <summary>
		/// Version-stamped, off-main-thread language extraction. Runs before
		/// <c>Core</c> builds the localiser (see <c>Bootstrap</c>).
		///
		/// FAST PATH (Pass 9 / P9-07): when <c>languages_version.txt</c> holds the
		/// current <c>Application.version</c> and the boot language + English are
		/// present, this returns after one stamp read + two file probes — the
		/// nine-file <c>FileInfo</c> sweep of every previous boot is gone. The stamp
		/// is only written AFTER every language copy completed, so a matching stamp
		/// implies a complete set. The one gap — a file deleted from under the app —
		/// is caught by <see cref="GetAvailableLanguageNames"/> (which already
		/// enumerates the directory for the language list) and repaired on the next
		/// boot through the pending-repair flag.
		///
		/// SLOW PATH: every missing language is downloaded through
		/// <see cref="UnityWebRequest"/> (the only API that can read <c>jar:</c>
		/// entries) and written with <c>Task.Run</c> while this
		/// coroutine yields, so 9 × 2&nbsp;MB of <c>File.WriteAllBytes</c> no longer
		/// stall the first boot frames. Writes stay atomic (<c>.tmp</c> + move) and a
		/// 0-byte stub left by a crash is always retried. When the version changed
		/// (fresh install after an APK update) EVERY file is re-copied so stale
		/// localisation from the previous build can never survive.
		///
		/// D1-02 THIN APK: a distribution APK strips
		/// <c>assets/Languages/*.fods</c>; the nine documents come from the user's
		/// BYO-GOG converter output (<c>persistentDataPath/Languages/</c>, populated
		/// by the D3-01/D3-03 setup import or a manual push). When the APK probe
		/// fails but <c>English.fods</c> already exists on disk, this method NEVER
		/// deletes or overwrites the external language set: it refreshes the version
		/// stamp (the fast path's English+boot-language probe is then satisfied once
		/// the set is complete; a still-missing document is retried through the
		/// existing pending-repair flag) and returns. When English
		/// is missing from both places it returns cleanly too — the
		/// <c>AndroidSetupScreen</c> gate right after this call then offers the
		/// import. A dev APK that still bundles <c>.fods</c> (or
		/// <c>BRC_KEEP_FODS=1</c>) keeps the original extraction path unchanged.
		///
		/// WHY ALL LANGUAGES, NOT JUST THE ACTIVE ONE: the game's language picker
		/// reads <c>&lt;Language&gt;.fods</c> straight off disk
		/// (<c>TextMeshProGameTextLocalizer.GenerateLocalizationTable</c> →
		/// <c>FodsDocumentLoader</c>), with no extraction hook on selection. An
		/// on-demand scheme would make "switch language in Options" silently fall
		/// back to English whenever that file had not been extracted yet, so the
		/// complete set is kept visible on disk (and the list itself is also the
		/// union of the extracted files and <c>languages_manifest</c>, so it never
		/// shrank even while extraction was in progress).
		/// No-op outside Android.
		/// </summary>
		public static IEnumerator EnsureAndroidContentReady(string languagesSubdirectory)
		{
#if UNITY_ANDROID
			string persistentLanguagesDir = Path.Combine(Application.persistentDataPath, languagesSubdirectory);
			if (!EnsureContentDirectories(persistentLanguagesDir))
			{
				yield break;
			}

			string versionPath = Path.Combine(persistentLanguagesDir, LanguagesVersionFileName);
			bool versionChanged = !HasCurrentVersionStamp(versionPath);
			if (!versionChanged && !s_languagesNeedRepair && HasBootLanguages(persistentLanguagesDir))
			{
				// Fast path: one stamp read + two file probes. No directory scan,
				// no per-language FileInfo sweep (the old cost on every boot).
				Debug.Log("[Android] Languages up to date for version '" + Application.version + "': extraction skipped.");
				yield break;
			}
			string[] languages = CollectLanguagesToExtract(languagesSubdirectory);

			int extracted = 0;
			for (int i = 0; i < languages.Length; i++)
			{
				string fileName = languages[i] + LanguageFileExtension;
				string destination = Path.Combine(persistentLanguagesDir, fileName);
				// Same version: only a missing/0-byte stub is re-copied (a 0-byte
				// stub left by a crash must be overwritten, never trusted).
				// New APK version: every file is re-copied, because the shipped
				// localisation may have changed and the old bytes must not survive.
				if (!versionChanged && IsNonEmptyFile(destination))
				{
					continue;
				}
				if (s_apkLanguageFilesUnavailable)
				{
					// D1-02: a previous probe already proved the APK carries no
					// .fods. Do not issue another guaranteed-failing UWR.
					continue;
				}
				string uri = CombineStreamingAssetsPath(languagesSubdirectory, fileName);
				using (UnityWebRequest request = UnityWebRequest.Get(uri))
				{
					yield return request.SendWebRequest();
					if (request.result != UnityWebRequest.Result.Success)
					{
						// One failed probe is expected in a thin APK (the entry does
						// not exist). Treat the APK as having no .fods for the rest
						// of this process instead of retrying all nine files.
						s_apkLanguageFilesUnavailable = true;
						Debug.LogWarning("[Android] Could not read language file '" + fileName + "' from the APK ('" + uri + "': " + request.error + "); treating APK .fods as unavailable for this process.");
						continue;
					}
					byte[] data = request.downloadHandler != null ? request.downloadHandler.data : null;
					if (data == null || data.Length == 0)
					{
						Debug.LogWarning("[Android] Language file '" + fileName + "' downloaded empty; retrying next boot.");
						continue;
					}
					// The byte copy is the only real main-thread stall left in the
					// old code: hand it to the thread pool and yield until done.
					yield return WriteLanguageFileAtomicallyAsync(destination, data);
					extracted++;
				}
			}

			bool complete = true;
			for (int i = 0; i < KnownShippedLanguages.Length; i++)
			{
				// Only the languages this title always ships gate the stamp: a
				// manifest-only extra that cannot be fetched must not keep the whole
				// set "incomplete" on every boot.
				if (!IsNonEmptyFile(Path.Combine(persistentLanguagesDir, KnownShippedLanguages[i] + LanguageFileExtension)))
				{
					complete = false;
					break;
				}
			}
			bool englishOnDisk = IsNonEmptyFile(Path.Combine(persistentLanguagesDir, EnglishLanguageName + LanguageFileExtension));
			// D1-02: the APK could not serve a single .fods this boot while the
			// external set is usable — that is the thin-APK distribution layout, not
			// an error. One exact log line makes the bundle-less Languages/ layout
			// provable from logcat.
			bool thinApkLayout = s_apkLanguageFilesUnavailable && englishOnDisk && extracted == 0;
			if (thinApkLayout)
			{
				Debug.Log("[Android] Thin APK detected (no bundled .fods); using external Languages/ on disk. " + CountKnownLanguagesOnDisk(persistentLanguagesDir) + "/" + KnownShippedLanguages.Length + " documents present, English OK.");
			}
			if (!complete)
			{
				if (englishOnDisk)
				{
					// D1-02/D3-01: the external Languages/ set on disk is the
					// authoritative source in a thin APK. NEVER delete or
					// overwrite valid external .fods; just refresh the stamp (the
					// missing non-English documents stay listed and are retried next
					// boot, or are completed by the setup screen's SAF import).
					yield return FinalizeLanguageExtractionAsync(persistentLanguagesDir, versionPath, languages, pruneStale: false);
					s_languagesNeedRepair = true;
					yield break;
				}
				// Nothing usable on disk either: leave no stamp (so the next boot
				// retries) and return without throwing — the D3-01 setup gate right
				// after this call is what asks the user to import/converter output.
				TryDeleteFile(versionPath);
				Debug.LogWarning("[Android] Language files are missing from both the APK and '" + persistentLanguagesDir + "' (English.fods not found); the Android setup screen will request an asset import.");
				yield break;
			}

			// Stamp the version only after EVERY file is in place, then prune
			// languages that this APK no longer ships (only possible after an
			// update — a first boot has nothing to prune).
			yield return FinalizeLanguageExtractionAsync(persistentLanguagesDir, versionPath, languages, versionChanged && !thinApkLayout);
			s_languagesNeedRepair = false;
			if (!thinApkLayout)
			{
				Debug.Log("[Android] Languages extracted for version '" + Application.version + "' (" + extracted + " new, " + languages.Length + " total).");
			}
#else
			_ = languagesSubdirectory;
			yield break;
#endif
		}

#if UNITY_ANDROID
		/// <summary>
		/// Creates the bundle-override and language directories. Returns false when
		/// the sandbox rejects them (the caller then skips extraction instead of
		/// throwing out of the boot coroutine).
		/// </summary>
		private static bool EnsureContentDirectories(string persistentLanguagesDir)
		{
			try
			{
				if (!Directory.Exists(PersistentBundlesDir))
				{
					Directory.CreateDirectory(PersistentBundlesDir);
					// BOOT-1: the cache may have captured "directory absent" before
					// this create; a new (empty) directory must be enumerated next
					// time rather than serving that stale empty result forever.
					InvalidatePersistentBundleFiles();
				}
				if (!Directory.Exists(persistentLanguagesDir))
				{
					Directory.CreateDirectory(persistentLanguagesDir);
				}
				return true;
			}
			catch (Exception exception)
			{
				Debug.LogWarning("[Android] Could not create the content directories ('" + persistentLanguagesDir + "'): " + exception.Message);
				return false;
			}
		}

		/// <summary>True when <c>languages_version.txt</c> holds this build's version.</summary>
		private static bool HasCurrentVersionStamp(string versionFilePath)
		{
			if (!IsNonEmptyFile(versionFilePath))
			{
				return false;
			}
			try
			{
				string stampedVersion = File.ReadAllText(versionFilePath).Trim();
				return string.Equals(stampedVersion, Application.version, StringComparison.Ordinal);
			}
			catch (IOException)
			{
				return false;
			}
			catch (UnauthorizedAccessException)
			{
				return false;
			}
		}

		/// <summary>
		/// True when the language the localiser boots with (and its English
		/// fallback) is already extracted. See <see cref="GetBootLanguageName"/>.
		/// </summary>
		private static bool HasBootLanguages(string persistentLanguagesDir)
		{
			if (!IsNonEmptyFile(Path.Combine(persistentLanguagesDir, GetBootLanguageName() + LanguageFileExtension)))
			{
				return false;
			}
			return IsNonEmptyFile(Path.Combine(persistentLanguagesDir, EnglishLanguageName + LanguageFileExtension));
		}

		/// <summary>
		/// Language <c>Core</c> will construct the localiser with: it passes
		/// <c>Application.systemLanguage</c> and falls back to English when that
		/// language is not shipped. Used only to validate the fast path.
		/// </summary>
		private static string GetBootLanguageName()
		{
			string systemLanguage = Application.systemLanguage.ToString();
			for (int i = 0; i < KnownShippedLanguages.Length; i++)
			{
				if (string.Equals(KnownShippedLanguages[i], systemLanguage, StringComparison.Ordinal))
				{
					return systemLanguage;
				}
			}
			return EnglishLanguageName;
		}

		/// <summary>
		/// Number of <see cref="KnownShippedLanguages"/> documents present (and
		/// non-empty) in the language directory. Used by the D1-02 thin-APK branch
		/// only — it runs once on a slow-path boot, never on the version-stamped
		/// fast path.
		/// </summary>
		private static int CountKnownLanguagesOnDisk(string persistentLanguagesDir)
		{
			int present = 0;
			for (int i = 0; i < KnownShippedLanguages.Length; i++)
			{
				if (IsNonEmptyFile(Path.Combine(persistentLanguagesDir, KnownShippedLanguages[i] + LanguageFileExtension)))
				{
					present++;
				}
			}
			return present;
		}

		/// <summary>
		/// Union of the available (extracted + manifest) languages and the known
		/// shipped fallback set, ordinal-deduplicated. Relying on a partial
		/// extraction alone would strand every language that was never copied.
		/// </summary>
		private static string[] CollectLanguagesToExtract(string languagesSubdirectory)
		{
			List<string> languages = new List<string>();
			HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
			string[] available = GetAvailableLanguageNames(languagesSubdirectory);
			for (int i = 0; i < available.Length; i++)
			{
				AddLanguageName(languages, seen, available[i]);
			}
			for (int i = 0; i < KnownShippedLanguages.Length; i++)
			{
				AddLanguageName(languages, seen, KnownShippedLanguages[i]);
			}
			return languages.ToArray();
		}

		/// <summary>
		/// Writes one extracted language file on the thread pool and yields until the
		/// worker is done. The task body only touches <c>System.IO</c> (never Unity
		/// APIs), which is what makes it safe off the main thread.
		/// </summary>
		private static IEnumerator WriteLanguageFileAtomicallyAsync(string destination, byte[] data)
		{
			Task writeTask;
			try
			{
				writeTask = Task.Run(() => WriteLanguageFileAtomically(destination, data));
			}
			catch (Exception exception)
			{
				Debug.LogWarning("[Android] Could not schedule the language write for '" + Path.GetFileName(destination) + "': " + exception.Message);
				yield break;
			}
			while (!writeTask.IsCompleted)
			{
				yield return null;
			}
			if (writeTask.IsFaulted)
			{
				Exception reason = (writeTask.Exception != null) ? writeTask.Exception.GetBaseException() : null;
				Debug.LogWarning("[Android] Language write failed for '" + Path.GetFileName(destination) + "': " + (reason != null ? reason.Message : "unknown error"));
			}
		}

		/// <summary>
		/// Worker-thread finaliser: writes the version stamp and, after an APK
		/// update only, deletes <c>.fods</c> files this build no longer ships.
		/// <c>Application.version</c> is captured by the caller on the main thread
		/// because Unity APIs must not be read from a worker.
		/// </summary>
		private static IEnumerator FinalizeLanguageExtractionAsync(string persistentLanguagesDir, string versionFilePath, string[] languages, bool pruneStale)
		{
			string version = Application.version;
			string[] requiredFileNames = new string[languages.Length];
			for (int i = 0; i < languages.Length; i++)
			{
				requiredFileNames[i] = languages[i] + LanguageFileExtension;
			}

			Task finalizeTask;
			try
			{
				finalizeTask = Task.Run(() =>
				{
					WriteLanguageVersionStamp(versionFilePath, version);
					if (pruneStale)
					{
						PruneStaleLanguageFiles(persistentLanguagesDir, requiredFileNames);
					}
				});
			}
			catch (Exception exception)
			{
				Debug.LogWarning("[Android] Could not schedule the language finaliser: " + exception.Message);
				yield break;
			}
			while (!finalizeTask.IsCompleted)
			{
				yield return null;
			}
			if (finalizeTask.IsFaulted)
			{
				Exception reason = (finalizeTask.Exception != null) ? finalizeTask.Exception.GetBaseException() : null;
				Debug.LogWarning("[Android] Language finaliser failed: " + (reason != null ? reason.Message : "unknown error"));
			}
		}

		/// <summary>
		/// Writes via <c>destination + ".tmp"</c> and moves it into place, so a
		/// failed/interrupted copy cannot leave a truncated destination. The .tmp
		/// sidecar is removed on error. Worker-thread only.
		/// </summary>
		private static void WriteLanguageFileAtomically(string destination, byte[] data)
		{
			string tempPath = destination + ".tmp";
			try
			{
				File.WriteAllBytes(tempPath, data);
				if (File.Exists(destination))
				{
					File.Delete(destination);
				}
				File.Move(tempPath, destination);
			}
			catch (IOException e)
			{
				Debug.LogWarning("[Android] Could not extract language file '" + Path.GetFileName(destination) + "': " + e.Message);
				TryDeleteFile(tempPath);
			}
			catch (UnauthorizedAccessException e)
			{
				Debug.LogWarning("[Android] Could not extract language file '" + Path.GetFileName(destination) + "': " + e.Message);
				TryDeleteFile(tempPath);
			}
		}

		/// <summary>Atomically publishes <c>languages_version.txt</c> (worker thread).</summary>
		private static void WriteLanguageVersionStamp(string versionFilePath, string version)
		{
			string tempPath = versionFilePath + ".tmp";
			try
			{
				File.WriteAllText(tempPath, version);
				if (File.Exists(versionFilePath))
				{
					File.Delete(versionFilePath);
				}
				File.Move(tempPath, versionFilePath);
			}
			catch (Exception exception)
			{
				Debug.LogWarning("[Android] Could not write '" + LanguagesVersionFileName + "': " + exception.Message);
				TryDeleteFile(tempPath);
			}
		}

		/// <summary>
		/// Deletes <c>.fods</c> files that are not part of the shipped set. Only
		/// called when the version stamp changed, so a failed download can never
		/// discard a language the previous APK had extracted.
		/// </summary>
		private static void PruneStaleLanguageFiles(string languagesDirectory, string[] requiredFileNames)
		{
			try
			{
				HashSet<string> keep = new HashSet<string>(requiredFileNames, StringComparer.OrdinalIgnoreCase);
				string[] files = Directory.GetFiles(languagesDirectory, "*" + LanguageFileExtension);
				for (int i = 0; i < files.Length; i++)
				{
					if (!keep.Contains(Path.GetFileName(files[i])))
					{
						TryDeleteFile(files[i]);
					}
				}
			}
			catch (Exception exception)
			{
				Debug.LogWarning("[Android] Could not prune stale language files: " + exception.Message);
			}
		}

		private static void TryDeleteFile(string path)
		{
			try
			{
				if (File.Exists(path))
				{
					File.Delete(path);
				}
			}
			catch (IOException)
			{
			}
			catch (UnauthorizedAccessException)
			{
			}
		}
#endif

		/// <summary>
		/// Loads an AssetBundle from any <see cref="ResolveBundleUri"/> URI and
		/// assigns it to <paramref name="bundle"/> (or resets its load state).
		/// Reports per-request progress (0..1) for loading screens.
		/// </summary>
		public static IEnumerator LoadBundleFromUriAsync(string uri, Bundle bundle, Action<float> reportProgress = null)
		{
			using (UnityWebRequest request = UnityWebRequestAssetBundle.GetAssetBundle(uri))
			{
				UnityWebRequestAsyncOperation operation = request.SendWebRequest();
				while (!operation.isDone)
				{
					if (reportProgress != null)
					{
						reportProgress(operation.progress);
					}
					yield return null;
				}
				if (reportProgress != null)
				{
					reportProgress(1f);
				}
				if (request.result == UnityWebRequest.Result.Success)
				{
					AssetBundle assetBundle = DownloadHandlerAssetBundle.GetContent(request);
					if (assetBundle != null)
					{
						bundle.SetAssetBundle(assetBundle);
					}
					else
					{
						Debug.LogError("[Android] AssetBundle content was null for '" + uri + "'.");
						bundle.ResetLoadState();
					}
				}
				else
				{
					Debug.LogError("[Android] AssetBundle download failed for '" + uri + "': " + request.error);
					bundle.ResetLoadState();
				}
			}
		}
	}
}
