using System;
using UnityEngine;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// How the Android touch overlay decides when to appear.
	/// </summary>
	public enum TouchControlsMode
	{
		/// <summary>Show for touch when no physical gamepad is active; hide on gamepad use.</summary>
		Auto = 0,
		/// <summary>Always show in touch-eligible contexts (gameplay, graffiti, phone, sequences, menus, title).</summary>
		AlwaysOn = 1,
		/// <summary>Never show; physical gamepad only.</summary>
		Off = 2
	}

	/// <summary>
	/// PlayerPrefs-persisted touch overlay settings (APK-only feature; no
	/// AssetBundle or save-file changes). All values are clamped on write and
	/// cached in static fields so per-frame reads are plain field loads.
	/// <see cref="OnChanged"/> fires once per effective change (and on reset) so
	/// the overlay and the settings modal can refresh their visuals.
	/// </summary>
	public static class AndroidTouchSettings
	{
		public const string ModeKey = "brc_android_touch_mode";
		public const string OpacityKey = "brc_android_touch_opacity";
		public const string ScaleKey = "brc_android_touch_scale";
		public const string SensitivityKey = "brc_android_touch_look_sens";
		private const string KeyDisableWithController = "brc_android_touch_disable_with_controller";

		public const float MinOpacity = 0.25f;
		public const float MaxOpacity = 1.0f;
		public const float DefaultOpacity = 0.65f;

		public const float MinButtonScale = 0.75f;
		public const float MaxButtonScale = 1.35f;
		public const float DefaultButtonScale = 1.0f;

		public const float MinCameraSensitivity = 0.5f;
		public const float MaxCameraSensitivity = 2.0f;
		public const float DefaultCameraSensitivity = 1.0f;

		public const TouchControlsMode DefaultMode = TouchControlsMode.Auto;
		public const bool DefaultDisableWhenControllerConnected = false;

		private static bool loaded;
		private static TouchControlsMode mode = DefaultMode;
		private static bool disableWhenControllerConnected = DefaultDisableWhenControllerConnected;
		private static float opacity = DefaultOpacity;
		private static float buttonScale = DefaultButtonScale;
		private static float cameraSensitivity = DefaultCameraSensitivity;

		/// <summary>Raised after any setting changes (or after ResetToDefaults).</summary>
		public static event Action OnChanged;

		private static void EnsureLoaded()
		{
			if (loaded)
			{
				return;
			}
			loaded = true;
			int savedMode = PlayerPrefs.GetInt(ModeKey, (int)DefaultMode);
			mode = (TouchControlsMode)Mathf.Clamp(savedMode, 0, 2);
			disableWhenControllerConnected = PlayerPrefs.GetInt(KeyDisableWithController, DefaultDisableWhenControllerConnected ? 1 : 0) != 0;
			opacity = Mathf.Clamp(PlayerPrefs.GetFloat(OpacityKey, DefaultOpacity), MinOpacity, MaxOpacity);
			buttonScale = Mathf.Clamp(PlayerPrefs.GetFloat(ScaleKey, DefaultButtonScale), MinButtonScale, MaxButtonScale);
			cameraSensitivity = Mathf.Clamp(PlayerPrefs.GetFloat(SensitivityKey, DefaultCameraSensitivity), MinCameraSensitivity, MaxCameraSensitivity);
		}

		public static TouchControlsMode Mode
		{
			get
			{
				EnsureLoaded();
				return mode;
			}
			set
			{
				EnsureLoaded();
				int clamped = Mathf.Clamp((int)value, 0, 2);
				TouchControlsMode next = (TouchControlsMode)clamped;
				if (mode == next)
				{
					return;
				}
				mode = next;
				PlayerPrefs.SetInt(ModeKey, clamped);
				PlayerPrefs.Save();
				RaiseChanged();
			}
		}

		/// <summary>
		/// When true, the touch overlay is switched off while a physical
		/// controller is connected so accidental screen touches can never
		/// wake it. The "Touch Controls" settings modal exposes this as
		/// "OFF WITH CONTROLLER".
		/// </summary>
		public static bool DisableWhenControllerConnected
		{
			get
			{
				EnsureLoaded();
				return disableWhenControllerConnected;
			}
			set
			{
				EnsureLoaded();
				if (disableWhenControllerConnected == value)
				{
					return;
				}
				disableWhenControllerConnected = value;
				PlayerPrefs.SetInt(KeyDisableWithController, value ? 1 : 0);
				PlayerPrefs.Save();
				RaiseChanged();
			}
		}

		public static float Opacity
		{
			get
			{
				EnsureLoaded();
				return opacity;
			}
			set
			{
				EnsureLoaded();
				float next = Mathf.Clamp(value, MinOpacity, MaxOpacity);
				if (Mathf.Approximately(opacity, next))
				{
					return;
				}
				opacity = next;
				PlayerPrefs.SetFloat(OpacityKey, next);
				PlayerPrefs.Save();
				RaiseChanged();
			}
		}

		public static float ButtonScale
		{
			get
			{
				EnsureLoaded();
				return buttonScale;
			}
			set
			{
				EnsureLoaded();
				float next = Mathf.Clamp(value, MinButtonScale, MaxButtonScale);
				if (Mathf.Approximately(buttonScale, next))
				{
					return;
				}
				buttonScale = next;
				PlayerPrefs.SetFloat(ScaleKey, next);
				PlayerPrefs.Save();
				RaiseChanged();
			}
		}

		public static float CameraSensitivity
		{
			get
			{
				EnsureLoaded();
				return cameraSensitivity;
			}
			set
			{
				EnsureLoaded();
				float next = Mathf.Clamp(value, MinCameraSensitivity, MaxCameraSensitivity);
				if (Mathf.Approximately(cameraSensitivity, next))
				{
					return;
				}
				cameraSensitivity = next;
				PlayerPrefs.SetFloat(SensitivityKey, next);
				PlayerPrefs.Save();
				RaiseChanged();
			}
		}

		/// <summary>Restore every touch setting to its factory default.</summary>
		public static void ResetToDefaults()
		{
			EnsureLoaded();
			mode = DefaultMode;
			disableWhenControllerConnected = DefaultDisableWhenControllerConnected;
			opacity = DefaultOpacity;
			buttonScale = DefaultButtonScale;
			cameraSensitivity = DefaultCameraSensitivity;
			PlayerPrefs.SetInt(ModeKey, (int)DefaultMode);
			PlayerPrefs.SetInt(KeyDisableWithController, DefaultDisableWhenControllerConnected ? 1 : 0);
			PlayerPrefs.SetFloat(OpacityKey, DefaultOpacity);
			PlayerPrefs.SetFloat(ScaleKey, DefaultButtonScale);
			PlayerPrefs.SetFloat(SensitivityKey, DefaultCameraSensitivity);
			PlayerPrefs.Save();
			RaiseChanged();
		}

		private static void RaiseChanged()
		{
			Action handler = OnChanged;
			if (handler != null)
			{
				try
				{
					handler();
				}
				catch (Exception exception)
				{
					Debug.LogWarning("[Android][Touch] Settings change handler failed: " + exception.Message);
				}
			}
		}
	}
}
