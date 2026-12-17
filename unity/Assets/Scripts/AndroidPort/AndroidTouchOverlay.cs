#if UNITY_ANDROID
using System;
using System.Collections.Generic;
using Rewired;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Phase 5 / Step 2 — procedural multi-touch overlay for the Android player
	/// (APK-only: no AssetBundle or prefab edits).
	///
	/// The overlay owns a dedicated ScreenSpaceOverlay canvas (sortingOrder 400,
	/// above the gameplay HUD and below native menus / the setup screen) scaled
	/// 1920x1080 and wrapped in <see cref="AndroidSafeArea"/>. Every widget is a
	/// plain uGUI graphic implementing pointer interfaces and tracking its own
	/// <see cref="PointerEventData.pointerId"/> so simultaneous fingers work
	/// (move + camera + chorded buttons). Injected state goes through
	/// <see cref="VirtualAndroidInput.Shared"/> which <c>GameInput</c> merges
	/// over the physical gamepad.
	///
	/// Context modes (one group visible at a time):
	///   Gameplay  — floating left stick, right camera pad (direct pixel orbit),
	///               JUMP/BOOST/SLIDE, TRICK 1/2/3, SPRAY, STYLE, top
	///               PAUSE/PHONE/DANCE.
	///   Graffiti  — direct finger line-dragging across the spray targets
	///               (handled by GraffitiGame) + compact bottom-left stick
	///               (moveX/moveY) + top-right CANCEL pill.
	///   Phone     — D-Pad + SELECT/BACK/REMOVE/CLOSE.
	///   Sequence  — subtle SKIP pill (hold menuSkip=64 + tap menuConfirm=2).
	///   Menu      — tiny top-left BACK pill (menuCancel=3); native Unity UI
	///               buttons receive direct finger taps.
	///   Title     — invisible full-screen tap catcher that advances the
	///               "press any key" splash screen.
	///   CharacterSelect / Dance / Prompt — left-stick selection (menuX/menuY or
	///               moveX/moveY) with SELECT/CANCEL/PICK or OK buttons.
	///
	/// Auto-hide: <c>Mode.Auto</c> starts visible only when no physical gamepad
	/// is connected, hides the instant a physical control is used (clearing all
	/// virtual state), and re-appears when the user touches the screen. Every
	/// transition, background/focus loss, scene unload or context switch
	/// force-releases every pointer and clears the virtual input so no input
	/// can ever stay stuck.
	/// </summary>
	[DefaultExecutionOrder(-100)]
	public sealed class AndroidTouchOverlay : MonoBehaviour
	{
		private const int SortingOrder = 400;
		internal const float Deadzone = 0.10f;
		internal const float StickTravelRadius = 88f;
		internal const float StickBaseSize = 240f;
		internal const float StickKnobSize = 104f;
		internal const float StickBaseRadius = StickBaseSize * 0.5f;
		internal const float CameraPadGain = 30f;
		// Direct per-pixel camera orbit: at default in-game aim sensitivity a
		// 600 px swipe rotates the camera ~170 degrees; per-frame delta is
		// clamped so a fast flick stays responsive without teleporting.
		internal const float CameraOrbitPixelsToAxis = 0.45f;
		internal const float CameraOrbitMaxDeltaPixels = 140f;

		/// <summary>
		/// TOUCH-2: how often gamepad activity may poke the overlay off while the
		/// touch UI is already showing (30 Hz). The check is ~20 legacy Input reads,
		/// and a gamepad press must still hide the overlay instantly —
		/// <c>Input.anyKeyDown</c> short-circuits the throttle for exactly that case
		/// (keys/buttons), so the cadence only delays analog stick/trigger movement
		/// by at most one ~33 ms poll. When the overlay is hidden on a gamepad-only
		/// session, Update returns before this check (zero-poll short-circuit).
		/// </summary>
		private const float GamepadActivityPollInterval = 0.033f;

		private enum TouchContext
		{
			None = 0,
			Gameplay = 1,
			Graffiti = 2,
			Phone = 3,
			Sequence = 4,
			Title = 5,
			Menu = 6,
			CharacterSelect = 7,
			Dance = 8,
			Prompt = 9
		}

		/// <summary>
		/// True while a right-side touch drag is actively steering the gameplay
		/// camera. Read by <c>GameInput.IsInputSourceForAction</c> so
		/// GameplayCamera uses its direct frame-delta (mouse-orbit) path for
		/// touch drags instead of the clamped joystick-axis path.
		/// </summary>
		public static bool IsTouchCameraOrbitActive { get; private set; }

		private enum SceneKind
		{
			Other = 0,
			Bootstrap = 1,
			Intro = 2,
			Core = 3,
			MainMenu = 4,
			Credits = 5,
			Stage = 6
		}

		private sealed class GroupRef
		{
			public RectTransform root;
			public CanvasGroup canvasGroup;
		}

		private static AndroidTouchOverlay s_instance;
		private static TMP_FontAsset s_font;

		private GroupRef gameplayGroup;
		private GroupRef graffitiGroup;
		private GroupRef phoneGroup;
		private GroupRef sequenceGroup;
		private GroupRef menuGroup;
		private GroupRef titleGroup;
		private GroupRef characterSelectGroup;
		private GroupRef danceGroup;
		private GroupRef promptGroup;

		private readonly List<TouchButtonWidget> buttons = new List<TouchButtonWidget>(32);
		private readonly List<TouchStickWidget> sticks = new List<TouchStickWidget>(4);
		private readonly List<TouchCameraPadWidget> cameraPads = new List<TouchCameraPadWidget>(4);
		private readonly List<RectTransform> scaleRoots = new List<RectTransform>(10);
		private TouchButtonWidget[] buttonArray = new TouchButtonWidget[0];
		private TouchStickWidget[] stickArray = new TouchStickWidget[0];
		private TouchCameraPadWidget[] cameraPadArray = new TouchCameraPadWidget[0];
		private RectTransform[] scaleRootArray = new RectTransform[0];

		private TouchContext context = TouchContext.None;
		private TouchContext visibleContext = TouchContext.None;
		private int lastTitleTapFrame = -1;
		private int titleTapReleaseFrame = -1;
		private SceneKind sceneKind = SceneKind.Other;
		private bool touchModeActive;
		private bool built;
		private bool subscribed;
		private float nextGamepadPollTime;

		/// <summary>Create the persistent overlay once; no-op outside the Android player.</summary>
		public static void Install()
		{
			if (s_instance != null)
			{
				return;
			}
			GameObject host = new GameObject("BRC Android Touch Overlay");
			DontDestroyOnLoad(host);
			s_instance = host.AddComponent<AndroidTouchOverlay>();
		}

		/// <summary>Called by the options modal before it opens so held touches are released immediately.</summary>
		public static void SuspendForModal()
		{
			if (s_instance != null)
			{
				s_instance.SuspendInputsAndHide();
				s_instance.context = TouchContext.None;
			}
		}

		/// <summary>
		/// Deterministic touch exclusion for GraffitiGame's raw touch polling:
		/// returns true when <paramref name="fingerId"/> is owned by an active
		/// overlay widget or <paramref name="screenPosition"/> lies inside an
		/// active stick, camera pad or button. Zero-GC; returns false while the
		/// overlay is not built or hidden.
		/// </summary>
		public static bool IsTouchCapturedByOverlay(int fingerId, Vector2 screenPosition)
		{
			AndroidTouchOverlay overlay = s_instance;
			if (overlay == null || !overlay.built || overlay.visibleContext == TouchContext.None)
			{
				return false;
			}
			TouchStickWidget[] sticks = overlay.stickArray;
			for (int i = 0; i < sticks.Length; i++)
			{
				TouchStickWidget widget = sticks[i];
				if (widget == null || !widget.isActiveAndEnabled || !widget.gameObject.activeInHierarchy)
				{
					continue;
				}
				if (widget.PointerId == fingerId
					|| RectTransformUtility.RectangleContainsScreenPoint((RectTransform)widget.transform, screenPosition, null))
				{
					return true;
				}
			}
			TouchCameraPadWidget[] pads = overlay.cameraPadArray;
			for (int i = 0; i < pads.Length; i++)
			{
				TouchCameraPadWidget widget = pads[i];
				if (widget == null || !widget.isActiveAndEnabled || !widget.gameObject.activeInHierarchy)
				{
					continue;
				}
				if (widget.PointerId == fingerId
					|| RectTransformUtility.RectangleContainsScreenPoint((RectTransform)widget.transform, screenPosition, null))
				{
					return true;
				}
			}
			TouchButtonWidget[] buttons = overlay.buttonArray;
			for (int i = 0; i < buttons.Length; i++)
			{
				TouchButtonWidget widget = buttons[i];
				if (widget == null || !widget.isActiveAndEnabled || !widget.gameObject.activeInHierarchy)
				{
					continue;
				}
				if (widget.PointerId == fingerId
					|| RectTransformUtility.RectangleContainsScreenPoint((RectTransform)widget.transform, screenPosition, null))
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>
		/// Returns true when <paramref name="fingerId"/> is currently owned by an
		/// active overlay widget (stick, camera pad or button), regardless of
		/// where the finger has dragged to. Zero-GC; returns false while the
		/// overlay is not built or hidden.
		/// </summary>
		public static bool IsFingerOwnedByOverlay(int fingerId)
		{
			AndroidTouchOverlay overlay = s_instance;
			if (overlay == null || !overlay.built || overlay.visibleContext == TouchContext.None)
			{
				return false;
			}
			TouchStickWidget[] sticks = overlay.stickArray;
			for (int i = 0; i < sticks.Length; i++)
			{
				TouchStickWidget widget = sticks[i];
				if (widget != null && widget.isActiveAndEnabled && widget.gameObject.activeInHierarchy
					&& widget.PointerId == fingerId)
				{
					return true;
				}
			}
			TouchCameraPadWidget[] pads = overlay.cameraPadArray;
			for (int i = 0; i < pads.Length; i++)
			{
				TouchCameraPadWidget widget = pads[i];
				if (widget != null && widget.isActiveAndEnabled && widget.gameObject.activeInHierarchy
					&& widget.PointerId == fingerId)
				{
					return true;
				}
			}
			TouchButtonWidget[] buttons = overlay.buttonArray;
			for (int i = 0; i < buttons.Length; i++)
			{
				TouchButtonWidget widget = buttons[i];
				if (widget != null && widget.isActiveAndEnabled && widget.gameObject.activeInHierarchy
					&& widget.PointerId == fingerId)
				{
					return true;
				}
			}
			return false;
		}

		/// <summary>
		/// TOUCH-1/TOUCH-3: true while a native game menu (options, pause, phone
		/// apps, dance wheel, notification, sequence UI) is on screen. One cheap
		/// property read for the hot paths that must keep 100% stock UI behaviour
		/// (per-frame uGUI raycasts) or must not scan the scene for the options
		/// menu; <c>UIManager.IsShowingAnyMenu</c> itself dereferences the
		/// navigation controller, so the initialization gate is mandatory.
		/// </summary>
		internal static bool IsGameMenuOpen()
		{
			Core core = Core.Instance;
			if (core == null)
			{
				return false;
			}
			UIManager ui = core.UIManager;
			if (ui == null || !ui.IsInitialized)
			{
				return false;
			}
			return ui.IsShowingAnyMenu;
		}

		/// <summary>
		/// Zero-GC physical controller presence check. Reads Rewired's cached
		/// joystick count (no allocation) and falls back to the cached Android
		/// input-device probe snapshot when Rewired is unavailable — never
		/// <c>Input.GetJoystickNames()</c>.
		/// </summary>
		internal static bool IsPhysicalControllerConnected()
		{
			if (ReInput.isReady && ReInput.controllers != null && ReInput.controllers.joystickCount > 0)
			{
				return true;
			}
			return AndroidInputDeviceProbe.IsGamepadReported;
		}

		/// <summary>
		/// True while the user has switched touch controls off for a connected
		/// controller ("OFF WITH CONTROLLER") and a physical pad is present.
		/// </summary>
		private static bool IsSuppressedByController()
		{
			return AndroidTouchSettings.DisableWhenControllerConnected && IsPhysicalControllerConnected();
		}

		private void Awake()
		{
			if (s_instance == null)
			{
				s_instance = this;
			}
			sceneKind = ClassifyScene(SceneManager.GetActiveScene().name);
			TouchControlsMode mode = AndroidTouchSettings.Mode;
			touchModeActive = mode == TouchControlsMode.AlwaysOn
				|| (mode == TouchControlsMode.Auto && !AndroidGamepadInput.IsConnected);
			if (IsSuppressedByController())
			{
				// Switched off for a connected controller: stay hidden and do
				// not pay for building the touch UI until the pad disconnects.
				touchModeActive = false;
			}
			AndroidTouchSettings.OnChanged += HandleSettingsChanged;
			GameInput.OnControllerConnected += HandleControllerConnected;
			GameInput.OnControllerDisconnected += HandleControllerDisconnected;
			Core.OnScreenSizeChanged += HandleScreenSizeChanged;
			SceneManager.sceneLoaded += HandleSceneLoaded;
			SceneManager.sceneUnloaded += HandleSceneUnloaded;
			subscribed = true;
			// TOUCH-4: building the whole canvas (9 groups, ~30 TMP labels,
			// procedural sprites) is pure waste for a gamepad player or when the
			// user disabled the overlay. Only pay for it the first time the touch
			// UI actually has something to show (touchModeActive + a real
			// context); EnsureUiBuilt runs from Update at that point.
			if (touchModeActive)
			{
				BuildUi();
			}
			AndroidLifecycle.AttachVirtualInput();
		}

		/// <summary>
		/// TOUCH-4: lazily builds the overlay the first time it must be visible.
		/// Every other member is already null/built-safe, so a deferred build just
		/// means ApplySettingsVisuals / SuspendInputsAndHide / OnDestroy run
		/// against empty group and widget arrays.
		/// </summary>
		private void EnsureUiBuilt()
		{
			if (built)
			{
				return;
			}
			BuildUi();
		}

		private void OnDestroy()
		{
			if (subscribed)
			{
				subscribed = false;
				AndroidTouchSettings.OnChanged -= HandleSettingsChanged;
				GameInput.OnControllerConnected -= HandleControllerConnected;
				GameInput.OnControllerDisconnected -= HandleControllerDisconnected;
				Core.OnScreenSizeChanged -= HandleScreenSizeChanged;
				SceneManager.sceneLoaded -= HandleSceneLoaded;
				SceneManager.sceneUnloaded -= HandleSceneUnloaded;
			}
			SuspendInputsAndHide();
			IsTouchCameraOrbitActive = false;
			AndroidTouchSprites.DestroyAll();
			if (s_instance == this)
			{
				s_instance = null;
			}
		}

		private void OnEnable()
		{
			if (IsSuppressedByController())
			{
				// Controller-suppressed: hide immediately but keep the component
				// enabled so Update/controller events still catch the disconnect.
				touchModeActive = false;
				SuspendInputsAndHide();
				return;
			}
			if (built)
			{
				ApplySettingsVisuals();
				if (AndroidTouchSettings.Mode == TouchControlsMode.Off)
				{
					SuspendInputsAndHide();
					enabled = false;
				}
			}
		}

		private void OnApplicationPause(bool pauseStatus)
		{
			if (pauseStatus)
			{
				SuspendInputsAndHide();
				context = TouchContext.None;
			}
		}

		private void OnApplicationFocus(bool hasFocus)
		{
			if (!hasFocus)
			{
				SuspendInputsAndHide();
				context = TouchContext.None;
			}
		}

		private void Update()
		{
			TouchControlsMode mode = AndroidTouchSettings.Mode;
			if (mode == TouchControlsMode.Off)
			{
				if (built)
				{
					SuspendInputsAndHide();
				}
				context = TouchContext.None;
				enabled = false;
				return;
			}
			if (AndroidTouchOptionsUi.IsModalOpen || AndroidSetupScreen.IsShowing)
			{
				if (visibleContext != TouchContext.None || VirtualAndroidInput.Shared.Enabled)
				{
					SuspendInputsAndHide();
				}
				context = TouchContext.None;
				return;
			}
			if (IsSuppressedByController())
			{
				// Switched off for a connected controller: NEVER let an
				// accidental finger brush wake the overlay (Auto or AlwaysOn)
				// or inject any virtual touch input (stick, buttons, camera
				// drag, title tap, menu back pill) while the pad is connected.
				if (touchModeActive || visibleContext != TouchContext.None || VirtualAndroidInput.Shared.Enabled)
				{
					SuspendInputsAndHide();
					touchModeActive = false;
					visibleContext = TouchContext.None;
				}
				return;
			}

			if (mode == TouchControlsMode.Auto)
			{
				if (touchModeActive)
				{
					// TOUCH-2: while the touch UI owns the screen the gamepad
					// probe only has to notice a real pad takeover. It costs ~20
					// legacy Input reads, so poll it at 30 Hz — but a physical
					// button/key press (Input.anyKeyDown) is checked every frame
					// so the overlay still hides on the very first press.
					bool gamepadActivity;
					if (Input.anyKeyDown)
					{
						nextGamepadPollTime = 0f;
						gamepadActivity = AndroidGamepadInput.HasPhysicalGamepadActivityThisFrame();
					}
					else if (Time.unscaledTime >= nextGamepadPollTime)
					{
						nextGamepadPollTime = Time.unscaledTime + GamepadActivityPollInterval;
						gamepadActivity = AndroidGamepadInput.HasPhysicalGamepadActivityThisFrame();
					}
					else
					{
						gamepadActivity = false;
					}
					if (gamepadActivity)
					{
						touchModeActive = false;
						if (visibleContext != TouchContext.None)
						{
							SuspendInputsAndHide();
						}
						return;
					}
				}
				else if (visibleContext == TouchContext.None)
				{
					// TOUCH-2: gamepad play. Nothing in this branch can show the
					// overlay without a finger on the glass, so a frame with no
					// touch at all must not pay for the gamepad poll or for
					// ResolveContext (which walks UIManager + the stage graph).
					if (Input.touchCount == 0)
					{
						return;
					}
					TouchContext peek = ResolveContext();
					if (peek == TouchContext.None)
					{
						return;
					}
					if (peek == TouchContext.Graffiti && IsPhysicalControllerConnected())
					{
						// Direct finger line-dragging in GraffitiGame handles touch
						// aiming for controller + touch players, so never wake/build
						// the overlay for Graffiti while a physical controller is
						// connected (no popup buttons over the spray canvas). Touch-only
						// players still wake Graffiti to get the CANCEL pill.
						return;
					}
					touchModeActive = true;
					// A finger is down and a context exists: build (deferred) UI
					// before the switch below reads its groups.
					EnsureUiBuilt();
				}
			}
			else
			{
				touchModeActive = true;
			}

			TouchContext newContext = ResolveContext();
			if (!touchModeActive || newContext == TouchContext.None)
			{
				if (visibleContext != TouchContext.None || VirtualAndroidInput.Shared.Enabled)
				{
					SuspendInputsAndHide();
				}
				context = newContext;
				return;
			}

			if (!built)
			{
				// Deferred build (TOUCH-4): a context exists but the canvas was
				// never created (e.g. AlwaysOn was enabled mid-session by a
				// settings change). Build now; the switch below shows it.
				EnsureUiBuilt();
			}
			if (!built)
			{
				context = newContext;
				return;
			}

			if (visibleContext != newContext || context != newContext)
			{
				SwitchContext(newContext);
			}
			TickWidgets();
			TickCameraFrame();
			if (visibleContext == TouchContext.Title)
			{
				PollTitleTouchFallback();
			}
			if (titleTapReleaseFrame >= 0 && Time.frameCount >= titleTapReleaseFrame)
			{
				titleTapReleaseFrame = -1;
				VirtualAndroidInput.Shared.ReleaseButton(TRInputId.menuConfirm);
			}
		}

		/// <summary>
		/// Applies the active gameplay camera pad's accumulated drag delta to the
		/// virtual camera axes BEFORE gameplay polls them this frame.
		/// Gameplay uses direct pixel-delta orbit input (mouse-orbit path via
		/// <see cref="IsTouchCameraOrbitActive"/>); Graffiti has no camera pad
		/// either (it supports both direct finger line-dragging handled by
		/// GraffitiGame and its compact bottom-left stick), so the camera axes
		/// stay zeroed while the Graffiti group is active.
		/// </summary>
		private void TickCameraFrame()
		{
			bool gameplay = visibleContext == TouchContext.Gameplay;
			if (gameplay && cameraPadArray.Length > 0)
			{
				for (int i = 0; i < cameraPadArray.Length; i++)
				{
					TouchCameraPadWidget pad = cameraPadArray[i];
					if (pad != null && pad.IsActiveInGroup)
					{
						bool holdsOrbit = pad.ApplyFrameAxes(true);
						IsTouchCameraOrbitActive = holdsOrbit;
						return;
					}
				}
			}
			IsTouchCameraOrbitActive = false;
			VirtualAndroidInput.Shared.SetAxis(TRInputId.cameraX, 0f);
			VirtualAndroidInput.Shared.SetAxis(TRInputId.cameraY, 0f);
		}

		private void HandleSettingsChanged()
		{
			ApplySettingsVisuals();
			RefreshTouchModeState();
		}

		private void HandleControllerConnected(ControllerType controllerType, int controllerId)
		{
			if (controllerType != ControllerType.Joystick)
			{
				return;
			}
			RefreshTouchModeState();
		}

		private void HandleControllerDisconnected(ControllerType controllerType, int controllerId)
		{
			if (controllerType != ControllerType.Joystick)
			{
				return;
			}
			RefreshTouchModeState();
		}

		/// <summary>
		/// Re-seeds the overlay's active state after any input-setting change or
		/// controller hot-plug/unplug. A connected controller with
		/// "OFF WITH CONTROLLER" enabled keeps the overlay suspended, but the
		/// component stays enabled so a later disconnect brings the touch UI back
		/// immediately without another menu visit.
		/// </summary>
		private void RefreshTouchModeState()
		{
			TouchControlsMode mode = AndroidTouchSettings.Mode;
			if (mode == TouchControlsMode.Off)
			{
				if (built)
				{
					SuspendInputsAndHide();
				}
				context = TouchContext.None;
				enabled = false;
				return;
			}
			if (!enabled)
			{
				enabled = true;
			}
			if (IsSuppressedByController())
			{
				touchModeActive = false;
				SuspendInputsAndHide();
				visibleContext = TouchContext.None;
				return;
			}
			// TOUCH-4: the overlay may still be deferred (never built because the
			// player was on a gamepad). Seed the same state Awake would have and
			// let Update build lazily the first time it has something to show.
			if (mode == TouchControlsMode.AlwaysOn)
			{
				touchModeActive = true;
			}
			else
			{
				touchModeActive = !IsPhysicalControllerConnected();
			}
			if (built)
			{
				SuspendInputsAndHide();
			}
			context = TouchContext.None;
		}

		private void HandleScreenSizeChanged(int width, int height)
		{
			ForceReleaseAll();
			VirtualAndroidInput.Shared.Clear();
			for (int i = 0; i < stickArray.Length; i++)
			{
				stickArray[i].ResetToHome();
			}
		}

		private void HandleSceneLoaded(Scene scene, LoadSceneMode mode)
		{
			sceneKind = ClassifyScene(scene.name);
			SuspendInputsAndHide();
			context = TouchContext.None;
		}

		private void HandleSceneUnloaded(Scene scene)
		{
			SuspendInputsAndHide();
			context = TouchContext.None;
		}

		private static SceneKind ClassifyScene(string sceneName)
		{
			if (string.IsNullOrEmpty(sceneName))
			{
				return SceneKind.Other;
			}
			switch (sceneName)
			{
				case "Bootstrap":
					return SceneKind.Bootstrap;
				case "intro":
					return SceneKind.Intro;
				case "core":
					return SceneKind.Core;
				case "mainMenu":
					return SceneKind.MainMenu;
				case "credits":
					return SceneKind.Credits;
				case "hideout":
				case "Mall":
				case "downhill":
				case "osaka":
				case "pyramid":
				case "square":
				case "tower":
				case "Prelude":
					return SceneKind.Stage;
				default:
					return SceneKind.Other;
			}
		}

		private TouchContext ResolveContext()
		{
			if (sceneKind == SceneKind.Bootstrap || sceneKind == SceneKind.Credits)
			{
				return TouchContext.None;
			}
			if (AndroidSetupScreen.IsShowing || AndroidTouchOptionsUi.IsModalOpen)
			{
				return TouchContext.None;
			}
			// The "press any key" splash runs in the intro scene BEFORE core /
			// UIManager init, so this check must come before the Core null guards.
			if (SplashScreen.AnyKeyPromptVisible)
			{
				return TouchContext.Title;
			}
			if (Core.Instance == null)
			{
				return TouchContext.None;
			}
			UIManager ui = Core.Instance.UIManager;
			BaseModule baseModule = Core.Instance.BaseModule;
			if (ui == null || baseModule == null || !ui.IsInitialized)
			{
				return TouchContext.None;
			}
			if (baseModule.IsLoading
				|| (ui.Overlay != null && ui.Overlay.IsShowingLoadingScreen))
			{
				return TouchContext.None;
			}

			Player player = null;
			WorldHandler handler = WorldHandler.instance;
			if (sceneKind == SceneKind.Stage && baseModule.IsPlayingInStage && handler != null)
			{
				player = handler.GetCurrentPlayer();
				if (player == null)
				{
					return TouchContext.None;
				}
				if (player.IsBusyWithSequence()
					|| (SequenceHandler.instance != null && SequenceHandler.instance.IsInSequence()))
				{
					return TouchContext.Sequence;
				}
				if (player.danceAbility != null && player.ability == player.danceAbility)
				{
					return TouchContext.Dance;
				}
				if (player.phone != null && (player.phone.IsOn || player.phone.IsBeingCalled))
				{
					return TouchContext.Phone;
				}
				if (player.inGraffitiGame)
				{
					return TouchContext.Graffiti;
				}
				if (handler.characterSelect != null)
				{
					return TouchContext.CharacterSelect;
				}
			}

			if (ui.IsShowingAnyMenu)
			{
				if (ui.gameNotificationUI != null && ui.IsTopMenu(ui.gameNotificationUI))
				{
					return TouchContext.Prompt;
				}
				if (ui.danceAbilityUI != null && ui.IsTopMenu(ui.danceAbilityUI))
				{
					return TouchContext.Dance;
				}
				if (SequenceHandler.instance != null && ui.IsTopMenu(SequenceHandler.instance))
				{
					return TouchContext.Sequence;
				}
				return TouchContext.Menu;
			}

			if (sceneKind == SceneKind.Stage && baseModule.IsPlayingInStage && player != null)
			{
				if (baseModule.IsInGamePaused || !player.userInputEnabled)
				{
					return TouchContext.None;
				}
				return TouchContext.Gameplay;
			}
			return TouchContext.None;
		}

		private void SwitchContext(TouchContext newContext)
		{
			ForceReleaseAll();
			VirtualAndroidInput.Shared.Clear();
			HideAllGroups();

			context = newContext;
			visibleContext = newContext;
			switch (newContext)
			{
				case TouchContext.Gameplay:
					ActivateGroup(gameplayGroup);
					break;
				case TouchContext.Graffiti:
					ActivateGroup(graffitiGroup);
					break;
				case TouchContext.Phone:
					ActivateGroup(phoneGroup);
					break;
				case TouchContext.Sequence:
					ActivateGroup(sequenceGroup);
					break;
				case TouchContext.Title:
					ActivateGroup(titleGroup);
					break;
				case TouchContext.Menu:
					ActivateGroup(menuGroup);
					break;
				case TouchContext.CharacterSelect:
					ActivateGroup(characterSelectGroup);
					break;
				case TouchContext.Dance:
					ActivateGroup(danceGroup);
					break;
				case TouchContext.Prompt:
					ActivateGroup(promptGroup);
					break;
			}
			ApplySettingsVisuals();
			if (!VirtualAndroidInput.Shared.Enabled)
			{
				VirtualAndroidInput.Shared.Enabled = true;
			}
			AndroidLifecycle.SetVirtualInputActive(true);
		}

		private void SuspendInputsAndHide()
		{
			ForceReleaseAll();
			VirtualAndroidInput.Shared.Clear();
			titleTapReleaseFrame = -1;
			IsTouchCameraOrbitActive = false;
			bool wasEnabled = VirtualAndroidInput.Shared.Enabled;
			if (wasEnabled)
			{
				VirtualAndroidInput.Shared.Enabled = false;
				AndroidLifecycle.SetVirtualInputActive(false);
			}
			HideAllGroups();
			visibleContext = TouchContext.None;
		}

		private void ForceReleaseAll()
		{
			for (int i = 0; i < stickArray.Length; i++)
			{
				stickArray[i].ForceRelease();
			}
			for (int i = 0; i < cameraPadArray.Length; i++)
			{
				cameraPadArray[i].ForceRelease();
			}
			for (int i = 0; i < buttonArray.Length; i++)
			{
				buttonArray[i].ForceRelease();
			}
		}

		private void TickWidgets()
		{
			int touchCount = Input.touchCount;
			for (int i = 0; i < stickArray.Length; i++)
			{
				TouchStickWidget stick = stickArray[i];
				if (stick.HasActivePointer && !IsPointerStillDown(stick.PointerId, touchCount))
				{
					stick.ForceRelease();
				}
			}
			for (int i = 0; i < cameraPadArray.Length; i++)
			{
				TouchCameraPadWidget pad = cameraPadArray[i];
				if (pad.HasActivePointer && !IsPointerStillDown(pad.PointerId, touchCount))
				{
					pad.ForceRelease();
				}
			}
			for (int i = 0; i < buttonArray.Length; i++)
			{
				TouchButtonWidget button = buttonArray[i];
				if (button.HasActivePointer && !IsPointerStillDown(button.PointerId, touchCount))
				{
					button.ForceRelease();
				}
				button.TickAutoRelease();
			}
		}

		private static bool IsPointerStillDown(int pointerId, int touchCount)
		{
			if (pointerId < 0)
			{
				return true;
			}
			for (int i = 0; i < touchCount; i++)
			{
				if (Input.GetTouch(i).fingerId == pointerId)
				{
					return true;
				}
			}
			return false;
		}

		private void PollTitleTouchFallback()
		{
			int touchCount = Input.touchCount;
			for (int i = 0; i < touchCount; i++)
			{
				Touch touch = Input.GetTouch(i);
				if (touch.phase == TouchPhase.Began)
				{
					OnTitleTapped();
					return;
				}
			}
		}

		internal void OnTitleTapped()
		{
			if (!SplashScreen.AnyKeyPromptVisible)
			{
				return;
			}
			if (Time.frameCount == lastTitleTapFrame)
			{
				return;
			}
			lastTitleTapFrame = Time.frameCount;
			// SplashScreen.Update polls GameInput.GetButtonNew(menuConfirm) while
			// AnyKeyPromptVisible is true; release the pulse one frame later so the
			// edge is never left held into the main menu.
			VirtualAndroidInput.Shared.PressButton(TRInputId.menuConfirm);
			titleTapReleaseFrame = Time.frameCount + 1;
		}

		private void ApplySettingsVisuals()
		{
			float alpha = AndroidTouchSettings.Opacity;
			float scale = AndroidTouchSettings.ButtonScale;
			SetGroupAlpha(gameplayGroup, alpha);
			SetGroupAlpha(graffitiGroup, alpha);
			SetGroupAlpha(phoneGroup, alpha);
			SetGroupAlpha(sequenceGroup, alpha);
			SetGroupAlpha(menuGroup, alpha);
			SetGroupAlpha(titleGroup, alpha);
			SetGroupAlpha(characterSelectGroup, alpha);
			SetGroupAlpha(danceGroup, alpha);
			SetGroupAlpha(promptGroup, alpha);
			for (int i = 0; i < scaleRootArray.Length; i++)
			{
				RectTransform rect = scaleRootArray[i];
				if (rect != null)
				{
					rect.localScale = new Vector3(scale, scale, 1f);
				}
			}
		}

		private static void SetGroupAlpha(GroupRef group, float alpha)
		{
			if (group != null && group.canvasGroup != null)
			{
				group.canvasGroup.alpha = alpha;
			}
		}

		private void HideAllGroups()
		{
			HideGroup(gameplayGroup);
			HideGroup(graffitiGroup);
			HideGroup(phoneGroup);
			HideGroup(sequenceGroup);
			HideGroup(menuGroup);
			HideGroup(titleGroup);
			HideGroup(characterSelectGroup);
			HideGroup(danceGroup);
			HideGroup(promptGroup);
		}

		private static void HideGroup(GroupRef group)
		{
			if (group != null && group.root != null && group.root.gameObject.activeSelf)
			{
				group.root.gameObject.SetActive(false);
			}
		}

		private static void ActivateGroup(GroupRef group)
		{
			if (group != null && group.root != null && !group.root.gameObject.activeSelf)
			{
				group.root.gameObject.SetActive(true);
			}
		}

		// ---------------------------------------------------------------
		// UI construction
		// ---------------------------------------------------------------

		private void BuildUi()
		{
			if (built)
			{
				return;
			}
			built = true;

			GameObject canvasGo = new GameObject("BRC Android Touch Canvas", typeof(RectTransform));
			canvasGo.layer = 5;
			canvasGo.SetActive(false);
			canvasGo.transform.SetParent(transform, false);
			Canvas createdCanvas = canvasGo.AddComponent<Canvas>();
			createdCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
			createdCanvas.sortingOrder = SortingOrder;
			createdCanvas.pixelPerfect = false;
			CanvasScaler scaler = canvasGo.AddComponent<CanvasScaler>();
			scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
			scaler.referenceResolution = new Vector2(1920f, 1080f);
			scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
			scaler.matchWidthOrHeight = 0.5f;
			canvasGo.AddComponent<GraphicRaycaster>();
			AndroidSafeArea.AttachTo(canvasGo);

			GameObject rootGo = new GameObject("TouchRoot", typeof(RectTransform));
			rootGo.layer = 5;
			RectTransform rootRect = rootGo.GetComponent<RectTransform>();
			rootRect.SetParent(canvasGo.transform, false);
			rootRect.anchorMin = Vector2.zero;
			rootRect.anchorMax = Vector2.one;
			rootRect.offsetMin = Vector2.zero;
			rootRect.offsetMax = Vector2.zero;

			gameplayGroup = CreateGroup("GameplayGroup", rootRect);
			graffitiGroup = CreateGroup("GraffitiGroup", rootRect);
			phoneGroup = CreateGroup("PhoneGroup", rootRect);
			sequenceGroup = CreateGroup("SequenceGroup", rootRect);
			menuGroup = CreateGroup("MenuGroup", rootRect);
			titleGroup = CreateGroup("TitleGroup", rootRect);
			characterSelectGroup = CreateGroup("CharacterSelectGroup", rootRect);
			danceGroup = CreateGroup("DanceGroup", rootRect);
			promptGroup = CreateGroup("PromptGroup", rootRect);

			BuildGameplayGroup(gameplayGroup.root);
			BuildGraffitiGroup(graffitiGroup.root);
			BuildPhoneGroup(phoneGroup.root);
			BuildSequenceGroup(sequenceGroup.root);
			BuildMenuGroup(menuGroup.root);
			BuildTitleGroup(titleGroup.root);
			BuildCharacterSelectGroup(characterSelectGroup.root);
			BuildDanceGroup(danceGroup.root);
			BuildPromptGroup(promptGroup.root);

			buttonArray = buttons.ToArray();
			stickArray = sticks.ToArray();
			cameraPadArray = cameraPads.ToArray();
			scaleRootArray = scaleRoots.ToArray();

			canvasGo.SetActive(true);
			ApplySettingsVisuals();
		}

		private static GroupRef CreateGroup(string name, Transform parent)
		{
			GameObject go = new GameObject(name, typeof(RectTransform));
			go.layer = 5;
			RectTransform rect = go.GetComponent<RectTransform>();
			rect.SetParent(parent, false);
			rect.anchorMin = Vector2.zero;
			rect.anchorMax = Vector2.one;
			rect.offsetMin = Vector2.zero;
			rect.offsetMax = Vector2.zero;
			CanvasGroup canvasGroup = go.AddComponent<CanvasGroup>();
			canvasGroup.alpha = AndroidTouchSettings.Opacity;
			canvasGroup.interactable = true;
			canvasGroup.blocksRaycasts = true;
			go.SetActive(false);
			return new GroupRef { root = rect, canvasGroup = canvasGroup };
		}

		private void BuildGameplayGroup(RectTransform group)
		{
			CreateCameraPad(group, "CameraPadGameplay", new Vector2(0.43f, 0f), Vector2.one);
			CreateStick(group, "StickGameplay", Vector2.zero, new Vector2(0.40f, 0.78f), AndroidTouchSprites.AccentCyan);

			RectTransform topRight = CreateCluster("GameplayTopRight", group,
				new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-24f, -20f));
			CreateButton(topRight, "Pause", "PAUSE", TRInputId.pause, true, 140f, 58f,
				new Vector2(1f, 1f), CornerOffset(new Vector2(1f, 1f), 80f, 31f), AndroidTouchSprites.AccentWhite, 22f);
			CreateButton(topRight, "Phone", "PHONE", TRInputId.PhoneMoveUp, true, 140f, 58f,
				new Vector2(1f, 1f), CornerOffset(new Vector2(1f, 1f), 80f, 94f), AndroidTouchSprites.AccentBlue, 22f);

			RectTransform topLeft = CreateCluster("GameplayTopLeft", group,
				new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(24f, -20f));
			CreateButton(topLeft, "Dance", "DANCE", TRInputId.dance, true, 140f, 58f,
				new Vector2(0f, 1f), CornerOffset(new Vector2(0f, 1f), 80f, 31f), AndroidTouchSprites.AccentMagenta, 22f);

			RectTransform right = CreateCluster("GameplayRightCluster", group,
				new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(-30f, 26f));
			Vector2 br = new Vector2(1f, 0f);
			CreateButton(right, "Jump", "JUMP", TRInputId.jump, false, 160f, 160f, br,
				CornerOffset(br, 165f, 170f), AndroidTouchSprites.AccentYellow, 32f);
			CreateButton(right, "Boost", "BOOST", TRInputId.boost, false, 132f, 132f, br,
				CornerOffset(br, 325f, 105f), AndroidTouchSprites.AccentCyan, 24f);
			CreateButton(right, "Slide", "SLIDE", TRInputId.slide, false, 124f, 124f, br,
				CornerOffset(br, 350f, 290f), AndroidTouchSprites.AccentOrange, 23f);
			CreateButton(right, "Trick1", "TRICK 1", TRInputId.trick1, false, 108f, 108f, br,
				CornerOffset(br, 510f, 120f), AndroidTouchSprites.AccentLime, 20f);
			CreateButton(right, "Trick2", "TRICK 2", TRInputId.trick2, false, 108f, 108f, br,
				CornerOffset(br, 535f, 280f), AndroidTouchSprites.AccentMagenta, 20f);
			CreateButton(right, "Trick3", "TRICK 3", TRInputId.trick3, false, 108f, 108f, br,
				CornerOffset(br, 520f, 440f), AndroidTouchSprites.AccentGold, 20f);
			CreateButton(right, "Spray", "SPRAY", TRInputId.spray, false, 104f, 104f, br,
				CornerOffset(br, 705f, 210f), AndroidTouchSprites.AccentGreen, 20f);
			CreateButton(right, "Style", "STYLE", TRInputId.switchStyle, false, 100f, 100f, br,
				CornerOffset(br, 705f, 385f), AndroidTouchSprites.AccentBlue, 20f);
		}

		private void BuildGraffitiGroup(RectTransform group)
		{
			// Direct finger line-dragging across the spray targets is handled by
			// GraffitiGame itself (raw touch polling), and the compact bottom-left
			// stick lets the player aim with on-screen stick input as well. The
			// top-right CANCEL pill is the only other widget; no camera pad or
			// SPRAY button overlays the spray canvas.
			CreateStick(group, "StickGraffiti", Vector2.zero, new Vector2(0.17f, 0.31f), AndroidTouchSprites.AccentCyan);
			RectTransform topRight = CreateCluster("GraffitiCancelCluster", group,
				new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-24f, -20f));
			CreateButton(topRight, "Cancel", "CANCEL", TRInputId.GraffitiGameCancel, true, 150f, 60f,
				new Vector2(1f, 1f), CornerOffset(new Vector2(1f, 1f), 85f, 32f), AndroidTouchSprites.AccentOrange, 22f);
		}

		private void BuildPhoneGroup(RectTransform group)
		{
			RectTransform dpad = CreateCluster("PhoneDpadCluster", group,
				new Vector2(0f, 0f), new Vector2(0f, 0f), new Vector2(30f, 30f));
			Vector2 bl = new Vector2(0f, 0f);
			CreateButton(dpad, "DpadUp", "UP", TRInputId.PhoneMoveUp, false, 110f, 110f, bl,
				CornerOffset(bl, 200f, 330f), AndroidTouchSprites.AccentBlue, 22f);
			CreateButton(dpad, "DpadDown", "DOWN", TRInputId.PhoneMoveDown, false, 110f, 110f, bl,
				CornerOffset(bl, 200f, 90f), AndroidTouchSprites.AccentBlue, 20f);
			CreateButton(dpad, "DpadLeft", "LEFT", TRInputId.PhoneMoveLeft, false, 110f, 110f, bl,
				CornerOffset(bl, 70f, 210f), AndroidTouchSprites.AccentBlue, 20f);
			CreateButton(dpad, "DpadRight", "RIGHT", TRInputId.PhoneMoveRight, false, 110f, 110f, bl,
				CornerOffset(bl, 330f, 210f), AndroidTouchSprites.AccentBlue, 20f);

			RectTransform right = CreateCluster("PhoneRightCluster", group,
				new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(-30f, 26f));
			Vector2 br = new Vector2(1f, 0f);
			CreateButton(right, "PhoneSelect", "SELECT", TRInputId.PhoneSelect, false, 136f, 136f, br,
				CornerOffset(br, 200f, 210f), AndroidTouchSprites.AccentGreen, 23f);
			CreateButton(right, "PhoneBack", "BACK", TRInputId.PhoneReturn, false, 124f, 124f, br,
				CornerOffset(br, 410f, 140f), AndroidTouchSprites.AccentOrange, 22f);
			CreateButton(right, "PhoneRemove", "REMOVE", TRInputId.PhoneRemove, false, 108f, 108f, br,
				CornerOffset(br, 420f, 320f), AndroidTouchSprites.AccentWhite, 19f);
			// Holding PhoneMoveLeft for 0.25 s is the game's exact phone-close
			// input (Phone.OpenCloseHandeling); this pill holds it for 0.30 s.
			CreateButton(right, "PhoneClose", "CLOSE", TRInputId.PhoneMoveLeft, true, 180f, 66f, br,
				CornerOffset(br, 330f, 470f), AndroidTouchSprites.AccentMagenta, 24f, 0.30f);
		}

		private void BuildSequenceGroup(RectTransform group)
		{
			RectTransform topRight = CreateCluster("SequenceSkipCluster", group,
				new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-24f, -20f));
			// Hold menuSkip (64) to skip dialogue/sequence; also taps
			// menuConfirm (2), which SequenceHandler accepts to exit.
			CreateButton(topRight, "Skip", "SKIP", TRInputId.menuSkip, true, 150f, 60f,
				new Vector2(1f, 1f), CornerOffset(new Vector2(1f, 1f), 85f, 32f),
				AndroidTouchSprites.AccentWhite, 22f, 0f, TRInputId.menuConfirm);
		}

		private void BuildMenuGroup(RectTransform group)
		{
			RectTransform topLeft = CreateCluster("MenuBackCluster", group,
				new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(24f, -20f));
			CreateButton(topLeft, "MenuBack", "BACK", TRInputId.menuCancel, true, 140f, 56f,
				new Vector2(0f, 1f), CornerOffset(new Vector2(0f, 1f), 80f, 30f), AndroidTouchSprites.AccentWhite, 22f);
		}

		private void BuildTitleGroup(RectTransform group)
		{
			GameObject go = new GameObject("TitleTapCatcher", typeof(RectTransform));
			go.layer = 5;
			RectTransform rect = go.GetComponent<RectTransform>();
			rect.SetParent(group, false);
			rect.anchorMin = Vector2.zero;
			rect.anchorMax = Vector2.one;
			rect.offsetMin = Vector2.zero;
			rect.offsetMax = Vector2.zero;
			Image image = go.AddComponent<Image>();
			image.color = new Color(0f, 0f, 0f, 0f);
			image.raycastTarget = true;
			TouchTapCatcherWidget catcher = go.AddComponent<TouchTapCatcherWidget>();
			catcher.owner = this;
		}

		private void BuildCharacterSelectGroup(RectTransform group)
		{
			// CharacterSelect.MAIN_STATE reads menuX (action 0) for selection and
			// menuConfirm (2) / menuCancel (3) buttons. This stick writes menuX /
			// menuY; the SELECT and BACK widgets cover confirm / cancel.
			CreateStick(group, "StickCharacterSelect", Vector2.zero, new Vector2(0.40f, 0.78f),
				AndroidTouchSprites.AccentCyan, TRInputId.menuX, TRInputId.menuY);
			RectTransform right = CreateCluster("CharacterSelectRightCluster", group,
				new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(-30f, 26f));
			Vector2 br = new Vector2(1f, 0f);
			CreateButton(right, "CharacterSelectConfirm", "SELECT", TRInputId.menuConfirm, false, 156f, 156f, br,
				CornerOffset(br, 170f, 170f), AndroidTouchSprites.AccentGreen, 28f);
			CreateButton(right, "CharacterSelectBack", "BACK", TRInputId.menuCancel, true, 156f, 62f, br,
				CornerOffset(br, 170f, 330f), AndroidTouchSprites.AccentOrange, 22f);
		}

		private void BuildDanceGroup(RectTransform group)
		{
			// DanceAbilityUI.HandleControllerInput reads axes 5/6 (left stick) and
			// 13/14, selects with menuConfirm (2) or menuMouseConfirm (66), and
			// cancels with menuCancel (3) or dance (17).
			CreateStick(group, "StickDance", Vector2.zero, new Vector2(0.40f, 0.78f), AndroidTouchSprites.AccentMagenta);
			RectTransform topRight = CreateCluster("DanceCancelCluster", group,
				new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-24f, -20f));
			CreateButton(topRight, "DanceCancel", "CANCEL", TRInputId.menuCancel, true, 156f, 60f,
				new Vector2(1f, 1f), CornerOffset(new Vector2(1f, 1f), 85f, 32f),
				AndroidTouchSprites.AccentOrange, 22f);
			RectTransform right = CreateCluster("DanceRightCluster", group,
				new Vector2(1f, 0f), new Vector2(1f, 0f), new Vector2(-30f, 26f));
			Vector2 br = new Vector2(1f, 0f);
			CreateButton(right, "DancePick", "PICK", TRInputId.menuConfirm, false, 156f, 156f, br,
				CornerOffset(br, 170f, 170f), AndroidTouchSprites.AccentGreen, 30f);
		}

		private void BuildPromptGroup(RectTransform group)
		{
			// GameNotificationUI dismisses on menuConfirm (2).
			RectTransform bottom = CreateCluster("PromptOkCluster", group,
				new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, 48f));
			CreateButton(bottom, "PromptOk", "OK", TRInputId.menuConfirm, true, 260f, 84f,
				new Vector2(0.5f, 0.5f), Vector2.zero, AndroidTouchSprites.AccentGreen, 30f);
		}

		private TouchStickWidget CreateStick(Transform parent, string name, Vector2 anchorMin,
			Vector2 anchorMax, Color accent, int axisX = TRInputId.moveX, int axisY = TRInputId.moveY)
		{
			GameObject go = new GameObject(name, typeof(RectTransform));
			go.layer = 5;
			RectTransform rect = go.GetComponent<RectTransform>();
			rect.SetParent(parent, false);
			rect.anchorMin = anchorMin;
			rect.anchorMax = anchorMax;
			rect.offsetMin = Vector2.zero;
			rect.offsetMax = Vector2.zero;
			rect.pivot = new Vector2(0f, 0f);
			Image zone = go.AddComponent<Image>();
			zone.color = new Color(0f, 0f, 0f, 0f);
			zone.raycastTarget = true;
			TouchStickWidget stick = go.AddComponent<TouchStickWidget>();
			stick.Initialize(rect, accent, axisX, axisY);
			sticks.Add(stick);
			return stick;
		}

		private TouchCameraPadWidget CreateCameraPad(Transform parent, string name, Vector2 anchorMin,
			Vector2 anchorMax)
		{
			GameObject go = new GameObject(name, typeof(RectTransform));
			go.layer = 5;
			RectTransform rect = go.GetComponent<RectTransform>();
			rect.SetParent(parent, false);
			rect.anchorMin = anchorMin;
			rect.anchorMax = anchorMax;
			rect.offsetMin = Vector2.zero;
			rect.offsetMax = Vector2.zero;
			Image zone = go.AddComponent<Image>();
			zone.color = new Color(0f, 0f, 0f, 0f);
			zone.raycastTarget = true;
			TouchCameraPadWidget pad = go.AddComponent<TouchCameraPadWidget>();
			pad.Initialize();
			cameraPads.Add(pad);
			return pad;
		}

		private RectTransform CreateCluster(string name, Transform parent, Vector2 cornerAnchor,
			Vector2 pivot, Vector2 anchoredPosition)
		{
			GameObject go = new GameObject(name, typeof(RectTransform));
			go.layer = 5;
			RectTransform rect = go.GetComponent<RectTransform>();
			rect.SetParent(parent, false);
			rect.anchorMin = cornerAnchor;
			rect.anchorMax = cornerAnchor;
			rect.pivot = pivot;
			rect.anchoredPosition = anchoredPosition;
			rect.sizeDelta = Vector2.zero;
			rect.localScale = Vector3.one;
			scaleRoots.Add(rect);
			return rect;
		}

		private static Vector2 CornerOffset(Vector2 cornerAnchor, float interiorX, float interiorY)
		{
			float x = cornerAnchor.x > 0.5f ? -interiorX : interiorX;
			float y = cornerAnchor.y > 0.5f ? -interiorY : interiorY;
			return new Vector2(x, y);
		}

		private TouchButtonWidget CreateButton(Transform parent, string name, string label, int actionId,
			bool pill, float width, float height, Vector2 anchor, Vector2 anchoredPosition, Color accent,
			float fontSize, float autoReleaseSeconds = 0f, int secondaryTapActionId = -1)
		{
			GameObject go = new GameObject(name, typeof(RectTransform));
			go.layer = 5;
			RectTransform rect = go.GetComponent<RectTransform>();
			rect.SetParent(parent, false);
			rect.anchorMin = anchor;
			rect.anchorMax = anchor;
			rect.pivot = new Vector2(0.5f, 0.5f);
			rect.anchoredPosition = anchoredPosition;
			rect.sizeDelta = new Vector2(width, height);
			rect.localScale = Vector3.one;
			rect.localRotation = Quaternion.identity;

			Sprite sprite = pill ? AndroidTouchSprites.RoundedPill : AndroidTouchSprites.CircleFilled;
			Image.Type imageType = pill ? Image.Type.Sliced : Image.Type.Simple;
			Image outer = go.AddComponent<Image>();
			outer.sprite = sprite;
			outer.type = imageType;
			outer.color = accent;
			outer.raycastTarget = true;

			GameObject fillGo = new GameObject("Fill", typeof(RectTransform));
			fillGo.layer = 5;
			RectTransform fillRect = fillGo.GetComponent<RectTransform>();
			fillRect.SetParent(rect, false);
			fillRect.anchorMin = Vector2.zero;
			fillRect.anchorMax = Vector2.one;
			float inset = pill ? 3f : 5f;
			fillRect.offsetMin = new Vector2(inset, inset);
			fillRect.offsetMax = new Vector2(-inset, -inset);
			Image fill = fillGo.AddComponent<Image>();
			fill.sprite = sprite;
			fill.type = imageType;
			fill.color = AndroidTouchSprites.Charcoal;
			fill.raycastTarget = false;

			TextMeshProUGUI text = CreateText(rect, "Label", label, ResolveFixedLabelSize(pill, fontSize), accent, TextAlignmentOptions.Center);
			RectTransform textRect = text.rectTransform;
			textRect.anchorMin = Vector2.zero;
			textRect.anchorMax = Vector2.one;
			textRect.offsetMin = new Vector2(4f, 2f);
			textRect.offsetMax = new Vector2(-4f, -2f);
			text.fontStyle = FontStyles.Bold;
			text.enableWordWrapping = false;

			TouchButtonWidget widget = go.AddComponent<TouchButtonWidget>();
			widget.Initialize(actionId, secondaryTapActionId, autoReleaseSeconds, outer, fill, text,
				accent, AndroidTouchSprites.Charcoal,
				new Color(accent.r, accent.g, accent.b, 0.34f), Color.white);
			buttons.Add(widget);
			return widget;
		}

		/// <summary>
		/// TOUCH-4: crisp, fixed label size. TMP auto-sizing runs an iterative
		/// GetPreferredValues loop on every rect/scale change (and the overlay
		/// scales its clusters on every settings change), so the labels use one
		/// authored size instead: 20 for utility pills, the authored size (clamped
		/// to 20..26) for the circular action buttons.
		/// </summary>
		private static float ResolveFixedLabelSize(bool pill, float requested)
		{
			if (pill)
			{
				return 20f;
			}
			if (requested > 26f)
			{
				return 26f;
			}
			return requested < 20f ? 20f : requested;
		}

		private static TextMeshProUGUI CreateText(Transform parent, string name, string text, float fontSize,
			Color color, TextAlignmentOptions alignment)
		{
			GameObject go = new GameObject(name, typeof(RectTransform));
			go.layer = 5;
			RectTransform rect = go.GetComponent<RectTransform>();
			rect.SetParent(parent, false);
			rect.anchorMin = Vector2.zero;
			rect.anchorMax = Vector2.one;
			rect.offsetMin = Vector2.zero;
			rect.offsetMax = Vector2.zero;
			TextMeshProUGUI tmp = go.AddComponent<TextMeshProUGUI>();
			TMP_FontAsset font = GetFont();
			if (font != null)
			{
				tmp.font = font;
			}
			tmp.text = text;
			tmp.fontSize = fontSize;
			tmp.enableAutoSizing = false;
			tmp.color = color;
			tmp.alignment = alignment;
			tmp.raycastTarget = false;
			tmp.enableWordWrapping = false;
			tmp.overflowMode = TextOverflowModes.Overflow;
			return tmp;
		}

		private static TMP_FontAsset GetFont()
		{
			if (s_font == null)
			{
				s_font = Resources.Load<TMP_FontAsset>("fonts & materials/LiberationSans SDF");
				if (s_font == null)
				{
					s_font = TMP_Settings.defaultFontAsset;
				}
			}
			return s_font;
		}

		internal static TMP_FontAsset SharedFont => GetFont();
	}

	// ---------------------------------------------------------------
	// Widgets
	// ---------------------------------------------------------------

	internal sealed class TouchButtonWidget : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, ICancelHandler
	{
		private int actionId;
		private int secondaryTapActionId = -1;
		private float autoReleaseSeconds;
		private float autoReleaseAt;
		private int pointerId = -1;
		private bool held;
		private bool secondaryHeld;
		private Image outerImage;
		private Image fillImage;
		private TextMeshProUGUI label;
		private Color accent;
		private Color normalFill;
		private Color pressedFill;
		private Color normalLabel;
		private Color pressedLabel;

		public int PointerId => pointerId;
		public bool HasActivePointer => pointerId >= 0;

		public void Initialize(int action, int secondaryTap, float autoRelease, Image outer, Image fill,
			TextMeshProUGUI labelText, Color accentColor, Color normalFillColor, Color pressedFillColor,
			Color pressedLabelColor)
		{
			actionId = action;
			secondaryTapActionId = secondaryTap;
			autoReleaseSeconds = autoRelease;
			outerImage = outer;
			fillImage = fill;
			label = labelText;
			accent = accentColor;
			normalFill = normalFillColor;
			pressedFill = pressedFillColor;
			normalLabel = accentColor;
			pressedLabel = pressedLabelColor;
			ApplyVisual(false);
		}

		public void OnPointerDown(PointerEventData eventData)
		{
			if (pointerId >= 0)
			{
				return;
			}
			pointerId = eventData.pointerId;
			held = true;
			VirtualAndroidInput.Shared.PressButton(actionId);
			if (secondaryTapActionId >= 0)
			{
				secondaryHeld = true;
				VirtualAndroidInput.Shared.PressButton(secondaryTapActionId);
			}
			if (autoReleaseSeconds > 0f)
			{
				autoReleaseAt = Time.unscaledTime + autoReleaseSeconds;
			}
			ApplyVisual(true);
		}

		public void OnPointerUp(PointerEventData eventData)
		{
			if (eventData.pointerId != pointerId)
			{
				return;
			}
			pointerId = -1;
			ReleaseButtons();
			ApplyVisual(false);
		}

		public void OnCancel(BaseEventData eventData)
		{
			ForceRelease();
		}

		public void TickAutoRelease()
		{
			if (held && autoReleaseSeconds > 0f && Time.unscaledTime >= autoReleaseAt)
			{
				ReleaseButtons();
				ApplyVisual(false);
			}
		}

		public void ForceRelease()
		{
			pointerId = -1;
			ReleaseButtons();
			ApplyVisual(false);
		}

		private void ReleaseButtons()
		{
			if (held)
			{
				held = false;
				VirtualAndroidInput.Shared.ReleaseButton(actionId);
			}
			if (secondaryHeld)
			{
				secondaryHeld = false;
				VirtualAndroidInput.Shared.ReleaseButton(secondaryTapActionId);
			}
		}

		private void ApplyVisual(bool pressed)
		{
			if (outerImage != null)
			{
				outerImage.color = accent;
			}
			if (fillImage != null)
			{
				fillImage.color = pressed ? pressedFill : normalFill;
			}
			if (label != null)
			{
				label.color = pressed ? pressedLabel : normalLabel;
			}
			transform.localScale = pressed ? new Vector3(0.93f, 0.93f, 1f) : Vector3.one;
		}
	}

	internal sealed class TouchStickWidget : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler, ICancelHandler
	{
		private RectTransform zoneRect;
		private RectTransform baseRect;
		private RectTransform knobRect;
		private Vector2 homePosition;
		private Vector2 basePosition;
		private int pointerId = -1;
		private float baseVisualRadius = AndroidTouchOverlay.StickBaseRadius;
		private int axisX = TRInputId.moveX;
		private int axisY = TRInputId.moveY;

		public int PointerId => pointerId;
		public bool HasActivePointer => pointerId >= 0;

		public void Initialize(RectTransform zone, Color accent, int setAxisX = TRInputId.moveX, int setAxisY = TRInputId.moveY)
		{
			zoneRect = zone;
			axisX = setAxisX;
			axisY = setAxisY;
			homePosition = new Vector2(155f, 165f);
			basePosition = homePosition;

			GameObject baseGo = new GameObject("StickBase", typeof(RectTransform));
			baseGo.layer = 5;
			baseRect = baseGo.GetComponent<RectTransform>();
			baseRect.SetParent(zoneRect, false);
			baseRect.anchorMin = Vector2.zero;
			baseRect.anchorMax = Vector2.zero;
			baseRect.pivot = new Vector2(0.5f, 0.5f);
			baseRect.sizeDelta = new Vector2(AndroidTouchOverlay.StickBaseSize, AndroidTouchOverlay.StickBaseSize);
			baseRect.anchoredPosition = basePosition;
			Image baseImage = baseGo.AddComponent<Image>();
			baseImage.sprite = AndroidTouchSprites.CircleRing;
			baseImage.color = new Color(accent.r, accent.g, accent.b, 0.9f);
			baseImage.raycastTarget = false;

			GameObject knobGo = new GameObject("StickKnob", typeof(RectTransform));
			knobGo.layer = 5;
			knobRect = knobGo.GetComponent<RectTransform>();
			knobRect.SetParent(zoneRect, false);
			knobRect.anchorMin = Vector2.zero;
			knobRect.anchorMax = Vector2.zero;
			knobRect.pivot = new Vector2(0.5f, 0.5f);
			knobRect.sizeDelta = new Vector2(AndroidTouchOverlay.StickKnobSize, AndroidTouchOverlay.StickKnobSize);
			knobRect.anchoredPosition = basePosition;
			Image knobImage = knobGo.AddComponent<Image>();
			knobImage.sprite = AndroidTouchSprites.CircleFilled;
			knobImage.color = new Color(0.93f, 0.96f, 1f, 0.94f);
			knobImage.raycastTarget = false;
		}

		public void OnPointerDown(PointerEventData eventData)
		{
			if (pointerId >= 0)
			{
				return;
			}
			pointerId = eventData.pointerId;
			Vector2 local;
			if (!TryGetLocalPoint(eventData, out local))
			{
				local = homePosition;
			}
			basePosition = ClampBasePosition(local);
			baseRect.anchoredPosition = basePosition;
			knobRect.anchoredPosition = basePosition;
			VirtualAndroidInput.Shared.SetAxis(axisX, 0f);
			VirtualAndroidInput.Shared.SetAxis(axisY, 0f);
			UpdateVisualAndAxis(local, writeAxis: false);
		}

		public void OnDrag(PointerEventData eventData)
		{
			if (eventData.pointerId != pointerId)
			{
				return;
			}
			Vector2 local;
			if (TryGetLocalPoint(eventData, out local))
			{
				UpdateVisualAndAxis(local, writeAxis: true);
			}
		}

		public void OnPointerUp(PointerEventData eventData)
		{
			if (eventData.pointerId != pointerId)
			{
				return;
			}
			ResetToHome();
			pointerId = -1;
		}

		public void OnCancel(BaseEventData eventData)
		{
			ForceRelease();
		}

		public void ForceRelease()
		{
			pointerId = -1;
			ResetToHome();
		}

		public void ResetToHome()
		{
			basePosition = ClampBasePosition(homePosition);
			if (baseRect != null)
			{
				baseRect.anchoredPosition = basePosition;
			}
			if (knobRect != null)
			{
				knobRect.anchoredPosition = basePosition;
			}
			VirtualAndroidInput.Shared.SetAxis(axisX, 0f);
			VirtualAndroidInput.Shared.SetAxis(axisY, 0f);
		}

		private bool TryGetLocalPoint(PointerEventData eventData, out Vector2 local)
		{
			return RectTransformUtility.ScreenPointToLocalPointInRectangle(
				zoneRect, eventData.position, eventData.pressEventCamera, out local);
		}

		private Vector2 ClampBasePosition(Vector2 position)
		{
			float width = zoneRect != null ? zoneRect.rect.width : 0f;
			float height = zoneRect != null ? zoneRect.rect.height : 0f;
			float minX = baseVisualRadius + 6f;
			float minY = baseVisualRadius + 6f;
			float maxX = width > 0f ? Mathf.Max(minX, width - baseVisualRadius - 6f) : position.x;
			float maxY = height > 0f ? Mathf.Max(minY, height - baseVisualRadius - 6f) : position.y;
			return new Vector2(Mathf.Clamp(position.x, minX, maxX), Mathf.Clamp(position.y, minY, maxY));
		}

		private void UpdateVisualAndAxis(Vector2 pointerLocal, bool writeAxis)
		{
			Vector2 offset = pointerLocal - basePosition;
			float magnitude = offset.magnitude;
			if (magnitude > AndroidTouchOverlay.StickTravelRadius)
			{
				offset = offset / magnitude * AndroidTouchOverlay.StickTravelRadius;
				magnitude = AndroidTouchOverlay.StickTravelRadius;
			}
			knobRect.anchoredPosition = basePosition + offset;
			if (!writeAxis)
			{
				return;
			}
			float normalizedMagnitude = magnitude / AndroidTouchOverlay.StickTravelRadius;
			float x = 0f;
			float y = 0f;
			if (normalizedMagnitude > AndroidTouchOverlay.Deadzone && magnitude > 0.0001f)
			{
				float rescaled = Mathf.Clamp01((normalizedMagnitude - AndroidTouchOverlay.Deadzone) / (1f - AndroidTouchOverlay.Deadzone));
				x = offset.x / magnitude * rescaled;
				y = offset.y / magnitude * rescaled;
			}
			VirtualAndroidInput.Shared.SetAxis(axisX, x);
			VirtualAndroidInput.Shared.SetAxis(axisY, y);
		}
	}

	internal sealed class TouchCameraPadWidget : MonoBehaviour, IPointerDownHandler, IDragHandler, IPointerUpHandler, ICancelHandler
	{
		private int pointerId = -1;
		private float pendingDeltaX;
		private float pendingDeltaY;

		public int PointerId => pointerId;
		public bool HasActivePointer => pointerId >= 0;
		public bool IsActiveInGroup => isActiveAndEnabled;

		public void Initialize()
		{
		}

		public void OnPointerDown(PointerEventData eventData)
		{
			if (pointerId >= 0)
			{
				return;
			}
			pointerId = eventData.pointerId;
			pendingDeltaX = 0f;
			pendingDeltaY = 0f;
		}

		public void OnDrag(PointerEventData eventData)
		{
			if (eventData.pointerId != pointerId)
			{
				return;
			}
			pendingDeltaX += eventData.delta.x;
			pendingDeltaY += eventData.delta.y;
		}

		public void OnPointerUp(PointerEventData eventData)
		{
			if (eventData.pointerId != pointerId)
			{
				return;
			}
			// Keep any delta delivered on the lift frame: the overlay consumes
			// it on the next tick so the last bit of the gesture is not lost.
			pointerId = -1;
		}

		public void OnCancel(BaseEventData eventData)
		{
			ForceRelease();
		}

		public void ForceRelease()
		{
			pointerId = -1;
			pendingDeltaX = 0f;
			pendingDeltaY = 0f;
			ZeroAxis();
		}

		/// <summary>
		/// Consumes the drag deltas accumulated since the previous tick and
		/// writes the virtual camera axes. Gameplay returns TRUE when a direct
		/// pixel-delta orbit was written (read via
		/// <see cref="AndroidTouchOverlay.IsTouchCameraOrbitActive"/> by
		/// GameInput.IsInputSourceForAction so GameplayCamera takes its
		/// mouse-orbit path); Graffiti uses a clamped joystick-style aim value
		/// and returns FALSE.
		/// </summary>
		public bool ApplyFrameAxes(bool gameplay)
		{
			float dx = pendingDeltaX;
			float dy = pendingDeltaY;
			pendingDeltaX = 0f;
			pendingDeltaY = 0f;
			float sensitivity = AndroidTouchSettings.CameraSensitivity;
			if (gameplay)
			{
				float clampedX = Mathf.Clamp(dx, -AndroidTouchOverlay.CameraOrbitMaxDeltaPixels, AndroidTouchOverlay.CameraOrbitMaxDeltaPixels);
				float clampedY = Mathf.Clamp(dy, -AndroidTouchOverlay.CameraOrbitMaxDeltaPixels, AndroidTouchOverlay.CameraOrbitMaxDeltaPixels);
				float axisX = clampedX * AndroidTouchOverlay.CameraOrbitPixelsToAxis * sensitivity;
				float axisY = clampedY * AndroidTouchOverlay.CameraOrbitPixelsToAxis * sensitivity;
				VirtualAndroidInput.Shared.SetAxis(TRInputId.cameraX, axisX);
				VirtualAndroidInput.Shared.SetAxis(TRInputId.cameraY, axisY);
				return Mathf.Abs(axisX) > 0.0001f || Mathf.Abs(axisY) > 0.0001f;
			}
			float width = Mathf.Max(Screen.width, 1);
			float height = Mathf.Max(Screen.height, 1);
			float aimX = Mathf.Clamp(dx / width * AndroidTouchOverlay.CameraPadGain * sensitivity, -1f, 1f);
			float aimY = Mathf.Clamp(dy / height * AndroidTouchOverlay.CameraPadGain * sensitivity, -1f, 1f);
			VirtualAndroidInput.Shared.SetAxis(TRInputId.cameraX, aimX);
			VirtualAndroidInput.Shared.SetAxis(TRInputId.cameraY, aimY);
			return false;
		}

		private void ZeroAxis()
		{
			VirtualAndroidInput.Shared.SetAxis(TRInputId.cameraX, 0f);
			VirtualAndroidInput.Shared.SetAxis(TRInputId.cameraY, 0f);
		}
	}

	internal sealed class TouchTapCatcherWidget : MonoBehaviour, IPointerDownHandler
	{
		public AndroidTouchOverlay owner;

		public void OnPointerDown(PointerEventData eventData)
		{
			if (owner != null)
			{
				owner.OnTitleTapped();
			}
		}
	}
}
#endif
