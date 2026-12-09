using System.Diagnostics;
using System.Globalization;
using TuckPane.Controls;
using TuckPane.Core;
using TuckPane.Models;
using TuckPane.Services;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using Windows.Graphics;
using Windows.UI;
using WinUIEx;
using WinRT.Interop;

namespace TuckPane;

public sealed partial class ConsoleWindow : Window
{
    private readonly AppHost _host;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibilitySettings = new();
    private readonly OptionalEventSubscription? _accessibilitySubscription;
    private bool _settingsHighContrast;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _placementTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _themeSaveTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _stateSaveTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _hoverDelaySaveTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _uniformCompactScaleSaveTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _nameScaleSaveTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _errorInfoBarTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _idleReclaimTimer;
    private readonly SecondaryWindowIdleTracker _idleTracker = new();
    private long _idleReclaimGeneration;
    private long _showRequestVersion;
    private AppWindow? _appWindow;
    private Task<bool>? _manageSaveTask;
    private long _manageSaveVersion;
    private long _manageChangeVersion;
    private long _savedManageChangeVersion;
    private NativeWindowChromeController? _chrome;
    private XamlRoot? _consoleXamlRoot;
    private bool _applyingThemeLocally;
    private readonly SolidColorBrush _minimizeBackgroundBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _minimizeForegroundBrush = new(Colors.Black);
    private readonly SolidColorBrush _closeBackgroundBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _closeForegroundBrush = new(Colors.White);
    private bool _closingPermanently;
    private bool _restoringPlacement;
    private long _restorePlacementVersion;
    private bool _placementOnFallbackDisplay;
    private bool _componentReady;
    private bool _initialized;
    private bool _loadingEditor;
    private bool _loadingStartup;
    private bool _loadingFolderMenu;
    private bool _loadingOutsideClick;
    private bool _loadingNoteAlwaysOnTop;
    private bool _loadingEdgeGlow;
    private bool _loadingWindowAlignment;
    private bool _loadingRememberExpandedOrganizerPosition;
    private bool _loadingUniformCompactScales;
    private bool _changingUniformCompactScaleToggle;
    private bool _loadingNameScales;
    private bool _loadingPerformanceProfile;
    private bool _loadingExpandOnHover;
    private bool _loadingCollapseOnPointerLeave;
    private bool _loadingHoverDelays;
    private bool _loadingExclusiveExpansion;
    private bool _loadingLanguage;
    private bool _loadingTheme;
    private bool _loadingDefaultName;
    private bool _addNameWasEdited;
    private bool _adjustingAddControls;
    private bool _adjustingManageControls;
    private bool _suppressSelection;
    private bool _runtimeApplyScheduled;
    private bool _uniformCompactScaleApplyScheduled;
    private int _pendingUniformCompactScaleModes;
    private Guid? _selectedId;
    private Guid? _deferredSelection;
    private bool _refreshWhenShown;
    private OrganizerDefinition? _editing;
    private OrganizerVisualChange _pendingVisualChanges;
    private Visual? _fadingSettingsPage;
    private string _defaultAddName = string.Empty;
    private Guid _addOrganizerId = Guid.NewGuid();
    private string? _addStoragePath;
    private int _savedHoverExpandDelayMs;
    private int _savedPointerLeaveCollapseDelayMs;
    private int _savedStationPointerLeaveCollapseDelayMs;
    private int _savedStationActivationDistanceDip;
    private int _savedStationHoverExpandDelayMs;
    private double _savedUniformFloatingCompactScale;
    private double _savedUniformPositionedCompactScale;
    private double _savedCompactNameScale;
    private double _savedExpandedNameScale;
    private ThemeTarget _themeTarget = ThemeTarget.Organizer;
    private ThemeValues _savedOrganizerTheme;
    private ThemeValues _savedStationTheme;
    private ThemeValues _savedDockTheme;
    private List<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)>? _savedUniformFloatingSnapshots;
    private List<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)>? _savedUniformPositionedSnapshots;

    public ConsoleWindow(AppHost host)
    {
        _host = host;
        try
        {
            InitializeComponent();
            InitializeMaterialControls();
            ConsoleSurfaceHost.Visibility = Visibility.Collapsed;
            SettingsEdgeOverlay.Visibility = Visibility.Collapsed;
            ConsoleContentLayer.Loaded += ConsoleContentLayer_Loaded;
            ConsoleContentLayer.SizeChanged += ConsoleContentLayer_SizeChanged;
            _errorInfoBarTimer = DispatcherQueue.CreateTimer();
            _errorInfoBarTimer.Interval = TimeSpan.FromSeconds(3);
            _errorInfoBarTimer.IsRepeating = false;
            _errorInfoBarTimer.Tick += (_, _) =>
            {
                if (ConsoleInfoBar.Severity == InfoBarSeverity.Error) ConsoleInfoBar.IsOpen = false;
            };
            _idleReclaimTimer = DispatcherQueue.CreateTimer();
            _idleReclaimTimer.Interval = SecondaryWindowIdleTracker.DefaultIdleTimeout;
            _idleReclaimTimer.IsRepeating = false;
            _idleReclaimTimer.Tick += IdleReclaimTimer_Tick;
            _host.ThemeChanged += Host_ThemeChanged;
            _accessibilitySubscription = OptionalEventSubscription.TryCreate(
                () => _accessibilitySettings.HighContrastChanged += SettingsHighContrastChanged,
                () => _accessibilitySettings.HighContrastChanged -= SettingsHighContrastChanged,
                ex => AppLogger.Error("高对比度事件不可用；将在设置窗口激活时检查外观。", ex));
            ExtendsContentIntoTitleBar = true;
            SetTitleBar(TitleBarDragRegion);
            _componentReady = true;
            InitializeUnifiedExpandedControls();
            _defaultAddName = AppStrings.DefaultOrganizerName;
            _loadingDefaultName = true;
            AddNameBox.Text = _defaultAddName;
            _loadingDefaultName = false;
            UpdateAddStoragePath();
            UpdateDefaultStorageDirectory();
            ApplyLanguage();
            _savedOrganizerTheme = _host.State.GlobalSettings.GetTheme(ThemeTarget.Organizer);
            _savedStationTheme = _host.State.GlobalSettings.GetTheme(ThemeTarget.Station);
            _savedDockTheme = _host.State.GlobalSettings.GetTheme(ThemeTarget.Dock);
            ApplyTheme();
            _placementTimer = DispatcherQueue.CreateTimer();
            _placementTimer.Interval = TimeSpan.FromMilliseconds(450);
            _placementTimer.IsRepeating = false;
            _placementTimer.Tick += PlacementTimer_Tick;
            _themeSaveTimer = DispatcherQueue.CreateTimer();
            _themeSaveTimer.Interval = TimeSpan.FromMilliseconds(300);
            _themeSaveTimer.IsRepeating = false;
            _themeSaveTimer.Tick += ThemeSaveTimer_Tick;
            _stateSaveTimer = DispatcherQueue.CreateTimer();
            _stateSaveTimer.Interval = TimeSpan.FromMilliseconds(400);
            _stateSaveTimer.IsRepeating = false;
            _stateSaveTimer.Tick += StateSaveTimer_Tick;
            _savedHoverExpandDelayMs = _host.State.GlobalSettings.HoverExpandDelayMs;
            _savedPointerLeaveCollapseDelayMs = _host.State.GlobalSettings.PointerLeaveCollapseDelayMs;
            _savedStationPointerLeaveCollapseDelayMs = _host.State.GlobalSettings.StationPointerLeaveCollapseDelayMs;
            _savedStationActivationDistanceDip = _host.State.GlobalSettings.StationActivationDistanceDip;
            _savedStationHoverExpandDelayMs = _host.State.GlobalSettings.StationHoverExpandDelayMs;
            _hoverDelaySaveTimer = DispatcherQueue.CreateTimer();
            _hoverDelaySaveTimer.Interval = TimeSpan.FromMilliseconds(300);
            _hoverDelaySaveTimer.IsRepeating = false;
            _hoverDelaySaveTimer.Tick += HoverDelaySaveTimer_Tick;
            _savedUniformFloatingCompactScale = _host.State.GlobalSettings.UniformFloatingCompactScale;
            _savedUniformPositionedCompactScale = _host.State.GlobalSettings.UniformPositionedCompactScale;
            _uniformCompactScaleSaveTimer = DispatcherQueue.CreateTimer();
            _uniformCompactScaleSaveTimer.Interval = TimeSpan.FromMilliseconds(300);
            _uniformCompactScaleSaveTimer.IsRepeating = false;
            _uniformCompactScaleSaveTimer.Tick += UniformCompactScaleSaveTimer_Tick;
            CaptureSavedNameScales();
            _nameScaleSaveTimer = DispatcherQueue.CreateTimer();
            _nameScaleSaveTimer.Interval = TimeSpan.FromMilliseconds(300);
            _nameScaleSaveTimer.IsRepeating = false;
            _nameScaleSaveTimer.Tick += NameScaleSaveTimer_Tick;
            InitializeHoverMagnificationSliders();
            InitializeSliderCompletion();
            UpdateRememberExpandedOrganizerPositionToggle();
            UpdateUniformCompactScaleControls();
            UpdateNameScaleControls();
            UpdateHoverDelayControls();
            RootNavigation.SelectedItem = ManageNavItem;
            InitializeUpdates();
        }
        catch
        {
            CloseFailedConstruction();
            throw;
        }
    }

    public IntPtr Hwnd { get; private set; }
    internal Guid? SelectedOrganizerId => _selectedId;

    public void InitializeHostWindow()
    {
        if (_initialized) return;
        _initialized = true;
        Closed += ConsoleWindow_Closed;
        Hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(Hwnd));
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, false);
            presenter.IsResizable = true;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = true;
        }
        // The theme backdrop owns all desktop sampling and blur.  Keep the
        // native chrome from extending any frame into the client area so DWM
        // cannot add an independent sheet-of-glass blur.
        _chrome = new NativeWindowChromeController(Hwnd, DispatcherQueue, extendClientFrame: false, applyBorderLast: true,
            preferSystemCorners: true, appearanceWatcher: new(DispatcherQueue, _accessibilitySettings, _uiSettings, () =>
            {
                if (_closingPermanently) return;
                ApplyTheme();
                UpdateManageListItemSurfaces();
            }));
        Activated += ConsoleWindow_Activated;
        ApplyNativeWindowChrome();
        RestorePlacement();
        _appWindow.Changed += AppWindow_Changed;
        _appWindow.Closing += AppWindow_Closing;
    }

    public void ApplyTheme()
    {
        ConsoleRoot.RequestedTheme = ElementTheme.Light;
        ApplyConsoleSurfacePalette();
        Color background = GetSurfaceBrush("ConsolePageSurfaceBrush").Color;
        // Fill the full client area directly; DWM owns the one external rounded outline.
        if (ConsoleRoot.Background is SolidColorBrush existing) existing.Color = background;
        else ConsoleRoot.Background = new SolidColorBrush(background);
        UpdateConsoleSurfaceGeometry();
        ApplyNativeWindowChrome(refreshFrame: true);
        UpdateThemeControls();
    }

    public void RefreshAll(Guid? selectId = null)
    {
        if (!NativeMethods.IsWindowVisible(Hwnd))
        {
            _refreshWhenShown = true;
            _deferredSelection = selectId ?? _deferredSelection;
            return;
        }
        RefreshVisibleSettings(selectId);
    }

    private void RefreshVisibleSettings(Guid? selectId)
    {
        UpdateUnifiedExpandedControls();
        UpdateThemeControls();
        UpdateStartupToggle();
        UpdateFolderMenuControls();
        UpdateOutsideClickToggle();
        UpdateNoteAlwaysOnTopToggle();
        UpdateEdgeGlowToggle();
        UpdateWindowAlignmentToggle();
        UpdateRememberExpandedOrganizerPositionToggle();
        UpdateUniformCompactScaleControls();
        UpdateNameScaleControls();
        UpdatePerformanceProfileControls();
        UpdateExpandOnHoverToggle();
        UpdateCollapseOnPointerLeaveToggle();
        UpdateHoverDelayControls();
        UpdateExclusiveExpansionToggle();
        UpdateDefaultStorageDirectory();
        UpdateAddStoragePath();
        if (!_creationSession.IsSubmitting) PopulateManageList(selectId ?? _selectedId);
        UpdateTransferState();
        UpdateAddControls();
    }

    public void ApplyLanguage()
    {
        if (!_componentReady) return;
        bool replaceDefaultName = !_addNameWasEdited && string.IsNullOrWhiteSpace(_addStoragePath);
        _defaultAddName = AppStrings.DefaultOrganizerName;
        if (replaceDefaultName)
        {
            _loadingDefaultName = true;
            AddNameBox.Text = AddedPlacementMode == OrganizerPlacementMode.Dock ? AppStrings.Get("NavDocks") : _defaultAddName;
            _loadingDefaultName = false;
        }

        Title = AppStrings.Get("AppTitle");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ConsoleMinimizeButton, AppStrings.Get("WindowMinimize"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ConsoleCloseButton, AppStrings.Get("WindowClose"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ManageAddButton, AppStrings.Get("CreateInCategory"));
        ToolTipService.SetToolTip(ManageAddButton, AppStrings.Get("CreateInCategory"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(NoteAlwaysOnTopToggle, AppStrings.Get("NoteAlwaysOnTopTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DesktopMenuToggle, AppStrings.Get("DesktopMenuTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FolderMenuToggle, AppStrings.Get("FolderMenuTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(WindowAlignmentToggle, AppStrings.Get("WindowAlignmentTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UniformFloatingCompactScaleToggle, AppStrings.Get("UniformFloatingCompactScaleTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UniformFloatingCompactScaleSlider, AppStrings.Get("CompactScaleLabel"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UniformPositionedCompactScaleToggle, AppStrings.Get("UniformPositionedCompactScaleTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(UniformPositionedCompactScaleSlider, AppStrings.Get("CompactScaleLabel"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CompactNameScaleSlider, AppStrings.Get("CompactNameScaleTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExpandedNameScaleSlider, AppStrings.Get("ExpandedNameScaleTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PerformanceProfileCombo, AppStrings.Get("PerformanceProfileTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExpandOnHoverToggle, AppStrings.Get("ExpandOnHoverTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CollapseOnPointerLeaveToggle, AppStrings.Get("CollapseOnPointerLeaveTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HoverExpandDelaySlider, AppStrings.Get("HoverExpandDelayLabel"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PointerLeaveCollapseDelaySlider, AppStrings.Get("PointerLeaveCollapseDelayLabel"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StationActivationDistanceSlider, AppStrings.Get("StationActivationDistanceTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StationHoverExpandDelaySlider, AppStrings.Get("StationHoverExpandDelayTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(StationPointerLeaveCollapseDelaySlider, AppStrings.Get("StationPointerLeaveCollapseDelayTitle"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExclusiveExpansionToggle, AppStrings.Get("ExclusiveExpansionTitle"));
        SystemNavItem.Content = AppStrings.Get("NavSystem");
        DisplayNavItem.Content = AppStrings.Get("NavDisplay");
        MenuNavItem.Content = AppStrings.Get("NavMenus");
        InteractionNavItem.Content = AppStrings.Get("NavInteraction");
        ThemeNavItem.Content = AppStrings.Get("NavTheme");
        ManageNavItem.Content = AppStrings.Get("NavOrganizers");
        StationNavItem.Content = AppStrings.Get("NavStations");
        DockNavItem.Content = AppStrings.Get("NavDocks");
        RefreshUpdates();
        UpdateManageCategoryHeader();
        MissingStorageInfo.Title = AppStrings.Get("MissingStorage");
        ApplyLocalizedTree(ConsoleRoot);
        LocalizeMaterialControls();
        UpdateOrganizerPreferenceControls();
        UpdateUnifiedExpandedControls();
        UpdateFolderMenuControls();
        PopulateDisplayCombos();
        ApplyTypography(ConsoleRoot);
        foreach (Control control in new Control[] { SystemNavItem, DisplayNavItem, MenuNavItem, InteractionNavItem, ThemeNavItem, ManageNavItem, StationNavItem, DockNavItem })
        {
            control.FontFamily = new FontFamily(AppStrings.FontFamily);
            control.CharacterSpacing = AppStrings.CharacterSpacing;
        }
        _loadingLanguage = true;
        LanguageCombo.SelectedIndex = (int)_host.State.GlobalSettings.Language;
        _loadingLanguage = false;
        UpdateAddStoragePath();
        _errorInfoBarTimer.Stop();
        ConsoleInfoBar.IsOpen = false;
        PopulateManageList(_selectedId);
        UpdateAddControls();
        UpdateUniformCompactScaleControls();
        UpdateNameScaleControls();
        UpdateHoverDelayControls();
        UpdateThemeControls();
    }

    public void UpdateTransferState()
    {
        if (DeleteOrganizerButton is not null) DeleteOrganizerButton.IsEnabled = _selectedId is not null && !_host.TransferQueue.IsActive;
    }

    public void HideToTray() => _ = HideToTrayAsync();

    private async Task HideToTrayAsync()
    {
        long showRequestVersion = _showRequestVersion;
        await FlushPendingPlacementAsync();
        if (!await FlushPendingSliderSavesAsync()) return;
        if (!await FlushPendingManageChangesAsync()) return;
        if (_closingPermanently || showRequestVersion != _showRequestVersion) return;
        ++_settingsViewVersion;
        _creationSession.Close();
        LeaveCreationEditor();
        StopSettingsPageFade();
        _appWindow?.Hide();
        UpdateMaterialVisibility(false);
        ScheduleIdleReclaim();
    }

    private void ScheduleIdleReclaim()
    {
        if (_closingPermanently || NativeMethods.IsWindowVisible(Hwnd)) return;
        _idleReclaimGeneration = _idleTracker.MarkHiddenEligible(Environment.TickCount64);
        _idleReclaimTimer.Stop();
        _idleReclaimTimer.Interval = SecondaryWindowIdleTracker.DefaultIdleTimeout;
        _idleReclaimTimer.Start();
    }

    private void CancelIdleReclaim()
    {
        _idleTracker.Cancel();
        _idleReclaimTimer.Stop();
    }

    private bool HasPendingUnsavedWork() =>
        _placementTimer.IsRunning ||
        _themeSaveTimer.IsRunning ||
        _stateSaveTimer.IsRunning ||
        _hoverDelaySaveTimer.IsRunning ||
        _uniformCompactScaleSaveTimer.IsRunning ||
        _nameScaleSaveTimer.IsRunning ||
        _hoverMagnificationSaveTimer?.IsRunning == true ||
        _unifiedExpandedSaveTimer?.IsRunning == true ||
        _unifiedExpandedDirty ||
        _unifiedExpandedSaveTask is { IsCompleted: false } ||
        _manageChangeVersion > _savedManageChangeVersion ||
        _manageSaveTask is { IsCompleted: false } ||
        _exportingDiagnostics ||
        _deleteDialogOpen ||
        _host.TransferQueue.IsActive;

    private void IdleReclaimTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_closingPermanently || NativeMethods.IsWindowVisible(Hwnd)) return;
        if (HasPendingUnsavedWork())
        {
            ScheduleIdleReclaim();
            return;
        }
        if (!_idleTracker.ShouldReclaim(_idleReclaimGeneration, Environment.TickCount64, SecondaryWindowIdleTracker.DefaultIdleTimeout))
        {
            return;
        }
        _host.ReclaimConsoleWindow(this);
    }

    private void ConsoleMinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_appWindow?.Presenter is OverlappedPresenter presenter) presenter.Minimize();
    }

    private void ConsoleCloseButton_Click(object sender, RoutedEventArgs e) => HideToTray();

    private void ConsoleMinimizeButton_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        SetMinimizeButtonState(pressed: false);

    private void ConsoleMinimizeButton_PointerPressed(object sender, PointerRoutedEventArgs e) =>
        SetMinimizeButtonState(pressed: true);

    private void ConsoleMinimizeButton_PointerReleased(object sender, PointerRoutedEventArgs e) =>
        SetMinimizeButtonState(ConsoleMinimizeButton.IsPointerOver, pressed: false);

    private void ConsoleMinimizeButton_PointerExited(object sender, PointerRoutedEventArgs e) =>
        SetMinimizeButtonState(hovered: false, pressed: false);

    private void SetMinimizeButtonState(bool hovered = true, bool pressed = false)
    {
        Color foreground = ((SolidColorBrush)ConsoleRoot.Resources["ConsolePrimaryTextBrush"]).Color;
        _minimizeBackgroundBrush.Color = hovered
            ? ColorHelper.FromArgb(pressed ? (byte)42 : (byte)24, foreground.R, foreground.G, foreground.B)
            : Colors.Transparent;
        _minimizeForegroundBrush.Color = foreground;
        if (!ReferenceEquals(ConsoleMinimizeButton.Background, _minimizeBackgroundBrush))
            ConsoleMinimizeButton.Background = _minimizeBackgroundBrush;
        if (!ReferenceEquals(ConsoleMinimizeButton.Foreground, _minimizeForegroundBrush))
            ConsoleMinimizeButton.Foreground = _minimizeForegroundBrush;
    }

    private void ConsoleCloseButton_PointerEntered(object sender, PointerRoutedEventArgs e) =>
        SetCloseButtonState(hovered: true, pressed: false);

    private void ConsoleCloseButton_PointerPressed(object sender, PointerRoutedEventArgs e) =>
        SetCloseButtonState(hovered: true, pressed: true);

    private void ConsoleCloseButton_PointerReleased(object sender, PointerRoutedEventArgs e) =>
        SetCloseButtonState(ConsoleCloseButton.IsPointerOver, pressed: false);

    private void ConsoleCloseButton_PointerExited(object sender, PointerRoutedEventArgs e) =>
        SetCloseButtonState(hovered: false, pressed: false);

    private void SetCloseButtonState(bool hovered, bool pressed)
    {
        bool highContrast = _accessibilitySettings.HighContrast;
        _closeBackgroundBrush.Color = hovered
            ? highContrast
                ? _uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent)
                : pressed ? ColorHelper.FromArgb(255, 164, 38, 25) : ColorHelper.FromArgb(255, 196, 43, 28)
            : Colors.Transparent;
        if (!ReferenceEquals(ConsoleCloseButton.Background, _closeBackgroundBrush))
            ConsoleCloseButton.Background = _closeBackgroundBrush;
        if (hovered)
        {
            _closeForegroundBrush.Color = highContrast
                ? _uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background)
                : Colors.White;
            if (!ReferenceEquals(ConsoleCloseButton.Foreground, _closeForegroundBrush))
                ConsoleCloseButton.Foreground = _closeForegroundBrush;
        }
        else
        {
            ConsoleCloseButton.Foreground = (Brush)ConsoleRoot.Resources["ConsolePrimaryTextBrush"];
        }
    }

    public void ShowAndActivate(Guid? organizerId = null)
    {
        ++_showRequestVersion;
        CancelIdleReclaim();
        bool reuseVisiblePage = organizerId is null && NativeMethods.IsWindowVisible(Hwnd) && !_refreshWhenShown;
        if (!reuseVisiblePage)
        {
            ++_settingsViewVersion;
            CaptureCreationDraft();
            LeaveCreationEditor();
        }
        if (_appWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        _appWindow?.Show();
        Activate();
        _ = NativeMethods.SetForegroundWindow(Hwnd);
        if (reuseVisiblePage) return;
        Guid? selection = organizerId ?? _deferredSelection ?? _selectedId;
        _deferredSelection = null;
        SelectManageCategory(selection);
        ShowPage(ManagePage);
        if (_refreshWhenShown)
        {
            _refreshWhenShown = false;
            RefreshVisibleSettings(selection);
        }
        else PopulateManageList(selection);
    }

    public void ClosePermanently()
    {
        CancelIdleReclaim();
        _closingPermanently = true;
        Close();
    }

    private void CloseFailedConstruction()
    {
        _closingPermanently = true;
        try
        {
            DetachSettingsSubscriptions();
        }
        catch (Exception ex) { AppLogger.Error("Failed to release Settings initialization resources.", ex); }
        try { Close(); }
        catch (Exception ex) { AppLogger.Error("Failed to close an unfinished Settings window.", ex); }
    }

    private void DetachSettingsSubscriptions()
    {
        _host.ThemeChanged -= Host_ThemeChanged;
        _host.Updates.Changed -= UpdatesChanged;
        _materialEffectsSubscription?.Dispose();
        _accessibilitySubscription?.Dispose();
    }

    internal bool CanShowExitConfirmation =>
        _appWindow is { IsVisible: true } window &&
        window.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized } &&
        ConsoleRoot.XamlRoot is not null;

    public async Task<bool> ConfirmCancelTransferAndExitAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = ConsoleRoot.XamlRoot,
            Title = AppStrings.Get("FilesMovingTitle"),
            Content = AppStrings.Get("FilesMovingMessage"),
            PrimaryButtonText = AppStrings.Get("CancelTransferAndExit"),
            CloseButtonText = AppStrings.Get("ContinueWaiting"),
            DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    internal void ShowExitPending()
    {
        ShowAndActivate();
        ShowError(AppStrings.Get("ExitPendingTitle"), AppStrings.Get("ExitPendingMessage"));
        ConsoleInfoBar.Severity = InfoBarSeverity.Warning;
    }

    internal async Task<bool> FlushPendingThemeSaveAsync()
    {
        return await FlushPendingSliderSavesAsync();
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closingPermanently) return;
        args.Cancel = true;
        HideToTray();
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_restoringPlacement || _closingPermanently ||
            !NativeMethods.IsWindowVisible(Hwnd) ||
            sender.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            return;
        }
        if (args.DidSizeChange)
        {
            DisplayInfo display = DisplayPlacementService.ForBounds(new NativeMethods.RECT
            {
                Left = sender.Position.X,
                Top = sender.Position.Y,
                Right = sender.Position.X + sender.Size.Width,
                Bottom = sender.Position.Y + sender.Size.Height
            });
            int minimumWidth = (int)Math.Round(860 * display.Scale);
            int minimumHeight = (int)Math.Round(600 * display.Scale);
            if (sender.Size.Width < minimumWidth || sender.Size.Height < minimumHeight)
            {
                sender.Resize(new SizeInt32(Math.Max(minimumWidth, sender.Size.Width), Math.Max(minimumHeight, sender.Size.Height)));
            }
            ApplyNativeWindowChrome();
        }
        if (args.DidPositionChange || args.DidSizeChange)
        {
            _placementTimer.Stop();
            _placementTimer.Start();
        }
    }

    private void ConsoleWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        ApplyNativeWindowChrome();
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            RefreshSettingsAccessibility();
            if (_materialPageVisible && _materialEffectsSubscription is null) UpdateThemeControls();
            UpdateFolderMenuControls();
        }
    }

    private void ConsoleWindow_Closed(object sender, WindowEventArgs args)
    {
        StopSettingsPageFade();
        if (_runtimeApplyScheduled)
        {
            CompositionTarget.Rendering -= ApplyPendingRuntimeChanges;
            _runtimeApplyScheduled = false;
        }
        if (_uniformCompactScaleApplyScheduled)
        {
            CompositionTarget.Rendering -= ApplyPendingUniformCompactScaleChanges;
            _uniformCompactScaleApplyScheduled = false;
        }
        if (_appWindow is not null)
        {
            _appWindow.Changed -= AppWindow_Changed;
            _appWindow.Closing -= AppWindow_Closing;
        }
        ConsoleContentLayer.Loaded -= ConsoleContentLayer_Loaded;
        ConsoleContentLayer.SizeChanged -= ConsoleContentLayer_SizeChanged;
        AttachConsoleXamlRoot(null);
        DetachSettingsSubscriptions();
        _materialPageVisible = false;
        ReleaseMaterialPreviews();
        foreach (var (row, token) in _settingRowVisibilityTokens)
            row.UnregisterPropertyChangedCallback(UIElement.VisibilityProperty, token);
        _settingRowVisibilityTokens.Clear();
        _placementTimer.Stop();
        _themeSaveTimer.Stop();
        _stateSaveTimer.Stop();
        _hoverDelaySaveTimer.Stop();
        _uniformCompactScaleSaveTimer.Stop();
        _nameScaleSaveTimer.Stop();
        _errorInfoBarTimer.Stop();
        CancelIdleReclaim();
        _idleReclaimTimer.Tick -= IdleReclaimTimer_Tick;
        _hoverMagnificationSaveTimer?.Stop();
        Activated -= ConsoleWindow_Activated;
        Closed -= ConsoleWindow_Closed;
        _chrome?.Dispose();
        _chrome = null;
    }

    private void ConsoleContentLayer_Loaded(object sender, RoutedEventArgs e)
    {
        AttachConsoleXamlRoot(ConsoleContentLayer.XamlRoot);
        UpdateConsoleSurfaceGeometry();
    }

    private void ConsoleContentLayer_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateConsoleSurfaceGeometry();

    private void AttachConsoleXamlRoot(XamlRoot? next)
    {
        if (ReferenceEquals(_consoleXamlRoot, next)) return;
        if (_consoleXamlRoot is not null) _consoleXamlRoot.Changed -= ConsoleXamlRoot_Changed;
        _consoleXamlRoot = next;
        if (_consoleXamlRoot is not null) _consoleXamlRoot.Changed += ConsoleXamlRoot_Changed;
    }

    private void ConsoleXamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateConsoleSurfaceGeometry();

    private void UpdateConsoleSurfaceGeometry()
    {
        if (!ConsoleContentLayer.IsLoaded) return;
        ElementCompositionPreview.GetElementVisual(ConsoleContentLayer).Clip = null;
        // Includes monitor DPI changes. No extra XAML alpha edge is introduced.
        _chrome?.QueueApply();
    }

    private void ApplyNativeWindowChrome(bool refreshFrame = false)
    {
        if (Hwnd == IntPtr.Zero) return;
        if (_appWindow is null) return;
        // Configure AppWindow first, and only when a value changes. Apply the
        // native border policy after WinUI has finished this event turn.
        if (_appWindow.TitleBar.ButtonBackgroundColor != Colors.Transparent)
            _appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        if (_appWindow.TitleBar.ButtonInactiveBackgroundColor != Colors.Transparent)
            _appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        _chrome?.QueueApply(refreshFrame);
    }

    private void ApplyConsoleSurfacePalette()
    {
        bool highContrast = _accessibilitySettings.HighContrast;
        _settingsHighContrast = highContrast;
        Color ColorFor(uint argb, Windows.UI.ViewManagement.UIElementType systemColor) => highContrast
            ? _uiSettings.UIElementColor(systemColor) : FromArgb(argb);
        Color pane = ColorFor(0xFFF5F5F7, Windows.UI.ViewManagement.UIElementType.Window);
        Color page = pane;
        Color card = ColorFor(0xFFFFFFFF, Windows.UI.ViewManagement.UIElementType.Window);
        Color title = pane;
        Color manageRow = card;
        Color listItem = card;
        Color selectedListItem = ColorFor(0xFFEAF3FF, Windows.UI.ViewManagement.UIElementType.Highlight);
        Color selectionAccent = ColorFor(0xFF007AFF, Windows.UI.ViewManagement.UIElementType.Highlight);
        Color primaryText = ColorFor(0xFF1D1D1F, Windows.UI.ViewManagement.UIElementType.WindowText);
        Color generalRowBorder = ColorFor(0xFFE5E5EA, Windows.UI.ViewManagement.UIElementType.WindowText);
        Color manageBorder = generalRowBorder;
        Color secondaryText = ColorFor(0xFF6E6E73, Windows.UI.ViewManagement.UIElementType.GrayText);
        Color input = ColorFor(0xFFF5F5F7, Windows.UI.ViewManagement.UIElementType.ButtonFace);
        Color sliderThumb = ColorFor(0xFFFFFFFF, Windows.UI.ViewManagement.UIElementType.HighlightText);
        Color sliderActive = selectionAccent;
        Color sliderInactive = ColorFor(0xFFD1D1D6, Windows.UI.ViewManagement.UIElementType.GrayText);
        Color sliderThumbBorder = ColorFor(0xFFC7C7CC, Windows.UI.ViewManagement.UIElementType.WindowText);
        Color sliderFocusPrimary = selectionAccent;
        Color sliderFocusSecondary = card;
        ApplyNativeControlPalette(highContrast);

        SetSurfaceBrush("ConsolePaneSurfaceBrush", pane);
        SetSurfaceBrush("NavigationViewDefaultPaneBackground", pane);
        SetSurfaceBrush("ConsolePageSurfaceBrush", page);
        SetSurfaceBrush("ConsoleCardSurfaceBrush", card);
        SetSurfaceBrush("ConsoleGeneralRowBorderBrush", generalRowBorder);
        SetSurfaceBrush("ConsoleTitleBarSurfaceBrush", title);
        SetSurfaceBrush("ConsoleManageRowSurfaceBrush", manageRow);
        SetSurfaceBrush("ConsoleManageRowBorderBrush", manageBorder);
        SetSurfaceBrush("ConsoleListItemSurfaceBrush", listItem);
        SetSurfaceBrush("ConsoleListItemSelectedSurfaceBrush", selectedListItem);
        SetSurfaceBrush("ListViewItemBackground", listItem);
        SetSurfaceBrush("ListViewItemBackgroundDisabled", listItem);
        SetSurfaceBrush("ListViewItemBackgroundPointerOver", ColorFor(0xFFEBEBEF, Windows.UI.ViewManagement.UIElementType.ButtonFace));
        SetSurfaceBrush("ListViewItemBackgroundPressed", ColorFor(0xFFE2E2E7, Windows.UI.ViewManagement.UIElementType.ButtonFace));
        foreach (string key in new[] { "ListViewItemBackgroundSelected", "ListViewItemBackgroundSelectedUnfocused",
            "ListViewItemBackgroundSelectedPointerOver", "ListViewItemBackgroundSelectedPressed" })
            SetSurfaceBrush(key, selectedListItem);
        SetSurfaceBrush("ConsoleSelectionAccentBrush", selectionAccent);
        SetSurfaceBrush("ConsolePrimaryTextBrush", primaryText);
        SetSurfaceBrush("ConsoleSecondaryTextBrush", secondaryText);
        SetSurfaceBrush("ConsoleInputSurfaceBrush", input);
        SetSurfaceBrush("ConsoleSliderActiveBrush", sliderActive);
        SetSurfaceBrush("ConsoleSliderInactiveBrush", sliderInactive);
        SetSurfaceBrush("ConsoleSliderThumbBorderBrush", sliderThumbBorder);
        SetSurfaceBrush("ConsoleSliderFocusPrimaryBrush", sliderFocusPrimary);
        SetSurfaceBrush("ConsoleSliderFocusSecondaryBrush", sliderFocusSecondary);
        SetSurfaceBrush("SliderThumbBackground", sliderThumb);
        SetSurfaceBrush("SliderThumbBackgroundPointerOver", sliderThumb);
        SetSurfaceBrush("SliderThumbBackgroundPressed", sliderThumb);
        SetSurfaceBrush("SliderThumbBackgroundDisabled", ColorHelper.FromArgb(115, sliderThumb.R, sliderThumb.G, sliderThumb.B));
        SetSurfaceBrush("SliderThumbBorderBrush", sliderThumbBorder);
        SetSurfaceBrush("SliderTrackFill", sliderInactive);
        SetSurfaceBrush("SliderTrackFillPointerOver", sliderInactive);
        SetSurfaceBrush("SliderTrackFillPressed", sliderInactive);
        SetSurfaceBrush("SliderTrackFillDisabled", ColorHelper.FromArgb(115, sliderInactive.R, sliderInactive.G, sliderInactive.B));
        SetSurfaceBrush("SliderTrackValueFill", sliderActive);
        SetSurfaceBrush("SliderTrackValueFillPointerOver", sliderActive);
        SetSurfaceBrush("SliderTrackValueFillPressed", sliderActive);
        SetSurfaceBrush("SliderTrackValueFillDisabled", ColorHelper.FromArgb(115, sliderActive.R, sliderActive.G, sliderActive.B));
        if (_componentReady)
        {
            VisitTree(ConsoleRoot, element =>
            {
                if (element is ConsoleSlider slider)
                {
                    slider.Background = GetSurfaceBrush("ConsoleSliderInactiveBrush");
                    slider.Foreground = GetSurfaceBrush("ConsoleSliderActiveBrush");
                    slider.SetThumbPalette(sliderThumb, sliderThumbBorder);
                }
            });
        }
    }

    private void SetSurfaceBrush(string key, Windows.UI.Color color)
    {
        if (ConsoleRoot.Resources[key] is SolidColorBrush brush) brush.Color = color;
    }

    private SolidColorBrush GetSurfaceBrush(string key) => (SolidColorBrush)ConsoleRoot.Resources[key];

    private void RestorePlacement()
    {
        if (_appWindow is null) return;
        ConsolePlacement? saved = _host.State.ConsolePlacement;
        if (saved is not null && !StateStore.IsValidConsolePlacement(saved))
        {
            saved = null;
        }
        DisplayInfo display = DisplayPlacementService.ResolveDisplay(saved?.MonitorId, saved?.MonitorDevice, out bool isFallback);
        _placementOnFallbackDisplay = isFallback;
        if (saved is not null)
        {
            DisplayPlacementService.BackfillMonitorIdentity(saved, display, isFallback);
        }
        int width = (int)Math.Round(Math.Max(860, saved?.WidthDip ?? 960) * display.Scale);
        int height = (int)Math.Round(Math.Max(600, saved?.HeightDip ?? 680) * display.Scale);
        int x = saved is null ? display.Work.Left + (display.Work.Width - width) / 2 : display.Work.Left + (int)Math.Round(saved.XDip * display.Scale);
        int y = saved is null ? display.Work.Top + (display.Work.Height - height) / 2 : display.Work.Top + (int)Math.Round(saved.YDip * display.Scale);
        NativeMethods.RECT bounds = DisplayPlacementService.ClampOverlappedWindow(
            new NativeMethods.RECT { Left = x, Top = y, Right = x + width, Bottom = y + height },
            display.Work,
            DisplayPlacementService.TryGetOverlappedFrameInsets(Hwnd, display.Scale));
        _restoringPlacement = true;
        long restoreVersion = ++_restorePlacementVersion;
        _appWindow.MoveAndResize(new RectInt32(bounds.Left, bounds.Top, bounds.Width, bounds.Height));
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_restorePlacementVersion == restoreVersion) _restoringPlacement = false;
            }))
        {
            _restoringPlacement = false;
        }
    }

    internal void HandleDisplayTopologyChanged()
    {
        if (_closingPermanently || _appWindow is null) return;
        ConsolePlacement? saved = _host.State.ConsolePlacement;
        if (saved is null || !StateStore.IsValidConsolePlacement(saved)) return;
        _ = DisplayPlacementService.ResolveDisplay(saved.MonitorId, saved.MonitorDevice, out bool isFallback);
        if (isFallback)
        {
            _placementOnFallbackDisplay = true;
            return;
        }
        if (_placementOnFallbackDisplay)
        {
            RestorePlacement();
        }
    }

    internal async Task FlushPendingPlacementAsync()
    {
        if (!_placementTimer.IsRunning) return;
        _placementTimer.Stop();
        try { await SavePlacementAsync(); }
        catch (Exception ex) { AppLogger.Error("无法在退出前保存总控台位置。", ex); }
    }

    internal void FlushPlacementSync()
    {
        if (!_placementTimer.IsRunning) return;
        _placementTimer.Stop();
        CapturePlacementInMemory();
    }

    private bool CapturePlacementInMemory()
    {
        if (_appWindow is null || _closingPermanently ||
            _appWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Restored })
        {
            return false;
        }
        DisplayInfo display = DisplayPlacementService.ForBounds(new NativeMethods.RECT
        {
            Left = _appWindow.Position.X,
            Top = _appWindow.Position.Y,
            Right = _appWindow.Position.X + _appWindow.Size.Width,
            Bottom = _appWindow.Position.Y + _appWindow.Size.Height
        });
        var candidate = new ConsolePlacement
        {
            MonitorDevice = display.Device,
            MonitorId = string.IsNullOrWhiteSpace(display.MonitorId) ? null : display.MonitorId,
            XDip = (_appWindow.Position.X - display.Work.Left) / display.Scale,
            YDip = (_appWindow.Position.Y - display.Work.Top) / display.Scale,
            WidthDip = _appWindow.Size.Width / display.Scale,
            HeightDip = _appWindow.Size.Height / display.Scale
        };
        if (!StateStore.IsValidConsolePlacement(candidate)) return false;
        _placementOnFallbackDisplay = false;
        _host.State.ConsolePlacement = candidate;
        return true;
    }

    private async Task SavePlacementAsync()
    {
        if (!CapturePlacementInMemory()) return;
        await _host.SaveStateAsync();
    }

    private async void PlacementTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        try
        {
            await SavePlacementAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法保存总控台位置。", ex);
            ShowError(AppStrings.Get("SaveConfigurationError"), ex.Message);
        }
    }

    private async void RootNavigation_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_restoringNavigation || args.SelectedItemContainer?.Tag is not string tag) return;
        long version = ++_settingsViewVersion;
        NavigationViewItemBase nextItem = args.SelectedItemContainer;
        FrameworkElement page = tag switch
        {
            "system" => SystemPage,
            "display" => DisplayPage,
            "menus" => MenuPage,
            "interaction" => InteractionPage,
            "theme" => ThemePage,
            "update" => UpdatePage,
            _ => ManagePage
        };
        if (!await FlushPendingSliderSavesAsync() || !await FlushPendingManageChangesAsync())
        {
            if (version == _settingsViewVersion && _activeNavigationItem is not null)
            {
                _restoringNavigation = true;
                RootNavigation.SelectedItem = _activeNavigationItem;
                _restoringNavigation = false;
            }
            return;
        }
        if (version != _settingsViewVersion) return;
        CaptureCreationDraft();
        LeaveCreationEditor();
        _activeNavigationItem = nextItem;
        if (ReferenceEquals(page, ThemePage))
        {
            _themeTarget = ThemeTarget.Organizer;
            UpdateThemeControls();
        }
        if (ReferenceEquals(page, ManagePage))
        {
            _manageCategory = tag == "stations" ? ThemeTarget.Station : tag == "docks" ? ThemeTarget.Dock : ThemeTarget.Organizer;
            UpdateManageCategoryHeader();
            PopulateManageList(_selectedId);
            UpdateCreationAvailability();
        }
        // The new category must own the controls before animation makes them interactive.
        ShowPageWithTransition(page);
    }

    private void ShowPage(FrameworkElement page)
    {
        StopSettingsPageFade();
        foreach (FrameworkElement candidate in new FrameworkElement[] { SystemPage, DisplayPage, MenuPage, InteractionPage, ThemePage, ManagePage, UpdatePage }) candidate.Visibility = ReferenceEquals(candidate, page) ? Visibility.Visible : Visibility.Collapsed;
        UpdateMaterialVisibility(ReferenceEquals(page, ThemePage));
    }

    private void StopSettingsPageFade()
    {
        if (_fadingSettingsPage is not { } visual) return;
        _fadingSettingsPage = null;
        visual.StopAnimation(nameof(Visual.Opacity));
        visual.Opacity = 1;
    }

    private void UpdateStartupToggle()
    {
        if (StartupToggle is null) return;
        _loadingStartup = true;
        StartupToggle.IsOn = _host.State.GlobalSettings.StartWithWindows;
        _loadingStartup = false;
    }

    private void UpdateFolderMenuControls(string? error = null)
    {
        UpdateDesktopMenuControls();
        if (!_componentReady) return;
        _loadingFolderMenu = true;
        try
        {
            FolderContextMenuState state = _host.FolderContextMenu.ReadState();
            FolderMenuToggle.IsOn = state.Status == FolderContextMenuStatus.Enabled;
            FolderMenuRepairButton.Visibility = error is not null || state.Status is FolderContextMenuStatus.Broken or FolderContextMenuStatus.OtherCopy
                ? Visibility.Visible : Visibility.Collapsed;
            FolderMenuStatusText.Text = error ?? (state.Status switch
            {
                FolderContextMenuStatus.Broken => AppStrings.Get("FolderMenuBroken"),
                FolderContextMenuStatus.OtherCopy => AppStrings.Get("FolderMenuOtherCopy"),
                _ => string.Empty
            });
        }
        catch (Exception ex)
        {
            FolderMenuToggle.IsOn = false;
            FolderMenuStatusText.Text = AppStrings.Get("FolderMenuErrorTitle") + " " + ex.Message;
            FolderMenuRepairButton.Visibility = Visibility.Visible;
        }
        finally
        {
            FolderMenuStatusText.Visibility = string.IsNullOrEmpty(FolderMenuStatusText.Text) ? Visibility.Collapsed : Visibility.Visible;
            _loadingFolderMenu = false;
        }
    }

    private void FolderMenuToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingFolderMenu) return;
        SetFolderMenuEnabled(FolderMenuToggle.IsOn);
    }

    private void FolderMenuRepairButton_Click(object sender, RoutedEventArgs e) => SetFolderMenuEnabled(true);

    private void SetFolderMenuEnabled(bool enabled)
    {
        string? error = null;
        try
        {
            if (enabled) _host.FolderContextMenu.Enable(AppStrings.Get("FolderMenuCommand"));
            else _host.FolderContextMenu.Disable();
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新文件夹右键菜单。", ex);
            error = AppStrings.Get("FolderMenuErrorTitle") + " " + ex.Message;
            ShowError(AppStrings.Get("FolderMenuErrorTitle"), ex.Message);
        }
        UpdateFolderMenuControls(error);
    }

    private async void StartupToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingStartup) return;
        try
        {
            await _host.SetStartupAsync(StartupToggle.IsOn);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新开机启动设置。", ex);
            UpdateStartupToggle();
            ShowError(AppStrings.Get("StartupErrorTitle"), ex.Message);
        }
    }

    private void UpdateDefaultStorageDirectory()
    {
        if (DefaultStorageDirectoryBox is not null)
            DefaultStorageDirectoryBox.Text = AppPaths.ResolveDefaultStorageDirectory(_host.State.GlobalSettings);
    }

    private async void ChooseDefaultStorageDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_appWindow is null) return;
        try
        {
            var picker = new FolderPicker(_appWindow.Id)
            {
                Title = AppStrings.Get("SelectDefaultStorageDirectoryTitle"),
                CommitButtonText = AppStrings.Get("SelectStorageFolderCommit"),
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            string current = AppPaths.ResolveDefaultStorageDirectory(_host.State.GlobalSettings);
            picker.SuggestedStartFolder = Directory.Exists(current) ? current : AppPaths.WindowsRoot;
            PickFolderResult? result = await picker.PickSingleFolderAsync();
            if (result is null || string.IsNullOrWhiteSpace(result.Path)) return;
            await _host.SetDefaultStorageDirectoryAsync(result.Path);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新默认存储目录。", ex);
            ShowError(AppStrings.Get("DefaultStorageDirectoryErrorTitle"), ex.Message);
        }
    }

    private async void ResetDefaultStorageDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _host.SetDefaultStorageDirectoryAsync(null);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法恢复默认存储目录。", ex);
            ShowError(AppStrings.Get("DefaultStorageDirectoryErrorTitle"), ex.Message);
        }
    }

    private void UpdateOutsideClickToggle()
    {
        if (CollapseOutsideToggle is null) return;
        _loadingOutsideClick = true;
        CollapseOutsideToggle.IsOn = _host.State.GlobalSettings.CollapseOnOutsideClick;
        _loadingOutsideClick = false;
    }

    private async void CollapseOutsideToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingOutsideClick) return;
        try
        {
            await _host.SetCollapseOnOutsideClickAsync(CollapseOutsideToggle.IsOn);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新外部点击收缩设置。", ex);
            UpdateOutsideClickToggle();
            ShowError(AppStrings.Get("CollapseOutsideErrorTitle"), ex.Message);
        }
    }

    private void UpdateNoteAlwaysOnTopToggle()
    {
        if (NoteAlwaysOnTopToggle is null) return;
        _loadingNoteAlwaysOnTop = true;
        NoteAlwaysOnTopToggle.IsOn = _host.State.GlobalSettings.NoteAlwaysOnTop;
        _loadingNoteAlwaysOnTop = false;
    }

    private async void NoteAlwaysOnTopToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingNoteAlwaysOnTop) return;
        try
        {
            await _host.SetNoteAlwaysOnTopAsync(NoteAlwaysOnTopToggle.IsOn);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新便签置顶设置。", ex);
            UpdateNoteAlwaysOnTopToggle();
            ShowError(AppStrings.Get("NoteAlwaysOnTopErrorTitle"), ex.Message);
        }
    }

    private void UpdateEdgeGlowToggle()
    {
        if (EdgeGlowToggle is null) return;
        _loadingEdgeGlow = true;
        EdgeGlowToggle.IsOn = _host.State.GlobalSettings.EdgeGlowEnabled;
        _loadingEdgeGlow = false;
    }

    private async void EdgeGlowToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingEdgeGlow) return;
        try
        {
            await _host.SetEdgeGlowEnabledAsync(EdgeGlowToggle.IsOn);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新边缘弧光设置。", ex);
            UpdateEdgeGlowToggle();
            ShowError(AppStrings.Get("EdgeGlowErrorTitle"), ex.Message);
        }
    }

    private void UpdateWindowAlignmentToggle()
    {
        if (WindowAlignmentToggle is null) return;
        _loadingWindowAlignment = true;
        WindowAlignmentToggle.IsOn = _host.State.GlobalSettings.WindowAlignmentEnabled;
        _loadingWindowAlignment = false;
    }

    private async void WindowAlignmentToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingWindowAlignment) return;
        try
        {
            await _host.SetWindowAlignmentEnabledAsync(WindowAlignmentToggle.IsOn);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新窗口拖动对齐设置。", ex);
            UpdateWindowAlignmentToggle();
            ShowError(AppStrings.Get("WindowAlignmentErrorTitle"), ex.Message);
        }
    }

    private void UpdateRememberExpandedOrganizerPositionToggle()
    {
        if (RememberExpandedOrganizerPositionToggle is null) return;
        _loadingRememberExpandedOrganizerPosition = true;
        RememberExpandedOrganizerPositionToggle.IsOn = _host.State.GlobalSettings.RememberExpandedOrganizerPosition;
        _loadingRememberExpandedOrganizerPosition = false;
    }

    private async void RememberExpandedOrganizerPositionToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingRememberExpandedOrganizerPosition) return;
        bool previous = _host.State.GlobalSettings.RememberExpandedOrganizerPosition;
        _host.State.GlobalSettings.RememberExpandedOrganizerPosition = RememberExpandedOrganizerPositionToggle.IsOn;
        try { await _host.SaveStateAsync(); }
        catch (Exception ex)
        {
            _host.State.GlobalSettings.RememberExpandedOrganizerPosition = previous;
            UpdateRememberExpandedOrganizerPositionToggle();
            AppLogger.Error("无法更新收纳窗展开位置记忆设置。", ex);
            ShowError(AppStrings.Get("RememberExpandedOrganizerPositionErrorTitle"), ex.Message);
        }
    }

    private void UpdateUniformCompactScaleControls()
    {
        if (UniformFloatingCompactScaleSlider is null || UniformPositionedCompactScaleSlider is null) return;
        GlobalSettings settings = _host.State.GlobalSettings;
        _loadingUniformCompactScales = true;
        if (UniformFloatingCompactScaleToggle.IsEnabled) UniformFloatingCompactScaleToggle.IsOn = settings.UseUniformFloatingCompactScale;
        UniformFloatingCompactScaleSlider.SetModelValue(settings.UniformFloatingCompactScale);
        UniformFloatingCompactScaleSlider.IsEnabled = settings.UseUniformFloatingCompactScale && !_changingUniformCompactScaleToggle;
        SetPercent(UniformFloatingCompactScalePercent, settings.UniformFloatingCompactScale);
        if (UniformPositionedCompactScaleToggle.IsEnabled) UniformPositionedCompactScaleToggle.IsOn = settings.UseUniformPositionedCompactScale;
        UniformPositionedCompactScaleSlider.SetModelValue(settings.UniformPositionedCompactScale);
        UniformPositionedCompactScaleSlider.IsEnabled = settings.UseUniformPositionedCompactScale && !_changingUniformCompactScaleToggle;
        SetPercent(UniformPositionedCompactScalePercent, settings.UniformPositionedCompactScale);
        _loadingUniformCompactScales = false;
        UpdateAddControls();
        UpdateManageControls();
    }

    private async void UniformCompactScaleToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingUniformCompactScales ||
            !UniformFloatingCompactScaleToggle.IsEnabled || !UniformPositionedCompactScaleToggle.IsEnabled) return;
        OrganizerPlacementMode mode = ReferenceEquals(sender, UniformFloatingCompactScaleToggle)
            ? OrganizerPlacementMode.Floating : OrganizerPlacementMode.Positioned;
        bool enabled = mode == OrganizerPlacementMode.Floating
            ? UniformFloatingCompactScaleToggle.IsOn : UniformPositionedCompactScaleToggle.IsOn;
        // Capture the user's intent before a pending slider completion can refresh the UI.
        _changingUniformCompactScaleToggle = true;
        UniformFloatingCompactScaleSlider.IsEnabled = false;
        UniformPositionedCompactScaleSlider.IsEnabled = false;
        UniformFloatingCompactScaleToggle.IsEnabled = false;
        UniformPositionedCompactScaleToggle.IsEnabled = false;
        try
        {
            if (_uniformCompactScaleApplyScheduled) ApplyPendingUniformCompactScaleChanges(null, EventArgs.Empty);
            _uniformCompactScaleSaveTimer.Stop();
            if (!await SaveUniformSlidersAsync()) return;
            await _host.SetUniformCompactScaleEnabledAsync(mode, enabled);
            CaptureSavedUniformCompactScales();
        }
        catch (Exception ex)
        {
            RestoreSavedUniformCompactScales();
            AppLogger.Error("无法更新统一入口大小开关。", ex);
            ShowError(AppStrings.Get("UniformCompactScaleErrorTitle"), ex.Message);
        }
        finally
        {
            _changingUniformCompactScaleToggle = false;
            UniformFloatingCompactScaleToggle.IsEnabled = true;
            UniformPositionedCompactScaleToggle.IsEnabled = true;
            UpdateUniformCompactScaleControls();
        }
    }

    private void UniformCompactScaleSlider_ValueChanged(object sender, object e)
    {
        if (!_componentReady || _loadingUniformCompactScales || _uniformCompactScaleSaveTimer is null) return;
        OrganizerPlacementMode mode = ReferenceEquals(sender, UniformFloatingCompactScaleSlider)
            ? OrganizerPlacementMode.Floating
            : OrganizerPlacementMode.Positioned;
        _uniformSliderSave.Changed();
        _pendingUniformCompactScaleModes |= 1 << (int)mode;
        if (_uniformCompactScaleApplyScheduled) return;
        _uniformCompactScaleApplyScheduled = true;
        CompositionTarget.Rendering += ApplyPendingUniformCompactScaleChanges;
    }

    private void ApplyPendingUniformCompactScaleChanges(object? sender, object args)
    {
        if (_uniformCompactScaleApplyScheduled) CompositionTarget.Rendering -= ApplyPendingUniformCompactScaleChanges;
        _uniformCompactScaleApplyScheduled = false;
        int pendingModes = _pendingUniformCompactScaleModes;
        _pendingUniformCompactScaleModes = 0;
        bool applied = false;
        foreach (OrganizerPlacementMode mode in new[] { OrganizerPlacementMode.Floating, OrganizerPlacementMode.Positioned })
        {
            if ((pendingModes & 1 << (int)mode) == 0) continue;
            List<(OrganizerDefinition Definition, NativeMethods.RECT Bounds, double RuntimeScale)>? snapshots = mode == OrganizerPlacementMode.Floating
                ? _savedUniformFloatingSnapshots
                : _savedUniformPositionedSnapshots;
            bool startedBatch = snapshots is null;
            if (startedBatch)
            {
                snapshots = _host.CaptureUniformCompactScaleSnapshots(mode);
                if (mode == OrganizerPlacementMode.Floating) _savedUniformFloatingSnapshots = snapshots;
                else _savedUniformPositionedSnapshots = snapshots;
            }
            double scale = mode == OrganizerPlacementMode.Floating
                ? UniformFloatingCompactScaleSlider.Value
                : UniformPositionedCompactScaleSlider.Value;
            string? error = _host.ApplyUniformCompactScale(mode, scale);
            if (error is null)
            {
                applied = true;

                continue;
            }
            if (startedBatch)
            {
                if (mode == OrganizerPlacementMode.Floating) _savedUniformFloatingSnapshots = null;
                else _savedUniformPositionedSnapshots = null;
            }
            ShowError(AppStrings.Get("UniformCompactScaleErrorTitle"), error);
        }
        UpdateUniformCompactScaleControls();
        if (!applied) return;
        _uniformCompactScaleSaveTimer.Stop();
        _uniformCompactScaleSaveTimer.Start();
    }

    private async void UniformCompactScaleSaveTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_uniformCompactScaleApplyScheduled) ApplyPendingUniformCompactScaleChanges(null, EventArgs.Empty);
        await SaveUniformSlidersAsync();
    }

    private void CaptureSavedUniformCompactScales()
    {
        _savedUniformFloatingCompactScale = _host.State.GlobalSettings.UniformFloatingCompactScale;
        _savedUniformPositionedCompactScale = _host.State.GlobalSettings.UniformPositionedCompactScale;
        _savedUniformFloatingSnapshots = null;
        _savedUniformPositionedSnapshots = null;
    }

    private void UpdateNameScaleControls()
    {
        if (CompactNameScaleSlider is null || ExpandedNameScaleSlider is null) return;
        GlobalSettings settings = _host.State.GlobalSettings;
        _loadingNameScales = true;
        CompactNameScaleSlider.SetModelValue(settings.UniformFloatingCompactNameScale);
        ExpandedNameScaleSlider.SetModelValue(settings.ExpandedNameScale);
        SetPercent(CompactNameScalePercent, settings.UniformFloatingCompactNameScale);
        SetPercent(ExpandedNameScalePercent, settings.ExpandedNameScale);
        _loadingNameScales = false;
    }

    private void NameScaleSlider_ValueChanged(object sender, object e)
    {
        if (!_componentReady || _loadingNameScales) return;
        _nameSliderSave.Changed();
        _host.ApplyNameScales(CompactNameScaleSlider.Value, ExpandedNameScaleSlider.Value);
        SetPercent(CompactNameScalePercent, CompactNameScaleSlider.Value);
        SetPercent(ExpandedNameScalePercent, ExpandedNameScaleSlider.Value);
        _nameScaleSaveTimer.Stop();
        _nameScaleSaveTimer.Start();
    }

    private async void NameScaleSaveTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        await SaveNameSlidersAsync();
    }

    private void CaptureSavedNameScales()
    {
        GlobalSettings settings = _host.State.GlobalSettings;
        _savedCompactNameScale = settings.UniformFloatingCompactNameScale;
        _savedExpandedNameScale = settings.ExpandedNameScale;
    }

    private void RestoreSavedNameScales() =>
        _host.ApplyNameScales(_savedCompactNameScale, _savedExpandedNameScale);

    private void SetNameScaleControlsEnabled(bool enabled)
    {
        CompactNameScaleSlider.IsEnabled = enabled;
        ExpandedNameScaleSlider.IsEnabled = enabled;
    }

    private void RestoreSavedUniformCompactScales()
    {
        if (_savedUniformFloatingSnapshots is not null)
            _host.RestoreUniformCompactScale(
                OrganizerPlacementMode.Floating,
                _savedUniformFloatingCompactScale,
                _savedUniformFloatingSnapshots);
        if (_savedUniformPositionedSnapshots is not null)
            _host.RestoreUniformCompactScale(
                OrganizerPlacementMode.Positioned,
                _savedUniformPositionedCompactScale,
                _savedUniformPositionedSnapshots);
        _savedUniformFloatingSnapshots = null;
        _savedUniformPositionedSnapshots = null;
    }

    private void UpdateExpandOnHoverToggle()
    {
        if (ExpandOnHoverToggle is null) return;
        _loadingExpandOnHover = true;
        ExpandOnHoverToggle.IsOn = _host.State.GlobalSettings.ExpandOnHover;
        _loadingExpandOnHover = false;
    }

    private async void ExpandOnHoverToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingExpandOnHover) return;
        try
        {
            await _host.SetExpandOnHoverAsync(ExpandOnHoverToggle.IsOn);
            UpdateHoverDelayControls();
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新悬浮展开设置。", ex);
            UpdateExpandOnHoverToggle();
            ShowError(AppStrings.Get("ExpandOnHoverErrorTitle"), ex.Message);
        }
    }

    private void UpdateCollapseOnPointerLeaveToggle()
    {
        if (CollapseOnPointerLeaveToggle is null) return;
        _loadingCollapseOnPointerLeave = true;
        CollapseOnPointerLeaveToggle.IsOn = _host.State.GlobalSettings.CollapseOnPointerLeave;
        _loadingCollapseOnPointerLeave = false;
    }

    private async void CollapseOnPointerLeaveToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingCollapseOnPointerLeave) return;
        try
        {
            await _host.SetCollapseOnPointerLeaveAsync(CollapseOnPointerLeaveToggle.IsOn);
            UpdateHoverDelayControls();
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新鼠标离开收缩设置。", ex);
            UpdateCollapseOnPointerLeaveToggle();
            ShowError(AppStrings.Get("CollapseOnPointerLeaveErrorTitle"), ex.Message);
        }
    }

    private void UpdateHoverDelayControls()
    {
        if (HoverExpandDelaySlider is null || PointerLeaveCollapseDelaySlider is null ||
            StationPointerLeaveCollapseDelaySlider is null || StationActivationDistanceSlider is null ||
            StationHoverExpandDelaySlider is null) return;
        _loadingHoverDelays = true;
        HoverExpandDelaySlider.SetModelValue(_host.State.GlobalSettings.HoverExpandDelayMs);
        PointerLeaveCollapseDelaySlider.SetModelValue(_host.State.GlobalSettings.PointerLeaveCollapseDelayMs);
        StationPointerLeaveCollapseDelaySlider.SetModelValue(_host.State.GlobalSettings.StationPointerLeaveCollapseDelayMs);
        StationActivationDistanceSlider.SetModelValue(_host.State.GlobalSettings.StationActivationDistanceDip);
        StationHoverExpandDelaySlider.SetModelValue(_host.State.GlobalSettings.StationHoverExpandDelayMs);
        HoverExpandDelaySlider.IsEnabled = _host.State.GlobalSettings.ExpandOnHover;
        PointerLeaveCollapseDelaySlider.IsEnabled = _host.State.GlobalSettings.CollapseOnPointerLeave;
        HoverExpandDelayValue.Text = AppStrings.Format("MillisecondsFormat", _host.State.GlobalSettings.HoverExpandDelayMs);
        PointerLeaveCollapseDelayValue.Text = AppStrings.Format("MillisecondsFormat", _host.State.GlobalSettings.PointerLeaveCollapseDelayMs);
        StationPointerLeaveCollapseDelayValue.Text = AppStrings.Format(
            "MillisecondsFormat",
            _host.State.GlobalSettings.StationPointerLeaveCollapseDelayMs);
        StationActivationDistanceValue.Text = AppStrings.Format(
            "DipFormat",
            _host.State.GlobalSettings.StationActivationDistanceDip);
        StationHoverExpandDelayValue.Text = AppStrings.Format(
            "MillisecondsFormat",
            _host.State.GlobalSettings.StationHoverExpandDelayMs);
        _loadingHoverDelays = false;
    }

    private void HoverDelaySlider_ValueChanged(object sender, object e)
    {
        if (!_componentReady || _loadingHoverDelays || _hoverDelaySaveTimer is null) return;
        _delaySliderSave.Changed();
        _host.SetHoverDelays(
            (int)HoverExpandDelaySlider.Value,
            (int)PointerLeaveCollapseDelaySlider.Value,
            (int)StationPointerLeaveCollapseDelaySlider.Value);
        _host.SetStationActivation(
            (int)StationActivationDistanceSlider.Value,
            (int)StationHoverExpandDelaySlider.Value);
        UpdateHoverDelayControls();
        _hoverDelaySaveTimer.Stop();
        _hoverDelaySaveTimer.Start();
    }

    private async void HoverDelaySaveTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        await SaveDelaySlidersAsync();
    }

    private void UpdateExclusiveExpansionToggle()
    {
        if (ExclusiveExpansionToggle is null) return;
        _loadingExclusiveExpansion = true;
        ExclusiveExpansionToggle.IsOn = _host.State.GlobalSettings.ExclusiveExpansion;
        _loadingExclusiveExpansion = false;
    }

    private async void ExclusiveExpansionToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingExclusiveExpansion) return;
        try
        {
            await _host.SetExclusiveExpansionAsync(ExclusiveExpansionToggle.IsOn);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新单窗展开设置。", ex);
            UpdateExclusiveExpansionToggle();
            ShowError(AppStrings.Get("ExclusiveExpansionErrorTitle"), ex.Message);
        }
    }

    private void UpdatePerformanceProfileControls()
    {
        if (PerformanceProfileCombo is null) return;
        _loadingPerformanceProfile = true;
        PerformanceProfileCombo.SelectedIndex = (int)_host.State.GlobalSettings.PerformanceProfile;
        _loadingPerformanceProfile = false;
    }

    private async void PerformanceProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_componentReady || _loadingPerformanceProfile || PerformanceProfileCombo.SelectedIndex < 0) return;
        try
        {
            await _host.SetPerformanceProfileAsync((PerformanceProfile)PerformanceProfileCombo.SelectedIndex);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法更新性能档位。", ex);
            UpdatePerformanceProfileControls();
            ShowError(AppStrings.Get("PerformanceProfileErrorTitle"), ex.Message);
        }
    }

    private async void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_componentReady || _loadingLanguage || LanguageCombo.SelectedIndex < 0) return;
        try
        {
            await _host.SetLanguageAsync((AppLanguage)LanguageCombo.SelectedIndex);
        }
        catch (Exception ex)
        {
            _loadingLanguage = true;
            LanguageCombo.SelectedIndex = (int)_host.State.GlobalSettings.Language;
            _loadingLanguage = false;
            ShowError(AppStrings.Get("LanguageErrorTitle"), ex.Message);
        }
    }

    private static void ApplyLocalizedTree(DependencyObject root)
    {
        VisitTree(root, element =>
        {
            if (element is not FrameworkElement { Tag: string tag } || !tag.StartsWith("loc:", StringComparison.Ordinal)) return;
            string value = AppStrings.Get(tag[4..]);
            if (element is TextBlock textBlock) textBlock.Text = value;
            else if (element is ContentControl contentControl) contentControl.Content = value;
        });
    }

    private static void ApplyTypography(DependencyObject root)
    {
        FontFamily family = new(AppStrings.FontFamily);
        VisitTree(root, element =>
        {
            bool localized = element is FrameworkElement { Tag: string tag } && tag.StartsWith("loc:", StringComparison.Ordinal);
            if (localized && element is TextBlock text)
            {
                text.FontFamily = family;
                text.CharacterSpacing = AppStrings.CharacterSpacing;
            }
            else if ((localized || element is ComboBox) && element is Control control and not TextBox)
            {
                control.FontFamily = family;
                control.CharacterSpacing = AppStrings.CharacterSpacing;
            }
        });
    }

    private static void VisitTree(DependencyObject root, Action<DependencyObject> visitor)
    {
        var visited = new HashSet<DependencyObject>(ReferenceEqualityComparer.Instance);
        Visit(root);
        void Visit(DependencyObject current)
        {
            if (!visited.Add(current)) return;
            visitor(current);
            if (current is ItemsControl items)
            {
                foreach (object item in items.Items)
                    if (item is DependencyObject dependencyObject) Visit(dependencyObject);
            }
            if (current is ContentControl { Content: DependencyObject content }) Visit(content);
            int count = VisualTreeHelper.GetChildrenCount(current);
            for (int index = 0; index < count; index++) Visit(VisualTreeHelper.GetChild(current, index));
        }
    }

    private void ShowPageWithTransition(FrameworkElement page)
    {
        bool enteringNewPage = page.Visibility != Visibility.Visible;
        ShowPage(page);
        if (!enteringNewPage || !_host.State.GlobalSettings.ShouldUseCustomAnimations(_uiSettings.AnimationsEnabled)) return;
        Visual visual = ElementCompositionPreview.GetElementVisual(page);
        var compositor = visual.Compositor;
        using var ease = compositor.CreateCubicBezierEasingFunction(new(.18f, .72f), new(.32f, 1));
        using var animation = compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = TimeSpan.FromMilliseconds(140);
        animation.InsertKeyFrame(0, .42f);
        animation.InsertKeyFrame(1, 1, ease);
        visual.StartAnimation(nameof(Visual.Opacity), animation);
        _fadingSettingsPage = visual;
    }

    private void ThemeColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingTheme || sender is not ToggleButton { Tag: string hex } button) return;
        if (!ApplyThemeChange(colorArgb: ParseThemeColor(hex))) button.IsChecked = true;
    }

    private void ThemeColorPicker_ColorChanged(ColorPicker sender, ColorChangedEventArgs args)
    {
        if (!_componentReady || _loadingTheme) return;
        ApplyThemeChange(colorArgb: ToArgb(args.NewColor));
    }

    private void ThemeTransparencySlider_ValueChanged(object sender, object e)
    {
        if (!_componentReady || _loadingTheme) return;
        ThemeValues theme = _host.State.GlobalSettings.GetTheme(_themeTarget);
        if (theme.SolidColorMode)
            ApplyThemeChange(solidOpacity: ThemeTransparencySlider.Value);
        else
            ApplyThemeChange(transparency: ThemeTransparencySlider.Value);
    }

    private void ThemeBlurStrengthSlider_ValueChanged(object sender, object e)
    {
        if (!_componentReady || _loadingTheme) return;
        ApplyThemeChange(blurStrength: ThemeBlurStrengthSlider.Value);
    }

    private void ThemeModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingTheme || sender is not FrameworkElement { Tag: string mode }) return;
        bool transparent = _themeTarget == ThemeTarget.Dock && mode == "Transparent";
        if (!ApplyThemeChange(solidColorMode: transparent ? null : mode == "Solid", fullyTransparent: transparent))
            UpdateThemeControls();
    }

    private bool ApplyThemeChange(
        uint? colorArgb = null,
        double? transparency = null,
        double? blurStrength = null,
        bool? solidColorMode = null,
        double? solidOpacity = null,
        bool? fullyTransparent = null,
        GlassMaterialSettings? material = null)
    {
        GlobalSettings settings = _host.State.GlobalSettings;
        ThemeValues theme = settings.GetTheme(_themeTarget);
        bool sliderOnly = colorArgb is null && solidColorMode is null && fullyTransparent is null;
        _applyingThemeLocally = sliderOnly;
        try
        {
            if (!_host.UpdateGlobalTheme(
                _themeTarget,
                colorArgb ?? theme.ColorArgb,
                transparency ?? theme.Transparency,
                blurStrength ?? theme.BlurStrength,
                solidColorMode ?? theme.SolidColorMode,
                solidOpacity,
                fullyTransparent,
                material: material)) return false;
        }
        finally
        {
            _applyingThemeLocally = false;
        }
        if (sliderOnly && _materialPageVisible)
        {
            ThemeValues updated = _host.State.GlobalSettings.GetTheme(_themeTarget);
            _loadingTheme = true;
            double displayedOpacity = updated.SolidColorMode ? updated.SolidOpacity : updated.Transparency;
            ThemeTransparencyValue.Text = $"{Math.Round(displayedOpacity * 100):0}%";
            ThemeBlurStrengthValue.Text = $"{Math.Round(updated.BlurStrength * 100):0}%";
            UpdateMaterialControls(updated);
            _loadingTheme = false;
        }
        _themeSliderSave.Changed();
        _themeSaveTimer.Stop();
        _themeSaveTimer.Start();
        return true;
    }

    private void ThemeTargetButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_componentReady || _loadingTheme || sender is not FrameworkElement { Tag: string name } ||
            !Enum.TryParse(name, out ThemeTarget target) || target == ThemeTarget.Settings) return;
        _themeTarget = target;
        UpdateThemeControls();
    }

    private void UpdateThemeControls()
    {
        if (ColorSwatchesPanel is null) return;
        ThemeValues theme = _host.State.GlobalSettings.GetTheme(_themeTarget);
        _loadingTheme = true;
        OrganizerThemeTargetButton.IsChecked = _themeTarget == ThemeTarget.Organizer;
        StationThemeTargetButton.IsChecked = _themeTarget == ThemeTarget.Station;
        DockThemeTargetButton.IsChecked = _themeTarget == ThemeTarget.Dock;
        ThemeTransparentModeButton.Visibility = _themeTarget == ThemeTarget.Dock ? Visibility.Visible : Visibility.Collapsed;
        ThemeTransparentModeButton.IsChecked = theme.FullyTransparent;
        ColorSwatchesPanel.IsHitTestVisible = !theme.FullyTransparent;
        ColorSwatchesPanel.Opacity = theme.FullyTransparent ? .4 : 1;
        CustomThemeColorButton.IsEnabled = !theme.FullyTransparent;
        foreach (ToggleButton button in ColorSwatchesPanel.Children.OfType<ToggleButton>())
        {
            button.IsEnabled = !theme.FullyTransparent;
            string hex = (string)button.Tag;
            button.IsChecked = ParseThemeColor(hex) == theme.ColorArgb;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
                button,
                AppStrings.Format("ThemeColorPresetFormat", hex));
        }
        ThemeColorPicker.Color = FromArgb(theme.ColorArgb);
        ThemeTransparencySlider.Maximum = GlobalSettings.MaximumThemeTransparency;
        double displayedOpacity = theme.SolidColorMode ? theme.SolidOpacity : theme.Transparency;
        ThemeTransparencySlider.SetModelValue(displayedOpacity);
        ThemeTransparencyValue.Text = $"{Math.Round(displayedOpacity * 100):0}%";
        ThemeBlurStrengthSlider.SetModelValue(theme.BlurStrength);
        ThemeBlurStrengthValue.Text = $"{Math.Round(theme.BlurStrength * 100):0}%";
        ThemeGlassModeButton.IsChecked = !theme.FullyTransparent && !theme.SolidColorMode;
        ThemeSolidModeButton.IsChecked = !theme.FullyTransparent && theme.SolidColorMode;
        // Opacity is independent of the material mode: solid colour can be
        // translucent, while Glass keeps the same 0-100% surface control.
        ThemeTransparencyRow.Visibility = theme.FullyTransparent ? Visibility.Collapsed : Visibility.Visible;
        ThemeBlurStrengthRow.Visibility = theme.FullyTransparent || theme.SolidColorMode ? Visibility.Collapsed : Visibility.Visible;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ThemeColorPicker, AppStrings.Get("ThemeCustomColor"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ThemeTransparencySlider, AppStrings.Get("ThemeTransparencyLabel"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ThemeBlurStrengthSlider, AppStrings.Get("ThemeBlurStrengthLabel"));
        UpdateMaterialControls(theme);
        _loadingTheme = false;
    }

    private async void ThemeSaveTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) =>
        await SaveThemeAsync();

    private async Task<bool> SaveThemeAsync()
    {
        return await SaveThemeSlidersAsync();
    }

    private void Host_ThemeChanged(ThemeTarget? target)
    {
        if (!_applyingThemeLocally && _materialPageVisible && (target is null || target == _themeTarget)) UpdateThemeControls();
    }

    private static uint ParseThemeColor(string hex) =>
        0xFF000000 | uint.Parse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    private static uint ToArgb(Color color) =>
        0xFF000000 | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

    private static Color FromArgb(uint argb) => ColorHelper.FromArgb(
        255,
        (byte)(argb >> 16),
        (byte)(argb >> 8),
        (byte)argb);

    private void AddControl_Changed(object sender, object e)
    {
        if (_componentReady && !_loadingCreation) UpdateAddControls();
    }

    private void AddNameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_componentReady && !_loadingDefaultName) _addNameWasEdited = true;
        if (_componentReady && !_loadingCreation) UpdateAddStoragePath();
    }

    private async void ChooseAddStorageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_appWindow is null || !_creating) return;
        long view = _settingsViewVersion;
        try
        {
            var picker = new FolderPicker(_appWindow.Id)
            {
                Title = AppStrings.Get("SelectStorageFolderTitle"),
                CommitButtonText = AppStrings.Get("SelectStorageFolderCommit"),
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            string suggested = _addStoragePath ?? AppPaths.ResolveDefaultStorageDirectory(_host.State.GlobalSettings);
            if (!Directory.Exists(suggested)) suggested = AppPaths.WindowsRoot;
            if (Directory.Exists(suggested)) picker.SuggestedStartFolder = suggested;
            PickFolderResult? result = await picker.PickSingleFolderAsync();
            if (view != _settingsViewVersion || !_creating) return;
            if (result is null || string.IsNullOrWhiteSpace(result.Path)) return;
            _addStoragePath = _host.ValidateStoragePath(result.Path);
            if (!_addNameWasEdited && AddedPlacementMode != OrganizerPlacementMode.Station)
            {
                string folderName = Path.GetFileName(_addStoragePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(folderName))
                {
                    _loadingDefaultName = true;
                    AddNameBox.Text = folderName;
                    _loadingDefaultName = false;
                }
            }
            UpdateAddStoragePath();
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法选择收纳窗保存位置。", ex);
            ShowError(AppStrings.Get("StorageFolderPickerError"), ex.Message);
        }
    }

    private void ResetAddStorageButton_Click(object sender, RoutedEventArgs e)
    {
        _addStoragePath = null;
        _addOrganizerId = Guid.NewGuid();
        if (!_addNameWasEdited && AddedPlacementMode != OrganizerPlacementMode.Station)
        {
            _loadingDefaultName = true;
            AddNameBox.Text = AddedPlacementMode == OrganizerPlacementMode.Dock ? AppStrings.Get("NavDocks") : _defaultAddName;
            _loadingDefaultName = false;
        }
        UpdateAddStoragePath();
    }

    private void UpdateAddStoragePath()
    {
        if (AddStoragePathBox is null) return;
        if (_addStoragePath is not null)
        {
            AddStoragePathBox.Text = _addStoragePath;
            return;
        }
        OrganizerPlacementMode mode = AddedPlacementMode;
        OrganizerDockEdge edge = (OrganizerDockEdge)Math.Clamp(AddDockEdgeCombo?.SelectedIndex ?? (int)OrganizerDockEdge.Right, 0, 3);
        string fallbackName = AppPaths.ResolveDefaultOrganizerName(mode, edge);
        string previewName = mode == OrganizerPlacementMode.Station
            ? fallbackName
            : string.IsNullOrWhiteSpace(AddNameBox?.Text) ? fallbackName : AddNameBox.Text.Trim();
        string path;
        try
        {
            string defaultRoot = AppPaths.ResolveDefaultStorageDirectory(_host.State.GlobalSettings);
            var occupied = new List<string>(_host.State.Organizers.Count);
            foreach (OrganizerDefinition organizer in _host.State.Organizers)
            {
                try { occupied.Add(AppPaths.ResolveStoragePath(organizer)); }
                catch { /* Skip malformed legacy storage paths during live preview. */ }
            }
            path = AppPaths.CreateDefaultOrganizerStoragePath(defaultRoot, previewName, occupied, fallbackName);
        }
        catch
        {
            path = Path.Combine(AppPaths.WindowsRoot, AppPaths.SanitizeOrganizerFolderName(previewName, fallbackName));
        }
        AddStoragePathBox.Text = AppStrings.Format("AutomaticStoragePathFormat", path);
    }

    private void UpdateAddControls()
    {
        if (!_componentReady || AddRowsCard is null || _adjustingAddControls || _loadingCreation) return;
        _adjustingAddControls = true;
        AddPlacementModeCard.Visibility = _creationCategory == ThemeTarget.Organizer ? Visibility.Visible : Visibility.Collapsed;
        if (UpdateDockAddControls()) { _adjustingAddControls = false; UpdateAddStoragePath(); UpdateCreationAvailability(); return; }
        bool positioned = AddedPlacementMode == OrganizerPlacementMode.Positioned;
        bool station = AddedPlacementMode == OrganizerPlacementMode.Station;
        if (station) AddExpansionModeCombo.SelectedIndex = 0;
        AddExpansionModeCard.Visibility = station ? Visibility.Collapsed : Visibility.Visible;
        if (station) AddExpandedContentModeCombo.SelectedIndex = (int)OrganizerExpandedContentMode.Icon;
        AddExpandedContentModeCombo.IsEnabled = !station;
        AddExpandedContentModeCard.Visibility = station ? Visibility.Collapsed : Visibility.Visible;
        bool compactList = !station &&
            AddExpandedContentModeCombo.SelectedIndex == (int)OrganizerExpandedContentMode.CompactList;
        AddNameCard.Visibility = station ? Visibility.Collapsed : Visibility.Visible;
        AddDisplayCard.Visibility = station ? Visibility.Visible : Visibility.Collapsed;
        AddDockEdgeCard.Visibility = station ? Visibility.Visible : Visibility.Collapsed;
        AddCompactScaleCard.Visibility = station ? Visibility.Collapsed : Visibility.Visible;
        AddRowsCard.Visibility = compactList ? Visibility.Collapsed : Visibility.Visible;
        AddColumnsCard.Visibility = compactList ? Visibility.Collapsed : Visibility.Visible;
        AddCompactScaleSlider.Maximum = positioned
            ? OrganizerLimits.MaximumPositionedCompactScale
            : OrganizerLimits.MaximumCompactScale;
        OrganizerPlacementMode placementMode = AddedPlacementMode;
        bool compactScaleConstrained = _host.State.GlobalSettings.UsesUniformCompactScale(placementMode);
        AddCompactScaleCard.Visibility = station || compactScaleConstrained ? Visibility.Collapsed : Visibility.Visible;
        if (compactScaleConstrained)
            AddCompactScaleSlider.SetModelValue(_host.State.GlobalSettings.ResolveCompactScale(placementMode, AddCompactScaleSlider.Value));
        AddCompactScaleSlider.IsEnabled = !compactScaleConstrained;
        AddCompactScaleSlider.SetModelValue(Math.Clamp(
            AddCompactScaleSlider.Value,
            OrganizerLimits.MinimumCompactScale,
            AddCompactScaleSlider.Maximum));
        ConfigureGridSliders(AddRowsSlider, AddColumnsSlider, station);
        (int rows, int columns) = ReadGridDimensions(AddRowsSlider, AddColumnsSlider, station);
        var layout = new OrganizerLayout
        {
            Mode = OrganizerLayoutMode.Grid,
            Rows = rows,
            Columns = columns
        };
        DisplayInfo display = station
            ? DisplayPlacementService.GetDisplay(SelectedDisplayDevice(AddDisplayCombo))
            : GetPrimaryDisplay();
        if (station)
        {
            AddItemScaleSlider.Maximum = DisplayPlacementService.CalculateMaximumStationItemScale(display, layout);
        }
        else
        {
            AddCanvasScaleSlider.Minimum = DisplayPlacementService.CalculateMinimumCanvasScale(display, layout);
            if (AddCanvasScaleSlider.Value < AddCanvasScaleSlider.Minimum) AddCanvasScaleSlider.SetModelValue(AddCanvasScaleSlider.Minimum);
            AddItemScaleSlider.Maximum = DisplayPlacementService.CalculateMaximumItemScale(display, layout, AddCanvasScaleSlider.Value);
        }
        if (AddItemScaleSlider.Value > AddItemScaleSlider.Maximum) AddItemScaleSlider.SetModelValue(AddItemScaleSlider.Maximum);
        SetPercent(AddCompactPercent, AddCompactScaleSlider.Value);
        SetPercent(AddCanvasPercent, AddCanvasScaleSlider.Value);
        SetPercent(AddItemPercent, AddItemScaleSlider.Value);
        bool available = station
            ? _host.State.Organizers.Count(item => item.PlacementMode == OrganizerPlacementMode.Station) < OrganizerLimits.MaximumStations &&
                !_host.State.Organizers.Any(item => item.PlacementMode == OrganizerPlacementMode.Station &&
                    item.DockEdge == (OrganizerDockEdge)Math.Clamp(AddDockEdgeCombo.SelectedIndex, 0, 3))
            : OrganizerKinds.CanCreate(AddedPlacementMode, _host.State.Organizers);
        CreateOrganizerButton.IsEnabled = available;
        CreateLimitText.Text = station ? AppStrings.Get("StationEdgeOccupiedError") : string.Empty;
        CreateLimitText.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        _adjustingAddControls = false;
        UpdateAddStoragePath();
        UpdateCreationAvailability();
    }

    private SettingsCreationDraft ReadCreationDraft()
    {
        OrganizerPlacementMode mode = AddedPlacementMode;
        bool station = mode == OrganizerPlacementMode.Station;
        OrganizerDockEdge edge = (OrganizerDockEdge)Math.Clamp(AddDockEdgeCombo.SelectedIndex, 0, 3);
        string defaultName = AppPaths.ResolveDefaultOrganizerName(mode, edge);
        string selectedDevice = SelectedDisplayDevice(AddDisplayCombo) ?? string.Empty;
        DisplayInfo selectedDisplay = DisplayPlacementService.GetDisplay(selectedDevice);
        (int rows, int columns) = ReadGridDimensions(AddRowsSlider, AddColumnsSlider, station);
        var definition = new OrganizerDefinition
        {
            Id = _addOrganizerId,
            Name = station
                ? defaultName
                : string.IsNullOrWhiteSpace(AddNameBox.Text) ? defaultName : AddNameBox.Text.Trim(),
            PlacementMode = mode,
            DockOrientation = (DockOrientation)Math.Clamp(AddDockOrientationCombo.SelectedIndex, 0, 1),
            DockIconSizeDip = DockLayoutMath.NormalizeIconSize(AddDockIconSizeSlider.Value),
            DockSpacingFactor = DockLayoutMath.NormalizeSpacing(AddDockSpacingSlider.Value),
            ExpansionMode = station ? OrganizerExpansionMode.Collapsible :
                (OrganizerExpansionMode)Math.Clamp(AddExpansionModeCombo.SelectedIndex, 0, 1),
            DockEdge = edge,
            Position = new WidgetPosition
            {
                MonitorDevice = selectedDevice,
                MonitorId = string.IsNullOrWhiteSpace(selectedDisplay.MonitorId) ? null : selectedDisplay.MonitorId
            },
            Layout = new OrganizerLayout { Mode = OrganizerLayoutMode.Grid, Rows = rows, Columns = columns },
            CompactScale = AddCompactScaleSlider.Value,
            CanvasScale = AddCanvasScaleSlider.Value,
            ItemScale = AddItemScaleSlider.Value,
            ExpandedContentMode = station
                ? OrganizerExpandedContentMode.Icon
                : (OrganizerExpandedContentMode)Math.Clamp(AddExpandedContentModeCombo.SelectedIndex, 0, 1)
        };
        return new SettingsCreationDraft(definition, _addStoragePath, _addNameWasEdited);
    }

    private void PopulateManageList(Guid? selectId, bool preserveEditor = false)
    {
        if (ManageList is null) return;
        _suppressSelection = true;
        IEnumerable<OrganizerDefinition> definitions = _host.State.Organizers
            .Where(item => OrganizerKinds.ThemeFor(item.PlacementMode) == _manageCategory)
            .OrderByDescending(item => item.CreatedAtUtc)
            .ThenByDescending(item => item.Id);
        ManageList.Items.Clear();
        foreach (OrganizerDefinition definition in definitions)
        {
            MainWindow? window = _host.Windows.FirstOrDefault(item => item.OrganizerId == definition.Id);
            string layout = definition.PlacementMode == OrganizerPlacementMode.Dock
                ? AppStrings.Get(definition.DockOrientation == DockOrientation.Horizontal ? "DockHorizontal" : "DockVertical")
                : AppStrings.Format("GridLayoutFormat", definition.Layout.Columns, definition.Layout.Rows);
            var panel = new StackPanel { Spacing = 3 };
            string displayName = definition.PlacementMode == OrganizerPlacementMode.Station
                ? AppStrings.Format("StationListNameFormat", DockEdgeName(definition.DockEdge))
                : definition.Name;
            panel.Children.Add(new TextBlock { Text = displayName, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = GetSurfaceBrush("ConsolePrimaryTextBrush"), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock { Text = AppStrings.Format("ManageItemSummaryFormat", layout, AppStrings.FormatItemCount(window?.FileCount ?? 0), AppStrings.FormatDate(definition.CreatedAtUtc)), FontFamily = new FontFamily(AppStrings.FontFamily), CharacterSpacing = AppStrings.CharacterSpacing, FontSize = 12, Foreground = GetSurfaceBrush("ConsoleSecondaryTextBrush") });
            var content = new Grid { ColumnSpacing = 7 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var indicator = new Border { Width = 3, CornerRadius = new CornerRadius(1.5), Background = GetSurfaceBrush("ConsoleSelectionAccentBrush"), Visibility = Visibility.Collapsed };
            Grid.SetColumn(panel, 1);
            content.Children.Add(indicator);
            content.Children.Add(panel);
            ApplyTypography(content);
            var item = new ListViewItem { Tag = definition.Id, Content = content, Padding = new Thickness(7, 8, 10, 8) };
            ManageList.Items.Add(item);
            if (!_creating && definition.Id == selectId) ManageList.SelectedItem = item;
        }
        ManageEmptyState.Visibility = ManageList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ManageEditor.Visibility = ManageList.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (!_creating && !preserveEditor && ManageList.SelectedItem is null && ManageList.Items.Count > 0) ManageList.SelectedIndex = 0;
        ManageDetailCard.Visibility = _creating || ManageList.SelectedItem is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateManageListItemSurfaces();
        _suppressSelection = false;
        if (!preserveEditor && ManageList.SelectedItem is ListViewItem { Tag: Guid id }) LoadManageEditor(id);
    }

    private async void ManageList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateManageListItemSurfaces();
        if (_suppressSelection || ManageList.SelectedItem is not ListViewItem { Tag: Guid nextId } || nextId == _selectedId) return;
        long version = ++_settingsViewVersion;
        if (!await FlushPendingManageChangesAsync())
        {
            if (version == _settingsViewVersion)
            {
                _suppressSelection = true;
                ManageList.SelectedItem = ManageList.Items.OfType<ListViewItem>().FirstOrDefault(item => Equals(item.Tag, _selectedId));
                _suppressSelection = false;
                UpdateManageListItemSurfaces();
            }
            return;
        }
        if (version != _settingsViewVersion) return;
        if (ManageList.SelectedItem is ListViewItem { Tag: Guid currentId } && currentId == nextId)
        {
            CaptureCreationDraft();
            LeaveCreationEditor();
            ManageDetailCard.Visibility = Visibility.Visible;
            ManageEditor.Visibility = Visibility.Visible;
            LoadManageEditor(nextId);
        }
    }

    private void UpdateManageListItemSurfaces()
    {
        if (ManageList is null) return;
        foreach (ListViewItem item in ManageList.Items.OfType<ListViewItem>())
        {
            bool isSelected = ReferenceEquals(item, ManageList.SelectedItem);
            if (item.Content is DependencyObject itemContent)
                VisitTree(itemContent, child =>
                {
                    if (child is TextBlock text)
                        text.Foreground = isSelected && _accessibilitySettings.HighContrast
                            ? new SolidColorBrush(_uiSettings.UIElementColor(Windows.UI.ViewManagement.UIElementType.HighlightText))
                            : GetSurfaceBrush(text.FontSize < 14 ? "ConsoleSecondaryTextBrush" : "ConsolePrimaryTextBrush");
                });
            if (item.Content is Grid content && content.Children.OfType<Border>().FirstOrDefault() is { } indicator)
            {
                indicator.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void LoadManageEditor(Guid id)
    {
        OrganizerDefinition source = _host.State.Organizers.First(item => item.Id == id);
        _selectedId = id;
        _editing = Clone(source);
        _loadingEditor = true;
        _manageNameDirty = false;
        ManageNameBox.Text = source.Name;
        SelectManagePlacementMode(source.PlacementMode);
        ManageExpansionModeCombo.SelectedIndex = (int)_host.GetRequestedExpansionMode(id);
        ManageExpandedContentModeCombo.SelectedIndex = (int)source.ExpandedContentMode;
        SelectDisplay(ManageDisplayCombo, source.Position is { } pos
            ? DisplayPlacementService.ResolveDisplay(pos, out _).Device
            : null);
        ManageDockEdgeCombo.SelectedIndex = (int)source.DockEdge;
        ManageDockOrientationCombo.SelectedIndex = (int)source.DockOrientation;
        ManageDockIconSizeSlider.SetModelValue(source.DockIconSizeDip);
        ManageDockSpacingSlider.SetModelValue(source.DockSpacingFactor);
        ManageRowsSlider.SetModelValue(source.Layout.Rows);
        ManageColumnsSlider.SetModelValue(source.Layout.Columns);
        ManageCompactScaleSlider.SetModelValue(source.CompactScale);
        ManageCanvasScaleSlider.SetModelValue(source.CanvasScale);
        ManageItemScaleSlider.Minimum = .5;
        ManageItemScaleSlider.Maximum = DisplayPlacementService.MaximumItemScale;
        ManageItemScaleSlider.SetModelValue(OrganizerKinds.IsRegular(source.PlacementMode)
            ? OrganizerContentScale.IconItemScale(source.ItemScale, source.IconContentScale)
            : source.ItemScale);
        string path = AppPaths.ResolveStoragePath(source);
        ManagePathBox.Text = path;
        bool missing = !Directory.Exists(path);
        MissingStorageInfo.IsOpen = missing;
        RecreateStorageButton.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
        UpdateManageControls();
        _loadingEditor = false;
        UpdateTransferState();
    }

    private void ManageEditor_Changed(object sender, object e)
    {
        if (_loadingEditor || _adjustingManageControls || _editing is null) return;
        if (_editing.PlacementMode == OrganizerPlacementMode.Dock &&
            (ReferenceEquals(sender, ManageDockIconSizeSlider) || ReferenceEquals(sender, ManageDockOrientationCombo) ||
             ReferenceEquals(sender, ManageDockSpacingSlider)))
        {
            if (_host.State.Organizers.FirstOrDefault(item => item.Id == _editing.Id) is { } dock)
                ChangeDockSettings(dock, (DockOrientation)Math.Clamp(ManageDockOrientationCombo.SelectedIndex, 0, 1),
                    ManageDockIconSizeSlider.Value, ManageDockSpacingSlider.Value);
            return;
        }
        _handlingUnifiedManageInput = true;
        try { UpdateManageControls(); }
        finally { _handlingUnifiedManageInput = false; }
        ManageNameError.Visibility = ManagedPlacementMode != OrganizerPlacementMode.Station &&
            string.IsNullOrWhiteSpace(ManageNameBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        _manageChangeVersion++;
        ScheduleRuntimeApply(GetVisualChange(sender));
        _stateSaveTimer.Stop();
        _stateSaveTimer.Start();
    }

    private void UpdateManageControls()
    {
        if (ManageRowsCard is null || _adjustingManageControls) return;
        _adjustingManageControls = true;
        if (UpdateDockManageControls()) { _adjustingManageControls = false; return; }
        bool positioned = ManagedPlacementMode == OrganizerPlacementMode.Positioned;
        bool station = ManagedPlacementMode == OrganizerPlacementMode.Station;
        bool stationSource = _editing?.PlacementMode == OrganizerPlacementMode.Station;
        ManageExpansionModeCard.Visibility = station ? Visibility.Collapsed : Visibility.Visible;
        ManageExpansionModeCombo.IsEnabled = !station &&
            _selectedId is Guid selected && _host.State.Organizers.FirstOrDefault(item => item.Id == selected) is { ContainerOrganizerId: null };
        ManageFloatingModeItem.IsEnabled = !stationSource;
        ManagePositionedModeItem.IsEnabled = !stationSource;
        if (station) ManageExpandedContentModeCombo.SelectedIndex = (int)OrganizerExpandedContentMode.Icon;
        ManageExpandedContentModeCombo.IsEnabled = !station;
        bool compactList = !station &&
            ManageExpandedContentModeCombo.SelectedIndex == (int)OrganizerExpandedContentMode.CompactList;
        ManageNameCard.Visibility = station ? Visibility.Collapsed : Visibility.Visible;
        ManageNameError.Visibility = Visibility.Collapsed;
        ManageDisplayCard.Visibility = station ? Visibility.Visible : Visibility.Collapsed;
        ManageDockEdgeCard.Visibility = station ? Visibility.Visible : Visibility.Collapsed;
        ManageCompactScaleCard.Visibility = station ? Visibility.Collapsed : Visibility.Visible;
        ManageRowsCard.Visibility = compactList ? Visibility.Collapsed : Visibility.Visible;
        ManageColumnsCard.Visibility = compactList ? Visibility.Collapsed : Visibility.Visible;
        ManageCompactScaleSlider.Maximum = positioned
            ? OrganizerLimits.MaximumPositionedCompactScale
            : OrganizerLimits.MaximumCompactScale;
        OrganizerPlacementMode placementMode = ManagedPlacementMode;
        bool compactScaleConstrained = _host.State.GlobalSettings.UsesUniformCompactScale(placementMode);
        if (compactScaleConstrained)
            ManageCompactScaleSlider.SetModelValue(_host.State.GlobalSettings.ResolveCompactScale(placementMode, ManageCompactScaleSlider.Value));
        ManageCompactScaleSlider.IsEnabled = !compactScaleConstrained;
        ManageCompactScaleSlider.SetModelValue(Math.Clamp(
            ManageCompactScaleSlider.Value,
            OrganizerLimits.MinimumCompactScale,
            ManageCompactScaleSlider.Maximum));
        ConfigureGridSliders(ManageRowsSlider, ManageColumnsSlider, station);
        (int rows, int columns) = ReadGridDimensions(ManageRowsSlider, ManageColumnsSlider, station);
        var layout = new OrganizerLayout { Mode = OrganizerLayoutMode.Grid, Rows = rows, Columns = columns };
        MainWindow? window = _selectedId is Guid id ? _host.Windows.FirstOrDefault(item => item.OrganizerId == id) : null;
        if (UpdateUnifiedManageControls()) { _adjustingManageControls = false; return; }
        DisplayInfo display = station
            ? DisplayPlacementService.GetDisplay(SelectedDisplayDevice(ManageDisplayCombo))
            : window?.UnifiedExpandedDisplay ?? GetPrimaryDisplay();
        double canvas = ManageCanvasScaleSlider.Value;
        double maximumItemScale;
        if (station)
        {
            maximumItemScale = DisplayPlacementService.CalculateMaximumStationItemScale(display, layout);
        }
        else
        {
            if (_editing?.ManualCanvasBaseWidthDip is double baseWidth &&
                _editing.ManualCanvasBaseHeightDip is double baseHeight)
            {
                (double minimumWidth, double minimumHeight) =
                    DisplayPlacementService.CalculateMinimumExpandedSizeDip(layout, .5);
                ManageCanvasScaleSlider.Minimum = Math.Min(1.2,
                    Math.Max(.1, Math.Max(minimumWidth / baseWidth, minimumHeight / baseHeight)));
            }
            else
            {
                ManageCanvasScaleSlider.Minimum = DisplayPlacementService.CalculateMinimumCanvasScale(display, layout);
            }
            if (ManageCanvasScaleSlider.Value < ManageCanvasScaleSlider.Minimum) ManageCanvasScaleSlider.SetModelValue(ManageCanvasScaleSlider.Minimum);
            canvas = ManageCanvasScaleSlider.Value;
            bool keepManualSize = _editing is { Layout: var currentLayout } &&
                currentLayout.Rows == rows && currentLayout.Columns == columns;
            maximumItemScale = DisplayPlacementService.CalculateMaximumIconItemScaleForPanel(
                display, layout, canvas, keepManualSize ? _editing?.ManualCanvasBaseWidthDip : null,
                keepManualSize ? _editing?.ManualCanvasBaseHeightDip : null, _editing?.IconContentScale ?? 1);
        }
        ManageItemScaleSlider.Maximum = maximumItemScale;
        if (ManageItemScaleSlider.Value > ManageItemScaleSlider.Maximum) ManageItemScaleSlider.SetModelValue(ManageItemScaleSlider.Maximum);
        SetPercent(ManageCompactPercent, ManageCompactScaleSlider.Value);
        SetPercent(ManageCanvasPercent, ManageCanvasScaleSlider.Value);
        SetPercent(ManageItemPercent, ManageItemScaleSlider.Value);
        _adjustingManageControls = false;
    }

    private OrganizerDefinition? CaptureManageDraft()
    {
        if (_editing is null) return null;
        _editing.PlacementMode = ManagedPlacementMode;
        if (_editing.PlacementMode == OrganizerPlacementMode.Dock)
        {
            _editing.DockOrientation = (DockOrientation)Math.Clamp(ManageDockOrientationCombo.SelectedIndex, 0, 1);
            _editing.DockIconSizeDip = _host.State.Organizers.First(item => item.Id == _editing.Id).DockIconSizeDip;
            _editing.DockSpacingFactor = _host.State.Organizers.First(item => item.Id == _editing.Id).DockSpacingFactor;
            return Clone(_editing);
        }
        _editing.ExpandedContentMode = _editing.PlacementMode == OrganizerPlacementMode.Station
            ? OrganizerExpandedContentMode.Icon
            : (OrganizerExpandedContentMode)Math.Clamp(ManageExpandedContentModeCombo.SelectedIndex, 0, 1);
        _editing.DockEdge = (OrganizerDockEdge)Math.Clamp(ManageDockEdgeCombo.SelectedIndex, 0, 3);
        if (_editing.PlacementMode == OrganizerPlacementMode.Station)
        {
            _editing.Position ??= new WidgetPosition();
            string selectedDevice = SelectedDisplayDevice(ManageDisplayCombo) ?? string.Empty;
            DisplayInfo selectedDisplay = DisplayPlacementService.GetDisplay(selectedDevice);
            _editing.Position.MonitorDevice = selectedDevice;
            _editing.Position.MonitorId = string.IsNullOrWhiteSpace(selectedDisplay.MonitorId) ? null : selectedDisplay.MonitorId;
        }
        bool station = _editing.PlacementMode == OrganizerPlacementMode.Station;
        (int rows, int columns) = ReadGridDimensions(ManageRowsSlider, ManageColumnsSlider, station);
        if (station || _editing.Layout.Rows != rows || _editing.Layout.Columns != columns)
        {
            _editing.ManualCanvasBaseWidthDip = null;
            _editing.ManualCanvasBaseHeightDip = null;
        }
        _editing.Layout.Mode = OrganizerLayoutMode.Grid;
        (_editing.Layout.Rows, _editing.Layout.Columns) = (rows, columns);
        _editing.CompactScale = ManageCompactScaleSlider.Value;
        _editing.CanvasScale = ManageCanvasScaleSlider.Value;
        bool unified = !station && UnifiedExpandedSize.Get(_host.State.GlobalSettings, _editing.ExpandedContentMode).Enabled;
        _editing.ItemScale = station || unified ? ManageItemScaleSlider.Value
            : OrganizerContentScale.StoreIconItemScale(ManageItemScaleSlider.Value, _editing.IconContentScale);
        return Clone(_editing);
    }

    private void ScheduleRuntimeApply(OrganizerVisualChange changes)
    {
        _pendingVisualChanges |= changes;
        if (_runtimeApplyScheduled) return;
        _runtimeApplyScheduled = true;
        CompositionTarget.Rendering += ApplyPendingRuntimeChanges;
    }

    private void ApplyPendingRuntimeChanges(object? sender, object args)
    {
        if (_runtimeApplyScheduled) CompositionTarget.Rendering -= ApplyPendingRuntimeChanges;
        _runtimeApplyScheduled = false;
        OrganizerVisualChange changes = _pendingVisualChanges;
        _pendingVisualChanges = OrganizerVisualChange.None;
        if (changes != OrganizerVisualChange.None && CaptureManageDraft() is { } draft)
        {
            string? error = _host.ApplyOrganizerRuntime(draft, changes);
            if (error is not null)
            {
                ShowError(AppStrings.Get("OrganizerModeErrorTitle"), error);
                LoadManageEditor(draft.Id);
            }
        }
    }

    private async void StateSaveTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        await FlushPendingManageChangesAsync(commitName: false);
    }

    internal async Task<bool> FlushPendingManageChangesAsync(bool commitName = true)
    {
        try
        {
            _stateSaveTimer.Stop();
            if (_runtimeApplyScheduled) ApplyPendingRuntimeChanges(null, EventArgs.Empty);
            if (commitName && !await CommitManageNameAsync()) return false;

            while (_manageSaveTask is { } inFlight)
            {
                long inFlightVersion = _manageSaveVersion;
                bool saved = await ObserveManageSaveAsync(inFlight);
                // A newer edit may already have consumed its debounce while waiting here.
                // Save that edit even if the older write failed; do not retry the same failed version.
                if (!saved && _manageChangeVersion <= inFlightVersion) return false;
            }
            return _savedManageChangeVersion >= _manageChangeVersion || await TrackManageSaveAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法保存收纳窗设置。", ex);
            ShowError(AppStrings.Get("SaveConfigurationError"), ex.Message);
            return false;
        }
    }

    private Task<bool> TrackManageSaveAsync()
    {
        _manageSaveVersion = _manageChangeVersion;
        Task<bool> saveTask = SaveManageChangesAsync(_manageChangeVersion);
        _manageSaveTask = saveTask;
        return ObserveManageSaveAsync(saveTask);
    }

    private async Task<bool> ObserveManageSaveAsync(Task<bool> saveTask)
    {
        bool saved = await saveTask;
        if (ReferenceEquals(_manageSaveTask, saveTask)) _manageSaveTask = null;
        return saved;
    }

    private async Task<bool> SaveManageChangesAsync(long changeVersion)
    {
        try
        {
            await _host.SaveStateAsync();
            _savedManageChangeVersion = Math.Max(_savedManageChangeVersion, changeVersion);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法保存收纳窗设置。", ex);
            ShowError(AppStrings.Get("SaveConfigurationError"), ex.Message);
            return false;
        }
    }

    private bool _deleteDialogOpen;

    private async void DeleteOrganizerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_deleteDialogOpen || _selectedId is not Guid id || _host.TransferQueue.IsActive) return;
        OrganizerDefinition? definition = _host.State.Organizers.FirstOrDefault(item => item.Id == id);
        if (definition is null) return;
        _deleteDialogOpen = true;
        try
        {
            DisplayInfo display = NativeMethods.GetWindowRect(Hwnd, out NativeMethods.RECT bounds)
                ? DisplayPlacementService.ForBounds(bounds) : DisplayPlacementService.GetDisplay();
            OrganizerDeleteDisposition? choice = await OwnedDialogWindow.ShowDeleteChoiceAsync(
                Hwnd, display, _host, definition.Name, AppPaths.ResolveStoragePath(definition));
            if (choice is not OrganizerDeleteDisposition disposition) return;
            TransferOutcome outcome = await _host.DeleteOrganizerAsync(id, disposition);
            if (outcome.Status is not (TransferStatus.Moved or TransferStatus.Retained))
            {
                ShowError(AppStrings.Get("DeleteErrorTitle"), outcome.Message);
                if (outcome.Status == TransferStatus.CopiedSourceRetained) ConsoleInfoBar.Severity = InfoBarSeverity.Warning;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法删除收纳窗。", ex);
            ShowError(AppStrings.Get("DeleteErrorTitle"), ex.Message);
        }
        finally { _deleteDialogOpen = false; }
    }

    private void RecreateStorageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedId is not Guid id) return;
        try { _host.RecreateStorage(id); }
        catch (Exception ex)
        {
            AppLogger.Error("无法重建收纳目录。", ex);
            ShowError(AppStrings.Get("RecreateStorageErrorTitle"), ex.Message);
        }
    }

    private void OpenManagedFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ManagePathBox.Text)) return;
        if (!Directory.Exists(ManagePathBox.Text))
        {
            ShowError(AppStrings.Get("OpenFolderErrorTitle"), AppStrings.Get("MissingStorageMessage"));
            return;
        }
        try
        {
            using Process? _ = Process.Start(new ProcessStartInfo(ManagePathBox.Text) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法打开收纳目录：{ManagePathBox.Text}", ex);
            ShowError(AppStrings.Get("OpenFolderErrorTitle"), ex.Message);
        }
    }

    private void ShowError(string title, string message)
    {
        _errorInfoBarTimer.Stop();
        ConsoleInfoBar.Title = title;
        ConsoleInfoBar.Message = message;
        ConsoleInfoBar.Severity = InfoBarSeverity.Error;
        ConsoleInfoBar.IsOpen = true;
        _errorInfoBarTimer.Start();
    }

    private OrganizerVisualChange GetVisualChange(object sender)
    {
        if (ReferenceEquals(sender, ManageNameBox)) return OrganizerVisualChange.Name;
        if (ReferenceEquals(sender, ManagePlacementModeCombo)) return OrganizerVisualChange.PlacementMode | OrganizerVisualChange.CompactScale | OrganizerVisualChange.Docking | OrganizerVisualChange.ExpandedContentMode;
        if (ReferenceEquals(sender, ManageExpandedContentModeCombo)) return OrganizerVisualChange.ExpandedContentMode;
        if (ReferenceEquals(sender, ManageDisplayCombo) || ReferenceEquals(sender, ManageDockEdgeCombo)) return OrganizerVisualChange.Docking;
        if (ReferenceEquals(sender, ManageCompactScaleSlider)) return OrganizerVisualChange.CompactScale;
        if (ReferenceEquals(sender, ManageCanvasScaleSlider)) return OrganizerVisualChange.CanvasScale | OrganizerVisualChange.ItemScale;
        if (ReferenceEquals(sender, ManageItemScaleSlider)) return OrganizerVisualChange.ItemScale;
        return OrganizerVisualChange.Layout | OrganizerVisualChange.ItemScale | OrganizerVisualChange.CanvasScale;
    }

    private void PopulateDisplayCombos()
    {
        string? addDevice = SelectedDisplayDevice(AddDisplayCombo);
        string? manageDevice = SelectedDisplayDevice(ManageDisplayCombo);
        IReadOnlyList<DisplayInfo> displays = DisplayPlacementService.GetDisplays();
        PopulateDisplayCombo(AddDisplayCombo, displays, addDevice);
        PopulateDisplayCombo(ManageDisplayCombo, displays, manageDevice);
    }

    private static void PopulateDisplayCombo(ComboBox combo, IReadOnlyList<DisplayInfo> displays, string? selectedDevice)
    {
        combo.Items.Clear();
        for (int index = 0; index < displays.Count; index++)
        {
            DisplayInfo display = displays[index];
            combo.Items.Add(new ComboBoxItem
            {
                Tag = display.Device,
                Content = AppStrings.Format("DisplayItemFormat", index + 1, display.Monitor.Width, display.Monitor.Height)
            });
        }
        SelectDisplay(combo, selectedDevice);
    }

    private static void SelectDisplay(ComboBox combo, string? device)
    {
        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, device, StringComparison.OrdinalIgnoreCase));
        if (combo.SelectedIndex < 0 && combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string? SelectedDisplayDevice(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string;

    private static string DockEdgeName(OrganizerDockEdge edge) => AppStrings.Get(edge switch
    {
        OrganizerDockEdge.Left => "DockLeft",
        OrganizerDockEdge.Top => "DockTop",
        OrganizerDockEdge.Bottom => "DockBottom",
        _ => "DockRight"
    });

    private static DisplayInfo GetPrimaryDisplay() => DisplayPlacementService.GetDisplays()
        .FirstOrDefault(display => display.Monitor.Left == 0 && display.Monitor.Top == 0)
        ?? DisplayPlacementService.GetDisplays().First();

    private static void SetPercent(TextBlock target, double value) => target.Text = $"{Math.Round(value * 100):0}%";

    private static void ConfigureGridSliders(Slider rows, Slider columns, bool station)
    {
        rows.Minimum = station ? OrganizerLimits.MinimumStationRows : OrganizerLimits.MinimumGridDimension;
        rows.Maximum = station ? OrganizerLimits.MaximumStationRows : OrganizerLimits.MaximumLayoutDimension;
        columns.Minimum = station ? OrganizerLimits.MinimumStationColumns : OrganizerLimits.MinimumGridDimension;
        columns.Maximum = station ? OrganizerLimits.MaximumStationColumns : OrganizerLimits.MaximumLayoutDimension;
        rows.Value = Math.Clamp(rows.Value, rows.Minimum, rows.Maximum);
        columns.Value = Math.Clamp(columns.Value, columns.Minimum, columns.Maximum);
    }

    private static (int Rows, int Columns) ReadGridDimensions(Slider rows, Slider columns, bool station) => (
        Math.Clamp((int)Math.Round(rows.Value),
            station ? OrganizerLimits.MinimumStationRows : OrganizerLimits.MinimumGridDimension,
            station ? OrganizerLimits.MaximumStationRows : OrganizerLimits.MaximumLayoutDimension),
        Math.Clamp((int)Math.Round(columns.Value),
            station ? OrganizerLimits.MinimumStationColumns : OrganizerLimits.MinimumGridDimension,
            station ? OrganizerLimits.MaximumStationColumns : OrganizerLimits.MaximumLayoutDimension));

    private static OrganizerDefinition Clone(OrganizerDefinition source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        CreatedAtUtc = source.CreatedAtUtc,
        PlacementMode = source.PlacementMode,
        ExpansionMode = source.ExpansionMode,
        DockEdge = source.DockEdge,
        DockOrientation = source.DockOrientation,
        DockIconSizeDip = source.DockIconSizeDip,
        DockSpacingFactor = source.DockSpacingFactor,
        DockCenter = source.DockCenter is null ? null : new WidgetPosition
        {
            MonitorDevice = source.DockCenter.MonitorDevice,
            MonitorId = source.DockCenter.MonitorId,
            XDip = source.DockCenter.XDip,
            YDip = source.DockCenter.YDip,
            SavedWorkAreaWidthDip = source.DockCenter.SavedWorkAreaWidthDip,
            SavedWorkAreaHeightDip = source.DockCenter.SavedWorkAreaHeightDip
        },
        Layout = new OrganizerLayout { Mode = source.Layout.Mode, Rows = source.Layout.Rows, Columns = source.Layout.Columns },
        CompactScale = source.CompactScale,
        CanvasScale = source.CanvasScale,
        ItemScale = source.ItemScale,
        NameScale = source.NameScale,
        CompactListItemScale = source.CompactListItemScale,
        IconContentScale = source.IconContentScale,
        CompactListContentScale = source.CompactListContentScale,
        ExpandedContentMode = source.ExpandedContentMode,
        CompactListCanvasWidthDip = source.CompactListCanvasWidthDip,
        CompactListCanvasHeightDip = source.CompactListCanvasHeightDip,
        ManualCanvasBaseWidthDip = source.ManualCanvasBaseWidthDip,
        ManualCanvasBaseHeightDip = source.ManualCanvasBaseHeightDip,
        Position = source.Position is null ? null : new WidgetPosition
        {
            MonitorDevice = source.Position.MonitorDevice,
            MonitorId = source.Position.MonitorId,
            XDip = source.Position.XDip,
            YDip = source.Position.YDip,
            SavedWorkAreaWidthDip = source.Position.SavedWorkAreaWidthDip,
            SavedWorkAreaHeightDip = source.Position.SavedWorkAreaHeightDip
        },
        ExpandedPosition = source.ExpandedPosition is null ? null : new WidgetPosition
        {
            MonitorDevice = source.ExpandedPosition.MonitorDevice,
            MonitorId = source.ExpandedPosition.MonitorId,
            XDip = source.ExpandedPosition.XDip,
            YDip = source.ExpandedPosition.YDip,
            SavedWorkAreaWidthDip = source.ExpandedPosition.SavedWorkAreaWidthDip,
            SavedWorkAreaHeightDip = source.ExpandedPosition.SavedWorkAreaHeightDip
        },
        StorageRelativePath = source.StorageRelativePath,
        StorageAbsolutePath = source.StorageAbsolutePath,
        IconRowCounts = source.IconRowCounts.ToList(),
        ItemOrder = source.ItemOrder.ToList()
    };
}

