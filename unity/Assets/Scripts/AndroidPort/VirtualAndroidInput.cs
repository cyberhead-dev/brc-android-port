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
	/// Frame-edge lifecycle (Step 1): <see cref="PressButton"/> /
	/// <see cref="ReleaseButton"/> are one-frame pulses that must survive every
	/// consumer of the frame they were injected in. Unity runs
	/// <c>FixedUpdate</c> (0..n) -&gt; <c>Update</c> -&gt; <c>LateUpdate</c> per
	/// rendered frame, and gameplay polls <c>GetButtonNew</c> /
	/// <c>GetButtonUp</c> in BOTH <c>Update</c> (<c>Player.UpdatePlayer</c> via
	/// <c>WorldHandler.UpdateWorldHandler</c> from <c>Core.OnUpdate</c>, plus
	/// <c>UIManager.Update.PollForButtonPressed</c>) and <c>FixedUpdate</c>
	/// (<c>Player.FixedUpdatePlayer</c> via <c>Core.OnFixedUpdate</c>).
	/// <see cref="AndroidLifecycle.LateUpdate"/> (last, via
	/// <c>[DefaultExecutionOrder(1000)]</c>) pumps <see cref="LateFrame"/> after
	/// all of them, so an edge injected any time before <c>LateUpdate</c> is
	/// still live for every remaining consumer of that frame.
	///
	/// Exactly-once delivery: each edge carries the <see cref="UnityEngine.Time.frameCount"/>
	/// it was injected on plus a seen flag set by the first <c>GetButtonDown</c> /
	/// <c>GetButtonUp</c> poll. <see cref="LateFrame"/> clears an edge once it
	/// has been observed (normal case: injected early, read, cleared same frame)
	/// but preserves an edge injected AFTER the frame's consumers ran (e.g. an
	/// overlay <c>Update</c> ordered after <c>Player</c>) so it is delivered on
	/// the next frame instead of being silently dropped. A 2-frame max age
	/// bounds stale edges that no consumer ever polls. Duplicate delivery across
	/// two <c>Update</c> ticks cannot happen: <c>LateFrame</c> clears every
	/// observed edge at the end of its frame.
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

		private readonly bool[] downSeen = new bool[MaxActionId];

		private readonly bool[] upSeen = new bool[MaxActionId];

		/// <summary>Edges older than this many frames are dropped even if unread.</summary>
		private const int MaxEdgeAgeFrames = 2;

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

		public bool GetButtonDown(int trInputId)
		{
			if (!Enabled || !InRange(trInputId))
			{
				return false;
			}
			if (down[trInputId])
			{
				downSeen[trInputId] = true;
				return true;
			}
			return false;
		}

		public bool GetButtonUp(int trInputId)
		{
			if (!Enabled || !InRange(trInputId))
			{
				return false;
			}
			if (up[trInputId])
			{
				upSeen[trInputId] = true;
				return true;
			}
			return false;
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

		/// <summary>Inject a single-frame press (down + held, consumed via <see cref="LateFrame"/>).</summary>
		public void PressButton(int trInputId)
		{
			if (!InRange(trInputId))
			{
				return;
			}
			held[trInputId] = true;
			down[trInputId] = true;
			downSeen[trInputId] = false;
			downFrame[trInputId] = UnityEngine.Time.frameCount;
		}

		/// <summary>Inject a single-frame release.</summary>
		public void ReleaseButton(int trInputId)
		{
			if (!InRange(trInputId))
			{
				return;
			}
			held[trInputId] = false;
			up[trInputId] = true;
			upSeen[trInputId] = false;
			upFrame[trInputId] = UnityEngine.Time.frameCount;
		}

		/// <summary>
		/// Call once per frame (after gameplay polling) to snapshot previous-frame
		/// state and clear consumed edges. Runs from
		/// <see cref="AndroidLifecycle.LateUpdate"/> (last via
		/// <c>[DefaultExecutionOrder(1000)]</c>), so every <c>Update</c> consumer
		/// has already polled. An edge injected after its frame's consumers ran
		/// (unseen) is preserved for exactly one more frame instead of being
		/// dropped; an edge no consumer ever polls is dropped after
		/// <see cref="MaxEdgeAgeFrames"/> frames. No allocation (fixed table walk).
		/// </summary>
		public void LateFrame()
		{
			int frame = UnityEngine.Time.frameCount;
			for (int i = 0; i < MaxActionId; i++)
			{
				prevAxes[i] = axes[i];
				prevHeld[i] = held[i];
				if (down[i] && (downSeen[i] || frame - downFrame[i] >= MaxEdgeAgeFrames))
				{
					down[i] = false;
					downSeen[i] = false;
				}
				if (up[i] && (upSeen[i] || frame - upFrame[i] >= MaxEdgeAgeFrames))
				{
					up[i] = false;
					upSeen[i] = false;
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
			Array.Clear(downSeen, 0, downSeen.Length);
			Array.Clear(upSeen, 0, upSeen.Length);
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
			Array.Clear(downSeen, 0, downSeen.Length);
			Array.Clear(upSeen, 0, upSeen.Length);
		}
	}
}
