#if UNITY_ANDROID
using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// APK-only Touch Settings modal for the Android touch overlay.
	///
	/// The native-styled "Touch Controls" row lives on the Game tab alongside
	/// the Save Backup / Restore rows owned by <see cref="AndroidSaveBackupUi"/>.
	/// Clicking it calls <see cref="OpenModalFromMenu"/> to open a procedural
	/// Touch Settings modal (Touch Overlay, With Controller, Button Opacity,
	/// Button Size, Look Sensitivity, Reset to Defaults, Done) that works with
	/// direct finger taps and with gamepad / Back navigation.
	/// </summary>
	[DefaultExecutionOrder(-90)]
	public sealed class AndroidTouchOptionsUi : MonoBehaviour
	{
		private const int ModalSortingOrder = 30000;
		private const int RowCount = 7;
		private const float AxisPressThreshold = 0.55f;
		private const float AxisReleaseThreshold = 0.25f;
		private const float NavYInitialDelay = 0.36f;
		private const float NavYRepeatInterval = 0.16f;
		private const float NavXInitialDelay = 0.42f;
		private const float NavXRepeatInterval = 0.14f;

		private static AndroidTouchOptionsUi s_instance;

		/// <summary>True while the Touch Settings modal is open; read by the touch overlay.</summary>
		public static bool IsModalOpen { get; private set; }

		private static int consumedInputFrame = -1;

		/// <summary>
		/// True on a frame where the modal already consumed a gamepad edge
		/// (confirm / cancel) so the Options menu underneath ignores that same
		/// press after the modal closes.
		/// </summary>
		public static bool ConsumedInputThisFrame => Time.frameCount == consumedInputFrame;

		private bool modalBuilt;
		private GameObject modalCanvasRoot;
		private TextMeshProUGUI[] modalValueTexts;
		private TextMeshProUGUI modalHintText;
		private Image[] rowBackgrounds;
		private Image[] rowIndicators;
		private int selectedRow;
		private int navYHeldDir;
		private float navYNextRepeatTime;
		private int navXHeldDir;
		private float navXNextRepeatTime;
		private int modalOpenedFrame = -1;
		private bool navigationEventsCaptured;
		private bool storedNavigationEvents;
		private int navigationRestoreFrame = -1;

		private static readonly Color RowNormalColor = new Color(0.11f, 0.13f, 0.17f, 0.94f);
		private static readonly Color RowSelectedColor = new Color(0.28f, 0.36f, 0.48f, 1f);
		private static readonly Color HintTextColor = new Color(0.76f, 0.81f, 0.88f, 1f);

		public static void Install()
		{
			if (s_instance != null)
			{
				return;
			}
			GameObject host = new GameObject("BRC Android Touch Options UI");
			DontDestroyOnLoad(host);
			s_instance = host.AddComponent<AndroidTouchOptionsUi>();
		}

		/// <summary>
		/// Opens the Touch Controls settings modal from the Game tab row owned by
		/// AndroidSaveBackupUi. Safe to call even if Install() has not run yet.
		/// </summary>
		public static void OpenModalFromMenu()
		{
			if (s_instance == null)
			{
				Install();
			}
			if (s_instance != null)
			{
				s_instance.OpenModal();
			}
		}

		private void Awake()
		{
			if (s_instance == null)
			{
				s_instance = this;
			}
			AndroidTouchSettings.OnChanged += HandleSettingsChanged;
		}

		private void OnDestroy()
		{
			AndroidTouchSettings.OnChanged -= HandleSettingsChanged;
			RestoreNavigationEvents();
			if (IsModalOpen)
			{
				IsModalOpen = false;
			}
			if (s_instance == this)
			{
				s_instance = null;
			}
		}

		private void OnApplicationPause(bool pauseStatus)
		{
			if (pauseStatus && IsModalOpen)
			{
				CloseModal();
			}
		}

		private void Update()
		{
			if (IsModalOpen)
			{
				UpdateModalGamepad();
			}
			else if (navigationEventsCaptured && navigationRestoreFrame >= 0 && Time.frameCount >= navigationRestoreFrame)
			{
				navigationRestoreFrame = -1;
				RestoreNavigationEvents();
			}
		}

		private void HandleSettingsChanged()
		{
			if (modalBuilt)
			{
				RefreshModalValues();
			}
		}

		// ---------------------------------------------------------------
		// Modal lifecycle
		// ---------------------------------------------------------------

		private void OpenModal()
		{
			if (IsModalOpen)
			{
				return;
			}
			EnsureModalBuilt();
			if (modalCanvasRoot == null)
			{
				return;
			}
			IsModalOpen = true;
			selectedRow = 0;
			modalOpenedFrame = Time.frameCount;
			navYHeldDir = 0;
			navYNextRepeatTime = 0f;
			navXHeldDir = 0;
			navXNextRepeatTime = 0f;
			// If the stick/d-pad that opened the modal is still deflected, seed
			// the held state so the menu does not jump immediately.
			Core core = Core.Instance;
			GameInput input = core != null ? core.GameInput : null;
			if (input != null)
			{
				float y = input.GetAxis(TRInputId.menuY);
				if (Mathf.Abs(y) > AxisPressThreshold)
				{
					navYHeldDir = y > 0f ? -1 : 1;
					navYNextRepeatTime = float.PositiveInfinity;
				}
				float x = input.GetAxis(TRInputId.menuX);
				if (Mathf.Abs(x) > AxisPressThreshold)
				{
					navXHeldDir = x > 0f ? 1 : -1;
					navXNextRepeatTime = float.PositiveInfinity;
				}
			}
			RefreshModalValues();
			RefreshSelectedRow();
			modalCanvasRoot.SetActive(true);
			// Isolate the modal from the Options menu underneath: stop UGUI
			// navigation/submit/cancel events while our own raw GameInput poll
			// drives the rows (UIManager.PollForButtonPressed and
			// OptionsMenu.UpdateInput also early-out on IsModalOpen).
			EventSystem eventSystem = EventSystem.current;
			if (eventSystem != null)
			{
				if (!navigationEventsCaptured)
				{
					storedNavigationEvents = eventSystem.sendNavigationEvents;
				}
				navigationEventsCaptured = true;
				navigationRestoreFrame = -1;
				eventSystem.sendNavigationEvents = false;
			}
			AndroidTouchOverlay.SuspendForModal();
		}

		private void CloseModal()
		{
			if (!IsModalOpen)
			{
				return;
			}
			IsModalOpen = false;
			// Defer restoring UGUI navigation one frame so the press that closed
			// the modal (B/confirm) can never also Submit/Cancel the Options menu
			// underneath during the same EventSystem.Update.
			if (navigationEventsCaptured)
			{
				navigationRestoreFrame = Time.frameCount + 1;
			}
			if (modalCanvasRoot != null)
			{
				modalCanvasRoot.SetActive(false);
			}
		}

		private void RestoreNavigationEvents()
		{
			if (!navigationEventsCaptured)
			{
				return;
			}
			navigationEventsCaptured = false;
			EventSystem eventSystem = EventSystem.current;
			if (eventSystem != null)
			{
				eventSystem.sendNavigationEvents = storedNavigationEvents;
			}
		}

		private void UpdateModalGamepad()
		{
			Core core = Core.Instance;
			if (core == null)
			{
				return;
			}
			GameInput input = core.GameInput;
			if (input == null)
			{
				return;
			}
			if (Time.frameCount == modalOpenedFrame)
			{
				// Never let the confirm press that opened the modal also toggle
				// row 0 on the same frame.
				return;
			}
			if (input.GetButtonNew(TRInputId.menuCancel))
			{
				consumedInputFrame = Time.frameCount;
				CloseModal();
				return;
			}
			float now = Time.unscaledTime;

			// Vertical row navigation: edge-triggered, with a clean release
			// deadzone and a delayed repeat only while the axis stays held.
			float y = input.GetAxis(TRInputId.menuY);
			float absY = Mathf.Abs(y);
			if (absY < AxisReleaseThreshold)
			{
				navYHeldDir = 0;
				navYNextRepeatTime = 0f;
			}
			else if (absY > AxisPressThreshold)
			{
				int dir = y > 0f ? -1 : 1;
				if (dir != navYHeldDir)
				{
					consumedInputFrame = Time.frameCount;
					selectedRow = (selectedRow + dir + RowCount) % RowCount;
					RefreshSelectedRow();
					navYHeldDir = dir;
					navYNextRepeatTime = now + NavYInitialDelay;
				}
				else if (now >= navYNextRepeatTime)
				{
					consumedInputFrame = Time.frameCount;
					selectedRow = (selectedRow + dir + RowCount) % RowCount;
					RefreshSelectedRow();
					navYNextRepeatTime = now + NavYRepeatInterval;
				}
			}

			// Horizontal value adjustment on setting rows 0..4. Rows 0 (mode)
			// and 1 (controller toggle) are discrete switches: one step per
			// press+release, never auto-repeat.
			float x = input.GetAxis(TRInputId.menuX);
			float absX = Mathf.Abs(x);
			if (absX < AxisReleaseThreshold)
			{
				navXHeldDir = 0;
				navXNextRepeatTime = 0f;
			}
			else if (absX > AxisPressThreshold && selectedRow >= 0 && selectedRow <= 4)
			{
				int dir = x > 0f ? 1 : -1;
				bool isDiscrete = selectedRow == 0 || selectedRow == 1;
				if (dir != navXHeldDir)
				{
					consumedInputFrame = Time.frameCount;
					AdjustRow(selectedRow, dir);
					navXHeldDir = dir;
					navXNextRepeatTime = isDiscrete ? float.PositiveInfinity : (now + NavXInitialDelay);
				}
				else if (!isDiscrete && now >= navXNextRepeatTime)
				{
					consumedInputFrame = Time.frameCount;
					AdjustRow(selectedRow, dir);
					navXNextRepeatTime = now + NavXRepeatInterval;
				}
			}

			if (input.GetButtonNew(TRInputId.menuConfirm))
			{
				consumedInputFrame = Time.frameCount;
				if (selectedRow == 5)
				{
					AndroidTouchSettings.ResetToDefaults();
				}
				else if (selectedRow == 6)
				{
					CloseModal();
				}
				else if (selectedRow >= 0 && selectedRow <= 4)
				{
					AdjustRow(selectedRow, 1);
				}
			}
		}

		private void AdjustRow(int row, int direction)
		{
			switch (row)
			{
				case 0:
					CycleMode(direction);
					break;
				case 1:
					AndroidTouchSettings.DisableWhenControllerConnected = !AndroidTouchSettings.DisableWhenControllerConnected;
					break;
				case 2:
					AndroidTouchSettings.Opacity = Mathf.Clamp(
						AndroidTouchSettings.Opacity + direction * 0.05f,
						AndroidTouchSettings.MinOpacity, AndroidTouchSettings.MaxOpacity);
					break;
				case 3:
					AndroidTouchSettings.ButtonScale = Mathf.Clamp(
						AndroidTouchSettings.ButtonScale + direction * 0.05f,
						AndroidTouchSettings.MinButtonScale, AndroidTouchSettings.MaxButtonScale);
					break;
				case 4:
					AndroidTouchSettings.CameraSensitivity = Mathf.Clamp(
						AndroidTouchSettings.CameraSensitivity + direction * 0.1f,
						AndroidTouchSettings.MinCameraSensitivity, AndroidTouchSettings.MaxCameraSensitivity);
					break;
			}
		}

		private static void CycleMode(int direction)
		{
			int current = (int)AndroidTouchSettings.Mode;
			int next = (current + direction + 3) % 3;
			AndroidTouchSettings.Mode = (TouchControlsMode)next;
		}

		private void RefreshSelectedRow()
		{
			if (rowBackgrounds != null)
			{
				for (int i = 0; i < rowBackgrounds.Length; i++)
				{
					if (rowBackgrounds[i] != null)
					{
						rowBackgrounds[i].color = i == selectedRow ? RowSelectedColor : RowNormalColor;
					}
					if (rowIndicators != null && i < rowIndicators.Length && rowIndicators[i] != null)
					{
						rowIndicators[i].enabled = i == selectedRow;
					}
				}
			}
			RefreshModalHint();
		}

		private void RefreshModalValues()
		{
			if (modalValueTexts == null)
			{
				return;
			}
			TouchControlsMode mode = AndroidTouchSettings.Mode;
			string modeLabel = mode == TouchControlsMode.Auto ? "AUTO"
				: mode == TouchControlsMode.AlwaysOn ? "ALWAYS ON" : "OFF";
			if (modalValueTexts[0] != null)
			{
				modalValueTexts[0].text = modeLabel;
			}
			if (modalValueTexts[1] != null)
			{
				modalValueTexts[1].text = AndroidTouchSettings.DisableWhenControllerConnected
					? "DISABLE TOUCH" : "ALLOW TOUCH";
			}
			if (modalValueTexts[2] != null)
			{
				modalValueTexts[2].text = Mathf.RoundToInt(AndroidTouchSettings.Opacity * 100f) + "%";
			}
			if (modalValueTexts[3] != null)
			{
				modalValueTexts[3].text = Mathf.RoundToInt(AndroidTouchSettings.ButtonScale * 100f) + "%";
			}
			if (modalValueTexts[4] != null)
			{
				modalValueTexts[4].text = AndroidTouchSettings.CameraSensitivity.ToString("0.00") + "x";
			}
			RefreshModalHint();
		}

		private void RefreshModalHint()
		{
			if (modalHintText == null)
			{
				return;
			}
			string hint;
			switch (selectedRow)
			{
				case 0:
				{
					TouchControlsMode mode = AndroidTouchSettings.Mode;
					if (mode == TouchControlsMode.Auto)
					{
						hint = "Shows touch controls on tap; hides on controller input.";
					}
					else if (mode == TouchControlsMode.AlwaysOn)
					{
						hint = "Keeps on-screen touch controls visible at all times.";
					}
					else
					{
						hint = "Turns off on-screen touch controls completely.";
					}
					break;
				}
				case 1:
					hint = AndroidTouchSettings.DisableWhenControllerConnected
						? "Blocks accidental screen touches while a controller is connected."
						: "Allows screen taps to wake touch controls with a controller.";
					break;
				case 2:
					hint = "Adjusts transparency of on-screen touch controls.";
					break;
				case 3:
					hint = "Adjusts size of the touch stick and action buttons.";
					break;
				case 4:
					hint = "Adjusts camera rotation speed when dragging on screen.";
					break;
				case 5:
					hint = "Restores all touch control settings to default values.";
					break;
				default:
					hint = "Saves changes and closes this menu.";
					break;
			}
			modalHintText.text = hint;
		}

		// ---------------------------------------------------------------
		// Modal construction
		// ---------------------------------------------------------------

		private void EnsureModalBuilt()
		{
			if (modalBuilt)
			{
				return;
			}
			modalBuilt = true;
			modalValueTexts = new TextMeshProUGUI[5];
			rowBackgrounds = new Image[RowCount];
			rowIndicators = new Image[RowCount];

			GameObject canvasGo = new GameObject("BRC Touch Settings Canvas", typeof(RectTransform));
			canvasGo.layer = 5;
			canvasGo.SetActive(false);
			canvasGo.transform.SetParent(transform, false);
			Canvas canvas = canvasGo.AddComponent<Canvas>();
			canvas.renderMode = RenderMode.ScreenSpaceOverlay;
			canvas.sortingOrder = ModalSortingOrder;
			canvas.pixelPerfect = false;
			CanvasScaler scaler = canvasGo.AddComponent<CanvasScaler>();
			scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
			scaler.referenceResolution = new Vector2(1920f, 1080f);
			scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
			scaler.matchWidthOrHeight = 0.5f;
			canvasGo.AddComponent<GraphicRaycaster>();
			AndroidSafeArea.AttachTo(canvasGo);

			GameObject rootGo = new GameObject("ModalRoot", typeof(RectTransform));
			rootGo.layer = 5;
			RectTransform root = rootGo.GetComponent<RectTransform>();
			root.SetParent(canvasGo.transform, false);
			root.anchorMin = Vector2.zero;
			root.anchorMax = Vector2.one;
			root.offsetMin = Vector2.zero;
			root.offsetMax = Vector2.zero;

			GameObject dimGo = new GameObject("Dim", typeof(RectTransform));
			dimGo.layer = 5;
			RectTransform dimRect = dimGo.GetComponent<RectTransform>();
			dimRect.SetParent(root, false);
			dimRect.anchorMin = Vector2.zero;
			dimRect.anchorMax = Vector2.one;
			dimRect.offsetMin = Vector2.zero;
			dimRect.offsetMax = Vector2.zero;
			Image dim = dimGo.AddComponent<Image>();
			dim.color = new Color(0f, 0f, 0f, 0.62f);
			dim.raycastTarget = true;

			RectTransform panel = CreateRect("Panel", root, new Vector2(0.5f, 0.5f), new Vector2(0f, 0f),
				new Vector2(860f, 656f));
			Image border = panel.gameObject.AddComponent<Image>();
			border.sprite = AndroidTouchSprites.RoundedPill;
			border.type = Image.Type.Sliced;
			border.color = AndroidTouchSprites.AccentYellow;
			border.raycastTarget = true;

			GameObject panelFillGo = new GameObject("PanelFill", typeof(RectTransform));
			panelFillGo.layer = 5;
			RectTransform panelFillRect = panelFillGo.GetComponent<RectTransform>();
			panelFillRect.SetParent(panel, false);
			panelFillRect.anchorMin = Vector2.zero;
			panelFillRect.anchorMax = Vector2.one;
			panelFillRect.offsetMin = new Vector2(4f, 4f);
			panelFillRect.offsetMax = new Vector2(-4f, -4f);
			Image panelFill = panelFillGo.AddComponent<Image>();
			panelFill.sprite = AndroidTouchSprites.RoundedPill;
			panelFill.type = Image.Type.Sliced;
			panelFill.color = AndroidTouchSprites.PanelDark;
			panelFill.raycastTarget = false;

			TextMeshProUGUI title = CreateModalText(panel, "Title", "TOUCH CONTROLS", 36f,
				AndroidTouchSprites.AccentYellow, TextAlignmentOptions.Center);
			PlaceRect(title.rectTransform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
				new Vector2(0f, -44f), new Vector2(780f, 44f));
			title.fontStyle = FontStyles.Bold;

			modalHintText = CreateModalText(panel, "Hint", string.Empty, 19f,
				HintTextColor, TextAlignmentOptions.Center);
			PlaceRect(modalHintText.rectTransform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
				new Vector2(0f, -84f), new Vector2(780f, 30f));
			modalHintText.enableWordWrapping = false;

			string[] labels = { "TOUCH OVERLAY", "WITH CONTROLLER", "BUTTON OPACITY", "BUTTON SIZE", "LOOK SENSITIVITY" };
			for (int i = 0; i < 5; i++)
			{
				int rowIndex = i;
				RectTransform row = CreateRow(panel, i);
				TextMeshProUGUI labelText = CreateModalText(row, "Label", labels[i], 24f,
					AndroidTouchSprites.AccentWhite, TextAlignmentOptions.MidlineLeft);
				PlaceRect(labelText.rectTransform, new Vector2(0f, 0.5f), new Vector2(0f, 0.5f),
					new Vector2(28f, 0f), new Vector2(360f, 48f), new Vector2(0f, 0.5f));
				labelText.fontStyle = FontStyles.Bold;

				CreateModalButton(row, "Minus", "-", new Vector2(1f, 0.5f), new Vector2(-318f, 0f),
					new Vector2(52f, 44f), AndroidTouchSprites.CharcoalSoft, AndroidTouchSprites.AccentWhite,
					delegate
					{
						selectedRow = rowIndex;
						RefreshSelectedRow();
						AdjustRow(rowIndex, -1);
					}, 30f);
				modalValueTexts[i] = CreateModalText(row, "Value", string.Empty, 23f,
					AndroidTouchSprites.AccentYellow, TextAlignmentOptions.Center);
				PlaceRect(modalValueTexts[i].rectTransform, new Vector2(1f, 0.5f), new Vector2(1f, 0.5f),
					new Vector2(-182f, 0f), new Vector2(212f, 44f));
				modalValueTexts[i].fontStyle = FontStyles.Bold;
				CreateModalButton(row, "Plus", "+", new Vector2(1f, 0.5f), new Vector2(-46f, 0f),
					new Vector2(52f, 44f), AndroidTouchSprites.CharcoalSoft, AndroidTouchSprites.AccentYellow,
					delegate
					{
						selectedRow = rowIndex;
						RefreshSelectedRow();
						AdjustRow(rowIndex, 1);
					}, 30f);
			}

			RectTransform resetRow = CreateRow(panel, 5);
			CreateModalButton(resetRow, "ResetDefaults", "RESET TO DEFAULTS", new Vector2(0.5f, 0.5f),
				new Vector2(0f, 0f), new Vector2(460f, 44f), AndroidTouchSprites.CharcoalSoft,
				AndroidTouchSprites.AccentOrange, delegate
				{
					selectedRow = 5;
					RefreshSelectedRow();
					AndroidTouchSettings.ResetToDefaults();
				}, 24f);

			RectTransform doneRow = CreateRow(panel, 6);
			CreateModalButton(doneRow, "Done", "DONE", new Vector2(0.5f, 0.5f), new Vector2(0f, 0f),
				new Vector2(460f, 46f), AndroidTouchSprites.AccentGreen, new Color(0.04f, 0.06f, 0.03f, 1f),
				delegate
				{
					selectedRow = 6;
					RefreshSelectedRow();
					CloseModal();
				}, 26f);

			canvasGo.SetActive(false);
			modalCanvasRoot = canvasGo;
		}

		private RectTransform CreateRow(RectTransform panel, int index)
		{
			float y;
			float height;
			if (index <= 4)
			{
				y = -138f - index * 72f;
				height = 62f;
			}
			else if (index == 5)
			{
				y = -516f;
				height = 58f;
			}
			else
			{
				y = -588f;
				height = 60f;
			}
			RectTransform row = CreateRect("Row" + index, panel, new Vector2(0.5f, 1f),
				new Vector2(0f, y), new Vector2(780f, height));
			Image background = row.gameObject.AddComponent<Image>();
			background.sprite = AndroidTouchSprites.RoundedPill;
			background.type = Image.Type.Sliced;
			background.color = RowNormalColor;
			background.raycastTarget = false;
			rowBackgrounds[index] = background;

			// Thin 6 px left yellow bar that marks the selected row.
			RectTransform indicatorRect = CreateRect("SelectedIndicator", row, new Vector2(0f, 0.5f),
				new Vector2(8f, 0f), new Vector2(6f, height - 18f));
			PlaceRect(indicatorRect, new Vector2(0f, 0.5f), new Vector2(0f, 0.5f),
				new Vector2(8f, 0f), new Vector2(6f, height - 18f), new Vector2(0f, 0.5f));
			Image indicator = indicatorRect.gameObject.AddComponent<Image>();
			indicator.color = AndroidTouchSprites.AccentYellow;
			indicator.raycastTarget = false;
			indicator.enabled = false;
			rowIndicators[index] = indicator;
			return row;
		}

		private void CreateModalButton(RectTransform parent, string name, string label,
			Vector2 anchor, Vector2 anchoredPosition, Vector2 size, Color backgroundColor, Color labelColor,
			Action onClick, float fontSize)
		{
			RectTransform rect = CreateRect(name, parent, anchor, anchoredPosition, size);
			Image image = rect.gameObject.AddComponent<Image>();
			image.sprite = AndroidTouchSprites.RoundedPill;
			image.type = Image.Type.Sliced;
			image.color = backgroundColor;
			image.raycastTarget = true;
			TextMeshProUGUI text = CreateModalText(rect, "Label", label, fontSize, labelColor,
				TextAlignmentOptions.Center);
			PlaceRect(text.rectTransform, new Vector2(0f, 0f), new Vector2(1f, 1f), new Vector2(0f, 0f),
				new Vector2(-12f, -4f));
			text.fontStyle = FontStyles.Bold;
			// TOUCH-4: fixed size — TMP auto-sizing would re-run its iterative
			// GetPreferredValues fit on every layout pass for a 54x50 button.
			text.enableAutoSizing = false;
			ModalButton callback = rect.gameObject.AddComponent<ModalButton>();
			callback.onClick = onClick;
		}

		private static RectTransform CreateRect(string name, Transform parent, Vector2 anchor,
			Vector2 anchoredPosition, Vector2 size)
		{
			GameObject go = new GameObject(name, typeof(RectTransform));
			go.layer = 5;
			RectTransform rect = go.GetComponent<RectTransform>();
			rect.SetParent(parent, false);
			rect.anchorMin = anchor;
			rect.anchorMax = anchor;
			rect.pivot = new Vector2(0.5f, 0.5f);
			rect.anchoredPosition = anchoredPosition;
			rect.sizeDelta = size;
			rect.localScale = Vector3.one;
			return rect;
		}

		private static void PlaceRect(RectTransform rect, Vector2 anchorMin, Vector2 anchorMax,
			Vector2 anchoredPosition, Vector2 size)
		{
			PlaceRect(rect, anchorMin, anchorMax, anchoredPosition, size, new Vector2(0.5f, 0.5f));
		}

		private static void PlaceRect(RectTransform rect, Vector2 anchorMin, Vector2 anchorMax,
			Vector2 anchoredPosition, Vector2 size, Vector2 pivot)
		{
			rect.anchorMin = anchorMin;
			rect.anchorMax = anchorMax;
			rect.pivot = pivot;
			rect.anchoredPosition = anchoredPosition;
			rect.sizeDelta = size;
		}

		private static TextMeshProUGUI CreateModalText(Transform parent, string name, string text,
			float fontSize, Color color, TextAlignmentOptions alignment)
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
			TMP_FontAsset font = AndroidTouchOverlay.SharedFont;
			if (font == null)
			{
				font = TMP_Settings.defaultFontAsset;
			}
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
	}

	internal sealed class ModalButton : MonoBehaviour, IPointerDownHandler
	{
		public Action onClick;

		public void OnPointerDown(PointerEventData eventData)
		{
			Action handler = onClick;
			if (handler != null)
			{
				handler();
			}
		}
	}
}
#endif
