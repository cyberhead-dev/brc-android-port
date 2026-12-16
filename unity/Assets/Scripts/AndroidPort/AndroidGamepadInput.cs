using System;
using System.Collections.Generic;
using UnityEngine;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Gamepad-first Android input adapter (Legacy Input Manager backend).
	///
	/// Rewired stays the primary path: <see cref="GameInput"/> polls it and the
	/// canonical Android maps (<c>GameInput.ApplyAndroidStandardGamepadMaps</c>)
	/// give it the universal Unity Android gamepad layout. This adapter is the
	/// documented fallback for the (unlikely) case where Rewired fails to
	/// initialise at all — it is keyed by the SAME <see cref="TRInputId"/> action
	/// ids so behaviour is directly comparable — and the tuning reference for the
	/// legacy axis/button numbers.
	///
	/// Layout (Unity's documented universal Android gamepad mapping — no
	/// per-device calibration, no vendor ids):
	/// <list type="bullet">
	/// <item>Sticks: <c>Joy{n}Axis1/2</c> = left X/Y, <c>Joy{n}Axis3/4</c> =
	/// right X/Y. Android reports sticks up/left as negative; the left-stick Y
	/// is inverted (<see cref="InvertLeftY"/>) to match Rewired's up-positive
	/// convention, the right stick is already correct on device
	/// (<see cref="CameraYInvert"/> = false).</item>
	/// <item>D-pad: the analog HAT pair <c>Joy{n}Axis5/6</c>
	/// (HAT_X = -1 Left / +1 Right, HAT_Y = -1 Up / +1 Down).</item>
	/// <item>Triggers: <c>Joy{n}Axis12</c> = AXIS_GAS (RT) and
	/// <c>Joy{n}Axis13</c> = AXIS_BRAKE (LT). Android mirrors
	/// <c>AXIS_RTRIGGER-&gt;GAS</c> and <c>AXIS_LTRIGGER-&gt;BRAKE</c> since
	/// API 18, so those two Unity axes carry every pad's analog triggers.</item>
	/// <item>Buttons: <c>Joystick{n}Button0..11</c> = A, B, X, Y, LB, RB,
	/// LT(digital), RT(digital), L3, R3, START, SELECT — the same ids the
	/// canonical Rewired maps use (buttons 32..43).</item>
	/// </list>
	///
	/// The joystick <b>slot</b> comes from
	/// <see cref="AndroidInputDeviceProbe.ActiveJoystickSlot"/>: a ghost
	/// virtual/sensor HID claiming slot 1 pushes the real pad to slot 2+, and
	/// reading <c>Joy1*</c> would then silently return nothing. Axis names are
	/// pre-built per slot (<c>Joy{1..4}Axis{1..28}</c>, matching the
	/// InputManager.asset definitions) and button key codes are resolved per slot
	/// by <see cref="GetSlotKeyCode"/>, so no per-poll string allocation happens.
	///
	/// Virtual-input seam: <see cref="VirtualOverride"/> (normally
	/// <see cref="VirtualAndroidInput.Shared"/>) is consulted first while it
	/// reports <see cref="IAndroidInputSource.IsConnected"/>, so the future touch
	/// overlay can drive gameplay input without code changes.
	/// </summary>
	public static class AndroidGamepadInput
	{
		/// <summary>Injectable overlay source. Null = physical gamepad only.</summary>
		public static IAndroidInputSource VirtualOverride;

		/// <summary>Stick deadzone applied to every axis read. Rewired default is ~0.2.</summary>
		public static float AxisDeadzone = 0.19f;

		/// <summary>Threshold past which a stick direction counts as a button press.</summary>
		public static float AxisButtonThreshold = 0.5f;

		// --- Stick axis numbers (Unity legacy "Joy{n}AxisN", 1-based). ---
		public static int MoveXAxis = 1;
		public static int MoveYAxis = 2;
		public static int CameraXAxis = 3;
		public static int CameraYAxis = 4;
		public static int DPadXAxis = 5;
		public static int DPadYAxis = 6;

		// Android reports stick up as negative; Unity passes that through, so the
		// left stick is inverted to match Rewired's up-positive convention
		// (moveY positive = moveUp, menuY positive = menuUp). The right stick is
		// already correct on device, so CameraYInvert stays false.
		public static bool InvertLeftY = true;

		public static bool CameraYInvert = false;

		public static bool DPadYInvert = true;

		/// <summary>
		/// Touch-as-mouse camera kill switch. BRC binds cameraX/cameraY to the
		/// Mouse controller, and on Android touchscreen drags arrive as mouse
		/// input — orbiting the camera during gamepad play. While false (default),
		/// GameInput disables the Rewired Mouse controller at init. The Phase 5
		/// touch overlay can opt back in by setting this true before Core init.
		/// Gamepad right stick and desktop mouse-look are unaffected.
		/// </summary>
		public static bool TouchCameraEnabled = false;

		// --- Button indices (Unity KEYCODE_BUTTON_* / Joystick{n}ButtonN). -----
		// This is Unity's documented, universal Android gamepad button order and
		// it is the SAME numbering the canonical Rewired maps use (buttons
		// 32..43 = index + 32):
		//   A=0  B=1  X=2  Y=3  LB=4  RB=5  LT=6  RT=7  L3=8  R3=9
		//   START=10  SELECT/BACK=11  (KEYCODE_BUTTON_SELECT)
		private const int ButtonIndexA = 0;
		private const int ButtonIndexB = 1;
		private const int ButtonIndexX = 2;
		private const int ButtonIndexY = 3;
		private const int ButtonIndexLb = 4;
		private const int ButtonIndexRb = 5;
		private const int ButtonIndexLt = 6;
		private const int ButtonIndexRt = 7;
		private const int ButtonIndexL3 = 8;
		private const int ButtonIndexR3 = 9;
		private const int ButtonIndexStart = 10;
		private const int ButtonIndexSelect = 11;

		/// <summary>
		/// Unity legacy axis for the LT analog trigger (Android <c>AXIS_BRAKE</c>,
		/// mirrored from <c>AXIS_LTRIGGER</c> since API 18), 0..1 with 0 at rest.
		/// </summary>
		public static int SlideTriggerAxis = 13;

		/// <summary>
		/// Analog trigger slide gate. The analog value is authoritative on its
		/// own — it is NOT gated behind the digital LT switch, because a pad's
		/// BTN_TL2 may close early or drop out near full travel (and pure-analog
		/// pads never emit it at all). The digital LT button remains the fallback
		/// only when the analog axis reads ~0.
		/// </summary>
		public static bool EnableSlideTriggerAxis = true;

		/// <summary>
		/// LT depression past this counts as a deliberate slide press.
		/// AXIS_BRAKE is 0..1 (0 at rest, 1 at full squeeze; on a -1..1 pad rest
		/// is -1, so a positive-only test is false-fire safe).
		/// </summary>
		public static float SlideTriggerThreshold = 0.5f;

		/// <summary>
		/// Analog magnitude at/below this is treated as "axis not driven"
		/// (digital trigger mode or a pad without analog triggers). Only then
		/// does the digital LT button act as the slide fallback.
		/// </summary>
		public static float SlideTriggerAnalogFloor = 0.05f;

		/// <summary>
		/// Unity legacy axis for the RT analog trigger (Android <c>AXIS_GAS</c>,
		/// mirrored from <c>AXIS_RTRIGGER</c> since API 18), 0..1 with 0 at rest.
		/// </summary>
		public static int BoostTriggerAxis = 12;

		/// <summary>
		/// Analog trigger boost gate. OR'd with the digital RT button — never a
		/// replacement — so a pure-analog pad still boosts and a digital-only pad
		/// still boosts.
		/// </summary>
		public static bool EnableBoostTriggerAxis = true;

		/// <summary>
		/// RT depression past this counts as a boost press (AXIS_GAS is 0..1).
		/// Positive-only, so a resting 0 (or -1 on a -1..1 pad) never false-fires.
		/// </summary>
		public static float BoostTriggerThreshold = 0.5f;

		/// <summary>True while the digital LT switch is held (KEYCODE_BUTTON_L2).</summary>
		public static bool IsSlideButtonPressed()
		{
			return IsButtonHeld(ButtonIndexLt);
		}

		/// <summary>
		/// Current LT analog depth (Android AXIS_BRAKE), or 0 when the analog gate
		/// is off/unavailable. Used by the probe overlay.
		/// </summary>
		public static float ReadSlideTriggerAxisValue()
		{
			if (!EnableSlideTriggerAxis || SlideTriggerAxis < 1)
			{
				return 0f;
			}
			return ReadJoystickAxis(SlideTriggerAxis, invert: false);
		}

		/// <summary>
		/// Full-press slide state (analog-gated). Used by the dev probe overlay.
		/// </summary>
		public static bool IsSlideFullPress()
		{
			return ReadSlideTriggerRaw();
		}

		/// <summary>True while the digital RT switch is held (KEYCODE_BUTTON_R2).</summary>
		public static bool IsBoostButtonPressed()
		{
			return IsButtonHeld(ButtonIndexRt);
		}

		/// <summary>
		/// Current RT analog depth (Android AXIS_GAS), or 0 when the analog gate is
		/// off/unavailable. Used by the probe overlay.
		/// </summary>
		public static float ReadBoostTriggerAxisValue()
		{
			if (!EnableBoostTriggerAxis || BoostTriggerAxis < 1)
			{
				return 0f;
			}
			return ReadJoystickAxis(BoostTriggerAxis, invert: false);
		}

		// Frame-stamped axis samples. RecordAxisSample stores this frame's
		// shaped value plus last frame's value, so GetAxisPreviousFrame can
		// answer like Rewired's GetAxisPrev without any per-frame allocation.
		private struct AxisSample
		{
			public int frame;

			public float previous;

			public float current;
		}

		private static readonly Dictionary<int, AxisSample> axisSamples = new Dictionary<int, AxisSample>();

		// Same idea for physical button-style actions: the Legacy Input
		// Manager has no GetButtonPrev, so GetButton records and
		// GetButtonPreviousFrame reads.
		private struct ButtonSample
		{
			public int frame;

			public bool previous;

			public bool current;
		}

		private static readonly Dictionary<int, ButtonSample> buttonSamples = new Dictionary<int, ButtonSample>();

		/// <summary>
		/// Pre-built <c>"Joy{slot}Axis{n}"</c> names for slots 1..4 and axis
		/// numbers 1..28 (matching the <c>Joy1Axis1..Joy16Axis29</c> definitions in
		/// InputManager.asset). Reading an axis used to build
		/// <c>"Joy1Axis" + axisNumber</c> with string concatenation on every poll —
		/// several allocations per frame on the fallback path.
		/// </summary>
		private static readonly string[][] JoystickAxisNames = CreateJoystickAxisNames();

		private static string[][] CreateJoystickAxisNames()
		{
			string[][] names = new string[4][];
			for (int slot = 0; slot < names.Length; slot++)
			{
				string[] slotNames = new string[29];
				for (int axis = 1; axis < slotNames.Length; axis++)
				{
					slotNames[axis] = "Joy" + (slot + 1) + "Axis" + axis;
				}
				names[slot] = slotNames;
			}
			return names;
		}

		/// <summary>Unity joystick slot the physical pad was resolved on (1..4).</summary>
		private static int CurrentSlot
		{
			get
			{
				return Mathf.Clamp(AndroidInputDeviceProbe.ActiveJoystickSlot, 1, 4);
			}
		}

		/// <summary>
		/// Key code of <paramref name="buttonIndex"/> (0..19) on the active
		/// joystick slot. <c>KeyCode.JoystickNButton0..19</c> are contiguous per
		/// joystick, so the slot selects a base and the index selects within it —
		/// no per-poll allocation and no <c>Joystick1*</c> hardcoding.
		/// </summary>
		private static KeyCode GetSlotKeyCode(int buttonIndex)
		{
			int index = Mathf.Clamp(buttonIndex, 0, 19);
			switch (CurrentSlot)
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

		private static bool IsButtonHeld(int buttonIndex)
		{
			try
			{
				return Input.GetKey(GetSlotKeyCode(buttonIndex));
			}
			catch (Exception)
			{
				return false;
			}
		}

		// Frame-stable cache for stick-as-button (D-pad) evaluation so that multiple
		// polls within one frame (held + down + up) all observe the same edge.
		private struct AxisButtonFrame
		{
			public int frame;
			public bool current;
			public bool previous;
		}

		private static readonly Dictionary<int, AxisButtonFrame> axisButtonFrames = new Dictionary<int, AxisButtonFrame>();

		/// <summary>True when at least one non-empty joystick is reported by Unity.</summary>
		public static bool IsConnected
		{
			get
			{
				string[] names = Input.GetJoystickNames();
				for (int i = 0; i < names.Length; i++)
				{
					if (!string.IsNullOrEmpty(names[i]))
					{
						return true;
					}
				}
				return false;
			}
		}

		/// <summary>
		/// True when a PHYSICAL gamepad control is active right now (Step 1 seam
		/// for the Step 2 overlay auto-hide: the overlay hides itself the instant
		/// the user touches a physical controller). Reads legacy Unity input
		/// directly and never consults <see cref="VirtualOverride"/>, so virtual
		/// touch state can never self-trigger it. Active = any face/shoulder /
		/// trigger / stick-click / START / SELECT button held, either stick past
		/// 0.25, the HAT pair past 0.25, or either analog trigger past 0.25.
		/// Zero allocation; safe to poll every frame while the overlay is up.
		/// </summary>
		public static bool HasPhysicalGamepadActivityThisFrame()
		{
			const float threshold = 0.25f;
			for (int buttonIndex = 0; buttonIndex <= 11; buttonIndex++)
			{
				if (IsButtonHeld(buttonIndex))
				{
					return true;
				}
			}
			if (Mathf.Abs(ReadJoystickAxis(MoveXAxis, invert: false)) > threshold)
			{
				return true;
			}
			if (Mathf.Abs(ReadJoystickAxis(MoveYAxis, InvertLeftY)) > threshold)
			{
				return true;
			}
			if (Mathf.Abs(ReadJoystickAxis(CameraXAxis, invert: false)) > threshold)
			{
				return true;
			}
			if (Mathf.Abs(ReadJoystickAxis(CameraYAxis, CameraYInvert)) > threshold)
			{
				return true;
			}
			if (Mathf.Abs(ReadJoystickAxis(DPadXAxis, invert: false)) > threshold)
			{
				return true;
			}
			if (Mathf.Abs(ReadJoystickAxis(DPadYAxis, invert: false)) > threshold)
			{
				return true;
			}
			if (ReadSlideTriggerAxisValue() > threshold)
			{
				return true;
			}
			if (ReadBoostTriggerAxisValue() > threshold)
			{
				return true;
			}
			return false;
		}

		/// <summary>One-line logcat summary of the live input path (Android-only callers).</summary>
		public static string DescribeInputPath(bool rewiredReady, bool hasRewiredPlayer)
		{
			string legacy = "";
			bool connected = false;
			try
			{
				// One GetJoystickNames() call per log line: the connected flag is
				// derived from the same array instead of calling it again through
				// the IsConnected getter.
				string[] names = Input.GetJoystickNames();
				legacy = string.Join(",", names);
				for (int i = 0; i < names.Length; i++)
				{
					if (!string.IsNullOrEmpty(names[i]))
					{
						connected = true;
						break;
					}
				}
			}
			catch (Exception ex)
			{
				legacy = "error:" + ex.GetType().Name;
			}
			return "[Android] Input path: Rewired isReady=" + rewiredReady + ", firstPlayer=" + hasRewiredPlayer + ", legacyJoysticks=[" + legacy + "], fallbackConnected=" + connected;
		}

		public static float GetAxis(int trInputId)
		{
			// Phase 5 virtual-overlay seam (Step 1 magnitude rule): while the
			// overlay is enabled and actually driving this axis (|v| > 0.001),
			// the larger of virtual vs physical wins — so a virtual stick /
			// menu axis drives cleanly while a resting touch stick (0) can
			// never clobber a physical gamepad. Disabled (the default): one
			// static branch, zero behavior change.
			float virtualValue = 0f;
			bool virtualActive = false;
			if (VirtualOverride != null && VirtualOverride.IsConnected)
			{
				virtualValue = VirtualOverride.GetAxis(trInputId);
				virtualActive = Mathf.Abs(virtualValue) > 0.001f;
			}
			float shaped = ReadShapedAxis(trInputId);
			if (virtualActive && Mathf.Abs(virtualValue) >= Mathf.Abs(shaped))
			{
				RecordAxisSample(trInputId, virtualValue);
				return virtualValue;
			}
			RecordAxisSample(trInputId, shaped);
			return shaped;
		}

		/// <summary>
		/// Last frame's shaped axis value, mirroring Rewired's
		/// <c>GetAxisPrev</c> for the fallback path used when Rewired is
		/// unavailable (<c>GameInput.GetAxisPreviousFrame</c>).
		/// </summary>
		public static float GetAxisPreviousFrame(int trInputId)
		{
			AxisSample sample;
			if (!axisSamples.TryGetValue(trInputId, out sample))
			{
				return 0f;
			}
			// Polled already this frame: "previous" is last frame's value.
			// Not polled yet this frame: the stored "current" still is.
			return sample.frame == Time.frameCount ? sample.previous : sample.current;
		}

		private static void RecordAxisSample(int trInputId, float value)
		{
			AxisSample sample;
			if (axisSamples.TryGetValue(trInputId, out sample) && sample.frame == Time.frameCount)
			{
				// Later poll within the same frame: keep the stored previous.
				sample.current = value;
			}
			else
			{
				sample.frame = Time.frameCount;
				sample.previous = sample.current;
				sample.current = value;
			}
			axisSamples[trInputId] = sample;
		}

		public static bool GetButton(int trInputId)
		{
			bool held;
			if (VirtualOverride != null && VirtualOverride.IsConnected && VirtualOverride.GetButton(trInputId))
			{
				held = true;
			}
			else
			{
				int buttonIndex = MapActionToButtonIndex(trInputId);
				held = (buttonIndex >= 0 && IsButtonHeld(buttonIndex)) || GetAxisButton(trInputId);
			}
			RecordButtonSample(trInputId, held);
			return held;
		}

		public static bool GetButtonDown(int trInputId)
		{
			if (VirtualOverride != null && VirtualOverride.IsConnected && VirtualOverride.GetButtonDown(trInputId))
			{
				return true;
			}
			int buttonIndex = MapActionToButtonIndex(trInputId);
			if (buttonIndex >= 0)
			{
				try
				{
					if (Input.GetKeyDown(GetSlotKeyCode(buttonIndex)))
					{
						return true;
					}
				}
				catch (Exception)
				{
					// Fall through to the axis-button edge cache.
				}
			}
			return GetAxisButtonDown(trInputId);
		}

		public static bool GetButtonUp(int trInputId)
		{
			if (VirtualOverride != null && VirtualOverride.IsConnected && VirtualOverride.GetButtonUp(trInputId))
			{
				return true;
			}
			int buttonIndex = MapActionToButtonIndex(trInputId);
			if (buttonIndex >= 0)
			{
				try
				{
					if (Input.GetKeyUp(GetSlotKeyCode(buttonIndex)))
					{
						return true;
					}
				}
				catch (Exception)
				{
					// Fall through to the axis-button edge cache.
				}
			}
			return GetAxisButtonUp(trInputId);
		}

		/// <summary>
		/// Previous frame's held state for the physical fallback path (used by
		/// <c>GameInput.GetButtonHeldPrevFrame</c> when Rewired is unavailable).
		/// </summary>
		public static bool GetButtonPreviousFrame(int trInputId)
		{
			ButtonSample sample;
			if (!buttonSamples.TryGetValue(trInputId, out sample))
			{
				return false;
			}
			return sample.frame == Time.frameCount ? sample.previous : sample.current;
		}

		private static void RecordButtonSample(int trInputId, bool value)
		{
			ButtonSample sample;
			if (buttonSamples.TryGetValue(trInputId, out sample) && sample.frame == Time.frameCount)
			{
				sample.current = value;
			}
			else
			{
				sample.frame = Time.frameCount;
				sample.previous = sample.current;
				sample.current = value;
			}
			buttonSamples[trInputId] = sample;
		}

		/// <summary>
		/// True when a physical button (or HAT/trigger axis button) produced a
		/// press this frame. Used by <c>GameInput.GetAnyButtonNew</c> when
		/// Rewired is unavailable.
		/// </summary>
		public static bool GetAnyButtonDown()
		{
			if (Input.anyKeyDown)
			{
				return true;
			}
			// HAT/trigger axes are not keys: poll their edge caches explicitly.
			return GetButtonDown(TRInputId.PhoneMoveUp)
				|| GetButtonDown(TRInputId.PhoneMoveDown)
				|| GetButtonDown(TRInputId.PhoneMoveLeft)
				|| GetButtonDown(TRInputId.PhoneMoveRight)
				|| GetButtonDown(TRInputId.dance)
				|| GetButtonDown(TRInputId.slide)
				|| GetButtonDown(TRInputId.boost);
		}

		/// <summary>
		/// Best-effort rumble for the Legacy-input fallback path. The Legacy Input
		/// Manager exposes no per-motor API, so this delegates to the platform
		/// haptics entry point (<see cref="AndroidInputDeviceProbe.TriggerVibration"/>),
		/// which drives the gamepad's own vibrators when Android can see them and
		/// otherwise falls back to the device vibrator.
		/// </summary>
		public static void Rumble(float leftMotor, float rightMotor)
		{
			AndroidInputDeviceProbe.TriggerVibration(leftMotor, rightMotor, 0f);
		}

		/// <summary>
		/// Shapes a raw fallback axis. Sticks use the circular radial deadzone
		/// (<see cref="ReadStickPairRadial"/>) so a diagonal push keeps its
		/// direction and full magnitude instead of being shaped per-axis.
		/// </summary>
		private static float ReadShapedAxis(int trInputId)
		{
			switch (trInputId)
			{
				case TRInputId.moveX:
				case TRInputId.menuX:
					return ReadStickPairRadial(MoveXAxis, MoveYAxis, InvertLeftY, AxisDeadzone).x;
				case TRInputId.moveY:
				case TRInputId.menuY:
					return ReadStickPairRadial(MoveXAxis, MoveYAxis, InvertLeftY, AxisDeadzone).y;
				case TRInputId.cameraX:
					return ReadStickPairRadial(CameraXAxis, CameraYAxis, CameraYInvert, AxisDeadzone).x;
				case TRInputId.cameraY:
					return ReadStickPairRadial(CameraXAxis, CameraYAxis, CameraYInvert, AxisDeadzone).y;
				default:
					// No other action is analog in this adapter: triggers and
					// the HAT are button-shaped via ReadAxisButtonRaw, so the
					// single-axis shaper stays intact for any future analog
					// action and yields a shaped zero today.
					return ApplyDeadzone(0f, AxisDeadzone);
			}
		}

		/// <summary>
		/// Circular (radial) deadzone for a stick pair. The deadzone applies to
		/// the vector magnitude and the surviving range [deadzone..1] is
		/// rescaled to [0..1], so diagonal steering keeps full magnitude.
		/// </summary>
		private static Vector2 ReadStickPairRadial(int xAxis, int yAxis, bool invertY, float deadzone)
		{
			float x = ReadJoystickAxis(xAxis, invert: false);
			float y = ReadJoystickAxis(yAxis, invertY);
			float magnitude = Mathf.Sqrt(x * x + y * y);
			if (magnitude <= deadzone || deadzone >= 1f)
			{
				return Vector2.zero;
			}
			// Clamp01 also covers over-unity diagonal magnitudes (both axes
			// fully deflected read sqrt(2)), so the result never exceeds unit
			// length.
			float shapedMagnitude = Mathf.Clamp01((magnitude - deadzone) / (1f - deadzone));
			float scale = shapedMagnitude / magnitude;
			return new Vector2(x * scale, y * scale);
		}

		private static float ReadJoystickAxis(int axisNumber, bool invert)
		{
			if (axisNumber < 1)
			{
				return 0f;
			}
			// Cached per-slot name lookup: no per-poll string allocation.
			string[] slotNames = JoystickAxisNames[CurrentSlot - 1];
			string axisName = axisNumber < slotNames.Length
				? slotNames[axisNumber]
				: "Joy" + CurrentSlot + "Axis" + axisNumber;
			float value;
			try
			{
				value = Input.GetAxis(axisName);
			}
			catch (Exception)
			{
				// Axis not defined in InputManager (e.g. stripped project settings).
				return 0f;
			}
			return invert ? -value : value;
		}

		/// <summary>
		/// Smooth deadzone: values inside <paramref name="deadzone"/> read 0 and
		/// the remaining active range [deadzone..1] is rescaled to [0..1], so
		/// there is no jump at the deadzone boundary. Fallback-only shaping (the
		/// live movement path is Rewired).
		/// </summary>
		private static float ApplyDeadzone(float value, float deadzone)
		{
			float abs = Mathf.Abs(value);
			if (abs < deadzone)
			{
				return 0f;
			}
			if (deadzone >= 1f)
			{
				return 0f;
			}
			return Mathf.Sign(value) * Mathf.Clamp01((abs - deadzone) / (1f - deadzone));
		}

		/// <summary>
		/// Maps button-style actions to the Unity Android button index
		/// (KEYCODE_BUTTON_A = 0 … KEYCODE_BUTTON_SELECT = 11). Stick-driven
		/// actions (movement, camera, menus) return -1 and are served by the axis
		/// path instead; LT/RT return -1 too because the trigger path owns them.
		/// </summary>
		private static int MapActionToButtonIndex(int trInputId)
		{
			switch (trInputId)
			{
				// Character actions.
				case TRInputId.jump:
					return ButtonIndexA;
				// Slide is served by the analog/digital LT trigger path
				// (ReadSlideTriggerRaw via GetAxisButton), NOT by a face button:
				// the tutorial prompts LT and the canonical map binds slide to
				// AXIS_BRAKE + the digital LT button.
				case TRInputId.slide:
					return -1;
				// Spray is RB in every Rewired template and in the glyph row.
				case TRInputId.spray:
					return ButtonIndexRb;
				case TRInputId.trick1:
					return ButtonIndexX;
				case TRInputId.trick2:
					return ButtonIndexY;
				// Dance is the physical D-Pad Down hat press (see
				// ReadAxisButtonRaw, same input as PhoneMoveDown), NOT a face
				// button: aliasing it would fire dance on every trick press.
				case TRInputId.dance:
					return -1;
				case TRInputId.trick3:
					return ButtonIndexB;
				case TRInputId.switchStyle:
					return ButtonIndexLb;
				// Boost is the RT trigger (analog AXIS_GAS OR digital RT button,
				// polled by ReadBoostTriggerRaw through GetAxisButton). RB is the
				// template's SPRAY button, so it must never boost.
				case TRInputId.boost:
					return -1;
				case TRInputId.walk:
					return ButtonIndexL3;
				case TRInputId.pause:
					return ButtonIndexStart;
				// Menu controls.
				case TRInputId.menuConfirm:
				case TRInputId.menuSkip:
					return ButtonIndexA;
				case TRInputId.menuCancel:
					return ButtonIndexB;
				case TRInputId.menuCycleLeft:
					return ButtonIndexLb;
				case TRInputId.menuCycleRight:
					return ButtonIndexRb;
				case TRInputId.menuReset:
					return ButtonIndexSelect;
				// Phone controls.
				case TRInputId.PhoneSelect:
					return ButtonIndexA;
				case TRInputId.PhoneReturn:
					return ButtonIndexB;
				case TRInputId.PhoneRemove:
					return ButtonIndexX;
				// Minigame / remapping.
				case TRInputId.GraffitiGameCancel:
				case TRInputId.RemappingCancel:
					return ButtonIndexB;
				default:
					return -1;
			}
		}

		// D-pad doubles as the phone cursor + an alternative menu cursor.
		private static bool GetAxisButton(int trInputId)
		{
			return EvaluateAxisButtonFrame(trInputId).current;
		}

		private static bool GetAxisButtonDown(int trInputId)
		{
			AxisButtonFrame frame = EvaluateAxisButtonFrame(trInputId);
			return frame.current && !frame.previous;
		}

		private static bool GetAxisButtonUp(int trInputId)
		{
			AxisButtonFrame frame = EvaluateAxisButtonFrame(trInputId);
			return !frame.current && frame.previous;
		}

		private static AxisButtonFrame EvaluateAxisButtonFrame(int trInputId)
		{
			AxisButtonFrame cached;
			// Single lookup: the old code did TryGetValue + ContainsKey (two
			// hash probes) on every first poll of each frame.
			bool known = axisButtonFrames.TryGetValue(trInputId, out cached);
			if (known && cached.frame == Time.frameCount)
			{
				return cached;
			}
			bool raw = ReadAxisButtonRaw(trInputId);
			AxisButtonFrame next;
			next.frame = Time.frameCount;
			next.current = raw;
			// First evaluation of this frame: edge compares against last frame.
			// Never polled before: seed previous with raw so no phantom edge fires.
			next.previous = known ? cached.current : raw;
			axisButtonFrames[trInputId] = next;
			return next;
		}

		private static bool ReadAxisButtonRaw(int trInputId)
		{
			switch (trInputId)
			{
				case TRInputId.boost:
					return ReadBoostTriggerRaw();
				case TRInputId.slide:
					return ReadSlideTriggerRaw();
				case TRInputId.PhoneMoveUp:
					return ReadJoystickAxis(DPadYAxis, DPadYInvert) > AxisButtonThreshold;
				case TRInputId.PhoneMoveDown:
					return ReadJoystickAxis(DPadYAxis, DPadYInvert) < -AxisButtonThreshold;
				// Gameplay dance shares the physical D-Pad Down hat press
				// with PhoneMoveDown (same axis, same direction, same edge
				// cache keyed per action id).
				case TRInputId.dance:
					return ReadJoystickAxis(DPadYAxis, DPadYInvert) < -AxisButtonThreshold;
				case TRInputId.PhoneMoveLeft:
					return ReadJoystickAxis(DPadXAxis, invert: false) < -AxisButtonThreshold;
				case TRInputId.PhoneMoveRight:
					return ReadJoystickAxis(DPadXAxis, invert: false) > AxisButtonThreshold;
				default:
					return false;
			}
		}

		/// <summary>
		/// LT-as-button with analog-first full-press semantics. The analog trigger
		/// (AXIS_BRAKE, 0..1) is the authoritative slide-depth signal; it is
		/// deliberately NOT gated behind the digital switch, so a full press still
		/// slides even if the pad's BTN_TL2 drops out near the bottom of travel or
		/// the pad never emits it (pure-analog trigger mode).
		/// <para/>
		/// Positive-only threshold, no <c>Mathf.Abs</c>: AXIS_BRAKE is 0..1 (0 at
		/// rest, 1 at full squeeze; on a -1..1 pad rest is -1), so a resting value
		/// can never reach <see cref="SlideTriggerThreshold"/>. Within
		/// ±<see cref="SlideTriggerAnalogFloor"/> of zero the axis counts as "not
		/// driven" and the digital LT button takes over, so digital-trigger pads
		/// keep working. Frame-stable edges still come from the shared
		/// <see cref="EvaluateAxisButtonFrame"/> cache.
		/// </summary>
		private static bool ReadSlideTriggerRaw()
		{
			if (EnableSlideTriggerAxis && SlideTriggerAxis >= 1)
			{
				float trigger = ReadJoystickAxis(SlideTriggerAxis, invert: false);
				if (trigger >= SlideTriggerThreshold)
				{
					return true;
				}
				if (Mathf.Abs(trigger) > SlideTriggerAnalogFloor)
				{
					// Analog axis is live (even a shallow brush, in either
					// polarity): authoritative "no slide". This suppresses a
					// pad's early digital blip AND a -1..1 pad's negative
					// travel band.
					return false;
				}
			}
			return IsSlideButtonPressed();
		}

		/// <summary>
		/// RT-as-button: analog OR digital. AXIS_GAS carries every pad's analog RT
		/// (Android mirrors AXIS_RTRIGGER→GAS since API 18), so a pure-analog pad
		/// still boosts; the digital RT button is OR'd in unconditionally so a
		/// digital-only pad still boosts. RB is NOT a boost source. Frame-stable
		/// edges come from the shared <see cref="EvaluateAxisButtonFrame"/> cache.
		/// </summary>
		private static bool ReadBoostTriggerRaw()
		{
			bool analogHeld = EnableBoostTriggerAxis
				&& BoostTriggerAxis >= 1
				&& ReadJoystickAxis(BoostTriggerAxis, invert: false) >= BoostTriggerThreshold;
			return analogHeld || IsBoostButtonPressed();
		}
	}
}
