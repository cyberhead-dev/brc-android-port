// BRC Android port — Pass 9 / P9-07: Android Dynamic Performance Framework
// (ADPF) hints, Android 13 GameManager game state and thermal telemetry.
//
// WHY THIS EXISTS
// ---------------
// Live profiling on Android 13 (Snapdragon 8 Gen 2) showed the CPU cores
// oscillating down to 1.84 GHz (of 3.19 GHz) while UnityMain was saturated at
// 7.23 ms against the 8.33 ms (120 Hz) frame deadline. Android's scheduler only
// knows the app is deadline-bound if the app tells it, so this component:
//
//  * ADPF `PerformanceHintManager` (API 31+): one hint session spanning the
//    `UnityMain` and `UnityGfxDeviceWorker` Linux tids, created with the active
//    frame deadline (8_333_333 ns @ 120 Hz, 16_666_667 ns @ 60 Hz) and fed a
//    per-frame `reportActualWorkDuration`. The platform governor then raises
//    clocks for the run instead of guessing from utilisation.
//  * `GameManager.setGameState` (API 33+): declares the "loading" game state
//    while a blocking load runs (Android clamps CPU/GPU during content states)
//    and returns to MODE_CONTENT when the loading screen hides. Deduplicated so
//    a redundant call never crosses JNI.
//  * `PowerManager.getCurrentThermalStatus` (API 29+): rate-limited thermal
//    telemetry so playtests can correlate clock drops with throttling.
//
// EVERY Android OS call is strictly runtime-gated on Build.VERSION.SDK_INT and
// wrapped in try/catch, so unsupported ROMs, pre-API-31 devices (this port's
// minSdk is 24) and JNI failures degrade to ONE "skipped" log line — never a
// crash. The whole implementation is compiled out of the Editor and desktop
// players (the identical type + static API stay so shared code still compiles).
//
// THREAD IDS WITHOUT A NATIVE PLUGIN
// ----------------------------------
// Unity does not expose its pthread ids to C#, and this port ships no custom
// .so. Linux publishes every thread of the process under /proc/self/task, so
// one directory scan + per-thread `comm` read (once, at session creation) is
// enough to find "UnityMain" and "UnityGfxDeviceWorker" (truncated to 15
// characters by the kernel: "UnityGfxDeviceW"). No JNI/P-Invoke of our own.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Process-wide Android performance/thermal integration: ADPF hint session
	/// (API 31+), GameManager game state (API 33+) and thermal status (API 29+).
	/// Auto-attached once per session on Android; every public member is a safe
	/// no-op on older devices, on the Editor and on desktop players.
	/// </summary>
	public class AndroidAdpfHints : MonoBehaviour
	{
		/// <summary>Name of the hidden <see cref="DontDestroyOnLoad"/> host object.</summary>
		public const string GameObjectName = "AndroidAdpfHints";

#if UNITY_ANDROID && !UNITY_EDITOR
		private const string AdpfLogTag = "[Android][ADPF] ";
		private const string GameStateLogTag = "[Android][GameState] ";
		private const string ThermalLogTag = "[Android][Thermal] ";

		// Build.VERSION_CODES gates. Everything below is checked against the
		// live Build.VERSION.SDK_INT — never against the compile-time API level,
		// because this player ships minSdk 24 and must run on Android 7+.
		private const int ApiLevelThermalStatus = 29;      // Android 10 (Q)
		private const int ApiLevelPerformanceHints = 31;   // Android 12 (S)
		private const int ApiLevelGameManager = 33;        // Android 13 (T)

		private const string ContextPerformanceHintService = "performance_hint"; // Context.PERFORMANCE_HINT_SERVICE
		private const string ContextGameService = "game";                        // Context.GAME_SERVICE
		private const string ContextPowerService = "power";                      // Context.POWER_SERVICE

		/// <summary>
		/// ADPF wants the observed work duration of a frame. A pathological sample
		/// (paused frame, first frame after resume, a 200 ms hitch) must not poison
		/// the session, so reports are clamped to this window.
		/// </summary>
		private const long MinReportedWorkNanos = 1000000L;    // 1 ms
		private const long MaxReportedWorkNanos = 50000000L;   // 50 ms

		/// <summary>
		/// Report every second frame: the hint scheduler keeps a rolling window of
		/// samples, 60 reports/s at 120 fps is plenty, and halving the JNI crossings
		/// keeps the whole feature below noise on the main thread.
		/// </summary>
		private const int ReportEveryNthFrame = 2;

		private const double ThermalPollIntervalSeconds = 5.0;

		/// <summary>Sentinel for "no reading yet" / unsupported thermal API.</summary>
		private const int ThermalStatusUnknown = -1;

		private static AndroidAdpfHints s_instance;

		// --- JNI handles (resolved lazily, once) -----------------------------
		private static AndroidJavaObject s_context;
		private static bool s_contextResolved;
		private static int s_sdkInt = -1;
		private static bool s_sdkResolved;

		// --- ADPF PerformanceHintManager (API 31+) ---------------------------
		private static AndroidJavaObject s_hintManager;
		private static AndroidJavaObject s_hintSession;
		private static bool s_hintInitAttempted;
		private static bool s_hintActive;
		private static bool s_reporting;
		private static bool s_reportFailureLogged;
		private static int s_frameCounter;
		private static long s_targetWorkDurationNanos;
		private static long s_lastFrameTimestamp;

		// --- ADPF-1: zero-alloc reporting ------------------------------------
		//
		// `hintSession.Call("reportActualWorkDuration", actualNanos)` boxes the
		// long, builds an object[1] and walks AndroidJavaObject's reflection
		// cache every reported frame (60/s at 120 Hz). The two session methods
		// take one long and return void, so their jmethodIDs are resolved once
		// and called through the raw JNI bridge with a single reused jvalue —
		// no boxing, no object[] allocation, no managed call marshalling.
		private static IntPtr s_reportMethodId;
		private static IntPtr s_updateTargetMethodId;
		private static jvalue[] s_singleLongArg;
		private static int s_lastCheckedTargetFrameRate = int.MinValue;

		// ADPF-1: raw JNI does not surface Java exceptions as managed exceptions;
		// it leaves them pending on the calling thread. Any pending exception is
		// cleared, logged once and permanently disables the raw-JNI fast path so
		// an OEM/HAL Java throw can never poison the Unity main thread.
		private static bool s_rawJniFastPathDisabled;
		private static bool s_rawJniFailureLogged;

		// --- GameManager game state (API 33+) -------------------------------
		private static AndroidJavaObject s_gameManager;
		private static bool s_gameManagerResolved;
		private static bool s_gameManagerSkipLogged;
		private static bool s_gameStateFailureLogged;
		private static int s_gameStateModeContent = 3; // android.app.GameState.MODE_CONTENT, re-read from JNI when available
		private static int s_lastLoadingState = -1;    // -1 unknown, 0 not loading, 1 loading

		// --- PowerManager thermal status (API 29+) ---------------------------
		private static AndroidJavaObject s_powerManager;
		private static int s_thermalStatus = ThermalStatusUnknown;
		private static bool s_thermalPolled;
		private static long s_thermalLastPollTimestamp;

		/// <summary>
		/// Attaches the host once per session. Called by the RuntimeInitializeOnLoad
		/// hook below and again from <see cref="PlatformAndroid"/> as a safety net
		/// (idempotent, one <c>FindObjectOfType</c> at most).
		/// </summary>
		public static void EnsureAttached()
		{
			if (s_instance != null)
			{
				return;
			}
			try
			{
				s_instance = UnityEngine.Object.FindObjectOfType<AndroidAdpfHints>();
				if (s_instance != null)
				{
					return;
				}
				GameObject host = new GameObject(GameObjectName);
				UnityEngine.Object.DontDestroyOnLoad(host);
				s_instance = host.AddComponent<AndroidAdpfHints>();
			}
			catch (Exception exception)
			{
				Debug.LogWarning(AdpfLogTag + "Could not attach the hint host: " + exception.Message);
			}
		}

		[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
		private static void AutoAttach()
		{
			EnsureAttached();
		}

		/// <summary>
		/// Publishes the Android 13+ "loading" game state. Call with
		/// <c>true</c> when a blocking load starts (loading screen shown) and
		/// <c>false</c> once the stage/menu is interactive. Deduplicated, so a
		/// repeated call with the same value never crosses JNI again.
		/// </summary>
		public static void SetLoadingState(bool isLoading)
		{
			int desired = isLoading ? 1 : 0;
			if (s_lastLoadingState == desired)
			{
				return;
			}
			s_lastLoadingState = desired;

			if (!s_sdkResolved)
			{
				ResolveSdkInt();
			}
			if (s_sdkInt < ApiLevelGameManager)
			{
				if (!s_gameManagerSkipLogged)
				{
					s_gameManagerSkipLogged = true;
					Debug.Log(GameStateLogTag + "GameManager.setGameState skipped: API " + s_sdkInt + " < 33 (Android 13).");
				}
				return;
			}

			AndroidJavaObject gameManager = GetGameManager();
			if (gameManager == null)
			{
				return;
			}

			try
			{
				using (AndroidJavaObject gameState = new AndroidJavaObject("android.app.GameState", isLoading, s_gameStateModeContent))
				{
					gameManager.Call("setGameState", gameState);
				}
				Debug.Log(GameStateLogTag + "setGameState " + (isLoading ? "LOADING" : "CONTENT") + " (MODE_CONTENT).");
			}
			catch (Exception exception)
			{
				if (!s_gameStateFailureLogged)
				{
					s_gameStateFailureLogged = true;
					Debug.LogWarning(GameStateLogTag + "GameManager.setGameState failed (ignored, game state stays system-managed): " + exception.Message);
				}
			}
		}

		/// <summary>
		/// Current thermal status (0 NONE .. 6 SHUTDOWN, -1 unknown/unsupported).
		/// Polls the platform at most once every five seconds and returns the cache
		/// in between — safe to call from any per-frame code path.
		/// </summary>
		public static int GetThermalStatus()
		{
			long now = System.Diagnostics.Stopwatch.GetTimestamp();
			if (s_thermalPolled && ElapsedSeconds(now - s_thermalLastPollTimestamp) < ThermalPollIntervalSeconds)
			{
				return s_thermalStatus;
			}
			s_thermalPolled = true;
			s_thermalLastPollTimestamp = now;

			int previous = s_thermalStatus;
			int status = ReadThermalStatus();
			s_thermalStatus = status;
			if (status >= 0 && status != previous)
			{
				Debug.Log(ThermalLogTag + "status changed: " + ThermalStatusName(status) + " (" + status + ").");
			}
			return status;
		}

		/// <summary>
		/// Sampling hook for owners that already run a per-frame update
		/// (<see cref="PlatformAndroid.Update"/>). Rate-limited inside
		/// <see cref="GetThermalStatus"/>, so calling it every frame is cheap.
		/// </summary>
		public static void PollThermalStatus()
		{
			GetThermalStatus();
		}

		private void Awake()
		{
			if (s_instance != null && s_instance != this)
			{
				Destroy(gameObject);
				return;
			}
			s_instance = this;
			DontDestroyOnLoad(gameObject);
			// Resolve the API level once at boot (two JNI class lookups) so the
			// first loading-screen transition and the first thermal poll never pay
			// that cost inside a load.
			ResolveSdkInt();
		}

		private void Update()
		{
			// Cheap cache read most frames; the actual JNI poll is 5 s apart.
			PollThermalStatus();
			TickPerformanceHints();
		}

		private void OnApplicationPause(bool pauseStatus)
		{
			// The session must not learn about frozen frames: a paused process is
			// not "missing its deadline". Reporting resumes on the first frame
			// after resume, with the sample window reset so the pause gap is never
			// measured as a single huge frame.
			s_reporting = !pauseStatus && s_hintActive && !s_rawJniFastPathDisabled;
			s_lastFrameTimestamp = 0L;
			s_frameCounter = 0;
		}

		private void OnDestroy()
		{
			if (s_instance == this)
			{
				s_instance = null;
			}
			ClosePerformanceHintSession();
		}

		// ---------------------------------------------------------------------
		// ADPF PerformanceHintManager (API 31+)
		// ---------------------------------------------------------------------

		private static void TickPerformanceHints()
		{
			if (!s_hintInitAttempted)
			{
				InitializePerformanceHints();
			}
			if (!s_hintActive)
			{
				return;
			}

			long now = System.Diagnostics.Stopwatch.GetTimestamp();
			if (s_lastFrameTimestamp != 0L && s_reporting)
			{
				s_frameCounter++;
				if (s_frameCounter >= ReportEveryNthFrame)
				{
					s_frameCounter = 0;

					// The menu exposes a 60/120 Hz cap: keep the reported deadline
					// in sync with whatever the game is currently targeting.
					// ADPF-1: only re-resolve the deadline when the cap actually
					// changed (or when the game is uncapped/panel-paced and the
					// refresh rate is therefore authoritative).
					int targetFrameRate = Application.targetFrameRate;
					if (targetFrameRate != s_lastCheckedTargetFrameRate || targetFrameRate <= 0)
					{
						s_lastCheckedTargetFrameRate = targetFrameRate;
						long target = ResolveTargetWorkDurationNanos();
						if (target != s_targetWorkDurationNanos)
						{
							s_targetWorkDurationNanos = target;
							TryUpdateTargetWorkDuration(target);
						}
					}

					long actualNanos = TicksToNanoseconds(now - s_lastFrameTimestamp);
					if (actualNanos < MinReportedWorkNanos)
					{
						actualNanos = MinReportedWorkNanos;
					}
					else if (actualNanos > MaxReportedWorkNanos)
					{
						actualNanos = MaxReportedWorkNanos;
					}
					TryReportActualWorkDuration(actualNanos);
				}
			}
			s_lastFrameTimestamp = now;
		}

		private static void InitializePerformanceHints()
		{
			s_hintInitAttempted = true;
			if (!s_sdkResolved)
			{
				ResolveSdkInt();
			}
			if (s_sdkInt < ApiLevelPerformanceHints)
			{
				Debug.Log(AdpfLogTag + "PerformanceHintManager skipped: API " + s_sdkInt + " < 31 (Android 12).");
				return;
			}

			AndroidJavaObject context = GetContext();
			if (context == null)
			{
				Debug.Log(AdpfLogTag + "PerformanceHintManager skipped: no Android application context.");
				return;
			}

			try
			{
				s_hintManager = context.Call<AndroidJavaObject>("getSystemService", ContextPerformanceHintService);
			}
			catch (Exception exception)
			{
				s_hintManager = null;
				Debug.Log(AdpfLogTag + "PerformanceHintManager skipped: getSystemService(\"" + ContextPerformanceHintService + "\") failed: " + exception.Message);
				return;
			}
			if (s_hintManager == null)
			{
				Debug.Log(AdpfLogTag + "PerformanceHintManager skipped: service unavailable on this device/ROM.");
				return;
			}

			int[] tids = FindUnityThreadIds();
			if (tids.Length == 0)
			{
				Debug.Log(AdpfLogTag + "PerformanceHintManager skipped: no UnityMain / UnityGfxDeviceWorker tid found under /proc/self/task.");
				return;
			}

			long target = ResolveTargetWorkDurationNanos();
			try
			{
				s_hintSession = s_hintManager.Call<AndroidJavaObject>("createHintSession", tids, target);
			}
			catch (Exception exception)
			{
				s_hintSession = null;
				Debug.Log(AdpfLogTag + "PerformanceHintManager skipped: createHintSession([" + FormatThreadIds(tids) + "], " + target + ") failed: " + exception.Message);
				return;
			}
			if (s_hintSession == null)
			{
				Debug.Log(AdpfLogTag + "PerformanceHintManager skipped: createHintSession returned null.");
				return;
			}

			s_hintActive = true;
			s_reporting = true;
			s_reportFailureLogged = false;
			s_frameCounter = 0;
			s_lastFrameTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
			s_targetWorkDurationNanos = target;
			// ADPF-1: force the first report tick to re-verify the deadline
			// against whatever the frame-rate cap is at that moment.
			s_lastCheckedTargetFrameRate = int.MinValue;
			Debug.Log(AdpfLogTag + "PerformanceHintSession active: tids=[" + FormatThreadIds(tids) + "] target=" + target + "ns");
		}

		private static void TryUpdateTargetWorkDuration(long targetNanos)
		{
			if (!TryCallVoidLongMethod(ref s_updateTargetMethodId, "updateTargetWorkDuration", targetNanos))
			{
				if (!s_reportFailureLogged)
				{
					s_reportFailureLogged = true;
					Debug.LogWarning(AdpfLogTag + "updateTargetWorkDuration(" + targetNanos + ") failed (reports continue).");
				}
				return;
			}
			Debug.Log(AdpfLogTag + "target work duration updated to " + targetNanos + "ns.");
		}

		private static void TryReportActualWorkDuration(long actualNanos)
		{
			if (TryCallVoidLongMethod(ref s_reportMethodId, "reportActualWorkDuration", actualNanos))
			{
				return;
			}
			// A ROM that advertises the service but rejects reports must not
			// produce one exception per frame: log once, then stop reporting.
			s_reporting = false;
			if (!s_reportFailureLogged)
			{
				s_reportFailureLogged = true;
				Debug.LogWarning(AdpfLogTag + "reportActualWorkDuration(" + actualNanos + ") failed; reporting disabled for this session.");
			}
		}

		/// <summary>
		/// ADPF-1: invoke a <c>(long) -&gt; void</c> method on the hint session with
		/// ZERO managed allocations. The jmethodID is resolved once and a single
		/// reused <see cref="jvalue"/> slot carries the argument, so a per-frame
		/// report never boxes the long nor builds an <c>object[]</c>.
		/// Returns false when the session/method is unavailable or the call
		/// throws; callers keep their existing one-shot failure logging.
		/// </summary>
		private static bool TryCallVoidLongMethod(ref IntPtr methodId, string methodName, long argument)
		{
			if (s_rawJniFastPathDisabled || s_hintSession == null)
			{
				return false;
			}
			IntPtr rawSession;
			try
			{
				rawSession = s_hintSession.GetRawObject();
			}
			catch (Exception)
			{
				return false;
			}
			if (rawSession == IntPtr.Zero)
			{
				return false;
			}
			if (methodId == IntPtr.Zero)
			{
				methodId = ResolveVoidLongMethodId(methodName);
				if (methodId == IntPtr.Zero)
				{
					return false;
				}
			}
			if (s_singleLongArg == null)
			{
				s_singleLongArg = new jvalue[1];
			}
			s_singleLongArg[0].j = argument;
			try
			{
				AndroidJNI.CallVoidMethod(rawSession, methodId, s_singleLongArg);
				if (HandlePendingJniException("CallVoidMethod", methodName))
				{
					methodId = IntPtr.Zero;
					return false;
				}
				return true;
			}
			catch (Exception)
			{
				// Drop the id so a recreated session (new class loader) resolves
				// it again instead of retrying a stale method.
				methodId = IntPtr.Zero;
				return false;
			}
			finally
			{
				s_singleLongArg[0].j = 0L;
			}
		}

		/// <summary>
		/// ADPF-1: clear any pending Java exception left behind by a raw JNI
		/// method-id lookup or call. Returns true when one was found; the raw-JNI
		/// fast path is then permanently disabled and reporting stops cleanly so
		/// the exception can never leak into the next JNI call.
		/// </summary>
		private static bool HandlePendingJniException(string operation, string methodName)
		{
			IntPtr pendingException = AndroidJNI.ExceptionOccurred();
			if (pendingException == IntPtr.Zero)
			{
				return false;
			}
			AndroidJNI.ExceptionClear();
			s_rawJniFastPathDisabled = true;
			s_reporting = false;
			s_reportMethodId = IntPtr.Zero;
			s_updateTargetMethodId = IntPtr.Zero;
			if (!s_rawJniFailureLogged)
			{
				s_rawJniFailureLogged = true;
				// Suppress the generic report-failure warning: this one-shot line
				// already explains why reporting stopped.
				s_reportFailureLogged = true;
				Debug.LogWarning(AdpfLogTag + "raw-JNI " + operation + "(" + methodName + ") left a pending Java exception; cleared it and disabled raw-JNI ADPF reporting for this session.");
			}
			return true;
		}

		/// <summary>
		/// ADPF-1: <c>(J)V</c> method id on the hint session's class, or
		/// <see cref="IntPtr.Zero"/> when the ROM's class does not expose it.
		/// </summary>
		private static IntPtr ResolveVoidLongMethodId(string methodName)
		{
			if (s_rawJniFastPathDisabled)
			{
				return IntPtr.Zero;
			}
			try
			{
				IntPtr rawClass = s_hintSession.GetRawClass();
				if (rawClass == IntPtr.Zero)
				{
					return IntPtr.Zero;
				}
				IntPtr methodId = AndroidJNIHelper.GetMethodID(rawClass, methodName, "(J)V");
				if (HandlePendingJniException("GetMethodID", methodName))
				{
					return IntPtr.Zero;
				}
				return methodId;
			}
			catch (Exception)
			{
				return IntPtr.Zero;
			}
		}

		private static void ClosePerformanceHintSession()
		{
			s_hintActive = false;
			s_reporting = false;
			s_lastFrameTimestamp = 0L;
			// ADPF-1: a new session is created from the same class, but the ids
			// are cheap to re-resolve and must never outlive their session.
			s_reportMethodId = IntPtr.Zero;
			s_updateTargetMethodId = IntPtr.Zero;
			s_lastCheckedTargetFrameRate = int.MinValue;
			if (s_hintSession != null)
			{
				try
				{
					s_hintSession.Call("close");
				}
				catch (Exception)
				{
					// Closing a session that the platform already tore down (or a
					// ROM without a working close) is not an error worth shipping.
				}
				try
				{
					s_hintSession.Dispose();
				}
				catch (Exception)
				{
				}
				s_hintSession = null;
			}
			if (s_hintManager != null)
			{
				try
				{
					s_hintManager.Dispose();
				}
				catch (Exception)
				{
				}
				s_hintManager = null;
			}
		}

		/// <summary>
		/// Frame deadline in nanoseconds for the active frame-rate cap. Rounded so
		/// 120 Hz is exactly 8_333_333 ns and 60 Hz exactly 16_666_667 ns (the
		/// values Android's ADPF documentation uses for those panels).
		/// </summary>
		private static long ResolveTargetWorkDurationNanos()
		{
			int fps = Application.targetFrameRate;
			if (fps <= 0)
			{
				int panelHz = Screen.currentResolution.refreshRate;
				fps = panelHz > 0 ? panelHz : AndroidFrameRate.TargetFrameRate;
			}
			if (fps <= 0)
			{
				fps = AndroidFrameRate.DefaultFrameRate;
			}
			return (long)Math.Round(1000000000.0 / fps);
		}

		/// <summary>
		/// Every thread of this process is visible under /proc/self/task. Reads
		/// each thread's `comm` name once (session creation only) and keeps the
		/// Unity main + render device worker tids.
		/// </summary>
		private static int[] FindUnityThreadIds()
		{
			List<int> tids = new List<int>(2);
			try
			{
				string[] taskDirectories = Directory.GetDirectories("/proc/self/task");
				for (int i = 0; i < taskDirectories.Length; i++)
				{
					int tid;
					if (!int.TryParse(Path.GetFileName(taskDirectories[i]), out tid))
					{
						continue;
					}
					string threadName;
					try
					{
						threadName = File.ReadAllText(Path.Combine(taskDirectories[i], "comm")).Trim();
					}
					catch (Exception)
					{
						// A thread can exit between the directory scan and the
						// read; that task entry is simply gone.
						continue;
					}
					if (threadName.Length == 0)
					{
						continue;
					}
					// The kernel truncates comm to 15 characters, so the render
					// thread ("UnityGfxDeviceWorker") reads as "UnityGfxDeviceW".
					if (threadName.StartsWith("UnityMain", StringComparison.Ordinal) ||
						threadName.StartsWith("UnityGfxDevice", StringComparison.Ordinal))
					{
						tids.Add(tid);
					}
				}
			}
			catch (Exception exception)
			{
				Debug.LogWarning(AdpfLogTag + "Could not scan /proc/self/task: " + exception.Message);
			}
			return tids.ToArray();
		}

		private static string FormatThreadIds(int[] tids)
		{
			StringBuilder builder = new StringBuilder(tids.Length * 6);
			for (int i = 0; i < tids.Length; i++)
			{
				if (i > 0)
				{
					builder.Append(", ");
				}
				builder.Append(tids[i]);
			}
			return builder.ToString();
		}

		// ---------------------------------------------------------------------
		// Android 13 GameManager (API 33+)
		// ---------------------------------------------------------------------

		private static AndroidJavaObject GetGameManager()
		{
			if (s_gameManagerResolved)
			{
				return s_gameManager;
			}
			s_gameManagerResolved = true;

			AndroidJavaObject context = GetContext();
			if (context == null)
			{
				if (!s_gameManagerSkipLogged)
				{
					s_gameManagerSkipLogged = true;
					Debug.Log(GameStateLogTag + "GameManager.setGameState skipped: no Android application context.");
				}
				return null;
			}

			try
			{
				// MODE_CONTENT is read from the platform class instead of being
				// hard-coded, so a changed constant can never mis-tag the state.
				using (AndroidJavaClass gameStateClass = new AndroidJavaClass("android.app.GameState"))
				{
					int modeContent = gameStateClass.GetStatic<int>("MODE_CONTENT");
					if (modeContent > 0)
					{
						s_gameStateModeContent = modeContent;
					}
				}
				s_gameManager = context.Call<AndroidJavaObject>("getSystemService", ContextGameService);
			}
			catch (Exception exception)
			{
				s_gameManager = null;
				if (!s_gameManagerSkipLogged)
				{
					s_gameManagerSkipLogged = true;
					Debug.Log(GameStateLogTag + "GameManager.setGameState skipped: getSystemService(\"" + ContextGameService + "\") failed: " + exception.Message);
				}
			}
			return s_gameManager;
		}

		// ---------------------------------------------------------------------
		// Thermal status (API 29+)
		// ---------------------------------------------------------------------

		private static int ReadThermalStatus()
		{
			if (!s_sdkResolved)
			{
				ResolveSdkInt();
			}
			if (s_sdkInt < ApiLevelThermalStatus)
			{
				return ThermalStatusUnknown;
			}
			AndroidJavaObject context = GetContext();
			if (context == null)
			{
				return ThermalStatusUnknown;
			}
			try
			{
				if (s_powerManager == null)
				{
					s_powerManager = context.Call<AndroidJavaObject>("getSystemService", ContextPowerService);
				}
				if (s_powerManager == null)
				{
					return ThermalStatusUnknown;
				}
				return s_powerManager.Call<int>("getCurrentThermalStatus");
			}
			catch (Exception)
			{
				// Some ROMs publish a stub PowerManager without the thermal API.
				// Drop the handle so the next 5 s poll re-resolves the service.
				s_powerManager = null;
				return ThermalStatusUnknown;
			}
		}

		private static string ThermalStatusName(int status)
		{
			switch (status)
			{
				case 0: return "NONE";
				case 1: return "LIGHT";
				case 2: return "MODERATE";
				case 3: return "SEVERE";
				case 4: return "CRITICAL";
				case 5: return "EMERGENCY";
				case 6: return "SHUTDOWN";
				default: return "UNKNOWN";
			}
		}

		// ---------------------------------------------------------------------
		// JNI plumbing
		// ---------------------------------------------------------------------

		/// <summary>
		/// Application context for every getSystemService call. Resolved once; the
		/// activity itself is only used as a fallback (its lifetime is Unity's).
		/// </summary>
		private static AndroidJavaObject GetContext()
		{
			if (s_contextResolved)
			{
				return s_context;
			}
			s_contextResolved = true;

			try
			{
				using (AndroidJavaClass playerClass = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
				{
					AndroidJavaObject activity = playerClass.GetStatic<AndroidJavaObject>("currentActivity");
					if (activity != null)
					{
						s_context = activity.Call<AndroidJavaObject>("getApplicationContext");
						if (s_context == null)
						{
							s_context = activity;
						}
					}
				}
			}
			catch (Exception exception)
			{
				s_context = null;
				Debug.LogWarning(AdpfLogTag + "Could not resolve the Android context: " + exception.Message);
			}
			return s_context;
		}

		/// <summary>Build.VERSION.SDK_INT, read once and cached (-1 on failure).</summary>
		private static void ResolveSdkInt()
		{
			if (s_sdkResolved)
			{
				return;
			}
			s_sdkResolved = true;
			try
			{
				// "$" separates the nested Build.VERSION class in JNI names.
				using (AndroidJavaClass versionClass = new AndroidJavaClass("android.os.Build$VERSION"))
				{
					s_sdkInt = versionClass.GetStatic<int>("SDK_INT");
				}
			}
			catch (Exception exception)
			{
				s_sdkInt = -1;
				Debug.LogWarning(AdpfLogTag + "Could not read Build.VERSION.SDK_INT: " + exception.Message);
			}
		}

		private static double ElapsedSeconds(long ticks)
		{
			if (ticks <= 0L)
			{
				return 0.0;
			}
			return (double)ticks / System.Diagnostics.Stopwatch.Frequency;
		}

		private static long TicksToNanoseconds(long ticks)
		{
			if (ticks <= 0L)
			{
				return 0L;
			}
			return (long)((double)ticks * 1000000000.0 / System.Diagnostics.Stopwatch.Frequency);
		}
#else
		/// <summary>Editor/desktop stub: nothing is attached outside Android players.</summary>
		public static void EnsureAttached()
		{
		}

		/// <summary>Editor/desktop stub: Android 13 GameManager only exists on device.</summary>
		public static void SetLoadingState(bool isLoading)
		{
			_ = isLoading;
		}

		/// <summary>Editor/desktop stub: thermal status is Android-only.</summary>
		public static void PollThermalStatus()
		{
		}

		/// <summary>Editor/desktop stub: no thermal status outside Android players.</summary>
		public static int GetThermalStatus()
		{
			return -1;
		}
#endif
	}
}
