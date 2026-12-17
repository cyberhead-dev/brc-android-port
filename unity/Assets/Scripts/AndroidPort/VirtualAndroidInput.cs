using System;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// Injectable virtual input state. This is the seam reserved for the Phase 5
	/// touchscreen overlay milestone: the overlay writes stick/button state here
	/// (via <see cref="SetAxis"/>, <see cref="SetButton"/> or <see cref="PressButton"/>),
	/// and <see cref="GameInput"/> merges it over the physical gamepad.
	///
	/// Virtual state only takes effect while <see cref="Enabled"/> is true, so the
	/// overlay can never interfere with pure gamepad play when it is hidden.
	///
	/// Phase-aware edge lifecycle (Update + FixedUpdate): <see cref="PressButton"/> /
	/// <see cref="ReleaseButton"/> inject edges that must be delivered exactly once
	/// per consumer phase. Unity runs <c>FixedUpdate</c> (0..n) -&gt; <c>Update</c>
	/// -&gt; <c>LateUpdate</c> per rendered frame. Touch buttons fire from uGUI
	/// pointer callbacks during <c>Update</c>, AFTER that frame's <c>FixedUpdate</c>
	/// has already completed, while gameplay polls <c>GetButtonNew</c> /
	/// <c>GetButtonUp</c> in BOTH <c>Update</c> (<c>Player.UpdatePlayer</c> via
	/// <c>WorldHandler.UpdateWorldHandler</c> from <c>Core.OnUpdate</c>, plus
	/// <c>UIManager.Update.PollForButtonPressed</c>) and <c>FixedUpdate</c>
	/// (<c>Player.FixedUpdatePlayer</c> via <c>Core.OnFixedUpdate</c> and
	/// <c>FixedUpdateAbilities</c>: grind, wallrun, handplant, air/ground tricks,
	/// air dash, headspin, sit, movestyle switch, slide, dance and spray checks).
	/// An edge injected during <c>Update</c> therefore has to survive into the
	/// NEXT frame's <c>FixedUpdate</c> as well as the rest of the current
	/// <c>Update</c> phase.
	///
	/// Two-phase exactly-once delivery: <see cref="GetButtonDown"/> /
	/// <see cref="GetButtonUp"/> track consumption separately per phase.
	/// * In <c>FixedUpdate</c> (<c>Time.inFixedTimeStep</c>) the first poll claims
	///   the edge and records <c>Time.fixedTimeAsDouble</c>. Further polls in the
	///   SAME fixed step still return true, while any ADDITIONAL fixed step in the
	///   same rendered frame (e.g. at 30 fps or during a frame hitch) sees the
	///   differing timestamp and returns false — no double-delivery across steps.
	/// * In <c>Update</c> / <c>LateUpdate</c> the first poll claims the edge and
	///   records <c>Time.frameCount</c>. Multiple polls in the same rendered frame
	///   return true, while subsequent rendered frames return false (no duplicate
	///   menu taps and no re-latching of ground <c>jumpRequested</c>).
	///
	/// <see cref="AndroidLifecycle.LateUpdate"/> (last, via
	/// <c>[DefaultExecutionOrder(1000)]</c>) pumps <see cref="LateFrame"/> after
	/// all consumers. An edge is cleared once both phases have seen it, or
	/// immediately while paused (<c>Time.timeScale &lt;= 0f</c>, so paused menus
	/// never accumulate edges). An edge injected after its frame's consumers ran
	/// (unseen) is preserved so it is delivered on the next frame's phase instead
	/// of being silently dropped; an edge no consumer ever polls is dropped after
	/// <see cref="MaxEdgeAgeFrames"/> frames (covers high refresh rates up to
	/// 240+ Hz and brief slow-motion while still expiring in ~100 ms at 60 fps).
	///
	/// Zero per-frame GC: fixed-size arrays indexed by action id (no
	/// <c>Dictionary</c>, no boxing, no per-poll allocation). <c>LateFrame</c>
	/// walks the fixed table.
	/// </summary>
	public sealed class VirtualAndroidInput : IAndroidInputSource
	{
		/// <summary>Shared instance the touch overlay (and tests) should write to.</summary>
		public static readonly VirtualAndroidInput Shared = new VirtualAndroidInput();

		/// <summary>Master switch. Off by default: physical gamepad owns the input.</summary>
		public bool Enabled;

		/// <summary>
		/// Largest <see cref="TRInputId"/> value is 67 (<c>menuZoom</c>); 128
		/// slots cover the whole action space plus future ids with zero growth.
		/// </summary>
		public const int MaxActionId = 128;

		private readonly float[] axes = new float[MaxActionId];

		private readonly float[] prevAxes = new float[MaxActionId];

		private readonly bool[] held = new bool[MaxActionId];

		private readonly bool[] prevHeld = new bool[MaxActionId];

		private readonly bool[] down = new bool[MaxActionId];

		private readonly bool[] up = new bool[MaxActionId];

		private readonly int[] downFrame = new int[MaxActionId];

		private readonly int[] upFrame = new int[MaxActionId];

		private readonly bool[] downSeenUpdate = new bool[MaxActionId];

		private readonly bool[] upSeenUpdate = new bool[MaxActionId];

		private readonly int[] downUpdateFrame = new int[MaxActionId];

		private readonly int[] upUpdateFrame = new int[MaxActionId];

		private readonly bool[] downSeenFixed = new bool[MaxActionId];

		private readonly bool[] upSeenFixed = new bool[MaxActionId];

		private readonly double[] downFixedTime = new double[MaxActionId];

		private readonly double[] upFixedTime = new double[MaxActionId];

		/// <summary>
		/// Edges older than this many frames are dropped even if unread (handles
		/// high refresh rates up to 240+ Hz and brief slow-motion while bounding
		/// stale edges to ~100 ms at 60 fps).
		/// </summary>
		private const int MaxEdgeAgeFrames = 6;

		public bool IsConnected => Enabled;

		private static bool InRange(int trInputId)
		{
			return trInputId >= 0 && trInputId < MaxActionId;
		}

		public float GetAxis(int trInputId)
		{
			if (!Enabled || !InRange(trInputId))
			{
				return 0f;
			}
			return axes[trInputId];
		}

		/// <summary>Previous <c>LateFrame</c> axis value (see <see cref="LateFrame"/>).</summary>
		public float GetAxisPreviousFrame(int trInputId)
		{
			if (!Enabled || !InRange(trInputId))
			{
				return 0f;
			}
			return prevAxes[trInputId];
		}

		public bool GetButton(int trInputId)
		{
			if (!Enabled || !InRange(trInputId))
			{
				return false;
			}
			return held[trInputId];
		}

		/// <summary>Previous <c>LateFrame</c> held state (see <see cref="LateFrame"/>).</summary>
		public bool GetButtonPreviousFrame(int trInputId)
		{
			if (!Enabled || !InRange(trInputId))
			{
				return false;
			}
			return prevHeld[trInputId];
		}

		/// <summary>
		/// Press edge query, delivered once per consumer phase: <c>FixedUpdate</c>
		/// polls are deduplicated per fixed step via <c>Time.fixedTimeAsDouble</c>
		/// (so multiple FixedUpdate steps in one rendered frame cannot re-deliver),
		/// while <c>Update</c> / <c>LateUpdate</c> polls are deduplicated per
		/// rendered frame via <c>Time.frameCount</c>. See the class remarks.
		/// </summary>
		public bool GetButtonDown(int trInputId)
		{
			if (!Enabled || !InRange(trInputId) || !down[trInputId])
			{
				return false;
			}
			if (UnityEngine.Time.inFixedTimeStep)
			{
				double fixedTime = UnityEngine.Time.fixedTimeAsDouble;
				if (!downSeenFixed[trInputId])
				{
					downSeenFixed[trInputId] = true;
					downFixedTime[trInputId] = fixedTime;
					return true;
				}
				return downFixedTime[trInputId] == fixedTime;
			}
			int frame = UnityEngine.Time.frameCount;
			if (!downSeenUpdate[trInputId])
			{
				downSeenUpdate[trInputId] = true;
				downUpdateFrame[trInputId] = frame;
				return true;
			}
			return downUpdateFrame[trInputId] == frame;
		}

		/// <summary>
		/// Release edge query, with the same two-phase dedup rules as
		/// <see cref="GetButtonDown"/>.
		/// </summary>
		public bool GetButtonUp(int trInputId)
		{
			if (!Enabled || !InRange(trInputId) || !up[trInputId])
			{
				return false;
			}
			if (UnityEngine.Time.inFixedTimeStep)
			{
				double fixedTime = UnityEngine.Time.fixedTimeAsDouble;
				if (!upSeenFixed[trInputId])
				{
					upSeenFixed[trInputId] = true;
					upFixedTime[trInputId] = fixedTime;
					return true;
				}
				return upFixedTime[trInputId] == fixedTime;
			}
			int frame = UnityEngine.Time.frameCount;
			if (!upSeenUpdate[trInputId])
			{
				upSeenUpdate[trInputId] = true;
				upUpdateFrame[trInputId] = frame;
				return true;
			}
			return upUpdateFrame[trInputId] == frame;
		}

		/// <summary>Set a virtual axis value (-1..1) for a <see cref="TRInputId"/> action.</summary>
		public void SetAxis(int trInputId, float value)
		{
			if (!InRange(trInputId))
			{
				return;
			}
			axes[trInputId] = value;
		}

		/// <summary>Set the held state of a virtual button action.</summary>
		public void SetButton(int trInputId, bool heldValue)
		{
			if (!InRange(trInputId))
			{
				return;
			}
			held[trInputId] = heldValue;
		}

		/// <summary>
		/// Inject a press edge (down + held). Both the <c>FixedUpdate</c> and
		/// <c>Update</c> seen flags are reset so the edge is delivered to each
		/// phase once; consumption / clearing happens in <see cref="LateFrame"/>.
		/// </summary>
		public void PressButton(int trInputId)
		{
			if (!InRange(trInputId))
			{
				return;
			}
			held[trInputId] = true;
			down[trInputId] = true;
			downSeenUpdate[trInputId] = false;
			downSeenFixed[trInputId] = false;
			downFrame[trInputId] = UnityEngine.Time.frameCount;
		}

		/// <summary>Inject a release edge (resets both phase seen flags).</summary>
		public void ReleaseButton(int trInputId)
		{
			if (!InRange(trInputId))
			{
				return;
			}
			held[trInputId] = false;
			up[trInputId] = true;
			upSeenUpdate[trInputId] = false;
			upSeenFixed[trInputId] = false;
			upFrame[trInputId] = UnityEngine.Time.frameCount;
		}

		/// <summary>
		/// Call once per frame (after gameplay polling) to snapshot previous-frame
		/// state and clear consumed edges. Runs from
		/// <see cref="AndroidLifecycle.LateUpdate"/> (last via
		/// <c>[DefaultExecutionOrder(1000)]</c>), so every <c>FixedUpdate</c> and
		/// <c>Update</c> consumer has already polled. An edge is cleared once
		/// BOTH phases have seen it, or immediately when paused
		/// (<c>Time.timeScale &lt;= 0f</c>, so paused menus never accumulate
		/// edges). An edge injected after its frame's consumers ran (unseen) is
		/// preserved for the next frame's phase instead of being dropped; an edge
		/// no consumer ever polls is dropped after <see cref="MaxEdgeAgeFrames"/>
		/// frames. No allocation (fixed table walk).
		/// </summary>
		public void LateFrame()
		{
			int frame = UnityEngine.Time.frameCount;
			bool paused = UnityEngine.Time.timeScale <= 0f;
			for (int i = 0; i < MaxActionId; i++)
			{
				prevAxes[i] = axes[i];
				prevHeld[i] = held[i];
				if (down[i] && ((downSeenUpdate[i] && (downSeenFixed[i] || paused)) || frame - downFrame[i] >= MaxEdgeAgeFrames))
				{
					down[i] = false;
					downSeenUpdate[i] = false;
					downSeenFixed[i] = false;
				}
				if (up[i] && ((upSeenUpdate[i] && (upSeenFixed[i] || paused)) || frame - upFrame[i] >= MaxEdgeAgeFrames))
				{
					up[i] = false;
					upSeenUpdate[i] = false;
					upSeenFixed[i] = false;
				}
			}
		}

		/// <summary>Clear all injected state (e.g. on scene transitions).</summary>
		public void Clear()
		{
			Array.Clear(axes, 0, axes.Length);
			Array.Clear(prevAxes, 0, prevAxes.Length);
			Array.Clear(held, 0, held.Length);
			Array.Clear(prevHeld, 0, prevHeld.Length);
			Array.Clear(down, 0, down.Length);
			Array.Clear(up, 0, up.Length);
			Array.Clear(downSeenUpdate, 0, downSeenUpdate.Length);
			Array.Clear(upSeenUpdate, 0, upSeenUpdate.Length);
			Array.Clear(downSeenFixed, 0, downSeenFixed.Length);
			Array.Clear(upSeenFixed, 0, upSeenFixed.Length);
			Array.Clear(downUpdateFrame, 0, downUpdateFrame.Length);
			Array.Clear(upUpdateFrame, 0, upUpdateFrame.Length);
			Array.Clear(downFixedTime, 0, downFixedTime.Length);
			Array.Clear(upFixedTime, 0, upFixedTime.Length);
		}

		/// <summary>
		/// Drop held button state (edges too) without touching axes, e.g. on
		/// backgrounding: a touch button held across suspend/resume would
		/// otherwise read stuck-held on return. Axes are left alone — the
		/// overlay rewrites them every frame while enabled, and everything
		/// reads zero while <see cref="Enabled"/> is false.
		/// </summary>
		public void ClearHeld()
		{
			Array.Clear(held, 0, held.Length);
			Array.Clear(prevHeld, 0, prevHeld.Length);
			Array.Clear(down, 0, down.Length);
			Array.Clear(up, 0, up.Length);
			Array.Clear(downSeenUpdate, 0, downSeenUpdate.Length);
			Array.Clear(upSeenUpdate, 0, upSeenUpdate.Length);
			Array.Clear(downSeenFixed, 0, downSeenFixed.Length);
			Array.Clear(upSeenFixed, 0, upSeenFixed.Length);
			Array.Clear(downUpdateFrame, 0, downUpdateFrame.Length);
			Array.Clear(upUpdateFrame, 0, upUpdateFrame.Length);
			Array.Clear(downFixedTime, 0, downFixedTime.Length);
			Array.Clear(upFixedTime, 0, upFixedTime.Length);
		}
	}
}
