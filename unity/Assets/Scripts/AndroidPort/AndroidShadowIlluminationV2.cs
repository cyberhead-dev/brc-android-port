using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Shadow &amp; Dynamic Illumination V2 runtime controller for the Android
	/// player (APK-only; no AssetBundle or shader edits).
	///
	/// <para>Owns the shared inputs consumed by the V2 gameplay/world shadow
	/// collectors:</para>
	/// <list type="bullet">
	/// <item>A Vulkan-safe 1x1 depth-comparison fallback shadowmap bound to
	/// <c>_BRC_RawShadowMap</c> whenever no stage sun is attached (so the shader
	/// never samples an unbound or stale shadowmap).</item>
	/// <item>A reusable <see cref="CommandBuffer"/> attached to the stage
	/// directional (<c>Sun_*</c>) light at
	/// <see cref="LightEvent.AfterShadowMap"/> that exposes the active
	/// directional shadowmap as a globally bound comparison shadowmap.</item>
	/// <item>Coordinated caster-side shadow bias / normal-bias setup
	/// (<see cref="LightShadows.Hard"/> -&gt; <see cref="LightShadows.Soft"/>,
	/// lean outdoor biases, gentle Hideout normal bias); receiver-side
	/// depth-normal offset lives in the rebuilt shadow collector shader.</item>
	/// <item>Quality-driven global uniforms
	/// (<c>_BRC_RawShadowMap_TexelSize</c>, <c>_BRC_ShadowV2Params</c>,
	/// <c>_BRC_CharIllumParams</c>, <c>_BRC_WorldShadowFadeParams</c>,
	/// <c>_BRC_SunDir</c>) refreshed
	/// on init, scene load and
	/// <see cref="NotifyQualitySettingsChanged"/>.</item>
	/// <item>A zero-GC 15 Hz player sun/occlusion probe feeding
	/// <c>_BRC_PlayerSunProbe</c> (3-point visibility toward the sun + 1 upward
	/// enclosure ray, smoothed every frame).</item>
	/// </list>
	///
	/// The public API is also compiled on desktop/Editor as safe no-ops so
	/// shared callers (<see cref="AndroidLifecycle"/>,
	/// <c>VideoSettingsManager</c>) compile everywhere. All runtime work is
	/// strictly under <c>UNITY_ANDROID &amp;&amp; !UNITY_EDITOR</c>.
	/// </summary>
	[DisallowMultipleComponent]
	public sealed class AndroidShadowIlluminationV2 : MonoBehaviour
	{
		private const string HostGameObjectName = "AndroidShadowIlluminationV2";

		/// <summary>
		/// Creates the persistent singleton controller once. Safe to call
		/// repeatedly; a no-op outside the Android player.
		/// </summary>
		public static void Install()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (instance != null)
			{
				return;
			}
			GameObject host = new GameObject(HostGameObjectName);
			DontDestroyOnLoad(host);
			host.AddComponent<AndroidShadowIlluminationV2>();
#endif
		}

		/// <summary>
		/// Re-reads the active <see cref="QualitySettings"/> (preset / Custom)
		/// and immediately updates every V2 shader uniform, the shadowmap texel
		/// size, the coordinated sun bias setup and the legacy
		/// <c>shadowFadeDistance</c> global — no stage reload needed.
		/// </summary>
		public static void NotifyQualitySettingsChanged()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (instance == null)
			{
				Install();
			}
			if (instance != null)
			{
				instance.HandleQualitySettingsChanged();
			}
#endif
		}

		/// <summary>
		/// Finds the stage directional shadow-casting sun in
		/// <paramref name="scene"/> and hands it to
		/// <see cref="ConfigureDirectionalLight"/>; detaches the capture buffer
		/// when the scene has no sun (e.g. menus/intro).
		/// </summary>
		public static void ConfigureSceneLight(Scene scene)
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (instance == null)
			{
				Install();
			}
			if (instance != null)
			{
				instance.ConfigureSceneLightInternal(scene);
			}
#endif
		}

		/// <summary>
		/// Applies the V2 caster-side shadow setup to <paramref name="light"/>
		/// and attaches the reusable <c>AfterShadowMap</c> command buffer to it.
		/// </summary>
		public static void ConfigureDirectionalLight(Light light, string sceneName)
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (light == null)
			{
				return;
			}
			if (instance == null)
			{
				Install();
			}
			if (instance != null)
			{
				instance.ConfigureLightInternal(light, sceneName, true);
			}
#endif
		}

#if UNITY_ANDROID && !UNITY_EDITOR
		private const string FallbackShadowMapName = "BRC_ShadowV2_FallbackShadowMap";
		private const string CaptureCommandBufferName = "BRC_ShadowV2_AfterShadowMap";

		/// <summary>Caster-side depth bias: lean, identical for all 8 stages.</summary>
		private const float OutdoorShadowBias = 0.045f;
		private const float HideoutShadowBias = 0.035f;

		/// <summary>
		/// Caster-side normal bias. Outdoor stages use 0.0 (zero split-normal
		/// tearing / zero floating feet-skateboards); Hideout keeps a gentle
		/// 0.08 margin for its curved indoor couch without peter-panning.
		/// </summary>
		private const float OutdoorShadowNormalBias = 0.0f;
		private const float HideoutShadowNormalBias = 0.08f;

		/// <summary>Scales the receiver-side depth-derived normal offset by the active cascade world texel size.</summary>
		private const float ReceiverNormalBiasScale = 1.35f;

		/// <summary>Metres pushed toward the sun along L so characters never self-shadow face/jacket/limbs.</summary>
		private const float CharSelfShadowOffset = 0.52f;

		/// <summary>World-architecture layers used by the player sun/overhead probe (Default, NonStableSurface, Grinding, Wallrun, Junk, VertSurface).</summary>
		private const int WorldArchitectureMask = (1 << 0) | (1 << 10) | (1 << 11) | (1 << 13) | (1 << 21) | (1 << 23);

		private const float SunProbeMaxDistance = 80f;
		private const float OverheadProbeDistance = 25f;
		private const float ProbeSampleInterval = 1f / 15f;
		private const float ProbeSmoothingRate = 10f;
		private const float FeetProbeHeight = 0.35f;
		private const float ChestProbeHeight = 1.05f;
		private const float HeadProbeHeight = 1.65f;
		private const float OverheadProbeStartHeight = 1.2f;

		private static readonly int PropRawShadowMap = Shader.PropertyToID("_BRC_RawShadowMap");
		private static readonly int PropRawShadowMapTexelSize = Shader.PropertyToID("_BRC_RawShadowMap_TexelSize");
		private static readonly int PropShadowV2Params = Shader.PropertyToID("_BRC_ShadowV2Params");
		private static readonly int PropCharIllumParams = Shader.PropertyToID("_BRC_CharIllumParams");
		private static readonly int PropWorldShadowFadeParams = Shader.PropertyToID("_BRC_WorldShadowFadeParams");
		private static readonly int PropPlayerSunProbe = Shader.PropertyToID("_BRC_PlayerSunProbe");
		private static readonly int PropShadowFadeDistance = Shader.PropertyToID("shadowFadeDistance");
		private static readonly int PropSunDir = Shader.PropertyToID("_BRC_SunDir");

		/// <summary>Reusable scene/light buffers for the per-scene sun search (main-thread, never nested).</summary>
		private static readonly List<GameObject> SceneRootBuffer = new List<GameObject>(64);
		private static readonly List<Light> LightSearchBuffer = new List<Light>(16);

		/// <summary>Single-slot hit buffer for Physics.RaycastNonAlloc — no per-probe allocations.</summary>
		private static readonly RaycastHit[] ProbeHitBuffer = new RaycastHit[1];

		private static AndroidShadowIlluminationV2 instance;

		private RenderTexture fallbackShadowMap;
		private bool rawShadowAvailable;
		private CommandBuffer captureCmd;
		private bool commandBufferAttached;
		private Light attachedLight;
		private string attachedSceneName = "runtime";

		private float probeSampleTimer;
		private bool probeHasSample;
		private float sunVisibilityCurrent;
		private float sunVisibilityTarget;
		private float overheadCurrent = 1f;
		private float overheadTarget = 1f;
		private Vector4 lastProbeVector = new Vector4(0f, 1f, 0f, 0f);
		private Vector4 lastSunDirVector = new Vector4(0f, 1f, 0f, 0f);

		private void Awake()
		{
			if (instance != null && instance != this)
			{
				Destroy(gameObject);
				return;
			}
			instance = this;
			DontDestroyOnLoad(gameObject);
			CreateFallbackShadowMap();
			CreateCaptureCommandBuffer();
			Subscribe();
			PushGlobalUniforms();
			ResetPlayerProbe();
		}

		private void OnDestroy()
		{
			Unsubscribe();
			DetachAttachedLight();
			if (captureCmd != null)
			{
				captureCmd.Release();
				captureCmd = null;
			}
			if (fallbackShadowMap != null)
			{
				fallbackShadowMap.Release();
				Destroy(fallbackShadowMap);
				fallbackShadowMap = null;
			}
			rawShadowAvailable = false;
			if (instance == this)
			{
				instance = null;
			}
		}

		private void Subscribe()
		{
			SceneManager.sceneLoaded -= OnSceneLoaded;
			SceneManager.sceneUnloaded -= OnSceneUnloaded;
			StageManager.OnStageInitialized -= OnStageInitialized;
			SceneManager.sceneLoaded += OnSceneLoaded;
			SceneManager.sceneUnloaded += OnSceneUnloaded;
			StageManager.OnStageInitialized += OnStageInitialized;
		}

		private void Unsubscribe()
		{
			SceneManager.sceneLoaded -= OnSceneLoaded;
			SceneManager.sceneUnloaded -= OnSceneUnloaded;
			StageManager.OnStageInitialized -= OnStageInitialized;
		}

		private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			ResetPlayerProbe();
			ConfigureSceneLightInternal(scene);
		}

		private void OnSceneUnloaded(Scene scene)
		{
			ResetPlayerProbe();
			if (attachedLight == null || attachedLight.gameObject.scene == scene)
			{
				DetachAttachedLight();
				PushGlobalUniforms();
			}
		}

		private void OnStageInitialized()
		{
			WorldHandler worldHandler = WorldHandler.instance;
			Scene scene = (worldHandler != null) ? worldHandler.gameObject.scene : SceneManager.GetActiveScene();
			ConfigureSceneLightInternal(scene);
		}

		/// <summary>
		/// Creates the 1x1 depth-comparison fallback shadowmap. Unity 2021.3
		/// exposes <see cref="ShadowSamplingMode"/> on
		/// <see cref="RenderTextureDescriptor"/> rather than directly on
		/// <see cref="RenderTexture"/>, so the descriptor is configured before
		/// the texture is constructed. Wrapped in try/catch: any failure leaves
		/// <see cref="rawShadowAvailable"/> false and the shader branch disabled.
		/// </summary>
		private void CreateFallbackShadowMap()
		{
			rawShadowAvailable = false;
			if (!SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.Shadowmap))
			{
				Debug.Log("[Android] shadow-v2: RenderTextureFormat.Shadowmap unsupported; raw shadowmap path disabled.");
				return;
			}
			try
			{
				RenderTextureDescriptor descriptor = new RenderTextureDescriptor(1, 1, RenderTextureFormat.Shadowmap, 16);
				descriptor.shadowSamplingMode = ShadowSamplingMode.CompareDepths;
				descriptor.msaaSamples = 1;
				fallbackShadowMap = new RenderTexture(descriptor);
				fallbackShadowMap.name = FallbackShadowMapName;
				fallbackShadowMap.filterMode = FilterMode.Bilinear;
				fallbackShadowMap.wrapMode = TextureWrapMode.Clamp;
				if (fallbackShadowMap.Create())
				{
					rawShadowAvailable = true;
					Shader.SetGlobalTexture(PropRawShadowMap, fallbackShadowMap);
				}
				else
				{
					Destroy(fallbackShadowMap);
					fallbackShadowMap = null;
					Debug.LogWarning("[Android] shadow-v2: fallback shadowmap Create() failed; raw shadowmap path disabled.");
				}
			}
			catch (Exception exception)
			{
				rawShadowAvailable = false;
				if (fallbackShadowMap != null)
				{
					Destroy(fallbackShadowMap);
					fallbackShadowMap = null;
				}
				Debug.LogWarning("[Android] shadow-v2: fallback shadowmap creation failed: " + exception.Message);
			}
		}

		private void CreateCaptureCommandBuffer()
		{
			try
			{
				captureCmd = new CommandBuffer();
				captureCmd.name = CaptureCommandBufferName;
				captureCmd.SetShadowSamplingMode(BuiltinRenderTextureType.CurrentActive, ShadowSamplingMode.CompareDepths);
				captureCmd.SetGlobalTexture(PropRawShadowMap, BuiltinRenderTextureType.CurrentActive);
			}
			catch (Exception exception)
			{
				captureCmd = null;
				Debug.LogWarning("[Android] shadow-v2: capture CommandBuffer creation failed: " + exception.Message);
			}
		}

		private void ConfigureSceneLightInternal(Scene scene)
		{
			if (!scene.IsValid() || !scene.isLoaded)
			{
				return;
			}
			Light sun = null;
			Light fallback = null;
			SceneRootBuffer.Clear();
			scene.GetRootGameObjects(SceneRootBuffer);
			for (int r = 0; r < SceneRootBuffer.Count; r++)
			{
				GameObject root = SceneRootBuffer[r];
				if (root == null)
				{
					continue;
				}
				LightSearchBuffer.Clear();
				root.GetComponentsInChildren(true, LightSearchBuffer);
				for (int i = 0; i < LightSearchBuffer.Count; i++)
				{
					Light light = LightSearchBuffer[i];
					if (light == null || light.type != LightType.Directional || light.shadows == LightShadows.None || !light.isActiveAndEnabled)
					{
						continue;
					}
					if (light.name.StartsWith("Sun_", StringComparison.OrdinalIgnoreCase))
					{
						sun = light;
						break;
					}
					if (fallback == null)
					{
						fallback = light;
					}
				}
				LightSearchBuffer.Clear();
				if (sun != null)
				{
					break;
				}
			}
			SceneRootBuffer.Clear();

			Light target = (sun != null) ? sun : fallback;
			if (target != null)
			{
				ConfigureLightInternal(target, scene.name, false);
			}
			else
			{
				// BRC loads scenes additively: a UI/menu scene with no sun may
				// finish loading while the previous stage scene (and its sun) is
				// still alive. Keep that sun until its own sceneUnloaded fires;
				// only detach when there is no live attached light at all.
				if (attachedLight == null || !attachedLight.gameObject.scene.IsValid() || !attachedLight.gameObject.scene.isLoaded)
				{
					DetachAttachedLight();
				}
				PushGlobalUniforms();
			}
		}

		private void ConfigureLightInternal(Light light, string sceneName, bool forceLog)
		{
			if (light == null)
			{
				return;
			}
			string resolvedSceneName = string.IsNullOrEmpty(sceneName) ? "runtime" : sceneName;
			bool isHideout = string.Equals(resolvedSceneName, "hideout", StringComparison.OrdinalIgnoreCase);
			float targetBias = isHideout ? HideoutShadowBias : OutdoorShadowBias;
			float targetNormalBias = isHideout ? HideoutShadowNormalBias : OutdoorShadowNormalBias;

			LightShadows previousShadows = light.shadows;
			float previousBias = light.shadowBias;
			float previousNormalBias = light.shadowNormalBias;
			bool changed = false;
			if (light.shadows == LightShadows.Hard)
			{
				light.shadows = LightShadows.Soft;
				changed = true;
			}
			if (light.shadowBias != targetBias)
			{
				light.shadowBias = targetBias;
				changed = true;
			}
			if (light.shadowNormalBias != targetNormalBias)
			{
				light.shadowNormalBias = targetNormalBias;
				changed = true;
			}

			bool attachChanged = false;
			if (attachedLight != light)
			{
				DetachAttachedLight();
				AttachToLight(light);
				attachChanged = true;
			}
			else if (!commandBufferAttached && captureCmd != null)
			{
				AttachToLight(light);
				attachChanged = true;
			}
			attachedSceneName = resolvedSceneName;

			PushGlobalUniforms();

			if (forceLog || changed || attachChanged)
			{
				Debug.Log($"[Android] shadow-v2: scene={resolvedSceneName} light={light.name} shadows {previousShadows} -> {light.shadows}, shadowBias {previousBias:0.###} -> {light.shadowBias:0.###}, shadowNormalBias {previousNormalBias:0.###} -> {light.shadowNormalBias:0.###}, attached={commandBufferAttached}, raw={IsRawShadowActive()}, quality={QualitySettings.GetQualityLevel()}, res={GetShadowMapResolution():0}, cascades={QualitySettings.shadowCascades}, dist={QualitySettings.shadowDistance:0}, pcf={GetPcfMode():0}, contact={GetContactShadowStrength():0.00}");
			}
		}

		private void AttachToLight(Light light)
		{
			attachedLight = light;
			commandBufferAttached = false;
			if (light == null || captureCmd == null)
			{
				return;
			}
			try
			{
				light.AddCommandBuffer(LightEvent.AfterShadowMap, captureCmd, ShadowMapPass.Directional);
				commandBufferAttached = true;
			}
			catch (Exception exception)
			{
				attachedLight = null;
				commandBufferAttached = false;
				Debug.LogWarning("[Android] shadow-v2: AddCommandBuffer failed on '" + light.name + "': " + exception.Message);
			}
		}

		private void DetachAttachedLight()
		{
			if (attachedLight != null && captureCmd != null && commandBufferAttached)
			{
				try
				{
					attachedLight.RemoveCommandBuffer(LightEvent.AfterShadowMap, captureCmd);
				}
				catch (Exception exception)
				{
					Debug.LogWarning("[Android] shadow-v2: RemoveCommandBuffer failed: " + exception.Message);
				}
			}
			attachedLight = null;
			commandBufferAttached = false;
			if (rawShadowAvailable && fallbackShadowMap != null)
			{
				Shader.SetGlobalTexture(PropRawShadowMap, fallbackShadowMap);
			}
		}

		private void HandleQualitySettingsChanged()
		{
			if (attachedLight != null)
			{
				ConfigureLightInternal(attachedLight, attachedSceneName, true);
				return;
			}
			PushGlobalUniforms();
			Scene activeScene = SceneManager.GetActiveScene();
			if (activeScene.IsValid() && activeScene.isLoaded)
			{
				ConfigureSceneLightInternal(activeScene);
			}
		}

		private void PushSunDirection(bool force)
		{
			Vector4 v;
			if (attachedLight != null && attachedLight.isActiveAndEnabled)
			{
				Vector3 dir = -attachedLight.transform.forward;
				float sq = dir.sqrMagnitude;
				if (sq > 1e-6f)
				{
					dir /= Mathf.Sqrt(sq);
				}
				else
				{
					dir = Vector3.up;
				}
				v = new Vector4(dir.x, dir.y, dir.z, 1f);
			}
			else
			{
				v = new Vector4(0f, 1f, 0f, 0f);
			}
			if (force || v != lastSunDirVector)
			{
				lastSunDirVector = v;
				Shader.SetGlobalVector(PropSunDir, v);
			}
		}

		private void PushGlobalUniforms()
		{
			float resolution = GetShadowMapResolution();
			float inverseResolution = 1f / resolution;
			Shader.SetGlobalVector(PropRawShadowMapTexelSize, new Vector4(inverseResolution, inverseResolution, resolution, resolution));

			int level = QualitySettings.GetQualityLevel();
			float contactShadowStrength = GetContactShadowStrength();
			float pcfMode = GetPcfMode();
			bool rawActive = IsRawShadowActive();
			Shader.SetGlobalVector(PropShadowV2Params, new Vector4(contactShadowStrength, ReceiverNormalBiasScale, pcfMode, rawActive ? 1f : 0f));

			Shader.SetGlobalVector(PropCharIllumParams, new Vector4(GetCharShadowStrength(), CharSelfShadowOffset, GetCharRimStrength(), GetHemiBounceStrength()));

			// Track A / A1 (2026-12-16): tighter contact-shadow reach (16 m Ultra,
			// 13 m High; was 22 m / 16 m) so the 4-step march only runs on the
			// near-field pixels where contact occlusion is actually readable.
			float contactFadeEnd = (level == 0) ? 16f : ((level == 1) ? 13f : 0f);
			Shader.SetGlobalVector(PropWorldShadowFadeParams, new Vector4(QualitySettings.shadowDistance, contactFadeEnd, QualitySettings.shadowCascades, level));

			// Keep the legacy AmbientManager shadow fade global coherent with a
			// runtime quality change (AmbientManager only re-pushes on its own colour
			// updates; switching preset/shadowDistance in Options must take effect now).
			Shader.SetGlobalFloat(PropShadowFadeDistance, QualitySettings.shadowDistance - 5f);
			PushSunDirection(true);
		}

		private bool IsRawShadowActive()
		{
			return attachedLight != null
				&& attachedLight.isActiveAndEnabled
				&& QualitySettings.shadows != ShadowQuality.Disable
				&& fallbackShadowMap != null;
		}

		private static float GetShadowMapResolution()
		{
			switch (QualitySettings.shadowResolution)
			{
				case ShadowResolution.VeryHigh:
					return 4096f;
				case ShadowResolution.High:
					return 2048f;
				case ShadowResolution.Medium:
					return 1024f;
				case ShadowResolution.Low:
					return 512f;
				default:
					return 1024f;
			}
		}

		private static float GetContactShadowStrength()
		{
			if (QualitySettings.shadows == ShadowQuality.Disable)
			{
				return 0f;
			}
			int level = QualitySettings.GetQualityLevel();
			if (level == 0)
			{
				return 0.80f;
			}
			if (level == 1)
			{
				return 0.60f;
			}
			return 0f;
		}

		private static float GetPcfMode()
		{
			int level = QualitySettings.GetQualityLevel();
			if (level == 0)
			{
				return 2f;
			}
			if (level == 3)
			{
				return 0f;
			}
			return 1f;
		}

		private static float GetCharShadowStrength()
		{
			if (QualitySettings.shadows == ShadowQuality.Disable)
			{
				return 0f;
			}
			int level = QualitySettings.GetQualityLevel();
			if (level == 0 || level == 1)
			{
				return 0.78f;
			}
			if (level == 3)
			{
				return 0.55f;
			}
			return 0.70f;
		}

		private static float GetCharRimStrength()
		{
			int level = QualitySettings.GetQualityLevel();
			if (level == 0 || level == 1)
			{
				return 0.36f;
			}
			if (level == 3)
			{
				return 0.18f;
			}
			return 0.28f;
		}

		private static float GetHemiBounceStrength()
		{
			int level = QualitySettings.GetQualityLevel();
			if (level == 0 || level == 1)
			{
				return 0.14f;
			}
			if (level == 3)
			{
				return 0.06f;
			}
			return 0.10f;
		}

		private void Update()
		{
			PushSunDirection(false);
			UpdatePlayerSunProbe();
		}

		private void UpdatePlayerSunProbe()
		{
			float dt = Time.unscaledDeltaTime;
			if (dt > 0.1f)
			{
				dt = 0.1f;
			}

			Light sun = attachedLight;
			Player player = null;
			WorldHandler worldHandler = WorldHandler.instance;
			if (worldHandler != null)
			{
				player = worldHandler.GetCurrentPlayer();
			}
			bool valid = player != null && player.isActiveAndEnabled && sun != null && sun.isActiveAndEnabled;
			if (valid)
			{
				if (!probeHasSample)
				{
					probeSampleTimer = ProbeSampleInterval;
					SamplePlayerProbe(player.transform.position, sun);
					sunVisibilityCurrent = sunVisibilityTarget;
					overheadCurrent = overheadTarget;
					probeHasSample = true;
				}
				else
				{
					probeSampleTimer -= dt;
					if (probeSampleTimer <= 0f)
					{
						probeSampleTimer = ProbeSampleInterval;
						SamplePlayerProbe(player.transform.position, sun);
					}
					float blend = 1f - Mathf.Exp(-ProbeSmoothingRate * dt);
					sunVisibilityCurrent = Mathf.Lerp(sunVisibilityCurrent, sunVisibilityTarget, blend);
					overheadCurrent = Mathf.Lerp(overheadCurrent, overheadTarget, blend);
				}
			}
			else
			{
				probeSampleTimer = 0f;
				probeHasSample = false;
				sunVisibilityCurrent = 0f;
				sunVisibilityTarget = 0f;
				overheadCurrent = 1f;
				overheadTarget = 1f;
			}

			Vector4 probe = new Vector4(sunVisibilityCurrent, overheadCurrent, (valid && probeHasSample) ? 1f : 0f, 0f);
			if (probe != lastProbeVector)
			{
				lastProbeVector = probe;
				Shader.SetGlobalVector(PropPlayerSunProbe, probe);
			}
		}

		private void SamplePlayerProbe(Vector3 playerPosition, Light sun)
		{
			Vector3 sunDirection = -sun.transform.forward;
			float sunDirectionLengthSquared = sunDirection.sqrMagnitude;
			if (sunDirectionLengthSquared > 1e-6f)
			{
				sunDirection /= Mathf.Sqrt(sunDirectionLengthSquared);
			}
			else
			{
				sunDirection = Vector3.up;
			}

			int visiblePoints = 0;
			if (!IsArchitectureBlocked(playerPosition + Vector3.up * FeetProbeHeight, sunDirection))
			{
				visiblePoints++;
			}
			if (!IsArchitectureBlocked(playerPosition + Vector3.up * ChestProbeHeight, sunDirection))
			{
				visiblePoints++;
			}
			if (!IsArchitectureBlocked(playerPosition + Vector3.up * HeadProbeHeight, sunDirection))
			{
				visiblePoints++;
			}
			sunVisibilityTarget = visiblePoints * (1f / 3f);

			bool overheadBlocked = Physics.RaycastNonAlloc(
				playerPosition + Vector3.up * OverheadProbeStartHeight,
				Vector3.up,
				ProbeHitBuffer,
				OverheadProbeDistance,
				WorldArchitectureMask,
				QueryTriggerInteraction.Ignore) > 0;
			overheadTarget = overheadBlocked ? 0f : 1f;
		}

		private static bool IsArchitectureBlocked(Vector3 origin, Vector3 direction)
		{
			return Physics.RaycastNonAlloc(origin, direction, ProbeHitBuffer, SunProbeMaxDistance, WorldArchitectureMask, QueryTriggerInteraction.Ignore) > 0;
		}

		private void ResetPlayerProbe()
		{
			probeSampleTimer = 0f;
			probeHasSample = false;
			sunVisibilityCurrent = 0f;
			sunVisibilityTarget = 0f;
			overheadCurrent = 1f;
			overheadTarget = 1f;
			lastProbeVector = new Vector4(0f, 1f, 0f, 0f);
			Shader.SetGlobalVector(PropPlayerSunProbe, lastProbeVector);
		}
#endif
	}
}
