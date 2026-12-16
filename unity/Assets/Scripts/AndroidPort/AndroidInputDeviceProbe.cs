using System;
using UnityEngine;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Universal Android gamepad telemetry + haptics (Pass 9 / P9-Input-Clean).
	///
	/// This replaces the Retroid-Pocket-6-specific probe that the earlier bring-up
	/// passes carried. The input stack no longer guesses per-device element maps:
	/// <c>GameInput.ApplyAndroidStandardGamepadMaps</c> rewrites the zero-GUID
	/// ("UNKNOWN") Rewired maps to Unity's documented, universal Android layout
	/// (buttons <c>32..43</c> = A, B, X, Y, LB, RB, LT, RT, L3, R3, START, SELECT;
	/// axes <c>0..5</c> = LeftX, LeftY, RightX, RightY, HAT_X, HAT_Y; axes
	/// <c>11/12</c> = GAS/BRAKE, i.e. RT/LT — Android has mirrored
	/// <c>AXIS_RTRIGGER-&gt;GAS</c> and <c>AXIS_LTRIGGER-&gt;BRAKE</c> since API 18).
	/// Nothing here is tied to a vendor id, product id or keylayout family.
	///
	/// What the probe is still for:
	/// <list type="bullet">
	/// <item>One logcat line describing the pad Android actually reports
	/// (name / VID / PID / Unity slot / which d-pad and trigger axes exist), so a
	/// future field report can be triaged without a new build.</item>
	/// <item>The Unity joystick <b>slot</b> the physical pad landed on. A ghost
	/// virtual/sensor HID claiming slot 1 pushes the real pad to slot 2, which
	/// silently blanks every <c>Joy1*</c> read in the Legacy-input fallback; the
	/// slot lets <see cref="AndroidGamepadInput"/> address the right joystick.</item>
	/// <item>Modern haptics: API 31+ <c>InputDevice.getVibratorManager()</c>
	/// (per-motor gamepad rumble) → API 26+ <c>VibrationEffect.createOneShot()</c>
	/// → API 24/25 legacy <c>vibrate(long)</c>. Rewired ships without its Android
	/// backend here, so its Unity-input fallback reports
	/// <c>supportsVibration == false</c> for every pad and motor rumble used to be
	/// dropped silently.</item>
	/// </list>
	///
	/// <see cref="Refresh"/> runs only at startup and on Rewired controller
	/// connect/disconnect events — never per frame (each call costs a handful of
	/// JNI round trips). Every JNI call is wrapped so a quirky OEM ROM degrades to
	/// "no telemetry / no rumble", never to a crash. Outside the Android player
	/// every JNI block is compiled out and the same public surface stays as an
	/// inert stub.
	/// </summary>
	public static class AndroidInputDeviceProbe
	{
		// --- android.view.MotionEvent axis ids (public, stable since API 9) ---
		private const int AndroidAxisX = 0;
		private const int AndroidAxisY = 1;
		private const int AndroidAxisZ = 11;
		private const int AndroidAxisRx = 12;
		private const int AndroidAxisRy = 13;
		private const int AndroidAxisRz = 14;
		private const int AndroidAxisHatX = 15;
		private const int AndroidAxisHatY = 16;
		private const int AndroidAxisLTrigger = 17;
		private const int AndroidAxisRTrigger = 18;
		private const int AndroidAxisThrottle = 19;
		private const int AndroidAxisRudder = 20;
		private const int AndroidAxisWheel = 21;
		private const int AndroidAxisGas = 22;
		private const int AndroidAxisBrake = 23;

		// --- android.view.InputDevice source bits ---
		private const int InputSourceGamepad = 0x00000401;
		private const int InputSourceJoystick = 0x01000010;

		// android.view.KeyEvent.KEYCODE_BUTTON_START (109). Reported separately from
		// KEYCODE_BUTTON_START's Unity button index so telemetry can tell a real
		// START key apart from a pad that only has a "mode" button.
		private const int KeyCodeButtonStart = 109;

		// Amplitude/timing defaults for the phone-vibrator fallback. The old
		// Handheld.Vibrate() always ran 400 ms at full strength, which is why a
		// single trick jolt felt like an alarm. Rumble callers pass a duration;
		// this is the clamp used when they pass nothing useful.
		private const int MinVibrationDurationMs = 12;
		private const int MaxVibrationDurationMs = 90;
		private const int DefaultVibrationDurationMs = 45;

		/// <summary>
		/// True once <see cref="Refresh"/> has completed at least one successful
		/// Android device scan.
		/// </summary>
		public static bool HasSnapshot { get; private set; }

		/// <summary>Active controller vendor id, or -1 when unknown.</summary>
		public static int VendorId { get; private set; } = -1;

		/// <summary>Active controller product id, or -1 when unknown.</summary>
		public static int ProductId { get; private set; } = -1;

		/// <summary>Android-reported controller name, or <see cref="string.Empty"/>.</summary>
		public static string DeviceName { get; private set; } = string.Empty;

		/// <summary>Unity joystick slot (1..4) resolved from <c>Input.GetJoystickNames()</c>.</summary>
		public static int ActiveJoystickSlot { get; private set; } = 1;

		/// <summary>Android <c>InputDevice</c> id of the matched controller, or -1.</summary>
		public static int AndroidDeviceId { get; private set; } = -1;

		/// <summary>Controller exposes <c>AXIS_GAS</c> (Qualcomm/xpad-style RT).</summary>
		public static bool HasAxisGas { get; private set; }

		/// <summary>Controller exposes <c>AXIS_BRAKE</c> (Qualcomm/xpad-style LT).</summary>
		public static bool HasAxisBrake { get; private set; }

		/// <summary>Controller exposes <c>AXIS_LTRIGGER</c> (Xbox BT / DualSense / 8BitDo style LT).</summary>
		public static bool HasAxisLTrigger { get; private set; }

		/// <summary>Controller exposes <c>AXIS_RTRIGGER</c> (Xbox BT / DualSense / 8BitDo style RT).</summary>
		public static bool HasAxisRTrigger { get; private set; }

		/// <summary>Controller exposes the analog <c>AXIS_HAT_X</c> (d-pad as axes).</summary>
		public static bool HasAxisHatX { get; private set; }

		/// <summary>Controller exposes the analog <c>AXIS_HAT_Y</c> (d-pad as axes).</summary>
		public static bool HasAxisHatY { get; private set; }

		/// <summary>
		/// Controller exposes <c>KEYCODE_BUTTON_START</c>, i.e. Android reports a
		/// distinct START key (telemetry only — the canonical maps bind Unity
		/// button 10 = START unconditionally).
		/// </summary>
		public static bool HasDistinctStartButton { get; private set; }

		/// <summary>
		/// Directed analog trigger pair present (<c>GAS+BRAKE</c> or
		/// <c>LTRIGGER+RTRIGGER</c>). Android maps both families onto the same
		/// Unity axes 12/13 (GAS/BRAKE), so this is telemetry, not a routing gate.
		/// </summary>
		public static bool HasAnalogTriggerPair
		{
			get
			{
				return (HasAxisGas && HasAxisBrake) || (HasAxisLTrigger && HasAxisRTrigger);
			}
		}

		/// <summary>One-line device summary for logcat (empty until the first scan).</summary>
		public static string Describe()
		{
			if (!HasSnapshot)
			{
				return "[Android] input-device: no snapshot";
			}
			return "[Android] input-device: name=\"" + DeviceName + "\" vid=0x" + VendorId.ToString("X4") + " pid=0x" + ProductId.ToString("X4")
				+ " slot=" + ActiveJoystickSlot
				+ " gas=" + Bool(HasAxisGas) + " brake=" + Bool(HasAxisBrake)
				+ " ltrig=" + Bool(HasAxisLTrigger) + " rtrig=" + Bool(HasAxisRTrigger)
				+ " hat=" + Bool(HasAxisHatX && HasAxisHatY) + " start=" + Bool(HasDistinctStartButton);
		}

		private static string Bool(bool value)
		{
			return value ? "1" : "0";
		}

		/// <summary>
		/// Re-scans Android's controller list and the Unity joystick table, then
		/// re-derives every capability flag. Call ONLY at startup and on Rewired
		/// controller connect/disconnect events — never per frame.
		/// </summary>
		public static void Refresh()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			try
			{
				RefreshAndroid();
			}
			catch (Exception exception)
			{
				HasSnapshot = false;
				AndroidDeviceId = -1;
				ActiveJoystickSlot = 1;
				Debug.LogWarning("[Android] input-device probe failed (" + exception.GetType().Name + "); assuming Unity joystick slot 1.");
			}
#else
			// Editor/desktop stub: nothing to scan, capabilities stay false.
#endif
		}

		/// <summary>
		/// True when a real (non-virtual) physical pad is currently reported. Cheap:
		/// uses the cached snapshot, never JNI.
		/// </summary>
		public static bool IsGamepadReported
		{
			get
			{
				return HasSnapshot && AndroidDeviceId >= 0;
			}
		}

		/// <summary>
		/// Maps an <c>android.view.MotionEvent</c> axis id to the Unity legacy
		/// joystick axis number it lands on (the table Unity 2021.3's Android input
		/// plugin uses: X=1, Y=2, Z=3, RZ=4, HAT_X=5, HAT_Y=6, LTRIGGER=9,
		/// RTRIGGER=10, GAS=12, BRAKE=13). Returns -1 for axes this game never reads.
		/// </summary>
		public static int GetUnityAxisForAndroidAxis(int androidAxisId)
		{
			switch (androidAxisId)
			{
				case AndroidAxisX: return 1;
				case AndroidAxisY: return 2;
				case AndroidAxisZ: return 3;
				case AndroidAxisRz: return 4;
				case AndroidAxisHatX: return 5;
				case AndroidAxisHatY: return 6;
				case AndroidAxisRx: return 7;
				case AndroidAxisRy: return 8;
				case AndroidAxisLTrigger: return 9;
				case AndroidAxisRTrigger: return 10;
				case AndroidAxisThrottle: return 11;
				case AndroidAxisGas: return 12;
				case AndroidAxisBrake: return 13;
				case AndroidAxisRudder: return 14;
				case AndroidAxisWheel: return 15;
				default: return -1;
			}
		}

		/// <summary>
		/// Modern Android haptics. Prefers the active gamepad's own vibrators
		/// (API 31+ <c>InputDevice.getVibratorManager()</c>, parallel
		/// <c>CombinedVibration</c> when it exposes two motors) and falls back to
		/// the API 26+ system <c>Vibrator</c> with a proportional
		/// <c>VibrationEffect.createOneShot()</c> pulse (legacy <c>vibrate(long)</c>
		/// on API 24/25). Every JNI call is guarded: a quirky OEM ROM degrades to
		/// "no rumble", never to a crash.
		/// </summary>
		/// <returns>True when some vibrator accepted the request.</returns>
		public static bool TriggerVibration(float leftMotor, float rightMotor, float durationSeconds)
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			float left = Mathf.Clamp01(leftMotor);
			float right = Mathf.Clamp01(rightMotor);
			float strongest = Mathf.Max(left, right);
			if (strongest <= 0.01f)
			{
				return false;
			}
			int durationMs = Mathf.Clamp(Mathf.RoundToInt(durationSeconds * 1000f), MinVibrationDurationMs, MaxVibrationDurationMs);
			if (durationSeconds <= 0f)
			{
				durationMs = DefaultVibrationDurationMs;
			}
			// HAPTIC-1 coalescing: a caller that repeats the exact same pulse
			// every frame (boost charge, grind rumble, slide scrape) must not
			// cross JNI again until the previous pulse is about to expire — the
			// motors are already vibrating and a re-issue would only restart the
			// envelope. Any change in intensity/duration fires immediately.
			float now = Time.unscaledTime;
			if (left == s_lastLeftMotor && right == s_lastRightMotor && durationMs == s_lastDurationMs
				&& now < s_nextAllowedRumbleTime)
			{
				return true;
			}
			// Record the coalescing cache only once a vibrator accepts the pulse:
			// a failed attempt must never suppress subsequent retries.
			int leftAmplitude = Mathf.Clamp(Mathf.RoundToInt(left * 255f), 1, 255);
			int rightAmplitude = Mathf.Clamp(Mathf.RoundToInt(right * 255f), 1, 255);
			if (left <= 0.01f)
			{
				leftAmplitude = 1;
			}
			if (right <= 0.01f)
			{
				rightAmplitude = 1;
			}
			try
			{
				if (TryVibrateGamepad(durationMs, leftAmplitude, rightAmplitude))
				{
					RecordAcceptedRumble(left, right, durationMs, now);
					return true;
				}
			}
			catch (Exception)
			{
				// Fall through to the phone vibrator.
			}
			bool systemAccepted = false;
			try
			{
				systemAccepted = TryVibrateSystem(durationMs, Mathf.Clamp(Mathf.RoundToInt(strongest * 255f), 1, 255));
			}
			catch (Exception)
			{
				systemAccepted = false;
			}
			if (systemAccepted)
			{
				RecordAcceptedRumble(left, right, durationMs, now);
				return true;
			}
			if (!s_hapticsFailureLogged)
			{
				// One-shot diagnostic: if the APK manifest has no
				// android.permission.VIBRATE both paths throw SecurityException.
				// AndroidManifestGameMode injects the permission, so a log line here
				// means the merged manifest lost it (or the ROM blocks vibration).
				s_hapticsFailureLogged = true;
				Debug.LogWarning("[Android] haptics: no vibrator accepted the request (gamepad vibrator manager and system Vibrator both failed). Check android.permission.VIBRATE in the merged manifest.");
			}
			return false;
#else
			_ = leftMotor;
			_ = rightMotor;
			_ = durationSeconds;
			return false;
#endif
		}

		/// <summary>
		/// Cancels any running vibration (gamepad vibrators and the system
		/// vibrator). Called by <c>GameInput.StopVibrationOnCurrentController</c>
		/// when Rewired cannot stop the motors itself.
		/// </summary>
		public static void CancelVibration()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			// HAPTIC-1: forget the coalescing cache when vibration is stopped, so
			// an identical pulse immediately after the cancel (e.g. ending a grind
			// and entering a wallrun) is dispatched instead of being swallowed as a
			// repeat of the pulse that was just cancelled.
			ResetRumbleCoalescing();
			try
			{
				// HAPTIC-1: reuse the cached VibratorManager for the active
				// device instead of rebuilding the whole class/device chain.
				AndroidJavaObject vibratorManager = EnsureGamepadVibrators() ? s_gamepadVibratorManager : null;
				if (vibratorManager != null)
				{
					vibratorManager.Call("cancel");
				}
			}
			catch (Exception)
			{
				// Best effort: the system vibrator cancel below still runs.
			}
			try
			{
				AndroidJavaObject vibrator = GetSystemVibrator();
				if (vibrator != null)
				{
					vibrator.Call("cancel");
				}
			}
			catch (Exception)
			{
				// Nothing else to do: no vibration is better than a crash.
			}
#endif
		}

#if UNITY_ANDROID && !UNITY_EDITOR
		// --- Cached device scan (refreshed only on the documented events) ---

		private sealed class DeviceCapabilities
		{
			public int Id;
			public string Name;
			public int VendorId;
			public int ProductId;
			public bool HasGas;
			public bool HasBrake;
			public bool HasLTrigger;
			public bool HasRTrigger;
			public bool HasHatX;
			public bool HasHatY;
			public bool HasStartKey;
		}

		private static DeviceCapabilities[] cachedDevices;

		private static bool s_hapticsFailureLogged;

		// --- HAPTIC-1: cached JNI handles + rumble coalescing -------------
		//
		// The old haptics path built a fresh `android.os.Build$VERSION`,
		// `android.view.InputDevice`, `android.os.VibrationEffect`
		// (and sometimes `android.os.CombinedVibration` /
		// `com.unity3d.player.UnityPlayer`) class handle, then re-resolved
		// `getDevice(id)` → `getVibratorManager()` → `getVibrator(index)`, for
		// EVERY single rumble request. A held boost/slide fires that call every
		// frame, i.e. ~10 JNI round trips x 60-120 Hz. Everything below is
		// resolved once per process (class handles) or once per active device
		// (the gamepad's VibratorManager / Vibrators) and only invalidated when
		// `Refresh()` sees a different `AndroidDeviceId`.

		/// <summary><c>Build.VERSION.SDK_INT</c> (-1 = unsupported/unreadable).</summary>
		private static int s_sdkInt = -1;

		private static bool s_sdkResolved;

		private static AndroidJavaClass s_inputDeviceClass;

		private static AndroidJavaClass s_vibrationEffectClass;

		private static AndroidJavaClass s_combinedVibrationClass;

		private static AndroidJavaClass s_unityPlayerClass;

		/// <summary>System <c>Vibrator</c> (activity.getSystemService), resolved once.</summary>
		private static AndroidJavaObject s_systemVibrator;

		private static bool s_systemVibratorResolved;

		/// <summary>Device id the cached gamepad vibrator handles belong to.</summary>
		private static int s_gamepadHapticsResolvedForDeviceId = int.MinValue;

		private static AndroidJavaObject s_gamepadVibratorManager;

		private static int[] s_gamepadVibratorIds;

		private static AndroidJavaObject s_gamepadVibrator0;

		private static AndroidJavaObject s_gamepadVibrator1;

		// Coalescing state: the exact (left, right, duration) of the pulse that
		// is currently running, plus the earliest time an identical repeat may
		// cross JNI again.
		private static float s_lastLeftMotor = -1f;

		private static float s_lastRightMotor = -1f;

		private static int s_lastDurationMs = -1;

		private static float s_nextAllowedRumbleTime;

		private static void RecordAcceptedRumble(float left, float right, int durationMs, float now)
		{
			s_lastLeftMotor = left;
			s_lastRightMotor = right;
			s_lastDurationMs = durationMs;
			s_nextAllowedRumbleTime = now + Mathf.Max(0.04f, durationMs * 0.001f - 0.015f);
		}

		private static void ResetRumbleCoalescing()
		{
			s_lastLeftMotor = -1f;
			s_lastRightMotor = -1f;
			s_lastDurationMs = -1;
			s_nextAllowedRumbleTime = 0f;
		}

		private static void RefreshAndroid()
		{
			// Reset first: a pad swap must never keep a previous pad's capabilities.
			HasSnapshot = false;
			VendorId = -1;
			ProductId = -1;
			DeviceName = string.Empty;
			AndroidDeviceId = -1;
			ActiveJoystickSlot = 1;
			HasAxisGas = false;
			HasAxisBrake = false;
			HasAxisLTrigger = false;
			HasAxisRTrigger = false;
			HasAxisHatX = false;
			HasAxisHatY = false;
			HasDistinctStartButton = false;
			// HAPTIC-1: the cached VibratorManager/Vibrators belong to the id we
			// are about to throw away. Drop (and dispose) them so the next rumble
			// resolves the new pad's motors instead of vibrating a stale device.
			InvalidateGamepadHaptics();

			cachedDevices = ScanGamepads();
			int slot;
			DeviceCapabilities active = ResolveActiveDevice(cachedDevices, out slot);
			ActiveJoystickSlot = slot;

			if (active == null)
			{
				// No real gamepad reported (or every JNI call failed).
				cachedDevices = null;
				return;
			}

			HasSnapshot = true;
			AndroidDeviceId = active.Id;
			DeviceName = active.Name ?? string.Empty;
			VendorId = active.VendorId;
			ProductId = active.ProductId;
			HasAxisGas = active.HasGas;
			HasAxisBrake = active.HasBrake;
			HasAxisLTrigger = active.HasLTrigger;
			HasAxisRTrigger = active.HasRTrigger;
			HasAxisHatX = active.HasHatX;
			HasAxisHatY = active.HasHatY;
			HasDistinctStartButton = active.HasStartKey;
			Debug.Log(Describe());
		}

		private static DeviceCapabilities[] ScanGamepads()
		{
			AndroidJavaClass inputDeviceClass = GetInputDeviceClass();
			if (inputDeviceClass == null)
			{
				return null;
			}
			int[] deviceIds = inputDeviceClass.CallStatic<int[]>("getDeviceIds");
			if (deviceIds == null || deviceIds.Length == 0)
			{
				return null;
			}
			int count = 0;
			DeviceCapabilities[] devices = new DeviceCapabilities[deviceIds.Length];
			for (int i = 0; i < deviceIds.Length; i++)
			{
				DeviceCapabilities capabilities = ReadDevice(inputDeviceClass, deviceIds[i]);
				if (capabilities != null)
				{
					devices[count++] = capabilities;
				}
			}
			if (count == 0)
			{
				return null;
			}
			if (count != devices.Length)
			{
				DeviceCapabilities[] trimmed = new DeviceCapabilities[count];
				Array.Copy(devices, trimmed, count);
				devices = trimmed;
			}
			return devices;
		}

		private static DeviceCapabilities ReadDevice(AndroidJavaClass inputDeviceClass, int deviceId)
		{
			using (AndroidJavaObject device = inputDeviceClass.CallStatic<AndroidJavaObject>("getDevice", deviceId))
			{
				if (device == null)
				{
					return null;
				}
				int sources;
				bool isVirtual;
				try
				{
					sources = device.Call<int>("getSources");
				}
				catch (Exception)
				{
					sources = 0;
				}
				try
				{
					isVirtual = device.Call<bool>("isVirtual");
				}
				catch (Exception)
				{
					// isVirtual() is API 16+; anything older cannot be a real pad.
					isVirtual = true;
				}
				// Ghost virtual/sensor/fingerprint HIDs must never win the slot:
				// they carry no gamepad axes and would blank every Joy1* read.
				if (isVirtual)
				{
					return null;
				}
				if ((sources & (InputSourceGamepad | InputSourceJoystick)) == 0)
				{
					return null;
				}

				DeviceCapabilities capabilities = new DeviceCapabilities();
				capabilities.Id = deviceId;
				try
				{
					capabilities.Name = device.Call<string>("getName") ?? string.Empty;
				}
				catch (Exception)
				{
					capabilities.Name = string.Empty;
				}
				try
				{
					capabilities.VendorId = device.Call<int>("getVendorId");
				}
				catch (Exception)
				{
					capabilities.VendorId = -1;
				}
				try
				{
					capabilities.ProductId = device.Call<int>("getProductId");
				}
				catch (Exception)
				{
					capabilities.ProductId = -1;
				}
				capabilities.HasGas = HasMotionRange(device, AndroidAxisGas);
				capabilities.HasBrake = HasMotionRange(device, AndroidAxisBrake);
				capabilities.HasLTrigger = HasMotionRange(device, AndroidAxisLTrigger);
				capabilities.HasRTrigger = HasMotionRange(device, AndroidAxisRTrigger);
				capabilities.HasHatX = HasMotionRange(device, AndroidAxisHatX);
				capabilities.HasHatY = HasMotionRange(device, AndroidAxisHatY);
				capabilities.HasStartKey = HasAndroidKey(device, KeyCodeButtonStart);
				return capabilities;
			}
		}

		private static bool HasMotionRange(AndroidJavaObject device, int androidAxis)
		{
			AndroidJavaObject range = null;
			try
			{
				range = device.Call<AndroidJavaObject>("getMotionRange", androidAxis);
				return range != null;
			}
			catch (Exception)
			{
				return false;
			}
			finally
			{
				if (range != null)
				{
					range.Dispose();
				}
			}
		}

		private static bool HasAndroidKey(AndroidJavaObject device, int androidKeyCode)
		{
			try
			{
				bool[] keys = device.Call<bool[]>("hasKeys", new int[] { androidKeyCode });
				return keys != null && keys.Length > 0 && keys[0];
			}
			catch (Exception)
			{
				return false;
			}
		}

		private static DeviceCapabilities ResolveActiveDevice(DeviceCapabilities[] devices, out int activeSlot)
		{
			activeSlot = 1;
			if (devices == null || devices.Length == 0)
			{
				return null;
			}
			string[] unityNames = null;
			try
			{
				unityNames = Input.GetJoystickNames();
			}
			catch (Exception)
			{
				unityNames = null;
			}
			if (unityNames == null || unityNames.Length == 0)
			{
				// Unity has not enumerated any joystick yet: report the first real
				// Android gamepad so capabilities are still known, but keep slot 1.
				return devices[0];
			}
			// Pass 1: the slot whose name matches a real Android gamepad. This is
			// the case that fixes "ghost virtual HID occupies Joy1".
			for (int slotIndex = 0; slotIndex < unityNames.Length; slotIndex++)
			{
				string unityName = unityNames[slotIndex];
				if (string.IsNullOrEmpty(unityName))
				{
					continue;
				}
				for (int deviceIndex = 0; deviceIndex < devices.Length; deviceIndex++)
				{
					if (NamesMatch(unityName, devices[deviceIndex].Name))
					{
						activeSlot = Mathf.Clamp(slotIndex + 1, 1, 4);
						return devices[deviceIndex];
					}
				}
			}
			// Pass 2: first non-empty slot that does not look virtual.
			for (int slotIndex = 0; slotIndex < unityNames.Length; slotIndex++)
			{
				if (!string.IsNullOrEmpty(unityNames[slotIndex]) && !LooksVirtualName(unityNames[slotIndex]))
				{
					activeSlot = Mathf.Clamp(slotIndex + 1, 1, 4);
					return devices[0];
				}
			}
			// Pass 3: any non-empty slot (Unity may rename pads; better than 1).
			for (int slotIndex = 0; slotIndex < unityNames.Length; slotIndex++)
			{
				if (!string.IsNullOrEmpty(unityNames[slotIndex]))
				{
					activeSlot = Mathf.Clamp(slotIndex + 1, 1, 4);
					return devices[0];
				}
			}
			return devices[0];
		}

		private static bool NamesMatch(string unityName, string androidName)
		{
			if (string.IsNullOrEmpty(unityName) || string.IsNullOrEmpty(androidName))
			{
				return false;
			}
			string left = unityName.Trim();
			string right = androidName.Trim();
			if (left.Length == 0 || right.Length == 0)
			{
				return false;
			}
			return left.IndexOf(right, StringComparison.OrdinalIgnoreCase) >= 0
				|| right.IndexOf(left, StringComparison.OrdinalIgnoreCase) >= 0;
		}

		/// <summary>
		/// True for names that look like virtual/sensor/fingerprint HIDs rather
		/// than a physical pad ("Virtual", "uinput", "sensor", ...). Only used as a
		/// tie-breaker when no real gamepad matched by name.
		/// </summary>
		private static bool LooksVirtualName(string unityJoystickName)
		{
			if (string.IsNullOrEmpty(unityJoystickName))
			{
				return true;
			}
			return unityJoystickName.IndexOf("virtual", StringComparison.OrdinalIgnoreCase) >= 0
				|| unityJoystickName.IndexOf("uinput", StringComparison.OrdinalIgnoreCase) >= 0
				|| unityJoystickName.IndexOf("sensor", StringComparison.OrdinalIgnoreCase) >= 0
				|| unityJoystickName.IndexOf("fingerprint", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		// --- Haptics ---

		/// <summary>HAPTIC-1: <c>android.view.InputDevice</c>, resolved once.</summary>
		private static AndroidJavaClass GetInputDeviceClass()
		{
			if (s_inputDeviceClass == null)
			{
				try
				{
					s_inputDeviceClass = new AndroidJavaClass("android.view.InputDevice");
				}
				catch (Exception)
				{
					s_inputDeviceClass = null;
				}
			}
			return s_inputDeviceClass;
		}

		/// <summary>HAPTIC-1: <c>android.os.VibrationEffect</c>, resolved once.</summary>
		private static AndroidJavaClass GetVibrationEffectClass()
		{
			if (s_vibrationEffectClass == null)
			{
				try
				{
					s_vibrationEffectClass = new AndroidJavaClass("android.os.VibrationEffect");
				}
				catch (Exception)
				{
					s_vibrationEffectClass = null;
				}
			}
			return s_vibrationEffectClass;
		}

		/// <summary>HAPTIC-1: <c>android.os.CombinedVibration</c>, resolved once.</summary>
		private static AndroidJavaClass GetCombinedVibrationClass()
		{
			if (s_combinedVibrationClass == null)
			{
				try
				{
					s_combinedVibrationClass = new AndroidJavaClass("android.os.CombinedVibration");
				}
				catch (Exception)
				{
					s_combinedVibrationClass = null;
				}
			}
			return s_combinedVibrationClass;
		}

		/// <summary>HAPTIC-1: <c>com.unity3d.player.UnityPlayer</c>, resolved once.</summary>
		private static AndroidJavaClass GetUnityPlayerClass()
		{
			if (s_unityPlayerClass == null)
			{
				try
				{
					s_unityPlayerClass = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
				}
				catch (Exception)
				{
					s_unityPlayerClass = null;
				}
			}
			return s_unityPlayerClass;
		}

		/// <summary>HAPTIC-1: <c>Build.VERSION.SDK_INT</c>, read once.</summary>
		private static int GetSdkInt()
		{
			if (s_sdkResolved)
			{
				return s_sdkInt;
			}
			s_sdkResolved = true;
			try
			{
				using (AndroidJavaClass versionClass = new AndroidJavaClass("android.os.Build$VERSION"))
				{
					s_sdkInt = versionClass.GetStatic<int>("SDK_INT");
				}
			}
			catch (Exception)
			{
				s_sdkInt = -1;
			}
			return s_sdkInt;
		}

		/// <summary>
		/// HAPTIC-1: the system <c>Vibrator</c> (activity.getSystemService), or
		/// null when the ROM has none. Resolved exactly once per process.
		/// </summary>
		private static AndroidJavaObject GetSystemVibrator()
		{
			if (s_systemVibratorResolved)
			{
				return s_systemVibrator;
			}
			s_systemVibratorResolved = true;
			AndroidJavaObject activity = null;
			try
			{
				AndroidJavaClass unityPlayer = GetUnityPlayerClass();
				if (unityPlayer == null)
				{
					return null;
				}
				activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
				if (activity == null)
				{
					return null;
				}
				s_systemVibrator = activity.Call<AndroidJavaObject>("getSystemService", "vibrator");
			}
			catch (Exception)
			{
				s_systemVibrator = null;
			}
			finally
			{
				if (activity != null)
				{
					activity.Dispose();
				}
			}
			return s_systemVibrator;
		}

		/// <summary>HAPTIC-1: dispose the per-device gamepad vibrator handles.</summary>
		private static void DisposeJavaObject(ref AndroidJavaObject handle)
		{
			if (handle == null)
			{
				return;
			}
			try
			{
				handle.Dispose();
			}
			catch (Exception)
			{
			}
			handle = null;
		}

		/// <summary>
		/// HAPTIC-1: forget the active device's VibratorManager/Vibrators. Called
		/// from <see cref="Refresh"/> (device change or disconnect) and whenever
		/// the resolutions above fail.
		/// </summary>
		private static void InvalidateGamepadHaptics()
		{
			s_gamepadHapticsResolvedForDeviceId = int.MinValue;
			s_gamepadVibratorIds = null;
			DisposeJavaObject(ref s_gamepadVibrator0);
			DisposeJavaObject(ref s_gamepadVibrator1);
			DisposeJavaObject(ref s_gamepadVibratorManager);
		}

		/// <summary>
		/// HAPTIC-1: resolve (once per active device) the VibratorManager and the
		/// per-motor Vibrators of <see cref="AndroidDeviceId"/>. Returns true when
		/// at least one motor handle is usable; a resolution failure is sticky for
		/// that device id so a ROM without motors never pays JNI per rumble.
		/// </summary>
		private static bool EnsureGamepadVibrators()
		{
			if (AndroidDeviceId < 0 || GetSdkInt() < 31)
			{
				return false;
			}
			if (s_gamepadHapticsResolvedForDeviceId == AndroidDeviceId)
			{
				return s_gamepadVibrator0 != null;
			}
			InvalidateGamepadHaptics();
			s_gamepadHapticsResolvedForDeviceId = AndroidDeviceId;
			AndroidJavaClass inputDeviceClass = GetInputDeviceClass();
			if (inputDeviceClass == null)
			{
				return false;
			}
			AndroidJavaObject device = null;
			try
			{
				device = inputDeviceClass.CallStatic<AndroidJavaObject>("getDevice", AndroidDeviceId);
				if (device == null)
				{
					return false;
				}
				s_gamepadVibratorManager = device.Call<AndroidJavaObject>("getVibratorManager");
				if (s_gamepadVibratorManager == null)
				{
					return false;
				}
				int[] vibratorIds;
				try
				{
					vibratorIds = s_gamepadVibratorManager.Call<int[]>("getVibratorIds");
				}
				catch (Exception)
				{
					vibratorIds = null;
				}
				if (vibratorIds == null || vibratorIds.Length == 0)
				{
					return false;
				}
				s_gamepadVibratorIds = vibratorIds;
				s_gamepadVibrator0 = s_gamepadVibratorManager.Call<AndroidJavaObject>("getVibrator", vibratorIds[0]);
				if (vibratorIds.Length >= 2)
				{
					s_gamepadVibrator1 = s_gamepadVibratorManager.Call<AndroidJavaObject>("getVibrator", vibratorIds[1]);
				}
			}
			catch (Exception)
			{
				s_gamepadVibratorIds = null;
				DisposeJavaObject(ref s_gamepadVibrator0);
				DisposeJavaObject(ref s_gamepadVibrator1);
				DisposeJavaObject(ref s_gamepadVibratorManager);
				return false;
			}
			finally
			{
				if (device != null)
				{
					device.Dispose();
				}
			}
			return s_gamepadVibrator0 != null;
		}

		private static bool TryVibrateGamepad(int durationMs, int leftAmplitude, int rightAmplitude)
		{
			if (AndroidDeviceId < 0 || GetSdkInt() < 31)
			{
				return false;
			}
			if (!EnsureGamepadVibrators())
			{
				return false;
			}
			AndroidJavaClass vibrationEffectClass = GetVibrationEffectClass();
			if (vibrationEffectClass == null)
			{
				return false;
			}
			AndroidJavaObject leftEffect = null;
			AndroidJavaObject rightEffect = null;
			try
			{
				leftEffect = vibrationEffectClass.CallStatic<AndroidJavaObject>("createOneShot", (long)durationMs, leftAmplitude);
				rightEffect = vibrationEffectClass.CallStatic<AndroidJavaObject>("createOneShot", (long)durationMs, rightAmplitude);
				if (leftEffect == null && rightEffect == null)
				{
					return false;
				}
				if (s_gamepadVibrator1 != null && leftEffect != null && rightEffect != null
					&& leftAmplitude != rightAmplitude)
				{
					// Two independent motors: drive each with its own amplitude so
					// light/heavy effects stay separable.
					AndroidJavaClass combinedClass = GetCombinedVibrationClass();
					if (combinedClass != null)
					{
						using (AndroidJavaObject parallel = combinedClass.CallStatic<AndroidJavaObject>("startParallel"))
						{
							if (parallel != null)
							{
								parallel.Call<AndroidJavaObject>("addVibrator", s_gamepadVibratorIds[0], leftEffect);
								parallel.Call<AndroidJavaObject>("addVibrator", s_gamepadVibratorIds[1], rightEffect);
								using (AndroidJavaObject combined = parallel.Call<AndroidJavaObject>("combine"))
								{
									if (combined != null)
									{
										s_gamepadVibratorManager.Call("vibrate", combined);
										return true;
									}
								}
							}
						}
					}
				}
				AndroidJavaObject strongestEffect = (leftAmplitude >= rightAmplitude) ? leftEffect : rightEffect;
				if (strongestEffect == null)
				{
					strongestEffect = rightEffect ?? leftEffect;
				}
				if (strongestEffect == null || s_gamepadVibrator0 == null)
				{
					return false;
				}
				s_gamepadVibrator0.Call("vibrate", strongestEffect);
				return true;
			}
			finally
			{
				if (leftEffect != null)
				{
					leftEffect.Dispose();
				}
				if (rightEffect != null)
				{
					rightEffect.Dispose();
				}
			}
		}

		private static bool TryVibrateSystem(int durationMs, int amplitude)
		{
			AndroidJavaObject vibrator = GetSystemVibrator();
			if (vibrator == null)
			{
				return false;
			}
			if (GetSdkInt() >= 26)
			{
				AndroidJavaClass vibrationEffectClass = GetVibrationEffectClass();
				if (vibrationEffectClass == null)
				{
					return false;
				}
				using (AndroidJavaObject effect = vibrationEffectClass.CallStatic<AndroidJavaObject>("createOneShot", (long)durationMs, amplitude))
				{
					if (effect == null)
					{
						return false;
					}
					vibrator.Call("vibrate", effect);
					return true;
				}
			}
			// API 24/25 (minSdk is 24): no amplitude control, but a short
			// pulse is still far better than the old 400 ms buzz.
			vibrator.Call("vibrate", (long)durationMs);
			return true;
		}
#endif
	}
}
