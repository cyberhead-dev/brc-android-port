using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace Reptile.AndroidPort
{
	/// <summary>
	/// In-game "Touch Controls", "Restore Saves" and "Back Up Saves" rows for
	/// the Android options menu.
	///
	/// <para>Rather than editing the <c>user_interface</c> AssetBundle's
	/// <c>OptionsMenu.prefab</c>, this component clones the existing Game-tab
	/// reset button three times and places the rows in the empty vertical gap
	/// the desktop-only Frame Rate row leaves on Android (container y
	/// 0.242-0.522). The clones keep the game's native font, background,
	/// selection and delayed click behaviour; navigation is rewired to
	/// language -> touch -> restore -> backup -> apply-language.</para>
	///
	/// <para>APK-only: no prefab/bundle rebuild is required. "Touch Controls"
	/// opens the procedural modal owned by <see cref="AndroidTouchOptionsUi"/>.
	/// The actual save file work happens in <c>red.cyberhead.brc.BrcSaveBackup</c>
	/// through the SAF document picker (single <c>brc-saves-*.zip</c>; zero
	/// storage permissions).</para>
	/// </summary>
	public sealed class AndroidSaveBackupUi : MonoBehaviour
	{
		private const string TouchDefaultText = "Touch Controls";
		private const string BackupDefaultText = "Back Up Saves";
		private const string RestoreDefaultText = "Restore Saves";
		private const string TouchButtonName = "AndroidTouchControlsButton";
		private const string BackupButtonName = "AndroidSaveBackupButton";
		private const string RestoreButtonName = "AndroidSaveRestoreButton";

		private static AndroidSaveBackupUi s_instance;

		private OptionsMenu optionsMenu;
		private TextMeshProMenuButton touchButton;
		private TextMeshProMenuButton backupButton;
		private TextMeshProMenuButton restoreButton;

		private TextMeshProMenuButton activeButton;
		private string activeDefaultText;
		private bool operationActive;
		private bool injected;
		private float nextSearchTime;
		private float nextPollTime;
		private float statusResetTime;
		private SaveBackupState lastState = SaveBackupState.Idle;

		/// <summary>
		/// Creates the persistent installer once. Safe to call repeatedly; a
		/// no-op outside the Android player.
		/// </summary>
		public static void Install()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (s_instance != null)
			{
				return;
			}
			GameObject host = new GameObject("BRC Android Save Backup UI");
			DontDestroyOnLoad(host);
			s_instance = host.AddComponent<AndroidSaveBackupUi>();
#endif
		}

		private void Awake()
		{
			if (s_instance == null)
			{
				s_instance = this;
			}
		}

		private void Update()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			if (!injected)
			{
				if (Time.unscaledTime >= nextSearchTime)
				{
					// TOUCH-3: the rows live inside the options menu, so the inject
					// scan only runs while a native menu is open — and at 10 Hz in
					// that window so the rows exist by the time the user looks,
					// instead of paying a scene-wide FindObjectOfType every 0.5 s
					// during all gameplay.
					bool menuOpen = AndroidTouchOverlay.IsGameMenuOpen();
					nextSearchTime = Time.unscaledTime + (menuOpen ? 0.1f : 0.5f);
					if (menuOpen)
					{
						TryInject();
					}
				}
				return;
			}

			if ((operationActive || lastState != SaveBackupState.Idle)
				&& Time.unscaledTime >= nextPollTime)
			{
				nextPollTime = Time.unscaledTime + 0.2f;
				PollOperationState();
			}

			if (activeButton != null && statusResetTime > 0f
				&& Time.unscaledTime >= statusResetTime)
			{
				ResetActiveButton();
			}
#endif
		}

		private void TryInject()
		{
#if UNITY_ANDROID && !UNITY_EDITOR
			// TOUCH-3: the two rows only exist inside the options menu, so the
			// FindObjectOfType<OptionsMenu>(true) + deep-child scan below is pure
			// waste while no native menu is open (i.e. during all gameplay).
			if (!AndroidTouchOverlay.IsGameMenuOpen())
			{
				return;
			}
#endif
			if (optionsMenu == null)
			{
				try
				{
					optionsMenu = Object.FindObjectOfType<OptionsMenu>(true);
				}
				catch (System.Exception)
				{
					optionsMenu = null;
				}
			}
			if (optionsMenu == null)
			{
				return;
			}

			OptionsMenuGameTab gameTab = optionsMenu.GetComponentInChildren<OptionsMenuGameTab>(true);
			if (gameTab == null)
			{
				return;
			}

			Transform settingsContainer = FindDeepChild(gameTab.transform, "GameTabSettingsContainer");
			if (settingsContainer == null || !settingsContainer.gameObject.activeInHierarchy)
			{
				return;
			}
			if (FindDeepChild(settingsContainer, BackupButtonName) != null)
			{
				injected = true;
				return;
			}

			Transform template = FindDeepChild(settingsContainer, "GameTabSettingsResetToDefaultMenuButton");
			if (template == null)
			{
				return;
			}
			RectTransform templateRect = template as RectTransform;
			if (templateRect == null)
			{
				return;
			}

			TextMeshProMenuButton touch = CreateRow(settingsContainer, template.gameObject,
				templateRect, TouchButtonName, 0.4287f, 0.5220f, TouchDefaultText, OnTouchControlsClicked);
			TextMeshProMenuButton restore = CreateRow(settingsContainer, template.gameObject,
				templateRect, RestoreButtonName, 0.3353f, 0.4287f, RestoreDefaultText, OnRestoreClicked);
			TextMeshProMenuButton backup = CreateRow(settingsContainer, template.gameObject,
				templateRect, BackupButtonName, 0.2420f, 0.3353f, BackupDefaultText, OnBackupClicked);
			if (touch == null || restore == null || backup == null)
			{
				return;
			}

			touchButton = touch;
			restoreButton = restore;
			backupButton = backup;
			RewireNavigation(settingsContainer, touch, restore, backup);
			injected = true;
			Debug.Log("[Android] Game-tab rows installed (Touch Controls, Restore Saves, Back Up Saves).");
		}

		private static TextMeshProMenuButton CreateRow(Transform parent, GameObject template,
			RectTransform templateRect, string name, float yMin, float yMax,
			string label, UnityAction onClick)
		{
			GameObject clone = Object.Instantiate(template, parent);
			clone.name = name;
			clone.SetActive(true);

			RectTransform rect = clone.GetComponent<RectTransform>();
			if (rect != null)
			{
				rect.anchorMin = new Vector2(templateRect.anchorMin.x, yMin);
				rect.anchorMax = new Vector2(templateRect.anchorMax.x, yMax);
				rect.offsetMin = new Vector2(templateRect.offsetMin.x, 0f);
				rect.offsetMax = new Vector2(templateRect.offsetMax.x, 0f);
				rect.localRotation = Quaternion.identity;
				rect.localScale = Vector3.one;
			}

			TextMeshProMenuButton button = clone.GetComponent<TextMeshProMenuButton>();
			if (button == null)
			{
				Object.Destroy(clone);
				return null;
			}

			// The reset-row template ships useDelayedButtonClick = 0, so
			// TextMeshProMenuButton.Awake did NOT install ShowButtonPress.
			// Enable the delayed click FIRST, then install ShowButtonPress and
			// our action. RemoveAllListeners() also removes the cloned
			// ResetToDefaults persistent call.
			button.useDelayedButtonClick = true;
			button.buttonPressTime = 0.3f;
			button.onClick.RemoveAllListeners();
			button.onClick.AddListener(button.ShowButtonPress);
			button.onDelayedButtonClick.RemoveAllListeners();
			button.onDelayedButtonClick.AddListener(onClick);
			button.extendLastCharacter = false;
			button.useAnimatedExtensions = false;
			button.useBlinkingTextOnPress = false;
			button.SetText(label);

			// The cloned reset row carries localization add-ons keyed to the
			// game's language tables. Disable them so our literal labels are not
			// overwritten when the user changes language.
			TMProLocalizationAddOn[] localizers =
				clone.GetComponentsInChildren<TMProLocalizationAddOn>(true);
			for (int i = 0; i < localizers.Length; i++)
			{
				if (localizers[i] != null)
				{
					localizers[i].enabled = false;
				}
			}
			return button;
		}

		private static void RewireNavigation(Transform settingsContainer,
			TextMeshProMenuButton touch, TextMeshProMenuButton restore, TextMeshProMenuButton backup)
		{
			Transform languageRow = FindDeepChild(settingsContainer, "GameTabSettingsLanguageContainer");
			Transform applyRow = FindDeepChild(settingsContainer, "GameTabApplyLanguageButton");
			Selectable language = languageRow != null
				? languageRow.GetComponentInChildren<Selectable>(true)
				: null;
			Selectable apply = applyRow != null
				? applyRow.GetComponentInChildren<Selectable>(true)
				: null;

			SetNavigation(touch, language, restore);
			SetNavigation(restore, touch, backup);
			SetNavigation(backup, restore, apply);
			if (language != null)
			{
				SetNavigationDown(language, touch);
			}
			if (apply != null)
			{
				SetNavigationUp(apply, backup);
			}
		}

		private static void SetNavigation(Selectable selectable, Selectable up, Selectable down)
		{
			if (selectable == null)
			{
				return;
			}
			Navigation navigation = selectable.navigation;
			navigation.mode = Navigation.Mode.Explicit;
			if (up != null)
			{
				navigation.selectOnUp = up;
			}
			if (down != null)
			{
				navigation.selectOnDown = down;
			}
			navigation.selectOnLeft = null;
			navigation.selectOnRight = null;
			selectable.navigation = navigation;
		}

		private static void SetNavigationUp(Selectable selectable, Selectable up)
		{
			if (selectable == null)
			{
				return;
			}
			Navigation navigation = selectable.navigation;
			navigation.mode = Navigation.Mode.Explicit;
			navigation.selectOnUp = up;
			selectable.navigation = navigation;
		}

		private static void SetNavigationDown(Selectable selectable, Selectable down)
		{
			if (selectable == null)
			{
				return;
			}
			Navigation navigation = selectable.navigation;
			navigation.mode = Navigation.Mode.Explicit;
			navigation.selectOnDown = down;
			selectable.navigation = navigation;
		}

		private void OnTouchControlsClicked()
		{
#if UNITY_ANDROID
			AndroidTouchOptionsUi.OpenModalFromMenu();
#endif
		}

		private void OnBackupClicked()
		{
			if (operationActive)
			{
				return;
			}
			if (!AndroidSaveBackup.LaunchExport())
			{
				ShowTransientStatus(backupButton, BackupDefaultText, "Backup unavailable");
				return;
			}
			operationActive = true;
			activeButton = backupButton;
			activeDefaultText = BackupDefaultText;
			lastState = SaveBackupState.Picking;
			statusResetTime = 0f;
			backupButton.SetText("Waiting for location...");
		}

		private void OnRestoreClicked()
		{
			if (operationActive)
			{
				return;
			}
			if (!AndroidSaveBackup.LaunchImport())
			{
				ShowTransientStatus(restoreButton, RestoreDefaultText, "Restore unavailable");
				return;
			}
			operationActive = true;
			activeButton = restoreButton;
			activeDefaultText = RestoreDefaultText;
			lastState = SaveBackupState.Picking;
			statusResetTime = 0f;
			restoreButton.SetText("Waiting for zip...");
		}

		private void PollOperationState()
		{
			SaveBackupSnapshot snapshot = AndroidSaveBackup.PollStatus();
			if (snapshot.State == lastState)
			{
				return;
			}
			lastState = snapshot.State;

			switch (snapshot.State)
			{
				case SaveBackupState.Picking:
					if (activeButton != null)
					{
						activeButton.SetText("Waiting for picker...");
					}
					break;

				case SaveBackupState.Working:
					if (activeButton != null)
					{
						activeButton.SetText(activeButton == restoreButton
							? "Restoring saves..."
							: "Backing up saves...");
					}
					break;

				case SaveBackupState.Done:
					operationActive = false;
					Debug.Log("[Android][SaveBackup] " + snapshot.StatusMessage);
					if (activeButton != null)
					{
						activeButton.SetText(activeButton == restoreButton
							? "Restored - restarting..."
							: "Backup complete");
						statusResetTime = Time.unscaledTime + 8f;
					}
					if (activeButton == restoreButton)
					{
						// The restored files are synced; restart before the game's
						// pause/quit autosave can overwrite them with the old
						// in-memory progress.
						AndroidSaveBackup.RestartApplication();
					}
					AndroidSaveBackup.ResetState();
					lastState = SaveBackupState.Idle;
					break;

				case SaveBackupState.Error:
					operationActive = false;
					Debug.LogWarning("[Android][SaveBackup] " + snapshot.StatusMessage);
					if (activeButton != null)
					{
						activeButton.SetText("Failed - check logcat");
						statusResetTime = Time.unscaledTime + 6f;
					}
					AndroidSaveBackup.ResetState();
					lastState = SaveBackupState.Idle;
					break;

				case SaveBackupState.Cancelled:
					operationActive = false;
					Debug.Log("[Android][SaveBackup] " + snapshot.StatusMessage);
					if (activeButton != null)
					{
						activeButton.SetText(activeDefaultText);
					}
					activeButton = null;
					statusResetTime = 0f;
					AndroidSaveBackup.ResetState();
					lastState = SaveBackupState.Idle;
					break;
			}
		}

		private void ShowTransientStatus(TextMeshProMenuButton button, string defaultText,
			string status)
		{
			if (button == null)
			{
				return;
			}
			button.SetText(status);
			activeButton = button;
			activeDefaultText = defaultText;
			statusResetTime = Time.unscaledTime + 4f;
		}

		private void ResetActiveButton()
		{
			if (activeButton != null)
			{
				activeButton.SetText(activeDefaultText);
			}
			activeButton = null;
			statusResetTime = 0f;
		}

		private static Transform FindDeepChild(Transform parent, string name)
		{
			if (parent == null)
			{
				return null;
			}
			if (parent.name == name)
			{
				return parent;
			}
			for (int i = 0; i < parent.childCount; i++)
			{
				Transform found = FindDeepChild(parent.GetChild(i), name);
				if (found != null)
				{
					return found;
				}
			}
			return null;
		}
	}
}
