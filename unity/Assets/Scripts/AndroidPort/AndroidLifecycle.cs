using System;
using System.Collections.Generic;
using System.Text;
using ch.sycoforge.Decal;
using UnityEngine;
using UnityEngine.Playables;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Applies Android app-level settings and owns the boot-time content gate.
	/// Attach once (created by <see cref="Bootstrap"/> on Android); survives scene
	/// loads so pause/focus handling stays alive for the whole session.
	///
	/// Runs its <see cref="LateUpdate"/> edge pump last (order 1000): gameplay
	/// (<c>Player</c> via <c>Core.OnUpdate/OnFixedUpdate</c>,
	/// <c>UIManager.Update</c>) and every <c>LateUpdate</c> consumer
	/// (<c>Core.OnLateUpdate</c> fans out to <c>Player.LateUpdatePlayer</c>,
	/// cameras, audio) all poll first, so a touch edge injected any time during
	/// <c>Update</c> is never cleared before it is read.
	/// </summary>
	[DefaultExecutionOrder(1000)]
	public class AndroidLifecycle : MonoBehaviour
	{
		/// <summary>
		/// Landscape gamepad-first presentation: sensor-landscape rotation, screen
		/// kept awake during play, no exclusive-fullscreen cursor semantics.
		/// Idempotent; safe to call from <see cref="Bootstrap"/> and from tests.
		/// </summary>
		public static void ApplyAndroidAppSettings()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			Screen.sleepTimeout = SleepTimeout.NeverSleep;
			Screen.autorotateToPortrait = false;
			Screen.autorotateToPortraitUpsideDown = false;
			Screen.autorotateToLandscapeLeft = true;
			Screen.autorotateToLandscapeRight = true;
			Screen.orientation = ScreenOrientation.AutoRotation;
			// Sane mobile baseline until the save-driven VideoSettingsManager runs:
			// vsync on (panel-paced present) — ApplyVSync may overwrite this later
			// from user settings, which is fine.
			QualitySettings.vSyncCount = 1;
			// NOTE (2026-12-07 v2 playtest fix): the boot path used to re-assert
			// a Medium-shaped shadow preset here (All / High / 2 cascades /
			// 25 m). QualitySettings.shadow* are GLOBAL, level-independent
			// properties, so those writes MUTATED the active quality level in
			// memory: a user who picked Ultra (level 0) at boot had Ultra's
			// true res=VeryHigh (4096) / cascades=4 / dist=50 silently
			// rewritten to res=High / 2 / 25 before VideoSettingsManager ran.
			// The Medium baseline is now owned by data and save defaults only:
			// QualitySettings.asset m_PerPlatformDefaultQuality[Android] = 2
			// (Medium, which ships All / High / 2 / 25) and VideoSettings.cs
			// defaults new/reset Android profiles to qualityPreset = 2. Ultra
			// and High therefore keep the values their own tier authored.
			// Android async upload target from docs/RP6_OPTIMIZATION_PLAN.md
			// Phase 4: 16 MB ring buffer, 2 ms per frame, persistent buffer.
			// All QualitySettings tiers (incl. Medium, the Android default)
			// already carry exactly these values in QualitySettings.asset; this
			// re-assert makes the Android boot path own the target so a future
			// tier edit or a pre-login QualitySettings.SetQualityLevel call can
			// never drift the loader. Desktop presets are untouched (whole
			// method is UNITY_ANDROID-only).
			QualitySettings.asyncUploadBufferSize = 16;
			QualitySettings.asyncUploadTimeSlice = 2;
			QualitySettings.asyncUploadPersistentBuffer = true;
			// Latency bound (Track 2 / T2.3): this project's QualitySettings.asset
			// carries no maxQueuedFrames entry, so the present queue depth is
			// whatever the player default happens to be. Pinning it to 2 bounds the
			// CPU -> GPU lead (every extra queued frame is one more frame of
			// input-to-photon latency: 8.3 ms at 120 Hz, 16.7 ms at 60 Hz) while
			// still absorbing a single hitched frame without stalling the pipeline.
			QualitySettings.maxQueuedFrames = 2;
			// Frame-rate cap + active-mode log (default 60; 120 is opt-in).
			AndroidFrameRate.Apply();
#endif
		}

		/// <summary>
		/// Wires the virtual-input seam: while a touch overlay holds
		/// <see cref="VirtualAndroidInput.Shared"/> enabled, it takes precedence in
		/// <see cref="AndroidGamepadInput"/>. Called once at boot; the overlay itself
		/// lands in the Phase 5 milestone.
		/// </summary>
		public static void AttachVirtualInput()
		{
			if (AndroidGamepadInput.VirtualOverride == null)
			{
				AndroidGamepadInput.VirtualOverride = VirtualAndroidInput.Shared;
			}
		}

		/// <summary>
		/// Live instance created by <see cref="AndroidBoot.EnsureLifecycle"/>.
		/// Kept so <see cref="SetVirtualInputActive"/> can toggle
		/// <see cref="Behaviour.enabled"/> when the touch overlay (Phase 5)
		/// enables <see cref="VirtualAndroidInput"/> at runtime.
		/// </summary>
		private static AndroidLifecycle instance;

		private void Awake()
		{
			instance = this;
			DontDestroyOnLoad(gameObject);
			ApplyAndroidAppSettings();
			AttachVirtualInput();
#if UNITY_ANDROID && !UNITY_EDITOR
			// Shadow & Dynamic Illumination V2 runtime controller: Vulkan-safe
			// fallback shadowmap, AfterShadowMap capture command buffer, global
			// V2 uniforms and the 15 Hz player sun/occlusion probe. Installed
			// before the stage shadow-rig wrapper below forwards into it.
			AndroidShadowIlluminationV2.Install();
			// In-game options-menu save backup/restore (SAF zip picker). Creates
			// a persistent installer that injects two native-styled rows into the
			// Game tab once UIManager has instantiated the options menu.
			AndroidSaveBackupUi.Install();
			// Step 2 procedural multi-touch overlay + Touch Controls options
			// row/modal. Both are persistent DontDestroyOnLoad installers,
			// APK-only, zero AssetBundle edits.
			AndroidTouchOverlay.Install();
			AndroidTouchOptionsUi.Install();
			// LOD crossfade ramp: Unity's global default is 0.5 s. A slightly
			// longer 0.75 s animated dither window reads as a smoother dissolve
			// on a handheld panel without becoming visibly slow, and it is what
			// the CrossFade-upgraded props below animate with.
			LODGroup.crossFadeAnimationDuration = LodCrossFadeAnimationDuration;
			// Stage shadow-rig configuration as each streamed scene arrives.
			// Shadow & Dynamic Illumination V2 owns the directional-light setup
			// now (Hard -> Soft, lean caster biases / normal biases and the
			// AfterShadowMap capture command buffer); ApplyStageDirectionalLightBias
			// below is a thin wrapper forwarding to it so the two never fight.
			// Player-only: the Editor keeps the authored values.
			SceneManager.sceneLoaded += OnSceneLoaded;
			// Processed-LOD bookkeeping is per-stage: clearing it when a stage
			// unloads keeps the set bounded without ever throwing away the IDs of
			// groups that are still live (a mid-stage threshold clear used to do
			// exactly that, so a still-loaded stage could be re-budgeted).
			SceneManager.sceneUnloaded += OnSceneUnloaded;
			// Runtime-spawned stage objects (the gameplay camera rig, the player
			// and every DynamicBone on it) are instantiated by
			// StageManager.SetupStage AFTER SceneManager.sceneLoaded has already
			// fired, so the scene sweep alone would never see them. The stage
			// initialised hook runs once the world handler, player and camera
			// exist, which is the only point where the real screen camera and
			// the character DynamicBones can be tuned.
			StageManager.OnStageInitialized += OnStageInitialized;
			// Low-memory relief valve (Track 2 / T2.3). Unity raises this when the
			// OS is close to killing the process; the handler drops unused assets
			// under a 10 s cooldown so a burst of callbacks cannot thrash the
			// loader. Subscribed here (not in ApplyAndroidAppSettings) because the
			// handler is an instance method on the DontDestroyOnLoad owner and
			// Awake runs exactly once per session.
			Application.lowMemory += OnAndroidLowMemory;
			ApplyStageDirectionalLightBias(SceneManager.GetActiveScene());
			// LOD pop-in fix + lean draw-distance budget: several streamed
			// stages ship CrossFade LODGroups with a zero fadeTransitionWidth
			// (hard pop instead of a dithered fade), single-LOD props that are
			// plain LODFadeMode.None swaps, and collectibles that cull far too
			// close for a 1920x1080 handheld viewing distance. The budget in
			// ApplyLodImprovementsToGroup then keeps collectibles in a 45-55 m
			// window, small props in 55-95 m, caps vehicles at 125 m and leaves
			// huge landmarks alone.
			ApplyStageLodCrossfadeWidth(SceneManager.GetActiveScene());
			// GPU bandwidth + ambient CPU passes (Pass 2 / A6 + A7 + A5 + B1).
			// All of them are idempotent, so running them for the boot scene, for
			// every streamed scene and again after StageSetup cannot double-apply.
			Scene bootScene = SceneManager.GetActiveScene();
			ApplyStageRenderingOptimizations(bootScene);
			ApplyStageAnimationOptimizations(bootScene);
			// Renderer overhead + shadow-caster pruning are one walk over the
			// stage's renderers (see ApplyStageRendererOptimizations).
			ApplyStageRendererOptimizations(bootScene);
#endif
#if DEVELOPMENT_BUILD || UNITY_EDITOR
			// Log-only PostProcess inventory: dev builds only (release pays no
			// sceneLoaded subscription and no FindObjectsOfType scan).
			AndroidPostProcessAudit.Attach();
			// Bring-up FPS counter: label-only overlay, dev builds only.
			// Release/player builds skip both overlays entirely (clean playtest
			// APK: no FPS counter, no input probe, no watermark).
			if (GetComponent<AndroidFpsOverlay>() == null)
			{
				gameObject.AddComponent<AndroidFpsOverlay>();
			}
			// Diagnostic input probe: same dev-builds-only visibility toggle as
			// the FPS overlay (probe hides with it), zero input interception.
			if (GetComponent<AndroidInputProbe>() == null)
			{
				gameObject.AddComponent<AndroidInputProbe>();
			}
#endif
			// Release builds have no per-frame work left on this component unless
			// the Phase 5 touch overlay enables VirtualAndroidInput, so the
			// component parks itself (no Update/LateUpdate callback at all).
			ApplyVirtualInputComponentState();
		}

		private void OnEnable()
		{
			ApplyVirtualInputComponentState();
		}

		/// <summary>
		/// Enables the component only while it has something to do every frame:
		/// the virtual-input edge pump in <see cref="LateUpdate"/> (needs
		/// <see cref="VirtualAndroidInput.Shared"/> enabled) or the dev probe in
		/// <see cref="Update"/> (development players / the Editor only — that
		/// method is compiled out of release builds).
		/// </summary>
		private void ApplyVirtualInputComponentState()
		{
#if DEVELOPMENT_BUILD || UNITY_EDITOR
			bool shouldEnable = true;
#else
			bool shouldEnable = VirtualAndroidInput.Shared.Enabled;
#endif
			if (enabled != shouldEnable)
			{
				enabled = shouldEnable;
			}
		}

		/// <summary>
		/// Called by the (Phase 5) touch overlay when it enables/disables
		/// <see cref="VirtualAndroidInput.Shared"/>. Re-enables this component so
		/// the per-frame <see cref="LateUpdate"/> edge pump runs; development
		/// builds stay enabled for the probe.
		/// </summary>
		/// <param name="active">True when the overlay owns virtual input.</param>
		public static void SetVirtualInputActive(bool active)
		{
			if (instance == null)
			{
				return;
			}
#if DEVELOPMENT_BUILD || UNITY_EDITOR
			active = true;
#endif
			instance.enabled = active;
		}

#if UNITY_ANDROID && !UNITY_EDITOR
		/// <summary>
		/// Animated LOD crossfade window, applied globally in
		/// <see cref="Awake"/>. Unity's default is 0.5 s; 0.75 s (up from the v4
		/// 0.65 s) keeps the dithered dissolve of the now bidirectional fade-in /
		/// fade-out readable on a small high-DPI panel without reading as slow.
		/// </summary>
		private const float LodCrossFadeAnimationDuration = 0.75f;

		/// <summary>
		/// Spatial (non-animated) fade transition width written into the last
		/// LOD of every multi-LOD CrossFade group that authored 0. Shopping
		/// carts, the only props that already faded smoothly, ship 0.25.
		/// Single-LOD groups never use this: they are switched to the animated
		/// car-style dither instead.
		/// </summary>
		private const float SpatialFadeTransitionWidth = 0.30f;

		/// <summary>
		/// <c>2 * tan(FOV / 2)</c> for the 64 degree vertical field of view the
		/// draw-distance budgets are authored against. Unity's own LOD
		/// distance maths is
		/// <c>distance = size * lodBias / (2 * tan(fov / 2) * screenRelativeHeight)</c>,
		/// so this is the conversion factor between a screen-relative
		/// transition height and metres.
		/// </summary>
		private const float ReferenceFovFactor = 1.2497387f;

		/// <summary>
		/// <see cref="QualitySettings.lodBias"/> the budgets are expressed at
		/// (Medium / High / Ultra all ship lodBias 2; Low ships 1 and therefore
		/// scales every budget down by half, which is the intended behaviour of
		/// that tier).
		/// </summary>
		private const float ReferenceLodBias = 2.0f;

		/// <summary>Closest cull distance kept for collectibles / pickups.</summary>
		private const float CollectibleMinDistance = 45f;

		/// <summary>Furthest cull distance kept for collectibles / pickups.</summary>
		private const float CollectibleMaxDistance = 55f;

		/// <summary>
		/// Closest cull distance kept for small / medium props. 55 m (up from the
		/// v4 35 m) lifts cafe chairs / tables (authored 38.5 / 43.8 m) and the
		/// short pedestrians (28-52 m) cleanly out of the focal zone so they stop
		/// vanishing in the middle of the screen, while staying well inside the
		/// <see cref="StreetLifeCluster"/> 75 m wake radius so the fade-in band is
		/// always streamed.
		/// </summary>
		private const float SmallPropMinDistance = 55f;

		/// <summary>
		/// Furthest cull distance kept for small / medium props. 95 m (up from the
		/// v4 55 m) stops pulling props that genuinely read at range — trash bins
		/// (83.2 m), marble benches (71.9 m), vending machines (89 m), cafeteria
		/// chairs (66 m), sunshades (103 m) — all the way in to 55 m, while still
		/// capping the 187-387 m Brink Terminal outliers.
		/// </summary>
		private const float SmallPropMaxDistance = 95f;

		/// <summary>
		/// Largest <see cref="LODGroup.size"/> still treated as a prop. From
		/// here up to <see cref="VehicleMaxSize"/> the group counts as a
		/// vehicle / large prop.
		/// </summary>
		private const float SmallPropMaxSize = 3.0f;

		/// <summary>
		/// Cull-distance cap for vehicles / large props (all stage cars and
		/// trucks are 3.56-6.15 units large and were authored 114-197 m out).
		/// 125 m (up from the v4 115 m) keeps a car readable while it is still a
		/// recognisable silhouette at the far end of a Brink Terminal boulevard.
		/// </summary>
		private const float VehicleMaxDistance = 125f;

		/// <summary>
		/// At or above this <see cref="LODGroup.size"/> a group is a huge
		/// architectural element / skyline landmark; its authored
		/// screen-relative height is left untouched so silhouettes never clip.
		/// </summary>
		private const float VehicleMaxSize = 10.0f;

		/// <summary>Clamp floor for a computed screen-relative transition height.</summary>
		private const float MinScreenRelativeHeight = 0.002f;

		/// <summary>Clamp ceiling for a computed screen-relative transition height.</summary>
		private const float MaxScreenRelativeHeight = 0.5f;

		/// <summary>
		/// Smallest screen-relative height the distance maths will operate on;
		/// anything at or below this is treated as a degenerate chain.
		/// </summary>
		private const float MinUsableScreenRelativeHeight = 0.0001f;

		/// <summary>
		/// Smallest <see cref="LODGroup.size"/> the distance maths will
		/// operate on (bounds-only groups and zero-size placeholders).
		/// </summary>
		private const float MinUsableLodGroupSize = 0.01f;

		/// <summary>
		/// Layer 16, which BRC names <c>Pickups</c> in TagManager.asset — the
		/// layer every collectible/pickup prop is authored on.
		/// </summary>
		private const int CollectibleLayer = 16;

		/// <summary>
		/// Reusable per-sweep buffers. Every stage sweep used to allocate a fresh
		/// <c>T[]</c> per root per component type (<c>GetRootGameObjects()</c> plus
		/// <c>GetComponentsInChildren&lt;T&gt;(true)</c> on ~13.6k renderers), i.e.
		/// hundreds of kilobytes of GC garbage per stage transition on a handheld
		/// that is already frame-time bound. The sweeps are strictly main-thread
		/// and never re-entrant, so one static list per type is enough; each sweep
		/// clears the buffers it used before returning.
		/// </summary>
		private static readonly List<GameObject> RootBuffer = new List<GameObject>(256);

		/// <summary>Runtime-spawned roots swept by <see cref="OnStageInitialized"/>.</summary>
		private static readonly List<GameObject> RuntimeRootBuffer = new List<GameObject>(8);

#if UNITY_ANDROID && !UNITY_EDITOR
		/// <summary>
		/// G3: reused EasyDecal buffer for <see cref="OptimizeStageEasyDecals"/>
		/// (one entry per stage decal; cleared before returning).
		/// </summary>
		private static readonly List<EasyDecal> StageDecalBuffer = new List<EasyDecal>(256);
#endif

		private static readonly List<Renderer> RendererBuffer = new List<Renderer>(1024);

		private static readonly List<Renderer> ShadowHierarchyRendererBuffer = new List<Renderer>(64);

		private static readonly List<LODGroup> LodGroupBuffer = new List<LODGroup>(256);

		private static readonly List<Camera> CameraBuffer = new List<Camera>(8);

		private static readonly List<UnityEngine.Rendering.PostProcessing.PostProcessLayer> PpLayerBuffer = new List<UnityEngine.Rendering.PostProcessing.PostProcessLayer>(8);

		private static readonly List<DynamicBone> DynamicBoneBuffer = new List<DynamicBone>(64);

		private static readonly List<Animator> AnimatorBuffer = new List<Animator>(256);

		private static readonly List<SkinnedMeshRenderer> SmrBuffer = new List<SkinnedMeshRenderer>(256);

		private static readonly List<Pickup> PickupBuffer = new List<Pickup>(64);

		private static readonly List<Collectable> CollectableBuffer = new List<Collectable>(64);

		private static readonly List<Animation> LegacyAnimationBuffer = new List<Animation>(16);

		/// <summary>
		/// Shaders that compile <c>LOD_FADE_CROSSFADE</c> and call
		/// <c>UNITY_APPLY_DITHER_CROSSFADE</c>, i.e. shaders whose materials can
		/// actually render a dithered LOD transition. Matched by name against
		/// the shader a material already references (no <c>Shader.Find</c>), so
		/// upgrading <see cref="LODFadeMode.None"/> to
		/// <see cref="LODFadeMode.CrossFade"/> can never produce an
		/// undithered/half-transparent swap.
		/// </summary>
		private static readonly HashSet<string> DitherCapableShaders = new HashSet<string>
		{
			"Reptile/Ambient Environment",
			"Reptile/Ambient Environment Cutout",
			"Reptile/Ambient Environment No Lightmap",
			"Reptile/Ambient Environment Cutout No Lightmap",
			"Reptile/Ambient Environment Glass",
			"Reptile/Ambient Environment Transparent",
			"Reptile/Ambient Environment Decal",
			"Reptile/Ambient Character",
			"Reptile/Ambient UV Move",
			"Reptile/celShaderWithOutlineGPUInstancing",
			"Reptile/collectableShineShader",
			"Reptile/CelShader"
		};

		/// <summary>
		/// Shared zero-renderer array for the synthetic trailing LOD that makes a
		/// cross-fade bidirectional (see
		/// <see cref="ApplyLodImprovementsToGroup"/>). Static and reused so the
		/// LOD expansion allocates no renderer array per group.
		/// </summary>
		private static readonly Renderer[] EmptyRenderers = new Renderer[0];

		/// <summary>
		/// Reusable buffer for <see cref="Renderer.GetSharedMaterials(List{Material})"/>.
		/// The material walk runs over every renderer of every LOD of every group
		/// in a stage, so using the allocating <c>sharedMaterials</c> property here
		/// would churn a <c>Material[]</c> per renderer. Main-thread only, and the
		/// walk is never re-entrant.
		/// </summary>
		private static readonly List<Material> SharedMaterialBuffer = new List<Material>(8);

		/// <summary>
		/// <see cref="DitherCapableShaders"/> membership cached per shader
		/// instance ID. <see cref="Object.name"/> marshals a managed string out of
		/// native on every call, and the stage sweeps ask thousands of times for
		/// only a handful of distinct shaders. The cache is bounded by the
		/// project's shader count (~209), so it can never grow unbounded.
		/// </summary>
		private static readonly Dictionary<int, bool> DitherCapabilityByShader = new Dictionary<int, bool>();

		/// <summary>
		/// <see cref="IsNonShadowCastingShaderName"/> result cached per shader
		/// instance ID (same rationale as
		/// <see cref="DitherCapabilityByShader"/>).
		/// </summary>
		private static readonly Dictionary<int, bool> NonShadowCastingByShader = new Dictionary<int, bool>();

		/// <summary>
		/// LODGroup instance IDs already improved, so a group visited twice (the
		/// stage sweep in <see cref="ApplyStageLodCrossfadeWidth"/> and then a
		/// <see cref="Pickup"/>/<see cref="Collectable"/> Awake hook on the same
		/// object) cannot double-scale its screen-relative heights. Unity never
		/// reuses an instance ID for a live object, and the set is cleared when a
		/// stage unloads (<see cref="OnSceneUnloaded"/>), so it can only ever hold
		/// the IDs of currently-loaded groups.
		/// </summary>
		private static readonly HashSet<int> ProcessedLodGroups = new HashSet<int>();

		private void OnDestroy()
		{
			if (instance == this)
			{
				instance = null;
			}
			SceneManager.sceneLoaded -= OnSceneLoaded;
			SceneManager.sceneUnloaded -= OnSceneUnloaded;
			StageManager.OnStageInitialized -= OnStageInitialized;
			Application.lowMemory -= OnAndroidLowMemory;
		}

		/// <summary>
		/// Drops per-stage bookkeeping when a scene unloads. Clearing only on
		/// unload (instead of pruning live IDs mid-stage once the set grows past a
		/// threshold) means a group that is still loaded can never be re-budgeted,
		/// while the set stays bounded by "one stage's LODGroups" across a session
		/// of stage transitions.
		/// </summary>
		private void OnSceneUnloaded(Scene scene)
		{
			ProcessedLodGroups.Clear();
		}

		private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			ApplyStageDirectionalLightBias(scene);
			ApplyStageLodCrossfadeWidth(scene);
			// Scene-placed objects only: the player, the camera rig and their
			// DynamicBones do not exist yet at this point and are picked up by
			// OnStageInitialized below.
			ApplyStageRenderingOptimizations(scene);
			ApplyStageAnimationOptimizations(scene);
			// Renderer overhead + shadow-caster pruning are one walk over the
			// stage's renderers (see ApplyStageRendererOptimizations).
			ApplyStageRendererOptimizations(scene);
		}

		/// <summary>
		/// Re-runs the rendering and animation sweeps once the stage world has
		/// actually been built. <see cref="StageManager.SetupStage"/> instantiates
		/// the world handler, the player and the gameplay camera after the scene
		/// load completed, so this is the earliest moment the real screen camera
		/// (the one that must drop HDR) and the character DynamicBones exist.
		/// <para>
		/// Deliberately sweeps ONLY the runtime-spawned roots instead of walking
		/// <c>scene.GetRootGameObjects()</c> again: the scene itself was already
		/// swept by <see cref="OnSceneLoaded"/> (and by <see cref="Awake"/> for the
		/// boot scene), so re-walking every one of Brink Terminal's ~13.6k
		/// renderers a second time only to find they are already optimised is pure
		/// stage-load cost. The player, the camera rig, the world handler, the map
		/// controller and the wanted-system owner are the only objects that appear
		/// after the scene load fired.
		/// </para>
		/// </summary>
		private void OnStageInitialized()
		{
			// The world handler is instantiated into the active scene, i.e. the
			// stage scene that owns the spawned player, camera rig and
			// DynamicBones. Taking the scene from it (instead of trusting the
			// active-scene pointer) makes the logs immune to a stage that was
			// loaded additively without being made active.
			WorldHandler worldHandler = WorldHandler.instance;
			Scene scene = (worldHandler != null) ? worldHandler.gameObject.scene : SceneManager.GetActiveScene();
			string label = scene.IsValid() ? scene.name : "runtime";

			RuntimeRootBuffer.Clear();
			if (worldHandler != null)
			{
				AddRuntimeRoot(worldHandler.gameObject);
				Player runtimePlayer = worldHandler.GetCurrentPlayer();
				if (runtimePlayer != null)
				{
					AddRuntimeRoot(runtimePlayer.gameObject);
				}
				Camera runtimeCamera = worldHandler.CurrentCamera;
				if (runtimeCamera != null)
				{
					AddRuntimeRoot(runtimeCamera.gameObject);
				}
			}
			if (Mapcontroller.Instance != null)
			{
				AddRuntimeRoot(Mapcontroller.Instance.gameObject);
			}
			if (WantedManager.instance != null)
			{
				AddRuntimeRoot(WantedManager.instance.gameObject);
			}
			if (RuntimeRootBuffer.Count > 0)
			{
				ApplyRenderingOptimizationsToRoots(RuntimeRootBuffer, label);
				ApplyAnimationOptimizationsToRoots(RuntimeRootBuffer, label);
				ApplyRendererOptimizationsToRoots(RuntimeRootBuffer, label);
			}
			RuntimeRootBuffer.Clear();

#if UNITY_ANDROID && !UNITY_EDITOR
			// G3: EasyDecal geometry. An UNBAKED decal re-projects itself from
			// the receiver geometry in Update(), every frame, forever — on Osaka
			// and Prelude that is a box projection per wall decal per frame for
			// decals that never move. Bake the static ones once and gate the
			// animated ones so they only re-project while their transform moves.
			OptimizeStageEasyDecals(scene);
#endif

#if DEVELOPMENT_BUILD || UNITY_EDITOR
			// Track 2 / T2.1: exact device truth about every enabled camera in
			// this stage (see LogActiveStageCameras). Diagnostic only — nothing
			// is enabled, disabled or reconfigured, and it is compiled out of
			// release players (one Camera[] walk + a string build per stage).
			LogActiveStageCameras(scene);
#endif
			// Track 2 / T2.3: first stage load is the earliest point where
			// common_game_shaders is guaranteed to be resident, so the (optional,
			// Track 3 supplied) PSO warm-up can run.
			TryWarmUpGameplayShaderVariants();
		}

#if UNITY_ANDROID && !UNITY_EDITOR
		/// <summary>
		/// G3 — EasyDecal runtime cost guard.
		/// <para>
		/// <c>EasyDecal.Update()</c> re-runs <c>projector.Project()</c> on EVERY
		/// frame while <c>Baked</c> is false, and a box projection walks the
		/// receiver's readable mesh vertices. Baked decals skip that entirely
		/// (their <c>projector.Update()</c> is a no-op), so static stage decals
		/// (no <see cref="Animator"/> and no <see cref="SkinnedMeshRenderer"/>
		/// in their parents) are baked once via <c>LateBake(1)</c>: one more
		/// projection on the next frame, then zero projection cost for the rest
		/// of the session — the same pixels the per-frame projection produced,
		/// because nothing they project onto moves.
		/// </para>
		/// <para>
		/// Dynamic decals (animated hierarchy, skinned receiver, physics prop
		/// or <c>SkinnedBox</c>) are left completely untouched: toggling
		/// <c>EasyDecal.enabled</c> re-runs <c>Initialize()</c> and allocates
		/// fresh projectors / DynamicMeshes on every wake, which is far more
		/// fragile and expensive than the projection it tried to save.
		/// </para>
		/// Runs once per stage, after the stage world exists, on a reused buffer
		/// that is cleared and drained per scene root, so a root is never
		/// processed twice or skipped regardless of whether
		/// <c>GetComponentsInChildren</c> appends or replaces.
		/// </summary>
		private static void OptimizeStageEasyDecals(Scene scene)
		{
			if (!scene.IsValid())
			{
				return;
			}
			StageDecalBuffer.Clear();
			scene.GetRootGameObjects(RootBuffer);
			int total = 0;
			int bakeQueued = 0;
			int dynamicLeft = 0;
			int alreadyBaked = 0;
			int inactive = 0;
			for (int r = 0; r < RootBuffer.Count; r++)
			{
				GameObject root = RootBuffer[r];
				if (root == null)
				{
					continue;
				}
				// Drained per root: GetComponentsInChildren appends on some
				// Unity versions and replaces on others, so the buffer is
				// cleared explicitly before each root and accumulated into the
				// counters below — a root is never processed twice or skipped.
				StageDecalBuffer.Clear();
				root.GetComponentsInChildren(true, StageDecalBuffer);
				for (int i = 0; i < StageDecalBuffer.Count; i++)
				{
					EasyDecal decal = StageDecalBuffer[i];
					if (decal == null || !decal.isActiveAndEnabled)
					{
						inactive++;
						continue;
					}
					if (decal.Baked)
					{
						// Baked decals already skip projection; nothing to do.
						alreadyBaked++;
						continue;
					}
					if (IsDynamicDecalAttachment(decal))
					{
						// Animated / moving attachment: never bake (the silhouette it
						// projects onto changes with the pose) and never toggle
						// EasyDecal.enabled (that re-runs Initialize() and allocates
						// fresh projectors / DynamicMeshes). Leave it untouched.
						dynamicLeft++;
						continue;
					}
					// Static stage decal: bake after one more projection frame.
					decal.LateBake(1);
					bakeQueued++;
				}
				total += StageDecalBuffer.Count;
			}
			RootBuffer.Clear();
			StageDecalBuffer.Clear();

			if (total > 0)
			{
				Debug.Log("[Android] easydecal-opt: " + total + " decal(s) in '" + scene.name + "' (bake queued "
					+ bakeQueued + ", dynamic untouched " + dynamicLeft + ", already baked " + alreadyBaked + ", inactive " + inactive + ").");
			}
		}

		/// <summary>
		/// G3: true when a decal's receiver/anchor can move, i.e. baking it would
		/// freeze a projection that still has to follow geometry. Covers the
		/// animated character/bone case (Animator), skinned receivers
		/// (SkinnedMeshRenderer parent, the SkinnedBox technique or a
		/// <see cref="SkinnedMeshLink"/> target) and physics-driven props
		/// (Rigidbody parent).
		/// </summary>
		private static bool IsDynamicDecalAttachment(EasyDecal decal)
		{
			if (decal.GetComponentInParent<Animator>(true) != null
				|| decal.GetComponentInParent<SkinnedMeshRenderer>(true) != null
				|| decal.GetComponentInParent<Rigidbody>(true) != null)
			{
				return true;
			}
			if (decal.Technique == ProjectionTechnique.SkinnedBox)
			{
				return true;
			}
			return decal.GetComponentInChildren<SkinnedMeshLink>(true) != null;
		}
#endif

		/// <summary>
		/// Adds a runtime-spawned root to <see cref="RuntimeRootBuffer"/> unless it
		/// is already covered: a duplicate object is skipped, and so is a root that
		/// lives under a root already in the list (the player and the camera are
		/// siblings in the stage scene, but a rig that parents them must not be
		/// swept twice).
		/// </summary>
		private static void AddRuntimeRoot(GameObject root)
		{
			if (root == null || RuntimeRootBuffer.Contains(root))
			{
				return;
			}
			Transform candidate = root.transform;
			for (int i = 0; i < RuntimeRootBuffer.Count; i++)
			{
				GameObject existing = RuntimeRootBuffer[i];
				if (existing != null && candidate.IsChildOf(existing.transform))
				{
					return;
				}
			}
			RuntimeRootBuffer.Add(root);
		}

		/// <summary>
		/// Reusable buffer for <see cref="Camera.GetAllCameras(Camera[])"/>. The
		/// camera census runs once per stage load, so a static 32-slot array keeps
		/// it allocation-free (32 is well above the 4-6 cameras a BRC stage rig
		/// holds: gameplay camera, sun-occlusion camera, two phone cameras, the
		/// graffiti close-up camera and the 3D map camera). Dev builds only: the
		/// census itself is compiled out of release players.
		/// </summary>
#if DEVELOPMENT_BUILD || UNITY_EDITOR
		private static readonly Camera[] ActiveCameraBuffer = new Camera[32];
#endif

		/// <summary>
		/// Human-readable name of the Track 3 / P8-03 gameplay shader variant
		/// collection (used only in log lines; the asset is loaded by full path).
		/// </summary>
		private const string GameplayShaderVariantCollectionName = "BRCGameplayShaders";

		/// <summary>
		/// Full project path of the gameplay variant collection INSIDE the
		/// <c>common_game_shaders</c> AssetBundle. P8-02 pinned every canonical
		/// shader into that bundle and P8-03's generator writes this asset at this
		/// exact path, so the loaded bundle always contains it.
		/// </summary>
		private const string GameplayShaderVariantCollectionPath =
			"Assets/AssetBundles/common_game_shaders/BRCGameplayShaders.shadervariants";

		/// <summary>Bundle that ships the gameplay shader variant collection.</summary>
		private const string GameplayShaderBundleName = "common_game_shaders";

		/// <summary>
		/// Lookups before the PSO warm-up gives up for the session. Three stage
		/// loads is enough for the shader bundle to be resident on every code path
		/// (boot scene, first stage, stage switch), and it bounds the retry cost on
		/// a project that ships without the collection.
		/// </summary>
		private const int MaxPsoWarmupAttempts = 3;

		/// <summary>Minimum seconds between two low-memory asset purges.</summary>
		private const float LowMemoryUnloadCooldownSeconds = 10f;

		/// <summary>
		/// True once the gameplay shader variants have been warmed. Static: the
		/// warm-up mutates global engine shader state, so a second lifecycle
		/// instance (or a scene reload) must never pay for it again.
		/// </summary>
		private static bool s_gameplayShadersWarmed;

		/// <summary>How many times the PSO warm-up has probed for the collection.</summary>
		private static int s_psoWarmupAttempts;

		/// <summary>
		/// <see cref="Time.unscaledTime"/> of the last low-memory purge;
		/// <c>-infinity</c> so the very first callback always runs.
		/// </summary>
		private float androidLastLowMemoryUnloadTime = float.NegativeInfinity;

		/// <summary>
		/// The in-flight <see cref="Resources.UnloadUnusedAssets"/> operation, if
		/// any. A second purge while the previous GC walk is still running would
		/// queue a redundant full-heap scan exactly when the device is already out
		/// of memory, so the handler skips until the operation completes.
		/// </summary>
		private static AsyncOperation activeUnloadOp;

		/// <summary>
		/// Track 2 / T2.3 — <see cref="Application.lowMemory"/> handler. The OS
		/// raises this when the process is close to being reclaimed, which on a
		/// handheld usually means a backgrounded-but-not-killed session or a very
		/// large stage (Brink Terminal). Dropping unused assets is cheap relief
		/// compared to an LMK kill.
		/// <para>
		/// Cooldown-guarded: Android can raise the callback several times in a row
		/// while memory pressure persists, and
		/// <see cref="Resources.UnloadUnusedAssets"/> is a full-heap walk that must
		/// never run repeatedly inside one pressure event. The in-flight operation
		/// is also checked, so a burst cannot stack purges on top of each other.
		/// </para>
		/// <para>
		/// The shader classification caches are dropped too: they are keyed by
		/// shader instance ID, and an unload can destroy shaders whose IDs are then
		/// handed to a different shader — a stale entry would silently classify the
		/// new shader as dither-capable / non-shadow-casting. Both caches are tiny
		/// (~209 shaders) and re-populate on the next stage sweep.
		/// </para>
		/// </summary>
		private void OnAndroidLowMemory()
		{
			if (Time.unscaledTime - androidLastLowMemoryUnloadTime < LowMemoryUnloadCooldownSeconds)
			{
				return;
			}
			if (activeUnloadOp != null && !activeUnloadOp.isDone)
			{
				return;
			}
			androidLastLowMemoryUnloadTime = Time.unscaledTime;
			Debug.Log("[Android] lowMemory: triggering Resources.UnloadUnusedAssets()");
			activeUnloadOp = Resources.UnloadUnusedAssets();
			DitherCapabilityByShader.Clear();
			NonShadowCastingByShader.Clear();
		}

		/// <summary>
		/// Track 2 / T2.1 — one-shot per-stage camera census.
		/// <para>
		/// Iterates <see cref="Camera.GetAllCameras(Camera[])"/>, i.e. every camera
		/// that is enabled AND active in the hierarchy (the same set
		/// <c>Camera.allCameras</c> exposes, but into a caller-supplied buffer so
		/// the diagnostic allocates no <c>Camera[]</c> every stage load), and logs
		/// one line with each camera's name, depth, clear flags, target
		/// (<c>RT</c> vs <c>SCREEN</c>), culling mask and root object name.
		/// </para>
		/// <para>
		/// DELIBERATELY read-only: no camera is disabled, no culling mask is
		/// rewritten, no depth is reordered. Blindly pruning "unexpected" cameras
		/// would be exactly how a cutscene camera, the phone viewfinder or the 3D
		/// map renderer silently breaks, so the whitelist has to be written from
		/// this device truth instead of guessed from the editor hierarchy.
		/// </para>
		/// </summary>
		/// <param name="scene">Stage scene the census is labelled with.</param>
#if DEVELOPMENT_BUILD || UNITY_EDITOR
		private void LogActiveStageCameras(Scene scene)
		{
			int count = Camera.GetAllCameras(ActiveCameraBuffer);
			StringBuilder builder = new StringBuilder(96 + count * 96);
			builder.Append("[Android] cameras: active=").Append(count).Append(" in ").Append(scene.name).Append(':');
			int listed = Mathf.Min(count, ActiveCameraBuffer.Length);
			for (int i = 0; i < listed; i++)
			{
				Camera camera = ActiveCameraBuffer[i];
				if (camera == null)
				{
					continue;
				}
				builder.Append(' ').Append(i).Append('=').Append(camera.name)
					.Append("[depth=").Append(camera.depth)
					.Append(",clear=").Append(camera.clearFlags)
					.Append(',').Append(camera.targetTexture != null ? "RT" : "SCREEN")
					.Append(",mask=0x").Append(camera.cullingMask.ToString("X8"))
					.Append(",root=").Append(GetCameraRootName(camera))
					.Append(']');
			}
			if (count >= ActiveCameraBuffer.Length)
			{
				builder.Append(" (buffer cap ").Append(ActiveCameraBuffer.Length).Append(')');
			}
			Debug.Log(builder.ToString());
			// A destroyed camera would otherwise stay referenced (and therefore
			// pinned) by this static buffer for the rest of the session.
			Array.Clear(ActiveCameraBuffer, 0, ActiveCameraBuffer.Length);
		}
#endif

		/// <summary>
		/// Root object of a camera's transform — enough to tell a scene-owned rig
		/// from a runtime-spawned one without walking the whole path.
		/// </summary>
		private static string GetCameraRootName(Camera camera)
		{
			Transform root = camera.transform.root;
			return (root != null) ? root.gameObject.name : camera.gameObject.name;
		}

		/// <summary>
		/// Track 2 / T2.3 + P8-03 — Vulkan PSO warm-up. Loads the gameplay
		/// <see cref="ShaderVariantCollection"/> directly out of the resident
		/// <c>common_game_shaders</c> AssetBundle and warms it once.
		/// <para>
		/// Vulkan builds its pipeline state objects on first use, so the first
		/// frame that touches a new shader variant stalls the render thread while
		/// the driver compiles it. <c>WarmUp()</c> front-loads that cost during
		/// the stage load instead of mid-gameplay.
		/// </para>
		/// <para>
		/// P8-03 replaced the old <c>Resources.FindObjectsOfTypeAll</c> heap walk
		/// plus <c>GetAllAssetNames()</c> string table with a direct
		/// <c>LoadAsset</c> by canonical path: the collection is authored at a
		/// known path inside a bundle that is pinned for the whole session, so
		/// both of those allocations were pure waste on every stage load.
		/// </para>
		/// <para>
		/// Bounded: at most <see cref="MaxPsoWarmupAttempts"/> lookups per session,
		/// and <see cref="s_gameplayShadersWarmed"/> latches the single warm-up.
		/// </para>
		/// </summary>
		private void TryWarmUpGameplayShaderVariants()
		{
			if (s_gameplayShadersWarmed || s_psoWarmupAttempts >= MaxPsoWarmupAttempts)
			{
				return;
			}
			s_psoWarmupAttempts++;
			ShaderVariantCollection variants = LoadGameplayShaderVariantCollection();
			if (variants == null)
			{
				Debug.Log($"[Android] pso-warmup: no ShaderVariantCollection '{GameplayShaderVariantCollectionName}' loaded yet (attempt {s_psoWarmupAttempts}/{MaxPsoWarmupAttempts}), skipping.");
				return;
			}
			s_gameplayShadersWarmed = true;
			System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
			variants.WarmUp();
			stopwatch.Stop();
			Debug.Log($"[Android] pso-warmup: warmed {variants.variantCount} variants ({variants.shaderCount} shaders) in {stopwatch.ElapsedMilliseconds} ms");
		}

		/// <summary>
		/// Locates the gameplay <see cref="ShaderVariantCollection"/> in the loaded
		/// <c>common_game_shaders</c> AssetBundle by its canonical asset path.
		/// <para>
		/// <c>AssetBundle.Contains</c> is checked first so a build that predates
		/// P8-03 returns null silently instead of logging an "asset not found"
		/// error on each of the three attempts. Returns null — never throws — when
		/// the bundle simply is not resident yet.
		/// </para>
		/// </summary>
		private static ShaderVariantCollection LoadGameplayShaderVariantCollection()
		{
			foreach (AssetBundle bundle in AssetBundle.GetAllLoadedAssetBundles())
			{
				if (bundle == null || bundle.name != GameplayShaderBundleName)
				{
					continue;
				}
				if (!bundle.Contains(GameplayShaderVariantCollectionPath))
				{
					continue;
				}
				return bundle.LoadAsset<ShaderVariantCollection>(GameplayShaderVariantCollectionPath);
			}
			return null;
		}

		/// <summary>
		/// Thin compatibility wrapper: Shadow &amp; Dynamic Illumination V2 owns
		/// all directional-light shadow rig configuration now (Hard -&gt; Soft,
		/// caster bias / normal bias, AfterShadowMap command buffer). Forwarding
		/// here guarantees AndroidLifecycle and
		/// <see cref="AndroidShadowIlluminationV2"/> never fight over
		/// <see cref="Light.shadowBias"/> / <see cref="Light.shadowNormalBias"/>.
		/// </summary>
		/// <param name="scene">Streamed stage scene to configure.</param>
		private void ApplyStageDirectionalLightBias(Scene scene)
		{
			AndroidShadowIlluminationV2.ConfigureSceneLight(scene);
		}

		/// <summary>
		/// Applies the Android LOD pop-in fix and the lean draw-distance budget
		/// to a single <see cref="LODGroup"/>:
		/// <list type="bullet">
		/// <item>A single-LOD <see cref="LODFadeMode.None"/> group whose shaders
		/// can dither is upgraded to an animated car-style
		/// <see cref="LODFadeMode.CrossFade"/> (<c>AirConditionerSquare</c> and
		/// every single-LOD prop / dynamic pickup), so it fades instead of
		/// snapping.</item>
		/// <item>A single-LOD CrossFade group that authored a zero
		/// <see cref="LOD.fadeTransitionWidth"/> and is not animated yet is
		/// switched to <see cref="LODGroup.animateCrossFading"/> for the same
		/// smooth dither dissolve.</item>
		/// <item>A multi-LOD, non-animated CrossFade group with a zero width gets
		/// <see cref="SpatialFadeTransitionWidth"/>; multi-LOD chains are never
		/// distance-budgeted.</item>
		/// <item>Single-LOD groups have their last screen-relative transition
		/// height re-budgeted from <see cref="LODGroup.size"/>: on High/Medium/
		/// Low/Custom collectibles / pickups keep a 45-55 m window, small props
		/// a 55-95 m window, vehicles / large props cap at 125 m, and huge
		/// architectural landmarks keep their authored silhouette untouched.
		/// On <b>Ultra</b> (quality level 0, PC parity) distances are NEVER
		/// tightened closer than authored — only overly-near pop-ins
		/// (&lt; 45 m collectible / &lt; 55 m prop) are lifted. Groups already
		/// inside their window keep the authored value, so nothing that was
		/// already crisp gets moved.</item>
		/// <item>A single-LOD cross-fade group gets a synthetic EMPTY trailing
		/// LOD at half its cull height. Without it Unity's cross-fade only runs
		/// fade-OUT (<c>Culled -&gt; LOD0</c> snaps in), which is exactly the
		/// "fades out smoothly but pops in" symptom; with an empty LOD1 the
		/// transition becomes <c>LOD1(empty) &lt;-&gt; LOD0</c> and the same
		/// animated dither dissolve runs in both directions. The same treatment is
		/// applied to EVERY dither-capable cross-fade LOD chain (multi-LOD props in
		/// Osaka / Pyramid / Hideout / Prelude pop in exactly the same way).</item>
		/// <item>A single-LOD group whose LOD0 lists no renderers (the
		/// StreetLife cluster rigs, where LOD0's entry is a null
		/// <c>{fileID: 0}</c> while a child holds the actual
		/// <c>SkinnedMeshRenderer</c>) adopts its dither-capable child
		/// renderers first, so the fade upgrade and the empty trailing LOD can
		/// apply to it too.</item>
		/// </list>
		/// Idempotent: the group's instance ID is recorded in
		/// <see cref="ProcessedLodGroups"/>, so a second visit returns false
		/// without touching anything (heights can never be re-budgeted twice), and
		/// a chain that already ends in an empty LOD is recognised from the data
		/// itself so it never gets a second empty LOD appended.
		/// </summary>
		/// <param name="upgradedNone">A single-LOD None group became CrossFade.</param>
		/// <param name="upgradedAnim">A single-LOD CrossFade group became animated.</param>
		/// <param name="fadeInAdded">A synthetic empty trailing LOD was appended.</param>
		/// <param name="tightened">The cull distance was pulled closer.</param>
		/// <param name="lifted">The cull distance was pushed further out.</param>
		/// <returns><c>true</c> when at least one property was changed.</returns>
		public static bool ApplyLodImprovementsToGroup(LODGroup lodGroup, out bool upgradedNone, out bool upgradedAnim, out bool fadeInAdded, out bool tightened, out bool lifted)
		{
			upgradedNone = false;
			upgradedAnim = false;
			fadeInAdded = false;
			tightened = false;
			lifted = false;

			if (lodGroup == null)
			{
				return false;
			}
			if (!ProcessedLodGroups.Add(lodGroup.GetInstanceID()))
			{
				return false;
			}

			LOD[] lods = lodGroup.GetLODs();
			if (lods == null || lods.Length == 0)
			{
				return false;
			}

			// Ultra (quality level 0) = PC parity: the distance budget below may
			// still LIFT an overly-close pop-in, but never pulls an authored draw
			// distance closer than PC shipped it.
			bool isUltraQuality = QualitySettings.GetQualityLevel() == 0;
			bool multiLod = lods.Length > 1;
			int last = lods.Length - 1;
			bool lodsDirty = false;

			// Intrinsic idempotency: a chain whose trailing LOD lists no
			// renderers already has the synthetic empty LOD this pass appends
			// (see step 4). The instance-ID set above normally prevents a second
			// visit, but the set is dropped when a stage unloads and a group can
			// outlive that, so the check is repeated on the data itself. The
			// budget / spatial-width steps then operate on the last DRAWING LOD
			// instead of the empty one.
			bool hasEmptyTrailingLod = lods.Length >= 2
				&& (lods[last].renderers == null || lods[last].renderers.Length == 0);
			int lastDrawing = hasEmptyTrailingLod ? last - 1 : last;

			// 0) Empty LOD0 repopulation. The StreetLife cluster rigs (~10 of
			//    them, e.g. cat4) ship a LODGroup whose only LOD0 entry is a
			//    null {fileID: 0} renderer while the real SkinnedMeshRenderer
			//    lives on a child object — such a group renders nothing and
			//    can never fade. Adopt the child renderers (only when no
			//    nested LODGroup owns them and every one of them uses a
			//    dither-capable shader) BEFORE the fade-mode upgrade and the
			//    empty trailing LOD, so both steps see a real renderer list.
			if (!multiLod && !HasNonNullRenderer(lods[0].renderers))
			{
				Renderer[] adopted = CollectDitherCapableChildRenderers(lodGroup);
				if (adopted != null && adopted.Length > 0)
				{
					lods[0].renderers = adopted;
					lodsDirty = true;
				}
			}

			// Dither capability is needed by BOTH the single-LOD fade-mode upgrade
			// and the (now multi-LOD too) empty trailing LOD, so it is evaluated
			// for every group. Disabled / inactive-in-self renderers are ignored by
			// the check, so a car with a disabled *_Col placeholder renderer still
			// qualifies.
			bool allShadersCanDither = AllRenderersCanDither(lods);

			// 1) Fade-mode upgrades. A single-LOD None group is an instant swap
			//    and a non-animated single-LOD CrossFade cannot express a smooth
			//    transition (Unity ignores fadeTransitionWidth when the crossfade
			//    is time-animated), so both become the animated car-style
			//    dissolve — but only when every shader on the group actually
			//    compiles LOD_FADE_CROSSFADE, otherwise the swap would render
			//    undithered.
			if (!multiLod && allShadersCanDither)
			{
				if (lodGroup.fadeMode == LODFadeMode.None)
				{
					lodGroup.fadeMode = LODFadeMode.CrossFade;
					lodGroup.animateCrossFading = true;
					upgradedNone = true;
				}
				else if (lodGroup.fadeMode == LODFadeMode.CrossFade && !lodGroup.animateCrossFading && lods[0].fadeTransitionWidth <= 0.001f)
				{
					lodGroup.animateCrossFading = true;
					upgradedAnim = true;
				}
			}
			// 2) Multi-LOD chains keep their spatial transition: they are never
			//    distance-budgeted and never converted to a time-animated fade
			//    (that would dissolve the whole detail chain at once). Authored
			//    non-zero widths win.
			else if (multiLod && lodGroup.fadeMode == LODFadeMode.CrossFade && !lodGroup.animateCrossFading && lods[lastDrawing].fadeTransitionWidth <= 0.001f)
			{
				lods[lastDrawing].fadeTransitionWidth = SpatialFadeTransitionWidth;
				lodsDirty = true;
			}

			// 3) Lean distance budget. The v3 pass blanket-extended every group
			//    (0.50x props / 0.35x collectibles), which pushed cars to
			//    228-394 m and AC units to ~83 m — draw calls that a 1920x1080
			//    handheld cannot resolve anyway. Budget per class instead, in
			//    metres, and skip anything degenerate or multi-LOD.
			//    On Ultra (PC parity) the tightening branches are disabled so
			//    authored PC draw distances are never pulled closer; only
			//    overly-close pop-ins are lifted to the minimum window.
			//    The Pickup / Collectable GetComponent probes only run for
			//    single-LOD groups: multi-LOD chains never take the budget branch,
			//    so paying two component lookups per multi-LOD prop in a stage was
			//    pure stage-load cost.
			bool isCollectible = lodGroup.gameObject.layer == CollectibleLayer;
			float currentSrh = lods[lastDrawing].screenRelativeTransitionHeight;
			if (!multiLod && currentSrh > MinUsableScreenRelativeHeight && lodGroup.size > MinUsableLodGroupSize)
			{
				if (!isCollectible)
				{
					isCollectible = lodGroup.GetComponent<Pickup>() != null || lodGroup.GetComponent<Collectable>() != null;
				}
				float currentDist = (lodGroup.size * ReferenceLodBias) / (ReferenceFovFactor * currentSrh);
				float targetDist = 0f;
				if (isCollectible)
				{
					// Authored scene boost charges land at 44.6-47.7 m and stay
					// there; over-distant spawns are pulled in on non-Ultra
					// tiers, near ones lifted on every tier.
					if (!isUltraQuality && currentDist > CollectibleMaxDistance)
					{
						targetDist = CollectibleMaxDistance;
					}
					else if (currentDist < CollectibleMinDistance)
					{
						targetDist = CollectibleMinDistance;
					}
				}
				else if (lodGroup.size < SmallPropMaxSize)
				{
					// Street furniture: AC units, benches, dumpsters, carts.
					if (!isUltraQuality && currentDist > SmallPropMaxDistance)
					{
						targetDist = SmallPropMaxDistance;
					}
					else if (currentDist < SmallPropMinDistance)
					{
						targetDist = SmallPropMinDistance;
					}
				}
				else if (lodGroup.size < VehicleMaxSize)
				{
					// Cars / trucks: authored 114-197 m, capped on non-Ultra
					// tiers so the smooth fade-in happens once and the group
					// stops drawing far beyond it. Ultra keeps authored.
					if (!isUltraQuality && currentDist > VehicleMaxDistance)
					{
						targetDist = VehicleMaxDistance;
					}
				}
				// lodGroup.size >= VehicleMaxSize: huge architectural pieces
				// and skyline landmarks keep their authored screen-relative
				// height so silhouettes are never clipped.
				if (targetDist > 0f)
				{
					float targetSrh = (lodGroup.size * ReferenceLodBias) / (ReferenceFovFactor * targetDist);
					targetSrh = Mathf.Clamp(targetSrh, MinScreenRelativeHeight, MaxScreenRelativeHeight);
					if (Mathf.Abs(targetSrh - currentSrh) > 0.0005f)
					{
						// Lower screen-relative height = visible further out.
						if (targetSrh < currentSrh)
						{
							lifted = true;
						}
						else
						{
							tightened = true;
						}
						lods[last].screenRelativeTransitionHeight = targetSrh;
						lodsDirty = true;
					}
				}
			}

			// 4) Bidirectional fade for every dither-capable cross-fade group.
			//    Unity's LODGroup cross-fade only dissolves renderers on the way
			//    OUT (LOD_last -> culled), so a street-life/NPC/prop that fades
			//    out smoothly still POPS IN. Appending a synthetic empty trailing
			//    LOD at half the cull height turns the transition into
			//    LOD_last(empty) <-> LOD_last, so the same
			//    crossFadeAnimationDuration (0.75 s) dissolve runs in both
			//    directions. Runs after the fade-mode upgrade, so
			//    None -> CrossFade groups get it on the same visit.
			//
			//    Multi-LOD chains get it too (v5): every Osaka / Pyramid /
			//    Hideout / Prelude prop with a real detail chain pops in exactly
			//    the same way, and the appended LOD is EMPTY so it adds no draw
			//    call — it only extends the invisible fade-in band outwards.
			//    An empty-renderer LOD is legal and is exactly how a group is
			//    told to disappear.
			if (!hasEmptyTrailingLod
				&& allShadersCanDither
				&& lodGroup.fadeMode == LODFadeMode.CrossFade
				&& HasNonNullRenderer(lods[last].renderers)
				&& lods[last].screenRelativeTransitionHeight > 0.0005f)
			{
				float trailingSrh = Mathf.Max(lods[last].screenRelativeTransitionHeight * 0.5f, 0.0002f);
				if (trailingSrh < lods[last].screenRelativeTransitionHeight - 0.0001f)
				{
					// One SetLODs for BOTH pending edits: copy the already
					// mutated lods (adopted renderers, re-budgeted height and/or
					// the spatial width from step 2) into the expanded array
					// instead of writing twice.
					LOD[] expanded = new LOD[lods.Length + 1];
					Array.Copy(lods, expanded, lods.Length);
					expanded[lods.Length] = new LOD(trailingSrh, EmptyRenderers);
					lodGroup.SetLODs(expanded);
					lodsDirty = false;
					fadeInAdded = true;
				}
			}

			if (lodsDirty)
			{
				lodGroup.SetLODs(lods);
			}

			return upgradedNone || upgradedAnim || fadeInAdded || tightened || lifted;
		}

		/// <summary>True when <paramref name="renderers"/> holds at least one live renderer.</summary>
		private static bool HasNonNullRenderer(Renderer[] renderers)
		{
			if (renderers == null)
			{
				return false;
			}
			for (int i = 0; i < renderers.Length; i++)
			{
				if (renderers[i] != null)
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>
		/// Child renderers of a LODGroup whose own LOD0 lists nothing (the
		/// StreetLife cluster rigs). Returns null unless at least one renderer
		/// exists, none of them belongs to a nested child
		/// <see cref="LODGroup"/> (that group's own cross-fade must not be
		/// double-driven), and every one of them uses a
		/// <see cref="DitherCapableShaders"/> shader — an undithering renderer
		/// would hard-swap instead of fading, so the group is left untouched.
		/// <para>
		/// Disabled renderers and renderers parked on an inactive GameObject are
		/// skipped instead of disqualifying the group: every stage car ships a
		/// <c>Car_*_Col</c> collision placeholder whose <c>MeshRenderer</c> is
		/// authored <c>m_Enabled: 0</c> with the built-in default material, and
		/// those placeholders would otherwise hide the whole car from the fade
		/// upgrade. The check is on <c>activeSelf</c>, NOT
		/// <c>activeInHierarchy</c>: a chunk or street-life rig that is currently
		/// streamed out at stage-load time must still be processed.
		/// </para>
		/// </summary>
		private static Renderer[] CollectDitherCapableChildRenderers(LODGroup lodGroup)
		{
			Renderer[] candidates = lodGroup.GetComponentsInChildren<Renderer>(true);
			if (candidates == null || candidates.Length == 0)
			{
				return null;
			}
			List<Renderer> adopted = new List<Renderer>(candidates.Length);
			for (int i = 0; i < candidates.Length; i++)
			{
				Renderer candidate = candidates[i];
				if (!IsRendererLiveForFade(candidate))
				{
					continue;
				}
				LODGroup owner = candidate.GetComponentInParent<LODGroup>();
				if (owner != null && owner != lodGroup)
				{
					continue;
				}
				if (!RendererCanDither(candidate))
				{
					return null;
				}
				adopted.Add(candidate);
			}
			return (adopted.Count > 0) ? adopted.ToArray() : null;
		}

		/// <summary>
		/// True when a renderer can actually draw right now, i.e. its own
		/// renderer component is enabled and its own GameObject is active.
		/// <para>
		/// Deliberately NOT <c>activeInHierarchy</c>: a streamed-out
		/// <see cref="StageChunk"/> or a deactivated StreetLife pedestrian is
		/// inactive only through an ANCESTOR, and its renderers are perfectly
		/// valid fade candidates that must be processed at stage-load time. The
		/// <c>Car_*_Col</c> placeholders in <c>square</c> / <c>tower</c> are the
		/// other way round — active GameObject, disabled renderer — so this
		/// predicate catches both cases.
		/// </para>
		/// </summary>
		private static bool IsRendererLiveForFade(Renderer renderer)
		{
			return renderer != null && renderer.enabled && renderer.gameObject.activeSelf;
		}

		/// <summary>
		/// True when every drawable renderer in <paramref name="lods"/> uses a
		/// shader from <see cref="DitherCapableShaders"/>. Disabled renderers and
		/// renderers on an inactive-in-self GameObject are skipped (they draw
		/// nothing, so they can never hard-swap), and at least one live
		/// dither-capable renderer must remain, otherwise an empty or fully
		/// disabled group would "pass" vacuously. Null material slots are allowed
		/// (they render nothing).
		/// </summary>
		private static bool AllRenderersCanDither(LOD[] lods)
		{
			int liveRenderers = 0;
			for (int i = 0; i < lods.Length; i++)
			{
				Renderer[] renderers = lods[i].renderers;
				if (renderers == null)
				{
					continue;
				}
				for (int j = 0; j < renderers.Length; j++)
				{
					Renderer renderer = renderers[j];
					if (!IsRendererLiveForFade(renderer))
					{
						continue;
					}
					liveRenderers++;
					if (!RendererCanDither(renderer))
					{
						return false;
					}
				}
			}
			return liveRenderers > 0;
		}

		/// <summary>
		/// True when every material on <paramref name="renderer"/> uses a shader
		/// from <see cref="DitherCapableShaders"/>. Null material slots are
		/// allowed (they render nothing); a missing material array or an
		/// unknown shader disqualifies the renderer. Disabled / inactive
		/// renderers are filtered by the callers via
		/// <see cref="IsRendererLiveForFade"/>.
		/// </summary>
		private static bool RendererCanDither(Renderer renderer)
		{
			if (renderer == null)
			{
				return false;
			}
			// GetSharedMaterials(List) fills a reusable buffer: no per-call
			// Material[] allocation while sweeping thousands of renderers.
			SharedMaterialBuffer.Clear();
			renderer.GetSharedMaterials(SharedMaterialBuffer);
			if (SharedMaterialBuffer.Count == 0)
			{
				return false;
			}
			for (int k = 0; k < SharedMaterialBuffer.Count; k++)
			{
				Material material = SharedMaterialBuffer[k];
				if (material == null)
				{
					continue;
				}
				if (!ShaderCanDither(material.shader))
				{
					return false;
				}
			}
			return true;
		}

		/// <summary>
		/// Cached <see cref="DitherCapableShaders"/> membership for a shader
		/// object (null shaders can never dither).
		/// </summary>
		private static bool ShaderCanDither(Shader shader)
		{
			if (shader == null)
			{
				return false;
			}
			int shaderId = shader.GetInstanceID();
			bool canDither;
			if (DitherCapabilityByShader.TryGetValue(shaderId, out canDither))
			{
				return canDither;
			}
			canDither = DitherCapableShaders.Contains(shader.name);
			DitherCapabilityByShader[shaderId] = canDither;
			return canDither;
		}

		/// <summary>
		/// Runs <see cref="ApplyLodImprovementsToGroup"/> over every LODGroup
		/// under <paramref name="root"/>, inactive children included. Called from
		/// <see cref="Pickup"/> and <see cref="Collectable"/> so runtime-spawned
		/// boost charges, music/graffiti/movestyle collectibles and dynamic
		/// pickups get the same CrossFade + distance budget as the scene-placed
		/// props the stage sweep already handled.
		/// </summary>
		public static void ApplyLodImprovementsToHierarchy(GameObject root)
		{
			if (root == null)
			{
				return;
			}
			root.GetComponentsInChildren<LODGroup>(true, LodGroupBuffer);
			for (int i = 0; i < LodGroupBuffer.Count; i++)
			{
				bool upgradedNone;
				bool upgradedAnim;
				bool fadeInAdded;
				bool tightened;
				bool lifted;
				ApplyLodImprovementsToGroup(LodGroupBuffer[i], out upgradedNone, out upgradedAnim, out fadeInAdded, out tightened, out lifted);
			}
			LodGroupBuffer.Clear();
		}

		/// <summary>
		/// Distance in metres at which a LOD chain with the given
		/// <paramref name="screenRelativeHeight"/> stops being drawn, using
		/// Unity's own LOD maths
		/// (<c>distance = size * lodBias / (2 * tan(fov / 2) * srh)</c>, evaluated
		/// at the 64 degree reference FOV the budgets above are authored against).
		/// <para>
		/// Shared with <see cref="StageChunk"/>, whose Android pre-activation
		/// margin is derived from the furthest real child cull distance so a whole
		/// chunk always streams in before its props reach LOD0. Return 0 for
		/// degenerate inputs so callers can treat "no measurable distance" and
		/// "zero distance" the same way.
		/// </para>
		/// </summary>
		/// <param name="size"><see cref="LODGroup.size"/> of the group.</param>
		/// <param name="screenRelativeHeight">Screen-relative transition height of the last drawing LOD.</param>
		/// <param name="lodBias">Active <see cref="QualitySettings.lodBias"/>.</param>
		public static float ComputeLodCullDistance(float size, float screenRelativeHeight, float lodBias)
		{
			if (size <= MinUsableLodGroupSize || screenRelativeHeight <= MinUsableScreenRelativeHeight || lodBias <= 0f)
			{
				return 0f;
			}
			return (size * lodBias) / (ReferenceFovFactor * screenRelativeHeight);
		}

		/// <summary>
		/// Stage sweep: runs the per-group LOD improvements over every LODGroup
		/// in the freshly loaded scene and logs one summary line. Player-only.
		/// </summary>
		private void ApplyStageLodCrossfadeWidth(Scene scene)
		{
			if (!scene.IsValid() || !scene.isLoaded)
			{
				return;
			}
			int upgradedNone = 0;
			int upgradedAnim = 0;
			int fadeInAdded = 0;
			int tightened = 0;
			int lifted = 0;
			int total = 0;
			scene.GetRootGameObjects(RootBuffer);
			for (int r = 0; r < RootBuffer.Count; r++)
			{
				GameObject root = RootBuffer[r];
				if (root == null)
				{
					continue;
				}
				root.GetComponentsInChildren<LODGroup>(true, LodGroupBuffer);
				for (int i = 0; i < LodGroupBuffer.Count; i++)
				{
					total++;
					bool upgradedNoneThis;
					bool upgradedAnimThis;
					bool fadeInAddedThis;
					bool tightenedThis;
					bool liftedThis;
					ApplyLodImprovementsToGroup(LodGroupBuffer[i], out upgradedNoneThis, out upgradedAnimThis, out fadeInAddedThis, out tightenedThis, out liftedThis);
					if (upgradedNoneThis)
					{
						upgradedNone++;
					}
					if (upgradedAnimThis)
					{
						upgradedAnim++;
					}
					if (fadeInAddedThis)
					{
						fadeInAdded++;
					}
					if (tightenedThis)
					{
						tightened++;
					}
					if (liftedThis)
					{
						lifted++;
					}
				}
				LodGroupBuffer.Clear();
			}
			RootBuffer.Clear();
			if (total > 0)
			{
				Debug.Log($"[Android] lod: upgraded {upgradedNone} None->CrossFade, animatedCF {upgradedAnim}, fadeIn {fadeInAdded}, tightened {tightened} / lifted {lifted} ({total} total) in {scene.name}");
			}
		}

		/// <summary>
		/// Furthest distance (metres) a <see cref="DynamicBone"/> chain is still
		/// simulated at. Authored chains default to 20 m; 14 m keeps the player
		/// and every character the handheld camera can actually resolve fully
		/// animated while dropping Verlet simulation for crowd actors that are
		/// off the horizon anyway.
		/// </summary>
		private const float DynamicBoneMaxDistance = 14f;

		/// <summary>Case-insensitive substring that identifies PoliceTube scenery rigs.</summary>
		private const string PoliceTubeNameToken = "PoliceTube";

		/// <summary>
		/// Name fragments that mean "this hierarchy belongs to a sequence, a
		/// character, a boss or the UI", i.e. an animator whose transform writes
		/// gameplay code may read while it is off camera. SequenceHandler
		/// force-sets AlwaysAnimate on exactly this class of rig, so they are
		/// never touched here.
		/// </summary>
		private static readonly string[] UnsafeHierarchyNameTokens =
		{
			"Story",
			"Sequence",
			"Cutscene",
			"Boss",
			"Phone",
			"Menu"
		};

		/// <summary>
		/// GPU bandwidth pass (Pass 2 / A6 + A7). For every camera in
		/// <paramref name="scene"/> that renders straight to the backbuffer:
		/// <list type="bullet">
		/// <item><see cref="Camera.allowHDR"/> is turned off. PostProcessing v2
		/// picks its working format from exactly this flag
		/// (<c>m_Camera.allowHDR ? defaultHDRRenderTextureFormat :
		/// RenderTextureFormat.Default</c>), so clearing it swaps the RGBA16F
		/// intermediate every full-screen PPv2 pass reads and writes for RGBA8 —
		/// half the bytes per pixel per pass on a bandwidth-bound tiled mobile
		/// GPU.</item>
		/// <item><see cref="UnityEngine.Rendering.PostProcessing.PostProcessLayer.stopNaNPropagation"/>
		/// is turned off, which drops the unconditional NaN-sanitising
		/// full-screen blit. Nothing in this project ever writes NaN into the
		/// colour buffer (and with HDR off the source format is not floating
		/// point, so the layer already skips the pass).</item>
		/// </list>
		/// Cameras that render into a <see cref="RenderTexture"/> are deliberately
		/// skipped: the 3D map camera (Mapcontroller), the phone cameras
		/// (PlayerPhoneCameras), the graffiti close-up camera (GraffitiGame) and
		/// the GPU sun-occlusion camera (SunFlareGPU) all resolve their own
		/// targets and keep their authored formats. The gameplay
		/// <see cref="UnityEngine.Rendering.PostProcessing.PostProcessLayer"/>
		/// itself is left enabled — phone code swaps its profile at runtime — so
		/// every effect stays wired exactly as authored; only the working colour
		/// format changes.
		/// <para>
		/// The <c>stopNaNPropagation</c> loop carries the same RT-camera guard as
		/// the HDR loop: a <see cref="UnityEngine.Rendering.PostProcessing.PostProcessLayer"/>
		/// sitting on a camera with <c>targetTexture != null</c> (or on a phone
		/// camera by name/hierarchy, see <see cref="IsPhoneRenderCamera"/>) keeps
		/// NaN protection. <c>PlayerPhoneCameras</c> assigns
		/// <c>CameraTexture</c> to both <c>rearCamera</c>/<c>frontCamera</c> in
		/// <c>Awake</c> (so the RT guard already covers the steady state), and the
		/// name/hierarchy guard covers the window before <c>Awake</c> runs — the
		/// HDR loop now carries that same name/hierarchy guard, because a phone
		/// camera whose <c>targetTexture</c> has not been assigned yet (a
		/// re-instantiated phone rig before its <c>Awake</c>) would otherwise lose
		/// HDR and never get it back. Zero gameplay cost: phone cameras are
		/// inactive during gameplay.
		/// </para>
		/// </summary>
		private void ApplyStageRenderingOptimizations(Scene scene)
		{
			if (!scene.IsValid() || !scene.isLoaded)
			{
				return;
			}
			scene.GetRootGameObjects(RootBuffer);
			ApplyRenderingOptimizationsToRoots(RootBuffer, scene.name);
			RootBuffer.Clear();
		}

		/// <summary>
		/// Camera / PostProcessLayer body of
		/// <see cref="ApplyStageRenderingOptimizations"/> over an explicit root
		/// list, so the runtime-spawned gameplay camera rig can be swept without
		/// re-walking the whole stage (see <see cref="OnStageInitialized"/>).
		/// </summary>
		/// <param name="roots">Roots to sweep (scene roots or runtime-spawned roots).</param>
		/// <param name="label">Scene/label used in the summary log line.</param>
		private void ApplyRenderingOptimizationsToRoots(List<GameObject> roots, string label)
		{
			int hdrCount = 0;
			int nanCount = 0;
			for (int r = 0; r < roots.Count; r++)
			{
				GameObject root = roots[r];
				if (root == null)
				{
					continue;
				}
				root.GetComponentsInChildren<Camera>(true, CameraBuffer);
				for (int i = 0; i < CameraBuffer.Count; i++)
				{
					Camera camera = CameraBuffer[i];
					if (camera == null)
					{
						continue;
					}
					// targetTexture != null means an off-screen render (map, phone,
					// graffiti close-up, sun occlusion): leave its HDR format alone.
					// The phone name/hierarchy guard covers the window before
					// PlayerPhoneCameras.Awake has assigned CameraTexture.
					if (!camera.allowHDR || camera.targetTexture != null || IsPhoneRenderCamera(camera))
					{
						continue;
					}
					camera.allowHDR = false;
					hdrCount++;
				}
				CameraBuffer.Clear();
				root.GetComponentsInChildren<UnityEngine.Rendering.PostProcessing.PostProcessLayer>(true, PpLayerBuffer);
				for (int i = 0; i < PpLayerBuffer.Count; i++)
				{
					UnityEngine.Rendering.PostProcessing.PostProcessLayer layer = PpLayerBuffer[i];
					if (layer == null || !layer.stopNaNPropagation)
					{
						continue;
					}
					// Match the HDR loop: never touch an RT-camera layer, and never
					// touch the phone Filter_DOF layer (see IsPhoneRenderCamera).
					Camera layerCamera = layer.GetComponent<Camera>();
					if (layerCamera != null && (layerCamera.targetTexture != null || IsPhoneRenderCamera(layerCamera)))
					{
						continue;
					}
					layer.stopNaNPropagation = false;
					nanCount++;
				}
				PpLayerBuffer.Clear();
			}
			Debug.Log($"[Android] render: allowHDR=false on {hdrCount} cameras, stopNaN=false on {nanCount} PPv2 layers in {label}");
		}

		/// <summary>
		/// True when <paramref name="cam"/> is a phone render camera
		/// (<c>rearCamera</c> / <c>frontCamera</c> owned by
		/// <see cref="PlayerPhoneCameras"/>, or a <c>phoneInHand</c>-style RT
		/// camera). <c>PlayerPhoneCameras.Awake</c> assigns
		/// <c>CameraTexture</c> to both cameras unconditionally, so the
		/// <c>targetTexture != null</c> guard already covers the steady state;
		/// this name/hierarchy guard covers the window before <c>Awake</c> runs
		/// (or any RT camera whose texture is assigned later).
		/// </summary>
		private static bool IsPhoneRenderCamera(Camera cam)
		{
			if (cam == null || cam.gameObject == null)
			{
				return false;
			}
			string name = cam.gameObject.name;
			if (name.IndexOf("frontCamera", StringComparison.OrdinalIgnoreCase) >= 0
				|| name.IndexOf("rearCamera", StringComparison.OrdinalIgnoreCase) >= 0
				|| name.IndexOf("phoneInHand", StringComparison.OrdinalIgnoreCase) >= 0)
			{
				return true;
			}
			return cam.GetComponentInParent<PlayerPhoneCameras>(true) != null;
		}

		/// <summary>
		/// Zero-visual-loss renderer probe / motion-vector sweep. Verified across
		/// all 8 stages and all 46 gameplay shaders: 0
		/// <see cref="LightProbeGroup"/>s, 0 <see cref="ReflectionProbe"/>s, 0
		/// motion-vector cameras, and 0 references to <c>ShadeSH9</c> /
		/// <c>unity_SH</c> / <c>unity_SpecCube</c> / <c>_MotionVectors</c> in any
		/// shader — yet <c>tower</c> ships ~13.3k renderers with
		/// <c>lightProbeUsage = BlendProbes</c> /
		/// <c>reflectionProbeUsage = BlendProbes</c> and ~13.6k with
		/// <c>motionVectorGenerationMode = Object</c>. Every one of those pays
		/// per-frame probe bookkeeping and motion-vector Felix work for inputs
		/// that can never contribute.
		/// <para>
		/// Renderer overhead and shadow-caster pruning are the SAME walk over the
		/// same renderers, so they now share <see cref="ApplyRendererOptimizationsToRoots"/>
		/// (one <c>GetComponentsInChildren&lt;Renderer&gt;</c> per root instead of
		/// two full sweeps of every stage renderer). Uses the same
		/// root-enumeration pattern as the other sweeps (no global
		/// <c>FindObjectsOfType</c>), and is idempotent: a second sweep of the
		/// same scene reports zeros and changes nothing.
		/// </para>
		/// </summary>
		/// <param name="scene">Streamed stage scene to sweep.</param>
		private void ApplyStageRendererOptimizations(Scene scene)
		{
			if (!scene.IsValid() || !scene.isLoaded)
			{
				return;
			}
			scene.GetRootGameObjects(RootBuffer);
			ApplyRendererOptimizationsToRoots(RootBuffer, scene.name);
			RootBuffer.Clear();
		}

		/// <summary>
		/// Shader names that can never contribute a useful shadow. Every one of
		/// them either has no <c>LightMode = ShadowCaster</c> pass at all (so the
		/// shadow map already draws nothing for it) or is a decal / glow /
		/// transparent overlay whose "shadow" would be the whole quad.
		/// <para>
		/// Matched against the shader a material already references (never
		/// <c>Shader.Find</c>), so a stage can only ever lose casters it actually
		/// ships.
		/// </para>
		/// </summary>
		private static readonly HashSet<string> NonShadowCastingShaderNames = new HashSet<string>
		{
			"Reptile/Light",
			"Reptile/collectableShineShader",
			"Reptile/MarkerShine",
			"Unlit/MarkerShineShader",
			"Reptile/Unlit/ED Swirl",
			"Reptile/Unlit/Empty ED Swirl",
			"Unlit/SwirlShader",
			"Unlit/DreamSwirlShader",
			"Reptile/SunFlareReplacement",
			"Reptile/SunFlareSimple",
			"Reptile/Sprite Sheet Animation",
			"Easy Decal/Unlit/ED Alpha",
			"Easy Decal/ED Standard (Metallic, Vertex Alpha, Cutoff)",
			"Reptile/Ambient Environment Glass",
			"Reptile/Ambient Environment Transparent",
			"Reptile/Ambient Environment Decal",
			// Full-bleed / additive effect surfaces that must never enter the
			// shadow caster list: the water plane (a stage-wide translucent
			// surface), the Osaka fog dome, the Osaka blink overlay, the
			// panoramic skybox (a 500 m inverted sphere — if it ever got
			// submitted it would shadow the entire world) and the
			// always-visible billboard shader.
			"Reptile/Water",
			"Reptile/Osaka Fog",
			"Reptile/Osaka Blink",
			"Reptile/Skybox/Panoramic",
			"Reptile/AlwaysVisible"
		};

		/// <summary>
		/// Case-insensitive substrings that also identify a non-shadow-casting
		/// effect shader. Catches the per-stage copies of the graffiti swirls,
		/// marker shines, glows, flare quads, decals, glass / transparent
		/// overlays and boost-charge materials without having to enumerate every
		/// variant.
		/// </summary>
		private static readonly string[] NonShadowCastingShaderTokens =
		{
			"Swirl",
			"Shine",
			"Glow",
			"Flare",
			"Decal",
			"Glass",
			"Transparent",
			"BoostCharge"
		};

		/// <summary>Unity built-in effect shader families that never cast.</summary>
		private static readonly string[] NonShadowCastingShaderPrefixes =
		{
			"Particles/",
			"Sprites/"
		};

		/// <summary>
		/// A LODGroup smaller than this is invisible clutter at shadow-map
		/// resolution (a 0.5 m bottle is sub-pixel in every cascade), so its
		/// casters are dropped unless the group belongs to a character, vehicle
		/// or pickup.
		/// </summary>
		private const float TinyPropShadowMaxSize = 0.65f;

		/// <summary>
		/// Lower bound of the tiny-prop shadow band. Anything at or below this is a
		/// zero / never-initialised <see cref="Renderer.bounds"/> (a disabled mesh,
		/// an unassigned mesh or a placeholder), NOT a genuinely tiny prop, so the
		/// non-LOD prune must never touch it.
		/// </summary>
		private const float TinyPropShadowMinSize = 0.001f;

		/// <summary>
		/// Merged renderer pass: renderer overhead (probe / motion-vector
		/// pruning), shadow-caster pruning, off-screen skinning and tiny-prop
		/// caster pruning, over an explicit list of roots.
		/// <list type="bullet">
		/// <item><c>lightProbeUsage = Off</c>, <c>reflectionProbeUsage = Off</c>
		/// and <c>motionVectorGenerationMode = ForceNoMotion</c>. The three
		/// properties live on the base <see cref="Renderer"/> class in 2021.3, so
		/// <see cref="ParticleSystemRenderer"/>, <see cref="TrailRenderer"/> and
		/// <see cref="LineRenderer"/> are safe to include (their probe/motion
		/// inputs are unused for the same reason).</item>
		/// <item>Renderers whose every material is a non-shadow-casting effect
		/// shader (see <see cref="NonShadowCastingShaderNames"/> /
		/// <see cref="NonShadowCastingShaderTokens"/>) or that belong to a
		/// <see cref="Pickup"/> / <see cref="Collectable"/> stop being submitted
		/// to the shadow caster list. Audit C counted ~450 of these in Brink
		/// Terminal alone (237 boost charges, 61 marker shines, 61 ED swirls, 12
		/// collectable shines, 28 glass/decal/transparent overlays) — a quarter of
		/// the stage's casters, with zero visual loss: none of them owns a
		/// ShadowCaster pass, so nothing was drawn for them anyway, only the
		/// per-frame caster-list work and the per-cascade culling was paid.</item>
		/// <item>Sub-<see cref="TinyPropShadowMaxSize"/> props (bottles, cans,
		/// small debris) stop casting too, unless the group is a character,
		/// vehicle or pickup — both inside a <see cref="LODGroup"/> (sized by
		/// <see cref="LODGroup.size"/>) and, as of Pass 9 / R4, standalone
		/// <see cref="MeshRenderer"/> props with no LODGroup at all (sized by
		/// <see cref="Renderer.bounds"/>; see <see cref="IsTinyNonLodProp"/>).</item>
		/// <item><see cref="SkinnedMeshRenderer.updateWhenOffscreen"/> is cleared on
		/// non-story ambient rigs, which stops Unity re-skinning a crowd mesh that
		/// no camera can see (Osaka ships six such rigs).</item>
		/// </list>
		/// Both live callers (the scene sweep and the runtime-root sweep in
		/// <see cref="OnStageInitialized"/>) share this implementation, and every
		/// type lands in a reusable static buffer instead of a fresh array.
		/// Idempotent: only renderers that are still casting / still animation-bound
		/// are touched, so a second sweep reports zeros and changes nothing.
		/// Track A / A4 (2026-12-16): the sub-pixel tiny-prop and floating
		/// Pickup / Collectable caster prunes run on EVERY tier including Ultra
		/// (same visual quality: those casters are sub-pixel at shadowmap
		/// resolution or read as stray dark blobs, not grounded shadows).
		/// Ultra's full PC-parity LOD draw distances, DynamicBone simulation
		/// distance and per-layer cull distances live in other sweeps and are
		/// untouched.
		/// </summary>
		/// <param name="roots">Roots to sweep (scene roots or runtime-spawned roots).</param>
		/// <param name="label">Scene/label used in the summary log lines.</param>
		private void ApplyRendererOptimizationsToRoots(List<GameObject> roots, string label)
		{
			// Track A / A4 (2026-12-16): every prune below runs on ALL tiers
			// including Ultra — sub-pixel tiny props and floating Pickup /
			// Collectable markers are dropped regardless of quality level (no
			// visible difference; Ultra keeps full LOD draw-distance / DynamicBone
			// / per-layer cull parity, which live in separate sweeps).
			int changed = 0;
			int pruned = 0;
			int tinyNonLodProps = 0;
			int smrFixed = 0;
			for (int r = 0; r < roots.Count; r++)
			{
				GameObject root = roots[r];
				if (root == null)
				{
					continue;
				}
				// ONE renderer walk for both the overhead flags and the
				// effect-shader caster pruning (previously two full sweeps).
				root.GetComponentsInChildren<Renderer>(true, RendererBuffer);
				for (int i = 0; i < RendererBuffer.Count; i++)
				{
					Renderer renderer = RendererBuffer[i];
					if (renderer == null)
					{
						continue;
					}
					bool touched = false;
					if (renderer.lightProbeUsage != LightProbeUsage.Off)
					{
						renderer.lightProbeUsage = LightProbeUsage.Off;
						touched = true;
					}
					if (renderer.reflectionProbeUsage != ReflectionProbeUsage.Off)
					{
						renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
						touched = true;
					}
					if (renderer.motionVectorGenerationMode != MotionVectorGenerationMode.ForceNoMotion)
					{
						renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
						touched = true;
					}
					if (touched)
					{
						changed++;
					}
					if (renderer.shadowCastingMode != ShadowCastingMode.Off && IsNonShadowCastingRenderer(renderer))
					{
						renderer.shadowCastingMode = ShadowCastingMode.Off;
						pruned++;
					}
					else if (renderer.shadowCastingMode != ShadowCastingMode.Off && IsTinyNonLodProp(renderer))
					{
						// R4: the same < TinyPropShadowMaxSize rule the LODGroup
						// branch applies, for the tiny props that ship NO LODGroup
						// (Brink Terminal keeps 79 of them casting: 61 PROC_PLANE,
						// 8 SGSticker, door handles, debris). A4 (2026-12-16):
						// runs on Ultra too (sub-pixel at shadowmap resolution).
						renderer.shadowCastingMode = ShadowCastingMode.Off;
						pruned++;
						tinyNonLodProps++;
					}
				}
				RendererBuffer.Clear();
				// Boost charges, music / graffiti / movestyle markers: their cast
				// shadow reads as a stray dark blob floating over the road. Walked
				// from the Pickup / Collectable components (a few hundred) instead
				// of asking every renderer in the stage for an ancestor, which keeps
				// this a two-pass O(n) sweep instead of O(n * depth).
				// A4 (2026-12-16): runs on EVERY tier including Ultra — these are
				// floating pickup graphics, never a grounded shadow.
				root.GetComponentsInChildren<Pickup>(true, PickupBuffer);
				for (int i = 0; i < PickupBuffer.Count; i++)
				{
					Pickup pickup = PickupBuffer[i];
					if (pickup != null)
					{
						pruned += DisableShadowCastingOnHierarchy(pickup.gameObject);
					}
				}
				PickupBuffer.Clear();
				root.GetComponentsInChildren<Collectable>(true, CollectableBuffer);
				for (int i = 0; i < CollectableBuffer.Count; i++)
				{
					Collectable collectable = CollectableBuffer[i];
					if (collectable != null)
					{
						pruned += DisableShadowCastingOnHierarchy(collectable.gameObject);
					}
				}
				CollectableBuffer.Clear();
				root.GetComponentsInChildren<SkinnedMeshRenderer>(true, SmrBuffer);
				for (int i = 0; i < SmrBuffer.Count; i++)
				{
					SkinnedMeshRenderer skinnedMeshRenderer = SmrBuffer[i];
					if (skinnedMeshRenderer == null || !skinnedMeshRenderer.updateWhenOffscreen)
					{
						continue;
					}
					if (!IsSafeOffscreenSkinningRig(skinnedMeshRenderer.transform))
					{
						continue;
					}
					skinnedMeshRenderer.updateWhenOffscreen = false;
					smrFixed++;
				}
				SmrBuffer.Clear();
				// A4 (2026-12-16): sub-TinyPropShadowMaxSize LOD groups stop casting
				// on EVERY tier including Ultra (sub-pixel at shadowmap resolution).
				root.GetComponentsInChildren<LODGroup>(true, LodGroupBuffer);
				for (int i = 0; i < LodGroupBuffer.Count; i++)
				{
					LODGroup lodGroup = LodGroupBuffer[i];
					if (lodGroup == null || lodGroup.size >= TinyPropShadowMaxSize)
					{
						continue;
					}
					if (IsCharacterVehicleOrPickupRig(lodGroup.transform))
					{
						continue;
					}
					LOD[] lods = lodGroup.GetLODs();
					if (lods == null)
					{
						continue;
					}
					for (int l = 0; l < lods.Length; l++)
					{
						Renderer[] renderers = lods[l].renderers;
						if (renderers == null)
						{
							continue;
						}
						for (int j = 0; j < renderers.Length; j++)
						{
							Renderer renderer = renderers[j];
							if (renderer == null || renderer.shadowCastingMode == ShadowCastingMode.Off)
							{
								continue;
							}
							renderer.shadowCastingMode = ShadowCastingMode.Off;
							pruned++;
						}
					}
				}
				LodGroupBuffer.Clear();
			}
			Debug.Log($"[Android] shadows-opt: disabled casting on {pruned} non-shadow renderers " +
				$"({tinyNonLodProps} tiny non-LOD props), cleared updateWhenOffscreen on {smrFixed} SMRs in {label}");
			Debug.Log($"[Android] renderers-opt: disabled unused LightProbe/ReflectionProbe/MotionVectors on {changed} renderers in {label}");
		}

		/// <summary>
		/// True when <paramref name="renderer"/> is a tiny, non-LOD, non-character
		/// scene prop whose shadow cannot be resolved even in the tightest cascade.
		/// <para>
		/// This is the non-LOD twin of the <see cref="TinyPropShadowMaxSize"/>
		/// LODGroup rule above, restricted to <see cref="MeshRenderer"/> so skinned
		/// rigs (pedestrians, story characters) are never considered, and it skips:
		/// </para>
		/// <list type="bullet">
		/// <item>renderers that belong to ANY <see cref="LODGroup"/> — the LOD branch
		/// already owns them, sized or not;</item>
		/// <item>characters, vehicles and pickups
		/// (<see cref="IsCharacterVehicleOrPickupRig"/> plus the <see cref="Car"/>
		/// root: every car panel, mirror and wheel keeps its shadow — a car body
		/// alone is 228 movers in Brink Terminal);</item>
		/// <item><see cref="Renderer.isPartOfStaticBatch"/> renderers, whose
		/// <see cref="Renderer.bounds"/> is the combined batch AABB and whose
		/// casting state is not per-renderer anyway;</item>
		/// <item>zero / uninitialised bounds
		/// (<see cref="TinyPropShadowMinSize"/>), so a disabled or mesh-less
		/// renderer is never mistaken for a tiny prop.</item>
		/// </list>
		/// </summary>
		private static bool IsTinyNonLodProp(Renderer renderer)
		{
			if (!(renderer is MeshRenderer) || renderer.isPartOfStaticBatch)
			{
				return false;
			}
			Vector3 size = renderer.bounds.size;
			float maxSize = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
			if (maxSize <= TinyPropShadowMinSize || maxSize >= TinyPropShadowMaxSize)
			{
				return false;
			}
			Transform tf = renderer.transform;
			if (tf.GetComponentInParent<LODGroup>(true) != null)
			{
				return false;
			}
			if (IsCharacterVehicleOrPickupRig(tf) || tf.GetComponentInParent<Car>(true) != null)
			{
				return false;
			}
			return true;
		}

		/// <summary>
		/// Turns shadow casting off for every renderer under
		/// <paramref name="root"/> that still casts, returning how many were
		/// changed.
		/// </summary>
		private static int DisableShadowCastingOnHierarchy(GameObject root)
		{
			int changed = 0;
			root.GetComponentsInChildren<Renderer>(true, ShadowHierarchyRendererBuffer);
			for (int i = 0; i < ShadowHierarchyRendererBuffer.Count; i++)
			{
				Renderer renderer = ShadowHierarchyRendererBuffer[i];
				if (renderer == null || renderer.shadowCastingMode == ShadowCastingMode.Off)
				{
					continue;
				}
				renderer.shadowCastingMode = ShadowCastingMode.Off;
				changed++;
			}
			ShadowHierarchyRendererBuffer.Clear();
			return changed;
		}

		/// <summary>
		/// True when EVERY non-null material on <paramref name="renderer"/>
		/// resolves to a non-shadow-casting shader (and at least one does). A
		/// renderer mixing — say — a cel character material with a decal overlay
		/// is therefore left untouched.
		/// </summary>
		private static bool IsNonShadowCastingRenderer(Renderer renderer)
		{
			SharedMaterialBuffer.Clear();
			renderer.GetSharedMaterials(SharedMaterialBuffer);
			bool anyShader = false;
			for (int i = 0; i < SharedMaterialBuffer.Count; i++)
			{
				Material material = SharedMaterialBuffer[i];
				if (material == null)
				{
					continue;
				}
				Shader shader = material.shader;
				if (shader == null)
				{
					continue;
				}
				anyShader = true;
				if (!ShaderIsNonShadowCasting(shader))
				{
					return false;
				}
			}
			return anyShader;
		}

		/// <summary>
		/// Cached <see cref="IsNonShadowCastingShaderName"/> result for a shader
		/// object.
		/// </summary>
		private static bool ShaderIsNonShadowCasting(Shader shader)
		{
			int shaderId = shader.GetInstanceID();
			bool nonShadowCasting;
			if (NonShadowCastingByShader.TryGetValue(shaderId, out nonShadowCasting))
			{
				return nonShadowCasting;
			}
			nonShadowCasting = IsNonShadowCastingShaderName(shader.name);
			NonShadowCastingByShader[shaderId] = nonShadowCasting;
			return nonShadowCasting;
		}

		/// <summary>Name classification for <see cref="IsNonShadowCastingRenderer"/>.</summary>
		private static bool IsNonShadowCastingShaderName(string shaderName)
		{
			if (string.IsNullOrEmpty(shaderName))
			{
				return false;
			}
			if (NonShadowCastingShaderNames.Contains(shaderName))
			{
				return true;
			}
			for (int i = 0; i < NonShadowCastingShaderPrefixes.Length; i++)
			{
				if (shaderName.StartsWith(NonShadowCastingShaderPrefixes[i], StringComparison.Ordinal))
				{
					return true;
				}
			}
			for (int i = 0; i < NonShadowCastingShaderTokens.Length; i++)
			{
				if (shaderName.IndexOf(NonShadowCastingShaderTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>
		/// True for characters, vehicles and pickups — the rigs whose tiny-LOD
		/// shadows must never be pruned.
		/// </summary>
		private static bool IsCharacterVehicleOrPickupRig(Transform tf)
		{
			if (tf.GetComponentInChildren<SkinnedMeshRenderer>(true) != null)
			{
				return true;
			}
			return tf.GetComponentInParent<StreetLife>(true) != null
				|| tf.GetComponentInParent<Player>(true) != null
				|| tf.GetComponentInParent<CharacterVisual>(true) != null
				|| tf.GetComponentInParent<BasicEnemy>(true) != null
				|| tf.GetComponentInParent<MoveObject>(true) != null
				|| tf.GetComponentInParent<Pickup>(true) != null
				|| tf.GetComponentInParent<Collectable>(true) != null;
		}

		/// <summary>
		/// True for a skinned rig whose <see cref="SkinnedMeshRenderer.updateWhenOffscreen"/>
		/// may be cleared: anything that is not the player, a story character, an
		/// enemy, a sequence/Timeline rig, a camera or the UI. Crowd pedestrians and
		/// ambient NPCs qualify; the bound freeze is invisible because the same
		/// rigs already run
		/// <see cref="AnimatorCullingMode.CullUpdateTransforms"/>.
		/// </summary>
		private static bool IsSafeOffscreenSkinningRig(Transform tf)
		{
			if (tf.GetComponentInParent<Player>(true) != null
				|| tf.GetComponentInParent<CharacterVisual>(true) != null
				|| tf.GetComponentInParent<BasicEnemy>(true) != null
				|| tf.GetComponentInParent<PlayableDirector>(true) != null
				|| tf.GetComponentInParent<Camera>(true) != null)
			{
				return false;
			}
			for (Transform node = tf; node != null; node = node.parent)
			{
				string objectName = node.gameObject.name;
				for (int i = 0; i < UnsafeHierarchyNameTokens.Length; i++)
				{
					if (objectName.IndexOf(UnsafeHierarchyNameTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
					{
						return false;
					}
				}
				// "UI" is matched case-sensitively only (see IsSafeAmbientAnimator).
				if (objectName.IndexOf("UI", StringComparison.Ordinal) >= 0)
				{
					return false;
				}
			}
			return true;
		}

		/// <summary>
		/// Ambient animation cost pass (Pass 2 / A5 + B1):
		/// <list type="bullet">
		/// <item>Every <see cref="DynamicBone"/> chain still simulated out to more
		/// than <see cref="DynamicBoneMaxDistance"/> is pulled in to 14 m on
		/// High/Medium/Low/Custom (skipped on Ultra, which keeps the authored
		/// 20 m simulation distance). The chain only stops simulating past that
		/// radius (<c>m_DistantDisabled</c>), so the player and every nearby
		/// character keep 100% hair/cloth motion.</item>
		/// <item>Clearly idle ambient rigs are switched off
		/// <see cref="AnimatorCullingMode.AlwaysAnimate"/>. Crowd pedestrians /
		/// birds owned by a <see cref="StreetLifeCluster"/> go all the way to
		/// <see cref="AnimatorCullingMode.CullCompletely"/> (no skinning, no
		/// transform writes, no state-machine evaluation while off camera — the
		/// cluster already deactivates and re-activates the whole rig, so nothing
		/// reads a stale pose); PoliceTube scenery props keep
		/// <see cref="AnimatorCullingMode.CullUpdateTransforms"/> because they are
		/// scene-placed and their bones are never re-seeded on wake.</item>
		/// <item>Legacy <see cref="Animation"/> components on a
		/// <see cref="Pickup"/> are switched to
		/// <see cref="AnimationCullingType.BasedOnRenderers"/> so a collected /
		/// off-screen marker stops sampling its clips.</item>
		/// </list>
		/// </summary>
		private void ApplyStageAnimationOptimizations(Scene scene)
		{
			if (!scene.IsValid() || !scene.isLoaded)
			{
				return;
			}
			scene.GetRootGameObjects(RootBuffer);
			ApplyAnimationOptimizationsToRoots(RootBuffer, scene.name);
			RootBuffer.Clear();
		}

		/// <summary>
		/// Animation body of <see cref="ApplyStageAnimationOptimizations"/> over an
		/// explicit root list (the player and its DynamicBones are spawned after
		/// the scene load, see <see cref="OnStageInitialized"/>).
		/// </summary>
		/// <param name="roots">Roots to sweep (scene roots or runtime-spawned roots).</param>
		/// <param name="label">Scene/label used in the summary log line.</param>
		private void ApplyAnimationOptimizationsToRoots(List<GameObject> roots, string label)
		{
			// Ultra (quality level 0) = PC parity: keep the authored 20 m
			// DynamicBone simulation distance instead of pulling chains in to
			// 14 m. The mobile cap stays on High/Medium/Low/Custom.
			bool isUltraQuality = QualitySettings.GetQualityLevel() == 0;
			int dbCount = 0;
			int animCount = 0;
			int pickupAnimCount = 0;
			for (int r = 0; r < roots.Count; r++)
			{
				GameObject root = roots[r];
				if (root == null)
				{
					continue;
				}
				if (!isUltraQuality)
				{
					root.GetComponentsInChildren<DynamicBone>(true, DynamicBoneBuffer);
					for (int i = 0; i < DynamicBoneBuffer.Count; i++)
					{
						DynamicBone dynamicBone = DynamicBoneBuffer[i];
						if (dynamicBone == null || dynamicBone.m_DistanceToObject <= DynamicBoneMaxDistance)
						{
							continue;
						}
						dynamicBone.m_DistanceToObject = DynamicBoneMaxDistance;
						dbCount++;
					}
					DynamicBoneBuffer.Clear();
				}
				root.GetComponentsInChildren<Animator>(true, AnimatorBuffer);
				for (int i = 0; i < AnimatorBuffer.Count; i++)
				{
					Animator animator = AnimatorBuffer[i];
					if (animator == null
						|| animator.runtimeAnimatorController == null
						|| animator.cullingMode != AnimatorCullingMode.AlwaysAnimate)
					{
						continue;
					}
					bool inStreetLifeCluster;
					if (!IsSafeAmbientAnimator(animator, out inStreetLifeCluster))
					{
						continue;
					}
					// Crowd rigs are fully deactivated by their cluster when they
					// stream out, so nothing can observe a frozen pose: CullCompletely
					// is safe and drops the whole evaluation cost. PoliceTube props
					// keep the milder mode.
					animator.cullingMode = inStreetLifeCluster
						? AnimatorCullingMode.CullCompletely
						: AnimatorCullingMode.CullUpdateTransforms;
					animCount++;
				}
				AnimatorBuffer.Clear();
				// Legacy Animation clips on pickups (boost charges / markers) are
				// sampled even while they are off camera until the culling type says
				// otherwise.
				root.GetComponentsInChildren<Pickup>(true, PickupBuffer);
				for (int i = 0; i < PickupBuffer.Count; i++)
				{
					Pickup pickup = PickupBuffer[i];
					if (pickup == null)
					{
						continue;
					}
					pickup.GetComponentsInChildren<Animation>(true, LegacyAnimationBuffer);
					for (int a = 0; a < LegacyAnimationBuffer.Count; a++)
					{
						Animation legacyAnimation = LegacyAnimationBuffer[a];
						if (legacyAnimation == null || legacyAnimation.cullingType == AnimationCullingType.BasedOnRenderers)
						{
							continue;
						}
						legacyAnimation.cullingType = AnimationCullingType.BasedOnRenderers;
						pickupAnimCount++;
					}
					LegacyAnimationBuffer.Clear();
				}
				PickupBuffer.Clear();
			}
			Debug.Log($"[Android] anim: DynamicBone dist->14m on {dbCount}, Animator CullUpdateTransforms/CullCompletely on {animCount} ambient rigs, Animation BasedOnRenderers on {pickupAnimCount} pickup clips in {label}");
		}

		/// <summary>
		/// True only for animators that are provably idle crowd / scenery: the
		/// rig lives under a <see cref="StreetLifeCluster"/> or is a PoliceTube
		/// prop, and nothing in its ancestor chain belongs to a sequence, a
		/// character, an enemy, a camera or the UI. Root motion rigs are refused
		/// as well: freezing transform writes on those would desync whatever
		/// mover drives them while they are off screen.
		/// </summary>
		/// <param name="animator">Candidate animator.</param>
		/// <param name="inStreetLifeCluster">
		/// True when the rig is owned by a <see cref="StreetLifeCluster"/> (i.e. a
		/// crowd pedestrian / bird that may be culled completely), false for
		/// PoliceTube scenery.
		/// </param>
		private static bool IsSafeAmbientAnimator(Animator animator, out bool inStreetLifeCluster)
		{
			inStreetLifeCluster = animator.GetComponentInParent<StreetLifeCluster>(true) != null;
			if (!inStreetLifeCluster
				&& animator.gameObject.name.IndexOf(PoliceTubeNameToken, StringComparison.OrdinalIgnoreCase) < 0)
			{
				return false;
			}
			if (animator.applyRootMotion
				|| animator.GetComponentInParent<PlayableDirector>(true) != null
				|| animator.GetComponentInParent<Player>(true) != null
				|| animator.GetComponentInParent<CharacterVisual>(true) != null
				|| animator.GetComponentInParent<BasicEnemy>(true) != null
				|| animator.GetComponentInParent<Camera>(true) != null)
			{
				return false;
			}
			for (Transform tf = animator.transform; tf != null; tf = tf.parent)
			{
				string objectName = tf.gameObject.name;
				for (int i = 0; i < UnsafeHierarchyNameTokens.Length; i++)
				{
					if (objectName.IndexOf(UnsafeHierarchyNameTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
					{
						return false;
					}
				}
				// "UI" is matched case-sensitively only: case-insensitively it
				// would also match Building, Guide, Quiet, ... and disable the
				// whole pass.
				if (objectName.IndexOf("UI", StringComparison.Ordinal) >= 0)
				{
					return false;
				}
			}
			return true;
		}
#endif

#if DEVELOPMENT_BUILD || UNITY_EDITOR
		/// <summary>
		/// Dev-builds-only probe tick. Compiled out of release players entirely —
		/// there is no per-frame managed callback left on this component at all
		/// once <see cref="ApplyVirtualInputComponentState"/> has parked it (or,
		/// for the Phase 5 overlay, when only the
		/// <see cref="LateUpdate"/> edge pump is needed).
		/// </summary>
		private void Update()
		{
			// NOTE (Pass 2 / A2): this used to mirror the pad connection state
			// into AndroidGamepadInput.LastConnectionState on EVERY frame. The
			// IsConnected getter calls Input.GetJoystickNames(), which allocates
			// a managed string[] every single frame just to look at it, and a
			// repo-wide audit shows nothing ever reads the mirrored field (the
			// frozen value was write-only). The per-frame poll (and its GC
			// garbage and JNI churn) is therefore removed; live connection
			// queries still work through AndroidGamepadInput.IsConnected.
			AndroidStickProbe.TickMaybeLog();
		}
#endif

		// Edge pump for the touch-overlay seam: PressButton/ReleaseButton are
		// one-frame pulses consumed via LateFrame. This LateUpdate runs last
		// ([DefaultExecutionOrder(1000)] on this component, after Core.LateUpdate's
		// OnLateUpdate fan-out), so every Update/FixedUpdate consumer has polled
		// first; LateFrame additionally preserves an edge injected after its
		// frame's consumers ran (seen-flag + frame stamp) instead of dropping it.
		private void LateUpdate()
		{
			VirtualAndroidInput.Shared.LateFrame();
		}

		private void OnApplicationPause(bool pauseStatus)
		{
			// Core.OnApplicationPause already flushes saves on pause; this hook only
			// guarantees the virtual-input side stays consistent if Core is torn
			// down. Held touch state is dropped (not just edges) so a button
			// held across backgrounding cannot stick on return.
			if (pauseStatus)
			{
				VirtualAndroidInput.Shared.ClearHeld();
			}
		}

		private void OnApplicationFocus(bool hasFocus)
		{
			if (!hasFocus)
			{
				VirtualAndroidInput.Shared.ClearHeld();
			}
		}
	}

	/// <summary>
	/// Boot helpers called from <see cref="Bootstrap"/> under
	/// <c>UNITY_ANDROID</c>. Kept static so the sequencing reads as one block.
	/// </summary>
	public static class AndroidBoot
	{
		public const string LifecycleGameObjectName = "AndroidLifecycle";

		/// <summary>Ensure the lifecycle owner exists before any scene work.</summary>
		public static void EnsureLifecycle()
		{
			if (UnityEngine.Object.FindObjectOfType<AndroidLifecycle>() == null)
			{
				new GameObject(LifecycleGameObjectName).AddComponent<AndroidLifecycle>();
			}
			else
			{
				AndroidLifecycle.ApplyAndroidAppSettings();
				AndroidLifecycle.AttachVirtualInput();
#if DEVELOPMENT_BUILD || UNITY_EDITOR
				// Log-only PP inventory probe: dev builds only (the class itself
				// is a no-op stub in release, see AndroidPostProcessAudit).
				AndroidPostProcessAudit.Attach();
#endif
			}
		}
	}

}
