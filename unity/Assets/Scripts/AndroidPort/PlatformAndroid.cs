using System;
using Rewired.Integration.UnityUI;
using UnityEngine;
using UnityEngine.Diagnostics;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Android platform binding. Mirrors <see cref="PlatformWindows"/> (local storage,
	/// offline user, local-only achievements, no-op downloadable content) but targets
	/// the Android sandbox: <see cref="StorageAndroid"/> (atomic writes under
	/// <c>Application.persistentDataPath</c>) and gamepad-first UI event-system
	/// parameters (mouse off, touch off until the Phase 5 overlay milestone).
	///
	/// Selected by <see cref="APlatform.CreatePlatformInstance"/> under
	/// <c>UNITY_ANDROID</c>; desktop builds keep using <see cref="PlatformWindows"/>.
	/// </summary>
	public class PlatformAndroid : APlatform
	{
		public const string PLATFORM_ANDROID_NAME = "Android";

		public PlatformAndroid()
		{
			platformName = "Android";
			storage = new StorageAndroid(Application.persistentDataPath);
			user = new UserWindows();
			errorHandler = new RegularErrorHandler(Core.Instance.errorQueuePrefab, storage);
			downloadableContent = new DownloadableContentWindows();
			achievements = new AchievementsLocal();
			// Pass 9 / P9-07: the ADPF hint host is normally attached by its
			// RuntimeInitializeOnLoadMethod hook right after the first scene loads.
			// Calling the (idempotent) attach here as well keeps the hint session +
			// thermal telemetry alive even if that hook is stripped or a test boots
			// the platform without the Bootstrap scene.
			AndroidAdpfHints.EnsureAttached();
		}

		/// <summary>
		/// Per-frame platform tick. <see cref="APlatform.Update"/> owns the storage
		/// health check; this adds the thermal telemetry sample, which is rate
		/// limited to one platform query every five seconds inside
		/// <see cref="AndroidAdpfHints.GetThermalStatus"/> and therefore costs
		/// nothing on the frames in between.
		/// </summary>
		public override void Update()
		{
			base.Update();
			AndroidAdpfHints.PollThermalStatus();
		}

		public override void HandleExceptionInGame(Exception exception)
		{
			Debug.LogException(exception);
			Utils.ForceCrash(ForcedCrashCategory.Abort);
		}

		protected override void SetRewiredEventSystemParameters(RewiredStandaloneInputModule rewiredStandAloneInputModule)
		{
			// Gamepad-first: no mouse cursor driving the UI, and mouse input
			// stays off even on touch-capable panels. Touch input is ON
			// (Step 1 menu-touch fix): RewiredStandaloneInputModule.ProcessTouchEvents
			// is independent of the Rewired Mouse controller — finger taps land
			// as UI pointer press/click events while TouchCameraEnabled == false
			// keeps the Rewired Mouse disabled (ApplyAndroidTouchCameraGate), so
			// touch drags can never orbit the gameplay camera (cameraX/Y 13/14
			// are Mouse-controller bindings that read 0 while it is disabled).
			rewiredStandAloneInputModule.allowMouseInput = false;
			rewiredStandAloneInputModule.allowMouseInputIfTouchSupported = false;
			rewiredStandAloneInputModule.allowTouchInput = true;
		}
	}
}
