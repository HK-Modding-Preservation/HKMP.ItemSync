using System;
using System.Linq;
using GlobalEnums;
using HkmpItemSync.Client;
using HkmpItemSync.Teams;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Hkmp.Api.Client;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Collections.Generic;
using System.Collections;
using System.Runtime.InteropServices;
using HkmpItemSync.Shared;

namespace HkmpItemSync.UI
{
    public sealed partial class ItemSyncMenu : MonoBehaviour
    {
        private static Color TextColor => ItemSyncGlass.Ink;
        private static Color SectionHeaderColor => ItemSyncGlass.Accent;
        private static Color MutedTextColor => ItemSyncGlass.Subtle;
        private CanvasScaler _scaler;
        private const float MinimumWidth = 320f;
        private const float DockMargin = 52f;
        private float _dockSpace;
        private bool _dockRight;
        private float _loadingUntil;
        private bool _restoreInput;
        private float _statusUntil;
        private string _lastResult;
        private bool _editing;
        private int _escapeHandledFrame = -1;
        private RectTransform _focusLine;
        private static Font _headerFont;
        private static Font _bodyFont;

        private Canvas _canvas;
        private RectTransform _canvasRect;
        private RectTransform _pausePanel;
        private RectTransform _pauseContent;
        private Button _tongueButton;
        private Text _tongueText;
        private Text _loadStatus;
        private GameObject _saveTransition;
        private float _transitionStarted = -1f;
        private CanvasGroup _pauseGroup;
        private ScrollRect _scrollView;
        private Button _closeButton;
        private GameObject _lastSelectedControl;
        private bool _focusOnOpen;
        private Text _statusText;
        private bool _pauseVisible;
        private enum Page { Home, Rooms, Details, Create, Settings, Teams, Presets, Saves, Activity }

        private Page _page;
        private string _visibleRoomId;
        private Button _backButton;
        private Text _pageTitle;
        private bool _resetScroll;
        private string _roomPassword = string.Empty;
        private UIState _currentUiState;
        private bool _hostWindowVisible;
        private bool _panelOpen;
        private string _pendingStatusMessage = string.Empty;
        private RoomSettingsDto _createSettings = new RoomSettingsDto();
        private SyncClient _client;
        private bool _dirty = true;
        private bool _checkPage;
        private string _renderedPage;
        private RectTransform _notice;
        private RectTransform _anchorProxy;
        private RectTransform _anchor;
        private object _hkmpSettingsGroup;
        private float _panelWidth = 420f;
        private float _panelHeight = 620f;
        private Vector2 _lastCanvasSize;
        private float _nextAnchorRefreshTime;
        private string _joinCode = string.Empty;
        private string _selectedRoomCode = string.Empty;
        private string _presetName = "ItemSync.json";
        private RoomSettingsPresetService _presetService;
        private string _createName = string.Empty;
        private string _createCode = string.Empty;
        private float _nextTeamDisplayCheck;

        [StructLayout(LayoutKind.Sequential)]
        private struct OpenFileName
        {
            public int StructSize;
            public IntPtr Owner;
            public IntPtr Instance;
            public IntPtr Filter;
            public IntPtr CustomFilter;
            public int MaxCustomFilter;
            public int FilterIndex;
            public IntPtr File;
            public int MaxFile;
            public IntPtr FileTitle;
            public int MaxFileTitle;
            public IntPtr InitialDirectory;
            public IntPtr Title;
            public int Flags;
            public short FileOffset;
            public short FileExtension;
            public IntPtr DefaultExtension;
            public IntPtr CustomData;
            public IntPtr Hook;
            public IntPtr TemplateName;
            public IntPtr Reserved;
            public int ReservedValue;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetOpenFileNameW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetOpenFileName(ref OpenFileName fileName);

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetSaveFileNameW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSaveFileName(ref OpenFileName fileName);

        [DllImport("user32.dll", EntryPoint = "GetActiveWindow")]
        private static extern IntPtr GetActiveWindow();

        [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("comdlg32.dll", EntryPoint = "CommDlgExtendedError")]
        private static extern uint GetCommonDialogExtendedError();

        private bool TryChooseFile(string filter, string title, string requiredExtension, out string selectedPath, string saveAs = null)
        {
            selectedPath = string.Empty;
            IntPtr filterPointer = IntPtr.Zero;
            IntPtr titlePointer = IntPtr.Zero;
            IntPtr filePointer = IntPtr.Zero;
            IntPtr extensionPointer = IntPtr.Zero;
            try
            {
                const int fileCapacity = 4096;
                filterPointer = Marshal.StringToHGlobalUni(filter);
                titlePointer = Marshal.StringToHGlobalUni(title);
                filePointer = Marshal.AllocHGlobal(fileCapacity * sizeof(char));
                Marshal.Copy(new byte[fileCapacity * sizeof(char)], 0, filePointer, fileCapacity * sizeof(char));
                if (saveAs != null)
                {
                    extensionPointer = Marshal.StringToHGlobalUni(requiredExtension.TrimStart('.'));
                    Marshal.Copy(saveAs.ToCharArray(), 0, filePointer, Math.Min(saveAs.Length, fileCapacity - 1));
                }

                var owner = GetForegroundWindow();
                if (owner == IntPtr.Zero) owner = GetActiveWindow();
                var dialog = new OpenFileName
                {
                    StructSize = Marshal.SizeOf(typeof(OpenFileName)),
                    Owner = owner,
                    Filter = filterPointer,
                    FilterIndex = 1,
                    File = filePointer,
                    MaxFile = fileCapacity,
                    DefaultExtension = extensionPointer,
                    Title = titlePointer,
                    Flags = 0x00000800 | 0x00000008 | 0x00080000 | (saveAs == null ? 0x00001000 : 0x00000002)
                };
                if (!(saveAs == null ? GetOpenFileName(ref dialog) : GetSaveFileName(ref dialog)))
                {
                    var dialogError = GetCommonDialogExtendedError();
                    if (dialogError != 0) SetStatus("Could not open the file picker (0x" + dialogError.ToString("X8") + ").");
                    return false;
                }

                var path = Marshal.PtrToStringUni(filePointer);
                if (string.IsNullOrWhiteSpace(path) ||
                    !string.Equals(System.IO.Path.GetExtension(path), requiredExtension, StringComparison.OrdinalIgnoreCase) ||
                    saveAs == null && !System.IO.File.Exists(path))
                {
                    SetStatus("Choose a " + requiredExtension + " file.");
                    return false;
                }
                selectedPath = path;
                return true;
            }
            catch (Exception exception)
            {
                SetStatus("The Windows file dialog could not be opened: " + exception.GetBaseException().Message);
                return false;
            }
            finally
            {
                if (filterPointer != IntPtr.Zero) Marshal.FreeHGlobal(filterPointer);
                if (titlePointer != IntPtr.Zero) Marshal.FreeHGlobal(titlePointer);
                if (filePointer != IntPtr.Zero) Marshal.FreeHGlobal(filePointer);
                if (extensionPointer != IntPtr.Zero) Marshal.FreeHGlobal(extensionPointer);
            }
        }

        private bool TryChooseHostSaveFile(out string selectedPath)
        {
            return TryChooseFile("Hollow Knight save files (*.dat)\0*.dat\0\0",
                "Select Hollow Knight save (.dat)", ".dat", out selectedPath);
        }

        private bool TryChoosePresetFile(out string selectedPath)
        {
            return TryChooseFile("ItemSync room presets (*.json)\0*.json\0\0",
                "Select ItemSync room preset", ".json", out selectedPath);
        }

        private void SelectHostSaveFile()
        {
            if (_client != null && TryChooseHostSaveFile(out var path) && !_client.PublishHostSaveFromFile(path))
                SetStatus(_client.LastResult);
        }

        private void Awake()
        {
            _presetService = new RoomSettingsPresetService(Application.persistentDataPath);
            CreateCanvas();
            On.UIManager.SetState += OnUiSetState;
            On.GameManager.LoadGameFromUI += OnLoadGameFromUi;
            On.GameManager.StartNewGame += OnStartNewGame;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged += OnSceneChanged;
            SyncClient.InstanceChanged += OnClientInstanceChanged;
            OnClientInstanceChanged(SyncClient.Instance);
            UpdateSceneVisibility();
        }

        private void OnDestroy()
        {
            On.GameManager.StartNewGame -= OnStartNewGame;
            On.GameManager.LoadGameFromUI -= OnLoadGameFromUi;
            On.UIManager.SetState -= OnUiSetState;
            UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= OnSceneChanged;
            SyncClient.InstanceChanged -= OnClientInstanceChanged;
            ReleaseMenuFocus();
            ItemSyncGlass.Release();
            if (_client != null)
            {
                _client.StateChanged -= OnClientStateChanged;
                _client.RoomDirectoryUpdated -= OnRoomDirectoryUpdated;
            }
        }

        private void Update()
        {
            if (_client != null) _client.TickSaveTransfers();
            var changing = _client?.IsChangingSharedSave == true && !_client.SharedSaveNeedsRetry;
            if (!changing) _transitionStarted = -1f;
            else if (_transitionStarted < 0f) _transitionStarted = Time.unscaledTime;
            var cover = changing && Time.unscaledTime - _transitionStarted < 35f;
            if (_saveTransition.activeSelf != cover)
            {
                if (cover) _saveTransition.transform.SetAsLastSibling();
                _saveTransition.SetActive(cover);
            }
            if (_statusUntil > 0f && Time.unscaledTime >= _statusUntil)
            {
                _statusUntil = 0f;
                _loadStatus.text = string.Empty;
                _pendingStatusMessage = string.Empty;
                UpdateNotice();
            }
            RefreshHostWindowAnchor(false);
            RefreshPanelDimensions();
            var showStatus = !_panelOpen && !LoadingFromTitle && SaveProfileService.IsOnTitleScene &&
                !string.IsNullOrWhiteSpace(_loadStatus.text) && _statusUntil > 0f;
            if (_loadStatus.gameObject.activeSelf != showStatus) _loadStatus.gameObject.SetActive(showStatus);
            _canvas.sortingOrder = cover ? 32000 : _panelOpen ? 4300 : showStatus ? 4500 : 420;

            var contextVisible = IsHostWindowContextVisible();
            if (!contextVisible || !_panelOpen) return;

            if ((_page == Page.Teams || _page == Page.Details || _page == Page.Home && InRoom) &&
                Time.unscaledTime >= _nextTeamDisplayCheck)
            {
                _nextTeamDisplayCheck = Time.unscaledTime + 0.5f;
                _checkPage = true;
            }

            var eventSystem = EventSystem.current;
            var selected = eventSystem == null ? null : eventSystem.currentSelectedGameObject;
            var editor = selected == null ? null : selected.GetComponent<InputField>();
            if ((_dirty || _checkPage) &&
                (_resetScroll || editor == null || !editor.isFocused || !editor.transform.IsChildOf(_pauseContent)))
            {
                _checkPage = false;
                var state = VisiblePageState();
                if (_dirty || state != _renderedPage)
                {
                    _dirty = false;
                    _renderedPage = state;
                    RebuildPauseContent();
                }
            }
            UpdateKeyboardNavigation(eventSystem);
        }

        private void CreateLoadStatus(Transform root)
        {
            var statusObject = CreateRect("ItemSyncLoadStatus", root);
            var statusRect = statusObject.GetComponent<RectTransform>();
            statusRect.anchorMin = statusRect.anchorMax = new Vector2(0.5f, 1f);
            statusRect.pivot = new Vector2(0.5f, 1f);
            statusRect.sizeDelta = new Vector2(720f, 58f);
            statusRect.anchoredPosition = new Vector2(0f, -132f);
            _loadStatus = statusObject.AddComponent<Text>();
            _loadStatus.font = ResolveUiFont(false);
            _loadStatus.fontSize = 17;
            _loadStatus.supportRichText = false;
            _loadStatus.alignment = TextAnchor.MiddleCenter;
            _loadStatus.color = Color.white;
            _loadStatus.horizontalOverflow = HorizontalWrapMode.Wrap;
            _loadStatus.verticalOverflow = VerticalWrapMode.Truncate;
            _loadStatus.resizeTextForBestFit = true;
            _loadStatus.resizeTextMinSize = 14;
            _loadStatus.resizeTextMaxSize = 17;
            _loadStatus.raycastTarget = false;
            AddHkmpTextOutline(_loadStatus);

            statusObject.SetActive(false);
        }

        private void CreateSaveTransition(Transform root)
        {
            _saveTransition = CreateRect("ItemSyncSaveTransition", root);
            var rect = _saveTransition.GetComponent<RectTransform>();
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = rect.offsetMax = Vector2.zero;
            _saveTransition.AddComponent<Image>().color = Color.black;
            var label = CreateRect("Loading", rect).AddComponent<Text>();
            label.rectTransform.sizeDelta = new Vector2(480f, 60f);
            label.font = ResolveUiFont(false);
            label.fontSize = 20;
            label.alignment = TextAnchor.MiddleCenter;
            label.color = Color.white;
            label.text = "Loading shared save…";
            _saveTransition.SetActive(false);
        }

        private void CreateCanvas()
        {
            var root = new GameObject("HKMP.ItemSync.NativeUI", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            root.transform.SetParent(transform, false);
            _canvas = root.GetComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 420;
            _canvas.pixelPerfect = true;
            _scaler = root.GetComponent<CanvasScaler>();
            _scaler.uiScaleMode = CanvasScaler.ScaleMode.ConstantPixelSize;
            UpdateScale();
            _canvasRect = root.GetComponent<RectTransform>();
            CreateLoadStatus(root.transform);
            CreateSaveTransition(root.transform);

            var anchorProxy = CreateRect("ItemSyncHkmpPauseAnchor", root.transform);
            _anchorProxy = anchorProxy.GetComponent<RectTransform>();
            _anchorProxy.anchorMin = _anchorProxy.anchorMax = new Vector2(0.5f, 0.5f);
            _anchorProxy.pivot = new Vector2(0.5f, 0.5f);
            _anchorProxy.sizeDelta = Vector2.one;

            var panelObject = CreateRect("ItemSyncPausePanel", root.transform);
            _pausePanel = panelObject.GetComponent<RectTransform>();
            UpdatePanelDimensions();
            _pausePanel.sizeDelta = new Vector2(_panelWidth, _panelHeight);
            _pausePanel.pivot = new Vector2(1f, 0.5f);
            var panelImage = panelObject.AddComponent<Image>();
            ItemSyncGlass.Apply(panelImage, ItemSyncGlass.Paper, true);
            _pauseGroup = panelObject.AddComponent<CanvasGroup>();
            _pauseGroup.alpha = 0f;
            _pauseGroup.interactable = false;
            _pauseGroup.blocksRaycasts = false;

            var header = CreateRect("Header", panelObject.transform);
            header.GetComponent<RectTransform>().anchorMin = new Vector2(0f, 1f);
            header.GetComponent<RectTransform>().anchorMax = new Vector2(1f, 1f);
            header.GetComponent<RectTransform>().pivot = new Vector2(0.5f, 1f);
            header.GetComponent<RectTransform>().sizeDelta = new Vector2(-20f, 48f);
            header.GetComponent<RectTransform>().anchoredPosition = new Vector2(0f, -7f);
            var headerLayout = header.AddComponent<HorizontalLayoutGroup>();
            headerLayout.padding = new RectOffset(10, 4, 4, 4);
            headerLayout.spacing = 6f;
            headerLayout.childAlignment = TextAnchor.MiddleLeft;
            headerLayout.childControlWidth = true;
            headerLayout.childControlHeight = true;
            headerLayout.childForceExpandWidth = false;
            headerLayout.childForceExpandHeight = true;
            _backButton = AddButton(header.transform, "‹", GoBack, 32f, 32f);
            _pageTitle = AddText(header.transform, "ItemSync", 15, TextAnchor.MiddleLeft, SectionHeaderColor);
            _pageTitle.font = ResolveUiFont(true);
            _pageTitle.resizeTextForBestFit = true;
            _pageTitle.resizeTextMinSize = 14;
            _pageTitle.resizeTextMaxSize = 20;
            _closeButton = AddButton(header.transform, "×", ClosePausePanel, 32f, 32f);
            var headerLine = CreateRect("Rule", panelObject.transform).AddComponent<Image>();
            headerLine.raycastTarget = false;
            headerLine.color = ItemSyncGlass.Rule;
            headerLine.rectTransform.anchorMin = new Vector2(0f, 1f);
            headerLine.rectTransform.anchorMax = Vector2.one;
            headerLine.rectTransform.sizeDelta = new Vector2(-32f, 1f);
            headerLine.rectTransform.anchoredPosition = new Vector2(0f, -60f);

            var scroll = CreateRect("ContentScroll", panelObject.transform);
            var scrollRect = scroll.GetComponent<RectTransform>();
            scrollRect.anchorMin = Vector2.zero;
            scrollRect.anchorMax = Vector2.one;
            scrollRect.offsetMin = new Vector2(10f, 14f);
            scrollRect.offsetMax = new Vector2(-6f, -64f);
            var viewport = CreateRect("Viewport", scroll.transform);
            var viewportRect = viewport.GetComponent<RectTransform>();
            viewportRect.anchorMin = Vector2.zero;
            viewportRect.anchorMax = Vector2.one;
            viewportRect.offsetMin = Vector2.zero;
            viewportRect.offsetMax = new Vector2(-10f, 0f);
            var viewportImage = viewport.AddComponent<Image>();
            viewportImage.color = new Color(0f, 0f, 0f, 0f);
            viewportImage.raycastTarget = true;
            viewport.AddComponent<RectMask2D>();
            var content = CreateRect("Content", viewport.transform);
            _pauseContent = content.GetComponent<RectTransform>();
            _pauseContent.anchorMin = new Vector2(0f, 1f);
            _pauseContent.anchorMax = new Vector2(1f, 1f);
            _pauseContent.pivot = new Vector2(0.5f, 1f);
            _pauseContent.sizeDelta = new Vector2(0f, 0f);
            var contentLayout = content.AddComponent<VerticalLayoutGroup>();
            contentLayout.padding = new RectOffset(7, 2, 8, 8);
            contentLayout.spacing = 7f;
            contentLayout.childControlWidth = true;
            contentLayout.childControlHeight = true;
            contentLayout.childForceExpandWidth = true;
            contentLayout.childForceExpandHeight = false;
            var fitter = content.AddComponent<ContentSizeFitter>();
            fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
            var sr = _scrollView = scroll.AddComponent<ScrollRect>();
            sr.content = _pauseContent;
            sr.viewport = viewportRect;
            sr.horizontal = false;
            sr.vertical = true;
            sr.movementType = ScrollRect.MovementType.Clamped;
            sr.scrollSensitivity = 30f;
            sr.inertia = true;
            sr.decelerationRate = 0.135f;
            sr.verticalScrollbar = CreateScrollbar(scroll.transform);
            sr.verticalScrollbarVisibility = ScrollRect.ScrollbarVisibility.AutoHide;
            _notice = CreateRect("Notice", panelObject.transform).GetComponent<RectTransform>();
            _notice.anchorMin = Vector2.zero;
            _notice.anchorMax = Vector2.right;
            _notice.pivot = new Vector2(0.5f, 0f);
            _notice.anchoredPosition = new Vector2(0f, 10f);
            ItemSyncGlass.Apply(_notice.gameObject.AddComponent<Image>(), Color.Lerp(ItemSyncGlass.Paper, SectionHeaderColor, 0.12f));
            _statusText = AddText(_notice, string.Empty, 11, TextAnchor.MiddleLeft, TextColor);
            SetStretch(_statusText.rectTransform, 7f);
            _statusText.resizeTextForBestFit = true;
            _statusText.resizeTextMinSize = 13;
            _statusText.resizeTextMaxSize = 16;
            _statusText.verticalOverflow = VerticalWrapMode.Truncate;
            _notice.gameObject.SetActive(false);

            var tongue = CreateRect("ItemSyncTongue", root.transform);
            var tongueRect = tongue.GetComponent<RectTransform>();
            tongueRect.sizeDelta = new Vector2(34f, 54f);
            var tongueImage = tongue.AddComponent<Image>();
            _tongueButton = tongue.AddComponent<Button>();
            ItemSyncGlass.ApplyControl(_tongueButton, tongueImage);
            _tongueButton.onClick.AddListener(TogglePausePanel);
            _tongueText = AddText(tongue.transform, "‹", 24, TextAnchor.MiddleCenter, TextColor);
            SetStretch(_tongueText.rectTransform, 0f);
            var line = CreateRect("Focus", panelObject.transform).AddComponent<Image>();
            line.raycastTarget = false;
            line.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            _focusLine = line.rectTransform;
            _focusLine.gameObject.SetActive(false);
            _tongueButton.gameObject.SetActive(false);
        }

        private static Scrollbar CreateScrollbar(Transform parent)
        {
            var track = CreateRect("Scrollbar", parent);
            var trackRect = track.GetComponent<RectTransform>();
            trackRect.anchorMin = new Vector2(1f, 0f);
            trackRect.anchorMax = Vector2.one;
            trackRect.offsetMin = new Vector2(-8f, 2f);
            trackRect.offsetMax = new Vector2(-1f, -2f);
            track.AddComponent<Image>().color = ItemSyncGlass.Rule;

            var slidingArea = CreateRect("SlidingArea", track.transform).GetComponent<RectTransform>();
            SetStretch(slidingArea, 1f);
            var handle = CreateRect("Handle", slidingArea);
            SetStretch(handle.GetComponent<RectTransform>(), 0f);
            var scrollbar = track.AddComponent<Scrollbar>();
            scrollbar.handleRect = handle.GetComponent<RectTransform>();
            scrollbar.direction = Scrollbar.Direction.BottomToTop;
            scrollbar.targetGraphic = handle.AddComponent<Image>();
            scrollbar.targetGraphic.color = MutedTextColor;
            scrollbar.navigation = new Navigation { mode = Navigation.Mode.None };
            return scrollbar;
        }

        private bool LoadingFromTitle => _loadingUntil > Time.unscaledTime && SaveProfileService.IsOnTitleScene;

        private bool WaitForHostSave()
        {
            if (!SaveProfileService.IsOnTitleScene || _client == null || !_client.DeferPersonalLoad(out var reason))
                return false;
            _loadStatus.text = reason;
            SetStatus(reason);
            return true;
        }

        private void OnStartNewGame(On.GameManager.orig_StartNewGame original, GameManager manager,
            bool permadeathMode, bool bossRushMode)
        {
            if (!WaitForHostSave()) original(manager, permadeathMode, bossRushMode);
        }

        private void OnLoadGameFromUi(On.GameManager.orig_LoadGameFromUI original, GameManager manager, int slot)
        {
            if (WaitForHostSave()) return;
            var fromTitle = SaveProfileService.IsOnTitleScene && (manager.isPaused || _hostWindowVisible ||
                _client?.HasPendingSaveImport == true || _client?.IsConnected == true);
            original(manager, slot);
            if (!fromTitle || _client?.SharedSaveNeedsRetry == true) return;
            _loadingUntil = Time.unscaledTime + 30f;
            _restoreInput = true;
            _pendingStatusMessage = string.Empty;
            _hostWindowVisible = false;
            UpdateSceneVisibility();
        }

        private static void ClearSelection(Transform root)
        {
            var system = EventSystem.current;
            if (system == null || system.alreadySelecting || root == null) return;
            var selected = system.currentSelectedGameObject;
            if (selected == null || !selected.transform.IsChildOf(root)) return;
            selected.GetComponent<InputField>()?.DeactivateInputField();
            system.SetSelectedGameObject(null);
        }

        private void ReleaseMenuFocus()
        {
            _panelOpen = _focusOnOpen = _editing = false;
            _lastSelectedControl = null;
            if (_focusLine != null) _focusLine.gameObject.SetActive(false);
            if (_pauseGroup == null) return;
            _pauseGroup.alpha = 0f;
            _pauseGroup.interactable = _pauseGroup.blocksRaycasts = false;
            _scrollView.StopMovement();
            ClearSelection(_pausePanel);
            ClearSelection(_tongueButton.transform);
        }

        private void LateUpdate()
        {
            if (!_restoreInput) return;
            if (SaveProfileService.IsOnTitleScene)
            {
                if (!LoadingFromTitle) _restoreInput = false;
                return;
            }
            var game = GameManager.instance;
            var ui = UIManager.instance;
            var hero = HeroController.instance;
            if (game == null || ui == null || hero == null || game.inputHandler == null ||
                game.gameState != GameState.PLAYING || ui.uiState != UIState.PLAYING ||
                !game.IsGameplayScene() || hero.transitionState != HeroTransitionState.WAITING_TO_TRANSITION) return;

            _restoreInput = false;
            ClearSelection(_canvasRect);
            var selected = EventSystem.current?.currentSelectedGameObject;
            if (selected != null && selected.activeInHierarchy && selected.GetComponent<InputField>()?.isFocused == true) return;
            if (game.isPaused) game.isPaused = false;
            Cursor.visible = false;
            if (hero.cState != null && hero.cState.isPaused) hero.UnPause();
            if (!game.inputHandler.acceptingInput) game.inputHandler.StartAcceptingInput();
            if (!hero.controlReqlinquished && !hero.acceptingInput) hero.AcceptInput();
        }

        private void UpdateKeyboardNavigation(EventSystem system)
        {
            if (system == null || !_pauseGroup.interactable) return;
            var selected = system.currentSelectedGameObject;
            if (_focusOnOpen)
            {
                _focusOnOpen = false;
                if (selected == null || selected == _tongueButton.gameObject || selected == _closeButton.gameObject || selected == _backButton.gameObject)
                {
                    SelectFirstControl();
                    selected = system.currentSelectedGameObject;
                }
            }
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (_escapeHandledFrame != Time.frameCount) HandleEscapeKey(selected);
                return;
            }
            var input = selected == null ? null : selected.GetComponent<InputField>();
            if (selected != null && !selected.transform.IsChildOf(_pausePanel))
            {
                _focusLine.gameObject.SetActive(false);
                _lastSelectedControl = null;
                _editing = false;
                return;
            }
            _editing = input != null && input.isFocused;
            if (Input.GetKeyDown(KeyCode.Tab))
            {
                var controls = _pausePanel.GetComponentsInChildren<Selectable>()
                    .Where(c => c.IsInteractable() && !(c is Scrollbar)).ToArray();
                if (controls.Length > 0)
                {
                    var index = Array.FindIndex(controls, c => c.gameObject == selected);
                    var backwards = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
                    var next = backwards ? (index <= 0 ? controls.Length - 1 : index - 1) : (index + 1) % controls.Length;
                    controls[next].Select();
                    selected = system.currentSelectedGameObject;
                }
            }
            if (selected == null || selected.GetComponent<Scrollbar>() != null)
            {
                _focusLine.gameObject.SetActive(false);
                _lastSelectedControl = null;
                return;
            }
            if (selected == _lastSelectedControl) return;
            _lastSelectedControl = selected;
            ShowFocus(selected);
            if (!selected.transform.IsChildOf(_pauseContent)) return;
            Canvas.ForceUpdateCanvases();
            var viewport = _scrollView.viewport;
            var bounds = RectTransformUtility.CalculateRelativeRectTransformBounds(viewport, selected.transform);
            var overflow = _pauseContent.rect.height - viewport.rect.height;
            if (overflow <= 0f) return;
            var offset = Mathf.Min(0f, bounds.min.y - viewport.rect.yMin) + Mathf.Max(0f, bounds.max.y - viewport.rect.yMax);
            _scrollView.StopMovement();
            _scrollView.verticalNormalizedPosition = Mathf.Clamp01(_scrollView.verticalNormalizedPosition + offset / overflow);
        }

        private void ShowFocus(GameObject selected)
        {
            _focusLine.SetParent(selected.transform, false);
            _focusLine.SetAsLastSibling();
            _focusLine.anchorMin = Vector2.zero;
            _focusLine.anchorMax = Vector2.right;
            _focusLine.sizeDelta = new Vector2(-10f, 2f);
            _focusLine.anchoredPosition = new Vector2(0f, 2f);
            var control = selected.GetComponent<Selectable>();
            _focusLine.GetComponent<Image>().color = control != null && control.colors.normalColor == SectionHeaderColor
                ? ItemSyncGlass.Paper : SectionHeaderColor;
            _focusLine.gameObject.SetActive(true);
        }

        private void SelectFirstControl()
        {
            var first = _pauseContent.GetComponentsInChildren<Selectable>().FirstOrDefault(c => c.IsInteractable());
            (first ?? (Selectable)_closeButton).Select();
        }

        private void HandleEscapeKey(GameObject selected)
        {
            _escapeHandledFrame = Time.frameCount;
            var input = selected == null ? null : selected.GetComponent<InputField>();
            if (input != null && input.transform.IsChildOf(_pausePanel) && (_editing || input.isFocused))
                input.DeactivateInputField();
            else
                GoBack();
            _editing = false;
        }

        private void OnClientInstanceChanged(SyncClient current)
        {
            if (ReferenceEquals(current, _client)) return;
            if (_client != null)
            {
                _client.StateChanged -= OnClientStateChanged;
                _client.RoomDirectoryUpdated -= OnRoomDirectoryUpdated;
            }
            ClearPresetSave();
            _client = current;
            _visibleRoomId = current?.CurrentRoom?.RoomId ?? string.Empty;
            _page = Page.Home;
            _hkmpSettingsGroup = null;
            _anchor = null;
            _hostWindowVisible = false;
            if (_client != null)
            {
                _client.StateChanged += OnClientStateChanged;
                _client.RoomDirectoryUpdated += OnRoomDirectoryUpdated;
                _lastResult = _client.LastResult;
            }
            _dirty = true;
            UpdateSceneVisibility();
        }

        private void OnClientStateChanged()
        {
            if (_client?.SharedSaveNeedsRetry == true && _loadingUntil > 0f)
            {
                _loadingUntil = 0f;
                RefreshHostWindowAnchor(true);
            }
            var roomId = _client?.CurrentRoom?.RoomId ?? string.Empty;
            if (_client?.IsConnected != true)
            {
                ClearPresetSave();
                if (_page != Page.Home) Navigate(Page.Home);
            }
            if (_visibleRoomId != roomId)
            {
                if (!InRoom || !string.IsNullOrEmpty(_visibleRoomId) || !_client.CurrentRoom.CanManage ||
                    _page != Page.Create || _client.CurrentRoom.RoomName != _createName.Trim())
                    ClearPresetSave();
                _visibleRoomId = roomId;
                _roomPassword = string.Empty;
                _joinCode = string.Empty;
                Navigate(Page.Home);
            }
            _checkPage = true;
            if (_client != null && _client.LastResult != _lastResult)
            {
                _lastResult = _client.LastResult;
                var message = DisplayResult(_lastResult);
                if (!string.IsNullOrWhiteSpace(message)) SetStatus(message);
                else if (_lastResult == "Loading shared save…" || _lastResult == "Room created." || _lastResult == "Joined room.")
                {
                    _pendingStatusMessage = string.Empty;
                    UpdateNotice();
                }
                if (!string.IsNullOrEmpty(_loadStatus.text) || _client.IsReceivingHostSave)
                    _loadStatus.text = message;
            }
        }

        private void OnRoomDirectoryUpdated()
        {
            _checkPage = true;
        }

        private string VisiblePageState()
        {
            if (_client == null) return string.Empty;
            var room = _client.CurrentRoom;
            object content;
            switch (_page)
            {
                case Page.Home when InRoom:
                    content = new { room.RoomName, room.RoomCode, room.Status, room.CanManage, room.IsServerAdmin,
                        room.Members, room.Settings.SaveSyncMode, room.Settings.MaxPlayers, room.Settings.TeamLockEnabled,
                        room.Settings.LockedTeamId, _client.CurrentTeamId, _client.IsRoomSaveReady, _client.IsProgressReady,
                        _client.CanRetryRoomSave,
                        Teams = MoreTeamsCompatibility.GetAvailableTeams(),
                        Restriction = _presetMode.HasValue ? SaveRestriction() : null };
                    break;
                case Page.Details:
                    content = new { _client.AvailableRooms, _client.RoomDirectoryLoaded,
                        Teams = MoreTeamsCompatibility.GetAvailableTeams() };
                    break;
                case Page.Rooms:
                case Page.Home:
                    content = new { _client.AvailableRooms, _client.RoomDirectoryLoaded };
                    break;
                case Page.Activity:
                    content = _client.RecentEvents;
                    break;
                case Page.Saves:
                case Page.Presets:
                    content = new { CanEdit, _client.GlobalSaveSettings, Restriction = SaveRestriction(), Settings = room?.Settings };
                    break;
                case Page.Teams:
                    content = new { CanEdit, TeamLocked, Settings = room?.Settings, _client.CurrentTeamId,
                        Teams = MoreTeamsCompatibility.GetAvailableTeams() };
                    break;
                case Page.Settings:
                    content = new { CanEdit, Settings = room?.Settings, CanManage = room?.CanManage };
                    break;
                default:
                    content = null;
                    break;
            }
            return Newtonsoft.Json.JsonConvert.SerializeObject(new { _page, _client.IsConnected,
                _client.CanManageGlobalSaveSettings, _client.HasPendingSaveImport, content });
        }

        private void OnUiSetState(On.UIManager.orig_SetState original, UIManager manager, UIState state)
        {
            if (state != UIState.PAUSED && manager != null && manager.uiState == UIState.PAUSED &&
                Input.GetKeyDown(KeyCode.Escape) && _pauseVisible && _panelOpen &&
                _escapeHandledFrame != Time.frameCount)
            {
                HandleEscapeKey(EventSystem.current == null ? null : EventSystem.current.currentSelectedGameObject);
            }

            // Never swallow the game's UI-state transition. The previous early returns left
            // GameManager and UIManager in different states after Escape.
            original(manager, state);
            if (_currentUiState == state && _hostWindowVisible) return;
            _currentUiState = state;
            _pauseVisible = state == UIState.PAUSED;
            if (_pauseVisible) _restoreInput = false;
            _anchor = null;
            _hkmpSettingsGroup = null;
            _hostWindowVisible = false;
            ReleaseMenuFocus();
            if (_pauseVisible) _checkPage = true;

            RefreshHostWindowAnchor(true);
            UpdateSceneVisibility();
        }

        private void OnSceneChanged(Scene oldScene, Scene newScene)
        {
            _pauseVisible = false;
            _hostWindowVisible = false;
            if (newScene.name != "Menu_Title")
            {
                _loadStatus.text = string.Empty;
            }
            _anchor = null;
            _hkmpSettingsGroup = null;
            _nextAnchorRefreshTime = 0f;
            ReleaseMenuFocus();
            _loadingUntil = 0f;
            if (newScene.name == "Menu_Title") _restoreInput = false;
            UpdateSceneVisibility();
        }

        private bool IsHostWindowContextVisible()
        {
            var sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            return !LoadingFromTitle && _hostWindowVisible && (_pauseVisible || sceneName == "Menu_Title");
        }

        private void UpdateSceneVisibility()
        {
            var panelContextVisible = IsHostWindowContextVisible();
            if (!panelContextVisible) ReleaseMenuFocus();
            if (_tongueButton != null) _tongueButton.gameObject.SetActive(panelContextVisible);
        }

        private void RefreshHostWindowAnchor(bool force)
        {
            if (!force && Time.unscaledTime < _nextAnchorRefreshTime) return;
            _nextAnchorRefreshTime = Time.unscaledTime + 0.25f;

            var wasVisible = _hostWindowVisible;
            var sceneName = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            var isSupportedMenu = !LoadingFromTitle && (_pauseVisible || sceneName == "Menu_Title");
            if (!isSupportedMenu || _client == null)
            {
                _hkmpSettingsGroup = null;
            }
            else if (_hkmpSettingsGroup == null || !IsHkmpGroupActive(_hkmpSettingsGroup) || !_hostWindowVisible)
            {
                _hkmpSettingsGroup = FindHkmpSettingsGroup(_client.HkmpApiRoot);
            }

            _hostWindowVisible = _hkmpSettingsGroup != null && TryUpdateAnchorProxy(_hkmpSettingsGroup);
            _anchor = _hostWindowVisible ? _anchorProxy : null;
            if (_hostWindowVisible) UpdateAnchor();

            if (wasVisible != _hostWindowVisible) UpdateSceneVisibility();
        }

        private static object FindHkmpSettingsGroup(object instance)
        {
            object preferred = null;
            object fallback = null;
            var fallbackArea = 0f;
            FindHkmpSettingsGroup(instance, new HashSet<object>(ReferenceComparer.Instance), 0,
                ref preferred, ref fallback, ref fallbackArea);
            return preferred ?? fallback;
        }

        private static void FindHkmpSettingsGroup(object instance, HashSet<object> visited, int depth,
            ref object preferred, ref object fallback, ref float fallbackArea)
        {
            if (instance == null || depth > 12 || visited.Count >= 4096 || !visited.Add(instance) || preferred != null)
                return;

            var type = instance.GetType();
            if (string.Equals(type.Name, "ComponentGroup", StringComparison.Ordinal) && IsHkmpGroupActive(instance) &&
                TryGetHkmpGroupScreenBounds(instance, out var bounds) && IsValidHkmpWindowBounds(bounds))
            {
                if (HasHkmpTeamSelector(instance))
                {
                    preferred = instance;
                    return;
                }

                var area = bounds.width * bounds.height;
                if (area > fallbackArea)
                {
                    fallback = instance;
                    fallbackArea = area;
                }
            }

            if (instance is IDictionary dictionary)
            {
                var inspected = 0;
                foreach (DictionaryEntry entry in dictionary)
                {
                    if (inspected++ >= 256 || preferred != null) break;
                    FindHkmpSettingsGroup(entry.Value, visited, depth + 1, ref preferred, ref fallback, ref fallbackArea);
                }
                return;
            }

            if (instance is IEnumerable enumerable && !(instance is string))
            {
                var inspected = 0;
                foreach (var item in enumerable)
                {
                    if (inspected++ >= 256 || preferred != null) break;
                    FindHkmpSettingsGroup(item, visited, depth + 1, ref preferred, ref fallback, ref fallbackArea);
                }
                return;
            }

            var assembly = type.Assembly;
            if (assembly != typeof(ClientAddon).Assembly && assembly != typeof(IClientApi).Assembly)
                return;

            foreach (var field in GetAllInstanceFields(type))
            {
                if (field.IsStatic || field.FieldType.IsPrimitive || field.FieldType.IsEnum ||
                    field.FieldType == typeof(string) || typeof(UnityEngine.Object).IsAssignableFrom(field.FieldType) ||
                    typeof(Delegate).IsAssignableFrom(field.FieldType))
                    continue;

                object value;
                try { value = field.GetValue(instance); }
                catch { continue; }

                FindHkmpSettingsGroup(value, visited, depth + 1, ref preferred, ref fallback, ref fallbackArea);
                if (preferred != null) return;
            }
        }

        private static IEnumerable<FieldInfo> GetAllInstanceFields(Type type)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                foreach (var field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    yield return field;
            }
        }

        private static bool HasHkmpTeamSelector(object componentGroup)
        {
            var components = GetMemberValue(componentGroup, "_components") as IEnumerable;
            if (components == null) return false;

            foreach (var component in components)
            {
                if (component == null || !string.Equals(component.GetType().Name, "RadioButtonBoxComponent", StringComparison.Ordinal))
                    continue;

                var gameObject = GetMemberValue(component, "GameObject", "_gameObject", "gameObject") as GameObject;
                if (gameObject == null || gameObject.activeInHierarchy) return true;
            }
            return false;
        }

        private static bool IsValidHkmpWindowBounds(Rect bounds)
        {
            var maximumWidth = Mathf.Max(700f, Screen.width * 0.6f);
            return bounds.width >= Mathf.Min(180f, Screen.width * 0.12f) && bounds.width <= maximumWidth && bounds.height >= 18f &&
                bounds.xMax > 0f && bounds.yMax > 0f && bounds.xMin < Screen.width && bounds.yMin < Screen.height;
        }

        private static bool IsHkmpGroupActive(object componentGroup)
        {
            try
            {
                var method = componentGroup.GetType().GetMethod("IsActive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (method != null && method.ReturnType == typeof(bool))
                    return (bool)method.Invoke(componentGroup, null);
            }
            catch { }

            var components = GetMemberValue(componentGroup, "_components") as IEnumerable;
            if (components == null) return false;
            foreach (var component in components)
            {
                var gameObject = GetMemberValue(component, "GameObject", "_gameObject", "gameObject") as GameObject;
                if (gameObject != null && gameObject.activeInHierarchy) return true;
            }
            return false;
        }

        private bool TryUpdateAnchorProxy(object componentGroup)
        {
            if (_anchorProxy == null || _canvasRect == null || componentGroup == null) return false;

            var candidates = new List<Rect>();
            var visitedAncestors = new HashSet<object>(ReferenceComparer.Instance);
            var current = componentGroup;
            var depth = 0;
            while (current != null && depth++ < 12 && visitedAncestors.Add(current))
            {
                if (IsHkmpGroupActive(current) && TryGetHkmpGroupScreenBounds(current, out var bounds) &&
                    IsValidHkmpWindowBounds(bounds))
                    candidates.Add(bounds);

                current = GetMemberValue(current, "_parent");
            }

            if (candidates.Count == 0) return false;
            var selectedBounds = candidates
                .OrderByDescending(bounds => bounds.width * bounds.height)
                .ThenByDescending(bounds => bounds.width)
                .First();

            var freeSpace = Mathf.Max(selectedBounds.xMin, Screen.width - selectedBounds.xMax);
            if (Mathf.Abs(_dockSpace - freeSpace) >= 1f) _dockSpace = freeSpace;
            var minimumScreen = new Vector2(Mathf.Clamp(selectedBounds.xMin, 0f, Screen.width), Mathf.Clamp(selectedBounds.yMin, 0f, Screen.height));
            var maximumScreen = new Vector2(Mathf.Clamp(selectedBounds.xMax, 0f, Screen.width), Mathf.Clamp(selectedBounds.yMax, 0f, Screen.height));
            if (!RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, minimumScreen, null, out var minimumLocal) ||
                !RectTransformUtility.ScreenPointToLocalPointInRectangle(_canvasRect, maximumScreen, null, out var maximumLocal))
                return false;

            _anchorProxy.anchorMin = _anchorProxy.anchorMax = new Vector2(0.5f, 0.5f);
            _anchorProxy.pivot = new Vector2(0.5f, 0.5f);
            var position = (minimumLocal + maximumLocal) * 0.5f;
            var size = maximumLocal - minimumLocal;
            if ((_anchorProxy.anchoredPosition - position).sqrMagnitude >= 1f) _anchorProxy.anchoredPosition = position;
            if ((_anchorProxy.sizeDelta - size).sqrMagnitude >= 1f) _anchorProxy.sizeDelta = size;
            return true;
        }

        private static bool TryGetHkmpGroupScreenBounds(object componentGroup, out Rect bounds)
        {
            var minimumX = float.PositiveInfinity;
            var minimumY = float.PositiveInfinity;
            var maximumX = float.NegativeInfinity;
            var maximumY = float.NegativeInfinity;
            AccumulateHkmpGroupScreenBounds(componentGroup, new HashSet<object>(ReferenceComparer.Instance), 0,
                ref minimumX, ref minimumY, ref maximumX, ref maximumY);

            if (float.IsInfinity(minimumX) || float.IsInfinity(minimumY) ||
                float.IsInfinity(maximumX) || float.IsInfinity(maximumY))
            {
                bounds = new Rect();
                return false;
            }

            bounds = Rect.MinMaxRect(minimumX, minimumY, maximumX, maximumY);
            return bounds.width > 0f && bounds.height > 0f;
        }

        private static void AccumulateHkmpGroupScreenBounds(object componentGroup, HashSet<object> visited, int depth,
            ref float minimumX, ref float minimumY, ref float maximumX, ref float maximumY)
        {
            if (componentGroup == null || depth > 12 || !visited.Add(componentGroup) || !IsHkmpGroupActive(componentGroup)) return;

            var corners = new Vector3[4];
            var components = GetMemberValue(componentGroup, "_components") as IEnumerable;
            if (components != null)
            {
                foreach (var component in components)
                {
                    var gameObject = GetMemberValue(component, "GameObject", "_gameObject", "gameObject") as GameObject;
                    if (gameObject == null || !gameObject.activeInHierarchy) continue;
                    var rect = gameObject.GetComponent<RectTransform>();
                    if (rect == null || rect.rect.width <= 0f || rect.rect.height <= 0f) continue;

                    rect.GetWorldCorners(corners);
                    for (var index = 0; index < corners.Length; index++)
                    {
                        var point = RectTransformUtility.WorldToScreenPoint(null, corners[index]);
                        minimumX = Mathf.Min(minimumX, point.x);
                        minimumY = Mathf.Min(minimumY, point.y);
                        maximumX = Mathf.Max(maximumX, point.x);
                        maximumY = Mathf.Max(maximumY, point.y);
                    }
                }
            }

            var children = GetMemberValue(componentGroup, "_children") as IEnumerable;
            if (children == null) return;
            foreach (var child in children)
                AccumulateHkmpGroupScreenBounds(child, visited, depth + 1, ref minimumX, ref minimumY, ref maximumX, ref maximumY);
        }

        private static object GetMemberValue(object instance, params string[] names)
        {
            if (instance == null || names == null) return null;
            for (var type = instance.GetType(); type != null; type = type.BaseType)
            {
                foreach (var name in names)
                {
                    try
                    {
                        var field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        if (field != null) return field.GetValue(instance);
                        var property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        if (property != null && property.GetIndexParameters().Length == 0) return property.GetValue(instance, null);
                    }
                    catch { }
                }
            }
            return null;
        }

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            bool IEqualityComparer<object>.Equals(object left, object right) => ReferenceEquals(left, right);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }

        private void UpdateScale()
        {
            var fit = Mathf.Min(Screen.width / 1600f, Screen.height / 900f);
            var dpi = Screen.dpi > 0f ? Mathf.Clamp(Screen.dpi / 96f, 1f, 1.5f) : 1f;
            var scale = Mathf.Max(fit, 0.84f * dpi);
            if (_hostWindowVisible && _dockSpace > 0f)
                scale = Mathf.Min(scale, _dockSpace / (MinimumWidth + DockMargin));
            _scaler.scaleFactor = Mathf.Max(0.1f, Mathf.Min(scale, Mathf.Min(Screen.width / 720f, Screen.height / 480f)));
        }

        private void UpdateAnchor()
        {
            if (_canvasRect == null || _tongueButton == null || _anchor == null) return;
            var screen = _canvasRect.rect;
            var left = _anchor.anchoredPosition.x - _anchor.rect.width * 0.5f;
            var right = left + _anchor.rect.width;
            var leftSpace = left - screen.xMin - DockMargin;
            var rightSpace = screen.xMax - right - DockMargin;
            if (!_dockRight && leftSpace < _panelWidth && rightSpace > leftSpace + 2f) _dockRight = true;
            else if (_dockRight && (leftSpace > _panelWidth + 2f || leftSpace > rightSpace + 2f)) _dockRight = false;
            var available = _dockRight ? rightSpace : leftSpace;
            var width = Mathf.Min(_panelWidth, Mathf.Max(MinimumWidth, available));
            _pausePanel.sizeDelta = new Vector2(width, _panelHeight);
            var x = _dockRight ? right + 20f : left - 20f;
            var yLimit = Mathf.Max(0f, (screen.height - _panelHeight) / 2f - 12f);
            var tongue = (RectTransform)_tongueButton.transform;
            tongue.anchoredPosition = new Vector2(Mathf.Clamp(x, screen.xMin + 24f, screen.xMax - 24f),
                Mathf.Clamp(_anchor.anchoredPosition.y, -yLimit, yLimit));
            UpdatePanelPosition();
        }

        private void UpdatePanelPosition()
        {
            if (_pausePanel == null) return;
            var local = ((RectTransform)_tongueButton.transform).anchoredPosition;
            var screen = _canvasRect.rect;
            var width = _pausePanel.sizeDelta.x;
            var edge = _dockRight ? local.x + 20f + width : local.x - 20f;
            _pausePanel.anchoredPosition = new Vector2(Mathf.Clamp(edge, screen.xMin + width + 12f, screen.xMax - 12f), local.y);
            _pauseGroup.interactable = _panelOpen && IsHostWindowContextVisible();
            _pauseGroup.alpha = _pauseGroup.interactable ? 1f : 0f;
            _pauseGroup.blocksRaycasts = _pauseGroup.interactable;
            _tongueText.text = _panelOpen != _dockRight ? "›" : "‹";
        }

        private void RefreshPanelDimensions()
        {
            UpdateScale();
            if ((_canvasRect.rect.size - _lastCanvasSize).sqrMagnitude < 1f) return;
            UpdatePanelDimensions();
            UpdateNotice();
            RefreshHostWindowAnchor(true);
            _lastSelectedControl = null;
        }

        private void UpdatePanelDimensions()
        {
            var size = _canvasRect.rect.size;
            if (size.x <= 0f || size.y <= 0f) return;
            _panelWidth = Mathf.Clamp(size.x * 0.24f, 332f, 354f);
            _panelHeight = Mathf.Min(Mathf.Clamp(size.y * 0.65f, 456f, 510f), size.y - 24f);
            _pausePanel.sizeDelta = new Vector2(_panelWidth, _panelHeight);
            _loadStatus.rectTransform.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, Mathf.Min(720f, size.x - 32f));
            _lastCanvasSize = size;
        }

        private void TogglePausePanel()
        {
            if (_panelOpen)
            {
                ClosePausePanel();
                return;
            }
            _panelOpen = true;
            _dirty = true;
            _focusOnOpen = true;
            _resetScroll = true;
            UpdatePanelPosition();
        }

        private void ClosePausePanel()
        {
            _panelOpen = false;
            _focusLine.gameObject.SetActive(false);
            _lastSelectedControl = null;
            ClearSelection(_canvasRect);
            UpdatePanelPosition();
        }

        private bool InRoom => _client?.CurrentRoom?.IsInRoom == true;

        private void Navigate(Page page)
        {
            if (_page == Page.Create && page == Page.Home && !InRoom) ClearPresetSave();
            _page = page;
            _resetScroll = true;
            _pendingStatusMessage = string.Empty;
            _dirty = true;
            if (EventSystem.current?.currentSelectedGameObject?.transform.IsChildOf(_pauseContent) == true)
                _closeButton.Select();
            if (page == Page.Rooms || page == Page.Saves || page == Page.Presets) _client.RequestRoomDirectory();
        }

        private void GoBack()
        {
            if (_page == Page.Home) ClosePausePanel();
            else if (_page == Page.Teams || _page == Page.Presets) Navigate(InRoom ? Page.Settings : Page.Create);
            else Navigate(_page == Page.Details && InRoom ? Page.Rooms : Page.Home);
        }

        private void RebuildPauseContent()
        {
            if (_pauseContent == null) return;
            var selected = EventSystem.current?.currentSelectedGameObject;
            var hadContentFocus = selected != null && selected.transform.IsChildOf(_pauseContent);
            var focusedKey = hadContentFocus ? selected.name : null;
            if (_focusLine.IsChildOf(_pauseContent))
            {
                _focusLine.gameObject.SetActive(false);
                _focusLine.SetParent(_pausePanel, false);
                _lastSelectedControl = null;
            }
            if (hadContentFocus) _closeButton.Select();
            for (var i = _pauseContent.childCount - 1; i >= 0; i--)
            {
                var child = _pauseContent.GetChild(i).gameObject;
                child.SetActive(false);
                Destroy(child);
            }
            UpdateNotice();
            if (_client == null) return;
            if (!InRoom && (_page == Page.Settings || _page == Page.Activity || _page == Page.Rooms) ||
                InRoom && _page == Page.Create || _page == Page.Saves && !_client.CanManageGlobalSaveSettings)
                _page = Page.Home;
            _backButton.gameObject.SetActive(_page != Page.Home);
            _pageTitle.text = _page == Page.Home ? "ItemSync" : _page == Page.Create ? "New room" :
                _page == Page.Details ? "Room details" : _page.ToString();
            switch (_page)
            {
                case Page.Create: BuildCreateRoomForm(); break;
                case Page.Details: BuildRoomDetails(); break;
                case Page.Settings: BuildActiveRoomSettings(); break;
                case Page.Teams: BuildTeams(); break;
                case Page.Presets: BuildPresets(); break;
                case Page.Saves: BuildGlobalSaveSettings(); break;
                case Page.Activity: BuildActivity(); break;
                case Page.Home when InRoom: BuildActiveRoomContent(); break;
                default: BuildRoomBrowserContent(); break;
            }
            if (_resetScroll)
            {
                _resetScroll = false;
                _scrollView.StopMovement();
                _pauseContent.anchoredPosition = Vector2.zero;
                _focusOnOpen = true;
            }
            else if (focusedKey != null)
            {
                var control = _pauseContent.GetComponentsInChildren<Selectable>()
                    .FirstOrDefault(c => c.IsInteractable() && c.name == focusedKey);
                if (control != null)
                {
                    control.Select();
                    _lastSelectedControl = control.gameObject;
                    ShowFocus(control.gameObject);
                }
            }
        }

        private static string DisplayResult(string message)
        {
            switch (message)
            {
                case "Ready.":
                case "Not ready.":
                case "Joined room.":
                case "Room created.":
                case "Room settings updated.":
                case "Loading rooms…":
                case "Loading shared save…":
                case "Saving room progress…":
                case "Collecting the initial progress snapshots.":
                case "Session started with a fresh state.":
                case "Your room-specific save progress was checkpointed.":
                    return string.Empty;
                case "Global save settings cannot be changed while any room session is active or starting.":
                case "Stop every room session before replacing the global shared save profile.":
                    return "Stop sync in all rooms to change saves.";
                case "The global save mode was locked by a server administrator.":
                    return "The server admin has locked save settings.";
                case "Any save is now active in every room.": return "All rooms now use personal saves.";
                case "The shared save profile was published to all rooms.": return "Shared save updated for all rooms.";
                case "The global host save is not available. Select and publish it from GLOBAL SAVE SETTINGS in the room list first.":
                case "Publish the global host save profile before starting this room.":
                case "A shared save can only be selected by importing a host .dat file from SAVE SETTINGS.":
                    return "Open Saves to share a .dat file.";
                default: return message;
            }
        }

        private void SetStatus(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            _pendingStatusMessage = message;
            _statusUntil = Time.unscaledTime + Mathf.Clamp(message.Length / 12f, 5f, 20f);
            UpdateNotice();
        }

        private void UpdateNotice()
        {
            if (_notice == null) return;
            var visible = !string.IsNullOrWhiteSpace(_pendingStatusMessage);
            _notice.gameObject.SetActive(visible);
            var height = 0f;
            if (visible)
            {
                _statusText.text = _pendingStatusMessage;
                _notice.sizeDelta = new Vector2(-28f, 48f);
                height = Mathf.Clamp(_statusText.preferredHeight + 14f, 36f, 116f);
                _notice.sizeDelta = new Vector2(-28f, height);
            }
            ((RectTransform)_scrollView.transform).offsetMin = new Vector2(10f, 14f + height);
        }

        private static Transform Stack(Transform parent, string name, int padding = 0)
        {
            var layout = CreateRect(name, parent).AddComponent<VerticalLayoutGroup>();
            layout.padding = new RectOffset(padding, padding, padding, padding);
            layout.spacing = 1f;
            layout.childControlWidth = layout.childControlHeight = layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = false;
            var element = layout.gameObject.AddComponent<LayoutElement>();
            element.minWidth = element.preferredWidth = 0f;
            element.flexibleWidth = 1f;
            return layout.transform;
        }

        private static void Rule(Transform parent)
        {
            var rule = CreateRect("Rule", parent);
            rule.AddComponent<LayoutElement>().minHeight = 1f;
            var image = rule.AddComponent<Image>();
            image.color = ItemSyncGlass.Rule;
            image.raycastTarget = false;
        }

        private static Button Primary(Transform parent, string label, Action action)
        {
            return AddButton(parent, label, action, 0f, 36f, true);
        }

        private void Hint(string message)
        {
            AddText(_pauseContent, message, 11, TextAnchor.MiddleLeft, MutedTextColor);
        }

        private static void AddHkmpTextOutline(Text text)
        {
            if (text == null || text.GetComponent<Outline>() != null) return;
            var outline = text.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.48f);
            outline.effectDistance = new Vector2(0.45f, -0.45f);
        }

        private static Font ResolveUiFont(bool heading)
        {
            if (heading)
            {
                if (_headerFont == null) _headerFont = Modding.CanvasUtil.TrajanBold;
                if (_headerFont != null) return _headerFont;
            }
            if (_bodyFont != null) return _bodyFont;
            try
            {
                var managerType = typeof(ClientAddon).Assembly.GetType("Hkmp.Ui.Resources.FontManager", false);
                if (managerType != null)
                {
                    var field = managerType.GetField("UIFontRegular", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var hkmpFont = field == null ? null : field.GetValue(null) as Font;
                    if (hkmpFont != null)
                    {
                        _bodyFont = hkmpFont;
                        return hkmpFont;
                    }
                }
            }
            catch { }

            _bodyFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
            return _bodyFont;
        }

        private static GameObject CreateRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            return go;
        }

        private static Transform CreateHorizontal(Transform parent, float height)
        {
            var go = CreateRect("Row", parent);
            var rect = go.GetComponent<RectTransform>();
            rect.sizeDelta = new Vector2(0f, height);
            var element = go.AddComponent<LayoutElement>();
            element.minHeight = height;
            var layout = go.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = 6f;
            layout.childAlignment = TextAnchor.MiddleLeft;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = false;
            layout.childForceExpandHeight = true;
            return go.transform;
        }

        private static Text AddText(Transform parent, string value, int size, TextAnchor alignment, Color color)
        {
            var go = CreateRect("Text", parent);
            var text = go.AddComponent<Text>();
            text.text = value ?? string.Empty;
            text.font = ResolveUiFont(false);
            if (!string.IsNullOrEmpty(value) && value.Any(c => c > 127 && !text.font.HasCharacter(c)))
                text.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            text.fontSize = Mathf.Max(16, Mathf.RoundToInt(size * 1.4f));
            text.fontStyle = FontStyle.Normal;
            text.alignment = alignment;
            text.color = color;
            text.supportRichText = false;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Overflow;
            text.raycastTarget = false;
            var element = go.AddComponent<LayoutElement>();
            element.minHeight = text.fontSize + 6f;
            element.preferredHeight = -1f;
            element.minWidth = element.preferredWidth = 0f;
            element.flexibleWidth = 1f;
            return text;
        }

        private static Text AddSectionHeader(Transform parent, string label, int fontSize = 12)
        {
            var text = AddText(parent, label, fontSize, TextAnchor.MiddleLeft, SectionHeaderColor);
            var heading = ResolveUiFont(true);
            if (heading != null && !string.IsNullOrEmpty(label) && label.All(c => c < 128 || heading.HasCharacter(c)))
                text.font = heading;
            text.fontStyle = FontStyle.Normal;
            var layout = text.GetComponent<LayoutElement>();
            layout.minHeight = Mathf.Max(layout.minHeight, 24f);
            return text;
        }

        private static InputField AddInput(Transform parent, string value, string placeholder, float flexibleWidth)
        {
            var go = CreateRect("Input " + placeholder, parent);
            var image = go.AddComponent<Image>();
            var input = go.AddComponent<InputField>();
            ItemSyncGlass.ApplyControl(input, image, true);
            var text = CreateRect("Text", go.transform).AddComponent<Text>();
            text.font = ResolveUiFont(false);
            text.fontSize = 20;
            text.color = TextColor;
            text.supportRichText = false;
            text.alignment = TextAnchor.MiddleLeft;
            text.raycastTarget = false;
            var rect = text.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(7f, 2f);
            rect.offsetMax = new Vector2(-7f, -2f);
            var placeholderText = CreateRect("Placeholder", go.transform).AddComponent<Text>();
            placeholderText.font = text.font;
            placeholderText.fontSize = 19;
            placeholderText.fontStyle = FontStyle.Italic;
            placeholderText.color = MutedTextColor;
            placeholderText.text = placeholder;
            placeholderText.alignment = TextAnchor.MiddleLeft;
            placeholderText.resizeTextForBestFit = true;
            placeholderText.resizeTextMinSize = 14;
            placeholderText.resizeTextMaxSize = 19;
            placeholderText.raycastTarget = false;
            placeholderText.rectTransform.anchorMin = Vector2.zero;
            placeholderText.rectTransform.anchorMax = Vector2.one;
            placeholderText.rectTransform.offsetMin = new Vector2(7f, 2f);
            placeholderText.rectTransform.offsetMax = new Vector2(-7f, -2f);
            input.textComponent = text;
            input.onValueChanged.AddListener(content =>
            {
                if (content.Any(c => c > 127 && !text.font.HasCharacter(c)))
                    text.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
            });
            input.placeholder = placeholderText;
            input.text = value ?? string.Empty;
            input.lineType = InputField.LineType.SingleLine;
            input.characterLimit = placeholder.IndexOf("code", StringComparison.OrdinalIgnoreCase) >= 0 ? 128 : 64;
            var layout = go.AddComponent<LayoutElement>();
            layout.minHeight = 36f;
            layout.preferredHeight = 36f;
            layout.minWidth = layout.preferredWidth = 0f;
            layout.flexibleWidth = flexibleWidth;
            return input;
        }

        private static Button AddButton(Transform parent, string label, Action action, float width, float height, bool primary = false)
        {
            var go = CreateRect("Button " + label, parent);
            var image = go.AddComponent<Image>();
            var button = go.AddComponent<Button>();
            ItemSyncGlass.ApplyControl(button, image, false, primary);
            button.onClick.AddListener(() => action?.Invoke());
            var text = CreateRect("Label", go.transform).AddComponent<Text>();
            text.text = label;
            text.supportRichText = false;
            text.font = ResolveUiFont(false);
            text.fontSize = 18;
            text.fontStyle = FontStyle.Normal;
            text.alignment = TextAnchor.MiddleCenter;
            text.color = primary ? ItemSyncGlass.Paper : TextColor;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = 14;
            text.resizeTextMaxSize = 18;
            text.raycastTarget = false;
            text.rectTransform.anchorMin = Vector2.zero;
            text.rectTransform.anchorMax = Vector2.one;
            text.rectTransform.offsetMin = new Vector2(6f, 3f);
            text.rectTransform.offsetMax = new Vector2(-6f, -3f);
            var layout = go.AddComponent<LayoutElement>();
            layout.minHeight = Mathf.Max(height, 31f);
            layout.preferredHeight = layout.minHeight;
            if (width > 0f) layout.minWidth = layout.preferredWidth = width;
            else
            {
                layout.minWidth = layout.preferredWidth = 0f;
                layout.flexibleWidth = 1f;
            }
            return button;
        }

        private static Toggle AddToggle(Transform parent, string label, bool value, Action<bool> changed, bool interactable = true)
        {
            var go = CreateRect("Toggle " + label, parent);
            var layout = go.AddComponent<LayoutElement>();
            layout.minWidth = layout.preferredWidth = 0f;
            layout.minHeight = 38f;
            layout.flexibleWidth = 1f;
            var bg = go.AddComponent<Image>();
            var toggle = go.AddComponent<Toggle>();
            ItemSyncGlass.ApplyControl(toggle, bg);
            toggle.interactable = interactable;
            var mark = CreateRect("Diamond", go.transform).AddComponent<Image>();
            mark.rectTransform.anchorMin = mark.rectTransform.anchorMax = new Vector2(0f, 0.5f);
            mark.rectTransform.anchoredPosition = new Vector2(13f, 0f);
            mark.rectTransform.sizeDelta = new Vector2(11f, 11f);
            mark.rectTransform.localRotation = Quaternion.Euler(0f, 0f, 45f);
            mark.raycastTarget = false;
            toggle.toggleTransition = Toggle.ToggleTransition.None;
            toggle.isOn = value;
            mark.color = value ? SectionHeaderColor : ItemSyncGlass.Rule;
            toggle.onValueChanged.AddListener(enabled => mark.color = enabled ? SectionHeaderColor : ItemSyncGlass.Rule);
            var text = CreateRect("Label", go.transform).AddComponent<Text>();
            text.text = label;
            text.supportRichText = false;
            text.font = ResolveUiFont(false);
            text.fontSize = 17;
            text.color = interactable ? TextColor : MutedTextColor;
            text.alignment = TextAnchor.MiddleLeft;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = 14;
            text.resizeTextMaxSize = 17;
            text.raycastTarget = false;
            text.rectTransform.anchorMin = new Vector2(0f, 0f);
            text.rectTransform.anchorMax = new Vector2(1f, 1f);
            text.rectTransform.offsetMin = new Vector2(24f, 0f);
            text.rectTransform.offsetMax = new Vector2(-3f, 0f);
            toggle.onValueChanged.AddListener(newValue => changed?.Invoke(newValue));
            return toggle;
        }

        private static void SetStretch(RectTransform rect, float inset)
        {
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = new Vector2(inset, inset);
            rect.offsetMax = new Vector2(-inset, -inset);
        }
    }
}
