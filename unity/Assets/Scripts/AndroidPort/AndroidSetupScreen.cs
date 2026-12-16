#if UNITY_ANDROID
using System;
using System.Collections;
using UnityEngine;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// D3-01 — first-run missing-assets / version-mismatch setup screen.
	///
	/// Runs BEFORE <c>Bootstrap</c> loads the intro/core bundles (see
	/// <see cref="WaitUntilAssetsReadyAsync"/>), so a thin APK launched on a clean
	/// install shows a readable setup card with an in-app importer instead of
	/// hanging on a black screen or failing every bundle load.
	///
	/// Design constraints (why this looks the way it does):
	/// <list type="bullet">
	/// <item>Compiled into Release Android players (only the
	/// <c>#if UNITY_ANDROID</c> guard applies — NOT a development-build guard),
	/// and completely independent of <c>AndroidFpsOverlay</c>, the
	/// <c>user_interface</c> bundle, TMP fonts and Rewired: none of them can be
	/// assumed to work before the asset set exists.</item>
	/// <item>IMGUI (<see cref="MonoBehaviour.OnGUI"/>) with runtime-scaled font
	/// sizes, so it renders at 1080p on a Retroid Pocket 6 and on phones without
	/// shipping any UI assets in the APK.</item>
	/// <item>Input is the pre-Rewired legacy stack (D-Pad HAT + left stick +
	/// keyboard + touch via <see cref="GUI.Button"/>), because Rewired's maps are
	/// part of the not-yet-loaded game state. The joystick slot comes from
	/// <see cref="AndroidInputDeviceProbe.ActiveJoystickSlot"/> with a safe
	/// 1..4 fallback and every axis/key read is wrapped in <c>try/catch</c>.</item>
	/// <item>The screen adds its own solid-colour camera:
	/// <c>Bootstrap.unity</c> ships no camera, so without one the backbuffer is
	/// never cleared behind the card.</item>
	/// </list>
	/// </summary>
	public sealed class AndroidSetupScreen : MonoBehaviour
	{
		/// <summary>Actions the card can expose. Order defines selection order.</summary>
		private enum SetupAction
		{
			ImportZip = 0,
			ImportFolder = 1,
			Retry = 2,
			ContinueAnyway = 3,
			CancelImport = 4
		}

		/// <summary>Seconds between repeated D-Pad/stick navigation steps.</summary>
		private const float NavigationRepeatDelay = 0.22f;

		/// <summary>Native importer poll cadence (D3-03 expects ~0.1 s).</summary>
		private const float ImportPollInterval = 0.1f;

		private const string OkColor = "#7CE38B";
		private const string WarnColor = "#FFC857";
		private const string ErrorColor = "#FF6B6B";
		private const string MutedColor = "#B8BEC8";

		// Pre-built axis names for slots 1..4: the legacy Input Manager XML
		// project settings define Joy1Axis1..Joy16Axis29. The HAT pair (6 =
		// HAT_Y) is the d-pad; axis 2 is the left-stick Y (up is negative on
		// Android — the same raw convention AndroidGamepadInput inverts for
		// gameplay). Building the strings once keeps the per-frame poll allocation
		// free.
		private static readonly string[] HatYAxisNames = { "Joy1Axis6", "Joy2Axis6", "Joy3Axis6", "Joy4Axis6" };
		private static readonly string[] LeftStickYAxisNames = { "Joy1Axis2", "Joy2Axis2", "Joy3Axis2", "Joy4Axis2" };

		/// <summary>
		/// True while the first-run setup card is on screen. Read by the touch
		/// overlay so it never draws over or intercepts taps meant for setup
		/// (the setup screen owns its own IMGUI touch/button handling).
		/// </summary>
		public static bool IsShowing { get; private set; }

		private AndroidContent.ExternalAssetsStatus status;
		private SafImportSnapshot importSnapshot;
		private bool importActive;
		private bool finished;
		private int selectedIndex;
		private float navigationCooldown;
		private float nextImportPollTime;
		private int lastStatusLogHash;
		private string actionMessage = string.Empty;

		// IMGUI state. GUIStyle construction must happen inside OnGUI (GUI.skin is
		// only valid there), and the cached styles are rebuilt when the screen
		// height changes (resolution/orientation change).
		private GUIStyle headerStyle;
		private GUIStyle bodyStyle;
		private GUIStyle smallStyle;
		private GUIStyle buttonStyle;
		private Texture2D whiteTexture;
		private int styleScreenHeight;

		/// <summary>True once the gate is satisfied (or the user chose to continue).</summary>
		public bool Finished
		{
			get
			{
				return finished;
			}
		}

		/// <summary>
		/// D3-01 gate: returns immediately (zero frames, no GameObject) when the
		/// external asset set is complete and ABI-compatible. Otherwise it shows the
		/// setup card until the user imports the converter output (or explicitly
		/// continues past an ABI-only mismatch), then refreshes the bundle registry
		/// so <c>Bootstrap</c> can boot straight into the game without a restart.
		/// </summary>
		public static IEnumerator WaitUntilAssetsReadyAsync(AndroidAssets androidAssets)
		{
			AndroidContent.ExternalAssetsStatus initialStatus = AndroidContent.CheckExternalAssetsStatus();
			if (initialStatus.IsFullyReady)
			{
				yield break;
			}

			GameObject holder = new GameObject("AndroidSetupScreen");
			UnityEngine.Object.DontDestroyOnLoad(holder);
			AndroidSetupScreen screen = holder.AddComponent<AndroidSetupScreen>();
			screen.Initialize(initialStatus);
			while (!screen.finished)
			{
				yield return null;
			}

			UnityEngine.Object.Destroy(holder);
			if (androidAssets != null)
			{
				// D3-03 follow-up: the import wrote new bundles into
				// persistentDataPath/Assets AFTER Bootstrap.Awake built the
				// registry — rebuild it so the very next
				// LoadAssetBundlesForSceneASync sees them.
				androidAssets.RefreshBundlePathsFromDisk();
			}
			// The imported Languages/*.fods are already on disk; this is the
			// version-stamp fast path (or a completed extraction when the APK still
			// bundles .fods).
			yield return AndroidContent.EnsureAndroidContentReady(AndroidContent.LanguagesDirName);
		}

		private void Initialize(AndroidContent.ExternalAssetsStatus initialStatus)
		{
			IsShowing = true;
			status = initialStatus;
			importSnapshot = new SafImportSnapshot();
			importSnapshot.CurrentFile = string.Empty;
			importSnapshot.StatusMessage = string.Empty;

			// Bootstrap.unity has no camera; without one the backbuffer is never
			// cleared behind the IMGUI card. A culling-mask-0 solid-colour camera is
			// the cheapest correct background (no scene content can leak through).
			Camera backgroundCamera = gameObject.AddComponent<Camera>();
			backgroundCamera.clearFlags = CameraClearFlags.SolidColor;
			backgroundCamera.backgroundColor = new Color(0.055f, 0.065f, 0.08f, 1f);
			backgroundCamera.cullingMask = 0;
			backgroundCamera.depth = -100f;
			backgroundCamera.allowHDR = false;
			backgroundCamera.allowMSAA = false;
			backgroundCamera.useOcclusionCulling = false;

			// A terminal state left over from an earlier attempt in this process
			// (e.g. a setup screen recreated after a pause) would make the progress
			// line lie: clear it before the first poll.
			SafImportSnapshot existing = AndroidSafImporter.PollStatus();
			if (existing.State == SafImportState.Done || existing.State == SafImportState.Error || existing.State == SafImportState.Cancelled)
			{
				AndroidSafImporter.ResetState();
			}

			LogStatus("screen opened");
		}

		private void Update()
		{
			if (finished)
			{
				return;
			}

			float now = Time.unscaledTime;
			if (importActive && now >= nextImportPollTime)
			{
				nextImportPollTime = now + ImportPollInterval;
				PollImport();
				if (finished)
				{
					return;
				}
			}

			int actionCount = GetActionCount();
			if (actionCount <= 0)
			{
				return;
			}
			if (selectedIndex >= actionCount)
			{
				selectedIndex = actionCount - 1;
			}
			if (selectedIndex < 0)
			{
				selectedIndex = 0;
			}

			navigationCooldown -= Time.unscaledDeltaTime;
			int direction = ReadNavigationDirection();
			if (direction != 0)
			{
				if (navigationCooldown <= 0f)
				{
					selectedIndex = (selectedIndex + direction + actionCount) % actionCount;
					navigationCooldown = NavigationRepeatDelay;
				}
			}
			else if (navigationCooldown < 0f)
			{
				navigationCooldown = 0f;
			}

			if (ReadConfirmPressed())
			{
				InvokeAction(selectedIndex);
			}
			else if (ReadCancelPressed())
			{
				OnCancelPressed();
			}
		}

		private void PollImport()
		{
			importSnapshot = AndroidSafImporter.PollStatus();
			switch (importSnapshot.State)
			{
				case SafImportState.Done:
					importActive = false;
					actionMessage = string.Empty;
					// The Java side reports Done only after its final move; re-run
					// the D3-02 check now so a completed import auto-proceeds.
					RefreshStatus();
					if (status.IsFullyReady)
					{
						Finish();
					}
					break;
				case SafImportState.Error:
					importActive = false;
					actionMessage = string.IsNullOrEmpty(importSnapshot.StatusMessage)
						? "Import failed. Check the ZIP/folder and try again."
						: "Import failed: " + importSnapshot.StatusMessage;
					break;
				case SafImportState.Cancelled:
					importActive = false;
					actionMessage = "Import cancelled.";
					break;
			}
		}

		private void RefreshStatus()
		{
			status = AndroidContent.CheckExternalAssetsStatus();
			LogStatus("status refreshed");
		}

		private void Finish()
		{
			if (finished)
			{
				return;
			}
			finished = true;
			IsShowing = false;
			Debug.Log("[Android] Setup complete: continuing with game boot.");
		}

		private void OnDestroy()
		{
			if (IsShowing)
			{
				IsShowing = false;
			}
		}

		private bool ShowContinueAnyway
		{
			get
			{
				return status.CoreFilesReady && (status.ShaderAbiMismatch || status.VersionBundleCountMismatch);
			}
		}

		private bool ShowCancelImport
		{
			get
			{
				return importActive;
			}
		}

		private int GetActionCount()
		{
			int count = 3; // Import ZIP, Import folder, Retry
			if (ShowContinueAnyway)
			{
				count++;
			}
			if (ShowCancelImport)
			{
				count++;
			}
			return count;
		}

		private SetupAction GetActionAt(int index)
		{
			switch (index)
			{
				case 0:
					return SetupAction.ImportZip;
				case 1:
					return SetupAction.ImportFolder;
				case 2:
					return SetupAction.Retry;
				case 3:
					return ShowContinueAnyway ? SetupAction.ContinueAnyway : SetupAction.CancelImport;
				default:
					return SetupAction.CancelImport;
			}
		}

		private static string GetActionLabel(SetupAction action)
		{
			switch (action)
			{
				case SetupAction.ImportZip:
					return "Import Converted ZIP (brc-android-assets.zip)";
				case SetupAction.ImportFolder:
					return "Import Converted Folder (brc-android-data/)";
				case SetupAction.Retry:
					return "Retry / Check Again";
				case SetupAction.ContinueAnyway:
					return "Continue Anyway (May Render Incorrectly)";
				case SetupAction.CancelImport:
					return "Cancel Import";
				default:
					return string.Empty;
			}
		}

		private void InvokeAction(int index)
		{
			if (index < 0 || index >= GetActionCount())
			{
				return;
			}
			switch (GetActionAt(index))
			{
				case SetupAction.ImportZip:
					importActive = AndroidSafImporter.LaunchZipPicker();
					actionMessage = importActive
						? string.Empty
						: "Could not open the Android document picker. Retry after copying brc-android-assets.zip to Download/.";
					nextImportPollTime = 0f;
					break;
				case SetupAction.ImportFolder:
					importActive = AndroidSafImporter.LaunchFolderPicker();
					actionMessage = importActive
						? string.Empty
						: "Could not open the Android folder picker. Retry after copying brc-android-data/ to Download/.";
					nextImportPollTime = 0f;
					break;
				case SetupAction.Retry:
					actionMessage = string.Empty;
					RefreshStatus();
					break;
				case SetupAction.ContinueAnyway:
					if (ShowContinueAnyway)
					{
						Finish();
					}
					break;
				case SetupAction.CancelImport:
					AndroidSafImporter.CancelImport();
					break;
			}
		}

		private void OnCancelPressed()
		{
			// There is no "skip setup" on B: the core files are mandatory. While an
			// import runs, B cancels it (the picker itself handles its own back
			// navigation natively).
			if (importActive)
			{
				AndroidSafImporter.CancelImport();
			}
		}

		// ------------------------------------------------------------------
		// Pre-Rewired input (legacy Input Manager)
		// ------------------------------------------------------------------

		private static int PreferredJoystickSlot()
		{
			if (AndroidInputDeviceProbe.HasSnapshot)
			{
				return Mathf.Clamp(AndroidInputDeviceProbe.ActiveJoystickSlot, 1, 4);
			}
			return 1;
		}

		private static float SafeGetAxis(string axisName)
		{
			try
			{
				return Input.GetAxis(axisName);
			}
			catch (Exception)
			{
				// Axis not present in this project's InputManager: treat as rest.
				return 0f;
			}
		}

		private static bool SafeGetKey(KeyCode key)
		{
			try
			{
				return Input.GetKey(key);
			}
			catch (Exception)
			{
				return false;
			}
		}

		private static bool SafeGetKeyDown(KeyCode key)
		{
			try
			{
				return Input.GetKeyDown(key);
			}
			catch (Exception)
			{
				return false;
			}
		}

		/// <summary>
		/// Strongest deflected axis across slots, preferring the pad's reported
		/// slot. Reading a slotless <c>Joy1*</c> axis would silently miss a pad
		/// that landed on slot 2+ behind a ghost virtual HID.
		/// </summary>
		private static float ReadStrongestAxis(string[] axisNames, int preferredSlot)
		{
			int preferredIndex = Mathf.Clamp(preferredSlot, 1, axisNames.Length) - 1;
			float strongest = SafeGetAxis(axisNames[preferredIndex]);
			if (Mathf.Abs(strongest) >= 0.5f)
			{
				return strongest;
			}
			for (int i = 0; i < axisNames.Length; i++)
			{
				if (i == preferredIndex)
				{
					continue;
				}
				float value = SafeGetAxis(axisNames[i]);
				if (Mathf.Abs(value) > Mathf.Abs(strongest))
				{
					strongest = value;
				}
			}
			return strongest;
		}

		/// <summary>-1 = up, +1 = down, 0 = neutral (D-Pad, left stick, W/S, arrows).</summary>
		private static int ReadNavigationDirection()
		{
			if (SafeGetKey(KeyCode.UpArrow) || SafeGetKey(KeyCode.W))
			{
				return -1;
			}
			if (SafeGetKey(KeyCode.DownArrow) || SafeGetKey(KeyCode.S))
			{
				return 1;
			}
			int preferredSlot = PreferredJoystickSlot();
			// HAT_Y: -1 = Up, +1 = Down (see AndroidGamepadInput.DPadYInvert).
			float hat = ReadStrongestAxis(HatYAxisNames, preferredSlot);
			if (hat <= -0.5f)
			{
				return -1;
			}
			if (hat >= 0.5f)
			{
				return 1;
			}
			// Left-stick Y: Android reports up as negative (the gameplay adapter
			// inverts it; the raw value is used here).
			float stick = ReadStrongestAxis(LeftStickYAxisNames, preferredSlot);
			if (stick <= -0.5f)
			{
				return -1;
			}
			if (stick >= 0.5f)
			{
				return 1;
			}
			return 0;
		}

		private static KeyCode GetJoystickButtonKey(int slot, int buttonIndex)
		{
			int index = Mathf.Clamp(buttonIndex, 0, 19);
			switch (Mathf.Clamp(slot, 1, 4))
			{
				case 2:
					return (KeyCode)((int)KeyCode.Joystick2Button0 + index);
				case 3:
					return (KeyCode)((int)KeyCode.Joystick3Button0 + index);
				case 4:
					return (KeyCode)((int)KeyCode.Joystick4Button0 + index);
				default:
					return (KeyCode)((int)KeyCode.Joystick1Button0 + index);
			}
		}

		private static bool ReadConfirmPressed()
		{
			if (SafeGetKeyDown(KeyCode.Return) || SafeGetKeyDown(KeyCode.KeypadEnter) || SafeGetKeyDown(KeyCode.Space))
			{
				return true;
			}
			int preferredSlot = PreferredJoystickSlot();
			if (SafeGetKeyDown(GetJoystickButtonKey(preferredSlot, 0)))
			{
				return true;
			}
			// Explicit Joystick1 factor: the pad may be on another slot (and an
			// undefined-but-valid slot axis never throws here).
			return preferredSlot != 1 && SafeGetKeyDown(KeyCode.Joystick1Button0);
		}

		private static bool ReadCancelPressed()
		{
			if (SafeGetKeyDown(KeyCode.Escape))
			{
				return true;
			}
			int preferredSlot = PreferredJoystickSlot();
			if (SafeGetKeyDown(GetJoystickButtonKey(preferredSlot, 1)))
			{
				return true;
			}
			return preferredSlot != 1 && SafeGetKeyDown(KeyCode.Joystick1Button1);
		}

		// ------------------------------------------------------------------
		// Text helpers
		// ------------------------------------------------------------------

		private void LogStatus(string reason)
		{
			string description = "bundles=" + status.ExternalBundlesFound + "/" + status.ExternalBundlesExpected
				+ " languages=" + status.LanguagesFound + "/" + status.LanguagesExpected
				+ (status.HasEnglishLanguage ? " english=ok" : " english=MISSING")
				+ " shaders=" + (status.HasBundledOrExternalShaders ? "ok" : "MISSING")
				+ " stamp=" + (!status.HasVersionManifest ? "none" : ((status.ShaderAbiMismatch || status.VersionBundleCountMismatch) ? "MISMATCH" : "ok"));
			if (!string.IsNullOrEmpty(status.MissingSample))
			{
				description = description + " missing=[" + status.MissingSample + "]";
			}
			int hash = description.GetHashCode();
			if (hash == lastStatusLogHash)
			{
				return;
			}
			lastStatusLogHash = hash;
			Debug.Log("[Android] Setup " + reason + ": " + description);
		}

		private static string ChecklistLine(string label, string value, string color)
		{
			return "<color=" + MutedColor + ">" + label + ":</color> <color=" + color + ">" + value + "</color>";
		}

		private string BuildBundlesLine()
		{
			bool complete = status.ExternalBundlesFound >= status.ExternalBundlesExpected;
			string value = status.ExternalBundlesFound + " / " + status.ExternalBundlesExpected;
			if (!complete)
			{
				value = value + "  missing: " + (string.IsNullOrEmpty(status.MissingSample) ? "?" : status.MissingSample);
			}
			string color = complete ? OkColor : ((status.ExternalBundlesFound > 0) ? WarnColor : ErrorColor);
			return ChecklistLine("AssetBundles", value, color);
		}

		private string BuildLanguagesLine()
		{
			string value = status.LanguagesFound + " / " + status.LanguagesExpected
				+ " (English: " + (status.HasEnglishLanguage ? "OK" : "MISSING") + ")";
			string color = !status.HasEnglishLanguage
				? ErrorColor
				: ((status.LanguagesFound >= status.LanguagesExpected) ? OkColor : WarnColor);
			return ChecklistLine("Languages", value, color);
		}

		private string BuildShadersLine()
		{
			string value;
			string color;
			if (AndroidContent.HasExternalShadersOverride())
			{
				value = "External Override (" + AndroidContent.ExternalShadersOverrideSentinel + ")";
				color = OkColor;
			}
			else if (status.HasBundledOrExternalShaders)
			{
				value = "Bundled in APK";
				color = OkColor;
			}
			else
			{
				value = "MISSING (no APK copy and no external common_game_shaders)";
				color = ErrorColor;
			}
			return ChecklistLine("Shaders (common_game_shaders)", value, color);
		}

		private string BuildVersionLine()
		{
			if (!status.HasVersionManifest)
			{
				return ChecklistLine("Version / Shader ABI", "Not present (legacy/dev layout - accepted)", WarnColor);
			}
			if (status.ShaderAbiMismatch || status.VersionBundleCountMismatch)
			{
				string foundAbi = string.IsNullOrEmpty(status.FoundShaderAbiVersion) ? "unknown" : status.FoundShaderAbiVersion;
				string value = "MISMATCH (expected " + AndroidContent.ExpectedShaderAbiVersion + ", found " + foundAbi
					+ "; bundleCount " + status.VersionBundleCount + "/" + AndroidContent.ExpectedBundleCount
					+ ") - re-run brc-android-convert";
				return ChecklistLine("Version / Shader ABI", value, ErrorColor);
			}
			return ChecklistLine("Version / Shader ABI", "OK (ABI " + status.FoundShaderAbiVersion + ", " + status.VersionBundleCount + " bundles)", OkColor);
		}

		private static string BuildInstructions()
		{
			return "1. Run brc-android-convert on your GOG PC copy.\n"
				+ "2. Copy brc-android-assets.zip or brc-android-data/ to Download/ (or a microSD card).\n"
				+ "3. Select it below - or push the converted Assets/ + Languages/ manually to Android/data/red.cyberhead.brc/files/.";
		}

		private static string TrimFileName(string path)
		{
			if (string.IsNullOrEmpty(path))
			{
				return string.Empty;
			}
			int slash = Mathf.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
			string name = (slash >= 0 && slash + 1 < path.Length) ? path.Substring(slash + 1) : path;
			return (name.Length > 48) ? name.Substring(0, 48) + "..." : name;
		}

		// ------------------------------------------------------------------
		// IMGUI
		// ------------------------------------------------------------------

		private void EnsureStyles()
		{
			if (whiteTexture == null)
			{
				whiteTexture = Texture2D.whiteTexture;
			}
			if (headerStyle != null && Mathf.Abs(Screen.height - styleScreenHeight) <= 8)
			{
				return;
			}
			styleScreenHeight = Screen.height;
			float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 1.5f);

			headerStyle = new GUIStyle(GUI.skin.label);
			headerStyle.fontSize = Mathf.RoundToInt(36f * scale);
			headerStyle.fontStyle = FontStyle.Bold;
			headerStyle.alignment = TextAnchor.MiddleLeft;
			headerStyle.richText = true;
			headerStyle.wordWrap = false;

			bodyStyle = new GUIStyle(GUI.skin.label);
			bodyStyle.fontSize = Mathf.RoundToInt(22f * scale);
			bodyStyle.richText = true;
			bodyStyle.wordWrap = true;
			bodyStyle.alignment = TextAnchor.UpperLeft;

			smallStyle = new GUIStyle(GUI.skin.label);
			smallStyle.fontSize = Mathf.RoundToInt(19f * scale);
			smallStyle.richText = true;
			smallStyle.wordWrap = true;
			smallStyle.alignment = TextAnchor.UpperLeft;

			buttonStyle = new GUIStyle(GUI.skin.button);
			buttonStyle.fontSize = Mathf.RoundToInt(22f * scale);
			buttonStyle.alignment = TextAnchor.MiddleLeft;
			buttonStyle.richText = false;
			buttonStyle.padding = new RectOffset(Mathf.RoundToInt(18f * scale), Mathf.RoundToInt(18f * scale), 0, 0);
		}

		private void OnGUI()
		{
			if (finished)
			{
				return;
			}
			EnsureStyles();

			float scale = Mathf.Clamp(Screen.height / 1080f, 0.75f, 1.5f);
			float margin = 16f * scale;
			float cardWidth = Mathf.Clamp(Screen.width - margin * 2f, 480f, 1220f * scale);
			float padding = 26f * scale;
			float lineHeight = 27f * scale;
			float headerHeight = 46f * scale;
			float buttonHeight = 50f * scale;
			float buttonGap = 10f * scale;

			int actionCount = GetActionCount();
			float progressHeight = importActive ? lineHeight * 2.8f : 0f;
			float messageHeight = string.IsNullOrEmpty(actionMessage) ? 0f : lineHeight * 1.3f;
			float buttonsHeight = (actionCount > 0) ? (actionCount * (buttonHeight + buttonGap) - buttonGap) : 0f;
			float footerHeight = lineHeight * 1.9f;
			float cardHeight = padding * 2f
				+ headerHeight + lineHeight * 0.9f
				+ lineHeight * 4f
				+ lineHeight * 0.7f + lineHeight * 3.2f
				+ messageHeight
				+ progressHeight
				+ buttonsHeight + lineHeight * 0.8f
				+ footerHeight;
			cardHeight = Mathf.Min(cardHeight, Screen.height - margin * 2f);
			Rect card = new Rect((Screen.width - cardWidth) * 0.5f, (Screen.height - cardHeight) * 0.5f, cardWidth, cardHeight);

			// Dim the (empty) scene, then the card itself + accent rule.
			GUI.color = new Color(0f, 0f, 0f, 0.62f);
			GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), whiteTexture);
			GUI.color = new Color(0.075f, 0.085f, 0.105f, 0.98f);
			GUI.DrawTexture(card, whiteTexture);
			GUI.color = new Color(1f, 0.655f, 0.2f, 1f);
			GUI.DrawTexture(new Rect(card.x, card.y, card.width, 4f * scale), whiteTexture);
			GUI.color = Color.white;

			float x = card.x + padding;
			float contentWidth = card.width - padding * 2f;
			float y = card.y + padding;

			GUI.Label(new Rect(x, y, contentWidth, headerHeight), "Bomb Rush Cyberfunk - Android Setup", headerStyle);
			y += headerHeight;
			GUI.Label(new Rect(x, y, contentWidth, lineHeight * 0.9f), "First-run asset setup: the converted GOG assets are not installed yet.", smallStyle);
			y += lineHeight * 0.9f + lineHeight * 0.7f;

			GUI.Label(new Rect(x, y, contentWidth, lineHeight), BuildBundlesLine(), bodyStyle);
			y += lineHeight;
			GUI.Label(new Rect(x, y, contentWidth, lineHeight), BuildLanguagesLine(), bodyStyle);
			y += lineHeight;
			GUI.Label(new Rect(x, y, contentWidth, lineHeight), BuildShadersLine(), bodyStyle);
			y += lineHeight;
			GUI.Label(new Rect(x, y, contentWidth, lineHeight), BuildVersionLine(), bodyStyle);
			y += lineHeight;

			y += lineHeight * 0.7f;
			GUI.Label(new Rect(x, y, contentWidth, lineHeight * 3.2f), BuildInstructions(), bodyStyle);
			y += lineHeight * 3.2f;

			if (!string.IsNullOrEmpty(actionMessage))
			{
				GUI.Label(new Rect(x, y, contentWidth, messageHeight), "<color=" + ErrorColor + ">" + actionMessage + "</color>", smallStyle);
				y += messageHeight;
			}

			if (importActive)
			{
				DrawImportProgress(x, ref y, contentWidth, lineHeight, scale);
			}

			y += lineHeight * 0.8f;
			for (int i = 0; i < actionCount; i++)
			{
				Rect buttonRect = new Rect(x, y, contentWidth, buttonHeight);
				if (i == selectedIndex)
				{
					// Visible focus ring for gamepad navigation.
					GUI.color = new Color(1f, 0.655f, 0.2f, 0.95f);
					GUI.DrawTexture(new Rect(buttonRect.x - 3f * scale, buttonRect.y - 3f * scale, buttonRect.width + 6f * scale, buttonRect.height + 6f * scale), whiteTexture);
					GUI.color = Color.white;
				}
				if (GUI.Button(buttonRect, GetActionLabel(GetActionAt(i)), buttonStyle))
				{
					selectedIndex = i;
					InvokeAction(i);
					if (finished)
					{
						return;
					}
				}
				y += buttonHeight + buttonGap;
			}

			float footerY = card.y + card.height - padding - footerHeight;
			GUI.Label(new Rect(x, footerY, contentWidth, footerHeight),
				"<color=" + MutedColor + ">D-Pad / Left Stick: select    A: confirm    B: cancel</color>\n"
				+ "<color=" + MutedColor + ">Target: " + AndroidContent.PersistentBundlesDir + "</color>", smallStyle);
		}

		private void DrawImportProgress(float x, ref float y, float width, float lineHeight, float scale)
		{
			bool indeterminate = importSnapshot.FilesTotal <= 0;
			float fraction = 0f;
			if (!indeterminate)
			{
				fraction = Mathf.Clamp01((float)importSnapshot.FilesCopied / importSnapshot.FilesTotal);
			}
			float barHeight = 16f * scale;
			Rect bar = new Rect(x, y, width, barHeight);
			GUI.color = new Color(0.25f, 0.27f, 0.31f, 1f);
			GUI.DrawTexture(bar, whiteTexture);
			if (indeterminate)
			{
				// Smooth animated sweep bar while scanning a folder, opening a ZIP,
				// or streaming from a non-seekable SAF provider so the screen never
				// looks frozen at 0/0.
				float pulseWidth = bar.width * 0.26f;
				float travel = Mathf.Max(0f, bar.width - pulseWidth);
				float phase = Mathf.PingPong(Time.realtimeSinceStartup * 0.85f, 1f);
				GUI.color = new Color(1f, 0.655f, 0.2f, 1f);
				GUI.DrawTexture(new Rect(bar.x + travel * phase, bar.y, pulseWidth, bar.height), whiteTexture);
			}
			else if (fraction > 0f)
			{
				GUI.color = new Color(1f, 0.655f, 0.2f, 1f);
				GUI.DrawTexture(new Rect(bar.x, bar.y, bar.width * fraction, bar.height), whiteTexture);
			}
			GUI.color = Color.white;
			y += barHeight + lineHeight * 0.25f;

			float megabytes = importSnapshot.BytesCopied / (1024f * 1024f);
			string statusText;
			if (!indeterminate)
			{
				statusText = importSnapshot.FilesCopied + "/" + importSnapshot.FilesTotal
					+ " files (" + megabytes.ToString("F1") + " MB)";
			}
			else if (importSnapshot.FilesCopied > 0 || importSnapshot.BytesCopied > 0)
			{
				statusText = importSnapshot.FilesCopied + " files (" + megabytes.ToString("F1") + " MB)";
			}
			else
			{
				int dots = ((int)(Time.realtimeSinceStartup * 2.5f) % 3) + 1;
				string suffix = new string('.', dots);
				string msg = string.IsNullOrEmpty(importSnapshot.StatusMessage)
					? "Preparing import"
					: importSnapshot.StatusMessage.TrimEnd('.');
				statusText = msg + suffix;
			}
			if (!string.IsNullOrEmpty(importSnapshot.CurrentFile))
			{
				statusText = statusText + " - " + TrimFileName(importSnapshot.CurrentFile);
			}
			else if (!indeterminate && !string.IsNullOrEmpty(importSnapshot.StatusMessage))
			{
				statusText = statusText + " - " + importSnapshot.StatusMessage;
			}
			GUI.Label(new Rect(x, y, width, lineHeight * 1.2f), "<color=" + MutedColor + ">" + statusText + "</color>", smallStyle);
			y += lineHeight * 1.2f;
		}
	}
}
#endif
