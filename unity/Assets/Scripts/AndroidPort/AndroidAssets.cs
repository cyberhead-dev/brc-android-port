using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Android AssetBundle loader. The stock <see cref="Assets"/> implementation
	/// enumerates <c>streamingAssetsPath/Assets</c> with <c>Directory.GetFiles</c> and
	/// loads with <c>AssetBundle.LoadFromFile</c> — both fatal inside a compressed APK
	/// (<c>jar:file:///...!/assets</c>). This subclass keeps the choke-point design
	/// (bundle-name manifest, per-scene collections) but resolves every bundle through
	/// <see cref="AndroidContent"/>:
	/// <list type="bullet">
	/// <item>Enumeration unions the APK manifest with the
	/// <c>persistentDataPath/Assets/</c> dev-override directory (plain
	/// <c>Directory.GetFiles</c> works there).</item>
	/// <item>Dev overrides / plain files load with
	/// <c>AssetBundle.LoadFromFileAsync</c>.</item>
	/// <item>APK-internal bundles are streamed in place with
	/// <c>AssetBundle.LoadFromFileAsync(jarPath)</c> when the Gradle build stored
	/// them uncompressed (<see cref="AndroidContent.ResolveApkBundlePath"/>); only a
	/// bundle that cannot be streamed falls back to
	/// <c>UnityWebRequestAssetBundle</c>, which buffers the whole bundle in RAM
	/// (the 305&nbsp;MB <c>music</c> bundle would otherwise copy all of it).</item>
	/// </list>
	/// </summary>
	public class AndroidAssets : Assets
	{
		/// <summary>
		/// Track 2 / T2.2 — how many bundle files may be read concurrently. Android
		/// storage (FUSE/sdcardfs over UFS) has one or two real request queues, so
		/// three overlapping <see cref="AssetBundle.LoadFromFileAsync"/> requests
		/// keep the read pipeline saturated without turning a stage load into a
		/// memory spike (each in-flight bundle also holds its decompression
		/// buffers).
		/// </summary>
		private const int MaxConcurrentBundleLoads = 3;

		/// <summary>
		/// Warm this bundle first when a collection lists it: every remaining
		/// bundle resolves its shaders/variants through it, and loading it in
		/// parallel with its dependants would only serialise them internally.
		/// D1-03: the name is owned by <see cref="AndroidContent"/> (the APK-priority
		/// resolvers there key off the same constant).
		/// </summary>
		private const string ShaderBundleName = AndroidContent.ShaderBundleName;

		private int androidBundlesLoaded;
		private int androidBundlesTotal;
		private float androidLastRequestProgress;
		private float androidBundleProgress;
		private int androidLoadersLoaded;
		private int androidLoadersTotal;
		private bool androidLoadingActive;

		/// <summary>
		/// Live worker coroutine per concurrency slot (see
		/// <see cref="LoadBundleWorker"/>). Kept so
		/// <see cref="ResetLoading"/> can stop a batch that a scene-setup
		/// instruction cancelled mid-flight instead of leaving orphaned readers
		/// behind.
		/// </summary>
		private readonly Coroutine[] androidBundleWorkers = new Coroutine[MaxConcurrentBundleLoads];

		/// <summary>
		/// Pass 8 / P8-07 — per-slot native-work tracking. <c>StopCoroutine</c> does
		/// not execute a coroutine's <c>finally</c>/<c>using</c> blocks, so the
		/// coroutine itself cannot be trusted to release an in-flight request when a
		/// stage switch cancels it. Every slot therefore publishes its current
		/// <see cref="Bundle"/>, native request handle and progress here, and
		/// <see cref="ReleaseAndroidActiveSlots"/> tears the slot down exactly once:
		/// UnityWebRequests are aborted + disposed, AssetBundleCreateRequests that
		/// are still running get a one-shot completion callback that unloads the
		/// native <see cref="AssetBundle"/> they produce, and the
		/// <see cref="Bundle"/> is reset out of <c>State.LOADING</c>.
		/// </summary>
		private readonly Bundle[] androidActiveSlotBundle = new Bundle[MaxConcurrentBundleLoads];
		private readonly AssetBundleCreateRequest[] androidActiveSlotCreateRequest = new AssetBundleCreateRequest[MaxConcurrentBundleLoads];
		private readonly UnityWebRequest[] androidActiveSlotWebRequest = new UnityWebRequest[MaxConcurrentBundleLoads];
		private readonly float[] androidActiveSlotProgress = new float[MaxConcurrentBundleLoads];

		/// <summary>
		/// Pass 9 / P9-07 — set when the first APK-internal bundle could not be
		/// streamed with <c>AssetBundle.LoadFromFileAsync</c> (its entry is
		/// compressed, so the APK offset reader cannot serve it). Only the first
		/// occurrence is logged; the remaining bundles would repeat the same reason.
		/// </summary>
		private static bool androidApkStreamingFallbackLogged;

		/// <summary>
		/// Pass 9 / P9-07 — result channel for
		/// <see cref="LoadBundleFromApkPathAsync"/>. Coroutines cannot return values,
		/// and a <c>ref</c>/<c>out</c> cannot cross a <c>yield</c>, so each slot
		/// publishes its outcome here (index = concurrency slot, and
		/// <see cref="androidUntrackedAttemptSucceeded"/> for slot -1).
		/// </summary>
		private readonly bool[] androidSlotAttemptSucceeded = new bool[MaxConcurrentBundleLoads];
		private bool androidUntrackedAttemptSucceeded;

		public override void ResetLoading()
		{
			// Stop the workers first: they are the only writers of the per-slot
			// tracking state. Whatever they were holding is released below.
			StopAndroidBundleWorkers();
			ReleaseAndroidActiveSlots();
			base.ResetLoading();
			androidBundlesLoaded = 0;
			androidBundlesTotal = 0;
			androidLastRequestProgress = 0f;
			androidBundleProgress = 0f;
			androidLoadersLoaded = 0;
			androidLoadersTotal = 0;
			androidLoadingActive = false;
		}

		public override void OnDestroy()
		{
			// The component can be torn down in the middle of a load (application
			// quit / Bootstrap destruction) — release the native requests the
			// stopped coroutines would otherwise strand.
			StopAndroidBundleWorkers();
			ReleaseAndroidActiveSlots();
			base.OnDestroy();
		}

		private void StopAndroidBundleWorkers()
		{
			for (int i = 0; i < androidBundleWorkers.Length; i++)
			{
				if (androidBundleWorkers[i] != null)
				{
					StopCoroutine(androidBundleWorkers[i]);
					androidBundleWorkers[i] = null;
				}
			}
		}

		/// <summary>
		/// Tears down every tracked slot exactly once. Safe to call when no load is
		/// active (all fields null).
		/// </summary>
		private void ReleaseAndroidActiveSlots()
		{
			for (int slot = 0; slot < MaxConcurrentBundleLoads; slot++)
			{
				UnityWebRequest webRequest = androidActiveSlotWebRequest[slot];
				androidActiveSlotWebRequest[slot] = null;
				if (webRequest != null)
				{
					// The coroutine's using block never ran; abort first so the
					// native transfer stops, then dispose the native handle.
					try
					{
						webRequest.Abort();
					}
					catch (Exception)
					{
					}
					try
					{
						webRequest.Dispose();
					}
					catch (Exception)
					{
					}
				}

				AssetBundleCreateRequest createRequest = androidActiveSlotCreateRequest[slot];
				androidActiveSlotCreateRequest[slot] = null;
				if (createRequest != null)
				{
					// AssetBundleCreateRequest cannot be cancelled. If it already
					// produced a bundle, free it now; otherwise attach a one-shot
					// callback so the bundle it finishes producing is NEVER leaked
					// as unreferenced native memory.
					if (createRequest.isDone)
					{
						AssetBundle completedBundle = createRequest.assetBundle;
						if (completedBundle != null)
						{
							completedBundle.Unload(true);
						}
					}
					else
					{
						createRequest.completed += UnloadOrphanedCreateRequest;
					}
				}

				Bundle bundle = androidActiveSlotBundle[slot];
				if (bundle != null && bundle.IsLoading)
				{
					// Never strand a bundle in State.LOADING: the collection-load
					// guards (IsLoaded/IsLoading) would otherwise consider it
					// in-flight forever and never enqueue it again.
					bundle.ResetLoadState();
				}
				androidActiveSlotBundle[slot] = null;
				androidActiveSlotProgress[slot] = 0f;
			}
		}

		/// <summary>
		/// Completion hook for an <see cref="AssetBundleCreateRequest"/> that was
		/// orphaned by a cancelled coroutine. Its <see cref="AssetBundle"/> has no
		/// <see cref="Bundle"/> owner any more, so it must be unloaded here or its
		/// native memory leaks for the rest of the process.
		/// </summary>
		private static void UnloadOrphanedCreateRequest(AsyncOperation operation)
		{
			AssetBundleCreateRequest createRequest = operation as AssetBundleCreateRequest;
			if (createRequest == null)
			{
				return;
			}
			AssetBundle assetBundle = createRequest.assetBundle;
			if (assetBundle != null)
			{
				assetBundle.Unload(true);
			}
		}

		protected override HashSet<string> GetAssetBundlePathsFromDisk(string pathToBundles)
		{
			HashSet<string> paths = new HashSet<string>();
			HashSet<string> seenBundleNames = new HashSet<string>(System.StringComparer.Ordinal);
			int devOverrideCount = 0;
			int apkFallbackCount = 0;
			// D1-03: while the APK copy is authoritative (no .use_external_shaders
			// sentinel) a stale persistentDataPath/Assets/common_game_shaders must
			// NOT be registered, or Bundle.FilePath would keep pointing at old
			// shader bytes even though the resolvers prefer the APK.
			bool preferApkShaders = AndroidContent.ShouldPreferApkShaders();
			bool shaderRegisteredFromApk = false;
			// Skip the external shader registration only when the manifest really
			// lists the bundle (it is then registered from the APK path below). A
			// manifest without the entry must never make the shader bundle vanish
			// from the registry entirely.
			bool manifestListsShader = false;
			string[] manifestBundleNames = AndroidContent.GetManifestBundleNames();
			for (int i = 0; i < manifestBundleNames.Length; i++)
			{
				if (AndroidContent.IsShaderBundleName(manifestBundleNames[i]))
				{
					manifestListsShader = true;
					break;
				}
			}

			// Dev / fast-iteration overrides are real files: enumerate directly and
			// let them win over APK StreamingAssets entries of the same bundle name.
			// BOOT-1: the listing comes from AndroidContent's one-per-process cache,
			// shared with GetShippedBundleNames below — the directory used to be
			// walked twice in this single method.
			string[] devFiles = AndroidContent.GetPersistentBundleFiles();
			for (int i = 0; i < devFiles.Length; i++)
			{
				if (AndroidContent.IsIgnoredBundleFile(devFiles[i]))
				{
					continue;
				}
				string bundleName = Path.GetFileNameWithoutExtension(devFiles[i]);
				if (preferApkShaders && manifestListsShader && AndroidContent.IsShaderBundleName(bundleName))
				{
					// Superseded by the APK-embedded copy (D1-03). The file is
					// left untouched on disk so it becomes usable again the
					// moment .use_external_shaders is created.
					continue;
				}
				if (seenBundleNames.Add(bundleName))
				{
					paths.Add(devFiles[i]);
					devOverrideCount++;
				}
			}

			// APK contents cannot be enumerated: trust the shipped manifest for any
			// bundle not already provided by persistentDataPath/Assets/.
			HashSet<string> shipped = AndroidContent.GetShippedBundleNames();
			foreach (string bundleName in shipped)
			{
				if (AndroidContent.IsIgnoredBundleFile(bundleName))
				{
					continue;
				}
				if (seenBundleNames.Add(bundleName))
				{
					paths.Add(AndroidContent.CombineStreamingAssetsPath(ASSETBUNDLES_DIR_NAME, bundleName));
					apkFallbackCount++;
					if (AndroidContent.IsShaderBundleName(bundleName))
					{
						shaderRegisteredFromApk = true;
					}
				}
			}

			if (paths.Count == 0)
			{
				Debug.LogError("[Android] No AssetBundles found: manifest empty and no '" + AndroidContent.PersistentBundlesDir + "' overrides. Check Resources/AndroidPort/assetbundle_manifest.");
			}
			else
			{
				Debug.Log("[Android] Registered " + paths.Count + " AssetBundles (" + devOverrideCount + " from persistentDataPath/Assets, " + apkFallbackCount + " from StreamingAssets manifest).");
				if (shaderRegisteredFromApk)
				{
					Debug.Log("[Android] common_game_shaders registered from APK (D1-03); an external copy is ignored unless '" + AndroidContent.ExternalShadersOverrideSentinel + "' exists.");
				}
			}
			return paths;
		}

		/// <summary>
		/// D3-01/D3-03 — rebuilds the bundle registry from
		/// <see cref="AndroidContent.PersistentBundlesDir"/> (and the APK manifest)
		/// after the first-run setup screen finishes a SAF import. Without this the
		/// <see cref="Assets"/> registry created at <c>Bootstrap.Awake</c> would keep
		/// the pre-import (often empty) file set until the next app launch.
		/// <para>
		/// Call contract: the setup gate runs BEFORE the first
		/// <c>LoadAssetBundlesForSceneASync</c>, so no <see cref="Bundle"/> can hold
		/// a live native <c>AssetBundle</c> when the registry is replaced.
		/// </para>
		/// </summary>
		public void RefreshBundlePathsFromDisk()
		{
			// BOOT-1: the setup/import flow just wrote new bundle files, so the
			// cached persistentDataPath/Assets listing must be rebuilt before the
			// registry reads it again.
			AndroidContent.InvalidatePersistentBundleFiles();
			GenerateBundlesForPlatform();
			Debug.Log("[Android] Bundle registry refreshed from disk after setup/import (" + AndroidContent.PersistentBundlesDir + ").");
		}

		public override void LoadBundle(Bundle bundleToLoad)
		{
			// D1-03: while the APK-embedded shader bundle is authoritative,
			// ResolveBundleFilePath returns null for it and the APK path below is
			// tried first. Older/dev APKs that do not embed it fall back to the
			// external persistentDataPath copy (one clear warning).
			bool preferApkShaders = AndroidContent.ShouldPreferApkShaders() && AndroidContent.IsShaderBundleName(bundleToLoad.Name);
			string filePath = AndroidContent.ResolveBundleFilePath(bundleToLoad);
			if (filePath != null)
			{
				AssetBundle assetBundle = AssetBundle.LoadFromFile(filePath);
				if (assetBundle != null)
				{
					bundleToLoad.SetAssetBundle(assetBundle);
				}
				else
				{
					Debug.LogError("[Android] AssetBundle.LoadFromFile returned null for '" + filePath + "'.");
				}
				return;
			}

			// Pass 9 / P9-07: an APK-internal entry stored uncompressed can be read
			// in place (APK offset reader) instead of being copied into RAM.
			string apkPath = AndroidContent.ResolveApkBundlePath(bundleToLoad);
			if (apkPath != null)
			{
				try
				{
					AssetBundle apkBundle = AssetBundle.LoadFromFile(apkPath);
					if (apkBundle != null)
					{
						if (preferApkShaders)
						{
							Debug.Log("[Android] Loaded common_game_shaders from APK (noCompress direct).");
						}
						bundleToLoad.SetAssetBundle(apkBundle);
						return;
					}
				}
				catch (Exception exception)
				{
					Debug.LogWarning("[Android] AssetBundle.LoadFromFile('" + apkPath + "') failed: " + exception.Message);
				}
			}

			if (preferApkShaders)
			{
				// D1-03 fallback: an older/dev APK without the embedded shader
				// bundle. Load the externally pushed copy instead of failing the
				// whole boot (the setup gate ensures it exists on distribution
				// installs, this keeps shader iteration working on dev APKs).
				string externalPath = AndroidContent.ResolveExternalBundleFilePath(bundleToLoad.Name, bundleToLoad.FilePath);
				if (externalPath != null)
				{
					Debug.LogWarning("[Android] common_game_shaders is not embedded in this APK; falling back to external '" + externalPath + "'.");
					AssetBundle externalBundle = AssetBundle.LoadFromFile(externalPath);
					if (externalBundle != null)
					{
						bundleToLoad.SetAssetBundle(externalBundle);
					}
					else
					{
						Debug.LogError("[Android] AssetBundle.LoadFromFile returned null for '" + externalPath + "'.");
					}
					return;
				}
			}

			Debug.LogError("[Android] Sync load of '" + bundleToLoad.Name + "' failed: the bundle is not a readable file (compressed APK entry). Queued async callers will still succeed via UnityWebRequest.");
		}

		public override IEnumerator LoadBundleASync(Bundle bundleToLoad)
		{
			// Untracked compatibility path (base-class helpers): slot -1 reports
			// progress through the legacy single-request field.
			yield return LoadBundleASyncInSlot(bundleToLoad, -1);
		}

		/// <summary>
		/// Loads one bundle and, when <paramref name="slot"/> is a real concurrency
		/// slot, publishes the in-flight native request so
		/// <see cref="ReleaseAndroidActiveSlots"/> can reclaim it if this coroutine
		/// is stopped. Slot 0 is also used for the shader-first load.
		/// </summary>
		private IEnumerator LoadBundleASyncInSlot(Bundle bundleToLoad, int slot)
		{
			bundleToLoad.InitializeLoad();
			if (slot >= 0)
			{
				androidActiveSlotBundle[slot] = bundleToLoad;
				androidActiveSlotCreateRequest[slot] = null;
				androidActiveSlotWebRequest[slot] = null;
				androidActiveSlotProgress[slot] = 0f;
			}

			// D1-03: while the APK-embedded shader bundle is authoritative,
			// ResolveBundleFilePath returns null for it so the APK path below is
			// tried FIRST; an older/dev APK without it falls back to the external
			// copy before the compressed-entry UWR fallback.
			bool preferApkShaders = AndroidContent.ShouldPreferApkShaders() && AndroidContent.IsShaderBundleName(bundleToLoad.Name);
			string filePath = AndroidContent.ResolveBundleFilePath(bundleToLoad);
			if (filePath != null)
			{
				yield return LoadBundleFromPlainFilePathAsync(bundleToLoad, slot, filePath);
				ClearAndroidActiveSlot(slot);
				yield break;
			}

			// Pass 9 / P9-07: the bundle is not a plain file — it lives inside the
			// APK. When the Gradle build stored the entry UNCOMPRESSED (see
			// AndroidManifestGameMode's aaptOptions.noCompress) Unity can stream it
			// straight from the APK with the offset reader (~1-2 MB working set)
			// instead of buffering the whole bundle through UnityWebRequest (the
			// 305 MB music bundle used to be copied into RAM).
			string apkPath = AndroidContent.ResolveApkBundlePath(bundleToLoad);
			if (apkPath != null)
			{
				SetAttemptSucceeded(slot, false);
				yield return LoadBundleFromApkPathAsync(bundleToLoad, slot, apkPath);
				if (GetAttemptSucceeded(slot))
				{
					if (preferApkShaders)
					{
						Debug.Log("[Android] Loaded common_game_shaders from APK (noCompress direct).");
					}
					ClearAndroidActiveSlot(slot);
					yield break;
				}
				if (preferApkShaders)
				{
					// D1-03 fallback: the APK does not embed common_game_shaders
					// (older/dev APK). Prefer the external copy over the generic
					// compressed-entry UWR path and log exactly once.
					string externalPath = AndroidContent.ResolveExternalBundleFilePath(bundleToLoad.Name, bundleToLoad.FilePath);
					if (externalPath != null)
					{
						Debug.LogWarning("[Android] common_game_shaders is not embedded in this APK; falling back to external '" + externalPath + "'.");
						SetAttemptSucceeded(slot, false);
						yield return LoadBundleFromPlainFilePathAsync(bundleToLoad, slot, externalPath);
						if (GetAttemptSucceeded(slot))
						{
							ClearAndroidActiveSlot(slot);
							yield break;
						}
					}
				}
				else if (!androidApkStreamingFallbackLogged)
				{
					androidApkStreamingFallbackLogged = true;
					Debug.LogWarning("[Android] AssetBundle.LoadFromFileAsync could not stream '" + apkPath + "' (APK entry compressed?). Falling back to UnityWebRequestAssetBundle, which buffers the bundle in RAM. Add the bundle name to aaptOptions.noCompress in the Gradle build to enable in-place streaming.");
				}
			}

			string uri = AndroidContent.ResolveBundleUri(bundleToLoad);
			UnityWebRequest request = UnityWebRequestAssetBundle.GetAssetBundle(uri);
			if (slot >= 0)
			{
				androidActiveSlotWebRequest[slot] = request;
			}
			UnityWebRequestAsyncOperation operation = request.SendWebRequest();
			if (operation == null)
			{
				Debug.LogError("[Android] UnityWebRequestAssetBundle.SendWebRequest returned no operation for '" + uri + "'.");
				if (slot >= 0)
				{
					androidActiveSlotWebRequest[slot] = null;
				}
				request.Dispose();
				bundleToLoad.ResetLoadState();
				ClearAndroidActiveSlot(slot);
				yield break;
			}
			while (!operation.isDone)
			{
				ReportAndroidRequestProgress(slot, operation.progress);
				yield return null;
			}
			ReportAndroidRequestProgress(slot, 1f);
			// Detach the tracking reference before disposing so a later
			// ResetLoading can never touch (or double-dispose) this request.
			if (slot >= 0)
			{
				androidActiveSlotWebRequest[slot] = null;
			}
			try
			{
				if (request.result == UnityWebRequest.Result.Success)
				{
					AssetBundle assetBundle = DownloadHandlerAssetBundle.GetContent(request);
					if (assetBundle != null)
					{
						bundleToLoad.SetAssetBundle(assetBundle);
					}
					else
					{
						Debug.LogError("[Android] AssetBundle content was null for '" + uri + "'.");
						bundleToLoad.ResetLoadState();
					}
				}
				else
				{
					Debug.LogError("[Android] AssetBundle download failed for '" + uri + "': " + request.error);
					bundleToLoad.ResetLoadState();
				}
			}
			finally
			{
				request.Dispose();
			}
			ClearAndroidActiveSlot(slot);
		}

		/// <summary>
		/// Loads a bundle from a plain filesystem path with
		/// <c>AssetBundle.LoadFromFileAsync</c>, publishing the in-flight request so
		/// <see cref="ReleaseAndroidActiveSlots"/> can reclaim it and reporting the
		/// outcome through <see cref="SetAttemptSucceeded"/> (coroutines cannot
		/// return values). Used by the normal dev-override path and by the D1-03
		/// external-shader fallback.
		/// </summary>
		private IEnumerator LoadBundleFromPlainFilePathAsync(Bundle bundleToLoad, int slot, string filePath)
		{
			AssetBundleCreateRequest createRequest = null;
			try
			{
				createRequest = AssetBundle.LoadFromFileAsync(filePath);
			}
			catch (Exception exception)
			{
				Debug.LogWarning("[Android] AssetBundle.LoadFromFileAsync('" + filePath + "') threw: " + exception.Message);
			}
			if (createRequest == null)
			{
				Debug.LogError("[Android] AssetBundle.LoadFromFileAsync returned no request for '" + filePath + "'.");
				bundleToLoad.ResetLoadState();
				SetAttemptSucceeded(slot, false);
				yield break;
			}
			if (slot >= 0)
			{
				androidActiveSlotCreateRequest[slot] = createRequest;
			}
			while (!createRequest.isDone)
			{
				ReportAndroidRequestProgress(slot, createRequest.progress);
				yield return null;
			}
			ReportAndroidRequestProgress(slot, 1f);
			// Detach before touching the result: from here on the request is
			// consumed synchronously (no yield), so a ResetLoading can no longer
			// observe it in flight.
			if (slot >= 0)
			{
				androidActiveSlotCreateRequest[slot] = null;
			}
			AssetBundle assetBundle = createRequest.assetBundle;
			if (assetBundle == null)
			{
				Debug.LogError("[Android] AssetBundle.LoadFromFileAsync returned null for '" + filePath + "'.");
				bundleToLoad.ResetLoadState();
				SetAttemptSucceeded(slot, false);
				yield break;
			}
			bundleToLoad.SetAssetBundle(assetBundle);
			SetAttemptSucceeded(slot, true);
		}

		/// <summary>
		/// Streams a bundle that lives INSIDE the APK through
		/// <c>AssetBundle.LoadFromFileAsync(jarPath)</c> — the APK offset reader, no
		/// full-copy buffer. Publishes the outcome through
		/// <see cref="SetAttemptSucceeded"/> because coroutines cannot return values;
		/// the caller then either keeps the bundle or falls through to the
		/// <c>UnityWebRequestAssetBundle</c> path.
		/// <para>
		/// A request that fails (compressed entry, ROM quirk) is not an error: it is
		/// the documented fallback trigger. The one-shot warning in the caller names
		/// the bundle and the fix.
		/// </para>
		/// </summary>
		private IEnumerator LoadBundleFromApkPathAsync(Bundle bundleToLoad, int slot, string apkPath)
		{
			AssetBundleCreateRequest createRequest = null;
			try
			{
				createRequest = AssetBundle.LoadFromFileAsync(apkPath);
			}
			catch (Exception exception)
			{
				Debug.LogWarning("[Android] AssetBundle.LoadFromFileAsync('" + apkPath + "') threw: " + exception.Message);
			}
			if (createRequest == null)
			{
				SetAttemptSucceeded(slot, false);
				yield break;
			}
			if (slot >= 0)
			{
				androidActiveSlotCreateRequest[slot] = createRequest;
			}
			while (!createRequest.isDone)
			{
				ReportAndroidRequestProgress(slot, createRequest.progress);
				yield return null;
			}
			ReportAndroidRequestProgress(slot, 1f);
			// Detach before touching the result: from here on the request is
			// consumed synchronously (no yield), exactly like the plain-file path.
			if (slot >= 0)
			{
				androidActiveSlotCreateRequest[slot] = null;
			}
			AssetBundle assetBundle = createRequest.assetBundle;
			if (assetBundle == null)
			{
				SetAttemptSucceeded(slot, false);
				yield break;
			}
			bundleToLoad.SetAssetBundle(assetBundle);
			SetAttemptSucceeded(slot, true);
		}

		/// <summary>
		/// Stores the outcome of an APK streaming attempt. Slot -1 is the untracked
		/// compatibility path (<see cref="LoadBundleASync"/>), which cannot overlap
		/// with itself.
		/// </summary>
		private void SetAttemptSucceeded(int slot, bool succeeded)
		{
			if (slot >= 0 && slot < MaxConcurrentBundleLoads)
			{
				androidSlotAttemptSucceeded[slot] = succeeded;
			}
			else
			{
				androidUntrackedAttemptSucceeded = succeeded;
			}
		}

		private bool GetAttemptSucceeded(int slot)
		{
			if (slot >= 0 && slot < MaxConcurrentBundleLoads)
			{
				return androidSlotAttemptSucceeded[slot];
			}
			return androidUntrackedAttemptSucceeded;
		}

		/// <summary>
		/// Stores per-request progress. Slots are summed into the total progress by
		/// <see cref="PublishAndroidBundleProgress"/>; slot -1 (untracked path)
		/// keeps using the legacy single-request field.
		/// </summary>
		private void ReportAndroidRequestProgress(int slot, float progress)
		{
			if (slot >= 0 && slot < MaxConcurrentBundleLoads)
			{
				androidActiveSlotProgress[slot] = progress;
			}
			else
			{
				androidLastRequestProgress = progress;
			}
		}

		private void ClearAndroidActiveSlot(int slot)
		{
			if (slot < 0 || slot >= MaxConcurrentBundleLoads)
			{
				return;
			}
			androidActiveSlotBundle[slot] = null;
			androidActiveSlotCreateRequest[slot] = null;
			androidActiveSlotWebRequest[slot] = null;
			androidActiveSlotProgress[slot] = 0f;
		}

		public override IEnumerator LoadAssetBundlesFromCollectionASync(AssetBundleCollection assetBundleCollection)
		{
			androidLoadingActive = true;
			androidBundlesLoaded = 0;
			androidBundlesTotal = 0;
			androidLastRequestProgress = 0f;
			androidBundleProgress = 0f;
			if (assetBundleCollection == null || assetBundleCollection.assetBundleNames == null || assetBundleCollection.assetBundleNames.Length == 0)
			{
				androidLastRequestProgress = 1f;
				androidBundleProgress = 1f;
				yield break;
			}

			// 1) Resolve the collection into a de-duplicated work list. A name can
			//    legally appear twice, and launching two concurrent loads for one
			//    bundle would double-read the file and race on Bundle.currentState.
			//    Bundles that are still resident (the diff-retained shared set from
			//    Assets.UnloadAssetBundleCollection, or anything nothing evicted
			//    yet) count as already-completed work so the progress bar reflects
			//    real I/O left. A bundle another live coroutine is already loading
			//    is waited out instead of being enqueued a second time.
			HashSet<string> seenNames = new HashSet<string>(System.StringComparer.Ordinal);
			List<Bundle> pendingBundles = new List<Bundle>(assetBundleCollection.assetBundleNames.Length);
			List<Bundle> loadingBundles = null;
			Bundle shaderBundle = null;
			int alreadyResident = 0;
			for (int i = 0; i < assetBundleCollection.assetBundleNames.Length; i++)
			{
				string bundleName = assetBundleCollection.assetBundleNames[i];
				if (string.IsNullOrEmpty(bundleName) || !seenNames.Add(bundleName))
				{
					continue;
				}
				Bundle bundle = FindAvailableBundle(bundleName);
				if (bundle == null)
				{
					continue;
				}
				if (bundle.IsLoaded)
				{
					alreadyResident++;
					continue;
				}
				if (bundle.IsLoading)
				{
					if (loadingBundles == null)
					{
						loadingBundles = new List<Bundle>(1);
					}
					loadingBundles.Add(bundle);
					continue;
				}
				if (bundleName == ShaderBundleName)
				{
					shaderBundle = bundle;
					continue;
				}
				pendingBundles.Add(bundle);
			}
			int loadingBundleCount = (loadingBundles != null) ? loadingBundles.Count : 0;
			androidBundlesTotal = alreadyResident + loadingBundleCount + pendingBundles.Count + ((shaderBundle != null) ? 1 : 0);
			androidBundlesLoaded = alreadyResident;
			PublishAndroidBundleProgress();

			if (alreadyResident > 0)
			{
				Debug.Log("[Android] bundles: '" + assetBundleCollection.assetBundleCollectionName + "' reuses " + alreadyResident + "/" + androidBundlesTotal + " resident bundles; " + pendingBundles.Count + " need a read, " + loadingBundleCount + " already loading.");
			}

			// 2) Wait out bundles another live coroutine is loading (never enqueue
			//    a duplicate). A failed concurrent load is counted as consumed, the
			//    same policy the worker loop uses for its own failures.
			if (loadingBundles != null)
			{
				for (int i = 0; i < loadingBundles.Count; i++)
				{
					Bundle loadingBundle = loadingBundles[i];
					while (loadingBundle.IsLoading)
					{
						PublishAndroidBundleProgress();
						yield return null;
					}
					androidBundlesLoaded++;
					PublishAndroidBundleProgress();
				}
			}

			// 3) Shaders first: every remaining bundle resolves its programmes
			//    through common_game_shaders, so overlapping it with the first
			//    wave would just make those three requests wait on it anyway.
			//    Slot 0 tracks the request so ResetLoading can reclaim it.
			if (shaderBundle != null)
			{
				yield return LoadBundleASyncInSlot(shaderBundle, 0);
				androidBundlesLoaded++;
				androidLastRequestProgress = 0f;
				PublishAndroidBundleProgress();
			}

			// 4) Overlap the remaining reads across MaxConcurrentBundleLoads
			//    slots. Each worker nests the slot-aware load coroutine, so the
			//    file-vs-URI decision, the InitializeLoad/SetAssetBundle state
			//    machine and the error handling stay in exactly one place.
			if (pendingBundles.Count > 0)
			{
				bool[] workerBusy = new bool[MaxConcurrentBundleLoads];
				int[] activeWorkers = new int[1];
				int[] workersFinished = new int[1];
				int nextPending = 0;
				// Bounded by construction: every launched worker decrements
				// activeWorkers in its finally block, so the loop can never spin on
				// a worker that silently died.
				while (nextPending < pendingBundles.Count || activeWorkers[0] > 0)
				{
					for (int slot = 0; slot < MaxConcurrentBundleLoads; slot++)
					{
						if (workerBusy[slot] || nextPending >= pendingBundles.Count)
						{
							continue;
						}
						workerBusy[slot] = true;
						activeWorkers[0]++;
						androidBundleWorkers[slot] = StartCoroutine(LoadBundleWorker(pendingBundles[nextPending], slot, workerBusy, activeWorkers, workersFinished));
						nextPending++;
					}
					androidBundlesLoaded = alreadyResident + loadingBundleCount + ((shaderBundle != null) ? 1 : 0) + workersFinished[0];
					PublishAndroidBundleProgress();
					yield return null;
				}
				for (int slot = 0; slot < MaxConcurrentBundleLoads; slot++)
				{
					androidBundleWorkers[slot] = null;
				}
			}

			androidBundlesLoaded = androidBundlesTotal;
			androidLastRequestProgress = 1f;
			androidBundleProgress = 1f;
		}

		/// <summary>
		/// One concurrency slot of <see cref="LoadAssetBundlesFromCollectionASync"/>:
		/// runs the slot-aware bundle load to completion, then frees its slot and
		/// reports completion. Unity runs every coroutine on the main thread, so the
		/// <paramref name="workerBusy"/> / <paramref name="activeWorkers"/> /
		/// <paramref name="workersFinished"/> handshake needs no locking.
		/// <para>
		/// The bookkeeping sits in a <c>finally</c> so it also runs across a normal
		/// completion or an exception inside the load — the scheduler then still
		/// drains instead of waiting on a worker that no longer exists. Native
		/// requests of a worker stopped by <see cref="ResetLoading"/> are reclaimed
		/// by <see cref="ReleaseAndroidActiveSlots"/>, because Unity does not run
		/// <c>finally</c> blocks on <c>StopCoroutine</c>.
		/// </para>
		/// </summary>
		private IEnumerator LoadBundleWorker(Bundle bundle, int slot, bool[] workerBusy, int[] activeWorkers, int[] workersFinished)
		{
			try
			{
				yield return LoadBundleASyncInSlot(bundle, slot);
			}
			finally
			{
				androidBundleWorkers[slot] = null;
				workerBusy[slot] = false;
				activeWorkers[0]--;
				workersFinished[0]++;
			}
		}

		/// <summary>
		/// Publishes the bundle-phase loading fraction. With several requests in
		/// flight the aggregate can tick backwards (a fast bundle finishing frees
		/// its slot for a slow one), so the reported value is clamped to only ever
		/// advance — a monotonic loading bar is what the loading screen's progress
		/// text and the scene-setup instruction timing both assume. In-flight
		/// progress comes straight from the per-slot array (no per-bundle closure
		/// delegate allocation).
		/// </summary>
		private void PublishAndroidBundleProgress()
		{
			float fraction;
			if (androidBundlesTotal <= 0)
			{
				fraction = 1f;
			}
			else
			{
				float inFlightProgress = androidLastRequestProgress;
				for (int slot = 0; slot < MaxConcurrentBundleLoads; slot++)
				{
					if (androidActiveSlotBundle[slot] != null)
					{
						inFlightProgress += Mathf.Clamp01(androidActiveSlotProgress[slot]);
					}
				}
				fraction = Mathf.Clamp01(((float)androidBundlesLoaded + inFlightProgress) / (float)androidBundlesTotal);
			}
			if (fraction > androidBundleProgress)
			{
				androidBundleProgress = fraction;
			}
		}

		public override IEnumerator LoadAssetLoadersForSceneASync(string sceneName)
		{
			AssetsToLoadData assetsToLoadData = GetAssetsToLoadDataForScene(sceneName);
			List<ISceneAssetLoader> loaders = RetrieveAllAssetLoaders();
			androidLoadersTotal = loaders.Count;
			for (int i = 0; i < loaders.Count; i++)
			{
				androidLoadersLoaded = i;
				yield return loaders[i].LoadAssetsASync(assetsToLoadData);
			}
			androidLoadersLoaded = androidLoadersTotal;
		}

		public override float GetLoadingProgress()
		{
			if (!androidLoadingActive)
			{
				return 0f;
			}
			float bundleProgress = androidBundlesTotal == 0
				? 1f
				: Mathf.Clamp01(androidBundleProgress);
			float loaderProgress = androidLoadersTotal == 0
				? 1f
				: Mathf.Clamp01((float)androidLoadersLoaded / androidLoadersTotal);
			return bundleProgress * 0.5f + loaderProgress * 0.5f;
		}
	}
}
