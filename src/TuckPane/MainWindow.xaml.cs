using System.Diagnostics;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using TuckPane.Core;
using TuckPane.Controls;
using TuckPane.Models;
using TuckPane.Services;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.VisualBasic.FileIO;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI.ViewManagement;
using WinUIEx;
using WinRT.Interop;

namespace TuckPane;

public sealed partial class MainWindow : Window
{
    private const double CompactWidthDip = OrganizerLimits.CompactWindowWidthDip;
    private const double CompactHeightDip = OrganizerLimits.CompactWindowHeightDip;
    private const int CompactPreviewRows = 2;
    private const int CompactPreviewColumns = 2;
    private const int CompactPreviewItemCount = CompactPreviewRows * CompactPreviewColumns;
    private const double CompactCornerRadiusDip = 8;
    private const double ExpandedCornerRadiusDip = 36;
    private const double TransitionResponseSeconds = .30;
    private const double StationTransitionResponseSeconds = .24;
    private const int ReducedMotionDurationMs = 120;
    private const int LongPressMs = 350;
    private const double LongPressMoveLimitDip = 8;
    private const int NoteDragShellCompletionGraceMs = 750;
    private const double ItemGapDip = DisplayPlacementService.ItemGapDip;
    private const double CompactListItemHeightDip = 36;
    private const double CompactListIconSizeDip = 20;
    private const double CompactListFontSizeDip = 14;
    private static readonly long OleMouseMoveMinimumTicks = Math.Max(1, Stopwatch.Frequency / 120);

    private readonly AppHost _host;
    private StorageService _storage;
    private IReadOnlySet<string> _knownPortableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private long _ignoredPortableSaveEvents;
    private int _catalogScanActive;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(FileSystemWatcher Watcher, string OldName, string NewName)> _catalogRenames = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _watcherChangedNames = new(StringComparer.OrdinalIgnoreCase);
    private int _watcherFullIconRefresh;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _longPressTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _externalHoverTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _desktopRepairTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _watcherDebounceTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _watcherCooldownTimer;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _interactionSaveTimer;
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();
    private readonly Windows.UI.ViewManagement.AccessibilitySettings _accessibilitySettings = new();
    private readonly SystemAppearanceWatcher _systemAppearance;
    private bool? _lastPreviewEdgeGlow;
    private readonly SolidColorBrush _organizerTextBrush = new(Microsoft.UI.Colors.White);
    private readonly LongPressGesture _longPressGesture = new(LongPressMoveLimitDip);
    private readonly OrganizerRowLayout _rowLayout = new();
    private readonly SolidColorBrush _transparentItemBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _hoveredItemBrush = new(ColorHelper.FromArgb(20, 24, 38, 56));
    private readonly SolidColorBrush _pressedItemBrush = new(ColorHelper.FromArgb(36, 24, 38, 56));
    private readonly SolidColorBrush _draggedItemBrush = new(ColorHelper.FromArgb(28, 24, 38, 56));
    private readonly SolidColorBrush _collapseHoverBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _collapsePressedBrush = new(Colors.Transparent);
    private readonly SolidColorBrush _folderFallbackBrush = new(ColorHelper.FromArgb(255, 106, 210, 255));
    private readonly SolidColorBrush _fileFallbackBrush = new(ColorHelper.FromArgb(255, 236, 239, 245));
    private readonly NativeMethods.SubclassProc _gestureWindowProc;
    private readonly NativeMethods.WindowProc _canvasResizeWindowProc;
    private readonly ThemeBackdrop _compactBackdrop = new(ThemeTarget.Organizer, "compact", useRoundedMask: true);
    private bool _compactBackdropAttached;
    private bool _surfaceClipsQueued;
    private bool _positionedRepairInFlight;
    private XamlRoot? _subscribedXamlRoot;
    private readonly PointerEventHandler _expandedPointerPressedHandler;
    private readonly PointerEventHandler _expandedPointerMovedHandler;
    private readonly PointerEventHandler _expandedPointerReleasedHandler;
    private readonly PointerEventHandler _expandedPointerCanceledHandler;
    private readonly PointerEventHandler _expandedPointerCaptureLostHandler;
    private readonly PointerEventHandler _expandedPointerWheelChangedHandler;
    private readonly PointerEventHandler _rootPointerPressedHandler;
    private readonly ThemeBackdrop _expandedBackdrop;
    private readonly ThemeSurface _compactSurface;
    private readonly ThemeSurface _expandedSurface;
    private readonly ThemeEdgeSurface _compactEdgeSurface;
    private readonly ThemeEdgeSurface _expandedEdgeSurface;
    private readonly Dictionary<Image, (string Path, object Token)> _pendingIconLoads = [];
    private readonly SemaphoreSlim _iconLoadGate = new(3, 3);
    private static readonly UIntPtr GestureSubclassId = new(0x47464452UL);

    private OrganizerDefinition _definition;
    private readonly ObservableCollection<WidgetItem> _items = [];
    private IntPtr _hwnd;
    private AppWindow? _appWindow;
    private bool _hostWindowInitialized;
    private readonly List<IntPtr> _canvasResizeEdgeWindows = [];
    private readonly Dictionary<IntPtr, IntPtr> _canvasResizeOriginalWindowProcs = [];
    private DesktopLayerService? _desktopLayer;
    private OutsideClickHook? _outsideClickHook;
    private FileSystemWatcher? _watcher;
    private readonly WatcherRecovery _watcherRecovery = new();
    private NativeMethods.RECT _compactBounds;
    private NativeMethods.RECT _containedAnchorBounds;
    private DisplayInfo? _stationDisplay;
    private bool _expanded;
    private bool _animating;
    private bool _closing;
    private bool _stationVisible = true;
    private bool _stationReady;
    private readonly InteractionSession _widgetGesture = new();
    private readonly InteractionSession _resizeGesture = new();
    private Task? _initializationTask;
    private Task? _stationContentTask;
    private readonly CancellationTokenSource _windowLifetime = new();
    private bool _runtimeVisible = true;
    private bool _stationTransitionPending;
    private long? _stationPointerCollapseRequest;
    private long _stationHotSince;
    private long _stationOutsideSince;
    private long _ordinaryOutsideSince;
    private int _overlayOpenCount;
    private CancellationTokenSource? _transitionCancellation;
    private RectangleClip? _compactClip;
    private RectangleClip? _expandedClip;
    private RectangleClip? _stationTransitionClip;
    private bool _stationTransitionClipActive;
    private double _lastAnimatedCornerRadius = double.NaN;
    private Visual? _expandedCompositionVisual;
    private int _compactPreviewVersion;
    private double _transitionProgress;
    private double _transitionVelocity;
    private Vector2 _transitionAnchorDip;
    private Vector2 _transitionStartScale = Vector2.One;
    private Vector3 _transitionCompactTranslation;
    private CollapseTransitionGeometry? _collapseTransitionGeometry;
    private int _lastTransitionWindowLeft = int.MinValue;
    private int _lastTransitionWindowTop = int.MinValue;

    private uint _pressedPointerId;
    private Point _pressPointDip;
    private NativeMethods.POINT _pressCursorPx;
    private NativeMethods.POINT? _widgetTouchPointPx;
    private NativeMethods.RECT _pressWindowBounds;
    private NativeMethods.RECT _positionedDragOriginBounds;
    private NativeMethods.RECT _dragCurrentBounds;
    private bool _pressActive;
    private bool _widgetDragging;
    private bool _widgetDragTopmost;
    private bool _draggingExpanded;
    private bool _nativeMouseCapture;
    internal bool HasInitializedPlacementBounds { get; private set; }
    private bool _positionOnFallbackDisplay;
    private bool _expandedPositionOnFallbackDisplay;
    private bool _pendingDisplayTopologyRefresh;
    private bool _dragRenderingSubscribed;
    private bool _dragClockBoosted;
    private CompositorClockBoostLease? _dragClockBoostLease;
    private DisplayInfo? _dragDisplay;
    private WindowAlignmentInsets? _dragAlignmentInsets;
    private WindowAlignmentState _windowAlignmentState;
    private WindowAlignmentGuideOverlay? _windowAlignmentGuide;
    private long _dragStartedAt;
    private long _pressStartedAt;
    private int _dragInputCount;
    private int _dragCommitCount;
    private int _dragRenderTickCount;
    private bool _hasLastDragCursor;
    private NativeMethods.POINT _lastDragCursor;
    private bool _hasPendingWidgetDragCursor;
    private NativeMethods.POINT _pendingWidgetDragCursor;
    private CanvasResizeSession? _canvasResize;
    private bool _canvasResizeCaptured;
    private bool _canvasResizeRenderingSubscribed;
    private CompositorClockBoostLease? _canvasResizeClockBoostLease;
    private bool _canvasResizeCommitQueued;
    private bool _hasPendingCanvasResizeCursor;
    private NativeMethods.POINT _pendingCanvasResizeCursor;
    private bool _hasLastCanvasResizeCursor;
    private NativeMethods.POINT _lastCanvasResizeCursor;
    private int _wheelDeltaRemainder;
    private SmoothScrollState _gridScrollState = SmoothScrollState.Empty;
    private SmoothScrollState _compactListScrollState = SmoothScrollState.Empty;
    private bool _smoothScrollRenderingSubscribed;
    private long _smoothScrollLastFrame;
    private int _pendingWheelScroll = -1;
    private bool _canvasResizeProbeRunning;
    private bool _shellContextMenuOpen;
    private bool _contextMenuActivated;
    private bool _contextMenuCounted;
    private NativeMethods.POINT _contextMenuScreenPoint;
    private bool _hoverExpandScrollToEnd;

    private string? _draggedRelativeName;
    private bool _shellDragActive;
    private ItemReorderSession? _itemReorderSession;
    private Border? _itemDragHost;
    private uint _itemDragPointerId;
    private PointerPoint? _itemDragLastPointerPoint;
    private Point _itemDragPointerInWindow;
    private SmoothScrollState _itemDragScroll;
    private readonly ScrollingScrollOptions _immediateScrollOptions =
        new(ScrollingAnimationMode.Disabled, ScrollingSnapPointsMode.Ignore);
    private PointerDeviceType _itemDragPointerType;
    private readonly NativeMethods.HookProc _itemDragBoundaryHookProc;
    private IntPtr _itemDragBoundaryHook;
    private Thread? _itemDragBoundaryHookThread;
    private readonly ManualResetEventSlim _itemDragBoundaryHookReady = new(false);
    private uint _itemDragBoundaryHookThreadId;
    private int _itemDragBoundaryHookStopRequested;
    private int _itemDragBoundaryArmed;
    private int _itemDragBoundaryPromotionPosted;
    private long _itemDragBoundaryDetectedAt;
    private NativeMethods.RECT _itemDragBoundaryBounds;
    private IconDragBoundary? _itemIconDragBoundary;
    private int _itemDragOleMouseMovePending;
    private long _itemDragLastOleMouseMoveForwardedAt;
    private bool _itemDragRenderingSubscribed;
    private bool _itemDragLanding;
    private bool _itemCollectionMoveInProgress;
    private bool _shellPromotionPending;
    private bool _shellDropFinalizing;
    private bool _internalOleDropAccepted;
    private bool _dragHasLocalFile;
    private Guid? _noteDragPreparationId;
    private Task<(string Path, bool RestoreWindow, IStorageItem StorageItem)>? _noteDragPreparationTask;
    private Task _noteDragCleanupTask = Task.CompletedTask;
    private long _shellPromotionRequestedAt;
    private long _itemDragPressedAt;
    private double _nativeDragCellWidth;
    private double _nativeDragCellHeight;
    private bool _nativeItemMotionRenderingSubscribed;
    private long _nativeItemMotionRenderingStartedAt;
    private bool _itemReorderProbeRunning;
    private bool _hasContainedDragPreview;
    private NativeMethods.POINT _lastContainedDragPreviewCursor;
    private NativeMethods.RECT _lastContainedDragPreviewBounds;
    private IntPtr _containedDragPreviewOwner;
    private readonly bool _itemDragTraceEnabled = Environment.GetEnvironmentVariable("GLASSFOLDER_TEST_ITEM_DRAG_TRACE") == "1";
    private bool _catalogRefreshPending;
    private int _watcherRefreshPosted;
    private bool _catalogRefreshIconsPending;
    private HashSet<string>? _catalogChangedIconNamesPending;
    private bool _catalogNotifyUnsupportedPending;
    private Task? _catalogRefreshTask;
    private long _itemDragLastFrame;
    private bool _itemReorderUsesAnimations;
    private TaskCompletionSource? _itemMotionSettled;
    private int[]? _gapTransitionFrom;
    private int[]? _gapTransitionTo;
    private long _gapTransitionStartedAt;
    private int _gapTransitionRevision;
    private int _gapMaterializedRevision;
    private bool _gapTransitionCompleting;
    private TaskCompletionSource? _gapTransitionSettled;
    private CancellationTokenSource? _shellPreparationCancellation;
    private long _catalogRefreshGeneration;
    private readonly RealizedItemRegistry<Border> _realizedItemHosts = new();
    private readonly List<Border> _realizedHostScratch = [];
    private readonly HashSet<string> _itemDragIdentityWarnings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Border, ItemMotionState> _itemMotionStates = new(ReferenceEqualityComparer.Instance);
    private int _itemElementsPrepared;
    private int _itemElementsCleared;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _itemTouchHoldTimer;
    private HashSet<string> _lastUnsupported = new(StringComparer.OrdinalIgnoreCase);
    private double _appliedCompactScale = 1;
    private double _positionedCompactWidthDip;
    private double _positionedCompactHeightDip;

    private sealed class ItemMotionState
    {
        internal Vector3 Translation;
        internal Vector3 TranslationTarget;
        internal Vector3 TranslationVelocity;
        internal Vector3 Scale = Vector3.One;
        internal Vector3 ScaleTarget = Vector3.One;
        internal Vector3 ScaleVelocity;
    }

    private sealed record CanvasResizeSession(
        CanvasResizeEdge Edge,
        NativeMethods.POINT StartCursor,
        NativeMethods.RECT StartBounds,
        bool CompactList,
        double StartCanvasScale,
        double StartContentScale,
        double BaseWidthDip,
        double BaseHeightDip,
        double MinimumCanvasScale,
        double MaximumCanvasScale,
        double DisplayScale,
        NativeMethods.RECT WorkArea,
        WindowAlignmentInsets? AlignmentInsets,
        DisplayInfo Display);

    public MainWindow(AppHost host, OrganizerDefinition definition)
    {
        _host = host;
        _definition = definition;
        _expandedBackdrop = new(ThemeTarget.Organizer, "expanded", useRoundedMask: IsDock);
        _storage = new StorageService(AppPaths.ResolveStoragePath(definition), createIfMissing: false);
        _gestureWindowProc = GestureWindowProc;
        _canvasResizeWindowProc = CanvasResizeWindowProc;
        _itemDragBoundaryHookProc = ItemDragBoundaryHookProc;
        InitializeComponent();
        SystemBackdrop = new TransparentWindowBackdrop();
        if (NeedsCompactSurface) EnsureCompactBackdropAttached();
        _expandedBackdrop.Attach(ExpandedSurfaceHost);
        ApplyExpandedContentInset();
        _rowLayout.DragSource = () => _itemReorderSession?.SourceIndex ?? -1;
        ItemsRepeater.ItemsSource = _items;
        _compactSurface = new ThemeSurface(CompactFinishHost, CompactThumbnailHost);
        _expandedSurface = new ThemeSurface(ExpandedFinishHost, ExpandedPanel);
        _compactEdgeSurface = new ThemeEdgeSurface(CompactEdgeOverlay, CompactThumbnailHost);
        _expandedEdgeSurface = new ThemeEdgeSurface(ExpandedEdgeOverlay, IsDock ? ExpandedPanel : null);
        CompactThumbnailHost.SizeChanged += SurfaceHost_SizeChanged;
        ExpandedPanel.SizeChanged += SurfaceHost_SizeChanged;
        ExpandedPanel.LayoutUpdated += ExpandedPanel_LayoutUpdated;
        WindowRoot.SizeChanged += SurfaceHost_SizeChanged;
        WindowRoot.Loaded += WindowRoot_Loaded;
        _expandedPointerPressedHandler = new PointerEventHandler(ExpandedView_PointerPressed);
        _expandedPointerMovedHandler = new PointerEventHandler(ExpandedView_PointerMoved);
        _expandedPointerReleasedHandler = new PointerEventHandler(ExpandedView_PointerReleased);
        _expandedPointerCanceledHandler = new PointerEventHandler(ExpandedView_PointerCanceled);
        _expandedPointerCaptureLostHandler = new PointerEventHandler(ExpandedView_PointerCaptureLost);
        _expandedPointerWheelChangedHandler = new PointerEventHandler(ExpandedView_PointerWheelChanged);
        _rootPointerPressedHandler = new PointerEventHandler(EndKeyboardNavigationOnPress);
        ExpandedView.AddHandler(UIElement.PointerPressedEvent, _expandedPointerPressedHandler, handledEventsToo: true);
        ExpandedView.AddHandler(UIElement.PointerMovedEvent, _expandedPointerMovedHandler, handledEventsToo: true);
        ExpandedView.AddHandler(UIElement.PointerReleasedEvent, _expandedPointerReleasedHandler, handledEventsToo: true);
        ExpandedView.AddHandler(UIElement.PointerCanceledEvent, _expandedPointerCanceledHandler, handledEventsToo: true);
        ExpandedView.AddHandler(UIElement.PointerCaptureLostEvent, _expandedPointerCaptureLostHandler, handledEventsToo: true);
        ExpandedView.AddHandler(UIElement.PointerWheelChangedEvent, _expandedPointerWheelChangedHandler, handledEventsToo: true);
        ItemsScrollView.ScrollCompleted += ItemsScrollView_ScrollCompleted;
        WindowRoot.AddHandler(UIElement.PointerPressedEvent, _rootPointerPressedHandler, handledEventsToo: true);
        WindowRoot.PointerEntered += WindowRoot_PointerEntered;
        WindowRoot.PointerExited += WindowRoot_PointerExited;
        Title = "TuckPane";
        _host.ThemeChanged += Host_ThemeChanged;
        _systemAppearance = new(DispatcherQueue, _accessibilitySettings, _uiSettings, () =>
        {
            if (!_closing) ApplyTheme();
        });
        ApplyTheme();
        ApplyLanguage();

        _longPressTimer = DispatcherQueue.CreateTimer();
        _longPressTimer.Interval = TimeSpan.FromMilliseconds(LongPressMs);
        _longPressTimer.IsRepeating = false;
        _longPressTimer.Tick += LongPressTimer_Tick;

        _externalHoverTimer = DispatcherQueue.CreateTimer();
        _externalHoverTimer.Interval = TimeSpan.FromMilliseconds(_host.State.GlobalSettings.HoverExpandDelayMs);
        _externalHoverTimer.IsRepeating = false;
        _externalHoverTimer.Tick += ExternalHoverTimer_Tick;

        _desktopRepairTimer = DispatcherQueue.CreateTimer();
        _desktopRepairTimer.Interval = TimeSpan.FromMilliseconds(
            _host.State.GlobalSettings.PerformanceTuning.DesktopRepairMilliseconds);
        _desktopRepairTimer.IsRepeating = true;
        _desktopRepairTimer.Tick += DesktopRepairTimer_Tick;

        _watcherDebounceTimer = DispatcherQueue.CreateTimer();
        _watcherDebounceTimer.Interval = TimeSpan.FromMilliseconds(250);
        _watcherDebounceTimer.IsRepeating = false;
        _watcherDebounceTimer.Tick += WatcherDebounceTimer_Tick;

        _watcherCooldownTimer = DispatcherQueue.CreateTimer();
        _watcherCooldownTimer.Interval = TimeSpan.FromSeconds(30);
        _watcherCooldownTimer.IsRepeating = false;
        _watcherCooldownTimer.Tick += WatcherCooldownTimer_Tick;

        _interactionSaveTimer = DispatcherQueue.CreateTimer();
        _interactionSaveTimer.Interval = TimeSpan.FromMilliseconds(350);
        _interactionSaveTimer.IsRepeating = false;
        _interactionSaveTimer.Tick += async (_, _) => await SaveStateAsync();

        _itemTouchHoldTimer = DispatcherQueue.CreateTimer();
        _itemTouchHoldTimer.Interval = TimeSpan.FromMilliseconds(LongPressMs);
        _itemTouchHoldTimer.IsRepeating = false;
        _itemTouchHoldTimer.Tick += ItemTouchHoldTimer_Tick;

        Activated += MainWindow_Activated;
        Activated += OrganizerTitleWindow_Activated;
        Closed += MainWindow_Closed;
        InitializeHoverWave();
    }

    public void ApplyLanguage()
    {
        LocalizeContextMenu(CompactTileContextMenu);
        LocalizeContextMenu(ExpandedViewContextMenu);
        UpdateContentModeMenuItems();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CollapseButton, AppStrings.Get("Collapse"));
        if (CompactWarningBadge.Visibility == Visibility.Visible) UpdateStorageAvailability(storageExists: false);
    }

    private void LocalizeContextMenu(MenuFlyout flyout)
    {
        LocalizeContextMenuItems(flyout.Items);
    }

    private void LocalizeContextMenuItems(IEnumerable<MenuFlyoutItemBase> items)
    {
        FontFamily family = new(AppStrings.FontFamily);
        bool station = _definition.PlacementMode == OrganizerPlacementMode.Station;
        foreach (MenuFlyoutItemBase entry in items)
        {
            if (entry is MenuFlyoutSubItem sub)
            {
                if (sub.Tag is string subKey) sub.Text = AppStrings.Get(subKey);
                sub.FontFamily = family;
                sub.CharacterSpacing = AppStrings.CharacterSpacing;
                LocalizeContextMenuItems(sub.Items);
                continue;
            }
            if (entry is not MenuFlyoutItem item) continue;
            // These two organizer menus have text-only commands. A toggle elsewhere
            // in the same menu must not reserve a check column to their left.
            if (item is not ToggleMenuFlyoutItem)
                item.Resources["MenuFlyoutItemPlaceholderThemeThickness"] = new Thickness(0);
            if (item.Tag is not string key) continue;
            item.Text = AppStrings.Get(key);
            item.FontFamily = family;
            item.CharacterSpacing = AppStrings.CharacterSpacing;
            item.Visibility = key switch
            {
                "ContextDuplicate" or "ContextRename" => station ? Visibility.Collapsed : Visibility.Visible,
                _ => Visibility.Visible
            };
        }
    }

    private void UpdateContentModeMenuItems()
    {
        UpdatePlacementModeMenuItems();
        UpdateExpansionModeControls();
        Visibility visibility = !OrganizerKinds.IsRegular(_definition.PlacementMode)
            ? Visibility.Collapsed
            : Visibility.Visible;
        string text = AppStrings.Get(_definition.ExpandedContentMode == OrganizerExpandedContentMode.Icon
            ? "ContextSwitchToCompactList"
            : "ContextSwitchToIcon");
        FontFamily family = new(AppStrings.FontFamily);
        foreach (MenuFlyoutItem item in new[] { CompactToggleContentModeMenuItem, ExpandedToggleContentModeMenuItem })
        {
            item.Visibility = visibility;
            item.Text = text;
            item.FontFamily = family;
            item.CharacterSpacing = AppStrings.CharacterSpacing;
        }
        RefreshOrganizerMenuVisibility();
    }

    private async void MainWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= MainWindow_Activated;
        try
        {
            await InitializeAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("初始化失败。", ex);
            _host.ReportOperationError(AppStrings.Get("AppStartupErrorTitle"), ex.Message, _hwnd, _definition.Position?.MonitorDevice);
        }
    }

    internal void InitializeHostWindow()
    {
        if (_hostWindowInitialized) return;
        _hostWindowInitialized = true;
        _hwnd = WindowNative.GetWindowHandle(this);
        _outsideClickHook = new OutsideClickHook(_hwnd, DispatcherQueue, HandleOutsideClick);
        WindowId windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Changed += MainAppWindow_Changed;
        _appWindow.Closing += MainAppWindow_Closing;
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
        }
        if (_definition.PlacementMode == OrganizerPlacementMode.Station) _appWindow.Hide();
        IntPtr desktopIconView = DesktopLayerService.FindDesktopIconView();
        IntPtr initialOwner = desktopIconView != IntPtr.Zero ? desktopIconView : _host.ResidentOwnerHwnd;
        _ = NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWLP_HWNDPARENT, initialOwner);
    }

    private void MainAppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs change)
    {
        if (change.DidVisibilityChange) _host.RefreshDockRunningSubscription();
    }

    private void MainAppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        try
        {
            if (_compactBackdropAttached) _compactBackdrop.DetachAndClose();
            _expandedBackdrop.DetachAndClose();
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            AppLogger.Error("Cannot close organizer backdrops safely.", ex);
        }
    }

    internal Task InitializeAsync() => _initializationTask ??= InitializeAndReportAsync();

    private async Task InitializeAndReportAsync()
    {
        try { await InitializeCoreAsync(); }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            _stationReady = false;
            RefreshPerformanceSettings();
            AppLogger.Error("初始化失败。", ex);
            if (!_closing) _host.ReportOperationError(AppStrings.Get("AppStartupErrorTitle"), ex.Message, _hwnd, _definition.Position?.MonitorDevice);
        }
    }

    private async Task InitializeCoreAsync()
    {
        AppPaths.EnsureCreated();
        InitializeHostWindow();
        _ = NativeMethods.SetWindowSubclass(_hwnd, _gestureWindowProc, GestureSubclassId, IntPtr.Zero);

        if (IsDock)
        {
            await InitializeDockAsync();
            return;
        }

        // A Station starts hidden. Native readiness must not wait for its first XAML load.
        if (_definition.PlacementMode == OrganizerPlacementMode.Station)
        {
            DisplayInfo stationDisplay = DisplayPlacementService.ResolveDisplay(_definition.Position, out bool stationFallback);
            _positionOnFallbackDisplay = stationFallback;
            _stationDisplay = stationDisplay;
            bool stationScalesNormalized = !stationFallback && NormalizeVisualScales(stationDisplay);
            _compactBounds = DisplayPlacementService.CalculateStationAnchor(stationDisplay, _definition.DockEdge, _definition.Position);
            HasInitializedPlacementBounds = true;
            bool correctedDisplay = false;
            if (!stationFallback)
            {
                bool backfilled = DisplayPlacementService.BackfillMonitorIdentity(_definition.Position, stationDisplay, isFallback: false);
                WidgetPosition stationPosition = DisplayPlacementService.Capture(_compactBounds);
                correctedDisplay = backfilled || !PositionsEqual(_definition.Position, stationPosition);
                _definition.Position = stationPosition;
            }
            _desktopLayer = new DesktopLayerService(_hwnd, IntPtr.Zero);
            _appWindow?.Hide();
            CompactView.Visibility = Visibility.Collapsed;
            ExpandedView.Visibility = Visibility.Collapsed;
            _stationReady = true;
            RefreshPerformanceSettings();
            FlushPendingDisplayTopologyRefresh();
            if (!stationFallback && (correctedDisplay || stationScalesNormalized)) await SaveStateAsync();
            return;
        }

        if (!IsContained) await WaitForLoadedAsync();
        if (_closing) return;
        _desktopLayer = new DesktopLayerService(_hwnd, IntPtr.Zero);
        UpdateOrganizerName();
        ApplyCompactScale(repositionWindow: false);

        DisplayInfo display = DisplayPlacementService.ResolveDisplay(_definition.Position, out bool isFallback);
        _positionOnFallbackDisplay = isFallback;
        bool normalizedVisualScales = !isFallback && NormalizeVisualScales(display);
        if (!isFallback && DisplayPlacementService.BackfillMonitorIdentity(_definition.Position, display, isFallback: false))
        {
            normalizedVisualScales = true;
        }
        if (_definition.ExpandedPosition is { } savedExpanded)
        {
            DisplayInfo expandedDisplay = DisplayPlacementService.ResolveDisplay(savedExpanded, out bool expandedFallback);
            _expandedPositionOnFallbackDisplay = expandedFallback;
            if (!expandedFallback && DisplayPlacementService.BackfillMonitorIdentity(savedExpanded, expandedDisplay, isFallback: false))
            {
                normalizedVisualScales = true;
            }
        }
        int compactWidth = DipToPx(GetCompactWidthDip(), display.Scale);
        int compactHeight = DipToPx(GetCompactHeightDip(), display.Scale);
        bool restoreAlignmentFrame = !IsContained && _definition.PlacementMode == OrganizerPlacementMode.Floating &&
            (_host.State.GlobalSettings.WindowAlignmentEnabled ||
             _definition.Position is { } savedPosition &&
             (savedPosition.XDip < 0 || savedPosition.YDip < 0 ||
              savedPosition.XDip * display.Scale + compactWidth > display.Work.Width ||
              savedPosition.YDip * display.Scale + compactHeight > display.Work.Height));
        WindowAlignmentInsets? restoreInsets = restoreAlignmentFrame
            ? CalculateCompactAlignmentInsets(compactWidth, compactHeight, display.Scale)
            : null;
        _compactBounds = DisplayPlacementService.RestoreToDisplay(
            _definition.Position,
            display,
            compactWidth,
            compactHeight,
            restoreInsets);
        HasInitializedPlacementBounds = true;
        if (!IsContained && !isFallback && _definition.PlacementMode == OrganizerPlacementMode.Positioned &&
            _host.FindCurrentPositionedPlacement(_definition.Id, _compactBounds) is { } positionedPlacement)
        {
            bool moved = !RectsEqual(_compactBounds, positionedPlacement.Bounds);
            MoveToPositionedPlacement(positionedPlacement.Bounds, positionedPlacement.CompactScale);
            if (moved)
            {
                _definition.Position = DisplayPlacementService.Capture(_compactBounds);
                normalizedVisualScales = true;
            }
        }
        _runtimeVisible = !IsContained;
        ApplyBounds(_compactBounds, show: !IsContained);
        if (normalizedVisualScales) await SaveStateAsync();
        if (!_uiSettings.AdvancedEffectsEnabled)
        {
            _host.NotifyTransparencyFallback();
        }
        RefreshPerformanceSettings();
        FlushPendingDisplayTopologyRefresh();
        StartWatcher();
        await RefreshCatalogAsync(notifyUnsupported: true, refreshIcons: true);
        if (!IsContained) WindowRoot.Focus(FocusState.Programmatic);
        if (IsPermanentlyExpanded || Environment.GetEnvironmentVariable("GLASSFOLDER_TEST_EXPANDED") == "1")
        {
            await ExpandAsync();
        }
        if (Environment.GetEnvironmentVariable("TUCKPANE_TEST_RESIZE_AUTORUN") == "1")
        {
            await RunCanvasResizeProbeAsync();
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("GLASSFOLDER_TEST_ITEM_REORDER_CYCLES"), out int reorderCycles))
        {
            if (!_expanded) await ExpandAsync();
            await RunItemReorderProbeAsync(Math.Clamp(reorderCycles, 0, 30));
        }
        if (Environment.GetEnvironmentVariable("GLASSFOLDER_TEST_ITEM_REORDER_MATRIX") == "1")
        {
            if (!_expanded) await ExpandAsync();
            await RunItemReorderMatrixProbeAsync();
        }
        if (int.TryParse(Environment.GetEnvironmentVariable("GLASSFOLDER_TEST_TRANSITION_CYCLES"), out int testCycles))
        {
            for (int cycle = 0; cycle < Math.Clamp(testCycles, 0, 60); cycle++)
            {
                if (!_expanded) await ExpandAsync();
                await CollapseAsync();
            }
        }
    }

    private async Task WaitForLoadedAsync()
    {
        if (WindowRoot.IsLoaded) return;
        RoutedEventHandler? handler = null;
        bool loaded = await UiEventAwaiter.WaitAsync(
            complete => { handler = (_, _) => complete(); WindowRoot.Loaded += handler; },
            _ => { if (handler is not null) WindowRoot.Loaded -= handler; },
            TimeSpan.FromSeconds(5), _windowLifetime.Token);
        if (!loaded) throw new TimeoutException("The organizer visual tree did not load within 5 seconds.");
    }

    private async Task PrepareStationContentAsync()
    {
        try
        {
            // Show without activation before waiting for Loaded; initialization remains hidden.
            _desktopLayer?.SetExpanded(true, stayTopmost: true);
            ApplyBounds(CalculateExpandedBounds(_compactBounds, _stationDisplay), show: true);
            await WaitForLoadedAsync();
            _windowLifetime.Token.ThrowIfCancellationRequested();
            UpdateOrganizerName();
            ApplyCompactScale(repositionWindow: false);
            // Slow directory enumeration must not hold the station's expand/collapse state.
            _ = RunSafelyAsync(async () =>
            {
                StartWatcher();
                await RefreshCatalogAsync(notifyUnsupported: true, refreshIcons: true);
            }, "中转站目录刷新失败");
        }
        catch
        {
            if (!_closing)
            {
                _appWindow?.Hide();
                _desktopLayer?.SetExpanded(false, showWindow: false);
            }
            throw;
        }
    }

    private async Task RunItemReorderProbeAsync(int cycles)
    {
        _itemReorderProbeRunning = true;
        try
        {
            for (int cycle = 0; cycle < cycles && _items.Count > 1; cycle++)
            {
                ConfigureItemsLayout();
                Border? host = null;
                for (int attempt = 0; attempt < 12 && host is null; attempt++)
                {
                    _animationTrace?.Metrics.RecordWork(AnimationTraceWork.UpdateLayout);
                    ItemsRepeater.UpdateLayout();
                    host = ItemsRepeater.TryGetElement(0) as Border ?? ItemsRepeater.GetOrCreateElement(0) as Border;
                    if (host is null) await WaitForNextRenderAsync(CancellationToken.None);
                }
                if (host?.DataContext is not WidgetItem item)
                    throw new InvalidOperationException("The reorder verification item was not realized.");

                double width = Math.Max(1, host.Width);
                double height = Math.Max(1, host.Height);
                Point press = new(width / 2, height / 2);
                var session = new ItemReorderSession(item.RelativeName, 0, press, press);
                session.Activate(press);
                _itemReorderSession = session;
                _itemDragHost = host;
                _itemDragPointerType = PointerDeviceType.Mouse;
                StartItemReorder();
                session.UpdateTarget(
                    new Point(press.X + width + GetItemLayoutGapDip(), press.Y),
                    width,
                    height,
                    GetItemLayoutGapDip(),
                    GetItemLayoutColumnCount(),
                    _items.Count);
                session.TryBeginPreviewTransition(_items.Count, out _, out _);
                ApplyAllProvisionalItemVisuals(animate: true);
                await CommitItemReorderAsync(session);
                AppLogger.Info($"内部换序探针完成 {cycle + 1}/{cycles}。");
            }
        }
        finally
        {
            _itemReorderProbeRunning = false;
        }
    }

    private async Task RunItemReorderMatrixProbeAsync()
    {
        int rows = Math.Max(1, _definition.Layout.Rows);
        int columns = GetItemLayoutColumnCount();
        int expectedCount = rows * columns;
        if (_items.Count != expectedCount)
            throw new InvalidOperationException($"The {columns}x{rows} reorder matrix requires exactly {expectedCount} items.");

        _itemReorderProbeRunning = true;
        try
        {
            ConfigureItemsLayout();
            _animationTrace?.Metrics.RecordWork(AnimationTraceWork.UpdateLayout);
            ItemsRepeater.UpdateLayout();
            await WaitForNextRenderAsync(CancellationToken.None);
            var slotOrigins = new Point[expectedCount];
            for (int index = 0; index < expectedCount; index++)
            {
                if (ItemsRepeater.TryGetElement(index) is not Border host)
                    throw new InvalidOperationException($"The {columns}x{rows} reorder element {index} was not realized.");
                slotOrigins[index] = host.TransformToVisual(ItemsRepeater).TransformPoint(new Point());
            }
            for (int source = 0; source < expectedCount; source++)
            {
                for (int target = 0; target < expectedCount; target++)
                {
                    if (source == target) continue;
                    if (ItemsRepeater.TryGetElement(source) is not Border sourceHost || sourceHost.DataContext is not WidgetItem item ||
                        ItemsRepeater.TryGetElement(target) is not Border targetHost)
                    {
                        throw new InvalidOperationException($"The {columns}x{rows} reorder element {source}->{target} was not realized.");
                    }

                    Point sourceOrigin = sourceHost.TransformToVisual(ItemsRepeater).TransformPoint(new Point());
                    Point targetOrigin = targetHost.TransformToVisual(ItemsRepeater).TransformPoint(new Point());
                    Point press = new(sourceOrigin.X + sourceHost.Width / 2, sourceOrigin.Y + sourceHost.Height / 2);
                    Point destination = new(targetOrigin.X + targetHost.Width / 2, targetOrigin.Y + targetHost.Height / 2);
                    var session = new ItemReorderSession(item.RelativeName, source, press, new Point(sourceHost.Width / 2, sourceHost.Height / 2));
                    session.Activate(press);
                    _itemReorderSession = session;
                    _itemDragHost = sourceHost;
                    session.UpdateTarget(destination, sourceHost.Width, sourceHost.Height, GetItemLayoutGapDip(), columns, _items.Count);
                    if (session.TargetIndex != target)
                        throw new InvalidOperationException($"The {columns}x{rows} target resolved as {session.TargetIndex}, expected {target}.");

                    session.TryBeginPreviewTransition(_items.Count, out _, out _);
                    ApplyAllProvisionalItemVisuals(animate: false);
                    int[] mapping = session.GetVisualIndices(_items.Count);
                    if (mapping.Distinct().Count() != _items.Count)
                        throw new InvalidOperationException($"The {columns}x{rows} mapping {source}->{target} contains duplicate slots.");
                    for (int index = 0; index < _items.Count; index++)
                    {
                        if (index == source || ItemsRepeater.TryGetElement(index) is not Border host) continue;
                        int visualIndex = mapping[index];
                        Vector2 expected = new(
                            (float)(slotOrigins[visualIndex].X - slotOrigins[index].X),
                            (float)(slotOrigins[visualIndex].Y - slotOrigins[index].Y));
                        Vector3 actual = GetItemMotion(host).TranslationTarget;
                        if (Vector2.DistanceSquared(expected, new Vector2(actual.X, actual.Y)) > 1f)
                        {
                            throw new InvalidOperationException(
                                $"The {columns}x{rows} visual target {source}->{target} is incorrect for item {index}: " +
                                $"expected ({expected.X:0.##},{expected.Y:0.##}), actual ({actual.X:0.##},{actual.Y:0.##}).");
                        }
                    }
                    CancelItemReorder(runPendingRefresh: false);
                }
            }
            AppLogger.Info($"满{columns}x{rows}换序矩阵完成{expectedCount * (expectedCount - 1)}/{expectedCount * (expectedCount - 1)}。");
        }
        finally
        {
            CancelItemReorder(runPendingRefresh: false);
            _itemReorderProbeRunning = false;
        }
    }

    private void StartWatcher()
    {
        if (_closing) return;
        StartStoragePathWatcher();
        if (_watcher is not null || !_storage.Exists) return;
        try { CreateWatcher(); }
        catch (Exception ex)
        {
            AppLogger.Error("Directory watcher start failed", ex);
            RecoverWatcher();
        }
    }

    private void CreateWatcher()
    {
        var watcher = new FileSystemWatcher(_storage.ItemsRoot)
        {
            IncludeSubdirectories = false,
            InternalBufferSize = 65536,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
        };
        watcher.Changed += Watcher_Changed;
        watcher.Created += Watcher_Changed;
        watcher.Deleted += Watcher_Changed;
        watcher.Renamed += Watcher_Changed;
        watcher.Error += Watcher_Error;
        _watcher = watcher;
        try
        {
            watcher.EnableRaisingEvents = true;
            _watcherCooldownTimer.Stop();
        }
        catch { _watcher = null; watcher.Dispose(); throw; }
    }

    private void Watcher_Error(object sender, ErrorEventArgs args)
    {
        if (_closing || !ReferenceEquals(sender, _watcher)) return;
        Interlocked.Exchange(ref _watcherFullIconRefresh, 1);
        AppLogger.Error("Directory watcher lost notifications", args.GetException());
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing || !ReferenceEquals(sender, _watcher)) return;
            _watcher.Dispose();
            _watcher = null;
            RecoverWatcher();
        });
    }

    private void RecoverWatcher()
    {
        _ = RecoverWatcherWithCooldownAsync();
    }

    private async Task RecoverWatcherWithCooldownAsync()
    {
        try
        {
            await _watcherRecovery.RequestAsync(() =>
            {
                _watcher?.Dispose();
                _watcher = null;
                if (_closing || !_storage.Exists) return false;
                CreateWatcher();
                return true;
            }, () =>
            {
                if (!_closing) _ = RunSafelyAsync(() => RefreshCatalogAsync(false, true), "目录监听恢复刷新失败");
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error("Directory watcher recovery failed", ex);
        }
        if (!_closing && _watcher is null)
        {
            _watcherCooldownTimer.Stop();
            _watcherCooldownTimer.Start();
        }
    }

    private void WatcherCooldownTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_closing || _watcher is not null) return;
        if (!_storage.Exists)
        {
            _watcherCooldownTimer.Stop();
            _watcherCooldownTimer.Start();
            return;
        }
        _watcherRecovery.HealthyChange();
        StartWatcher();
        if (_watcher is not null)
        {
            _ = RunSafelyAsync(() => RefreshCatalogAsync(false, true), "目录监听冷却恢复刷新失败");
        }
    }

    private void Watcher_Changed(object sender, FileSystemEventArgs args)
    {
        if (_closing || !ReferenceEquals(sender, _watcher)) return;
        if (!PortableDocumentCatalogChanges.ShouldRefresh(args.ChangeType, args.Name,
                (args as RenamedEventArgs)?.OldName, Volatile.Read(ref _knownPortableNames),
                Volatile.Read(ref _catalogScanActive) != 0))
        {
            if (AppLogger.PerformanceTraceEnabled && Interlocked.Increment(ref _ignoredPortableSaveEvents) % 32 == 1)
                AppLogger.Performance($"note-catalog ignored-save-events={_ignoredPortableSaveEvents} organizer={_definition.Id}");
            return;
        }
        if (args is RenamedEventArgs { OldName: { } oldName, Name: { } newName } && sender is FileSystemWatcher watcher)
        {
            _catalogRenames.Enqueue((watcher, oldName, newName));
            RecordChangedWatcherName(oldName);
            RecordChangedWatcherName(newName);
        }
        else
        {
            RecordChangedWatcherName(args.Name);
        }
        Interlocked.Increment(ref _catalogRefreshGeneration);
        if (Interlocked.Exchange(ref _watcherRefreshPosted, 1) == 0)
        {
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                if (_closing) { Volatile.Write(ref _watcherRefreshPosted, 0); return; }
                // The posted refresh represents all accumulated generations, including a new watcher.
                // An obsolete sender must not discard changes coalesced behind its callback.
                if (ReferenceEquals(sender, _watcher)) _watcherRecovery.HealthyChange();
                _watcherDebounceTimer.Stop();
                _watcherDebounceTimer.Start();
            }))
            {
                Volatile.Write(ref _watcherRefreshPosted, 0);
                AppLogger.Performance("catalog-watcher enqueue failed");
            }
        }
    }

    private void RecordChangedWatcherName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || _watcherChangedNames.Count >= 64)
        {
            Interlocked.Exchange(ref _watcherFullIconRefresh, 1);
            return;
        }
        _watcherChangedNames.TryAdd(name, 0);
    }

    private async void WatcherDebounceTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        Volatile.Write(ref _watcherRefreshPosted, 0);
        bool fullRefresh = Interlocked.Exchange(ref _watcherFullIconRefresh, 0) != 0;
        HashSet<string>? changedNames = null;
        if (!_watcherChangedNames.IsEmpty)
        {
            if (!fullRefresh) changedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string key in _watcherChangedNames.Keys)
            {
                if (_watcherChangedNames.TryRemove(key, out _))
                    changedNames?.Add(key);
            }
        }
        try
        {
            await RefreshCatalogAsync(
                notifyUnsupported: true,
                refreshIcons: fullRefresh || changedNames is null || changedNames.Count == 0,
                changedIconNames: fullRefresh ? null : changedNames);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法刷新收纳目录：{_storage.ItemsRoot}", ex);
            if (!_closing)
                ShowMessage(AppStrings.Format("DirectoryReadErrorFormat", Path.GetFileName(_storage.ItemsRoot), ex.Message), InfoBarSeverity.Warning);
        }
    }

    private Task RefreshCatalogAsync(bool notifyUnsupported, bool refreshIcons = false, IReadOnlySet<string>? changedIconNames = null)
    {
        CancelMissingFileRename();
        _catalogRefreshPending = true;
        Interlocked.Increment(ref _catalogRefreshGeneration);
        _catalogNotifyUnsupportedPending |= notifyUnsupported;
        _catalogRefreshIconsPending |= refreshIcons;
        if (!refreshIcons && changedIconNames is { Count: > 0 })
        {
            _catalogChangedIconNamesPending ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _catalogChangedIconNamesPending.UnionWith(changedIconNames);
        }
        return StartCatalogRefreshIfReady();
    }

    private bool IsCatalogRefreshBlocked() =>
        _fileRenameEdit is not null ||
        _itemReorderSession is not null || _shellDragActive || _shellPromotionPending ||
        _shellDropFinalizing || _itemDragLanding || _itemCollectionMoveInProgress ||
        _nativeItemMotionRenderingSubscribed || _dockIncomingGap is not null;

    private Task StartCatalogRefreshIfReady()
    {
        if (_closing || IsCatalogRefreshBlocked()) return Task.CompletedTask;
        if (_catalogRefreshTask is { IsCompleted: false }) return _catalogRefreshTask;
        if (!_catalogRefreshPending) return Task.CompletedTask;
        _catalogRefreshTask = FlushCatalogRefreshesAsync();
        return _catalogRefreshTask;
    }

    private async Task FlushCatalogRefreshesAsync()
    {
        Volatile.Write(ref _catalogScanActive, 1);
        CancellationToken cancellationToken = _windowLifetime.Token;
        try
        {
            while (_catalogRefreshPending && !_closing && !IsCatalogRefreshBlocked())
            {
                bool notifyUnsupported = _catalogNotifyUnsupportedPending;
                bool refreshIcons = _catalogRefreshIconsPending;
                HashSet<string>? changedIconNames = _catalogChangedIconNamesPending;
                _catalogRefreshPending = false;
                _catalogNotifyUnsupportedPending = false;
                _catalogRefreshIconsPending = false;
                _catalogChangedIconNamesPending = null;
                long generation = Volatile.Read(ref _catalogRefreshGeneration);
                if (!await RefreshCatalogCoreAsync(notifyUnsupported, refreshIcons, changedIconNames, generation, cancellationToken))
                {
                    // Preserve what a superseded scan was asked to do. A newer request
                    // can share this flush, including its completion, when it is ready.
                    _catalogNotifyUnsupportedPending |= notifyUnsupported;
                    _catalogRefreshIconsPending |= refreshIcons;
                    if (!refreshIcons && changedIconNames is { Count: > 0 })
                    {
                        _catalogChangedIconNamesPending ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        _catalogChangedIconNamesPending.UnionWith(changedIconNames);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _closing)
        {
            AppLogger.Performance("catalog-refresh cancelled");
        }
        finally
        {
            Volatile.Write(ref _catalogScanActive, 0);
            if (_catalogRefreshPending && !_closing && !IsCatalogRefreshBlocked())
            {
                _ = DispatcherQueue.TryEnqueue(() => _ = StartCatalogRefreshIfReady());
            }
        }
    }

    private async Task<bool> RefreshCatalogCoreAsync(
        bool notifyUnsupported,
        bool refreshIcons,
        IReadOnlySet<string>? changedIconNames,
        long generation,
        CancellationToken cancellationToken)
    {
        long traceStart = AppLogger.PerformanceTraceEnabled ? Stopwatch.GetTimestamp() : 0;
        WidgetItem[] containedOrganizers = _host.GetContainedOrganizerItems(_definition.Id).ToArray();
        StorageService storage = _storage;
        var (diskItems, unsupportedNames) = await Task.Run(
            () => (storage.ReadCatalogItems(), storage.ReadUnsupportedNames()), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_closing || generation != Volatile.Read(ref _catalogRefreshGeneration)) return false;
        if (IsCatalogRefreshBlocked())
        {
            // A gesture may have acquired the layout while the scan was in progress.
            _catalogRefreshPending = true;
            return false;
        }
        if (diskItems is null)
        {
            UpdateStorageAvailability(storageExists: false);
            return true;
        }
        long traceUiStart = traceStart == 0 ? 0 : Stopwatch.GetTimestamp();
        Volatile.Write(ref _knownPortableNames, (IReadOnlySet<string>)diskItems
            .Where(item => item.Kind is WidgetItemKind.PortableNote or WidgetItemKind.PortableTodo)
            .Select(item => item.RelativeName).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var byName = diskItems
            .Concat(_definition.Notes.Select(OrganizerNoteRules.CreateItem))
            .Concat(containedOrganizers)
            .ToDictionary(item => item.RelativeName, StringComparer.OrdinalIgnoreCase);
        // Follow rename pairs in arrival order, including multi-step and case-only renames.
        bool renamed = false;
        while (_catalogRenames.TryDequeue(out var change))
        {
            if (!ReferenceEquals(change.Watcher, _watcher)) continue;
            int slot = _definition.ItemOrder.FindIndex(key => key.Equals(change.OldName, StringComparison.OrdinalIgnoreCase));
            if (slot < 0 || _definition.ItemOrder.Any(key => key.Equals(change.NewName, StringComparison.OrdinalIgnoreCase)
                && !key.Equals(change.OldName, StringComparison.OrdinalIgnoreCase))) continue;
            _definition.ItemOrder[slot] = change.NewName;
            renamed = true;
        }
        var ordered = new List<WidgetItem>();
        foreach (string relativeName in _definition.ItemOrder)
        {
            if (byName.Remove(relativeName, out WidgetItem? item))
            {
                ordered.Add(item);
            }
        }

        ordered.AddRange(byName.Values.OrderBy(item => item.RelativeName, StringComparer.CurrentCultureIgnoreCase));
        List<string> nextOrder = ordered.Select(item => item.RelativeName).ToList();
        List<int> nextRows = IsDock ? _definition.IconRowCounts : OrganizerIconRows.Reconcile(_definition, nextOrder);
        bool changed = renamed || !_definition.ItemOrder.SequenceEqual(nextOrder, StringComparer.OrdinalIgnoreCase) ||
            !_definition.IconRowCounts.SequenceEqual(nextRows);
        ReconcileCatalogItems(ordered);
        _definition.IconRowCounts = nextRows;
        _definition.ItemOrder = nextOrder;
        if (changed)
        {
            await SaveStateAsync();
        }

        bool refreshCompactPreviewIcons = !_expanded && OrganizerKinds.IsRegular(_definition.PlacementMode) &&
            (refreshIcons || (changedIconNames is { Count: > 0 } && _items.Take(CompactPreviewItemCount).Any(item => changedIconNames.Contains(item.RelativeName))));
        RenderAll(refreshCompactIcons: refreshCompactPreviewIcons);
        if (refreshIcons) RefreshRealizedIcons(onlyNames: null);
        else if (changedIconNames is { Count: > 0 }) RefreshRealizedIcons(changedIconNames);
        _host.NotifyOrganizerPreviewChanged(_definition.Id);

        if (traceStart != 0)
            AppLogger.Performance($"note-catalog organizer={_definition.Id} readMs={Stopwatch.GetElapsedTime(traceStart, traceUiStart).TotalMilliseconds:F2} uiMs={Stopwatch.GetElapsedTime(traceUiStart).TotalMilliseconds:F2} items={ordered.Count}");

        var unsupported = unsupportedNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string[] addedUnsupported = unsupported.Except(_lastUnsupported, StringComparer.OrdinalIgnoreCase).ToArray();
        _lastUnsupported = unsupported;
        if (notifyUnsupported && addedUnsupported.Length > 0)
        {
            string message = AppStrings.Format("UnsupportedItemsFormat", string.Join(", ", addedUnsupported.Take(3)));
            ShowMessage(message, InfoBarSeverity.Warning);
        }
        return true;
    }

    private void ReconcileCatalogItems(IReadOnlyList<WidgetItem> desired)
    {
        _itemCollectionMoveInProgress = true;
        try
        {
            CatalogCollectionSync.Apply(_items, desired);
            if (IsDock) _host.RefreshDockRunningSubscription(invalidate: true);
        }
        finally
        {
            _itemCollectionMoveInProgress = false;
        }
    }

    private void RenderAll(bool refreshCompactIcons)
    {
        UpdateOrganizerName();
        RenderCompactPreview(refreshIcons: refreshCompactIcons);
        RenderItems();
    }

    private void UpdateOrganizerName()
    {
        CompactNameText.Text = _definition.Name;
        ExpandedNameText.Text = _definition.Name;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExpandedNameEditor, AppStrings.Get("ContextRename"));
        ExpandedNameText.FontSize = 42 * _host.State.GlobalSettings.ResolveExpandedNameScale(_definition.PlacementMode);
        ApplyOrganizerNameVisibility();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExpandedNameText, _definition.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CompactTile, _definition.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(CompactTile, $"OrganizerCompact-{_definition.Id:N}");
    }

    private void UpdateStorageAvailability(bool storageExists)
    {
        CompactWarningBadge.Visibility = storageExists ? Visibility.Collapsed : Visibility.Visible;
        string compactHelp = storageExists ? _definition.Name : AppStrings.Get("MissingStorage");
        ToolTipService.SetToolTip(CompactTile, storageExists && _definition.HideName ? null : compactHelp);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(CompactTile, storageExists ? string.Empty : compactHelp);
        bool showExpanded = !storageExists && OrganizerKinds.IsRegular(_definition.PlacementMode);
        if (showExpanded || ExpandedStorageWarning.Visibility == Visibility.Visible)
        {
            ExpandedStorageWarning.Visibility = showExpanded ? Visibility.Visible : Visibility.Collapsed;
            ToolTipService.SetToolTip(ExpandedStorageWarning, showExpanded ? AppStrings.Get("MissingStorageMessage") : null);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExpandedStorageWarningIcon, showExpanded ? compactHelp : string.Empty);
        }
    }

    private void RenderCompactPreview(bool refreshIcons = false)
    {
        UpdateStorageAvailability(_storage.Exists);
        UpdateCompactThumbnailMetrics();
        UpdateCompactPreviewItemScale();
        _ = RenderCompactPreviewAsync(++_compactPreviewVersion, refreshIcons);
    }

    private async Task RenderCompactPreviewAsync(int version, bool refreshIcons)
    {
        IReadOnlyList<WidgetItem> preview = _items.Take(CompactPreviewItemCount).ToArray();
        var tasks = new Task<BitmapSource?>[preview.Count];
        for (int index = 0; index < preview.Count; index++)
        {
            if (preview[index].Kind == WidgetItemKind.Organizer)
                tasks[index] = Task.FromResult<BitmapSource?>(null);
            else if (IsDocumentItem(preview[index]))
                tasks[index] = Task.FromResult<BitmapSource?>(GetDocumentIcon(preview[index]));
            else
                tasks[index] = GetIconThrottledAsync(preview[index].FullPath, refresh: refreshIcons);
        }
        BitmapSource?[] bitmaps = await Task.WhenAll(tasks);
        if (version != _compactPreviewVersion || _closing) return;

        Image[] images = [CompactPreviewImage0, CompactPreviewImage1, CompactPreviewImage2, CompactPreviewImage3];
        OrganizerPreviewControl[] organizerPreviews =
            [CompactOrganizerPreview0, CompactOrganizerPreview1, CompactOrganizerPreview2, CompactOrganizerPreview3];
        for (int index = 0; index < images.Length; index++)
        {
            bool occupied = index < preview.Count;
            bool organizerItem = occupied && preview[index] is { Kind: WidgetItemKind.Organizer, OrganizerId: not null };
            images[index].Source = occupied && !organizerItem ? bitmaps[index] : null;
            images[index].Visibility = occupied && !organizerItem ? Visibility.Visible : Visibility.Collapsed;
            organizerPreviews[index].Visibility = organizerItem ? Visibility.Visible : Visibility.Collapsed;
            organizerPreviews[index].RequestToken = null;
            if (organizerItem)
            {
                object requestToken = new();
                organizerPreviews[index].RequestToken = requestToken;
                _ = LoadOrganizerPreviewAsync(
                    organizerPreviews[index],
                    preview[index].OrganizerId!.Value,
                    requestToken);
            }
        }
    }

    private void RefreshRealizedIcons(IReadOnlySet<string>? onlyNames)
    {
        for (int index = 0; index < _items.Count; index++)
        {
            if (!TryGetRealizedItemHost(index, out Border host) || host.DataContext is not WidgetItem item ||
                IsDocumentItem(item) || item.Kind == WidgetItemKind.Organizer) continue;
            if (onlyNames is not null && !onlyNames.Contains(item.RelativeName)) continue;
            if (FindItemPart<Image>(host, "ItemImage") is Image image &&
                FindItemPart<FontIcon>(host, "ItemFallbackIcon") is FontIcon fallback)
            {
                _ = LoadIconAsync(image, item.FullPath, fallback, refresh: true, dockPresentation: IsDock);
            }
        }
    }

    private void UpdateCompactPreviewItemScale()
    {
        Grid grid = CompactPreviewGrid;
        grid.Margin = new Thickness(Math.Max(2, 3 * _appliedCompactScale));
        grid.ColumnSpacing = Math.Max(1, _appliedCompactScale);
        grid.RowSpacing = Math.Max(1, _appliedCompactScale);
        double iconSize = CalculateCompactPreviewIconSize(
            grid,
            Math.Max(1, grid.RowDefinitions.Count),
            Math.Max(1, grid.ColumnDefinitions.Count));
        Image[] images = [CompactPreviewImage0, CompactPreviewImage1, CompactPreviewImage2, CompactPreviewImage3];
        OrganizerPreviewControl[] organizerPreviews =
            [CompactOrganizerPreview0, CompactOrganizerPreview1, CompactOrganizerPreview2, CompactOrganizerPreview3];
        foreach (Image image in images)
        {
            image.Width = iconSize;
            image.Height = iconSize;
            image.HorizontalAlignment = HorizontalAlignment.Center;
            image.VerticalAlignment = VerticalAlignment.Center;
        }
        foreach (OrganizerPreviewControl preview in organizerPreviews)
        {
            preview.Width = iconSize;
            preview.Height = iconSize;
            preview.HorizontalAlignment = HorizontalAlignment.Center;
            preview.VerticalAlignment = VerticalAlignment.Center;
            preview.SetCompactVisual(true);
        }
    }

    private double CalculateCompactPreviewIconSize(Grid grid, int rows, int columns)
    {
        double width = CompactThumbnailHost.Width - grid.Margin.Left - grid.Margin.Right - grid.ColumnSpacing * Math.Max(0, columns - 1);
        double height = CompactThumbnailHost.Height - grid.Margin.Top - grid.Margin.Bottom - grid.RowSpacing * Math.Max(0, rows - 1);
        double slot = Math.Min(width / columns, height / rows);
        return Math.Max(2, slot * OrganizerLimits.CalculateCompactPreviewIconFraction(_definition.ItemScale));
    }

    private void RenderItems()
    {
        if (IsDock) { ApplyDockLayout(); return; }
        ConfigureItemsLayout();
    }

    internal void RefreshIconRowMode()
    {
        if (_closing || IsDock || IsCompactList) return;
        if (_itemReorderSession is not null) CancelItemReorder();
        ResetHoverWave();
        ConfigureItemsLayout();
    }

    private void ConfigureItemsLayout(bool updateItems = true)
    {
        if (IsDock)
        {
            ApplyDockContentLayout();
            if (updateItems) UpdateRealizedItems();
            InvalidateHoverGeometry();
            return;
        }
        _animationTrace?.Metrics.RecordWork(AnimationTraceWork.ConfigureLayout);
        Size viewport = GetItemsViewportSize();
        double width = viewport.Width;
        double height = viewport.Height;
        if (width <= 1 || height <= 1) return;
        ItemsScrollView.HorizontalScrollMode = ScrollingScrollMode.Disabled;
        ItemsScrollView.VerticalScrollMode = ScrollingScrollMode.Enabled;
        ItemsScrollView.IgnoredInputKinds = ScrollingInputKinds.MouseWheel;
        if (!double.IsNaN(ItemsRepeater.Height)) ItemsRepeater.Height = double.NaN;
        (double cellWidth, double cellHeight) = GetItemCellSizeDip(width, height);
        if (ItemsRepeater.Width != width) ItemsRepeater.Width = width;
        int columns = GetItemLayoutColumnCount();
        List<int> rows = OrganizerIconRows.DisplayRows(_definition, IsCompactList || _host.State.GlobalSettings.AutoFillIconRows, columns, _items.Count);
        _rowLayout.Configure(rows, columns, new Size(cellWidth, cellHeight), GetItemLayoutGapDip());
        if (!ReferenceEquals(ItemsRepeater.Layout, _rowLayout)) ItemsRepeater.Layout = _rowLayout;
        if (updateItems) UpdateRealizedItems();
        ReconcileSmoothScrollBounds();
        InvalidateHoverGeometry();
    }

    private void ApplyExpandedContentInset()
    {
        if (IsDock) { ApplyDockContentLayout(); return; }
        bool station = _definition.PlacementMode == OrganizerPlacementMode.Station;
        ExpandedTitleRow.Height = new GridLength(
            station ? 0 : DisplayPlacementService.ExpandedTitleBandDip);
        ApplyOrganizerNameVisibility();
        CollapseButton.Visibility = station || IsPermanentlyExpanded ? Visibility.Collapsed : Visibility.Visible;
        RefreshCollapseIndicator();
        double side = DisplayPlacementService.ResolveExpandedSideInset(
            _definition.PlacementMode,
            _definition.ExpandedContentMode);
        double scale = ContentScale;
        var inset = new Thickness(
            (IsCompactList ? OrganizerContentScale.CompactLeftInset(side, _definition.CompactListItemScale) : side) * scale,
            (station ? DisplayPlacementService.StationTopInsetDip : DisplayPlacementService.ExpandedTopInsetDip) * scale,
            side * scale,
            (station ? DisplayPlacementService.StationBottomInsetDip : DisplayPlacementService.ExpandedBottomInsetDip) * scale);
        // Icon rows must be clipped at the content edge, not at the panel edge.
        // A margin inside the scroller lets the next row occupy its bottom inset.
        ItemsScrollView.Margin = IsCompactList ? new Thickness(0) : inset;
        ItemsRepeater.Margin = IsCompactList ? inset : new Thickness(0);
    }

    private Size GetItemsViewportSize()
    {
        Thickness margin = ItemsRepeater.Margin;
        return new Size(
            Math.Max(0, ItemsScrollView.ActualWidth - margin.Left - margin.Right),
            Math.Max(0, ItemsScrollView.ActualHeight - margin.Top - margin.Bottom));
    }

    private bool IsCompactList =>
        OrganizerKinds.IsRegular(_definition.PlacementMode) &&
        _definition.ExpandedContentMode == OrganizerExpandedContentMode.CompactList;

    private int GetItemLayoutColumnCount() => IsDock
        ? (_definition.DockOrientation == DockOrientation.Horizontal ? Math.Max(1, _items.Count) : 1)
        : IsCompactList ? 1 : Math.Max(1, _definition.Layout.Columns);

    private double GetItemLayoutGapDip() => IsDock ? _dockGeometry.Pitch - _dockGeometry.IconSize : IsCompactList ? 0 : ItemGapDip * ContentScale;

    private (double Width, double Height) GetItemCellSizeDip(double width, double height) => IsDock
        ? (_dockGeometry.IconSize, _dockGeometry.IconSize) : IsCompactList
        ? (width, CompactListItemHeightDip * _definition.CompactListItemScale * ContentScale)
        : GetScaledGridCellSize(width, height);

    private void ItemsRepeater_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not Border host || host.DataContext is not WidgetItem item) return;
        _itemElementsPrepared++;
        _realizedItemHosts.Register(item.RelativeName, host);
        RegisterHoverItem(host);
        PrepareItemElement(host, item, loadIcon: true);
        ResetItemMotion(host);
        int itemIndex = IndexOfItem(item.RelativeName);
        if (!_itemCollectionMoveInProgress && itemIndex >= 0) ApplyProvisionalItemVisual(host, itemIndex, animate: false);
        if (_shellDragActive && _itemReorderSession is { } session &&
            item.RelativeName.Equals(session.RelativeName, StringComparison.OrdinalIgnoreCase))
        {
            ApplyNativeSourcePlaceholder(host);
        }
    }

    private void ItemsRepeater_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not Border host) return;
        _itemParts.Remove(host);
        CancelFileRenameForHost(host);
        if (FindItemPart<Image>(host, "ItemImage") is Image image)
            _pendingIconLoads.Remove(image);
        _itemElementsCleared++;
        _realizedItemHosts.Unregister(host);
        UnregisterHoverItem(host);
        if (!_itemCollectionMoveInProgress && ReferenceEquals(host, _itemDragHost))
        {
            if (_shellDragActive) _itemDragHost = null;
            else CancelItemReorder();
        }
        _itemMotionStates.Remove(host);
        host.Translation = Vector3.Zero;
        host.Scale = Vector3.One;
        host.Opacity = 1;
        host.Shadow = null;
        host.Background = _transparentItemBrush;
        ResetItemContentTransform(host);
        Canvas.SetZIndex(host, 0);
    }

    private void UpdateRealizedItems()
    {
        for (int index = 0; index < _items.Count; index++)
        {
            if (TryGetRealizedItemHost(index, out Border host) && host.DataContext is WidgetItem item)
            {
                PrepareItemElement(host, item, loadIcon: false);
            }
        }
    }

    private bool TryGetRealizedItemHost(int itemIndex, out Border host)
    {
        if (itemIndex >= 0 && itemIndex < _items.Count &&
            TryGetRealizedItemHost(_items[itemIndex].RelativeName, out host)) return true;

        host = null!;
        return false;
    }

    private bool TryGetRealizedItemHost(string relativeName, out Border host)
    {
        if (_realizedItemHosts.TryGet(relativeName, out Border candidate) &&
            candidate.DataContext is WidgetItem item &&
            item.RelativeName.Equals(relativeName, StringComparison.OrdinalIgnoreCase) &&
            candidate.Tag is string tag &&
            tag.Equals(relativeName, StringComparison.OrdinalIgnoreCase))
        {
            host = candidate;
            return true;
        }

        if (candidate is not null) _realizedItemHosts.Unregister(candidate);
        if (_itemDragTraceEnabled && _itemReorderSession is not null && _itemDragIdentityWarnings.Add(relativeName))
        {
            AppLogger.Error($"换序跟踪：宿主身份解析失败 identity={relativeName} revision={_itemReorderSession.PreviewRevision}。");
        }
        host = null!;
        return false;
    }

    private void PrepareItemElement(Border host, WidgetItem item, bool loadIcon)
    {
        host.Tag = item.RelativeName;
        SetItemToolTip(host, IsDock || IsDocumentItem(item) || item.Kind == WidgetItemKind.Organizer ? item.Name : item.FullPath);
        if (item.NoteId is Guid noteId)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(host, $"NoteItem-{noteId:N}");
        }
        else if (item.Kind == WidgetItemKind.PortableNote)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(host, $"PortableNoteItem-{item.RelativeName}");
        }
        else if (item.Kind == WidgetItemKind.PortableTodo)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(host, $"PortableTodoItem-{item.RelativeName}");
        }
        else if (item is { Kind: WidgetItemKind.Organizer, OrganizerId: Guid organizerId })
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(host, $"OrganizerItem-{organizerId:N}");
        }
        else
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            host.ClearValue(Microsoft.UI.Xaml.Automation.AutomationProperties.AutomationIdProperty);
        }
        Size viewport = GetItemsViewportSize();
        SizePreparedElement(host, viewport.Width, viewport.Height);

        if (ResolveItemParts(host) is { } parts)
        {
            var (iconContainer, itemContent, fallback, image, organizerPreview, name) = parts;
            bool compactList = IsCompactList;
            double contentScale = ContentScale;
            double compactListScale = _definition.CompactListItemScale * contentScale;
            bool organizerItem = item is { Kind: WidgetItemKind.Organizer, OrganizerId: not null };
            bool regularIcon = !compactList && OrganizerKinds.IsRegular(_definition.PlacementMode);
            double itemScale = regularIcon
                ? OrganizerContentScale.IconItemScale(_definition.ItemScale, _definition.IconContentScale)
                : _definition.ItemScale;
            double itemFit = regularIcon
                ? DisplayPlacementService.CalculateIconItemFit(host.Width, host.Height, itemScale, _contentDisplayFit)
                : contentScale;
            double iconSize = IsDock ? _dockGeometry.IconSize : compactList
                ? CompactListIconSizeDip * compactListScale
                : regularIcon ? 72 * itemScale * itemFit
                : Math.Clamp(72 * itemScale, 18, Math.Max(18, Math.Min(host.Width * .82, host.Height * .68)));
            if (_definition.PlacementMode == OrganizerPlacementMode.Station) iconSize = SnapDip(iconSize);
            iconContainer.Width = iconSize;
            iconContainer.Height = iconSize;
            image.Width = iconSize;
            image.Height = iconSize;
            organizerPreview.Width = iconSize;
            organizerPreview.Height = iconSize;
            organizerPreview.SetCompactVisual(false);
            organizerPreview.EmptyStateIcon.FontSize = Math.Max(10, iconSize * .42);
            fallback.FontSize = iconSize * .58;
            fallback.Glyph = item.Kind switch
            {
                WidgetItemKind.Folder => "\uE8B7",
                WidgetItemKind.Note or WidgetItemKind.PortableNote or WidgetItemKind.PortableTodo => "\uE70F",
                WidgetItemKind.Organizer => "\uE8B7",
                _ => "\uE7C3"
            };
            fallback.Foreground = item.Kind == WidgetItemKind.Folder ? _folderFallbackBrush : _fileFallbackBrush;
            host.CornerRadius = new CornerRadius(IsDock ? 0 : compactList ? 4 * compactListScale : 16 * contentScale);
            host.Padding = IsDock ? new Thickness(0) : compactList
                ? new Thickness(4 * compactListScale, 0, 4 * compactListScale, 0)
                : new Thickness(Math.Max(2, 5 * itemScale) * itemFit);
            itemContent.Orientation = compactList ? Orientation.Horizontal : Orientation.Vertical;
            itemContent.HorizontalAlignment = compactList ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
            itemContent.Spacing = compactList ? 8 * compactListScale : Math.Max(2, 6 * itemScale) * itemFit;
            name.FontSize = compactList
                ? CompactListFontSizeDip * compactListScale
                : Math.Min(Math.Max(8, 13 * itemScale) * itemFit, Math.Max(8 * itemFit, host.Height * .15));
            name.Width = compactList ? Math.Max(24 * contentScale, host.Width - iconSize - 20 * compactListScale) : double.NaN;
            name.MaxWidth = compactList ? name.Width : Math.Max(24 * contentScale, host.Width - 10 * contentScale);
            name.HorizontalAlignment = compactList ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
            name.VerticalAlignment = VerticalAlignment.Center;
            name.TextAlignment = compactList ? TextAlignment.Left : TextAlignment.Center;
            name.Foreground = _organizerTextBrush;
            name.Visibility = IsDock || ReferenceEquals(_fileRenameEdit?.Host, host) ? Visibility.Collapsed : Visibility.Visible;
            bool showOrganizerPreview = organizerItem && !compactList;
            organizerPreview.SetEdgeGlow(_host.State.GlobalSettings.EdgeGlowEnabled, IsDock, showOrganizerPreview);
            organizerPreview.Visibility = showOrganizerPreview ? Visibility.Visible : Visibility.Collapsed;
            image.Visibility = showOrganizerPreview ? Visibility.Collapsed : Visibility.Visible;
            string iconKey = IsDocumentItem(item) || organizerItem ? item.RelativeName : item.FullPath;
            bool itemChanged = !string.Equals(image.Tag as string, iconKey, StringComparison.OrdinalIgnoreCase);
            if (itemChanged)
            {
                _pendingIconLoads.Remove(image);
                image.Tag = iconKey;
                image.ClearValue(Image.SourceProperty);
                fallback.Visibility = Visibility.Collapsed;
            }
            if (showOrganizerPreview)
            {
                if (loadIcon || itemChanged || organizerPreview.RequestToken is null)
                {
                    object requestToken = new();
                    organizerPreview.RequestToken = requestToken;
                    _ = LoadOrganizerPreviewAsync(organizerPreview, item.OrganizerId!.Value, requestToken);
                }
            }
            else if (organizerItem)
            {
                organizerPreview.RequestToken = null;
                image.Source = _host.OrganizerIcon;
            }
            else
            {
                organizerPreview.RequestToken = null;
                if (IsDocumentItem(item)) image.Source = GetDocumentIcon(item);
                else if (itemChanged || (loadIcon && image.Source is null)) _ = LoadIconAsync(image, item.FullPath, fallback, dockPresentation: IsDock);
            }
            bool iconLoadPending = IsIconLoadPending(image, iconKey);
            bool preserveKnownFailure = !loadIcon && !itemChanged && image.Source is null && !showOrganizerPreview;
            if (!preserveKnownFailure)
            {
                fallback.Visibility = OrganizerInteractionMath.ShouldShowItemFallback(
                    image.Source is not null,
                    iconLoadPending,
                    showOrganizerPreview)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
    }

    private void SizePreparedElement(FrameworkElement element, double width, double height)
    {
        (element.Width, element.Height) = GetItemCellSizeDip(width, height);
    }

    private void PrepareReorderedItemIdentity(Border host, WidgetItem item)
    {
        if (item.Kind == WidgetItemKind.Organizer)
        {
            PrepareItemElement(host, item, loadIcon: true);
            return;
        }
        host.Tag = item.RelativeName;
        SetItemToolTip(host, IsDock || IsDocumentItem(item) ? item.Name : item.FullPath);
        if (item.NoteId is Guid noteId)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(host, $"NoteItem-{noteId:N}");
        }
        else if (item.Kind == WidgetItemKind.PortableNote)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(host, $"PortableNoteItem-{item.RelativeName}");
        }
        else if (item.Kind == WidgetItemKind.PortableTodo)
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(host, $"PortableTodoItem-{item.RelativeName}");
        }
        else
        {
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(host, item.Name);
            host.ClearValue(Microsoft.UI.Xaml.Automation.AutomationProperties.AutomationIdProperty);
        }
        if (FindItemPart<FontIcon>(host, "ItemFallbackIcon") is FontIcon fallback)
        {
            fallback.Glyph = item.Kind switch
            {
                WidgetItemKind.Folder => "\uE8B7",
                WidgetItemKind.Note or WidgetItemKind.PortableNote or WidgetItemKind.PortableTodo => "\uE70F",
                _ => "\uE7C3"
            };
            fallback.Foreground = item.Kind == WidgetItemKind.Folder ? _folderFallbackBrush : _fileFallbackBrush;
        }
        if (FindItemPart<Image>(host, "ItemImage") is Image image)
        {
            string iconKey = IsDocumentItem(item) ? item.RelativeName : item.FullPath;
            if (!string.Equals(image.Tag as string, iconKey, StringComparison.OrdinalIgnoreCase))
            {
                _pendingIconLoads.Remove(image);
                image.Tag = iconKey;
                image.ClearValue(Image.SourceProperty);
            }
            if (IsDocumentItem(item)) image.Source = GetDocumentIcon(item);
            else if (FindItemPart<FontIcon>(host, "ItemFallbackIcon") is FontIcon itemFallback)
                _ = LoadIconAsync(image, item.FullPath, itemFallback, dockPresentation: IsDock);
            if (FindItemPart<FontIcon>(host, "ItemFallbackIcon") is FontIcon stateFallback)
            {
                bool iconLoadPending = IsIconLoadPending(image, iconKey);
                stateFallback.Visibility = OrganizerInteractionMath.ShouldShowItemFallback(
                    image.Source is not null,
                    iconLoadPending,
                    organizerPreviewVisible: false)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }
    }

    private static T? FindItemPart<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T match && match.Name == name) return match;
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < children; index++)
        {
            if (VisualTreeHelper.GetChild(root, index) is DependencyObject child &&
                FindItemPart<T>(child, name) is { } descendant) return descendant;
        }
        return null;
    }

    private void SetItemInteractionVisual(Border host, bool pressed)
    {
        host.Background = IsDock || IsCompactList ? _transparentItemBrush : pressed ? _pressedItemBrush : _hoveredItemBrush;
        SetHoverPressed(host, pressed);
        if (IsCompactList) RefreshCompactRowHighlight();
    }

    private void ResetItemInteractionVisual(Border host)
    {
        host.Background = _transparentItemBrush;
        SetHoverPressed(host, pressed: false);
        if (IsCompactList) RefreshCompactRowHighlight();
    }

    private void ResetItemContentTransform(Border host)
    {
        if (_hoverItems.TryGetValue(host, out HoverItemVisual? item)) ResetHoverVisual(host, item);
    }

    private Border CreateIconHost(WidgetItem item, double iconSize, bool showName)
    {
        var iconContainer = new Grid { Width = iconSize, Height = iconSize };
        var fallback = new FontIcon
        {
            Glyph = item.Kind == WidgetItemKind.Folder ? "\uE8B7" : "\uE71B",
            FontFamily = new FontFamily("Segoe Fluent Icons"),
            FontSize = iconSize * .58,
            Foreground = new SolidColorBrush(item.Kind == WidgetItemKind.Folder ? ColorHelper.FromArgb(255, 106, 210, 255) : ColorHelper.FromArgb(255, 194, 177, 255)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        iconContainer.Children.Add(fallback);

        var image = new Image
        {
            Tag = item.FullPath,
            Width = iconSize,
            Height = iconSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        iconContainer.Children.Add(image);
        if (IsDocumentItem(item)) image.Source = GetDocumentIcon(item);
        else _ = LoadIconAsync(image, item.FullPath, fallback);

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = showName ? 6 : 0
        };
        stack.Children.Add(iconContainer);
        if (showName)
        {
            stack.Children.Add(new TextBlock
            {
                Text = item.Name,
                MaxWidth = 132,
                FontFamily = new FontFamily("Segoe UI Variable Text"),
                FontSize = 13,
                Foreground = _organizerTextBrush,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            });
        }

        return new Border { Child = stack };
    }

    private bool IsIconLoadPending(Image image, string path) =>
        _pendingIconLoads.TryGetValue(image, out var request) &&
        request.Path.Equals(path, StringComparison.OrdinalIgnoreCase);

    private async Task LoadIconAsync(
        Image image,
        string path,
        FontIcon? fallback = null,
        bool refresh = false,
        bool dockPresentation = false)
    {
        var request = (Path: path, Token: new object());
        _pendingIconLoads[image] = request;
        if (fallback is not null) fallback.Visibility = Visibility.Collapsed;

        bool IsCurrentRequest() => _pendingIconLoads.TryGetValue(image, out var current) &&
                                   ReferenceEquals(current.Token, request.Token);
        BitmapSource? bitmap = await GetIconThrottledAsync(path, refresh, dockPresentation, IsCurrentRequest);
        if (!IsCurrentRequest()) return;
        _pendingIconLoads.Remove(image);
        if (_closing || !string.Equals(image.Tag as string, path, StringComparison.OrdinalIgnoreCase)) return;

        if (bitmap is not null) image.Source = bitmap;
        if (fallback is not null)
        {
            fallback.Visibility = OrganizerInteractionMath.ShouldShowItemFallback(
                image.Source is not null,
                iconLoadPending: false,
                organizerPreviewVisible: false)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private async Task<BitmapSource?> GetIconThrottledAsync(string path, bool refresh = false, bool dockPresentation = false,
        Func<bool>? isCurrentRequest = null)
    {
        BitmapSource? bitmap = null;
        try { await _iconLoadGate.WaitAsync(_windowLifetime.Token); }
        catch (OperationCanceledException) when (_closing) { return null; }
        try
        {
            if (_closing || isCurrentRequest?.Invoke() == false) return null;
            try
            {
                // Create the XAML image on its owning thread. Shell extraction runs in the background.
                bitmap = dockPresentation
                    ? await _host.IconCache.GetDockIconAsync(path, refresh)
                    : await _host.IconCache.GetIconAsync(path, refresh);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"加载图标失败：{path}", ex);
            }
        }
        finally
        {
            _iconLoadGate.Release();
        }
        return bitmap;
    }

    private Task ExpandAsync(bool scrollToEnd = false) => ExpandTransitionAsync(scrollToEnd);

    private async Task ExpandTransitionAsync(bool scrollToEnd = false, bool forMode = false, CancellationToken modeCancellation = default)
    {
        if (IsDock) { if (_runtimeVisible) ApplyDockLayout(); return; }
        if (_closing || (_changingExpansionMode && !forMode) ||
            (_expanded && !_animating && _transitionProgress >= 1) || _hwnd == IntPtr.Zero ||
            (!_runtimeVisible && !IsContained && _definition.PlacementMode != OrganizerPlacementMode.Station)) return;
        if (_watcher is null && _storage.Exists)
        {
            _watcherRecovery.HealthyChange();
            StartWatcher();
        }
        long requestVersion = ++_transitionRequestVersion;
        _transitionCancellation?.Cancel();
        bool IsCurrent() => IsCurrentTransitionRequest(requestVersion, modeCancellation);
        using AnimationTraceSession? trace = BeginAnimationTrace("expand");
        if (_definition.PlacementMode == OrganizerPlacementMode.Station)
        {
            if (!_stationReady) return;
            try { await (_stationContentTask ??= PrepareStationContentAsync()); }
            catch { _stationContentTask = null; throw; }
            if (!IsCurrent() || !_stationVisible) return;
        }
        await _host.PrepareToExpandAsync(this, IsCurrent);
        if (!IsCurrent() || _definition.PlacementMode == OrganizerPlacementMode.Station && !_stationVisible) return;
        bool contained = IsContained;
        NativeMethods.RECT compactOrigin = contained ? _containedAnchorBounds : _compactBounds;
        WidgetPosition? rememberedPosition = ShouldRememberExpandedPosition()
            ? _definition.ExpandedPosition
            : null;
        bool expandedFallback = false;
        DisplayInfo targetDisplay = rememberedPosition is not null
            ? DisplayPlacementService.ResolveDisplay(rememberedPosition, out expandedFallback)
            : (_definition.PlacementMode == OrganizerPlacementMode.Station
            ? DisplayPlacementService.ResolveDisplay(_definition.Position, out expandedFallback)
            : DisplayPlacementService.ForBounds(compactOrigin));
        if (rememberedPosition is not null) _expandedPositionOnFallbackDisplay = expandedFallback;
        bool backfilledExpandedMonitor = rememberedPosition is not null &&
            DisplayPlacementService.BackfillMonitorIdentity(rememberedPosition, targetDisplay, expandedFallback);
        if (targetDisplay.Scale <= 0)
        {
            targetDisplay = targetDisplay with
            {
                Scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d)
            };
        }
        if (!expandedFallback && (NormalizeVisualScales(targetDisplay) || backfilledExpandedMonitor))
        {
            UpdateRealizedItems();
            RenderCompactPreview();
            await SaveStateAsync();
        }

        if (!IsCurrent()) return;
        bool continuingPath = UseCustomAnimations && _collapseTransitionGeometry is not null && _transitionProgress > 0 && _transitionProgress < 1;
        CancellationTokenSource transition = StartTransition(modeCancellation);
        _expanded = true;
        _animating = true;
        try
        {
            RefreshPerformanceSettings();
            if (_definition.PlacementMode != OrganizerPlacementMode.Station && !contained) _desktopLayer?.SetExpanded(true);

            NativeMethods.RECT currentBounds = compactOrigin;
            if (_definition.PlacementMode != OrganizerPlacementMode.Station && !contained &&
                !TryGetLogicalWindowRect(out currentBounds))
            {
                currentBounds = compactOrigin;
            }
            if (_definition.PlacementMode != OrganizerPlacementMode.Station && !contained &&
                RectsEqual(currentBounds, _compactBounds)) _compactBounds = currentBounds;
            NativeMethods.RECT expandedBounds = CalculateExpandedBounds(compactOrigin, targetDisplay);
            if (rememberedPosition is not null)
            {
                // Restore remembered expanded positions against the full work area (0-DIP edge),
                // matching CommitWidgetDrag instead of pushing edge-placed windows 24 DIP inward.
                expandedBounds = DisplayPlacementService.RestoreToDisplay(
                    rememberedPosition,
                    targetDisplay,
                    expandedBounds.Width,
                    expandedBounds.Height);
            }

            if (continuingPath) expandedBounds = _collapseTransitionGeometry!.ExpandedBounds;
            double initialProgress = Math.Clamp(_transitionProgress, 0, 1);
            bool reducedMotion = !UseCustomAnimations;
            if (!reducedMotion && _definition.PlacementMode != OrganizerPlacementMode.Station && !contained)
            {
                if (!continuingPath)
                {
                    PrepareTransitionAnchor(expandedBounds, compactOrigin, handoffAtCompactOrigin: true);
                    _collapseTransitionGeometry = CreateCollapseTransitionGeometry(expandedBounds, compactOrigin);
                }
            }
            else
            {
                PrepareTransitionAnchor(expandedBounds, compactOrigin);
                _collapseTransitionGeometry = null;
            }
            trace?.Advance(AnimationTraceStage.Layout);
            ExpandedView.Visibility = Visibility.Visible;
            CompactView.Visibility = _definition.PlacementMode == OrganizerPlacementMode.Station || contained
                ? Visibility.Collapsed
                : Visibility.Visible;
            ApplyTransitionFrame(initialProgress, reducedMotion);
            if (_definition.PlacementMode == OrganizerPlacementMode.Station || contained)
            {
                _desktopLayer?.SetExpanded(true, stayTopmost: true);
            }
            NativeMethods.RECT animationBounds = expandedBounds;
            if (!reducedMotion && _collapseTransitionGeometry is { } path)
            {
                var position = new TransitionPositionPath(path.ExpandedBounds.Left, path.ExpandedBounds.Top,
                    path.EndExpandedLeft, path.EndExpandedTop).PositionAt(initialProgress);
                animationBounds = new NativeMethods.RECT
                {
                    Left = (int)Math.Round(position.X), Top = (int)Math.Round(position.Y),
                    Right = (int)Math.Round(position.X) + expandedBounds.Width,
                    Bottom = (int)Math.Round(position.Y) + expandedBounds.Height
                };
                _lastTransitionWindowLeft = animationBounds.Left;
                _lastTransitionWindowTop = animationBounds.Top;
            }
            ApplyBounds(animationBounds, show: _runtimeVisible || contained || _stationVisible);
            ConfigureItemsLayout();
            await WaitForNextRenderAsync(transition.Token);
            if (!IsCurrent() || transition.IsCancellationRequested) return;
            UpdateSurfaceClips();
            ApplyTransitionFrame(initialProgress, reducedMotion);
            trace?.Advance(AnimationTraceStage.Animation);
            await RunVisualTransitionAsync(1, transition.Token);
        }
        catch (OperationCanceledException)
        {
            if (trace is not null) trace.Outcome = "cancelled";
            return;
        }
        catch
        {
            if (!IsCurrent()) return;
            if (trace is not null) trace.Outcome = "failed";
            RecoverFailedTransition(transition);
            throw;
        }
        finally
        {
            trace?.Advance(AnimationTraceStage.Handoff);
            if (IsCurrent() && _transitionCancellation == transition && !transition.IsCancellationRequested)
            {
                _animating = false;
                _host.NotifyDockOpenStateChanged();
                CompactView.Visibility = Visibility.Collapsed;
                CompactView.Opacity = 1;
                CompactView.Translation = Vector3.Zero;
                ExpandedView.Opacity = 1;
                GetExpandedCompositionVisual().Scale = Vector3.One;
                ClearStationTransitionVisuals();
                if ((IsPermanentlyExpanded || ShouldRememberExpandedPosition()) && rememberedPosition is not null &&
                    TryGetLogicalWindowRect(out NativeMethods.RECT restoredWindow))
                {
                    // Allow the title band outside the work area when the visible panel is aligned to its edge.
                    ApplyBounds(DisplayPlacementService.RestoreToDisplay(rememberedPosition, targetDisplay,
                        restoredWindow.Width, restoredWindow.Height,
                        CalculateExpandedAlignmentInsets(targetDisplay.Scale)), show: _runtimeVisible);
                }
                ApplyOutsideClickSetting();
                if (scrollToEnd) ScrollToEnd(animated: false);
                if (_definition.PlacementMode != OrganizerPlacementMode.Station)
                    WindowRoot.Focus(FocusState.Programmatic);
                UpdateCanvasResizeEdgeWindows(show: true);
                _host.RaiseActiveCompactOrganizerDrags(this);
                QueueFlushPendingDisplayTopologyRefresh();
                if (trace is not null) trace.Outcome = "completed";
            }
        }
    }

    private Task CollapseAsync() => _fileRenameEdit is not null || _organizerTitleEdit.IsBusy || ReceivingDrop ? Task.CompletedTask : CollapseTransitionAsync();

    private async Task CollapseTransitionAsync(bool forMode = false, CancellationToken modeCancellation = default)
    {
        if (StaysExpanded || _changingExpansionMode && !forMode || !_runtimeVisible && _pendingExpansionModeApply) return;
        if (_closing || (!_expanded && !_animating && _transitionProgress <= 0) || _hwnd == IntPtr.Zero || _shellDragActive) return;
        _compactClicks.Reset();
        if (_watcher is null && _storage.Exists)
        {
            _watcherRecovery.HealthyChange();
            StartWatcher();
        }
        long requestVersion = ++_transitionRequestVersion;
        _transitionCancellation?.Cancel();
        bool IsCurrent() => IsCurrentTransitionRequest(requestVersion, modeCancellation);
        using AnimationTraceSession? trace = BeginAnimationTrace("collapse");
        await _host.CollapseContainedChildrenAsync(_definition.Id, IsCurrent);
        if (!IsCurrent() || StaysExpanded || _changingExpansionMode && !forMode || !_runtimeVisible && _pendingExpansionModeApply) return;
        _outsideClickHook?.Stop();
        if (_itemReorderSession is not null) CancelItemReorder();
        ShutdownItemDragBoundaryHook();

        bool contained = IsContained;
        NativeMethods.RECT compactTarget = contained ? _containedAnchorBounds : _compactBounds;
        bool continuingPath = UseCustomAnimations && _collapseTransitionGeometry is not null && _transitionProgress > 0 && _transitionProgress < 1;
        CancellationTokenSource transition = StartTransition(modeCancellation);
        _expanded = false;
        _animating = true;
        try
        {
            RefreshPerformanceSettings();
            UpdateCanvasResizeEdgeWindows(show: false);
            _externalHoverTimer.Stop();
            if (!TryGetLogicalWindowRect(out NativeMethods.RECT expandedBounds)) expandedBounds = CalculateExpandedBounds(compactTarget);
            if (!continuingPath)
            {
                PrepareTransitionAnchor(expandedBounds, compactTarget, handoffAtCompactOrigin: true);
                _collapseTransitionGeometry = _definition.PlacementMode == OrganizerPlacementMode.Station
                    ? null
                    : CreateCollapseTransitionGeometry(expandedBounds, compactTarget);
            }
            _lastTransitionWindowLeft = expandedBounds.Left;
            _lastTransitionWindowTop = expandedBounds.Top;
            RenderCompactPreview();
            CompactView.Visibility = _definition.PlacementMode == OrganizerPlacementMode.Station || contained
                ? Visibility.Collapsed
                : Visibility.Visible;

            trace?.Advance(AnimationTraceStage.Animation);
            await RunVisualTransitionAsync(0, transition.Token);
        }
        catch (OperationCanceledException)
        {
            if (trace is not null) trace.Outcome = "cancelled";
            return;
        }
        catch
        {
            if (!IsCurrent()) return;
            if (trace is not null) trace.Outcome = "failed";
            RecoverFailedTransition(transition);
            throw;
        }
        finally
        {
            trace?.Advance(AnimationTraceStage.Handoff);
            if (IsCurrent() && _transitionCancellation == transition && !transition.IsCancellationRequested)
            {
                _animating = false;
                _host.NotifyDockOpenStateChanged();
                CompactView.Opacity = 1;
                if (_definition.PlacementMode == OrganizerPlacementMode.Station)
                {
                    ExpandedView.Visibility = Visibility.Collapsed;
                    ExpandedView.Opacity = 0;
                    GetExpandedCompositionVisual().Scale = Vector3.One;
                    ClearStationTransitionVisuals();
                }
                else if (contained)
                {
                    CompactView.Translation = Vector3.Zero;
                    CompactView.Visibility = Visibility.Collapsed;
                    ExpandedView.Visibility = Visibility.Collapsed;
                    ExpandedView.Opacity = 0;
                    GetExpandedCompositionVisual().Scale = Vector3.One;
                    _appWindow?.Hide();
                }
                else
                {
                    CommitCompactHandoff(compactTarget);
                }
                _collapseTransitionGeometry = null;
                if (_definition.PlacementMode == OrganizerPlacementMode.Station || contained) _appWindow?.Hide();
                _desktopLayer?.SetExpanded(false, showWindow: false);
                RefreshPerformanceSettings();
                _host.NotifyCollapsed(this);
                QueueFlushPendingDisplayTopologyRefresh();
                if (trace is not null) trace.Outcome = "completed";
            }
        }
    }

    private void RecoverFailedTransition(CancellationTokenSource transition)
    {
        if (_closing || !ReferenceEquals(_transitionCancellation, transition)) return;
        // Clear logical locks before any native/XAML cleanup, which can itself fail or reenter.
        _transitionCancellation = null;
        transition.Cancel();
        transition.Dispose();
        _animating = false;
        _host.NotifyDockOpenStateChanged();
        _expanded = false;
        _transitionProgress = 0;
        _transitionVelocity = 0;
        _collapseTransitionGeometry = null;
        _outsideClickHook?.Stop();
        UpdateCanvasResizeEdgeWindows(show: false);
        ExpandedView.Visibility = Visibility.Collapsed;
        bool hidden = IsContained || _definition.PlacementMode == OrganizerPlacementMode.Station;
        CompactView.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        if (hidden) _appWindow?.Hide();
        else ApplyBounds(_compactBounds, show: _runtimeVisible, preserveZOrder: true);
        _desktopLayer?.SetExpanded(false, showWindow: false);
        RefreshPerformanceSettings();
        _host.NotifyCollapsed(this);
        QueueFlushPendingDisplayTopologyRefresh();
    }

    private void CommitCompactHandoff(NativeMethods.RECT compactTarget)
    {
        Visual expandedVisual = GetExpandedCompositionVisual();
        _compactBounds = compactTarget;
        ApplyBounds(compactTarget, show: true, preserveZOrder: true);
        CompactView.Translation = Vector3.Zero;
        CompactView.Opacity = 1;
        ExpandedView.Visibility = Visibility.Collapsed;
        ExpandedView.Opacity = 0;
        expandedVisual.Scale = Vector3.One;
        _animationTrace?.Metrics.RecordWork(AnimationTraceWork.UpdateLayout);
        WindowRoot.UpdateLayout();
        UpdateSurfaceClips();
    }

    private CancellationTokenSource StartTransition(CancellationToken modeCancellation = default)
    {
        ResetHoverWave();
        _transitionCancellation?.Cancel();
        _transitionCancellation?.Dispose();
        _transitionCancellation = CancellationTokenSource.CreateLinkedTokenSource(modeCancellation, _windowLifetime.Token);
        return _transitionCancellation;
    }

    private async Task RunVisualTransitionAsync(double target, CancellationToken cancellationToken)
    {
        bool reducedMotion = !UseCustomAnimations;
        long previous = Stopwatch.GetTimestamp();
        using IDisposable clockBoost = NativeMethods.AcquireCompositorClockBoost();
        await RunTransitionFramesAsync(target, reducedMotion, previous, cancellationToken);
        if (target == 0 && _definition.PlacementMode != OrganizerPlacementMode.Station)
            await WaitForNextRenderedAsync(cancellationToken);
        else
            await WaitForNextRenderAsync(cancellationToken);
    }

    private void ApplyTransitionFrame(double progress, bool reducedMotion)
    {
        _animationTrace?.Metrics.RecordWork(AnimationTraceWork.VisualFrame);
        if (_definition.PlacementMode == OrganizerPlacementMode.Station)
        {
            ApplyStationTransitionFrame(progress, reducedMotion);
            return;
        }

        if (_stationTransitionClipActive) ClearStationTransitionVisuals();
        Visual expandedVisual = GetExpandedCompositionVisual();
        expandedVisual.CenterPoint = new Vector3(_transitionAnchorDip, 0);
        CompactView.Translation = _transitionCompactTranslation;
        expandedVisual.Scale = reducedMotion
            ? Vector3.One
            : new Vector3(
                _transitionStartScale.X + (1 - _transitionStartScale.X) * (float)progress,
                _transitionStartScale.Y + (1 - _transitionStartScale.Y) * (float)progress,
                1);
        ExpandedView.Opacity = Math.Clamp((progress - .02) / .82, 0, 1);
        CompactView.Opacity = 1 - Math.Clamp(progress / .34, 0, 1);
        UpdateExpandedClipRadius(progress);
        ApplyCollapseWindowPosition(progress, reducedMotion);
    }

    private void ApplyStationTransitionFrame(double progress, bool reducedMotion)
    {
        double width = Math.Max(1, ExpandedView.ActualWidth);
        double height = Math.Max(1, ExpandedView.ActualHeight);
        double scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d);
        StationTransitionFrame frame = StationTransitionMath.GetFrame(
            _definition.DockEdge,
            width,
            height,
            progress,
            1 / scale,
            reducedMotion);

        Visual expandedVisual = GetExpandedCompositionVisual();
        _stationTransitionClip ??= expandedVisual.Compositor.CreateRectangleClip();
        _stationTransitionClip.Left = (float)frame.ClipLeft;
        _stationTransitionClip.Top = (float)frame.ClipTop;
        _stationTransitionClip.Right = (float)frame.ClipRight;
        _stationTransitionClip.Bottom = (float)frame.ClipBottom;
        if (!_stationTransitionClipActive)
        {
            expandedVisual.Scale = Vector3.One;
            expandedVisual.Clip = _stationTransitionClip;
            CompactView.Opacity = 0;
            CompactView.Translation = Vector3.Zero;
            _stationTransitionClipActive = true;
        }

        ExpandedContentLayer.Translation = new Vector3((float)frame.TranslationX, (float)frame.TranslationY, 0);
        ExpandedView.Opacity = frame.Opacity;
        UpdateExpandedClipRadius(1);
    }

    private void ClearStationTransitionVisuals()
    {
        Visual expandedVisual = GetExpandedCompositionVisual();
        if (_stationTransitionClip is not null && expandedVisual.Clip == _stationTransitionClip)
            expandedVisual.Clip = null;
        _stationTransitionClipActive = false;
        expandedVisual.Scale = Vector3.One;
        ExpandedContentLayer.Translation = Vector3.Zero;
    }

    private async Task LoadOrganizerPreviewAsync(OrganizerPreviewControl preview, Guid organizerId, object requestToken)
    {
        WidgetItem[] items = _host.GetOrganizerPreviewItems(organizerId).Take(CompactPreviewItemCount).ToArray();
        for (int index = 0; index < CompactPreviewItemCount; index++)
        {
            Image image = preview.Images[index];
            _pendingIconLoads.Remove(image);
            image.Tag = null;
            image.Source = null;
        }
        ApplyOrganizerPreviewLayout(preview, items.Length);
        List<Task>? loadTasks = null;
        for (int index = 0; index < items.Length; index++)
        {
            Image image = preview.Images[index];
            WidgetItem item = items[index];
            string iconKey = IsDocumentItem(item) ? item.RelativeName : item.FullPath;
            image.Tag = iconKey;
            if (item.Kind == WidgetItemKind.Organizer) image.Source = _host.OrganizerIcon;
            else if (IsDocumentItem(item)) image.Source = GetDocumentIcon(item);
            else (loadTasks ??= []).Add(LoadIconAsync(image, item.FullPath));
        }
        if (loadTasks is { Count: > 0 }) await Task.WhenAll(loadTasks);
    }

    private static void ApplyOrganizerPreviewLayout(OrganizerPreviewControl preview, int itemCount)
    {
        Image[] images = preview.Images.ToArray();
        double itemMargin = preview.IsCompactVisual ? .5 : 2;
        int visibleCount = Math.Clamp(itemCount, 0, images.Length);
        for (int index = 0; index < images.Length; index++)
        {
            Image image = images[index];
            Grid.SetRow(image, index / 2);
            Grid.SetColumn(image, index % 2);
            Grid.SetRowSpan(image, 1);
            Grid.SetColumnSpan(image, 1);
            image.Margin = new Thickness(itemMargin);
            image.HorizontalAlignment = HorizontalAlignment.Stretch;
            image.VerticalAlignment = VerticalAlignment.Stretch;
            image.Visibility = index < visibleCount ? Visibility.Visible : Visibility.Collapsed;
        }

        preview.EmptyStateIcon.Visibility = visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;

        switch (visibleCount)
        {
            case 1:
                Grid.SetRowSpan(images[0], 2);
                Grid.SetColumnSpan(images[0], 2);
                images[0].Margin = new Thickness(preview.IsCompactVisual ? 1 : 5);
                break;
            case 2:
                Grid.SetRowSpan(images[0], 2);
                Grid.SetRowSpan(images[1], 2);
                break;
            case 3:
                Grid.SetColumnSpan(images[2], 2);
                break;
        }
    }

    private static double MoveTowards(double current, double target, double maximumDelta) =>
        Math.Abs(target - current) <= maximumDelta ? target : current + Math.Sign(target - current) * maximumDelta;

    private void PrepareTransitionAnchor(
        NativeMethods.RECT expandedBounds,
        NativeMethods.RECT compactTarget,
        bool handoffAtCompactOrigin = false)
    {
        DisplayInfo display = DisplayPlacementService.ForBounds(expandedBounds) with
        {
            Scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d)
        };
        if (_definition.PlacementMode == OrganizerPlacementMode.Station)
        {
            _transitionStartScale = Vector2.One;
            int anchorX = compactTarget.Left + compactTarget.Width / 2;
            int anchorY = compactTarget.Top + compactTarget.Height / 2;
            _transitionAnchorDip = new Vector2(
                (float)((anchorX - expandedBounds.Left) / display.Scale),
                (float)((anchorY - expandedBounds.Top) / display.Scale));
            _transitionCompactTranslation = Vector3.Zero;
            return;
        }
        double compactViewWidth = Math.Max(1, GetCompactWidthDip());
        double compactViewHeight = Math.Max(1, GetCompactHeightDip());
        double thumbnailSizeDip = Math.Max(1, 39 * _appliedCompactScale);
        var thumbnailCenterInCompact = new Point(compactViewWidth / 2, thumbnailSizeDip / 2);

        double thumbnailOffsetX = thumbnailCenterInCompact.X - compactViewWidth / 2;
        double thumbnailOffsetY = thumbnailCenterInCompact.Y - compactViewHeight / 2;
        int compactCenterX = compactTarget.Left + DipToPx(
            compactViewWidth / 2 + thumbnailOffsetX,
            display.Scale);
        int compactCenterY = compactTarget.Top + DipToPx(
            compactViewHeight / 2 + thumbnailOffsetY,
            display.Scale);
        double expandedWidthDip = expandedBounds.Width / display.Scale;
        double expandedHeightDip = expandedBounds.Height / display.Scale;
        _transitionStartScale = new Vector2(
            (float)Math.Clamp(thumbnailSizeDip / expandedWidthDip, .025, 1),
            (float)Math.Clamp(thumbnailSizeDip / expandedHeightDip, .025, 1));
        _transitionAnchorDip = handoffAtCompactOrigin
            ? new Vector2((float)thumbnailCenterInCompact.X, (float)thumbnailCenterInCompact.Y)
            : new Vector2(
                (float)((compactCenterX - expandedBounds.Left) / display.Scale),
                (float)((compactCenterY - expandedBounds.Top) / display.Scale));
        double compactCenterInExpandedX = expandedWidthDip / 2 + thumbnailOffsetX;
        double compactCenterInExpandedY = expandedHeightDip / 2 + thumbnailOffsetY;
        _transitionCompactTranslation = handoffAtCompactOrigin
            ? new Vector3(
                (float)(thumbnailCenterInCompact.X - compactCenterInExpandedX),
                (float)(thumbnailCenterInCompact.Y - compactCenterInExpandedY),
                0)
            : new Vector3(
                _transitionAnchorDip.X - (float)compactCenterInExpandedX,
                _transitionAnchorDip.Y - (float)compactCenterInExpandedY,
                0);
    }

    private CollapseTransitionGeometry CreateCollapseTransitionGeometry(
        NativeMethods.RECT expandedBounds,
        NativeMethods.RECT compactTarget)
    {
        return new CollapseTransitionGeometry(
            expandedBounds,
            compactTarget,
            compactTarget.Left,
            compactTarget.Top);
    }

    private void ApplyCollapseWindowPosition(double progress, bool reducedMotion)
    {
        if (reducedMotion || _collapseTransitionGeometry is not { } geometry) return;
        var position = new TransitionPositionPath(geometry.ExpandedBounds.Left, geometry.ExpandedBounds.Top,
            geometry.EndExpandedLeft, geometry.EndExpandedTop).PositionAt(progress);
        int left = (int)Math.Round(position.X);
        int top = (int)Math.Round(position.Y);
        if (left == _lastTransitionWindowLeft && top == _lastTransitionWindowTop) return;
        _lastTransitionWindowLeft = left;
        _lastTransitionWindowTop = top;
        _animationTrace?.Metrics.RecordWork(AnimationTraceWork.CollapseMove);
        _ = NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            left,
            top,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
    }

    private async Task WaitForNextRenderAsync(CancellationToken cancellationToken)
    {
        AnimationTraceSession? trace = _animationTrace;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _windowLifetime.Token);
        EventHandler<object>? handler = null;
        bool completed = await UiEventAwaiter.WaitAsync(
            complete =>
            {
                handler = (_, _) => { trace?.Metrics.RecordRendering(Stopwatch.GetTimestamp()); complete(); };
                CompositionTarget.Rendering += handler;
            },
            _ => { if (handler is not null) CompositionTarget.Rendering -= handler; },
            TimeSpan.FromMilliseconds(100), linked.Token);
        trace?.Metrics.RecordWait(rendered: false, completed);
    }

    private async Task WaitForNextRenderedAsync(CancellationToken cancellationToken)
    {
        AnimationTraceSession? trace = _animationTrace;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _windowLifetime.Token);
        EventHandler<RenderedEventArgs>? handler = null;
        bool completed = await UiEventAwaiter.WaitAsync(
            complete => { handler = (_, _) => complete(); CompositionTarget.Rendered += handler; },
            _ => { if (handler is not null) CompositionTarget.Rendered -= handler; },
            TimeSpan.FromMilliseconds(100), linked.Token);
        trace?.Metrics.RecordWait(rendered: true, completed);
    }

    private NativeMethods.RECT CalculateExpandedBounds(NativeMethods.RECT compact, DisplayInfo? targetDisplay = null)
    {
        DisplayInfo display = targetDisplay ?? (_definition.PlacementMode == OrganizerPlacementMode.Station
            ? DisplayPlacementService.ResolveDisplay(_definition.Position, out _)
            : DisplayPlacementService.ForBounds(compact));
        if (display.Scale <= 0)
        {
            display = display with { Scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d) };
        }
        if (_definition.PlacementMode == OrganizerPlacementMode.Station)
        {
            return DisplayPlacementService.CalculateStationBounds(
                display,
                _definition.DockEdge,
                _definition.Layout,
                _definition.CanvasScale,
                _definition.ItemScale,
                _definition.Position,
                _definition.ManualCanvasBaseWidthDip,
                _definition.ManualCanvasBaseHeightDip);
        }
        if (_host.UsesUnifiedExpanded(_definition))
            display = DisplayPlacementService.ResolveDisplay(display.MonitorId, display.Device, out _);
        double? baseWidth = IsCompactList ? _definition.CompactListCanvasWidthDip : _definition.ManualCanvasBaseWidthDip;
        double? baseHeight = IsCompactList ? _definition.CompactListCanvasHeightDip : _definition.ManualCanvasBaseHeightDip;
        double canvas = IsCompactList ? 1 : _definition.CanvasScale;
        NativeMethods.RECT result = DisplayPlacementService.CalculateExpandedBounds(
            compact, display, _definition.Layout, canvas, baseWidth, baseHeight);
        _contentDisplayFit = !_host.UsesUnifiedExpanded(_definition) && baseWidth is double w && baseHeight is double h
            ? OrganizerContentScale.DisplayFit(w * canvas, h * canvas,
                result.Width / display.Scale, (result.Height - GetExpandedTitleBandPx(display.Scale)) / display.Scale)
            : 1;
        ApplyExpandedContentInset();
        return result;
    }

    private bool ShouldRememberExpandedPosition() =>
        OrganizerInteractionMath.ShouldRememberExpandedPosition(
            _host.State.GlobalSettings.RememberExpandedOrganizerPosition,
            _definition.PlacementMode,
            IsPermanentlyExpanded);

    private void CaptureExpandedPosition(bool userInitiated = false)
    {
        if (IsDock) { CaptureDockCenter(); return; }
        if (!userInitiated && _expandedPositionOnFallbackDisplay) return;
        if (ShouldRememberExpandedPosition() && TryGetLogicalWindowRect(out NativeMethods.RECT bounds))
        {
            if (userInitiated) _expandedPositionOnFallbackDisplay = false;
            _definition.ExpandedPosition = DisplayPlacementService.Capture(bounds, _hwnd);
        }
    }

    private void CompactTile_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _externalHoverTimer.Stop();
        _hoverExpandScrollToEnd = false;
        if (_expanded || _animating || e.Pointer.PointerDeviceType == PointerDeviceType.Touch && !e.GetCurrentPoint(CompactTile).Properties.IsLeftButtonPressed)
        {
            return;
        }
        PointerPoint point = e.GetCurrentPoint(CompactTile);
        if (!point.Properties.IsLeftButtonPressed)
        {
            return;
        }

        BeginWidgetPress(CompactTile, e, point.Position, expanded: false);
    }

    private void ExpandedView_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (CommitFileRenameOnOutsidePress(e)) return;
        if (CommitTitleOnOutsidePress(e)) return;
        if (e.Handled) return; // Hover proxies have already established the logical item press.
        if (_organizerTitleEdit.IsBusy || _itemReorderProbeRunning || !_expanded || _animating) return;
        PointerPoint point = e.GetCurrentPoint(ExpandedView);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (TryHandleCanvasResizePress(e)) return;
        if (IsExpandedDragBlocked(e.OriginalSource as DependencyObject)) return;
        _compactClicks.Reset();

        // The hover visual can extend outside its unscaled XAML item host.
        if (IsDock && DockItemAtPoint(point.Position) is { } dockItem)
        {
            Item_PointerPressed(dockItem, e);
            e.Handled = true;
            return;
        }

        BeginWidgetPress(ExpandedView, e, point.Position, expanded: true);
        _pressedOrganizerTitle = _pressActive && !IsDock && !_definition.HideName &&
            ReferenceEquals(e.OriginalSource, ExpandedNameText);
    }

    private bool TryBeginCanvasResize(CanvasResizeEdge requestedEdge = CanvasResizeEdge.None, NativeMethods.POINT? pressCursor = null)
    {
        if (_organizerTitleEdit.IsBusy || _closing || _host.IsExitInProgress || _widgetGesture.IsCompleting || _resizeGesture.IsCompleting ||
            _shellDropFinalizing || _itemReorderProbeRunning) return false;
        NativeMethods.POINT cursor;
        if (IsDock || _definition.PlacementMode == OrganizerPlacementMode.Station || !_expanded || _animating ||
            _canvasResize is not null || _shellDragActive || _itemReorderSession is not null ||
            !TryGetLogicalWindowRect(out NativeMethods.RECT bounds)) return false;
        if (pressCursor is { } suppliedCursor) cursor = suppliedCursor;
        else if (!NativeMethods.GetCursorPos(out cursor)) return false;
        CanvasResizeEdge edge = requestedEdge == CanvasResizeEdge.None
            ? GetCanvasResizeEdge(cursor)
            : requestedEdge;
        if (edge == CanvasResizeEdge.None) return false;
        if (!_resizeGesture.TryStart()) return false;

        CommitUnifiedWheelEdit();
        _host.BeginUnifiedExpandedEdit(_definition);

        DisplayInfo display = DisplayPlacementService.ForBounds(bounds) with
        {
            Scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d)
        };
        bool compactList = IsCompactList;
        double startScale = 1;
        int titleHeightPx = GetExpandedTitleBandPx(display.Scale);
        int panelHeightPx = Math.Max(1, bounds.Height - titleHeightPx);
        WindowAlignmentInsets? alignmentInsets = OrganizerInteractionMath.ShouldUseWindowAlignment(
                _host.State.GlobalSettings.WindowAlignmentEnabled, true, _definition.PlacementMode, false, IsPermanentlyExpanded) &&
            TryGetWindowAlignmentFrame(out NativeMethods.RECT alignmentFrame) &&
            WindowAlignmentInsets.TryFrom(bounds, alignmentFrame, out WindowAlignmentInsets validResizeInsets)
                ? validResizeInsets : null;
        NativeMethods.RECT work = alignmentInsets is WindowAlignmentInsets insets
            ? insets.ToWindow(display.Work)
            : DisplayPlacementService.GetExpandedWorkArea(display);
        double baseWidth = bounds.Width / display.Scale;
        double baseHeight = panelHeightPx / display.Scale;
        var minimumSize = compactList
            ? (OrganizerLimits.MinimumCompactListCanvasWidthDip, OrganizerLimits.MinimumCompactListCanvasHeightDip)
            : DisplayPlacementService.CalculateMinimumExpandedSizeDip(_definition.Layout, .5);
        int centerX = bounds.Left + bounds.Width / 2;
        int centerY = bounds.Top + titleHeightPx + panelHeightPx / 2;
        double maximumWidth = Math.Max(1, 2d * Math.Min(centerX - work.Left, work.Right - centerX)) / display.Scale;
        double maximumHeight = Math.Max(1, 2d * Math.Min(centerY - work.Top - titleHeightPx, work.Bottom - centerY)) / display.Scale;
        (double minimumScale, double maximumScale) = OrganizerContentScale.FactorRange(
            baseWidth, baseHeight, minimumSize.Item1, minimumSize.Item2, maximumWidth, maximumHeight,
            ContentScale, compactList ? _definition.CompactListItemScale : _definition.ItemScale);

        _ = NativeMethods.SetCapture(_hwnd);
        _canvasResizeCaptured = NativeMethods.GetCapture() == _hwnd;
        _dragCurrentBounds = bounds;
        _hasPendingCanvasResizeCursor = false;
        _lastCanvasResizeCursor = cursor;
        _hasLastCanvasResizeCursor = true;
        if (_host.UsesUnifiedExpanded(_definition))
            _unifiedResizeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ClearWindowAlignment();
        _canvasResize = new(
            edge,
            cursor,
            bounds,
            compactList,
            startScale,
            ContentScale,
            baseWidth,
            baseHeight,
            minimumScale,
            maximumScale,
            display.Scale,
            work,
            alignmentInsets,
            display);
        StartCanvasResizeRendering();
        ResetHoverWave();
        SetCanvasResizeCursor(edge);
        if (CanvasResizeTracker.ShouldApplyLiveCursorAfterStart(
                _canvasResizeProbeRunning,
                NativeMethods.GetCursorPos(out NativeMethods.POINT liveCursor),
                cursor.X,
                cursor.Y,
                liveCursor.X,
                liveCursor.Y))
        {
            QueueCanvasResize(liveCursor);
        }
        return true;
    }

    private void AttachCanvasResizeWindowProc(IntPtr window)
    {
        IntPtr resizeWindowProc = Marshal.GetFunctionPointerForDelegate(_canvasResizeWindowProc);
        if (NativeMethods.GetWindowLongPtr(window, NativeMethods.GWLP_WNDPROC) == resizeWindowProc) return;
        IntPtr previous = NativeMethods.SetWindowLongPtr(
            window,
            NativeMethods.GWLP_WNDPROC,
            resizeWindowProc);
        if (previous != IntPtr.Zero) _canvasResizeOriginalWindowProcs[window] = previous;
    }

    private void UpdateCanvasResizeEdgeWindows(bool show)
    {
        if (_hwnd == IntPtr.Zero || !NativeMethods.IsWindow(_hwnd)) return;
        CanvasResizeFrame frame = default;
        if (!show || _closing || !_expanded || _animating || IsDock ||
            _definition.PlacementMode == OrganizerPlacementMode.Station ||
            !TryGetCanvasResizeFrame(out frame, out _))
        {
            _canvasResizeAppliedFrame = null;
            foreach (IntPtr edgeWindow in _canvasResizeEdgeWindows)
            {
                _ = NativeMethods.SetWindowPos(
                    edgeWindow,
                    IntPtr.Zero,
                    0,
                    0,
                    0,
                    0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_HIDEWINDOW);
            }
            return;
        }
        if (_canvasResizeEdgeWindows.Count == 0)
        {
            for (int index = 0; index < 4; index++)
            {
                IntPtr edgeWindow = NativeMethods.CreateWindowEx(
                    NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_NOACTIVATE,
                    "STATIC",
                    null,
                    NativeMethods.WS_CHILD | NativeMethods.WS_VISIBLE,
                    0,
                    0,
                    1,
                    1,
                    _hwnd,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero);
                if (edgeWindow == IntPtr.Zero) continue;
                _ = NativeMethods.SetLayeredWindowAttributes(edgeWindow, 0, 1, NativeMethods.LWA_ALPHA);
                AttachCanvasResizeWindowProc(edgeWindow);
                _canvasResizeEdgeWindows.Add(edgeWindow);
            }
        }

        if (_canvasResizeEdgeWindows.Count != 4) return;
        var rectangles = CanvasResizeHitZones.EdgeRectangles(frame);
        for (int index = 0; index < rectangles.Length; index++)
        {
            var rectangle = rectangles[index];
            _ = NativeMethods.SetWindowPos(
                _canvasResizeEdgeWindows[index],
                NativeMethods.HWND_TOP,
                rectangle.X,
                rectangle.Y,
                rectangle.Width,
                rectangle.Height,
                NativeMethods.SWP_NOACTIVATE | (rectangle.Width > 0 && rectangle.Height > 0
                    ? NativeMethods.SWP_SHOWWINDOW : NativeMethods.SWP_HIDEWINDOW));
        }
        _canvasResizeAppliedFrame = frame;
    }

    private void RestoreCanvasResizeWindowProc(IntPtr window)
    {
        if (!_canvasResizeOriginalWindowProcs.Remove(window, out IntPtr previous) || !NativeMethods.IsWindow(window)) return;
        IntPtr current = NativeMethods.GetWindowLongPtr(window, NativeMethods.GWLP_WNDPROC);
        if (current == Marshal.GetFunctionPointerForDelegate(_canvasResizeWindowProc))
            _ = NativeMethods.SetWindowLongPtr(window, NativeMethods.GWLP_WNDPROC, previous);
    }

    private void BeginWidgetPress(UIElement captureTarget, PointerRoutedEventArgs e, Point point, bool expanded)
    {
        if (_organizerTitleEdit.IsBusy || _closing || _pressActive || _resizeGesture.IsCompleting || !_widgetGesture.TryStart()) return;
        _pressedPointerId = e.Pointer.PointerId;
        _widgetMousePress = e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && OrganizerKinds.IsRegular(_definition.PlacementMode);
        _draggingExpanded = expanded;
        _pressPointDip = point;
        _longPressGesture.Press(point.X, point.Y);
        _pressActive = true;
        ResetHoverWave();
        _widgetDragging = false;
        _pressStartedAt = Stopwatch.GetTimestamp();
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
        {
            UpdateWidgetTouchPoint(e);
            if (_widgetTouchPointPx is not { } contact)
            {
                ResetCompactPress();
                return;
            }
            _pressCursorPx = contact;
        }
        else _ = NativeMethods.GetCursorPos(out _pressCursorPx);
        _ = TryGetLogicalWindowRect(out _pressWindowBounds);
        _dragAlignmentInsets = TryGetWindowAlignmentFrame(out NativeMethods.RECT alignmentFrame) &&
            WindowAlignmentInsets.TryFrom(_pressWindowBounds, alignmentFrame, out WindowAlignmentInsets validDragInsets)
                ? validDragInsets
                : null;
        ClearWindowAlignment();
        _dragCurrentBounds = _pressWindowBounds;
        if (!expanded && _definition.PlacementMode == OrganizerPlacementMode.Positioned)
        {
            _positionedDragOriginBounds = _compactBounds;
        }
        _dragDisplay = DisplayPlacementService.ForBounds(_pressWindowBounds);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
        {
            _ = NativeMethods.SetCapture(_hwnd);
            _nativeMouseCapture = NativeMethods.GetCapture() == _hwnd;
            if (!_nativeMouseCapture && !captureTarget.CapturePointer(e.Pointer))
            {
                ResetCompactPress();
                return;
            }
        }
        else if (!captureTarget.CapturePointer(e.Pointer))
        {
            ResetCompactPress();
            return;
        }

        StartDragClock();
        if (!_widgetMousePress) _longPressTimer.Start();
        e.Handled = true;
    }

    private static bool IsExpandedDragBlocked(DependencyObject? source)
    {
        for (DependencyObject? current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is Button or TextBox || current is FrameworkElement { Name: "ItemHost" or "ItemContent" }) return true;
            if (current is Grid { Name: "ExpandedView" }) break;
        }
        return false;
    }

    private void ExpandedView_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_canvasResize is not null)
        {
            e.Handled = true;
            return;
        }
        if (!_pressActive || !_draggingExpanded || e.Pointer.PointerId != _pressedPointerId) return;
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && _nativeMouseCapture) return;
        UpdateWidgetTouchPoint(e);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && _widgetMousePress)
        {
            TryStartMouseWidgetDrag();
        }
        if (!_widgetDragging && !_widgetMousePress)
        {
            Point current = e.GetCurrentPoint(ExpandedView).Position;
            _ = _longPressGesture.Move(current.X, current.Y);
        }
        else if (_widgetDragging)
        {
            _dragInputCount++;
            QueueWidgetDragFromCursor();
            e.Handled = true;
        }
    }

    private async void ExpandedView_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_canvasResize is not null)
        {
            await RunSafelyAsync(() => FinishCanvasResizeAsync(), "展开窗口拖动结束失败");
            e.Handled = true;
            return;
        }
        if (_pressActive && _draggingExpanded && e.Pointer.PointerId == _pressedPointerId)
        {
            UpdateWidgetTouchPoint(e);
            await RunSafelyAsync(() => FinishCompactPressAsync(allowOpen: true), "展开窗口拖动取消失败");
            e.Handled = true;
        }
    }

    private async void ExpandedView_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_canvasResize is not null) await RunSafelyAsync(() => FinishCanvasResizeAsync(), "展开窗口缩放取消失败");
        else await RunSafelyAsync(() => FinishCompactPressAsync(allowOpen: false), "展开窗口捕获丢失处理失败");
    }

    private async void ExpandedView_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_canvasResize is not null && _canvasResizeCaptured && NativeMethods.GetCapture() != _hwnd)
            await RunSafelyAsync(() => FinishCanvasResizeAsync(commitCurrentCursor: false), "展开窗口缩放捕获丢失处理失败");
        else if (_pressActive && _draggingExpanded && !_nativeMouseCapture)
            await RunSafelyAsync(() => FinishCompactPressAsync(allowOpen: false), "展开窗口拖动捕获丢失处理失败");
    }

    private void ExpandedView_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled) return; // A hover proxy also bubbles through ExpandedView's handled-events listener.
        if (IsDock)
        {
            _compactClicks.Reset();
            Dock_PointerWheelChanged(e);
            return;
        }
        PointerPoint point = e.GetCurrentPoint(ItemsScrollView);
        if (point.Properties.IsHorizontalMouseWheel) return;
        _compactClicks.Reset();
        if (_itemReorderSession is { } drag && (drag.State != ItemDragState.InternalPreview ||
            drag.IsNativeDragging || _itemDragPointerId == 0 || _shellPromotionPending)) return;
        Point pointerPosition = point.Position;
        bool pointerInsideList = pointerPosition.X >= 0 && pointerPosition.Y >= 0 &&
            pointerPosition.X <= ItemsScrollView.ActualWidth &&
            pointerPosition.Y <= ItemsScrollView.ActualHeight || HoverItemAtViewportPoint(pointerPosition) is not null;
        bool controlPressed = OrganizerInteractionMath.IsControlPressed(
            e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control),
            NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL));
        OrganizerWheelAction action = OrganizerInteractionMath.ResolveWheelAction(
            _expanded,
            _animating,
            _canvasResize is not null,
            _itemReorderSession is not null,
            _shellDragActive,
            controlPressed,
            IsCompactList,
            pointerInsideList);
        if (action == OrganizerWheelAction.Ignore)
        {
            _wheelDeltaRemainder = 0;
            _gridScrollState = _gridScrollState with { Remainder = 0 };
            _compactListScrollState = _compactListScrollState with { Remainder = 0 };
            return;
        }

        e.Handled = true;
        if (action == OrganizerWheelAction.ScrollReorder)
        {
            Size viewport = GetItemsViewportSize();
            (_, double cellHeight) = GetItemCellSizeDip(viewport.Width, viewport.Height);
            _itemDragScroll = OrganizerScrollMath.ConsumeWheelDelta(_itemDragScroll, point.Properties.MouseWheelDelta,
                cellHeight + GetItemLayoutGapDip(), ItemsScrollView.ScrollableHeight);
            return;
        }
        if (action is OrganizerWheelAction.ScrollCompactList or OrganizerWheelAction.ScrollGrid)
        {
            if (action == OrganizerWheelAction.ScrollCompactList) UpdateCompactScrollHover(pointerPosition);
            else ResetHoverWave();
            _wheelDeltaRemainder = 0;
            SyncSmoothScrollIdleOffset();
            double rowExtent;
            if (action == OrganizerWheelAction.ScrollCompactList)
            {
                rowExtent = CompactListItemHeightDip * _definition.CompactListItemScale * ContentScale;
                _compactListScrollState = OrganizerScrollMath.ConsumeWheelDelta(
                    _compactListScrollState,
                    point.Properties.MouseWheelDelta,
                    rowExtent,
                    ItemsScrollView.ScrollableHeight);
            }
            else
            {
                Size viewport = GetItemsViewportSize();
                (_, double cellHeight) = GetItemCellSizeDip(viewport.Width, viewport.Height);
                rowExtent = cellHeight + GetItemLayoutGapDip();
                _gridScrollState = OrganizerScrollMath.ConsumeWheelDelta(
                    _gridScrollState,
                    point.Properties.MouseWheelDelta,
                    rowExtent,
                    ItemsScrollView.ScrollableHeight);
            }
            RequestSmoothScroll();
            return;
        }

        if (_host.IsExitInProgress) return;
        _gridScrollState = _gridScrollState with { Remainder = 0 };
        _compactListScrollState = _compactListScrollState with { Remainder = 0 };
        _wheelDeltaRemainder += point.Properties.MouseWheelDelta;
        int steps = _wheelDeltaRemainder / 120;
        _wheelDeltaRemainder %= 120;
        if (steps == 0) return;

        if (action == OrganizerWheelAction.ScaleCompactList)
        {
            double nextCompactListScale = OrganizerInteractionMath.ApplyWheelSteps(
                _definition.CompactListItemScale,
                steps,
                .5,
                1.65);
            if (Math.Abs(nextCompactListScale - _definition.CompactListItemScale) < .0001) return;
            BeginUnifiedWheelEdit();
            _definition.CompactListItemScale = nextCompactListScale;
            ApplyDefinition(OrganizerVisualChange.CompactListItemScale);
            _interactionSaveTimer.Stop();
            _interactionSaveTimer.Start();
            return;
        }

        bool station = _definition.PlacementMode == OrganizerPlacementMode.Station;
        Size iconViewport = GetItemsViewportSize();
        var cell = GetItemCellSizeDip(iconViewport.Width, iconViewport.Height);
        double maximum = station
            ? DisplayPlacementService.CalculateMaximumStationItemScale(
                DisplayPlacementService.GetDisplay(_definition.Position?.MonitorDevice),
                _definition.Layout)
            : DisplayPlacementService.CalculateMaximumIconItemScaleForCell(cell.Width, cell.Height, _contentDisplayFit);
        double current = station ? _definition.ItemScale
            : OrganizerContentScale.IconItemScale(_definition.ItemScale, _definition.IconContentScale);
        double next = OrganizerInteractionMath.ApplyWheelSteps(current, steps, .5, maximum);
        if (Math.Abs(next - current) < .0001) return;

        BeginUnifiedWheelEdit();
        _definition.ItemScale = station ? next
            : OrganizerContentScale.StoreIconItemScale(next, _definition.IconContentScale);
        ApplyDefinition(OrganizerVisualChange.ItemScale);
        _interactionSaveTimer.Stop();
        _interactionSaveTimer.Start();
    }

    private void CommitCanvasResize(NativeMethods.POINT cursor)
    {
        if (_canvasResize is not { } session) return;
        _lastCanvasResizeCursor = cursor;
        _hasLastCanvasResizeCursor = true;
        ClearStationTransitionVisuals();
        if (session.CompactList)
        {
            CommitCompactCanvasResize(session, cursor);
            return;
        }
        bool align = session.AlignmentInsets is not null &&
            OrganizerInteractionMath.ShouldUseWindowAlignment(_host.State.GlobalSettings.WindowAlignmentEnabled,
                true, _definition.PlacementMode, false, IsPermanentlyExpanded);
        WindowAlignmentResult? alignment = null;
        int titleHeightPx = GetExpandedTitleBandPx(session.DisplayScale);
        int startPanelHeightPx = Math.Max(1, session.StartBounds.Height - titleHeightPx);
        double factor = OrganizerInteractionMath.CalculateResizeFactor(
            session.Edge,
            cursor.X - session.StartCursor.X,
            cursor.Y - session.StartCursor.Y,
            session.StartBounds.Width,
            startPanelHeightPx);
        double canvasScale = Math.Clamp(
            session.StartCanvasScale * factor,
            session.MinimumCanvasScale,
            session.MaximumCanvasScale);
        int centerX = session.StartBounds.Left + session.StartBounds.Width / 2;
        int centerY = session.StartBounds.Top + titleHeightPx + startPanelHeightPx / 2;
        (int left, int top, int width, int height) = OrganizerInteractionMath.CreateCenteredBounds(
            centerX,
            centerY,
            session.BaseWidthDip * canvasScale * session.DisplayScale,
            session.BaseHeightDip * canvasScale * session.DisplayScale);
        var bounds = new NativeMethods.RECT
        {
            Left = left,
            Top = top - titleHeightPx,
            Right = left + width,
            Bottom = top + height
        };
        if (align && session.AlignmentInsets is WindowAlignmentInsets scaleInsets)
        {
            uint dpi = Math.Max(96u, NativeMethods.GetDpiForWindow(_hwnd));
            WindowAlignmentScaleResult snapped = WindowAlignmentMath.AlignScale(centerX, centerY,
                session.BaseWidthDip * session.DisplayScale, session.BaseHeightDip * session.DisplayScale,
                canvasScale, session.MinimumCanvasScale, session.MaximumCanvasScale,
                session.Display.Work, _host.GetWindowAlignmentTargets(this, session.Display), session.Edge,
                WindowAlignmentMath.DipToPx(WindowAlignmentMath.SnapDistanceDip, dpi),
                WindowAlignmentMath.DipToPx(WindowAlignmentMath.ReleaseDistanceDip, dpi), _windowAlignmentState);
            canvasScale = snapped.Scale;
            alignment = snapped.Alignment;
            bounds = scaleInsets.ToWindow(snapped.Alignment.Bounds);
            width = snapped.Alignment.Bounds.Width;
            height = snapped.Alignment.Bounds.Height;
        }
        bool unchangedCanvas = RectsEqual(bounds, _dragCurrentBounds);
        if (unchangedCanvas) return;
        double previousFit = _contentDisplayFit;
        double previousStoredScale = session.CompactList ? _definition.CompactListContentScale : _definition.IconContentScale;
        _contentDisplayFit = 1;
        double nextScale = session.StartContentScale * canvasScale;
        if (session.CompactList) _definition.CompactListContentScale = nextScale;
        else _definition.IconContentScale = nextScale;
        // SizeChanged may run inside SetWindowPos: expose matching metrics first.
        ApplyExpandedContentInset();
        if (!ApplyCanvasResizeBounds(bounds, alignment))
        {
            if (session.CompactList) _definition.CompactListContentScale = previousStoredScale;
            else _definition.IconContentScale = previousStoredScale;
            _contentDisplayFit = previousFit;
            ApplyExpandedContentInset();
            return;
        }
        if (session.CompactList)
        {
            _definition.CompactListCanvasWidthDip = width / session.DisplayScale;
            _definition.CompactListCanvasHeightDip = height / session.DisplayScale;
        }
        else
        {
            _definition.ManualCanvasBaseWidthDip = width / session.DisplayScale / _definition.CanvasScale;
            _definition.ManualCanvasBaseHeightDip = height / session.DisplayScale / _definition.CanvasScale;
        }
        ConfigureItemsLayout();
        UpdateCanvasResizeEdgeWindows(show: true);
    }

    private void QueueCanvasResizeCompletion(NativeMethods.POINT? finalCursor = null, bool commitCurrentCursor = true)
    {
        long version = _resizeGesture.Version;
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closing) _ = RunSafelyAsync(() => FinishCanvasResizeAsync(finalCursor, version, commitCurrentCursor), "缩放结束失败");
        });
    }

    private async Task FinishCanvasResizeAsync(NativeMethods.POINT? finalCursor = null, long? version = null, bool commitCurrentCursor = true)
    {
        try
        {
            await _resizeGesture.CompleteAsync(version ?? _resizeGesture.Version, () => FinishCanvasResizeCoreAsync(finalCursor, commitCurrentCursor));
        }
        finally
        {
            if (!_closing)
            {
                RefreshPerformanceSettings();
                QueueFlushPendingDisplayTopologyRefresh();
            }
        }
    }

    private async Task FinishCanvasResizeCoreAsync(NativeMethods.POINT? finalCursor, bool commitCurrentCursor = true)
    {
        if (_canvasResize is null || _closing) return;
        try
        {
            NativeMethods.POINT cursor;
            try
            {
                StopCanvasResizeRendering();
                if (finalCursor is { } suppliedCursor) CommitCanvasResize(suppliedCursor);
                else if (commitCurrentCursor && NativeMethods.GetCursorPos(out cursor)) CommitCanvasResize(cursor);
            }
            finally
            {
                // ReleaseCapture synchronously sends WM_CAPTURECHANGED. Retire the session first.
                _canvasResize = null;
                _canvasResizeCaptured = false;
                ClearWindowAlignment();
                if (NativeMethods.GetCapture() == _hwnd) _ = NativeMethods.ReleaseCapture();
                RefreshPerformanceSettings();
            }
            ConfigureItemsLayout();
            UpdateCompactPreviewItemScale();
            UpdateSurfaceClips();
            UpdateCanvasResizeEdgeWindows(show: true);
            if (NativeMethods.GetCursorPos(out cursor)) SetCanvasResizeCursor(GetCanvasResizeEdge(cursor));
            _interactionSaveTimer.Stop();
            CaptureExpandedPosition(userInitiated: true);
        }
        finally { CompleteUnifiedResize(); }
        await SaveStateAsync();
        if (!_closing) _desktopLayer?.Reattach();
    }

    private async Task RunCanvasResizeProbeAsync()
    {
        await Task.Delay(100);
        if (!TryGetLogicalWindowRect(out NativeMethods.RECT startBounds))
            throw new InvalidOperationException("Resize probe could not read the organizer bounds.");

        var startCursor = new NativeMethods.POINT
        {
            X = startBounds.Right - 8,
            Y = startBounds.Top + startBounds.Height / 2
        };
        _ = NativeMethods.SetCursorPos(startCursor.X, startCursor.Y);
        await Task.Delay(50);
        CanvasResizeEdge edge = GetCanvasResizeEdge(startCursor);
        _canvasResizeProbeRunning = true;
        if (!TryBeginCanvasResize(edge)) throw new InvalidOperationException("Resize probe could not start resizing.");
        bool cursorMatches = SetCanvasResizeCursor(edge) && GetCanvasResizeHitTest(edge) == NativeMethods.HTRIGHT;

        var samples = new List<NativeMethods.RECT>();
        NativeMethods.POINT finalCursor = startCursor;
        for (int step = 1; step <= 12; step++)
        {
            finalCursor = new NativeMethods.POINT { X = startCursor.X - step * 8, Y = startCursor.Y };
            QueueCanvasResize(finalCursor);
            await Task.Delay(25);
            if (TryGetLogicalWindowRect(out NativeMethods.RECT sample)) samples.Add(sample);
        }

        var releaseClock = Stopwatch.StartNew();
        Task finish = FinishCanvasResizeAsync(finalCursor);
        _canvasResizeProbeRunning = false;
        long releaseSettledMs = releaseClock.ElapsedMilliseconds;
        _ = TryGetLogicalWindowRect(out NativeMethods.RECT beforeFreeMove);
        _ = NativeMethods.SetCursorPos(finalCursor.X - 120, finalCursor.Y);
        await Task.Delay(200);
        _ = TryGetLogicalWindowRect(out NativeMethods.RECT afterFreeMove);
        await finish;
        WindowRoot.UpdateLayout();

        int distinctWidths = samples.Select(sample => sample.Width).Distinct().Count();
        double dpiScale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d);
        int titleHeightPx = GetExpandedTitleBandPx(dpiScale);
        double startRatio = startBounds.Width / (double)Math.Max(1, startBounds.Height - titleHeightPx);
        double maximumAspectErrorPx = samples.Count == 0
            ? double.PositiveInfinity
            : samples.Max(sample => Math.Abs(sample.Width - Math.Max(1, sample.Height - titleHeightPx) * startRatio));
        bool surfaceMatchesClient = NativeMethods.GetClientRect(_hwnd, out NativeMethods.RECT client) &&
            Math.Abs(ExpandedSurfaceHost.ActualWidth - client.Width / dpiScale) <= 1 &&
            Math.Abs(ExpandedSurfaceHost.ActualHeight + DisplayPlacementService.ExpandedTitleBandDip - client.Height / dpiScale) <= 1;
        Visual expandedVisual = GetExpandedCompositionVisual();
        bool transitionVisualReset = (_stationTransitionClip is null || expandedVisual.Clip != _stationTransitionClip) &&
            Vector3.Distance(expandedVisual.Scale, Vector3.One) <= .001f &&
            Vector3.Distance(ExpandedContentLayer.Translation, Vector3.Zero) <= .001f;
        bool followedAfterRelease = !RectsEqual(beforeFreeMove, afterFreeMove);
        bool passed = edge == CanvasResizeEdge.Right &&
            GetCanvasResizeHitTest(edge) == NativeMethods.HTRIGHT &&
            cursorMatches && distinctWidths >= 9 && maximumAspectErrorPx <= 1 &&
            surfaceMatchesClient && transitionVisualReset && releaseSettledMs <= 120 && !followedAfterRelease;
        string resultPath = Path.Combine(AppPaths.LocalRoot, "resize-probe.json");
        string result = JsonSerializer.Serialize(new
        {
            Passed = passed,
            CursorMatchesNativeResize = cursorMatches,
            ResizeHitTest = GetCanvasResizeHitTest(edge),
            DistinctLiveWidths = distinctWidths,
            LiveResponseRatio = Math.Round(distinctWidths / 12d, 3),
            MaximumAspectErrorPx = Math.Round(maximumAspectErrorPx, 3),
            SurfaceMatchesClient = surfaceMatchesClient,
            TransitionVisualReset = transitionVisualReset,
            ReleaseSettledMs = releaseSettledMs,
            FollowedAfterRelease = followedAfterRelease
        }, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(resultPath, result);
    }

    private void QueueCanvasResize(NativeMethods.POINT cursor)
    {
        _pendingCanvasResizeCursor = cursor;
        _hasPendingCanvasResizeCursor = true;
        if (_canvasResizeCommitQueued) return;
        _canvasResizeCommitQueued = true;
        long version = _resizeGesture.Version;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High,
                () => { if (!_closing && version == _resizeGesture.Version) ProcessQueuedCanvasResize(); }))
        {
            _canvasResizeCommitQueued = false;
        }
    }

    private void ProcessQueuedCanvasResize()
    {
        _canvasResizeCommitQueued = false;
        if (_canvasResize is null) return;
        if (!_hasPendingCanvasResizeCursor) return;
        NativeMethods.POINT cursor = _pendingCanvasResizeCursor;
        _hasPendingCanvasResizeCursor = false;
        CommitCanvasResize(cursor);
    }

    private static CanvasResizeEdge GetCanvasResizeEdge(Point point, double width, double height)
        => CanvasResizeHitZones.HitTest(point.X, point.Y, width, height, compactList: false);

    private CanvasResizeEdge GetCanvasResizeEdge(NativeMethods.POINT cursor)
    {
        if (IsDock || _closing || _definition.PlacementMode == OrganizerPlacementMode.Station || !_expanded || _animating ||
            _itemReorderSession is not null || _shellDragActive || _shellDropFinalizing || _itemReorderProbeRunning ||
            !TryGetCanvasResizeFrame(out var frame, out var origin)) return CanvasResizeEdge.None;
        return CanvasResizeHitZones.HitTest(frame, cursor.X - origin.X, cursor.Y - origin.Y);
    }

    private bool SetCanvasResizeCursor(CanvasResizeEdge edge)
    {
        uint cursorId = edge switch
        {
            CanvasResizeEdge.None => NativeMethods.IDC_ARROW,
            CanvasResizeEdge.Left or CanvasResizeEdge.Right => NativeMethods.IDC_SIZEWE,
            CanvasResizeEdge.Top or CanvasResizeEdge.Bottom => NativeMethods.IDC_SIZENS,
            CanvasResizeEdge.Left | CanvasResizeEdge.Top or CanvasResizeEdge.Right | CanvasResizeEdge.Bottom => NativeMethods.IDC_SIZENWSE,
            _ => NativeMethods.IDC_SIZENESW
        };
        IntPtr cursor = NativeMethods.LoadCursor(IntPtr.Zero, new UIntPtr(cursorId));
        if (cursor == IntPtr.Zero) return false;
        _ = NativeMethods.SetCursor(cursor);
        return true;
    }

    private static int GetCanvasResizeHitTest(CanvasResizeEdge edge) => edge switch
    {
        CanvasResizeEdge.Left => NativeMethods.HTLEFT,
        CanvasResizeEdge.Right => NativeMethods.HTRIGHT,
        CanvasResizeEdge.Top => NativeMethods.HTTOP,
        CanvasResizeEdge.Bottom => NativeMethods.HTBOTTOM,
        CanvasResizeEdge.Left | CanvasResizeEdge.Top => NativeMethods.HTTOPLEFT,
        CanvasResizeEdge.Right | CanvasResizeEdge.Top => NativeMethods.HTTOPRIGHT,
        CanvasResizeEdge.Left | CanvasResizeEdge.Bottom => NativeMethods.HTBOTTOMLEFT,
        CanvasResizeEdge.Right | CanvasResizeEdge.Bottom => NativeMethods.HTBOTTOMRIGHT,
        _ => NativeMethods.HTCLIENT
    };

    private static CanvasResizeEdge GetCanvasResizeEdgeFromHitTest(int hitTest) => hitTest switch
    {
        NativeMethods.HTLEFT => CanvasResizeEdge.Left,
        NativeMethods.HTRIGHT => CanvasResizeEdge.Right,
        NativeMethods.HTTOP => CanvasResizeEdge.Top,
        NativeMethods.HTBOTTOM => CanvasResizeEdge.Bottom,
        NativeMethods.HTTOPLEFT => CanvasResizeEdge.Left | CanvasResizeEdge.Top,
        NativeMethods.HTTOPRIGHT => CanvasResizeEdge.Right | CanvasResizeEdge.Top,
        NativeMethods.HTBOTTOMLEFT => CanvasResizeEdge.Left | CanvasResizeEdge.Bottom,
        NativeMethods.HTBOTTOMRIGHT => CanvasResizeEdge.Right | CanvasResizeEdge.Bottom,
        _ => CanvasResizeEdge.None
    };

    // Hide only the visual subtree: the transparent button retains its original hit area.
    internal void RefreshCollapseIndicator() =>
        CollapseButtonSurface.Opacity = _host.State.GlobalSettings.HideCollapseIndicator ? 0 : 1;

    private async void CollapseButton_Click(object sender, RoutedEventArgs e) =>
        await RunSafelyAsync(CollapseAsync, "收起窗口失败");

    private void CollapseButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        CollapseButtonSurface.Background = _collapseHoverBrush;
        CollapseDash.Opacity = 1;
    }

    private void CollapseButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        CollapseDash.CenterPoint = new Vector3(6, 1, 0);
        CollapseDash.Scale = UseCustomAnimations ? new Vector3(.92f, .92f, 1) : Vector3.One;
        CollapseButtonSurface.Background = _collapsePressedBrush;
    }

    private void CollapseButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        CollapseDash.Scale = Vector3.One;
        CollapseButtonSurface.Background = CollapseButton.IsPointerOver ? _collapseHoverBrush : _transparentItemBrush;
        CollapseDash.Opacity = CollapseButton.IsPointerOver ? 1 : .78;
    }

    private void CollapseButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        CollapseDash.Scale = Vector3.One;
        CollapseDash.Opacity = .78;
        CollapseButtonSurface.Background = _transparentItemBrush;
    }

    private void CompactTile_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressActive || e.Pointer.PointerId != _pressedPointerId)
        {
            return;
        }

        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && _nativeMouseCapture)
        {
            return;
        }

        UpdateWidgetTouchPoint(e);
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && _widgetMousePress)
        {
            TryStartMouseWidgetDrag();
        }
        if (!_widgetDragging)
        {
            if (!_widgetMousePress)
            {
                Point current = e.GetCurrentPoint(CompactTile).Position;
                _ = _longPressGesture.Move(current.X, current.Y);
            }
            return;
        }

        _dragInputCount++;
        QueueWidgetDragFromCursor();
        e.Handled = true;
    }

    private IntPtr GestureWindowProc(IntPtr hWnd, uint message, UIntPtr wParam, IntPtr lParam, UIntPtr subclassId, IntPtr referenceData)
    {
        if (SystemAppearanceWatcher.IsAppearanceMessage(message)) _systemAppearance.QueueCheck();
        if (message is NativeMethods.WM_DPICHANGED or NativeMethods.WM_DISPLAYCHANGE)
        {
            DisplayPlacementService.InvalidateDisplayCache();
            ResetHoverWave();
            _host.QueueUnifiedExpandedDisplayRefresh();
            if (message == NativeMethods.WM_DISPLAYCHANGE)
            {
                _host.QueueDisplayTopologyRefresh();
            }
            else
            {
                _ = DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_closing) HandleDisplayTopologyChanged();
                });
            }
        }
        if (message == NativeMethods.WM_MOUSEMOVE && _shellDragActive)
        {
            DragMessageRelay.Complete(ref _itemDragOleMouseMovePending);
        }
        if (TryHandleCanvasResizeWindowMessage(hWnd, message, wParam, lParam, out IntPtr resizeResult)) return resizeResult;
        if (message == NativeMethods.WM_APP_START_ITEM_EXTERNAL_DRAG &&
            _itemReorderSession is { IsActive: true, NativeDragStarted: false } externalSession &&
            externalSession.SourceIndex >= 0 && externalSession.SourceIndex < _items.Count &&
            ShellDragService.RequiresNativeDrag(_items[externalSession.SourceIndex].Kind))
        {
            externalSession.StartNativeDrag();
            StartMouseNativeDrag(externalSession);
            return IntPtr.Zero;
        }
        if (_nativeMouseCapture && _pressActive && message == NativeMethods.WM_MOUSEMOVE)
        {
            if (NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
            {
                if (_widgetMousePress) TryStartMouseWidgetDrag();
                if (!_widgetDragging && !_widgetMousePress)
                {
                    double scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d);
                    _ = _longPressGesture.Move(
                        _pressPointDip.X + (cursor.X - _pressCursorPx.X) / scale,
                        _pressPointDip.Y + (cursor.Y - _pressCursorPx.Y) / scale);
                }
                else
                {
                    _dragInputCount++;
                    if (!_dragClockBoosted)
                    {
                        QueueWidgetDragCursor(cursor);
                    }
                }
            }
        }
        else if (_nativeMouseCapture && _pressActive && message == NativeMethods.WM_LBUTTONUP)
        {
            QueueCompactPressCompletion(allowOpen: true);
        }
        else if (_nativeMouseCapture && _pressActive && message == NativeMethods.WM_CAPTURECHANGED)
        {
            QueueCompactPressCompletion(allowOpen: false);
        }
        return NativeMethods.DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private IntPtr CanvasResizeWindowProc(IntPtr hWnd, uint message, UIntPtr wParam, IntPtr lParam)
    {
        if (TryHandleCanvasResizeWindowMessage(hWnd, message, wParam, lParam, out IntPtr result)) return result;
        return _canvasResizeOriginalWindowProcs.TryGetValue(hWnd, out IntPtr previous)
            ? NativeMethods.CallWindowProc(previous, hWnd, message, wParam, lParam)
            : IntPtr.Zero;
    }

    private bool TryHandleCanvasResizeWindowMessage(IntPtr hWnd, uint message, UIntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (message == NativeMethods.WM_NCHITTEST && NativeMethods.GetCursorPos(out NativeMethods.POINT hitCursor))
        {
            if (hWnd != _hwnd)
            {
                result = new IntPtr(NativeMethods.HTCLIENT);
                return true;
            }
            CanvasResizeEdge edge = _canvasResize?.Edge ?? GetCanvasResizeEdge(hitCursor);
            if (edge != CanvasResizeEdge.None)
            {
                result = new IntPtr(GetCanvasResizeHitTest(edge));
                return true;
            }
        }
        if (message == NativeMethods.WM_SETCURSOR && NativeMethods.GetCursorPos(out NativeMethods.POINT hoverCursor))
        {
            CanvasResizeEdge edge = _canvasResize?.Edge ?? GetCanvasResizeEdge(hoverCursor);
            if (edge != CanvasResizeEdge.None)
            {
                SetCanvasResizeCursor(edge);
                result = new IntPtr(1);
                return true;
            }
        }
        if (message is NativeMethods.WM_NCLBUTTONDOWN or NativeMethods.WM_NCLBUTTONDBLCLK)
        {
            CanvasResizeEdge edge = GetCanvasResizeEdgeFromHitTest(unchecked((int)wParam.ToUInt64()));
            NativeMethods.POINT? pressCursor = TryGetMouseMessageScreenPoint(hWnd, lParam, screenCoordinates: true, out NativeMethods.POINT ncPoint)
                ? ncPoint
                : null;
            if (edge != CanvasResizeEdge.None && TryBeginCanvasResize(edge, pressCursor)) return true;
        }
        if (message is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONDBLCLK &&
            TryGetMouseMessageScreenPoint(hWnd, lParam, screenCoordinates: false, out NativeMethods.POINT pressPoint))
        {
            CanvasResizeEdge edge = GetCanvasResizeEdge(pressPoint);
            if (edge != CanvasResizeEdge.None && TryBeginCanvasResize(edge, pressPoint)) return true;
        }
        if (_canvasResize is not null && message == NativeMethods.WM_MOUSEMOVE &&
            NativeMethods.GetCursorPos(out NativeMethods.POINT resizeCursor))
        {
            if (!_canvasResizeProbeRunning)
            {
                if ((wParam.ToUInt64() & NativeMethods.MK_LBUTTON) == 0)
                {
                    StopCanvasResizeRendering();
                    QueueCanvasResizeCompletion(commitCurrentCursor: false);
                }
                else QueueCanvasResize(resizeCursor);
            }
            return true;
        }
        if (_canvasResize is not null && message is NativeMethods.WM_LBUTTONUP or NativeMethods.WM_NCLBUTTONUP)
        {
            NativeMethods.POINT? releaseCursor = TryGetMouseMessageScreenPoint(
                hWnd, lParam, screenCoordinates: message == NativeMethods.WM_NCLBUTTONUP, out NativeMethods.POINT releasePoint)
                ? releasePoint
                : null;
            StopCanvasResizeRendering();
            QueueCanvasResizeCompletion(finalCursor: releaseCursor, commitCurrentCursor: true);
            return true;
        }
        if (CanvasResizeTracker.ShouldCompleteOnCaptureChanged(_canvasResize is not null, _canvasResizeCaptured) &&
            message == NativeMethods.WM_CAPTURECHANGED)
        {
            StopCanvasResizeRendering();
            QueueCanvasResizeCompletion(commitCurrentCursor: false);
            return true;
        }
        return false;
    }

    private void UpdateWidgetTouchPoint(PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch) return;
        // Cache the screen point from the captured touch while XAML and its window still share this frame's origin.
        Point local = e.GetCurrentPoint(WindowRoot).Position;
        double scale = WindowRoot.XamlRoot?.RasterizationScale ?? 1;
        var point = new NativeMethods.POINT { X = (int)Math.Round(local.X * scale), Y = (int)Math.Round(local.Y * scale) };
        if (NativeMethods.ClientToScreen(_hwnd, ref point)) _widgetTouchPointPx = point;
    }

    private static bool TryReadWidgetDragPoint(NativeMethods.POINT? contact, out NativeMethods.POINT point)
    {
        if (contact is not { } touchPoint) return NativeMethods.GetCursorPos(out point);
        point = touchPoint;
        return true;
    }

    private void UpdateWidgetDragFromCursor()
    {
        if (!_widgetDragging || !TryReadWidgetDragPoint(_widgetTouchPointPx, out NativeMethods.POINT cursor)) return;
        CommitWidgetDrag(cursor);
    }

    private void QueueWidgetDragFromCursor()
    {
        if (_widgetDragging && TryReadWidgetDragPoint(_widgetTouchPointPx, out NativeMethods.POINT cursor))
            QueueWidgetDragCursor(cursor);
    }

    private void QueueWidgetDragCursor(NativeMethods.POINT cursor)
    {
        _pendingWidgetDragCursor = cursor;
        _hasPendingWidgetDragCursor = true;
    }

    private void DragRendering(object? sender, object args)
    {
        _dragRenderTickCount++;
        TryStartMouseWidgetDrag();
        if (!_widgetMousePress && _pressActive && !_widgetDragging &&
            Stopwatch.GetElapsedTime(_pressStartedAt).TotalMilliseconds >= LongPressMs)
        {
            TryStartWidgetDrag();
        }
        if (_widgetDragging)
        {
            NativeMethods.POINT cursor;
            if (_hasPendingWidgetDragCursor) cursor = _pendingWidgetDragCursor;
            else if (!TryReadWidgetDragPoint(_widgetTouchPointPx, out cursor)) return;
            _hasPendingWidgetDragCursor = false;
            CommitWidgetDrag(cursor);
        }
    }

    private void CommitWidgetDrag(NativeMethods.POINT cursor)
    {
        if (_hasLastDragCursor && cursor.X == _lastDragCursor.X && cursor.Y == _lastDragCursor.Y)
        {
            return;
        }
        _lastDragCursor = cursor;
        _hasLastDragCursor = true;
        if (!_draggingExpanded) _host.UpdateOrganizerDragHover(this, cursor);
        var desired = new NativeMethods.RECT
        {
            Left = _pressWindowBounds.Left + cursor.X - _pressCursorPx.X,
            Top = _pressWindowBounds.Top + cursor.Y - _pressCursorPx.Y,
            Right = _pressWindowBounds.Right + cursor.X - _pressCursorPx.X,
            Bottom = _pressWindowBounds.Bottom + cursor.Y - _pressCursorPx.Y
        };
        DisplayInfo display = _dragDisplay ?? DisplayPlacementService.ForBounds(desired);
        bool overOrganizerDropTarget = !_draggingExpanded && (OrganizerInteractionMath.ShouldUseWindowAlignment(
                _host.State.GlobalSettings.WindowAlignmentEnabled,
                _draggingExpanded,
                _definition.PlacementMode,
                overOrganizerDropTarget: false) &&
            _host.IsOrganizerContainerDropTarget(this, cursor) ||
            _host.IsOrganizerDragHoverTarget(this, cursor));
        WindowAlignmentInsets? alignmentInsets = OrganizerInteractionMath.ShouldUseWindowAlignment(
            _host.State.GlobalSettings.WindowAlignmentEnabled,
            _draggingExpanded,
            _definition.PlacementMode,
            overOrganizerDropTarget,
            IsPermanentlyExpanded)
                ? _dragAlignmentInsets
                : null;
        NativeMethods.RECT nextBounds;
        if (_definition.PlacementMode == OrganizerPlacementMode.Station)
        {
            nextBounds = DisplayPlacementService.CalculateStationDraggedBounds(
                _pressWindowBounds,
                _pressCursorPx,
                cursor,
                display,
                _definition.DockEdge);
        }
        else if (IsDock) nextBounds = desired;
        else
        {
            int centerX = desired.Left + desired.Width / 2;
            int centerY = desired.Top + desired.Height / 2;
            if (centerX < display.Monitor.Left || centerX >= display.Monitor.Right ||
                centerY < display.Monitor.Top || centerY >= display.Monitor.Bottom)
            {
                display = DisplayPlacementService.ForBounds(desired);
                _dragDisplay = display;
                ClearWindowAlignment();
            }
            nextBounds = alignmentInsets is WindowAlignmentInsets frameInsets
                ? WindowAlignmentMath.ClampFrame(desired, display.Work, frameInsets)
                : DisplayPlacementService.CalculateDraggedBounds(_pressWindowBounds, _pressCursorPx, cursor, display.Work);
        }

        if (alignmentInsets is WindowAlignmentInsets frameInsetsForAlignment)
        {
            uint dpi = Math.Max(96u, NativeMethods.GetDpiForWindow(_hwnd));
            WindowAlignmentResult result = WindowAlignmentMath.Align(
                frameInsetsForAlignment.ToFrame(nextBounds),
                display.Work,
                _host.GetWindowAlignmentTargets(this, display),
                WindowAlignmentMath.DipToPx(WindowAlignmentMath.SnapDistanceDip, dpi),
                WindowAlignmentMath.DipToPx(WindowAlignmentMath.ReleaseDistanceDip, dpi),
                _windowAlignmentState);
            _windowAlignmentState = result.State;
            nextBounds = frameInsetsForAlignment.ToWindow(result.Bounds);
            _windowAlignmentGuide ??= new WindowAlignmentGuideOverlay(_hwnd);
            _windowAlignmentGuide.Show(result.XGuide, result.YGuide, dpi);
        }
        else
        {
            ClearWindowAlignment();
        }

        NativeMethods.RECT currentBounds = _draggingExpanded ? _dragCurrentBounds : _compactBounds;
        if (RectsEqual(nextBounds, currentBounds))
        {
            return;
        }
        if (!NativeMethods.SetWindowPos(
            _hwnd,
            IntPtr.Zero,
            nextBounds.Left,
            nextBounds.Top - (IsDock ? _dockOverflowPixels : 0),
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE |
            NativeMethods.SWP_NOOWNERZORDER | NativeMethods.SWP_SHOWWINDOW))
        {
            AppLogger.Error($"拖动收纳窗失败，Win32={Marshal.GetLastWin32Error()}。");
            ClearWindowAlignment();
            return;
        }
        if (_draggingExpanded)
        {
            _dragCurrentBounds = nextBounds;
        }
        else _compactBounds = nextBounds;
        _dragCommitCount++;
    }

    private async void CompactTile_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressActive || e.Pointer.PointerId != _pressedPointerId)
        {
            return;
        }

        UpdateWidgetTouchPoint(e);
        await RunSafelyAsync(() => FinishCompactPressAsync(allowOpen: true), "收起窗口拖动结束失败");
        e.Handled = true;
    }

    private async void CompactTile_PointerCanceled(object sender, PointerRoutedEventArgs e) =>
        await RunSafelyAsync(() => FinishCompactPressAsync(allowOpen: false), "收起窗口拖动取消失败");

    private async void CompactTile_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pressActive && !_nativeMouseCapture)
        {
            await RunSafelyAsync(() => FinishCompactPressAsync(allowOpen: false), "收起窗口捕获丢失处理失败");
        }
    }

    private void LongPressTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        => TryStartWidgetDrag();

    private void TryStartWidgetDrag()
    {
        if (_pressActive && !_widgetDragging && _longPressGesture.Elapse() == LongPressResult.StartDrag)
        {
            _widgetDragging = true;
            SetTimerRunning(_desktopRepairTimer, false);
            _host.SetOrganizerPointerPolling(this, false);
            if (!_draggingExpanded && !IsContained && _definition.PlacementMode != OrganizerPlacementMode.Station)
            {
                _desktopLayer?.SetExpanded(true, stayTopmost: true);
                _widgetDragTopmost = true;
            }
            _dragStartedAt = Stopwatch.GetTimestamp();
            _dragInputCount = 0;
            _dragCommitCount = 0;
            _dragRenderTickCount = 0;
            _hasLastDragCursor = false;
            UpdateWidgetDragFromCursor();
        }
    }

    private void QueueCompactPressCompletion(bool allowOpen)
    {
        long version = _widgetGesture.Version;
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (!_closing) _ = RunSafelyAsync(() => FinishCompactPressAsync(allowOpen, version), "拖动结束失败");
        });
    }

    private async Task FinishCompactPressAsync(bool allowOpen, long? version = null)
    {
        try
        {
            await _widgetGesture.CompleteAsync(version ?? _widgetGesture.Version, async () =>
            {
                try { await FinishCompactPressCoreAsync(allowOpen); }
                finally
                {
                    _host.EndOrganizerDragHover(this);
                    if (!_closing && (_pressActive || _nativeMouseCapture)) ResetCompactPress();
                }
            });
        }
        finally
        {
            if (!_closing)
            {
                RefreshPerformanceSettings();
                QueueFlushPendingDisplayTopologyRefresh();
            }
        }
    }

    private async Task FinishCompactPressCoreAsync(bool allowOpen)
    {
        if (!_pressActive) return;
        if (allowOpen) TryStartMouseWidgetDrag();
        LongPressResult releaseResult = _longPressGesture.Release();
        bool wasDragging = releaseResult == LongPressResult.FinishDrag;
        bool wasExpandedDrag = _draggingExpanded;
        bool canOpen = allowOpen && releaseResult == LongPressResult.Open;
        bool editTitle = canOpen && _pressedOrganizerTitle && !wasDragging;
        NativeMethods.POINT? touchDropPoint = _widgetTouchPointPx;
        int offeredFrames = 0;
        int committedFrames = 0;
        int renderTicks = 0;
        bool clockBoosted = false;
        double dragDurationMs = 0;
        if (wasDragging)
        {
            UpdateWidgetDragFromCursor();
            offeredFrames = _dragInputCount;
            committedFrames = _dragCommitCount;
            renderTicks = _dragRenderTickCount;
            clockBoosted = _dragClockBoosted;
            dragDurationMs = Stopwatch.GetElapsedTime(_dragStartedAt).TotalMilliseconds;
        }
        ResetCompactPress();
        if (editTitle) { BeginOrganizerTitleEdit(); return; }
        if (IsDock && !wasDragging) ApplyDockLayout();
        if (wasDragging)
        {
            await _host.WaitForOrganizerDragHoverAsync(this);
            if (_closing) return;
            if (AppLogger.PerformanceTraceEnabled)
                AppLogger.Performance($"组件拖动 {dragDurationMs:0}ms，鼠标消息 {offeredFrames} 次，合成节拍 {renderTicks} 次，移动提交 {committedFrames} 次，时钟保活={clockBoosted}。");
            if (!wasExpandedDrag && (touchDropPoint is null || allowOpen) &&
                TryReadWidgetDragPoint(touchDropPoint, out NativeMethods.POINT dropPoint))
            {
                try
                {
                    if (await _host.TryContainDraggedOrganizerAsync(this, dropPoint))
                    {
                        _desktopLayer?.Reattach();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    AppLogger.Error("收纳窗拖入容器失败。", ex);
                    _compactBounds = _definition.PlacementMode == OrganizerPlacementMode.Positioned
                        ? _positionedDragOriginBounds
                        : _pressWindowBounds;
                    ApplyBounds(_compactBounds, show: true);
                    ShowMessage(AppStrings.Format("OrganizerContainerDropError", ex.Message), InfoBarSeverity.Error);
                    _desktopLayer?.Reattach();
                    return;
                }
            }
            if (IsDock)
            {
                await SaveDockCenterAsync();
            }
            else if (wasExpandedDrag && ShouldRememberExpandedPosition())
            {
                CaptureExpandedPosition(userInitiated: true);
                await SaveStateAsync();
            }
            else if (_definition.PlacementMode == OrganizerPlacementMode.Station && wasExpandedDrag)
            {
                DisplayInfo display = DisplayPlacementService.ForBounds(_dragCurrentBounds);
                _positionOnFallbackDisplay = false;
                _stationDisplay = display;
                _definition.Position = DisplayPlacementService.CaptureStationPosition(display, _definition.DockEdge, _dragCurrentBounds);
                _compactBounds = DisplayPlacementService.CalculateStationAnchor(display, _definition.DockEdge, _definition.Position);
                await SaveStateAsync();
                ResetStationPointerDelay();
            }
            else if (_definition.PlacementMode == OrganizerPlacementMode.Positioned)
            {
                if (!wasExpandedDrag)
                {
                    DesktopGridPlacement? placement = _host.FindNearestPositionedPlacement(_definition.Id, _compactBounds);
                    if (placement is null)
                    {
                        _compactBounds = _positionedDragOriginBounds;
                        ApplyBounds(_compactBounds, show: true);
                        ShowMessage(AppStrings.Get("DragReturnToGrid"), InfoBarSeverity.Warning);
                    }
                    else
                    {
                        _positionOnFallbackDisplay = false;
                        MoveToPositionedPlacement(placement.Bounds, placement.CompactScale);
                        _definition.Position = DisplayPlacementService.Capture(_compactBounds, _hwnd);
                        await SaveStateAsync();
                    }
                }
            }
            else if (!wasExpandedDrag)
            {
                _positionOnFallbackDisplay = false;
                _definition.Position = DisplayPlacementService.Capture(_compactBounds, _hwnd);
                await SaveStateAsync();
            }
            _host.QueueUnifiedExpandedDisplayRefresh();
            _desktopLayer?.Reattach();
        }
        else if (canOpen)
        {
            try
            {
                await ExpandAsync();
            }
            catch (Exception ex)
            {
                AppLogger.Error("Expand from compact pointer failed", ex);
                _expanded = false;
                _animating = false;
                _host.NotifyDockOpenStateChanged();
            }
        }
    }

    private void ResetCompactPress()
    {
        _pressedOrganizerTitle = false;
        _widgetMousePress = false;
        _widgetTouchPointPx = null;
        _longPressTimer.Stop();
        _longPressGesture.Reset();
        _pressActive = false;
        StopDragClock();
        if (_pressedPointerId != 0)
        {
            _pressedPointerId = 0;
            if (_draggingExpanded) ExpandedView.ReleasePointerCaptures();
            else CompactTile.ReleasePointerCaptures();
        }
        if (_nativeMouseCapture)
        {
            _nativeMouseCapture = false;
            if (NativeMethods.GetCapture() == _hwnd) _ = NativeMethods.ReleaseCapture();
        }
        _pressedPointerId = 0;
        _widgetDragging = false;
        _hasPendingWidgetDragCursor = false;
        if (_widgetDragTopmost)
        {
            _desktopLayer?.SetExpanded(false, showWindow: false);
            _widgetDragTopmost = false;
        }
        _draggingExpanded = false;
        _dragDisplay = null;
        _dragAlignmentInsets = null;
        ClearWindowAlignment();
        _pressStartedAt = 0;
        _hasLastDragCursor = false;
        RefreshPerformanceSettings();
        QueueFlushPendingDisplayTopologyRefresh();
    }

    private void ClearWindowAlignment()
    {
        _windowAlignmentState = default;
        _windowAlignmentGuide?.Hide();
    }

    private WindowAlignmentInsets CalculateCompactAlignmentInsets(
        int compactWidthPx,
        int compactHeightPx,
        double displayScale) =>
        WindowAlignmentMath.CalculateCompactInsets(
            compactWidthPx,
            compactHeightPx,
            DipToPx(39 * _appliedCompactScale, displayScale));

    private WindowAlignmentInsets CalculateExpandedAlignmentInsets(double displayScale) =>
        new(0, GetExpandedTitleBandPx(displayScale), 0, 0);

    private void FlushPendingDisplayTopologyRefresh()
    {
        if (!_pendingDisplayTopologyRefresh || _closing) return;
        _pendingDisplayTopologyRefresh = false;
        HandleDisplayTopologyChanged();
    }

    private void QueueFlushPendingDisplayTopologyRefresh()
    {
        if (!_pendingDisplayTopologyRefresh || _closing) return;
        _ = DispatcherQueue.TryEnqueue(FlushPendingDisplayTopologyRefresh);
    }

    private bool TryGetCompactAlignmentFrame(out NativeMethods.RECT bounds) =>
        TryGetVisibleAlignmentFrame(CompactThumbnailHost, out bounds);

    private bool TryGetVisibleAlignmentFrame(FrameworkElement surface, out NativeMethods.RECT bounds)
    {
        bounds = default;
        double width = surface.ActualWidth;
        double height = surface.ActualHeight;
        double scale = WindowRoot.XamlRoot?.RasterizationScale ?? 0;
        if (_hwnd == IntPtr.Zero || !surface.IsLoaded ||
            !double.IsFinite(width) || !double.IsFinite(height) || !double.IsFinite(scale) ||
            width <= 0 || height <= 0 || scale <= 0) return false;

        Point origin;
        try
        {
            origin = surface.TransformToVisual(WindowRoot).TransformPoint(new Point());
        }
        catch (InvalidOperationException)
        {
            return false;
        }

        var clientOrigin = new NativeMethods.POINT();
        if (!NativeMethods.ClientToScreen(_hwnd, ref clientOrigin)) return false;
        bounds = new NativeMethods.RECT
        {
            Left = clientOrigin.X + (int)Math.Round(origin.X * scale),
            Top = clientOrigin.Y + (int)Math.Round(origin.Y * scale),
            Right = clientOrigin.X + (int)Math.Round((origin.X + width) * scale),
            Bottom = clientOrigin.Y + (int)Math.Round((origin.Y + height) * scale)
        };
        return bounds.Width > 0 && bounds.Height > 0;
    }

    private void StartDragClock()
    {
        if (!_dragRenderingSubscribed)
        {
            CompositionTarget.Rendering += DragRendering;
            _dragRenderingSubscribed = true;
        }
        if (_nativeMouseCapture && !_dragClockBoosted)
        {
            _dragClockBoostLease = NativeMethods.AcquireCompositorClockBoost();
            _dragClockBoosted = _dragClockBoostLease.IsActive;
        }
    }

    private void StopDragClock()
    {
        if (_dragRenderingSubscribed)
        {
            CompositionTarget.Rendering -= DragRendering;
            _dragRenderingSubscribed = false;
        }
        if (_dragClockBoosted)
        {
            _dragClockBoostLease?.Dispose();
            _dragClockBoostLease = null;
            _dragClockBoosted = false;
        }
    }

    private async void ItemHost_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_fileRenameEdit is not null) { e.Handled = true; return; }
        if (IsCompactList && e.PointerDeviceType == PointerDeviceType.Mouse)
        {
            e.Handled = true; // Logical mouse sequence owns activation, including child organizers.
            return;
        }
        if (e.Handled || sender is not Border host) return;
        if (_shellDragActive || _shellDropFinalizing || _itemReorderSession is { IsActive: true }) return;
        if (UseHoverPresentation)
        {
            if (HoverItemAtViewportPoint(e.GetPosition(ItemsScrollView)) is not { } visualHost) return;
            host = visualHost;
        }
        else if (!IsCompactList && !IsInsideBaseItemContent(host, e.GetPosition(host))) return;
        e.Handled = true;
        await RunSafelyAsync(() => OpenTaggedItemAsync(host, doubleTap: true), "打开项目失败");
    }

    private Task OpenTaggedItemAsync(FrameworkElement host, bool doubleTap = false)
    {
        if (_shellDropFinalizing || host.Tag is not string relativeName || _draggedRelativeName is not null) return Task.CompletedTask;
        WidgetItem? item = _items.FirstOrDefault(candidate => candidate.RelativeName.Equals(relativeName, StringComparison.OrdinalIgnoreCase));
        if (item is null) return Task.CompletedTask;
        NativeMethods.RECT? anchor = item.Kind == WidgetItemKind.Organizer &&
            TryGetElementScreenBounds(host, out NativeMethods.RECT bounds) ? bounds : null;
        return OpenItemAsync(item, doubleTap, anchor);
    }

    private async Task OpenItemAsync(WidgetItem item, bool doubleTap, NativeMethods.RECT? organizerAnchor = null)
    {
        if (_fileRenameEdit is not null || _shellDropFinalizing || _draggedRelativeName is not null) return;

        if (item is { Kind: WidgetItemKind.Note, NoteId: Guid noteId })
        {
            StartItemBounce(item);
            _host.OpenNote(_definition.Id, noteId);
            return;
        }

        if (item.Kind == WidgetItemKind.PortableNote)
        {
            if (doubleTap && !IsCompactList) return;
            StartItemBounce(item);
            await _host.OpenExternalNoteAsync(item.FullPath);
            return;
        }

        if (item.Kind == WidgetItemKind.PortableTodo)
        {
            if (doubleTap && !IsCompactList) return;
            StartItemBounce(item);
            await _host.OpenExternalTodoAsync(item.FullPath);
            return;
        }

        if (item is { Kind: WidgetItemKind.Organizer, OrganizerId: Guid organizerId })
        {
            NativeMethods.RECT anchor = organizerAnchor ?? default;
            if (organizerAnchor is null &&
                NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
            {
                anchor = new NativeMethods.RECT
                {
                    Left = cursor.X,
                    Top = cursor.Y,
                    Right = cursor.X + 1,
                    Bottom = cursor.Y + 1
                };
            }
            StartItemBounce(item);
            await _host.OpenContainedOrganizerAsync(organizerId, anchor);
            return;
        }

        try
        {
            StartItemBounce(item);
            Task launch = _host.ShellLauncher.OpenAsync(item.FullPath);
            if (await Task.WhenAny(launch, Task.Delay(TimeSpan.FromSeconds(5), _windowLifetime.Token)) != launch && !_closing)
                ShowMessage(AppStrings.Get("LaunchPending"), InfoBarSeverity.Informational);
            await launch.WaitAsync(_windowLifetime.Token);
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            AppLogger.Error($"无法打开：{item.FullPath}", ex);
            if (!_closing) ShowMessage(AppStrings.Format("OpenItemErrorFormat", item.Name, ex.Message), InfoBarSeverity.Error);
        }
    }

    private void Item_ContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        _compactClicks.Reset();
        ResetHoverWave();
        e.Handled = true;
        if (!_expanded || _animating || _shellDragActive || _shellDropFinalizing ||
            _shellContextMenuOpen ||
            sender is not Border { Tag: string relativeName } host)
        {
            return;
        }

        WidgetItem? item = _items.FirstOrDefault(candidate =>
            candidate.RelativeName.Equals(relativeName, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;
        if (item.Kind == WidgetItemKind.Organizer) return;
        if (item is { Kind: WidgetItemKind.Note, NoteId: Guid noteId })
        {
            ShowNoteContextMenu(host, noteId);
            return;
        }
        if (ShellContextMenuService.UsesShellMenu(item.Kind))
            _ = ShowFileContextMenuAsync(host, item, e);
    }

    private bool TryGetElementScreenBounds(FrameworkElement element, out NativeMethods.RECT bounds)
    {
        bounds = default;
        if (_hwnd == IntPtr.Zero || element.XamlRoot is null || element.ActualWidth <= 0 || element.ActualHeight <= 0) return false;
        Point origin;
        try
        {
            origin = element.TransformToVisual(WindowRoot).TransformPoint(new Point());
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        double scale = Math.Max(1, element.XamlRoot.RasterizationScale);
        var clientOrigin = new NativeMethods.POINT();
        if (!NativeMethods.ClientToScreen(_hwnd, ref clientOrigin)) return false;
        bounds = new NativeMethods.RECT
        {
            Left = clientOrigin.X + (int)Math.Round(origin.X * scale),
            Top = clientOrigin.Y + (int)Math.Round(origin.Y * scale),
            Right = clientOrigin.X + (int)Math.Round((origin.X + element.ActualWidth) * scale),
            Bottom = clientOrigin.Y + (int)Math.Round((origin.Y + element.ActualHeight) * scale)
        };
        return bounds.Width > 0 && bounds.Height > 0;
    }

    private MenuFlyout CreateOrganizerContextMenu()
    {
        var flyout = new MenuFlyout
        {
            MenuFlyoutPresenterStyle = (Style)WindowRoot.Resources["OrganizerMenuPresenterStyle"],
            ShouldConstrainToRootBounds = !IsDock
        };
        flyout.Opening += ContextMenu_Opening;
        flyout.Opened += ContextMenu_Opened;
        flyout.Closed += ContextMenu_Closed;
        return flyout;
    }

    private async Task CopyFileItemAsync(WidgetItem item)
    {
        try
        {
            if (IsDocumentItem(item) && !await _host.FlushPortableWindowAsync(item.FullPath))
                throw new IOException(AppStrings.Get(item.Kind == WidgetItemKind.PortableTodo
                    ? "TodoDragSaveFailed"
                    : "NoteDragSaveFailed"));
            ShellDragService.SetCopyClipboard(item.FullPath);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法复制文件项目：{item.FullPath}", ex);
            ShowMessage(AppStrings.Format("CopyItemErrorFormat", item.Name, ex.Message), InfoBarSeverity.Error);
        }
    }

    private async Task CutFileItemAsync(WidgetItem item)
    {
        try
        {
            if (IsDocumentItem(item) && !await _host.FlushPortableWindowAsync(item.FullPath))
                throw new IOException(AppStrings.Get(item.Kind == WidgetItemKind.PortableTodo
                    ? "TodoDragSaveFailed"
                    : "NoteDragSaveFailed"));
            ShellDragService.SetCutClipboard(item.FullPath);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法剪切文件项目：{item.FullPath}", ex);
            ShowMessage(AppStrings.Format("CutItemErrorFormat", item.Name, ex.Message), InfoBarSeverity.Error);
        }
    }

    private string? TryGetRenameTarget(WidgetItem item, string candidate, out string targetPath)
    {
        targetPath = item.FullPath;
        bool portable = item.Kind is WidgetItemKind.PortableNote or WidgetItemKind.PortableTodo;
        string extension = portable ? Path.GetExtension(item.FullPath) : string.Empty;
        string? error = FileRenameRules.Validate(candidate, extension, portable);
        if (error is not null) return AppStrings.Get(error);
        string directoryPath = Path.GetDirectoryName(item.FullPath) ?? _storage.ItemsRoot;
        targetPath = Path.Combine(directoryPath, candidate + extension);
        if (!targetPath.Equals(item.FullPath, StringComparison.OrdinalIgnoreCase) &&
            (File.Exists(targetPath) || Directory.Exists(targetPath))) return AppStrings.Get("ItemNameDuplicate");
        return null;
    }

    private async Task RenameFileItemAsync(WidgetItem item, string candidate)
    {
        string? error = TryGetRenameTarget(item, candidate, out string targetPath);
        if (error is not null) throw new InvalidOperationException(error);
        if (targetPath.Equals(item.FullPath, StringComparison.Ordinal)) return;
        if (item.Kind == WidgetItemKind.PortableNote)
        {
            await _host.RenameExternalNoteAsync(item.FullPath, candidate);
            return;
        }
        if (item.Kind == WidgetItemKind.PortableTodo)
        {
            await _host.RenameExternalTodoAsync(item.FullPath, candidate);
            return;
        }

        string oldRelativeName = item.RelativeName;
        string newRelativeName = Path.GetFileName(targetPath);
        int orderIndex = _definition.ItemOrder.FindIndex(value =>
            value.Equals(oldRelativeName, StringComparison.OrdinalIgnoreCase));
        await ShellFileOperations.RenameAsync(item.FullPath, newRelativeName, _hwnd);
        if (orderIndex >= 0) _definition.ItemOrder[orderIndex] = newRelativeName;
        try
        {
            if (orderIndex >= 0) await _host.SaveStateAsync();
        }
        catch
        {
            try
            {
                await ShellFileOperations.RenameAsync(targetPath, Path.GetFileName(item.FullPath), _hwnd);
                if (orderIndex >= 0) _definition.ItemOrder[orderIndex] = oldRelativeName;
            }
            catch (Exception rollbackError)
            {
                AppLogger.Error($"无法回滚文件项目重命名：{targetPath}", rollbackError);
            }
            throw;
        }
        await RefreshCatalogAsync(notifyUnsupported: false);
    }

    private async Task DeleteFileItemAsync(WidgetItem item)
    {
        try
        {
            if (IsDocumentItem(item) && !await _host.FlushPortableWindowAsync(item.FullPath))
                throw new IOException(AppStrings.Get(item.Kind == WidgetItemKind.PortableTodo
                    ? "TodoDragSaveFailed"
                    : "NoteDragSaveFailed"));
            await Task.Run(() =>
            {
                if (Directory.Exists(item.FullPath))
                {
                    FileSystem.DeleteDirectory(
                        item.FullPath,
                        UIOption.OnlyErrorDialogs,
                        RecycleOption.SendToRecycleBin,
                        UICancelOption.ThrowException);
                }
                else if (File.Exists(item.FullPath))
                {
                    FileSystem.DeleteFile(
                        item.FullPath,
                        UIOption.OnlyErrorDialogs,
                        RecycleOption.SendToRecycleBin,
                        UICancelOption.ThrowException);
                }
            });
            if (IsDocumentItem(item)) _host.ClosePortableWindowWithoutSave(item.FullPath);
            StartWatcher();
            await RefreshCatalogAsync(notifyUnsupported: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法将文件项目移入回收站：{item.FullPath}", ex);
            ShowMessage(AppStrings.Format("DeleteItemErrorFormat", item.Name, ex.Message), InfoBarSeverity.Error);
        }
    }

    private void ShowNoteContextMenu(FrameworkElement host, Guid noteId)
    {
        var rename = new MenuFlyoutItem { Text = AppStrings.Get("ContextRenameNote") };
        var delete = new MenuFlyoutItem { Text = AppStrings.Get("ContextDeleteNote") };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(rename, "RenameNoteMenuItem");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(delete, "DeleteNoteMenuItem");
        rename.Click += async (_, _) => await ShowRenameNoteDialogAsync(noteId);
        delete.Click += async (_, _) => await ShowDeleteNoteDialogAsync(noteId);
        MenuFlyout flyout = CreateOrganizerContextMenu();
        flyout.Items.Add(rename);
        flyout.Items.Add(delete);
        _shellContextMenuOpen = true;
        flyout.Closed += (_, _) =>
        {
            _shellContextMenuOpen = false;
        };
        try
        {
            flyout.ShowAt(host);
        }
        catch
        {
            _shellContextMenuOpen = false;
            RestoreContextMenuHost();
            throw;
        }
    }

    private async Task ShowRenameNoteDialogAsync(Guid noteId)
    {
        NoteDefinition? note = _definition.Notes.FirstOrDefault(item => item.Id == noteId);
        if (note is null) return;
        bool station = _definition.PlacementMode == OrganizerPlacementMode.Station;
        _overlayOpenCount++;
        if (station) _desktopLayer?.SetInputActivation(true);
        string acceptedName = note.Name;
        try
        {
            DisplayInfo display = IsDock ? GetRenameDialogDisplay()
                : DisplayPlacementService.GetDisplay(_definition.Position?.MonitorDevice);
            bool accepted = await OwnedDialogWindow.ShowTextInputAsync(
                _hwnd,
                display,
                _host,
                AppStrings.Get("NoteRenameTitle"),
                note.Name,
                AppStrings.Get("Rename"),
                AppStrings.Get("Cancel"),
                candidate =>
                {
                    acceptedName = candidate.Trim();
                    if (acceptedName.Length == 0) return AppStrings.Get("NoteNameRequired");
                    return OrganizerNoteRules.IsNameAvailable(
                        _definition.Notes.Where(item => item.Id != noteId).Select(item => item.Name),
                        acceptedName) ? null : AppStrings.Get("NoteNameDuplicate");
                });
            if (accepted) await _host.RenameNoteAsync(_definition.Id, noteId, acceptedName);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法重命名便签。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _overlayOpenCount = Math.Max(0, _overlayOpenCount - 1);
            if (station) _desktopLayer?.SetInputActivation(false);
            ResetStationPointerDelay();
        }
    }

    private async Task ShowDeleteNoteDialogAsync(Guid noteId)
    {
        NoteDefinition? note = _definition.Notes.FirstOrDefault(item => item.Id == noteId);
        if (note is null) return;
        bool station = _definition.PlacementMode == OrganizerPlacementMode.Station;
        _overlayOpenCount++;
        if (station) _desktopLayer?.SetInputActivation(true);
        try
        {
            DisplayInfo display = DisplayPlacementService.GetDisplay(_definition.Position?.MonitorDevice);
            bool accepted = await OwnedDialogWindow.ShowConfirmationAsync(
                _hwnd,
                display,
                _host,
                AppStrings.Get("NoteDeleteTitle"),
                AppStrings.Format("NoteDeleteMessageFormat", note.Name),
                AppStrings.Get("Delete"),
                AppStrings.Get("Cancel"));
            if (accepted) await _host.DeleteNoteAsync(_definition.Id, noteId);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法删除便签。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _overlayOpenCount = Math.Max(0, _overlayOpenCount - 1);
            if (station) _desktopLayer?.SetInputActivation(false);
            ResetStationPointerDelay();
        }
    }

    private void Item_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (IsCompactList) return; // The viewport owns logical row highlighting, including proxy/blank areas.
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse &&
            sender is Border host && !ReferenceEquals(host, _itemDragHost))
        {
            SetItemInteractionVisual(host, pressed: false);
        }
    }

    private void Item_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (IsCompactList) return;
        if (sender is Border host && !ReferenceEquals(host, _itemDragHost))
        {
            ResetItemInteractionVisual(host);
        }
    }

    private void Item_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border host) BeginItemPointerPress(host, e, host);
    }

    private void BeginItemPointerPress(Border host, PointerRoutedEventArgs e, UIElement captureOwner)
    {
        if (_fileRenameEdit is not null) return;
        if (e.Handled) return;
        if (TryHandleCanvasResizePress(e)) return;
        CloseDockToolTip();
        if (_itemReorderProbeRunning || !_expanded || _animating || _shellDragActive || _shellDropFinalizing || _itemReorderSession is not null ||
            host.Tag is not string relativeName)
        {
            if (_itemDragTraceEnabled)
                AppLogger.Info($"换序跟踪：忽略按下 probe={_itemReorderProbeRunning} expanded={_expanded} animating={_animating} shell={_shellDragActive} finalizing={_shellDropFinalizing} session={_itemReorderSession is not null}。");
            return;
        }
        PointerPoint point = e.GetCurrentPoint(ItemsRepeater);
        if (!point.Properties.IsLeftButtonPressed) return;
        int sourceIndex = IndexOfItem(relativeName);
        if (sourceIndex < 0) return;
        if (IsCompactList && e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) BeginCompactClick(host, e);
        SetItemInteractionVisual(host, pressed: true);
        if (_itemDragTraceEnabled) AppLogger.Info($"换序跟踪：按下 source={sourceIndex} pointer={e.Pointer.PointerId}。");

        NormalizeItemMotionsToLayout("NewPress");
        Point hostOrigin = host.TransformToVisual(ItemsRepeater).TransformPoint(new Point());
        _hoverDragOriginOffset = _hoverPressOffset is Point grab
            ? new Vector3((float)(point.Position.X - hostOrigin.X - grab.X), (float)(point.Position.Y - hostOrigin.Y - grab.Y), 0)
            : Vector3.Zero;
        _itemReorderSession = new ItemReorderSession(
            relativeName,
            sourceIndex,
            point.Position,
            _hoverPressOffset ?? new Point(point.Position.X - hostOrigin.X, point.Position.Y - hostOrigin.Y));
        _itemDragPressedAt = Stopwatch.GetTimestamp();
        _itemDragHost = host;
        _itemDragPointerId = e.Pointer.PointerId;
        _itemDragPointerType = e.Pointer.PointerDeviceType;
        _itemDragLastPointerPoint = e.GetCurrentPoint(host);
        _itemDragPointerInWindow = e.GetCurrentPoint(WindowRoot).Position;
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            UpdateCompactRowHighlight(e.GetCurrentPoint(ItemsScrollView).Position);
        // Keep native gesture recognition on the element that received the press.
        // Logical file identity still belongs to host; a drag transfers capture later.
        _itemPointerCaptureOwner = captureOwner;
        _itemCapturedPointer = e.Pointer;
        if (!captureOwner.CapturePointer(e.Pointer))
        {
            CancelItemReorder();
            return;
        }
        if (_itemDragPointerType != PointerDeviceType.Mouse)
        {
            _itemTouchHoldTimer.Stop();
            _itemTouchHoldTimer.Start();
        }
    }

    private void Item_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_itemReorderSession is not { } session || e.Pointer.PointerId != _itemDragPointerId) return;
        if (sender is Border host) _itemDragLastPointerPoint = e.GetCurrentPoint(host);
        _itemDragPointerInWindow = e.GetCurrentPoint(WindowRoot).Position;
        Point pointer = _itemDragPointerType == PointerDeviceType.Mouse && TryGetMousePointerContent(out Point mousePointer)
            ? mousePointer
            : e.GetCurrentPoint(ItemsRepeater).Position;
        session.Track(pointer);
        if (!session.IsActive)
        {
            if (_itemDragPointerType == PointerDeviceType.Mouse)
            {
                if (!session.TryActivate(pointer)) return;
                StartItemReorder();
                e.Handled = true;
                return;
            }
            else
            {
                double x = pointer.X - session.PressPointerContent.X;
                double y = pointer.Y - session.PressPointerContent.Y;
                if (x * x + y * y >= ItemReorderSession.ActivationThresholdDip * ItemReorderSession.ActivationThresholdDip)
                {
                    CancelItemReorder();
                }
                return;
            }
        }
        e.Handled = true;
    }

    private async void Item_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        await RunSafelyAsync(() => HandleItemPointerReleasedAsync(sender, e), "项目拖动释放处理失败");
    }

    private async Task HandleItemPointerReleasedAsync(object sender, PointerRoutedEventArgs e)
    {
        if (_itemReorderSession is not { } session || e.Pointer.PointerId != _itemDragPointerId) return;
        if (sender is Border releasedHost)
        {
            Point position = e.GetCurrentPoint(releasedHost).Position;
            bool pointerInside = position.X >= 0 && position.Y >= 0 &&
                position.X <= releasedHost.ActualWidth && position.Y <= releasedHost.ActualHeight;
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && pointerInside)
                SetItemInteractionVisual(releasedHost, pressed: false);
            else ResetItemInteractionVisual(releasedHost);
        }
        if (_itemDragTraceEnabled)
            AppLogger.Info($"换序跟踪：释放 source={session.SourceIndex} target={session.TargetIndex} state={session.State}。");
        if (IsCompactList && e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && session.State == ItemDragState.Pressed)
        {
            await CompleteCompactClickAsync(e);
            return;
        }
        if (session.IsActive && !session.IsNativeDragging)
        {
            e.Handled = true;
            if (_itemDragHost is { } host)
            {
                Point releasePoint = _itemDragPointerType == PointerDeviceType.Mouse && TryGetMousePointerContent(out Point mousePointer)
                    ? mousePointer
                    : e.GetCurrentPoint(ItemsRepeater).Position;
                UpdateOrganizerDragTarget(session, releasePoint, host.Width, host.Height);
            }
            await CommitItemReorderAsync(session);
        }
        else if (!session.IsNativeDragging)
        {
            WidgetItem? item = _items.FirstOrDefault(candidate =>
                candidate.RelativeName.Equals(session.RelativeName, StringComparison.OrdinalIgnoreCase));
            CancelItemReorder(preserveHover: UseHoverPresentation && session.State == ItemDragState.Pressed && _hoverWave.HasPointer);
            if (item is { Kind: WidgetItemKind.Organizer, OrganizerId: Guid } && sender is FrameworkElement host)
            {
                await OpenTaggedItemAsync(host);
                e.Handled = true;
            }
            else if (!IsCompactList && item is { Kind: WidgetItemKind.Note, NoteId: Guid noteId })
            {
                await OpenItemAsync(item, doubleTap: false);
                e.Handled = true;
            }
            else if (!IsCompactList && item?.Kind == WidgetItemKind.PortableNote)
            {
                await OpenItemAsync(item, doubleTap: false);
                e.Handled = true;
            }
            else if (!IsCompactList && item?.Kind == WidgetItemKind.PortableTodo)
            {
                await OpenItemAsync(item, doubleTap: false);
                e.Handled = true;
            }
        }
        else e.Handled = true;
    }

    private void Item_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        _compactClicks.Reset();
        if (sender is Border host) ResetItemInteractionVisual(host);
        if (_itemDragTraceEnabled) AppLogger.Info("换序跟踪：指针取消。");
        if (_itemReorderSession is null || _itemDragPointerId == 0 || e.Pointer.PointerId != _itemDragPointerId) return;
        if (_itemDragLanding || _shellPromotionPending || _shellDragActive) return;
        CancelItemReorder();
    }

    private void Item_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Border host) ResetItemInteractionVisual(host);
        if (_itemDragTraceEnabled) AppLogger.Info($"换序跟踪：捕获丢失 pointer={_itemDragPointerId}。");
        if (_itemDragPointerId != 0) CancelItemReorder();
    }

    private void ItemTouchHoldTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_itemReorderSession is not { IsActive: false } session || _itemDragHost is null) return;
        session.Activate(session.LatestPointerContent);
        StartItemReorder();
    }

    private void StartItemReorder()
    {
        if (_itemReorderSession is not { IsActive: true } session || _itemDragHost is null) return;
        _compactClicks.Reset();
        // Keep pointer capture on the element that received PointerPressed (the hover
        // proxy in Dock/CompactList or _itemDragHost in icon mode): releasing proxy capture
        // during PointerMoved and re-capturing on _itemDragHost fails in WinUI 3 and cancels
        // the drag. HideHoverProxy keeps the active capture proxy hit-testable (at Opacity 0)
        // until StopItemDragInput releases capture.
        ResetHoverWave();
        BeginNoteDragPreparation(session);
        StopSmoothScrollRendering();
        double offset = ItemsScrollView.VerticalOffset;
        _itemDragScroll = new(offset, offset, 0, 0);
        if (IsCompactList) _compactListScrollState = _itemDragScroll;
        else _gridScrollState = _itemDragScroll;
        _itemTouchHoldTimer.Stop();
        ResetGapTransitionState();
        _itemReorderUsesAnimations = UseCustomAnimations;
        _gapTransitionRevision = session.PreviewRevision;
        _gapMaterializedRevision = session.PreviewRevision;
        _itemDragIdentityWarnings.Clear();
        _itemDragLanding = false;
        ResetItemContentTransform(_itemDragHost);
        _itemDragHost.Background = _draggedItemBrush;
        Canvas.SetZIndex(_itemDragHost, 1000);
        _itemDragHost.CenterPoint = new Vector3((float)(_itemDragHost.ActualWidth / 2), (float)(_itemDragHost.ActualHeight / 2), 0);
        ItemMotionState draggedMotion = GetItemMotion(_itemDragHost);
        draggedMotion.ScaleTarget = _itemReorderUsesAnimations ? new Vector3(1.06f, 1.06f, 1) : Vector3.One;
        draggedMotion.Scale = draggedMotion.ScaleTarget;
        draggedMotion.ScaleVelocity = Vector3.Zero;
        _itemDragHost.Scale = draggedMotion.Scale;
        _itemDragLastFrame = Stopwatch.GetTimestamp();
        if (!_itemDragRenderingSubscribed)
        {
            CompositionTarget.Rendering += ItemDragRendering;
            _itemDragRenderingSubscribed = true;
        }
        TrySetItemDragClockBoost(true);
        StartItemDragBoundaryHook();
        ApplyAllProvisionalItemVisuals(animate: false);
        if (_hoverDragOriginOffset != Vector3.Zero)
        {
            Vector3 position = _hoverDragOriginOffset + new Vector3(
                (float)(session.LatestPointerContent.X - session.PressPointerContent.X),
                (float)(session.LatestPointerContent.Y - session.PressPointerContent.Y), 0);
            draggedMotion.Translation = draggedMotion.TranslationTarget = position;
            _itemDragHost.Translation = position;
        }
    }

    private void ItemDragRendering(object? sender, object args)
    {
        if (IsDock) UpdateDockInputRegion();
        if (_itemReorderSession is not { IsActive: true } session || _itemDragHost is null) return;

        long now = Stopwatch.GetTimestamp();
        double seconds = _itemDragLastFrame == 0 ? 0 : Math.Clamp(Stopwatch.GetElapsedTime(_itemDragLastFrame, now).TotalSeconds, 0, 1d / 20);
        _itemDragLastFrame = now;
        if (_gapTransitionCompleting)
        {
            if (!StepGapTransition(session, now)) _gapTransitionSettled?.TrySetResult();
            return;
        }
        if (_itemDragLanding)
        {
            bool settled = StepItemMotions(seconds, directDragHost: null);
            if (settled) _itemMotionSettled?.TrySetResult();
            return;
        }

        double scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d);
        Point viewportOrigin = ItemsScrollView.TransformToVisual(WindowRoot).TransformPoint(new Point());
        Point pointerInWindow;
        if (_itemDragPointerType == PointerDeviceType.Mouse)
        {
            if (!NativeMethods.GetCursorPos(out NativeMethods.POINT cursor)) return;
            if (Volatile.Read(ref _itemIconDragBoundary)?.IsFullyOutside(cursor.X, cursor.Y) == true)
            {
                TryPostItemExternalDragPromotion();
                return;
            }
            if (!NativeMethods.ScreenToClient(_hwnd, ref cursor)) return;
            pointerInWindow = new(cursor.X / scale, cursor.Y / scale);
        }
        else
        {
            pointerInWindow = _itemDragPointerInWindow;
            NativeMethods.POINT origin = default;
            if (NativeMethods.ClientToScreen(_hwnd, ref origin) &&
                Volatile.Read(ref _itemIconDragBoundary)?.IsFullyOutside(
                    origin.X + pointerInWindow.X * scale, origin.Y + pointerInWindow.Y * scale) == true)
            {
                TryPostItemExternalDragPromotion();
                return;
            }
        }
        Point pointerInViewport = new(pointerInWindow.X - viewportOrigin.X, pointerInWindow.Y - viewportOrigin.Y);
        ApplyItemDragAutoScroll(pointerInViewport, seconds);
        Point pointerContent = WindowRoot.TransformToVisual(ItemsRepeater).TransformPoint(pointerInWindow);
        UpdateOrganizerDragTarget(session, pointerContent, Math.Max(1, _itemDragHost.Width), Math.Max(1, _itemDragHost.Height));
        bool transitionRunning = StepGapTransition(session, now);
        if (!transitionRunning) EnsureGapPreviewMaterialized(session);

        ItemMotionState draggedMotion = GetItemMotion(_itemDragHost);
        Vector3 nextTranslation = new(
            (float)(pointerContent.X - session.PressPointerContent.X) + _hoverDragOriginOffset.X,
            (float)(pointerContent.Y - session.PressPointerContent.Y) + _hoverDragOriginOffset.Y,
            16);
        if (seconds > 0) draggedMotion.TranslationVelocity = (nextTranslation - draggedMotion.Translation) / (float)seconds;
        draggedMotion.Translation = nextTranslation;
        draggedMotion.TranslationTarget = nextTranslation;
        _itemDragHost.Translation = nextTranslation;
    }

    private bool TryGetMousePointerContent(out Point pointerContent)
    {
        pointerContent = default;
        if (!NativeMethods.GetCursorPos(out NativeMethods.POINT cursor) ||
            !NativeMethods.ScreenToClient(_hwnd, ref cursor)) return false;

        double scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d);
        Point repeaterOrigin = ItemsRepeater.TransformToVisual(WindowRoot).TransformPoint(new Point());
        pointerContent = new Point(
            cursor.X / scale - repeaterOrigin.X,
            cursor.Y / scale - repeaterOrigin.Y);
        return true;
    }

    private void StartItemDragBoundaryHook()
    {
        StopItemDragBoundaryHook();
        if (!TryGetLogicalWindowRect(out NativeMethods.RECT window)) return;
        _itemDragBoundaryBounds = window;
        if (_itemDragHost is not { } host || _itemReorderSession is not { } session ||
            FindItemPart<Grid>(host, "ItemIconContainer") is not { } icon) return;
        Rect iconBounds = icon.TransformToVisual(host).TransformBounds(new Rect(0, 0, icon.ActualWidth, icon.ActualHeight));
        Volatile.Write(ref _itemIconDragBoundary, IconDragBoundary.Create(window, iconBounds,
            new Point(host.ActualWidth / 2, host.ActualHeight / 2), host.Scale.X,
            session.GrabOffset, Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d)));
        DragMessageRelay.Reset(ref _itemDragOleMouseMovePending, ref _itemDragLastOleMouseMoveForwardedAt);
        Volatile.Write(ref _itemDragBoundaryPromotionPosted, 0);
        Interlocked.Exchange(ref _itemDragBoundaryDetectedAt, 0);

        Volatile.Write(ref _itemDragBoundaryArmed, 1);
        if (_itemDragPointerType != PointerDeviceType.Mouse) return;
        if (!EnsureItemDragBoundaryHook())
        {
            AppLogger.Info("项目外拖钩子不可用，将使用渲染循环边界检测。");
            return;
        }
        if (_itemDragTraceEnabled)
            AppLogger.Info($"换序跟踪：边界钩子 hwnd=0x{_itemDragBoundaryHook.ToInt64():X} " +
                $"bounds={_itemDragBoundaryBounds.Left},{_itemDragBoundaryBounds.Top},{_itemDragBoundaryBounds.Right},{_itemDragBoundaryBounds.Bottom}。");
    }

    private bool EnsureItemDragBoundaryHook()
    {
        Thread? existingThread = _itemDragBoundaryHookThread;
        if (existingThread is not null && existingThread.IsAlive && _itemDragBoundaryHook != IntPtr.Zero) return true;
        if (existingThread is not null)
        {
            ShutdownItemDragBoundaryHook();
            if (_itemDragBoundaryHookThread is not null)
            {
                AppLogger.Error("上一个项目外拖边界钩子仍在退出，本次不再重复安装。");
                return false;
            }
        }

        _itemDragBoundaryHookReady.Reset();
        Volatile.Write(ref _itemDragBoundaryHookStopRequested, 0);
        _itemDragBoundaryHookThread = new Thread(ItemDragBoundaryHookThreadMain)
        {
            IsBackground = true,
            Name = "TuckPane.ItemDragBoundary"
        };
        _itemDragBoundaryHookThread.Start();
        AppLogger.Performance("item-drag-hook install queued");
        return false;
    }

    private void ItemDragBoundaryHookThreadMain()
    {
        try
        {
            Volatile.Write(ref _itemDragBoundaryHookThreadId, NativeMethods.GetCurrentThreadId());
            if (Volatile.Read(ref _itemDragBoundaryHookStopRequested) != 0) return;
            _itemDragBoundaryHook = NativeMethods.SetWindowsHookEx(
                NativeMethods.WH_MOUSE_LL,
                _itemDragBoundaryHookProc,
                NativeMethods.GetModuleHandle(null),
                0);
            _itemDragBoundaryHookReady.Set();
            if (_itemDragBoundaryHook == IntPtr.Zero ||
                Volatile.Read(ref _itemDragBoundaryHookStopRequested) != 0) return;
            while (Volatile.Read(ref _itemDragBoundaryHookStopRequested) == 0 &&
                   NativeMethods.GetMessage(out _, IntPtr.Zero, 0, 0) > 0) { }
        }
        finally
        {
            IntPtr hook = Interlocked.Exchange(ref _itemDragBoundaryHook, IntPtr.Zero);
            if (hook != IntPtr.Zero) _ = NativeMethods.UnhookWindowsHookEx(hook);
            Volatile.Write(ref _itemDragBoundaryHookThreadId, 0);
            Interlocked.CompareExchange(ref _itemDragBoundaryHookThread, null, Thread.CurrentThread);
            _itemDragBoundaryHookReady.Set();
        }
    }

    private IntPtr ItemDragBoundaryHookProc(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            int mouseMessage = wParam.ToInt32();
            NativeMethods.MSLLHOOKSTRUCT? hookData = code >= 0 &&
                mouseMessage is NativeMethods.WM_MOUSEMOVE or NativeMethods.WM_LBUTTONUP
                    ? Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam)
                    : null;
            if (code >= 0 && mouseMessage == NativeMethods.WM_MOUSEMOVE &&
                Volatile.Read(ref _itemDragBoundaryArmed) != 0 &&
                hookData is { } data &&
                Volatile.Read(ref _itemIconDragBoundary)?.IsFullyOutside(data.Point.X, data.Point.Y) == true)
            {
                TryPostItemExternalDragPromotion();
            }

            bool shouldForwardToOle = mouseMessage == NativeMethods.WM_LBUTTONUP ||
                mouseMessage == NativeMethods.WM_MOUSEMOVE && Volatile.Read(ref _shellDragActive) && ShouldForwardOleMouseMove();
            if (code >= 0 && Volatile.Read(ref _itemDragBoundaryPromotionPosted) != 0 && shouldForwardToOle &&
                hookData is { } dataToForward)
            {
                NativeMethods.POINT clientPoint = dataToForward.Point;
                if (!NativeMethods.ScreenToClient(_hwnd, ref clientPoint))
                {
                    if (mouseMessage == NativeMethods.WM_MOUSEMOVE)
                        DragMessageRelay.Complete(ref _itemDragOleMouseMovePending);
                }
                else
                {
                    uint keyState = mouseMessage == NativeMethods.WM_MOUSEMOVE
                        ? GetForwardedMouseKeyState()
                        : 0u;
                    bool posted = NativeMethods.PostMessage(
                        _hwnd,
                        (uint)mouseMessage,
                        new UIntPtr(keyState),
                        DragMessageRelay.PackClientPosition(clientPoint));
                    if (!posted && mouseMessage == NativeMethods.WM_MOUSEMOVE)
                        DragMessageRelay.Complete(ref _itemDragOleMouseMovePending);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("项目外拖边界钩子处理失败。", ex);
            DragMessageRelay.Complete(ref _itemDragOleMouseMovePending);
        }
        return NativeMethods.CallNextHookEx(_itemDragBoundaryHook, code, wParam, lParam);
    }

    private static uint GetForwardedMouseKeyState()
    {
        const int VkRButton = 0x02;
        const int VkMButton = 0x04;
        const int VkShift = 0x10;
        uint state = NativeMethods.MK_LBUTTON;
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0) state |= 0x0008;
        if ((NativeMethods.GetAsyncKeyState(VkShift) & 0x8000) != 0) state |= 0x0004;
        if ((NativeMethods.GetAsyncKeyState(VkRButton) & 0x8000) != 0) state |= 0x0002;
        if ((NativeMethods.GetAsyncKeyState(VkMButton) & 0x8000) != 0) state |= 0x0010;
        return state;
    }

    private void TryPostItemExternalDragPromotion()
    {
        if (Volatile.Read(ref _itemDragBoundaryArmed) == 0 ||
            Interlocked.Exchange(ref _itemDragBoundaryPromotionPosted, 1) != 0) return;
        if (_itemDragTraceEnabled) AppLogger.Info("换序跟踪：命中画布边界。");
        Interlocked.Exchange(ref _itemDragBoundaryDetectedAt, Stopwatch.GetTimestamp());
        if (NativeMethods.PostMessage(
                _hwnd,
                NativeMethods.WM_APP_START_ITEM_EXTERNAL_DRAG,
                UIntPtr.Zero,
                IntPtr.Zero)) return;
        Volatile.Write(ref _itemDragBoundaryPromotionPosted, 0);
        AppLogger.Error("无法投递项目外拖启动消息。");
    }

    private bool ShouldForwardOleMouseMove()
    {
        return DragMessageRelay.TryReserve(
            ref _itemDragOleMouseMovePending,
            ref _itemDragLastOleMouseMoveForwardedAt,
            Stopwatch.GetTimestamp(),
            OleMouseMoveMinimumTicks);
    }

    private void StopItemDragBoundaryHook()
    {
        Volatile.Write(ref _itemDragBoundaryArmed, 0);
        Volatile.Write(ref _itemIconDragBoundary, null);
        Volatile.Write(ref _itemDragBoundaryPromotionPosted, 0);
        DragMessageRelay.Reset(ref _itemDragOleMouseMovePending, ref _itemDragLastOleMouseMoveForwardedAt);
    }

    private void ShutdownItemDragBoundaryHook()
    {
        StopItemDragBoundaryHook();
        Volatile.Write(ref _itemDragBoundaryHookStopRequested, 1);
        Thread? hookThread = _itemDragBoundaryHookThread;
        if (hookThread is null) return;

        uint threadId = Volatile.Read(ref _itemDragBoundaryHookThreadId);
        if (threadId != 0 && !NativeMethods.PostThreadMessage(threadId, NativeMethods.WM_QUIT, UIntPtr.Zero, IntPtr.Zero))
            AppLogger.Error("无法通知项目外拖边界钩子线程退出。");

        if (hookThread == Thread.CurrentThread)
        {
            AppLogger.Error("项目外拖边界钩子线程不能等待自身退出。");
            return;
        }
        // Do not synchronously Join from the UI thread. The hook thread owns
        // its message loop and will unhook itself after processing WM_QUIT.
        AppLogger.Performance("item-drag-hook shutdown queued");
    }

    private void ApplyItemDragAutoScroll(Point pointerInViewport, double seconds)
    {
        if (IsDock || _itemDragPointerId == 0 || _shellPromotionPending || _shellDragActive) return;
        double delta = pointerInViewport.X >= 0 && pointerInViewport.X <= ItemsScrollView.ActualWidth
            ? OrganizerScrollMath.DragEdgeDelta(pointerInViewport.Y, ItemsScrollView.ActualHeight, seconds)
            : 0;
        _itemDragScroll = OrganizerScrollMath.QueueTarget(_itemDragScroll, delta, ItemsScrollView.ScrollableHeight);
        if (_itemDragScroll.TargetOffset == _itemDragScroll.CurrentOffset) return;
        _itemDragScroll = _itemDragScroll with { CurrentOffset = _itemDragScroll.TargetOffset };
        ItemsScrollView.ScrollTo(0, _itemDragScroll.TargetOffset, _immediateScrollOptions);
    }

    private void UpdateOrganizerDragTarget(ItemReorderSession session, Point point, double width, double height)
    {
        double gap = GetItemLayoutGapDip();
        int columns = GetItemLayoutColumnCount();
        if (IsDock || IsCompactList || _host.State.GlobalSettings.AutoFillIconRows)
        {
            session.UpdateTarget(point, width, height, gap, columns, _items.Count);
            return;
        }
        if (_items.Count == 0 || session.IsSealed) return;
        IconRowTarget target = IconRowLayout.HitTest(_rowLayout.Rows, point.X, point.Y, width, height, gap);
        session.UpdateRowTarget(point, _rowLayout.Rows, columns, target);
        if (!target.NewRow) { RowInsertionLine.Visibility = Visibility.Collapsed; return; }
        Point origin = ItemsRepeater.TransformToVisual(ExpandedContentLayer).TransformPoint(new Point());
        Point viewport = ItemsScrollView.TransformToVisual(ExpandedContentLayer).TransformPoint(new Point());
        double y = Math.Clamp(origin.Y + target.Row * (height + gap) - gap / 2,
            viewport.Y, viewport.Y + Math.Max(0, ItemsScrollView.ActualHeight - 2));
        RowInsertionLine.Width = ItemsScrollView.ActualWidth;
        RowInsertionLine.Translation = new Vector3((float)origin.X, (float)y, 0);
        RowInsertionLine.Visibility = Visibility.Visible;
    }

    private void ApplyAllProvisionalItemVisuals(bool animate)
    {
        _realizedItemHosts.CopyHostsTo(_realizedHostScratch);
        foreach (Border host in _realizedHostScratch)
        {
            if (TryGetRealizedItemIndex(host, out int index)) ApplyProvisionalItemVisual(host, index, animate);
        }
        _realizedHostScratch.Clear();
    }

    private bool TryGetRealizedItemIndex(Border host, out int index)
    {
        index = ItemsRepeater.GetElementIndex(host);
        return TryGetRealizedItemHost(index, out Border registeredHost) && ReferenceEquals(host, registeredHost);
    }

    private void ApplyProvisionalItemVisual(Border host, int index, bool animate)
    {
        if (ApplyIncomingDockVisual(host, index, animate)) return;
        if (_itemReorderSession is not { IsActive: true } session || index == session.SourceIndex) return;
        Vector2 target;
        if (_gapTransitionFrom is { } from && _gapTransitionTo is { } to &&
            index < from.Length && index < to.Length)
        {
            target = GridGapTransitionMath.GetTranslation(
                index,
                from[index],
                to[index],
                GetItemLayoutColumnCount(),
                Math.Max(1, host.Width),
                Math.Max(1, host.Height),
                GetItemLayoutGapDip(),
                GridGapTransitionMath.GetProgress(Stopwatch.GetElapsedTime(_gapTransitionStartedAt)));
        }
        else
        {
            target = session.GetSlotTranslation(
                index,
                GetItemLayoutColumnCount(),
                Math.Max(1, host.Width),
                Math.Max(1, host.Height),
                GetItemLayoutGapDip());
        }
        Vector3 translation = new(target, 0);
        ItemMotionState motion = GetItemMotion(host);
        motion.Translation = translation;
        motion.TranslationTarget = translation;
        motion.TranslationVelocity = Vector3.Zero;
        motion.Scale = Vector3.One;
        motion.ScaleTarget = Vector3.One;
        motion.ScaleVelocity = Vector3.Zero;
        host.Translation = translation;
        host.Scale = Vector3.One;
    }

    private bool StartGapTransitionIfReady(ItemReorderSession session, long now)
    {
        if (_gapTransitionFrom is not null) return true;
        if (!session.TryBeginPreviewTransition(_items.Count, out int[] from, out int[] to)) return false;
        _gapTransitionFrom = from;
        _gapTransitionTo = to;
        _gapTransitionStartedAt = now;
        _gapTransitionRevision = session.PreviewRevision;
        if (_itemDragTraceEnabled)
            AppLogger.Info($"换序跟踪：预览开始 revision={_gapTransitionRevision} target={session.TargetIndex}。");
        if (_itemReorderUsesAnimations) return true;
        ApplyGapTransitionFrame(1);
        _gapMaterializedRevision = _gapTransitionRevision;
        _gapTransitionFrom = null;
        _gapTransitionTo = null;
        _gapTransitionStartedAt = 0;
        return false;
    }

    private bool StepGapTransition(ItemReorderSession session, long now)
    {
        if (_gapTransitionFrom is null && !StartGapTransitionIfReady(session, now)) return false;
        double progress = GridGapTransitionMath.GetProgress(Stopwatch.GetElapsedTime(_gapTransitionStartedAt, now));
        ApplyGapTransitionFrame(progress);
        if (progress < 1) return true;

        _gapMaterializedRevision = _gapTransitionRevision;
        if (_itemDragTraceEnabled)
            AppLogger.Info($"换序跟踪：预览完成 revision={_gapMaterializedRevision} target={session.TargetIndex}。");
        _gapTransitionFrom = null;
        _gapTransitionTo = null;
        _gapTransitionStartedAt = 0;
        return StartGapTransitionIfReady(session, now);
    }

    private void EnsureGapPreviewMaterialized(ItemReorderSession session)
    {
        if (_gapTransitionFrom is not null || _gapMaterializedRevision == session.PreviewRevision) return;
        ApplyAllProvisionalItemVisuals(animate: false);
        _gapMaterializedRevision = session.PreviewRevision;
        if (_itemDragTraceEnabled)
            AppLogger.Info($"换序跟踪：预览收敛 revision={_gapMaterializedRevision} target={session.TargetIndex}。");
    }

    private void ApplyGapTransitionFrame(double progress)
    {
        if (_itemReorderSession is not { } session || _gapTransitionFrom is not { } from || _gapTransitionTo is not { } to) return;
        int columns = GetItemLayoutColumnCount();
        double gap = GetItemLayoutGapDip();
        _realizedItemHosts.CopyHostsTo(_realizedHostScratch);
        foreach (Border host in _realizedHostScratch)
        {
            if (!TryGetRealizedItemIndex(host, out int index) ||
                index == session.SourceIndex || index >= from.Length || index >= to.Length) continue;
            ItemMotionState motion = GetItemMotion(host);
            Vector2 value = GridGapTransitionMath.GetTranslation(
                index,
                from[index],
                to[index],
                columns,
                Math.Max(1, host.Width),
                Math.Max(1, host.Height),
                gap,
                progress);
            Vector3 translation = new(value, 0);
            if (motion.Translation != translation) host.Translation = translation;
            if (motion.Scale != Vector3.One) host.Scale = Vector3.One;
            motion.Translation = translation;
            motion.TranslationTarget = motion.Translation;
            motion.TranslationVelocity = Vector3.Zero;
            motion.Scale = Vector3.One;
            motion.ScaleTarget = Vector3.One;
            motion.ScaleVelocity = Vector3.Zero;
        }
        _realizedHostScratch.Clear();
    }

    private ItemMotionState GetItemMotion(Border host)
    {
        if (_itemMotionStates.TryGetValue(host, out ItemMotionState? motion)) return motion;
        motion = new ItemMotionState
        {
            Translation = host.Translation,
            TranslationTarget = host.Translation,
            Scale = host.Scale,
            ScaleTarget = host.Scale
        };
        _itemMotionStates.Add(host, motion);
        return motion;
    }

    private void ResetItemMotion(Border host)
    {
        ItemMotionState motion = GetItemMotion(host);
        motion.Translation = Vector3.Zero;
        motion.TranslationTarget = Vector3.Zero;
        motion.TranslationVelocity = Vector3.Zero;
        motion.Scale = Vector3.One;
        motion.ScaleTarget = Vector3.One;
        motion.ScaleVelocity = Vector3.Zero;
        host.Translation = Vector3.Zero;
        host.Scale = Vector3.One;
    }

    private bool StepItemMotions(double seconds, Border? directDragHost)
    {
        if (!_itemReorderUsesAnimations)
        {
            foreach ((Border host, ItemMotionState motion) in _itemMotionStates)
            {
                if (ReferenceEquals(host, directDragHost)) continue;
                motion.Translation = motion.TranslationTarget;
                motion.TranslationVelocity = Vector3.Zero;
                motion.Scale = motion.ScaleTarget;
                motion.ScaleVelocity = Vector3.Zero;
                host.Translation = motion.Translation;
                host.Scale = motion.Scale;
            }
            return true;
        }

        bool settled = true;
        foreach ((Border host, ItemMotionState motion) in _itemMotionStates)
        {
            if (!IsFinite(motion.Translation) || !IsFinite(motion.TranslationTarget) || !IsFinite(motion.TranslationVelocity))
            {
                motion.Translation = Vector3.Zero;
                motion.TranslationTarget = Vector3.Zero;
                motion.TranslationVelocity = Vector3.Zero;
            }
            if (!IsFinite(motion.Scale) || !IsFinite(motion.ScaleTarget) || !IsFinite(motion.ScaleVelocity))
            {
                motion.Scale = Vector3.One;
                motion.ScaleTarget = Vector3.One;
                motion.ScaleVelocity = Vector3.Zero;
            }
            if (!ReferenceEquals(host, directDragHost))
            {
                settled &= ItemMotionMath.StepCriticalSpring(ref motion.Translation, ref motion.TranslationVelocity, motion.TranslationTarget, seconds);
                host.Translation = motion.Translation;
            }
            settled &= ItemMotionMath.StepCriticalSpring(ref motion.Scale, ref motion.ScaleVelocity, motion.ScaleTarget, seconds);
            host.Scale = motion.Scale;
        }
        return settled;
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private async Task CompleteGapTransitionsAsync(ItemReorderSession session)
    {
        _gapTransitionCompleting = true;
        _gapTransitionSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long now = Stopwatch.GetTimestamp();
        if (!StepGapTransition(session, now))
        {
            EnsureGapPreviewMaterialized(session);
            _gapTransitionSettled.TrySetResult();
        }
        Task completed = await Task.WhenAny(_gapTransitionSettled.Task, Task.Delay(180));
        if (completed != _gapTransitionSettled.Task && ReferenceEquals(_itemReorderSession, session))
            CompleteGapTransitionsImmediately(session);
        _gapTransitionSettled = null;
        _gapTransitionCompleting = false;
    }

    private void CompleteGapTransitionsImmediately(ItemReorderSession session)
    {
        if (_gapTransitionFrom is not null)
        {
            ApplyGapTransitionFrame(1);
            _gapMaterializedRevision = _gapTransitionRevision;
            _gapTransitionFrom = null;
            _gapTransitionTo = null;
            _gapTransitionStartedAt = 0;
        }
        while (session.TryBeginPreviewTransition(_items.Count, out int[] from, out int[] to))
        {
            _gapTransitionFrom = from;
            _gapTransitionTo = to;
            _gapTransitionRevision = session.PreviewRevision;
            ApplyGapTransitionFrame(1);
            _gapMaterializedRevision = _gapTransitionRevision;
            _gapTransitionFrom = null;
            _gapTransitionTo = null;
        }
        _gapTransitionStartedAt = 0;
        EnsureGapPreviewMaterialized(session);
        _gapTransitionSettled?.TrySetResult();
    }

    private void ResetGapTransitionState()
    {
        RowInsertionLine.Visibility = Visibility.Collapsed;
        _gapTransitionFrom = null;
        _gapTransitionTo = null;
        _gapTransitionStartedAt = 0;
        _gapTransitionRevision = 0;
        _gapMaterializedRevision = 0;
        _gapTransitionCompleting = false;
        _gapTransitionSettled?.TrySetCanceled();
        _gapTransitionSettled = null;
    }

    private async Task CommitItemReorderAsync(ItemReorderSession session, bool nativeDrop = false)
    {
        try
        {
        if (_itemDragTraceEnabled) AppLogger.Info($"换序跟踪：开始提交 {session.SourceIndex}->{session.TargetIndex}。");
        StopItemDragInput(keepRendering: true);
        if (!nativeDrop) await CompleteGapTransitionsAsync(session);
        if (!ReferenceEquals(_itemReorderSession, session)) return;
        int[] visualIndices = session.SealVisualIndices(_items.Count);
        _itemDragLanding = true;
        if (!nativeDrop && _itemDragHost is { } draggedHost)
        {
            Vector2 target = session.GetSlotTranslation(
                session.SourceIndex,
                GetItemLayoutColumnCount(),
                Math.Max(1, draggedHost.Width),
                Math.Max(1, draggedHost.Height),
                GetItemLayoutGapDip());
            if (_itemReorderUsesAnimations)
            {
                ItemMotionState motion = GetItemMotion(draggedHost);
                motion.TranslationTarget = new Vector3(target, 0);
                motion.ScaleTarget = Vector3.One;
                _itemMotionSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                await Task.WhenAny(_itemMotionSettled.Task, Task.Delay(260));
            }
        }
        if (!ReferenceEquals(_itemReorderSession, session)) return;

        StopItemDragInput(keepRendering: false);
        session.BeginCommit();
        if (nativeDrop) MaterializeNativeSourceAtTarget(session);
        Dictionary<string, Point>? visualPositions = _itemReorderUsesAnimations ? CaptureRealizedItemPositions() : null;
        ResetItemDragVisuals();
        List<int>? previewRows = session.PreviewRows;
        bool changed = previewRows is not null && !_definition.IconRowCounts.SequenceEqual(previewRows);
        for (int original = 0; original < visualIndices.Length; original++)
        {
            if (visualIndices[original] == original) continue;
            changed = true;
            break;
        }
        if (changed)
        {
            int preparedBeforeCommit = _itemElementsPrepared;
            int clearedBeforeCommit = _itemElementsCleared;
            WidgetItem[] originalItems = _items.ToArray();
            var desiredItems = new WidgetItem?[originalItems.Length];
            for (int original = 0; original < originalItems.Length; original++)
                desiredItems[visualIndices[original]] = originalItems[original];
            if (desiredItems.Any(item => item is null)) throw new InvalidOperationException("The gap preview is not a complete permutation.");
            WidgetItem[] desired = desiredItems.Select(item => item!).ToArray();
            List<string> previousOrder = _definition.ItemOrder.ToList();
            List<int> previousRows = _definition.IconRowCounts;
            if (previewRows is not null) _definition.IconRowCounts = previewRows;
            _definition.ItemOrder = desired.Select(item => item.RelativeName).ToList();
            try
            {
                await _host.SaveStateAsync();
            }
            catch
            {
                _definition.ItemOrder = previousOrder;
                _definition.IconRowCounts = previousRows;
                throw;
            }
            var realizedSlots = new Border?[originalItems.Length];
            for (int slot = 0; slot < originalItems.Length; slot++)
            {
                if (TryGetRealizedItemHost(originalItems[slot].RelativeName, out Border host)) realizedSlots[slot] = host;
            }
            int[] affectedSlots = Enumerable.Range(0, visualIndices.Length)
                .Where(index => visualIndices[index] != index)
                .ToArray();
            bool canRotateRealizedContent = affectedSlots.All(slot => realizedSlots[slot]?.Child is not null);
            var originalContent = new UIElement?[originalItems.Length];

            _itemCollectionMoveInProgress = true;
            try
            {
                if (canRotateRealizedContent)
                {
                    foreach (int slot in affectedSlots)
                    {
                        UnregisterHoverItem(realizedSlots[slot]!);
                        originalContent[slot] = realizedSlots[slot]!.Child;
                        realizedSlots[slot]!.Child = null;
                    }
                    foreach (int original in affectedSlots)
                    {
                        Border destination = realizedSlots[visualIndices[original]]!;
                        destination.Child = originalContent[original];
                        RegisterHoverItem(destination);
                    }
                    // Rotating Child subtrees changes which Image/Fallback/TextBlock each Border
                    // owns. Evict stale ItemParts so subsequent PrepareItemElement calls resolve
                    // the moved controls instead of clearing another slot's icon.
                    foreach (int slot in affectedSlots) _itemParts.Remove(realizedSlots[slot]!);
                }
                foreach (Border? host in realizedSlots)
                {
                    if (host is not null) _realizedItemHosts.Unregister(host);
                }
                _ = CatalogCollectionSync.ApplyReorderInPlace(_items, desired);
                for (int slot = 0; slot < realizedSlots.Length; slot++)
                {
                    if (realizedSlots[slot] is not { } host) continue;
                    WidgetItem item = _items[slot];
                    _realizedItemHosts.Register(item.RelativeName, host);
                    host.Tag = item.RelativeName;
                    SetItemToolTip(host, IsDock || IsDocumentItem(item) || item.Kind == WidgetItemKind.Organizer ? item.Name : item.FullPath);
                    if (!canRotateRealizedContent && affectedSlots.Contains(slot)) PrepareReorderedItemIdentity(host, item);
                }
                _animationTrace?.Metrics.RecordWork(AnimationTraceWork.UpdateLayout);
                if (previewRows is not null) ConfigureItemsLayout(updateItems: false);
                ItemsRepeater.UpdateLayout();
                if (visualPositions is not null) ApplyFlipFromCapturedPositions(visualPositions);
            }
            finally
            {
                _itemCollectionMoveInProgress = false;
            }
            _host.NotifyOrganizerPreviewChanged(_definition.Id);
            if (_itemDragTraceEnabled)
                AppLogger.Info($"换序跟踪：宿主生命周期 prepared={_itemElementsPrepared - preparedBeforeCommit} " +
                    $"cleared={_itemElementsCleared - clearedBeforeCommit}。");
        }
        session.MarkOutcome(ItemDragState.Committed);
        FinishItemReorderSession();
        if (_itemDragTraceEnabled) AppLogger.Info($"换序跟踪：提交完成 {session.SourceIndex}->{session.TargetIndex}。");
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_itemReorderSession, session))
            {
                session.MarkOutcome(ItemDragState.Cancelled);
                StopItemDragInput(keepRendering: false);
                ResetItemDragVisuals();
                FinishItemReorderSession();
            }
            AppLogger.Error("保存项目换序失败。", ex);
            ShowMessage(AppStrings.Get("SaveConfigurationError"), InfoBarSeverity.Warning);
        }
    }

    private Dictionary<string, Point> CaptureRealizedItemPositions()
    {
        var positions = new Dictionary<string, Point>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < _items.Count; index++)
        {
            if (TryGetRealizedItemHost(index, out Border host))
                positions[_items[index].RelativeName] = host.TransformToVisual(ItemsRepeater).TransformPoint(new Point());
        }
        return positions;
    }

    private void ApplyFlipFromCapturedPositions(IReadOnlyDictionary<string, Point> positions)
    {
        bool animated = false;
        for (int index = 0; index < _items.Count; index++)
        {
            string relativeName = _items[index].RelativeName;
            if (!TryGetRealizedItemHost(relativeName, out Border host) ||
                !positions.TryGetValue(relativeName, out Point before)) continue;
            Point after = host.TransformToVisual(ItemsRepeater).TransformPoint(new Point());
            Vector3 inverse = new((float)(before.X - after.X), (float)(before.Y - after.Y), 0);
            if (inverse.LengthSquared() < .01f) continue;
            ItemMotionState motion = GetItemMotion(host);
            motion.Translation = inverse;
            motion.TranslationVelocity = Vector3.Zero;
            motion.TranslationTarget = Vector3.Zero;
            host.Translation = inverse;
            animated = true;
        }
        if (animated) StartNativeItemMotionRendering();
    }

    private void MaterializeNativeSourceAtTarget(ItemReorderSession session)
    {
        if (!TryGetRealizedItemHost(session.RelativeName, out Border host)) return;
        _itemDragHost = host;
        Vector2 target = session.GetSlotTranslation(
            session.SourceIndex,
            GetItemLayoutColumnCount(),
            Math.Max(1, host.Width),
            Math.Max(1, host.Height),
            GetItemLayoutGapDip());
        ItemMotionState motion = GetItemMotion(host);
        motion.Translation = new Vector3(target, 16);
        motion.TranslationTarget = motion.Translation;
        motion.TranslationVelocity = Vector3.Zero;
        motion.Scale = Vector3.One;
        motion.ScaleTarget = Vector3.One;
        motion.ScaleVelocity = Vector3.Zero;
        host.Translation = motion.Translation;
        host.Scale = Vector3.One;
        host.Opacity = 1;
    }

    private void StartNativeItemMotionRendering()
    {
        _itemDragLastFrame = Stopwatch.GetTimestamp();
        _nativeItemMotionRenderingStartedAt = _itemDragLastFrame;
        if (!_nativeItemMotionRenderingSubscribed)
        {
            CompositionTarget.Rendering += NativeItemMotionRendering;
            _nativeItemMotionRenderingSubscribed = true;
        }
        TrySetItemDragClockBoost(true);
    }

    private void NativeItemMotionRendering(object? sender, object args)
    {
        long now = Stopwatch.GetTimestamp();
        bool activePreview = _itemReorderSession is { IsActive: true };
        if (_itemReorderSession is { IsActive: true } session)
        {
            bool transitionRunning = StepGapTransition(session, now);
            if (!transitionRunning) EnsureGapPreviewMaterialized(session);
            if (transitionRunning) return;
        }
        double seconds = Math.Clamp(Stopwatch.GetElapsedTime(_itemDragLastFrame, now).TotalSeconds, 0, 1d / 20);
        _itemDragLastFrame = now;
        bool settled = StepItemMotions(seconds, directDragHost: null);
        if (!settled && Stopwatch.GetElapsedTime(_nativeItemMotionRenderingStartedAt, now) < TimeSpan.FromMilliseconds(500)) return;
        if (activePreview) StopNativeItemMotionRendering(snapToTargets: !settled);
        else NormalizeItemMotionsToLayout(settled ? "FlipCompleted" : "FlipTimeout");
        _ = StartCatalogRefreshIfReady();
    }

    private void StopNativeItemMotionRendering(bool snapToTargets)
    {
        if (_nativeItemMotionRenderingSubscribed)
        {
            CompositionTarget.Rendering -= NativeItemMotionRendering;
            _nativeItemMotionRenderingSubscribed = false;
        }
        _nativeItemMotionRenderingStartedAt = 0;
        if (snapToTargets)
        {
            foreach ((Border host, ItemMotionState motion) in _itemMotionStates)
            {
                motion.Translation = IsFinite(motion.TranslationTarget) ? motion.TranslationTarget : Vector3.Zero;
                motion.TranslationVelocity = Vector3.Zero;
                motion.Scale = IsFinite(motion.ScaleTarget) ? motion.ScaleTarget : Vector3.One;
                motion.ScaleVelocity = Vector3.Zero;
                host.Translation = motion.Translation;
                host.Scale = motion.Scale;
            }
        }
        TrySetItemDragClockBoost(false);
    }

    private void NormalizeItemMotionsToLayout(string reason)
    {
        if (_itemReorderSession is not null || _shellDragActive) return;
        StopNativeItemMotionRendering(snapToTargets: false);
        foreach ((Border host, ItemMotionState motion) in _itemMotionStates)
        {
            motion.Translation = Vector3.Zero;
            motion.TranslationTarget = Vector3.Zero;
            motion.TranslationVelocity = Vector3.Zero;
            motion.Scale = Vector3.One;
            motion.ScaleTarget = Vector3.One;
            motion.ScaleVelocity = Vector3.Zero;
            host.Translation = Vector3.Zero;
            host.Scale = Vector3.One;
        }
        _itemMotionStates.Clear();
    }

    private void BeginNoteDragPreparation(ItemReorderSession session)
    {
        if (_itemDragPointerId == 0 || session.SourceIndex < 0 || session.SourceIndex >= _items.Count ||
            _items[session.SourceIndex] is not { Kind: WidgetItemKind.Note, NoteId: Guid noteId }) return;
        _noteDragPreparationId = noteId;
        _noteDragPreparationTask = PrepareNoteDragDataAsync(noteId, _noteDragCleanupTask);
    }

    private async Task<(string Path, bool RestoreWindow, IStorageItem StorageItem)> PrepareNoteDragDataAsync(
        Guid noteId,
        Task previousCleanup)
    {
        await previousCleanup;
        (string path, bool restoreWindow) = await _host.PrepareNoteDragAsync(_definition.Id, noteId);
        try
        {
            StorageFile storageFile = await StorageFile.GetFileFromPathAsync(path);
            return (path, restoreWindow, storageFile);
        }
        catch
        {
            await _host.CompleteNoteDragAsync(_definition.Id, noteId, path, restoreWindow, moved: false);
            throw;
        }
    }

    private void DiscardNoteDragPreparation()
    {
        Guid? noteId = _noteDragPreparationId;
        Task<(string Path, bool RestoreWindow, IStorageItem StorageItem)>? preparation = _noteDragPreparationTask;
        _noteDragPreparationId = null;
        _noteDragPreparationTask = null;
        if (noteId is Guid id && preparation is not null)
            _noteDragCleanupTask = DiscardNoteDragPreparationAsync(id, preparation);
    }

    private async Task DiscardNoteDragPreparationAsync(
        Guid noteId,
        Task<(string Path, bool RestoreWindow, IStorageItem StorageItem)> preparation)
    {
        try
        {
            (string path, bool restoreWindow, _) = await preparation;
            await _host.CompleteNoteDragAsync(_definition.Id, noteId, path, restoreWindow, moved: false);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法清理未使用的便签拖放预热：{noteId}", ex);
        }
    }

    private void StartMouseNativeDrag(ItemReorderSession session)
    {
        if (_shellPromotionPending) return;
        _shellPromotionPending = true;
        _shellPromotionRequestedAt = Stopwatch.GetTimestamp();
        if (!DispatcherQueue.TryEnqueue(() => _ = RunSafelyAsync(
                () => CompleteMouseNativeDrag(session),
                "原生文件拖出启动失败")))
        {
            _shellPromotionPending = false;
            CancelItemReorder();
        }
    }

    private async Task CompleteMouseNativeDrag(ItemReorderSession session)
    {
        if (!ReferenceEquals(_itemReorderSession, session)) return;
        if (session.SourceIndex < 0 || session.SourceIndex >= _items.Count) { CancelItemReorder(); return; }
        if (!ShellDragService.RequiresNativeDrag(_items[session.SourceIndex].Kind)) { CancelItemReorder(); return; }

        WidgetItem item = _items[session.SourceIndex];
        (string Path, bool RestoreWindow, IStorageItem StorageItem)? preparedNote = null;
        if (item is { Kind: WidgetItemKind.Note, NoteId: Guid noteId })
        {
            Task<(string Path, bool RestoreWindow, IStorageItem StorageItem)>? preparation =
                _noteDragPreparationId == noteId ? _noteDragPreparationTask : null;
            if (preparation is null)
            {
                CancelItemReorder();
                return;
            }
            try
            {
                preparedNote = await preparation;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"无法预热便签拖出：{item.Name}", ex);
                ShowMessage(AppStrings.Format("DragItemErrorFormat", item.Name, ex.Message), InfoBarSeverity.Error);
                if (ReferenceEquals(_itemReorderSession, session)) CancelItemReorder();
                return;
            }
            if (!ReferenceEquals(_itemReorderSession, session))
            {
                await _noteDragCleanupTask;
                return;
            }
            if (_noteDragPreparationId != noteId || !ReferenceEquals(_noteDragPreparationTask, preparation))
            {
                CancelItemReorder();
                return;
            }
            _noteDragPreparationId = null;
            _noteDragPreparationTask = null;
        }

        Size viewport = GetItemsViewportSize();
        (double fallbackWidth, double fallbackHeight) = GetItemCellSizeDip(viewport.Width, viewport.Height);
        _nativeDragCellWidth = Math.Max(1, _itemDragHost?.Width ??
            fallbackWidth);
        _nativeDragCellHeight = Math.Max(1, _itemDragHost?.Height ??
            fallbackHeight);
        if (_itemDragHost is not { } host || _itemDragLastPointerPoint is not { } pointerPoint)
        {
            if (item.NoteId is Guid abandonedNoteId && preparedNote is { } abandoned)
            {
                _noteDragCleanupTask = DiscardNoteDragPreparationAsync(abandonedNoteId, Task.FromResult(abandoned));
                await _noteDragCleanupTask;
            }
            CancelItemReorder();
            return;
        }
        if (item is { Kind: WidgetItemKind.Organizer, OrganizerId: not null })
        {
            await RunSafelyAsync(
                () => BeginContainedOrganizerDrag(item, host, session),
                "收纳窗元素拖出启动失败");
            return;
        }
        if (item.Kind is WidgetItemKind.Shortcut or WidgetItemKind.InternetShortcut)
        {
            await RunSafelyAsync(
                () => BeginNativeShellDrag(item, host, session),
                "快捷方式 Shell 拖出启动失败");
            return;
        }
        await RunSafelyAsync(
            () => BeginXamlShellDrag(host, pointerPoint, session, preparedNote),
            "WinUI 文件拖出启动失败");
    }

    private async Task BeginContainedOrganizerDrag(WidgetItem item, Border host, ItemReorderSession session)
    {
        using var modeInteraction = HoldExpansionModeInteraction();
        bool completed = false;
        bool timedOut = false;
        long dragStarted = Stopwatch.GetTimestamp();
        _hasContainedDragPreview = false;
        _containedDragPreviewOwner = IntPtr.Zero;
        _shellPromotionPending = true;
        StopItemDragInput(keepRendering: false, keepBoundaryHook: true);
        ResetItemDragVisuals();
        ApplyNativeSourcePlaceholder(host);
        _draggedRelativeName = item.RelativeName;
        Volatile.Write(ref _shellDragActive, true);
        _shellPromotionPending = false;
        using CancellationTokenSource dragCancellation = new(TimeSpan.FromSeconds(30));
        CancellationToken cancellationToken = dragCancellation.Token;
        try
        {
            bool cancelled = false;
            while (!_closing &&
                   !cancellationToken.IsCancellationRequested &&
                   (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0)
            {
                if ((NativeMethods.GetAsyncKeyState(0x1B) & 0x8000) != 0)
                {
                    cancelled = true;
                    break;
                }
                if (NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
                {
                    _host.UpdateOrganizerDragHover(this, item.OrganizerId!.Value, cursor);
                    _host.UpdateContainedOrganizerDragPreview(item.OrganizerId!.Value, cursor);
                }
                await Task.Delay(16, cancellationToken);
            }

            timedOut = !_closing &&
                cancellationToken.IsCancellationRequested;

            if (!cancelled && !timedOut && !_closing && NativeMethods.GetCursorPos(out NativeMethods.POINT dropPoint))
            {
                await _host.WaitForOrganizerDragHoverAsync(this);
                string? error = await _host.FinishContainedOrganizerDragAsync(item.OrganizerId!.Value, dropPoint);
                completed = error is null;
                if (error is not null) ShowMessage(error, InfoBarSeverity.Warning);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            timedOut = !_closing;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"收纳窗元素拖出失败：{item.Name}", ex);
            ShowMessage(AppStrings.Format("OrganizerContainerDropError", ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _host.EndOrganizerDragHover(this);
            try
            {
                _host.ReconcileContainedOrganizer(item.OrganizerId!.Value);
                FinishShellDragVisualState(session);
                _shellPromotionRequestedAt = 0;
                Interlocked.Exchange(ref _itemDragBoundaryDetectedAt, 0);
                _itemDragPressedAt = 0;
                await _host.ReconcileExclusiveExpansionAsync(completed ? null : this);
                await StartCatalogRefreshIfReady();
            }
            catch (Exception cleanupError)
            {
                AppLogger.Error("收纳窗元素拖出清理失败。", cleanupError);
                TryFinishShellDragVisualState(session);
            }
            _hasContainedDragPreview = false;
            _containedDragPreviewOwner = IntPtr.Zero;
            if (AppLogger.PerformanceTraceEnabled)
                AppLogger.Performance($"nested-drag durationMs={Stopwatch.GetElapsedTime(dragStarted).TotalMilliseconds:0} completed={completed} timedOut={timedOut}");
        }
    }

    private async Task BeginNativeShellDrag(WidgetItem item, Border host, ItemReorderSession session)
    {
        using var modeInteraction = HoldExpansionModeInteraction();
        ShellDragService.ShellDragSession? shellSession = null;
        string dragPath = item.FullPath;
        bool internalDropAccepted = false;
        bool dragCompleted = false;
        bool visualStateFinished = false;
        _shellPromotionPending = true;
        StopItemDragInput(keepRendering: false, keepBoundaryHook: true);
        ResetItemDragVisuals();
        ApplyNativeSourcePlaceholder(host);
        _draggedRelativeName = item.RelativeName;
        Volatile.Write(ref _shellDragActive, true);
        _internalOleDropAccepted = false;
        _shellPromotionPending = false;
        StartNativeItemMotionRendering();
        using CancellationTokenSource preparationCancellation = new(TimeSpan.FromSeconds(10));
        _shellPreparationCancellation = preparationCancellation;
        try
        {
            shellSession = await ShellDragService.PrepareAsync(
                dragPath,
                session.GrabOffset.X / _nativeDragCellWidth,
                session.GrabOffset.Y / _nativeDragCellHeight,
                cancellationToken: preparationCancellation.Token);
            ShellDragResult result = ShellDragService.Move(
                _hwnd,
                shellSession,
                default,
                () => _closing);
            dragCompleted = result.Outcome != ShellDragOutcome.Cancelled;
            internalDropAccepted = _internalOleDropAccepted;
            AppLogger.Info($"Shell拖出交接：结果={result.Outcome}，路径={dragPath}。");
            if (internalDropAccepted && ReferenceEquals(_itemReorderSession, session))
            {
                await CommitItemReorderAsync(session, nativeDrop: true);
            }
            else if (ReferenceEquals(_itemReorderSession, session))
            {
                bool desktopMoved = result.Outcome == ShellDragOutcome.DesktopRequested;
                session.MarkOutcome(result.Outcome == ShellDragOutcome.ExternalMoved || desktopMoved
                    ? ItemDragState.ExternalMoved
                    : ItemDragState.Cancelled);
                ResetItemDragVisuals();
                FinishItemReorderSession(runPendingRefresh: false);
            }

            _shellDropFinalizing = true;
            FinishShellDragVisualState(session);
            visualStateFinished = true;
            shellSession.Dispose();
            shellSession = null;

            if (result.Outcome == ShellDragOutcome.DesktopRequested)
            {
                TransferOutcome moved = await _host.TransferQueue.RunAsync(
                    token => _storage.MoveItemToDesktopAsync(dragPath, progress: null, token));
                if (moved.Status != TransferStatus.Moved)
                {
                    dragCompleted = false;
                    ShowMessage(moved.Message, moved.Status == TransferStatus.Cancelled
                        ? InfoBarSeverity.Informational
                        : moved.Status == TransferStatus.CopiedSourceRetained ? InfoBarSeverity.Warning : InfoBarSeverity.Error);
                    if (moved.Status == TransferStatus.CopiedSourceRetained)
                    {
                        if (!File.Exists(dragPath) && moved.DestinationPath is { } retained && File.Exists(retained))
                            _host.RebindPortableWindowAfterMove(dragPath, retained);
                        await RefreshCatalogAsync(notifyUnsupported: false);
                    }
                }
                else
                {
                    if (moved.DestinationPath is { } destination)
                    {
                        _host.RebindPortableWindowAfterMove(dragPath, destination);
                        await Task.Run(() => ShellChangeNotificationService.NotifyMoved(dragPath, destination));
                    }
                    await RefreshCatalogAsync(notifyUnsupported: false);
                }
            }
            else if (result.Outcome == ShellDragOutcome.ExternalMoved)
            {
                await Task.Delay(120);
                await RefreshCatalogAsync(notifyUnsupported: false);
            }
        }
        catch (OperationCanceledException) when (preparationCancellation.IsCancellationRequested || _closing)
        {
            AppLogger.Performance("shell-drag preparation cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Error($"快捷方式Shell拖出失败：{item.FullPath}", ex);
            ShowMessage(AppStrings.Format("DragItemErrorFormat", item.Name, ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            try
            {
                StopItemDragBoundaryHook();
                if (!visualStateFinished) FinishShellDragVisualState(session);
                shellSession?.Dispose();
                _shellDropFinalizing = false;
                _internalOleDropAccepted = false;
                _shellPromotionRequestedAt = 0;
                Interlocked.Exchange(ref _itemDragBoundaryDetectedAt, 0);
                _itemDragPressedAt = 0;
                await _host.ReconcileExclusiveExpansionAsync(dragCompleted ? null : this);
                await StartCatalogRefreshIfReady();
            }
            catch (Exception cleanupError)
            {
                AppLogger.Error("快捷方式 Shell 拖出清理失败。", cleanupError);
                StopItemDragBoundaryHook();
                shellSession?.Dispose();
                _shellDropFinalizing = false;
                _internalOleDropAccepted = false;
                _shellPromotionRequestedAt = 0;
                TryFinishShellDragVisualState(session);
            }
            if (ReferenceEquals(_shellPreparationCancellation, preparationCancellation))
                _shellPreparationCancellation = null;
        }
    }

    private async Task BeginXamlShellDrag(
        Border host,
        PointerPoint pointerPoint,
        ItemReorderSession session,
        (string Path, bool RestoreWindow, IStorageItem StorageItem)? preparedNote)
    {
        using var modeInteraction = HoldExpansionModeInteraction();
        if (!ReferenceEquals(_itemReorderSession, session) ||
            session.SourceIndex < 0 || session.SourceIndex >= _items.Count) return;

        WidgetItem item = _items[session.SourceIndex];
        if (IsDocumentItem(item) && !await _host.FlushPortableWindowAsync(item.FullPath))
        {
            ShowMessage(AppStrings.Get(item.Kind == WidgetItemKind.PortableTodo
                ? "TodoDragSaveFailed"
                : "NoteDragSaveFailed"), InfoBarSeverity.Error);
            CancelItemReorder();
            return;
        }
        Guid? draggedNoteId = item.Kind == WidgetItemKind.Note ? item.NoteId : null;
        string dragPath = preparedNote?.Path ?? item.FullPath;
        string? noteStagingPath = preparedNote?.Path;
        bool restoreNoteWindow = preparedNote?.RestoreWindow ?? false;
        bool noteDragCompleted = false;
        bool internalDropAccepted = false;
        bool dragCompleted = false;
        bool visualStateFinished = false;
        _shellPromotionPending = true;
        _shellPromotionRequestedAt = Stopwatch.GetTimestamp();
        StopItemDragInput(keepRendering: false, releasePointerCapture: false);
        _draggedRelativeName = item.RelativeName;
        Volatile.Write(ref _shellDragActive, true);
        _internalOleDropAccepted = false;
        _shellPromotionPending = false;
        StartNativeItemMotionRendering();

        async void PopulateDragData(UIElement _, DragStartingEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                DataPackageOperation allowed = OrganizerInteractionMath.ExternalDragAllowedOperations(item.Kind);
                args.Data.RequestedOperation = OrganizerInteractionMath.ExternalDragRequestedOperation(item.Kind);
                IStorageItem storageItem;
                if (draggedNoteId is not null)
                {
                    storageItem = preparedNote?.StorageItem ??
                        throw new InvalidOperationException("The internal note drag was not prepared before shell handoff.");
                }
                else
                {
                    storageItem = Directory.Exists(dragPath)
                        ? await StorageFolder.GetFolderFromPathAsync(dragPath)
                        : await StorageFile.GetFileFromPathAsync(dragPath);
                }
                args.Data.SetStorageItems([storageItem], readOnly: false);
                args.AllowedOperations = allowed;
                ResetItemDragVisuals();
                ApplyNativeSourcePlaceholder(host);
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                AppLogger.Error($"无法准备 WinUI 文件拖出：{dragPath}", ex);
            }
            finally
            {
                deferral.Complete();
            }
        }

        host.DragStarting += PopulateDragData;
        try
        {
            DataPackageOperation operation = await host.StartDragAsync(pointerPoint);
            internalDropAccepted = _internalOleDropAccepted;
            if (draggedNoteId is not null && operation == DataPackageOperation.None && !internalDropAccepted)
                await Task.Delay(NoteDragShellCompletionGraceMs);
            bool sourceItemExists = File.Exists(dragPath) || Directory.Exists(dragPath);
            bool externalSourceMoved = OrganizerInteractionMath.ExternalDragMovedSource(
                operation,
                internalDropAccepted,
                sourceItemExists);
            dragCompleted = operation != DataPackageOperation.None || externalSourceMoved;
            AppLogger.Info($"WinUI拖出交接：结果={operation}，路径={dragPath}。");
            if (internalDropAccepted && ReferenceEquals(_itemReorderSession, session))
            {
                await CommitItemReorderAsync(session, nativeDrop: true);
            }
            else if (ReferenceEquals(_itemReorderSession, session))
            {
                session.MarkOutcome(externalSourceMoved
                    ? ItemDragState.ExternalMoved
                    : ItemDragState.Cancelled);
                ResetItemDragVisuals();
                FinishItemReorderSession(runPendingRefresh: false);
            }

            _shellDropFinalizing = true;
            FinishShellDragVisualState(session);
            visualStateFinished = true;
            if (draggedNoteId is Guid completedNoteId && noteStagingPath is not null)
            {
                try
                {
                    await _host.CompleteNoteDragAsync(
                        _definition.Id,
                        completedNoteId,
                        noteStagingPath,
                        restoreNoteWindow,
                        moved: externalSourceMoved);
                }
                finally
                {
                    noteDragCompleted = true;
                }
            }
            else if (externalSourceMoved)
            {
                if (IsDocumentItem(item)) _host.ClosePortableWindowWithoutSave(item.FullPath);
                await Task.Delay(120);
                await RefreshCatalogAsync(notifyUnsupported: false);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"WinUI 文件拖出失败：{dragPath}", ex);
            ShowMessage(AppStrings.Format("DragItemErrorFormat", item.Name, ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            try
            {
                if (!noteDragCompleted && draggedNoteId is Guid noteId && noteStagingPath is not null)
                {
                    try
                    {
                        await _host.CompleteNoteDragAsync(
                            _definition.Id,
                            noteId,
                            noteStagingPath,
                            restoreNoteWindow,
                            moved: false);
                    }
                    catch (Exception cleanupError)
                    {
                        AppLogger.Error($"无法恢复取消的便签拖出：{noteId}", cleanupError);
                    }
                }
                host.DragStarting -= PopulateDragData;
                ReleaseItemPointerCapture(host);
                if (!visualStateFinished) FinishShellDragVisualState(session);
                _shellDropFinalizing = false;
                _internalOleDropAccepted = false;
                _shellPromotionRequestedAt = 0;
                Interlocked.Exchange(ref _itemDragBoundaryDetectedAt, 0);
                _itemDragPressedAt = 0;
                await _host.ReconcileExclusiveExpansionAsync(dragCompleted ? null : this);
                await StartCatalogRefreshIfReady();
            }
            catch (Exception cleanupError)
            {
                AppLogger.Error("WinUI 文件拖出清理失败。", cleanupError);
                host.DragStarting -= PopulateDragData;
                ReleaseItemPointerCapture(host);
                if (!visualStateFinished) TryFinishShellDragVisualState(session);
                _shellDropFinalizing = false;
                _internalOleDropAccepted = false;
                _shellPromotionRequestedAt = 0;
            }
        }
    }

    private void ApplyNativeSourcePlaceholder(Border host)
    {
        _itemDragHost = host;
        host.Opacity = 0;
        host.Shadow = null;
        Canvas.SetZIndex(host, 0);
        ItemMotionState motion = GetItemMotion(host);
        motion.Scale = Vector3.One;
        motion.ScaleTarget = Vector3.One;
        motion.ScaleVelocity = Vector3.Zero;
        host.Scale = Vector3.One;
    }

    private void CancelItemReorder(bool runPendingRefresh = true, bool preserveHover = false, bool preserveClickSequence = false)
    {
        if (!preserveClickSequence) _compactClicks.Reset();
        if (_itemReorderSession is not { } session) return;
        session.MarkOutcome(ItemDragState.Cancelled);
        StopItemDragInput(keepRendering: false);
        ResetItemDragVisuals(preserveHover);
        FinishItemReorderSession(runPendingRefresh);
    }

    private void StopItemDragInput(bool keepRendering, bool keepBoundaryHook = false, bool releasePointerCapture = true)
    {
        _itemTouchHoldTimer.Stop();
        if (!keepBoundaryHook) StopItemDragBoundaryHook();
        if (!keepRendering && _itemDragRenderingSubscribed)
        {
            CompositionTarget.Rendering -= ItemDragRendering;
            _itemDragRenderingSubscribed = false;
        }
        TrySetItemDragClockBoost(false);
        _itemDragPointerId = 0;
        _itemDragLastPointerPoint = null;
        if (releasePointerCapture)
        {
            ReleaseItemPointerCapture(_itemDragHost);
        }
    }

    private void ReleaseItemPointerCapture(Border? fallbackHost)
    {
        UIElement? captureOwner = _itemPointerCaptureOwner;
        _itemPointerCaptureOwner = null;
        _itemCapturedPointer = null;
        captureOwner?.ReleasePointerCaptures();
        if (captureOwner is Border captureBorder && !ReferenceEquals(captureBorder, fallbackHost) &&
            !IsPresentedHoverProxy(captureBorder))
        {
            captureBorder.IsHitTestVisible = false;
        }
        if (fallbackHost is not null && !ReferenceEquals(captureOwner, fallbackHost))
        {
            fallbackHost.ReleasePointerCaptures();
        }
        // OLE drag/drop cannot take over while the XAML island still owns capture.
        _ = NativeMethods.ReleaseCapture();
    }

    private void ResetItemDragVisuals(bool preserveHover = false)
    {
        if (!preserveHover) ReturnHoverWave();
        if (_itemDragHost is { } pressedHost) ResetItemInteractionVisual(pressedHost);
        InvalidateHoverGeometry();
        ResetGapTransitionState();
        StopNativeItemMotionRendering(snapToTargets: false);
        _itemMotionSettled?.TrySetCanceled();
        _itemMotionSettled = null;
        _itemDragLanding = false;
        foreach (Border host in _itemMotionStates.Keys.ToArray())
        {
            ResetItemMotion(host);
            host.Shadow = null;
            Canvas.SetZIndex(host, 0);
            ResetItemInteractionVisual(host);
            host.Opacity = 1;
        }
    }

    private void FinishItemReorderSession(bool runPendingRefresh = true)
    {
        DiscardNoteDragPreparation();
        if (_itemReorderSession is not { State: ItemDragState.Committed })
        {
            StopNativeItemMotionRendering(snapToTargets: true);
        }
        if (_itemDragRenderingSubscribed)
        {
            CompositionTarget.Rendering -= ItemDragRendering;
            _itemDragRenderingSubscribed = false;
        }
        TrySetItemDragClockBoost(false);
        _itemReorderSession = null;
        _itemDragIdentityWarnings.Clear();
        _shellPromotionPending = false;
        _itemDragLanding = false;
        _itemDragHost = null;
        _hoverDragOriginOffset = Vector3.Zero;
        _itemDragPointerType = PointerDeviceType.Mouse;
        RefreshCompactRowHighlight();
        if (IsDock) UpdateDockInputRegion();
        if (runPendingRefresh) _ = StartCatalogRefreshIfReady();
    }

    private void TrySetItemDragClockBoost(bool enabled)
    {
        if (enabled && !_dragClockBoosted)
        {
            _dragClockBoostLease = NativeMethods.AcquireCompositorClockBoost();
            _dragClockBoosted = _dragClockBoostLease.IsActive;
        }
        else if (!enabled && _dragClockBoosted && !_dragRenderingSubscribed &&
            !_itemDragRenderingSubscribed && !_nativeItemMotionRenderingSubscribed)
        {
            _dragClockBoostLease?.Dispose();
            _dragClockBoostLease = null;
            _dragClockBoosted = false;
        }
    }

    private int IndexOfItem(string relativeName)
    {
        for (int index = 0; index < _items.Count; index++)
        {
            if (_items[index].RelativeName.Equals(relativeName, StringComparison.OrdinalIgnoreCase)) return index;
        }
        return -1;
    }

    private void FinishShellDragVisualState(ItemReorderSession originalSession)
    {
        StopDropScroll();
        StopItemDragBoundaryHook();
        if (ReferenceEquals(_itemReorderSession, originalSession))
        {
            ResetItemDragVisuals();
            FinishItemReorderSession(runPendingRefresh: false);
        }
        Volatile.Write(ref _shellDragActive, false);
        _shellPromotionPending = false;
        _draggedRelativeName = null;
        if (IsDock) UpdateDockInputRegion();
    }

    private void TryFinishShellDragVisualState(ItemReorderSession session)
    {
        try
        {
            FinishShellDragVisualState(session);
        }
        catch (Exception ex)
        {
            AppLogger.Error("拖动视觉状态二次清理失败。", ex);
            Volatile.Write(ref _shellDragActive, false);
            _shellPromotionPending = false;
            _shellDropFinalizing = false;
            _draggedRelativeName = null;
            if (IsDock) UpdateDockInputRegion();
        }
    }

    private void ItemsGrid_DragOver(object sender, DragEventArgs e)
    {
        if (_draggedRelativeName is not null && _itemReorderSession is { NativeDragStarted: true } session)
        {
            TrackDropScroll(e);
            UpdateInternalOleTarget(e, session);
            e.AcceptedOperation = InternalOleOperation();
            e.Handled = true;
        }
        else if (_dragHasLocalFile)
        {
            e.AcceptedOperation = OrganizerInteractionMath.SelectDropOperation(e.AllowedOperations);
            UpdateDockFileGap(e);
            if (e.AcceptedOperation != DataPackageOperation.None)
                e.DragUIOverride.Caption = AppStrings.Get("DragIntoApp");
        }
    }

    private void ItemsGrid_DragEnter(object sender, DragEventArgs e)
    {
        ResetHoverWave();
        _dragHasLocalFile = HasLocalFileDrop(e.DataView);
        UpdateDockFileGap(e);
        if (_draggedRelativeName is null || _itemReorderSession is not { NativeDragStarted: true } session) return;
        TrackDropScroll(e);
        UpdateInternalOleTarget(e, session);
        e.AcceptedOperation = InternalOleOperation();
        e.Handled = true;
    }

    private void ItemsGrid_DragLeave(object sender, DragEventArgs e)
    {
        if (DropScrollRemainsAtMouseEdge())
        {
            e.Handled = true;
            return;
        }
        StopDropScroll();
        if (_draggedRelativeName is null || _itemReorderSession is not { NativeDragStarted: true } session) return;
        session.LeaveInternalPreview();
        ResetGapTransitionState();
        ApplyAllProvisionalItemVisuals(animate: false);
        e.Handled = true;
    }

    private void UpdateInternalOleTarget(DragEventArgs e, ItemReorderSession session)
    {
        session.MarkInternalPreview();
        UpdateInternalOleTarget(session, e.GetPosition(ItemsRepeater));
    }

    private void UpdateInternalOleTarget(ItemReorderSession session, Point position)
    {
        int target = session.TargetIndex;
        int revision = session.PreviewRevision;
        UpdateOrganizerDragTarget(session, position, _nativeDragCellWidth, _nativeDragCellHeight);
        if (session.TargetIndex == target && session.PreviewRevision == revision) return;
        _ = StartGapTransitionIfReady(session, Stopwatch.GetTimestamp());
        StartNativeItemMotionRendering();
    }

    private async void ItemsGrid_Drop(object sender, DragEventArgs e)
    {
        StopDropScroll();
        var deferral = e.GetDeferral();
        await IncomingDropOperation.RunAsync(deferral.Complete,
            HoldIncomingDrop, HoldExpansionModeInteraction,
            finish => RunSafelyAsync(() => HandleItemsGridDropAsync(e, finish), "项目拖入处理失败"),
            () => _dragHasLocalFile = false);
    }

    private async Task HandleItemsGridDropAsync(DragEventArgs e, Action finishDeferral)
    {
        e.Handled = true;
        if (_draggedRelativeName is not null)
        {
            if (_itemReorderSession is { NativeDragStarted: true } session)
            {
                UpdateInternalOleTarget(e, session);
                CompleteGapTransitionsImmediately(session);
                session.SealVisualIndices(_items.Count);
                _internalOleDropAccepted = true;
                e.AcceptedOperation = InternalOleOperation();
            }
            return;
        }
        await ImportFromDragAsync(e, finishDeferral);
    }

    private void WindowRoot_DragEnter(object sender, DragEventArgs e)
    {
        ResetHoverWave();
        _dragHasLocalFile = HasLocalFileDrop(e.DataView);
        UpdateDockFileGap(e);
        if (!_expanded && _draggedRelativeName is null && _dragHasLocalFile)
        {
            StartHoverExpand(scrollToEnd: true);
        }
        else if (_dragHasLocalFile) TrackDropScroll(e);
    }

    private DataPackageOperation InternalOleOperation() =>
        _draggedRelativeName?.StartsWith("note:", StringComparison.OrdinalIgnoreCase) == true
            ? DataPackageOperation.Move
            : DataPackageOperation.Link;

    private void WindowRoot_DragLeave(object sender, DragEventArgs e)
    {
        if (IsDock && _dockIncomingGap is not null)
        {
            Point position = e.GetPosition(ExpandedView);
            if (!DockFileDragEnded() && _dockGeometry.Contains(new Vector2((float)position.X, (float)position.Y))) return;
        }
        LeaveDockFileGap(e);
        StopDropScroll();
        _dragHasLocalFile = false;
        _externalHoverTimer.Stop();
        _hoverExpandScrollToEnd = false;
        if (_draggedRelativeName is null || _itemReorderSession is not { NativeDragStarted: true } session) return;
        session.LeaveInternalPreview();
        ResetGapTransitionState();
        ApplyAllProvisionalItemVisuals(animate: false);
    }

    private void WindowRoot_DragOver(object sender, DragEventArgs e)
    {
        if (_draggedRelativeName is not null)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            e.Handled = true;
            return;
        }
        if (_dragHasLocalFile)
        {
            TrackDropScroll(e);
            e.AcceptedOperation = OrganizerInteractionMath.SelectDropOperation(e.AllowedOperations);
            UpdateDockFileGap(e);
            if (e.AcceptedOperation != DataPackageOperation.None)
                e.DragUIOverride.Caption = AppStrings.Get("DragIntoApp");
        }
    }

    private async void WindowRoot_Drop(object sender, DragEventArgs e)
    {
        StopDropScroll();
        var deferral = e.GetDeferral();
        await IncomingDropOperation.RunAsync(deferral.Complete,
            HoldIncomingDrop, HoldExpansionModeInteraction,
            finish => RunSafelyAsync(() => HandleWindowDropAsync(e, finish), "窗口文件拖入处理失败"),
            () => _dragHasLocalFile = false);
    }

    private async Task HandleWindowDropAsync(DragEventArgs e, Action finishDeferral)
    {
        e.Handled = true;
        _externalHoverTimer.Stop();
        if (_draggedRelativeName is not null)
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        await ImportFromDragAsync(e, finishDeferral);
    }

    private async void ExternalHoverTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        try
        {
            bool scrollToEnd = _hoverExpandScrollToEnd;
            _hoverExpandScrollToEnd = false;
            if (_closing || _expanded || _animating || _definition.PlacementMode == OrganizerPlacementMode.Station) return;
            if (!scrollToEnd && !ShouldStartIdleHoverExpand()) return;
            await ExpandAsync(scrollToEnd);
        }
        catch (Exception ex)
        {
            AppLogger.Error("悬停展开失败。", ex);
        }
    }

    private void WindowRoot_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && ShouldStartIdleHoverExpand())
        {
            StartHoverExpand(scrollToEnd: false);
        }
    }

    private void WindowRoot_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!CanActivateHover(e.GetCurrentPoint(ItemsScrollView).Position)) ReturnHoverWave();
        if (NativeMethods.GetCursorPos(out NativeMethods.POINT cursor) &&
            TryGetLogicalWindowRect(out NativeMethods.RECT bounds))
        {
            if (DragBoundaryMath.Contains(bounds, cursor)) return;
            if (!_expanded && !_animating && !_changingExpansionMode) _modeHoverGuard.ObservePointer(insideEntry: false);
        }
        _externalHoverTimer.Stop();
        _hoverExpandScrollToEnd = false;
    }

    private void StartHoverExpand(bool scrollToEnd)
    {
        _hoverExpandScrollToEnd = scrollToEnd;
        _externalHoverTimer.Stop();
        _externalHoverTimer.Interval = TimeSpan.FromMilliseconds(_host.State.GlobalSettings.HoverExpandDelayMs);
        _externalHoverTimer.Start();
    }

    internal void RefreshHoverDelays()
    {
        bool restartExpandTimer = _externalHoverTimer.IsRunning;
        _externalHoverTimer.Stop();
        _externalHoverTimer.Interval = TimeSpan.FromMilliseconds(_host.State.GlobalSettings.HoverExpandDelayMs);
        _ordinaryOutsideSince = 0;
        _stationOutsideSince = 0;
        if (restartExpandTimer) _externalHoverTimer.Start();
    }

    internal void RefreshPerformanceSettings()
    {
        PerformanceTuning tuning = _host.State.GlobalSettings.PerformanceTuning;
        _desktopRepairTimer.Interval = TimeSpan.FromMilliseconds(tuning.DesktopRepairMilliseconds);

        bool visible = _definition.PlacementMode == OrganizerPlacementMode.Station
            ? _stationVisible && _stationReady
            : _runtimeVisible || IsContained && _expanded;
        bool interactionDragActive = _pressActive || _widgetDragging || _widgetGesture.IsCompleting ||
            _resizeGesture.IsCompleting || _itemReorderSession is not null || _shellDragActive;
        bool pollPointer = !_closing && !StaysExpanded && !_changingExpansionMode && !interactionDragActive && OrganizerInteractionMath.ShouldPollPointer(
            _definition.PlacementMode,
            visible,
            IsContained,
            _expanded,
            _host.State.GlobalSettings.ExpandOnHover,
            _host.State.GlobalSettings.CollapseOnPointerLeave);
        _host.SetOrganizerPointerPolling(this, pollPointer);
        if (!pollPointer)
        {
            _externalHoverTimer.Stop();
            _ordinaryOutsideSince = 0;
            ResetStationPointerDelay();
        }

        bool repairDesktop = !_closing && !interactionDragActive && !IsContained && _runtimeVisible && _desktopLayer is not null &&
            (IsDock
                ? _positionOnFallbackDisplay
                : !_expanded && !IsPermanentlyExpanded && _definition.PlacementMode != OrganizerPlacementMode.Station);
        SetTimerRunning(_desktopRepairTimer, repairDesktop);

        TimeSpan iconTransitionDuration = UseCustomAnimations ? TimeSpan.FromMilliseconds(120) : TimeSpan.Zero;
        if (CollapseDash.ScaleTransition is not null) CollapseDash.ScaleTransition.Duration = iconTransitionDuration;
        RefreshHoverAvailability();
        if (!UseCustomAnimations)
        {
            CollapseDash.Scale = Vector3.One;
        }
    }

    private static void SetTimerRunning(
        Microsoft.UI.Dispatching.DispatcherQueueTimer timer,
        bool running)
    {
        if (running && !timer.IsRunning) timer.Start();
        else if (!running && timer.IsRunning) timer.Stop();
    }

    private bool UseCustomAnimations =>
        _host.State.GlobalSettings.ShouldUseCustomAnimations(_uiSettings.AnimationsEnabled);

    private bool ShouldStartIdleHoverExpand()
    {
        if (_changingExpansionMode || StaysExpanded || !_runtimeVisible || !_modeHoverGuard.CanHover) return false;
        bool interactionActive = _pressActive || _widgetDragging || _nativeMouseCapture ||
            (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
        return OrganizerInteractionMath.ShouldStartHoverExpand(
            _host.State.GlobalSettings.ExpandOnHover,
            _definition.PlacementMode == OrganizerPlacementMode.Station,
            _expanded,
            _animating,
            interactionActive);
    }

    internal bool NeedsPointerWindowHit => _definition.PlacementMode != OrganizerPlacementMode.Station;

    internal bool NeedsStationaryPointerTick => NeedsPointerWindowHit
        ? _ordinaryOutsideSince != 0 || _externalHoverTimer.IsRunning
        : _stationHotSince != 0 || _stationOutsideSince != 0 || _stationTransitionPending;

    internal void PollOrganizerPointer(NativeMethods.POINT? pointer, IntPtr hit)
    {
        if (NeedsPointerWindowHit)
        {
            bool pointerOverWindow = hit != IntPtr.Zero && IsPointerOverThisWindow(hit);
            if (!_expanded && !_animating && !_changingExpansionMode) _modeHoverGuard.ObservePointer(pointerOverWindow);
            if (!_closing && pointerOverWindow && ShouldStartIdleHoverExpand())
            {
                if (!_externalHoverTimer.IsRunning) StartHoverExpand(scrollToEnd: false);
            }
            else if (!_hoverExpandScrollToEnd)
            {
                _externalHoverTimer.Stop();
            }

            if (_organizerTitleEdit.IsBusy || ReceivingDrop || !_host.State.GlobalSettings.CollapseOnPointerLeave || !_expanded || _closing ||
                _animating || _host.TransferQueue.IsActive || _shellDragActive || _shellDropFinalizing ||
                _itemReorderSession is not null || _canvasResize is not null || _pressActive ||
                _widgetDragging || _nativeMouseCapture || _shellContextMenuOpen || _overlayOpenCount > 0)
            {
                _ordinaryOutsideSince = 0;
                return;
            }

            if (pointerOverWindow || _host.HasExpandedContainedChild(_definition.Id))
            {
                _ordinaryOutsideSince = 0;
                return;
            }

            long ordinaryNow = Stopwatch.GetTimestamp();
            _ordinaryOutsideSince = _ordinaryOutsideSince == 0 ? ordinaryNow : _ordinaryOutsideSince;
            if (Stopwatch.GetElapsedTime(_ordinaryOutsideSince, ordinaryNow).TotalMilliseconds <
                _host.State.GlobalSettings.PointerLeaveCollapseDelayMs) return;
            _ordinaryOutsideSince = 0;
            _ = RunSafelyAsync(CollapseAsync, "指针离开收起失败");
            return;
        }

        if (!_stationVisible || !_stationReady || _closing ||
            pointer is not { } cursor)
        {
            ResetStationPointerDelay();
            return;
        }

        if (_host.TransferQueue.IsActive || _shellDragActive || _shellDropFinalizing ||
            _itemReorderSession is not null || _canvasResize is not null || _pressActive || _overlayOpenCount > 0)
        {
            ResetStationPointerDelay();
            return;
        }

        if (_stationTransitionPending)
        {
            if (_stationPointerCollapseRequest == _transitionRequestVersion && _animating && !_expanded &&
                _transitionProgress > 0 && !ReceivingDrop && _fileRenameEdit is null && !_organizerTitleEdit.IsBusy &&
                TryGetLogicalWindowRect(out NativeMethods.RECT panel) && cursor.X >= panel.Left && cursor.X < panel.Right &&
                cursor.Y >= panel.Top && cursor.Y < panel.Bottom)
            {
                IntPtr hoveredWindow = NativeMethods.WindowFromPoint(cursor);
                if (hoveredWindow == IntPtr.Zero || !IsPointerOverThisWindow(hoveredWindow)) return;
                // The returning pointer owns this reversal. The cancelled collapse no longer clears the new request.
                _stationPointerCollapseRequest = null;
                ResetStationPointerDelay();
                _ = RunStationPointerExpandAsync("中转站折返展开失败");
            }
            return;
        }

        if (_animating)
        {
            ResetStationPointerDelay();
            return;
        }

        if (_expanded && _host.HasExpandedContainedChild(_definition.Id))
        {
            ResetStationPointerDelay();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (!_expanded)
        {
            DisplayInfo display = _stationDisplay ??=
                DisplayPlacementService.ResolveDisplay(_definition.Position, out _);
            if (!DisplayPlacementService.IsStationHotZone(
                    cursor,
                    display,
                    _definition.DockEdge,
                    _host.State.GlobalSettings.StationActivationDistanceDip))
            {
                _stationHotSince = 0;
                return;
            }

            _stationHotSince = _stationHotSince == 0 ? now : _stationHotSince;
            if (Stopwatch.GetElapsedTime(_stationHotSince, now).TotalMilliseconds <
                _host.State.GlobalSettings.StationHoverExpandDelayMs) return;
            _stationTransitionPending = true;
            ResetStationPointerDelay();
            _ = RunStationPointerExpandAsync("中转站悬停展开失败");
            return;
        }

        if (!TryGetLogicalWindowRect(out NativeMethods.RECT bounds))
        {
            _stationOutsideSince = 0;
            return;
        }
        DisplayInfo expandedDisplay = _stationDisplay ??= DisplayPlacementService.ResolveDisplay(_definition.Position, out _);
        if (DisplayPlacementService.IsStationExpandedSafeRegion(
                cursor,
                expandedDisplay,
                _definition.DockEdge,
                bounds,
                _host.State.GlobalSettings.StationActivationDistanceDip))
        {
            _stationOutsideSince = 0;
            return;
        }

        _stationOutsideSince = _stationOutsideSince == 0 ? now : _stationOutsideSince;
        if (Stopwatch.GetElapsedTime(_stationOutsideSince, now).TotalMilliseconds <
            _host.State.GlobalSettings.StationPointerLeaveCollapseDelayMs) return;
        _stationTransitionPending = true;
        long collapseRequest = _transitionRequestVersion + 1;
        _stationPointerCollapseRequest = collapseRequest;
        ResetStationPointerDelay();
        _ = RunStationPointerCollapseAsync(collapseRequest);
    }

    private async Task RunStationPointerExpandAsync(string errorContext)
    {
        try { await RunSafelyAsync(() => ExpandAsync(), errorContext); }
        finally { _stationTransitionPending = false; }
    }

    private async Task RunStationPointerCollapseAsync(long collapseRequest)
    {
        try { await RunSafelyAsync(CollapseAsync, "中转站离开收起失败"); }
        finally
        {
            if (_stationPointerCollapseRequest == collapseRequest)
            {
                _stationPointerCollapseRequest = null;
                _stationTransitionPending = false;
            }
        }
    }

    private void ResetStationPointerDelay()
    {
        _stationHotSince = 0;
        _stationOutsideSince = 0;
    }

    private bool IsPointerOverThisWindow(IntPtr hit)
    {
        if (hit == _hwnd || NativeMethods.IsChild(_hwnd, hit)) return true;
        foreach (IntPtr edge in _canvasResizeEdgeWindows)
            if (hit == edge || NativeMethods.IsChild(edge, hit)) return true;
        return false;
    }

    private void ContextMenu_Opening(object? sender, object e)
    {
        if (!_contextMenuCounted)
        {
            _contextMenuCounted = true;
            _overlayOpenCount++;
        }
        ResetHoverWave();
        UpdateExpansionModeControls();
        UpdateContentModeMenuItems();
        if (_contextMenuActivated) return;
        _contextMenuActivated = true;
        _desktopLayer?.SetInputActivation(true);
        ResetStationPointerDelay();
    }

    private void ContextMenu_Opened(object? sender, object e)
    {
        if (ReferenceEquals(sender, ExpandedViewContextMenu) || ReferenceEquals(sender, CompactTileContextMenu))
        {
            _ = NativeMethods.GetCursorPos(out _contextMenuScreenPoint);
            try
            {
                DataPackageView data = Clipboard.GetContent();
                CompactPasteMenuItem.IsEnabled = PasteMenuItem.IsEnabled = data.Contains(StandardDataFormats.StorageItems) ||
                    ShellDragService.TryGetClipboardPaths(out _, out _) ||
                    data.Contains(StandardDataFormats.Bitmap) ||
                    data.Contains(StandardDataFormats.Text);
            }
            catch
            {
                CompactPasteMenuItem.IsEnabled = PasteMenuItem.IsEnabled = false;
            }
        }
        if (!_contextMenuCounted)
        {
            _contextMenuCounted = true;
            _overlayOpenCount++;
        }
    }

    private void ContextMenu_Closed(object? sender, object e)
    {
        RestoreContextMenuHost();
    }

    private void RestoreContextMenuHost()
    {
        if (_contextMenuCounted)
        {
            _contextMenuCounted = false;
            _overlayOpenCount = Math.Max(0, _overlayOpenCount - 1);
        }
        if (_contextMenuActivated)
        {
            _contextMenuActivated = false;
            // Closed can arrive inside the file picker's nested modal message loop.
            // The file picker and keyboard action can keep ownership after the menu closes.
            _desktopLayer?.SetInputActivation(_addingItem || _keyboardNavigation);
        }
        _keyboardContextClosed?.TrySetResult();
        ResetStationPointerDelay();
    }

    private IconRowTarget? IncomingFileRowTarget(DragEventArgs e)
    {
        if (!_expanded || IsDock || IsCompactList) return null;
        Point viewport = e.GetPosition(ItemsScrollView);
        if (viewport.X < 0 || viewport.Y < 0 || viewport.X > ItemsScrollView.ActualWidth ||
            viewport.Y > ItemsScrollView.ActualHeight) return null;
        Size size = GetItemsViewportSize();
        var (width, height) = GetItemCellSizeDip(size.Width, size.Height);
        Point point = e.GetPosition(ItemsRepeater);
        return IconRowLayout.HitTest(_rowLayout.Rows, point.X, point.Y, width, height, GetItemLayoutGapDip());
    }

    private async Task InsertIncomingIconFilesAsync(IconRowTarget target, int? packedIndex, IReadOnlyList<TransferOutcome> outcomes)
    {
        string[] names = DockGapAnchor.SuccessfulNames(outcomes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return;
        var incoming = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var oldOrder = _definition.ItemOrder;
        var oldRows = _definition.IconRowCounts;
        var order = oldOrder.Where(key => !incoming.Contains(key)).ToList();
        var rows = OrganizerIconRows.Reconcile(_definition, order);
        int columns = _definition.Layout.Columns;
        IconRowEdit edit = packedIndex is int index
            ? new IconRowEdit(Math.Clamp(index, 0, order.Count), IconRowLayout.Normalize(rows, columns, order.Count + names.Length))
            : IconRowLayout.Insert(rows, columns, target, names.Length);
        order.InsertRange(edit.Index, names);
        _definition.ItemOrder = order;
        _definition.IconRowCounts = edit.Rows;
        try { await _host.SaveStateAsync(); }
        catch
        {
            _definition.ItemOrder = oldOrder;
            _definition.IconRowCounts = oldRows;
            throw;
        }
    }

    private async Task ImportFromDragAsync(DragEventArgs e, Action finishDeferral)
    {
        using var diagnostic = AppLogger.Begin(DiagnosticArea.Drop);
        e.AcceptedOperation = DataPackageOperation.None;
        _dragHasLocalFile = HasLocalFileDrop(e.DataView);
        if (!_dragHasLocalFile)
        {
            return;
        }

        DataPackageOperation operation = OrganizerInteractionMath.SelectDropOperation(e.AllowedOperations);
        if (operation == DataPackageOperation.None) return;
        bool move = operation == DataPackageOperation.Move;

        if (IsDock && _dockIncomingGap?.Frozen == true) return;
        IconRowTarget? iconTarget = IncomingFileRowTarget(e);
        int? packedIndex = _host.State.GlobalSettings.AutoFillIconRows && iconTarget is { } hit
            ? _rowLayout.Rows.Take(hit.Row).Sum() + hit.Column : null;
        DockGapAnchor? dockAnchor = FreezeDockFileGap(e, out DockIncomingGap? dockToken);
        try
        {

            string[] paths = [];
            Exception? storageReadError = null;
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                try
                {
                    IReadOnlyList<IStorageItem> storageItems = await e.DataView.GetStorageItemsAsync().AsTask(_windowLifetime.Token);
                    paths = storageItems.Select(item => item.Path)
                        .Where(path => !string.IsNullOrWhiteSpace(path))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
                catch (OperationCanceledException) when (_closing) { throw; }
                catch (Exception ex)
                {
                    storageReadError = ex;
                }
            }

            if (paths.Length == 0)
            {
                _ = ShellDragService.TryGetFileDropPaths(e.DataView, out paths);
            }

            if (paths.Length == 0)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                diagnostic.Fail(storageReadError ?? new InvalidOperationException());
                string reason = storageReadError is not null && !string.IsNullOrWhiteSpace(storageReadError.Message)
                    ? storageReadError.Message
                    : AppStrings.Get("NoImportableItems");
                ShowMessage(AppStrings.Format("ReadDropErrorFormat", reason), InfoBarSeverity.Error);
                return;
            }

            if (!_expanded)
            {
                await ExpandAsync(scrollToEnd: true);
            }

            _host.LogStatus("TuckPane", AppStrings.Format(
                move ? "MovingItemsFormat" : "CopyingItemsFormat",
                AppStrings.FormatItemCount(paths.Length)));
            // No progress UI is shown for drag-in operations. Passing null avoids
            // capturing the DispatcherSynchronizationContext and enqueueing one
            // UI callback for every copied chunk.
            IProgress<TransferProgress>? progress = null;
            AppLogger.Record(DiagnosticArea.Drop, DiagnosticStage.DataRead, diagnostic.Id, count: paths.Length);

            IReadOnlyList<TransferOutcome> outcomes;
            try
            {
                outcomes = await _host.TransferQueue.RunAsync(token => move
                    ? _storage.ImportBatchAsync(paths, progress, token)
                    : _storage.CopyBatchAsync(paths, progress, token), _windowLifetime.Token);
            }
            catch (OperationCanceledException ex)
            {
                diagnostic.Fail(ex);
                finishDeferral();
                if (!_closing) ShowMessage(AppStrings.Get(move ? "MoveCancelled" : "CopyCancelled"), InfoBarSeverity.Informational);
                return;
            }
            catch (Exception ex)
            {
                AppLogger.Error("拖入失败。", ex);
                diagnostic.Fail(ex);
                finishDeferral();
                if (!_closing) ShowMessage(ex.Message, InfoBarSeverity.Error);
                return;
            }

            e.AcceptedOperation = IncomingDropOperation.ResultOperation(operation, e.AllowedOperations, outcomes);
            if (outcomes.All(outcome => outcome.Status is TransferStatus.Moved or TransferStatus.Copied or TransferStatus.ShortcutCreated))
                diagnostic.Complete(outcomes.Count);
            else diagnostic.Fail(new IOException());

            try
            {
                // Update the shared window index before the drag source resumes and checks the old path.
                try { RebindMovedPortableWindows(outcomes); }
                finally { finishDeferral(); }
                if (_closing) return;
                if (iconTarget is { } target) await InsertIncomingIconFilesAsync(target, packedIndex, outcomes);
                if (dockAnchor is not null) await CommitDockIncomingFilesAsync(dockAnchor, outcomes);
                if (dockToken is not null) ClearIncomingDockGap(dockToken, refresh: false);
                StartWatcher();
                await RefreshCatalogAsync(notifyUnsupported: false);
                await WaitForNextRenderAsync(CancellationToken.None);
                if (!IsDock && iconTarget is null) ScrollToEnd(animated: true);

                TransferOutcome[] warnings = outcomes.Where(outcome => move
                    ? outcome.Status is not (TransferStatus.Moved or TransferStatus.ShortcutCreated or TransferStatus.Cancelled)
                    : outcome.Status is not (TransferStatus.Copied or TransferStatus.ShortcutCreated or TransferStatus.Cancelled)).ToArray();
                if (warnings.Length == 0)
                {
                    if (IncomingDropOperation.DescribePartialCancellation(move, outcomes) is { } partialCancellation)
                        ShowMessage(partialCancellation, InfoBarSeverity.Warning);
                    else if (outcomes.Any(outcome => outcome.Status == TransferStatus.Cancelled))
                        _host.LogStatus("TuckPane", AppStrings.Get(move ? "MoveCancelled" : "CopyCancelled"));
                    else
                        _host.LogStatus("TuckPane", AppStrings.Format(
                            move ? "MovedItemsFormat" : "CopiedItemsFormat",
                            AppStrings.FormatItemCount(outcomes.Count)));
                }
                else
                {
                    ShowMessage(string.Join(" ", warnings.Select(outcome => $"{Path.GetFileName(outcome.SourcePath)}：{outcome.Message}")), InfoBarSeverity.Warning);
                }
            }
            catch (OperationCanceledException) when (_closing) { }
            catch (Exception ex)
            {
                AppLogger.Error("拖入后的状态刷新失败。", ex);
                if (!_closing) ShowMessage(ex.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (dockToken is not null) ClearIncomingDockGap(dockToken);
        }
    }

    private static bool HasLocalFileDrop(DataPackageView dataView) =>
        dataView.Contains(StandardDataFormats.StorageItems) || ShellDragService.HasFileDrop(dataView);

    private async void WindowRoot_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_organizerTitleEdit.IsBusy) return;
        if (e.Key == VirtualKey.Escape && _keyboardNavigation)
        {
            e.Handled = true;
            EndKeyboardNavigation(clearItemFocus: true);
            return;
        }
        if (e.Key == VirtualKey.Escape && _itemReorderSession is not null)
        {
            e.Handled = true;
            CancelItemReorder();
        }
        else if (e.Key == VirtualKey.Escape && _expanded)
        {
            e.Handled = true;
            await RunSafelyAsync(CollapseAsync, "Escape 收起窗口失败");
        }
    }

    private void ItemsScrollView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_expanded) return;
        ConfigureItemsLayout(updateItems: _canvasResize is null);
        ReconcileSmoothScrollBounds();
    }

    private void ScrollToEnd(bool animated)
    {
        double max = Math.Max(0, ItemsScrollView.ScrollableHeight);
        if (IsCompactList)
            _compactListScrollState = new(max, max, 0, 0);
        else
            _gridScrollState = new(max, max, 0, 0);
        if (animated && UseCustomAnimations)
        {
            if (IsCompactList)
                _compactListScrollState = _compactListScrollState with { CurrentOffset = ItemsScrollView.VerticalOffset };
            else
                _gridScrollState = _gridScrollState with { CurrentOffset = ItemsScrollView.VerticalOffset };
            RequestSmoothScroll();
        }
        else
        {
            StopSmoothScrollRendering();
            _pendingWheelScroll = ItemsScrollView.ScrollTo(0, max, _immediateScrollOptions);
        }
    }

    private void ReconcileSmoothScrollBounds()
    {
        double max = Math.Max(0, ItemsScrollView.ScrollableHeight);
        _gridScrollState = OrganizerScrollMath.ClampState(_gridScrollState, max);
        _compactListScrollState = OrganizerScrollMath.ClampState(_compactListScrollState, max);
        if (max <= 0 || !_expanded)
        {
            StopSmoothScrollRendering();
            return;
        }
        SmoothScrollState state = IsCompactList ? _compactListScrollState : _gridScrollState;
        if (Math.Abs(state.CurrentOffset - state.TargetOffset) < .01)
            StopSmoothScrollRendering();
    }

    private void RequestSmoothScroll()
    {
        double max = Math.Max(0, ItemsScrollView.ScrollableHeight);
        if (max <= 0) return;
        ReconcileSmoothScrollBounds();
        if (!UseCustomAnimations)
        {
            StopSmoothScrollRendering();
            ref SmoothScrollState state = ref (IsCompactList ? ref _compactListScrollState : ref _gridScrollState);
            if (state.TargetOffset == state.CurrentOffset) return;
            state = state with { CurrentOffset = state.TargetOffset, Velocity = 0 };
            _pendingWheelScroll = ItemsScrollView.ScrollTo(0, state.CurrentOffset, _immediateScrollOptions);
            return;
        }
        if (!_smoothScrollRenderingSubscribed)
        {
            _smoothScrollLastFrame = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += SmoothScrollRendering;
            _smoothScrollRenderingSubscribed = true;
        }
    }

    private void SyncSmoothScrollIdleOffset()
    {
        // ScrollTo is asynchronous. New wheel packets accumulate against the latest
        // requested offset until the ScrollView has applied it.
        if (_smoothScrollRenderingSubscribed || _pendingWheelScroll >= 0) return;
        double max = Math.Max(0, ItemsScrollView.ScrollableHeight);
        double offset = Math.Clamp(
            double.IsFinite(ItemsScrollView.VerticalOffset) ? ItemsScrollView.VerticalOffset : 0,
            0,
            max);
        if (IsCompactList)
            _compactListScrollState = _compactListScrollState with { CurrentOffset = offset, TargetOffset = offset };
        else
            _gridScrollState = _gridScrollState with { CurrentOffset = offset, TargetOffset = offset };
    }

    private void ItemsScrollView_ScrollCompleted(ScrollView sender, ScrollingScrollCompletedEventArgs args)
    {
        if (args.CorrelationId == _pendingWheelScroll) _pendingWheelScroll = -1;
    }

    private void SmoothScrollRendering(object? sender, object args)
    {
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Clamp(
            Stopwatch.GetElapsedTime(_smoothScrollLastFrame, now).TotalSeconds,
            1d / 240,
            1d / 20);
        _smoothScrollLastFrame = now;
        double max = Math.Max(0, ItemsScrollView.ScrollableHeight);
        if (max <= 0 || !_expanded)
        {
            StopSmoothScrollRendering();
            return;
        }
        bool reduceMotion = !UseCustomAnimations;
        if (IsCompactList)
            _compactListScrollState = OrganizerScrollMath.Step(_compactListScrollState, seconds, max, reduceMotion);
        else
            _gridScrollState = OrganizerScrollMath.Step(_gridScrollState, seconds, max, reduceMotion);
        SmoothScrollState state = IsCompactList ? _compactListScrollState : _gridScrollState;
        ItemsScrollView.ScrollTo(0, state.CurrentOffset, _immediateScrollOptions);
        if (Math.Abs(state.CurrentOffset - state.TargetOffset) < .01 && Math.Abs(state.Velocity) < .01)
            StopSmoothScrollRendering();
    }

    private void StopSmoothScrollRendering()
    {
        if (_smoothScrollRenderingSubscribed)
        {
            CompositionTarget.Rendering -= SmoothScrollRendering;
            _smoothScrollRenderingSubscribed = false;
        }
        _smoothScrollLastFrame = 0;
    }

    private async void RenameMenuItem_Click(object sender, RoutedEventArgs e) => await ShowRenameDialogAsync();

    private async void DuplicateWindowMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _host.DuplicateOrganizerAsync(_definition.Id);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法复制收纳窗。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void PasteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _overlayOpenCount++;
        ResetStationPointerDelay();
        bool catalogRefreshed = false;
        try
        {
            DataPackageView data = Clipboard.GetContent();
            bool hasNativeFiles = ShellDragService.TryGetClipboardPaths(out string[] nativePaths, out bool nativeMove);
            if (data.Contains(StandardDataFormats.StorageItems) || hasNativeFiles)
            {
                string[] paths;
                bool move;
                try
                {
                    IReadOnlyList<IStorageItem> items = await data.GetStorageItemsAsync();
                    paths = items.Select(item => item.Path).Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
                    move = data.RequestedOperation.HasFlag(DataPackageOperation.Move);
                }
                catch when (hasNativeFiles)
                {
                    paths = nativePaths;
                    move = nativeMove;
                }
                if (paths.Length == 0 && hasNativeFiles)
                {
                    paths = nativePaths;
                    move = nativeMove;
                }
                if (paths.Length == 0) return;

                // Clipboard paste has no progress surface either; do not flood
                // the UI dispatcher with per-chunk progress callbacks.
                IProgress<TransferProgress>? progress = null;
                IReadOnlyList<TransferOutcome> outcomes = await _host.TransferQueue.RunAsync(token => move
                    ? _storage.ImportBatchAsync(paths, progress, token)
                    : _storage.CopyBatchAsync(paths, progress, token));
                RebindMovedPortableWindows(outcomes);
                StartWatcher();
                await RefreshCatalogAsync(notifyUnsupported: false);
                await WaitForNextRenderAsync(CancellationToken.None);
                ScrollToEnd(animated: true);
                catalogRefreshed = true;
                TransferOutcome[] warnings = outcomes.Where(outcome => outcome.Status is not (
                    TransferStatus.Moved or TransferStatus.Copied or TransferStatus.ShortcutCreated or TransferStatus.Cancelled)).ToArray();
                if (warnings.Length > 0)
                {
                    ShowMessage(string.Join(" ", warnings.Select(outcome => $"{Path.GetFileName(outcome.SourcePath)}：{outcome.Message}")), InfoBarSeverity.Warning);
                    return;
                }

                if (IncomingDropOperation.DescribePartialCancellation(move, outcomes) is { } partialCancellation)
                {
                    ShowMessage(partialCancellation, InfoBarSeverity.Warning);
                    return;
                }

                if (outcomes.Any(outcome => outcome.Status == TransferStatus.Cancelled))
                {
                    _host.LogStatus("TuckPane", AppStrings.Get("PasteCancelled"));
                    return;
                }

                DataPackageOperation completed = move && outcomes.All(outcome => outcome.Status == TransferStatus.Moved)
                    ? DataPackageOperation.Move
                    : DataPackageOperation.Copy;
                data.ReportOperationCompleted(completed);
                ShowMessage(AppStrings.Format(move ? "MovedItemsFormat" : "CopiedItemsFormat", AppStrings.FormatItemCount(outcomes.Count)), InfoBarSeverity.Success);
            }
            else if (data.Contains(StandardDataFormats.Bitmap))
            {
                string path = await SaveClipboardBitmapAsync(data);
                data.ReportOperationCompleted(DataPackageOperation.Copy);
                ShowMessage(AppStrings.Format("PastedImageFormat", Path.GetFileName(path)), InfoBarSeverity.Success);
            }
            else if (data.Contains(StandardDataFormats.Text))
            {
                string text = await data.GetTextAsync();
                if (string.IsNullOrWhiteSpace(text)) return;
                string notePath = await _host.CreateNoteAsync(_definition.Id, text, _contextMenuScreenPoint);
                await _host.OpenExternalNoteAsync(notePath);
                data.ReportOperationCompleted(DataPackageOperation.Copy);
                await WaitForNextRenderAsync(CancellationToken.None);
                ScrollToEnd(animated: true);
                return;
            }
            else
            {
                return;
            }

            if (!catalogRefreshed)
            {
                StartWatcher();
                await RefreshCatalogAsync(notifyUnsupported: false);
                await WaitForNextRenderAsync(CancellationToken.None);
                ScrollToEnd(animated: true);
            }
        }
        catch (OperationCanceledException)
        {
            ShowMessage(AppStrings.Get("PasteCancelled"), InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            AppLogger.Error("从剪贴板粘贴失败。", ex);
            ShowMessage(AppStrings.Format("PasteFailedFormat", ex.Message), InfoBarSeverity.Error);
        }
        finally
        {
            _overlayOpenCount = Math.Max(0, _overlayOpenCount - 1);
            ResetStationPointerDelay();
        }
    }

    private async void NewNoteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            NativeMethods.POINT anchor = _contextMenuScreenPoint;
            if (anchor.X == 0 && anchor.Y == 0 && TryGetLogicalWindowRect(out NativeMethods.RECT bounds))
            {
                anchor = new NativeMethods.POINT
                {
                    X = bounds.Left + bounds.Width / 2,
                    Y = bounds.Top + bounds.Height / 2
                };
            }
            await _host.CreateNoteAsync(_definition.Id, null, anchor);
            await WaitForNextRenderAsync(CancellationToken.None);
            ScrollToEnd(animated: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法创建便签。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
    }

    private async Task<string> SaveClipboardBitmapAsync(DataPackageView data)
    {
        RandomAccessStreamReference reference = await data.GetBitmapAsync();
        _storage.EnsureCreated();
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string destination = StorageService.GetUniquePath(Path.Combine(
            _storage.ItemsRoot,
            AppStrings.Format("PastedImageNameFormat", stamp)));
        string staging = Path.Combine(_storage.ItemsRoot, $".glassfolder-staging-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(staging)) { }
            using IRandomAccessStreamWithContentType input = await reference.OpenReadAsync();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(input);
            using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied);
            StorageFile stagingFile = await StorageFile.GetFileFromPathAsync(staging);
            using (IRandomAccessStream output = await stagingFile.OpenAsync(FileAccessMode.ReadWrite))
            {
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync();
            }
            File.Move(staging, destination);
            return destination;
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private async void NewFolderMenuItem_Click(object sender, RoutedEventArgs e)
    {
        bool station = _definition.PlacementMode == OrganizerPlacementMode.Station;
        _overlayOpenCount++;
        if (station)
        {
            _desktopLayer?.SetInputActivation(true);
            ResetStationPointerDelay();
        }
        string defaultName = AppStrings.Get("NewFolderDefaultName");
        string? createdPath = null;
        try
        {
            DisplayInfo display = DisplayPlacementService.GetDisplay(_definition.Position?.MonitorDevice);
            bool accepted = await OwnedDialogWindow.ShowTextInputAsync(
                _hwnd,
                display,
                _host,
                AppStrings.Get("NewFolderTitle"),
                defaultName,
                AppStrings.Get("Create"),
                AppStrings.Get("Cancel"),
                name =>
                {
                    try
                    {
                        createdPath = _storage.CreateUniqueFolder(name);
                        return null;
                    }
                    catch (Exception ex)
                    {
                        return ex.Message;
                    }
                });
            if (!accepted || createdPath is null) return;
            StartWatcher();
            await RefreshCatalogAsync(notifyUnsupported: false);
            await WaitForNextRenderAsync(CancellationToken.None);
            ScrollToEnd(animated: true);
            ShowMessage(AppStrings.Format("FolderCreatedFormat", Path.GetFileName(createdPath)), InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            AppLogger.Error("新建文件夹失败。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (station)
            {
                _desktopLayer?.SetInputActivation(false);
            }
            _overlayOpenCount = Math.Max(0, _overlayOpenCount - 1);
            ResetStationPointerDelay();
        }
    }

    private async void ToggleModeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? error = await _host.ToggleOrganizerModeAsync(_definition.Id);
            if (error is not null) ShowMessage(error, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法切换收纳窗模式。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
    }

    private void OpenStorageMenuItem_Click(object sender, RoutedEventArgs e) => OpenStorageDirectory();

    private async void DeleteWindowMenuItem_Click(object sender, RoutedEventArgs e) => await ShowDeleteDialogAsync();

    private async Task ShowDeleteDialogAsync()
    {
        if (!_expanded) await ExpandAsync();
        if (_host.TransferQueue.IsActive)
        {
            ShowMessage(AppStrings.Get("TransferBeforeDelete"), InfoBarSeverity.Warning);
            return;
        }

        _overlayOpenCount++;
        _desktopLayer?.SetInputActivation(true);
        string storagePath = AppPaths.ResolveStoragePath(_definition);
        try
        {
            DisplayInfo display = TryGetLogicalWindowRect(out NativeMethods.RECT dialogBounds)
                ? DisplayPlacementService.ForBounds(dialogBounds)
                : DisplayPlacementService.GetDisplay(_definition.Position?.MonitorDevice);
            OrganizerDeleteDisposition? choice = await OwnedDialogWindow.ShowDeleteChoiceAsync(
                _hwnd, display, _host, _definition.Name, storagePath);
            if (choice is not OrganizerDeleteDisposition disposition) return;
            TransferOutcome outcome = await _host.DeleteOrganizerAsync(_definition.Id, disposition);
            if (outcome.Status is not (TransferStatus.Moved or TransferStatus.Retained))
            {
                ShowMessage(outcome.Message, outcome.Status == TransferStatus.CopiedSourceRetained ? InfoBarSeverity.Warning : InfoBarSeverity.Error);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法删除收纳窗。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (!_closing) _desktopLayer?.SetInputActivation(false);
            _overlayOpenCount = Math.Max(0, _overlayOpenCount - 1);
            ResetStationPointerDelay();
        }
    }

    private DisplayInfo GetRenameDialogDisplay() => RenameDialogPlacement.Resolve(
        TryGetLogicalWindowRect(out NativeMethods.RECT bounds) ? bounds : null,
        IsDock ? _definition.DockCenter?.MonitorDevice : _definition.Position?.MonitorDevice,
        DisplayPlacementService.ForBounds, DisplayPlacementService.GetDisplay);

    private async Task ShowRenameDialogAsync()
    {
        if (!_expanded)
        {
            await ExpandAsync();
        }
        _overlayOpenCount++;
        _desktopLayer?.SetInputActivation(true);
        string acceptedName = _definition.Name;
        try
        {
            DisplayInfo display = GetRenameDialogDisplay();
            bool accepted = await OwnedDialogWindow.ShowTextInputAsync(
                _hwnd,
                display,
                _host,
                AppStrings.Get("RenameTitle"),
                _definition.Name,
                AppStrings.Get("Save"),
                AppStrings.Get("Cancel"),
                candidate =>
                {
                    try { acceptedName = OrganizerNameChange.NormalizeName(candidate); return null; }
                    catch (Exception ex) { return ex.Message; }
                },
                maxLength: 40,
                placeholderText: AppStrings.Get("RenamePlaceholder"));
            if (accepted && acceptedName.Length > 0)
            {
                await _host.RenameOrganizerAsync(_definition.Id, acceptedName);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法重命名收纳窗。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            _desktopLayer?.SetInputActivation(false);
            _overlayOpenCount = Math.Max(0, _overlayOpenCount - 1);
            ResetStationPointerDelay();
        }
    }

    private void OpenStorageDirectory()
    {
        try
        {
            _storage.EnsureCreated();
            using Process? _ = Process.Start(new ProcessStartInfo(_storage.ItemsRoot) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法打开收纳目录：{_storage.ItemsRoot}", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
    }

    private void ManageMenuItem_Click(object sender, RoutedEventArgs e) => _host.OpenConsole(_definition.Id);

    internal void HandleDisplayTopologyChanged()
    {
        if (_closing || _hwnd == IntPtr.Zero) return;
        if (_pressActive || _widgetDragging || _animating ||
            !HasInitializedPlacementBounds || _widgetGesture.IsCompleting || _resizeGesture.IsCompleting ||
            _canvasResize is not null)
        {
            _pendingDisplayTopologyRefresh = true;
            return;
        }
        _pendingDisplayTopologyRefresh = false;
        if (IsDock)
        {
            _dockRegionKey = null;
            ApplyDockLayout();
            RefreshPerformanceSettings();
            return;
        }
        if (_definition.PlacementMode == OrganizerPlacementMode.Station)
        {
            DisplayInfo stationDisplay = DisplayPlacementService.ResolveDisplay(_definition.Position, out bool stationFallback);
            _positionOnFallbackDisplay = stationFallback;
            _stationDisplay = stationDisplay;
            _compactBounds = DisplayPlacementService.CalculateStationAnchor(stationDisplay, _definition.DockEdge, _definition.Position);
            if (_expanded && _stationVisible)
            {
                ApplyBounds(CalculateExpandedBounds(_compactBounds, stationDisplay), show: true);
                UpdateSurfaceClips();
            }
            return;
        }
        if (IsContained) return;

        DisplayInfo display = DisplayPlacementService.ResolveDisplay(_definition.Position, out bool isFallback);
        _positionOnFallbackDisplay = isFallback;
        int compactWidth = DipToPx(GetCompactWidthDip(), display.Scale);
        int compactHeight = DipToPx(GetCompactHeightDip(), display.Scale);
        bool useCompactAlignment = _definition.PlacementMode == OrganizerPlacementMode.Floating &&
            (_host.State.GlobalSettings.WindowAlignmentEnabled ||
             _definition.Position is { } savedPosition &&
             (savedPosition.XDip < 0 || savedPosition.YDip < 0 ||
              savedPosition.XDip * display.Scale + compactWidth > display.Work.Width ||
              savedPosition.YDip * display.Scale + compactHeight > display.Work.Height));
        WindowAlignmentInsets? compactInsets = useCompactAlignment
            ? CalculateCompactAlignmentInsets(compactWidth, compactHeight, display.Scale)
            : null;
        _compactBounds = DisplayPlacementService.RestoreToDisplay(
            _definition.Position,
            display,
            compactWidth,
            compactHeight,
            compactInsets);

        if (!_expanded)
        {
            if (_runtimeVisible)
            {
                ApplyBounds(_compactBounds, show: true);
                UpdateSurfaceClips();
                _desktopLayer?.Reattach();
            }
            return;
        }

        if (_runtimeVisible && ShouldRememberExpandedPosition() && _definition.ExpandedPosition is { } savedExpanded)
        {
            DisplayInfo expandedDisplay = DisplayPlacementService.ResolveDisplay(savedExpanded, out bool expandedFallback);
            _expandedPositionOnFallbackDisplay = expandedFallback;
            NativeMethods.RECT sizeReference = CalculateExpandedBounds(_compactBounds, expandedDisplay);
            NativeMethods.RECT restoredExpanded = DisplayPlacementService.RestoreToDisplay(
                savedExpanded,
                expandedDisplay,
                sizeReference.Width,
                sizeReference.Height,
                CalculateExpandedAlignmentInsets(expandedDisplay.Scale));
            ApplyBounds(restoredExpanded, show: true);
            UpdateSurfaceClips();
        }
    }

    internal void HandleTaskbarRecreated()
    {
        if (_closing || _hwnd == IntPtr.Zero || IsContained) return;
        _desktopLayer?.Reattach();
    }

    private void DesktopRepairTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_closing || !_runtimeVisible || IsContained || _widgetGesture.IsCompleting || _resizeGesture.IsCompleting) return;
        if (IsDock)
        {
            if (_positionOnFallbackDisplay && !_animating && !_pressActive && !_widgetDragging && _canvasResize is null)
            {
                _ = DisplayPlacementService.ResolveDisplay(_definition.DockCenter, out bool dockStillFallback);
                if (!dockStillFallback)
                {
                    HandleDisplayTopologyChanged();
                }
            }
            return;
        }
        if (!_expanded && !_animating && !_pressActive && !_widgetDragging && _canvasResize is null)
        {
            if (_definition.PlacementMode == OrganizerPlacementMode.Station)
            {
                DisplayInfo display = DisplayPlacementService.ResolveDisplay(_definition.Position, out bool isFallback);
                _positionOnFallbackDisplay = isFallback;
                _stationDisplay = display;
                NativeMethods.RECT anchor = DisplayPlacementService.CalculateStationAnchor(display, _definition.DockEdge, _definition.Position);
                if (!RectsEqual(anchor, _compactBounds))
                {
                    _compactBounds = anchor;
                }
                if (NativeMethods.IsWindowVisible(_hwnd)) _appWindow?.Hide();
                return;
            }
            if (_positionOnFallbackDisplay)
            {
                _ = DisplayPlacementService.ResolveDisplay(_definition.Position, out bool stillFallback);
                if (!stillFallback)
                {
                    HandleDisplayTopologyChanged();
                    return;
                }
                // Preserve saved coordinates while the original physical monitor is offline.
                _desktopLayer?.Reattach();
                return;
            }
            if (_definition.PlacementMode == OrganizerPlacementMode.Positioned)
            {
                _ = DisplayPlacementService.ResolveDisplay(_definition.Position, out bool positionedFallback);
                if (positionedFallback)
                {
                    _positionOnFallbackDisplay = true;
                    _desktopLayer?.Reattach();
                    return;
                }
                if (!_positionedRepairInFlight)
                {
                    _ = RepairPositionedOffUiThreadAsync();
                }
            }
            else
            {
                DisplayInfo display = DisplayPlacementService.ResolveDisplay(_definition.Position, out bool isFallback);
                if (isFallback)
                {
                    _positionOnFallbackDisplay = true;
                    _desktopLayer?.Reattach();
                    return;
                }
                int compactWidth = DipToPx(GetCompactWidthDip(), display.Scale);
                int compactHeight = DipToPx(GetCompactHeightDip(), display.Scale);
                NativeMethods.RECT work = display.Work;
                bool hasVisibleEdgePosition = _compactBounds.Left < work.Left || _compactBounds.Top < work.Top ||
                    _compactBounds.Right > work.Right || _compactBounds.Bottom > work.Bottom;
                bool clampAlignmentFrame = _definition.PlacementMode == OrganizerPlacementMode.Floating &&
                    (_host.State.GlobalSettings.WindowAlignmentEnabled || hasVisibleEdgePosition ||
                     _definition.Position is { } savedPos &&
                     (savedPos.XDip < 0 || savedPos.YDip < 0 ||
                      savedPos.XDip * display.Scale + compactWidth > work.Width ||
                      savedPos.YDip * display.Scale + compactHeight > work.Height));
                WindowAlignmentInsets? alignmentInsets = clampAlignmentFrame
                    ? CalculateCompactAlignmentInsets(compactWidth, compactHeight, display.Scale)
                    : null;
                NativeMethods.RECT corrected = DisplayPlacementService.HasSavedLocation(_definition.Position)
                    ? DisplayPlacementService.RestoreToDisplay(_definition.Position, display, compactWidth, compactHeight, alignmentInsets)
                    : alignmentInsets is WindowAlignmentInsets insets
                        ? WindowAlignmentMath.ClampFrame(_compactBounds, work, insets)
                        : DisplayPlacementService.Clamp(_compactBounds, work);
                if (!RectsEqual(corrected, _compactBounds))
                {
                    _compactBounds = corrected;
                    ApplyBounds(_compactBounds, show: true);
                }
            }
            _desktopLayer?.Reattach();
        }
    }

    private async Task RepairPositionedOffUiThreadAsync()
    {
        _positionedRepairInFlight = true;
        try
        {
            NativeMethods.RECT snapshotBounds = _compactBounds;
            DesktopGridPlacement? placement = await _host.FindCurrentPositionedPlacementAsync(_definition.Id, snapshotBounds);
            if (_closing || _expanded || _animating || _pressActive || _widgetDragging ||
                _positionOnFallbackDisplay || _definition.PlacementMode != OrganizerPlacementMode.Positioned)
            {
                return;
            }
            if (placement is not null && RectsEqual(snapshotBounds, _compactBounds) && !RectsEqual(placement.Bounds, _compactBounds))
            {
                MoveToPositionedPlacement(placement.Bounds, placement.CompactScale);
                _definition.Position = DisplayPlacementService.Capture(_compactBounds, _hwnd);
                _ = SaveStateAsync();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("后台修复定位收纳窗网格位置失败。", ex);
        }
        finally
        {
            _positionedRepairInFlight = false;
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _host.EndOrganizerDragHover(this);
        StopDropScroll();
        Activated -= MainWindow_Activated;
        Activated -= OrganizerTitleWindow_Activated;
        Closed -= MainWindow_Closed;
        if (_appWindow is not null)
        {
            _appWindow.Changed -= MainAppWindow_Changed;
            _appWindow.Closing -= MainAppWindow_Closing;
        }
        CompactThumbnailHost.SizeChanged -= SurfaceHost_SizeChanged;
        ExpandedPanel.SizeChanged -= SurfaceHost_SizeChanged;
        ExpandedPanel.LayoutUpdated -= ExpandedPanel_LayoutUpdated;
        WindowRoot.SizeChanged -= SurfaceHost_SizeChanged;
        WindowRoot.Loaded -= WindowRoot_Loaded;
        if (_subscribedXamlRoot is not null)
        {
            _subscribedXamlRoot.Changed -= WindowRootXamlRoot_Changed;
            _subscribedXamlRoot = null;
        }
        ExpandedView.RemoveHandler(UIElement.PointerPressedEvent, _expandedPointerPressedHandler);
        ExpandedView.RemoveHandler(UIElement.PointerMovedEvent, _expandedPointerMovedHandler);
        ExpandedView.RemoveHandler(UIElement.PointerReleasedEvent, _expandedPointerReleasedHandler);
        ExpandedView.RemoveHandler(UIElement.PointerCanceledEvent, _expandedPointerCanceledHandler);
        ExpandedView.RemoveHandler(UIElement.PointerCaptureLostEvent, _expandedPointerCaptureLostHandler);
        ExpandedView.RemoveHandler(UIElement.PointerWheelChangedEvent, _expandedPointerWheelChangedHandler);
        WindowRoot.RemoveHandler(UIElement.PointerPressedEvent, _rootPointerPressedHandler);
        WindowRoot.PointerEntered -= WindowRoot_PointerEntered;
        WindowRoot.PointerExited -= WindowRoot_PointerExited;
        _compactClicks.Reset();
        DisposeHoverWave();
        try
        {
            if (_compactBackdropAttached) _compactBackdrop.DetachAndClose();
            _expandedBackdrop.DetachAndClose();
        }
        catch (Exception ex) { AppLogger.Error("Organizer backdrop close failed.", ex); }
        _animationTrace?.Finish("window-closed");
        _closing = true;
        EndKeyboardNavigation();
        CancelFileRename();
        ClearIncomingDockGap(refresh: false);
        _host.RefreshDockRunningSubscription();
        ++_transitionRequestVersion;
        _host.CloseExpansionModeCoordinator(OrganizerId);
        ClearWindowAlignment();
        _pendingIconLoads.Clear();
        _windowLifetime.Cancel();
        _widgetGesture.Invalidate();
        _resizeGesture.Invalidate();
        _pressActive = false;
        _nativeMouseCapture = false;
        _canvasResize = null;
        _canvasResizeCaptured = false;
        _animating = false;
        try { CompleteUnifiedResize(); }
        catch (Exception ex) { AppLogger.Error("关闭时提交统一展开大小失败。", ex); }
        _host.NotifyDockOpenStateChanged();
        _stationReady = false;
        _host.ThemeChanged -= Host_ThemeChanged;
        if (_itemReorderSession is not null) CancelItemReorder(runPendingRefresh: false);
        ShutdownItemDragBoundaryHook();
        StopNativeItemMotionRendering(snapToTargets: true);
        _desktopRepairTimer.Stop();
        _watcherDebounceTimer.Stop();
        _watcherCooldownTimer.Stop();
        StopStoragePathRetryTimer();
        _shellPreparationCancellation?.Cancel();
        _shellPreparationCancellation = null;
        _interactionSaveTimer.Stop();
        ItemsScrollView.ScrollCompleted -= ItemsScrollView_ScrollCompleted;
        StopSmoothScrollRendering();
        _host.SetOrganizerPointerPolling(this, false);
        _externalHoverTimer.Stop();
        _longPressTimer.Stop();
        StopCanvasResizeRendering();
        StopDragClock();
        CancellationTokenSource? closingTransition = _transitionCancellation;
        _transitionCancellation = null;
        closingTransition?.Cancel();
        closingTransition?.Dispose();
        _compactClip?.Dispose();
        _expandedClip?.Dispose();
        _compactSurface.Dispose();
        _expandedSurface.Dispose();
        _compactEdgeSurface.Dispose();
        _expandedEdgeSurface.Dispose();
        _windowAlignmentGuide?.Dispose();
        _windowAlignmentGuide = null;
        _outsideClickHook?.Dispose();
        _watcherRecovery.Dispose();
        _storagePathWatcher?.Dispose();
        _watcher?.Dispose();
        _watcher = null;
        foreach (IntPtr edgeWindow in _canvasResizeEdgeWindows)
        {
            RestoreCanvasResizeWindowProc(edgeWindow);
            if (NativeMethods.IsWindow(edgeWindow)) _ = NativeMethods.DestroyWindow(edgeWindow);
        }
        _canvasResizeEdgeWindows.Clear();
        foreach (IntPtr window in _canvasResizeOriginalWindowProcs.Keys.ToArray())
            RestoreCanvasResizeWindowProc(window);
        if (_hwnd != IntPtr.Zero)
        {
            _ = NativeMethods.RemoveWindowSubclass(_hwnd, _gestureWindowProc, GestureSubclassId);
        }
        _desktopLayer?.Dispose();
    }

    private void ShowMessage(string message, InfoBarSeverity severity)
    {
        if (severity is InfoBarSeverity.Warning or InfoBarSeverity.Error)
            _host.ReportOperationError("TuckPane", message, _hwnd, _definition.Position?.MonitorDevice);
        else
            _host.LogStatus("TuckPane", message);
    }

    private async Task SaveStateAsync()
    {
        try
        {
            CommitUnifiedWheelEdit();
            await _host.SaveStateAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Error("保存配置失败。", ex);
            if (!_closing) ShowMessage(AppStrings.Get("SaveConfigurationError"), InfoBarSeverity.Warning);
        }
    }

    internal Guid OrganizerId => _definition.Id;
    internal Guid? ContainerOrganizerId => _definition.ContainerOrganizerId;
    internal OrganizerPlacementMode DefinitionPlacementMode => _definition.PlacementMode;
    internal bool IsAnimating => _animating;
    private bool IsContained => _definition.ContainerOrganizerId is not null;
    internal bool IsExpanded => _expanded || _animating;
    internal bool IsShellDragActive => Volatile.Read(ref _shellDragActive);
    internal void RefreshOrganizerName()
    {
        UpdateOrganizerName();
    }

    internal void RefreshContainedOrganizerName(Guid organizerId, string name)
    {
        WidgetItem? item = _items.FirstOrDefault(candidate => candidate.OrganizerId == organizerId);
        if (item is null) return;
        item.ApplyValue(new WidgetItem(name, item.FullPath, item.RelativeName, item.Kind, item.NoteId, item.OrganizerId));
        RefreshOrganizerPreview(organizerId);
    }
    private void HandleOutsideClick(NativeMethods.POINT clickPoint)
    {
        if (_host.ContainsExpandedContainedChildPoint(_definition.Id, clickPoint)) return;
        _ = RunSafelyAsync(CollapseAsync, "外部点击收起失败");
    }

    private async Task RunSafelyAsync(Func<Task> action, string context)
    {
        try
        {
            if (_closing) return;
            await action();
        }
        catch (OperationCanceledException) when (_closing) { }
        catch (Exception ex)
        {
            AppLogger.Error(context, ex);
            if (!_closing) ShowMessage("操作失败，请稍后重试。", InfoBarSeverity.Warning);
        }
    }

    internal void ApplyOutsideClickSetting()
    {
        if (_definition.PlacementMode != OrganizerPlacementMode.Station &&
            !StaysExpanded && !_changingExpansionMode &&
            _expanded && !_animating && _host.State.GlobalSettings.CollapseOnOutsideClick)
            _outsideClickHook?.Start();
        else
            _outsideClickHook?.Stop();
    }
    internal int FileCount => _items.Count(item => item.Kind is not (WidgetItemKind.Note or WidgetItemKind.Organizer));
    internal Task RefreshNotesAsync() => RefreshCatalogAsync(notifyUnsupported: false);
    internal Task RefreshContainedOrganizerItemsAsync() => RefreshCatalogAsync(notifyUnsupported: false);
    internal IReadOnlyList<WidgetItem> ItemSnapshot => _items;
    internal bool StorageExists => _storage.Exists;
    internal NativeMethods.RECT CompactBounds => _compactBounds;
    internal double AppliedCompactScale => _appliedCompactScale;

    internal bool TryGetCompactDropBounds(out NativeMethods.RECT bounds)
    {
        bounds = default;
        if (_closing || _appWindow is not { IsVisible: true } ||
            _animating || _definition.PlacementMode == OrganizerPlacementMode.Station)
            return false;
        if (IsContained)
        {
            return TryGetLogicalWindowRect(out bounds) && bounds.Width > 0 && bounds.Height > 0;
        }
        if (_expanded) return false;
        return TryGetCompactAlignmentFrame(out bounds);
    }

    internal Task ExpandForOrganizerDragAsync() =>
        _closing || _definition.PlacementMode == OrganizerPlacementMode.Station
            ? Task.CompletedTask
            : ExpandAsync();

    internal bool TryGetWindowAlignmentFrame(out NativeMethods.RECT bounds)
    {
        bounds = default;
        if (_closing || _appWindow is not { IsVisible: true } ||
            IsContained || _animating || !OrganizerInteractionMath.ShouldUseWindowAlignment(
                true, _expanded, _definition.PlacementMode, false, IsPermanentlyExpanded)) return false;
        return TryGetVisibleAlignmentFrame(_expanded ? ExpandedPanel : CompactThumbnailHost, out bounds);
    }

    internal void RefreshWindowAlignmentSetting()
    {
        if (!_host.State.GlobalSettings.WindowAlignmentEnabled) ClearWindowAlignment();
    }

    internal bool ContainsScreenPoint(NativeMethods.POINT point) =>
        !_closing && _expanded && TryGetLogicalWindowRect(out NativeMethods.RECT bounds) &&
        (IsDock ? DockContainsScreenPoint(point) : DragBoundaryMath.Contains(bounds, point) ||
            HasHoverPresentation && TryScreenToHoverViewport(point, out Point hoverPoint) && HoverItemAtViewportPoint(hoverPoint) is not null);

    internal bool TryGetOrganizerDropIndex(NativeMethods.POINT screenPoint, out int insertionIndex) =>
        TryGetOrganizerDropIndex(screenPoint, out insertionIndex, out _);

    internal bool TryGetOrganizerDropIndex(NativeMethods.POINT screenPoint, out int insertionIndex, out IconRowTarget? rowTarget)
    {
        rowTarget = null;
        insertionIndex = 0;
        if (_animating || !ContainsScreenPoint(screenPoint)) return false;
        NativeMethods.POINT clientPoint = screenPoint;
        if (!NativeMethods.ScreenToClient(_hwnd, ref clientPoint)) return false;
        double scale = Math.Max(1, WindowRoot.XamlRoot?.RasterizationScale ?? 1);
        if (IsDock)
        {
            if (IsReturningContainedDockDrag && _itemReorderSession is { } returning)
            {
                UpdateIncomingDockGap(screenPoint, this);
                insertionIndex = returning.TargetIndex + (returning.SourceIndex < returning.TargetIndex ? 1 : 0);
                return true;
            }
            if (_dockIncomingOwner is not null) UpdateIncomingDockGap(screenPoint, _dockIncomingOwner);
            Point dockOrigin = ExpandedView.TransformToVisual(WindowRoot).TransformPoint(new Point());
            insertionIndex = _dockIncomingGap?.Index ?? _dockGeometry.InsertionIndex(new Vector2((float)(clientPoint.X / scale - dockOrigin.X), (float)(clientPoint.Y / scale - dockOrigin.Y)));
            return true;
        }
        Point scrollOrigin;
        Point origin;
        try
        {
            scrollOrigin = ItemsScrollView.TransformToVisual(WindowRoot).TransformPoint(new Point());
            origin = ItemsRepeater.TransformToVisual(WindowRoot).TransformPoint(new Point());
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        double clientXDip = clientPoint.X / scale;
        double clientYDip = clientPoint.Y / scale;
        if (clientXDip < scrollOrigin.X || clientYDip < scrollOrigin.Y ||
            clientXDip > scrollOrigin.X + ItemsScrollView.ActualWidth ||
            clientYDip > scrollOrigin.Y + ItemsScrollView.ActualHeight) return false;
        double x = clientXDip - origin.X;
        double y = clientYDip - origin.Y;
        Size viewport = GetItemsViewportSize();
        (double width, double height) = GetItemCellSizeDip(viewport.Width, viewport.Height);
        double gap = GetItemLayoutGapDip();
        if (IsCompactList)
        {
            int compactRow = Math.Max(0, (int)Math.Floor(Math.Max(0, y) / Math.Max(1, height + gap)));
            int compactCandidate = compactRow;
            if (y - compactRow * (height + gap) > height / 2) compactCandidate++;
            insertionIndex = Math.Clamp(compactCandidate, 0, _items.Count);
            return true;
        }

        var target = IconRowLayout.HitTest(_rowLayout.Rows, x, y, width, height, gap);
        rowTarget = _host.State.GlobalSettings.AutoFillIconRows ? null : target;
        insertionIndex = _rowLayout.Rows.Take(target.Row).Sum() + target.Column;
        return true;
    }

    internal void RefreshOrganizerPreview(Guid organizerId)
    {
        RenderCompactPreview();
        string key = OrganizerContainment.ItemKey(organizerId);
        if (TryGetRealizedItemHost(key, out Border host) &&
            _items.FirstOrDefault(item => item.RelativeName.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } item)
        {
            PrepareItemElement(host, item, loadIcon: true);
        }
    }

    private async void NewTodoMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            NativeMethods.POINT anchor = _contextMenuScreenPoint;
            if (anchor.X == 0 && anchor.Y == 0 && TryGetLogicalWindowRect(out NativeMethods.RECT bounds))
            {
                anchor = new NativeMethods.POINT
                {
                    X = bounds.Left + bounds.Width / 2,
                    Y = bounds.Top + bounds.Height / 2
                };
            }
            await _host.CreateTodoAsync(_definition.Id, anchor);
            await WaitForNextRenderAsync(CancellationToken.None);
            ScrollToEnd(animated: true);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法创建待办。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void ToggleContentModeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? error = await _host.ToggleOrganizerExpandedContentModeAsync(_definition.Id);
            if (error is not null) ShowMessage(error, InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            AppLogger.Error("无法切换收纳窗内容模式。", ex);
            ShowMessage(ex.Message, InfoBarSeverity.Error);
        }
    }

    private static bool IsDocumentItem(WidgetItem item) =>
        item.Kind is WidgetItemKind.Note or WidgetItemKind.PortableNote or WidgetItemKind.PortableTodo;

    private BitmapImage GetDocumentIcon(WidgetItem item) =>
        item.Kind == WidgetItemKind.PortableTodo ? _host.TodoIcon : _host.NoteIcon;

    internal async Task<bool> ImportFromPeerAsync(string path)
    {
        IReadOnlyList<TransferOutcome> outcomes = await _host.TransferQueue.RunAsync(
            token => _storage.ImportBatchAsync([path], progress: null, token));
        RebindMovedPortableWindows(outcomes);
        bool moved = outcomes.Any(outcome => outcome.Status is TransferStatus.Moved or TransferStatus.ShortcutCreated);
        if (moved)
        {
            StartWatcher();
            await RefreshCatalogAsync(notifyUnsupported: false);
        }
        return moved;
    }

    private void RebindMovedPortableWindows(IEnumerable<TransferOutcome> outcomes)
    {
        foreach (TransferOutcome outcome in outcomes)
        {
            if (outcome.Status == TransferStatus.Moved && outcome.DestinationPath is { } destination)
                _host.RebindPortableWindowAfterMove(outcome.SourcePath, destination);
        }
    }

    internal Task CollapseForPeerAsync() => CollapseAsync();

    internal void SetVisible(bool visible)
    {
        if (!visible)
        {
            EndKeyboardNavigation();
            _compactClicks.Reset();
            StopDropScroll();
        }
        if (IsDock && _appWindow is not null)
        {
            _runtimeVisible = visible;
            if (visible) { _desktopLayer?.BringAboveDesktopPeers(); ApplyDockLayout(); }
            else { ResetHoverWave(); _appWindow.Hide(); }
            return;
        }
        ResetHoverWave();
        if (_appWindow is null) return;
        if (!visible) StopCanvasResizeForHide();
        if (IsContained)
        {
            if (visible) _appWindow.Hide();
            else SetContained(true);
            RefreshPerformanceSettings();
            return;
        }
        if (_definition.PlacementMode == OrganizerPlacementMode.Station)
        {
            _stationVisible = visible;
            if (visible && _expanded)
            {
                _desktopLayer?.SetExpanded(true, stayTopmost: true);
                ApplyBounds(CalculateExpandedBounds(_compactBounds), show: true);
            }
            else _appWindow.Hide();
            RefreshPerformanceSettings();
            return;
        }
        _runtimeVisible = visible;
        if (!visible)
        {
            ++_modeVisibilityVersion;
            _pendingExpansionModeApply |= _animating || _changingExpansionMode;
            ++_transitionRequestVersion;
            _transitionCancellation?.Cancel();
            _animating = false;
            _host.NotifyDockOpenStateChanged();
            QueueFlushPendingDisplayTopologyRefresh();
        }
        if (visible)
        {
            _desktopLayer?.BringAboveDesktopPeers();
            if (_pendingExpansionModeApply)
            {
                _ = RunSafelyAsync(ApplyExpansionModeAsync, "恢复窗口展开模式失败");
                return;
            }
            if (_expanded && ShouldRememberExpandedPosition() && _definition.ExpandedPosition is { } rememberedExpanded)
            {
                DisplayInfo expandedDisplay = DisplayPlacementService.ResolveDisplay(rememberedExpanded, out bool expandedFallback);
                _expandedPositionOnFallbackDisplay = expandedFallback;
                NativeMethods.RECT sizeRef = TryGetLogicalWindowRect(out NativeMethods.RECT currentRect) &&
                    currentRect.Width > 0 && currentRect.Height > 0
                    ? currentRect
                    : CalculateExpandedBounds(_compactBounds, expandedDisplay);
                ApplyBounds(DisplayPlacementService.RestoreToDisplay(
                    rememberedExpanded, expandedDisplay, sizeRef.Width, sizeRef.Height,
                    CalculateExpandedAlignmentInsets(expandedDisplay.Scale)), show: true);
            }
            else if (IsPermanentlyExpanded && _expanded && TryGetLogicalWindowRect(out NativeMethods.RECT current))
                ApplyBounds(current, show: true);
            else ApplyBounds(_expanded ? CalculateExpandedBounds(_compactBounds) : _compactBounds, show: true);
            if (IsPermanentlyExpanded && !_expanded) _ = RunSafelyAsync(ExpandAsyncForMode, "恢复展开模式失败");
        }
        else
        {
            _appWindow.Hide();
        }
        RefreshPerformanceSettings();
    }

    internal Task ExpandContainedAsync(NativeMethods.RECT anchor)
    {
        if (!IsContained || anchor.Width <= 0 || anchor.Height <= 0) return Task.CompletedTask;
        _containedAnchorBounds = anchor;
        return ExpandAsync();
    }

    internal void MoveContainedDragPreview(NativeMethods.POINT cursor, MainWindow container)
    {
        ResetHoverWave();
        if (!IsContained || _appWindow is null) return;
        if (_hasContainedDragPreview &&
            _containedDragPreviewOwner == container._hwnd &&
            cursor.X == _lastContainedDragPreviewCursor.X &&
            cursor.Y == _lastContainedDragPreviewCursor.Y) return;
        DisplayInfo display = DisplayPlacementService.ForBounds(new NativeMethods.RECT
        {
            Left = cursor.X,
            Top = cursor.Y,
            Right = cursor.X + 1,
            Bottom = cursor.Y + 1
        });
        int width = Math.Max(1, _compactBounds.Width);
        int height = Math.Max(1, _compactBounds.Height);
        var desired = new NativeMethods.RECT
        {
            Left = cursor.X - width / 2,
            Top = cursor.Y - height / 2,
            Right = cursor.X - width / 2 + width,
            Bottom = cursor.Y - height / 2 + height
        };
        NativeMethods.RECT bounds = DisplayPlacementService.CalculateDraggedBounds(desired, cursor, cursor, display.Work);
        _hasContainedDragPreview = true;
        _lastContainedDragPreviewCursor = cursor;
        _lastContainedDragPreviewBounds = bounds;
        _containedDragPreviewOwner = container._hwnd;
        ExpandedView.Visibility = Visibility.Collapsed;
        CompactView.Visibility = Visibility.Visible;
        UpdateSurfaceClips();
        _desktopLayer?.SetExpanded(true, stayTopmost: true);
        _desktopLayer?.SetTransientOwner(container._hwnd);
        ApplyBounds(bounds, show: true);
    }

    internal void SetContained(bool contained)
    {
        if (_appWindow is null) return;
        _hasContainedDragPreview = false;
        _containedDragPreviewOwner = IntPtr.Zero;
        _host.QueueUnifiedExpandedDisplayRefresh();
        if (contained)
        {
            ++_transitionRequestVersion;
            _transitionCancellation?.Cancel();
            _expanded = false;
            _animating = false;
            _host.NotifyDockOpenStateChanged();
            CompactView.Visibility = Visibility.Collapsed;
            ExpandedView.Visibility = Visibility.Collapsed;
            _desktopLayer?.SetExpanded(false, showWindow: false);
            _appWindow.Hide();
            RefreshPerformanceSettings();
            _host.NotifyCollapsed(this);
            return;
        }
        _runtimeVisible = true;
        ShowCompactPlacement(_compactBounds);
    }

    internal void FinishResizeForExit(bool saveAsync = true)
    {
        if (_canvasResize is not null) StopCanvasResizeForHide(saveAsync);
    }

    internal bool SuspendInteractionSaveForExit()
    {
        if (!_interactionSaveTimer.IsRunning) return false;
        _interactionSaveTimer.Stop();
        return true;
    }

    internal void RestoreInteractionSaveAfterExitFailure()
    {
        if (!_closing && !_interactionSaveTimer.IsRunning) _interactionSaveTimer.Start();
    }

    internal void ClosePermanently()
    {
        _host.EndOrganizerDragHover(this);
        _compactClicks.Reset();
        if (_compactBackdropAttached) _compactBackdrop.DetachAndClose();
        _expandedBackdrop.DetachAndClose();
        _closing = true;
        CancelFileRename();
        ClearIncomingDockGap(refresh: false);
        try { CompleteUnifiedResize(); }
        catch (Exception ex) { AppLogger.Error("关闭时提交统一展开大小失败。", ex); }
        ++_transitionRequestVersion;
        _host.CloseExpansionModeCoordinator(OrganizerId);
        Close();
    }

    internal void ApplyDefinition(OrganizerVisualChange changes)
    {
        _compactClicks.Reset();
        if (IsDock)
        {
            ResetHoverWave();
            UpdateOrganizerName();
            ApplyDockLayout();
            ApplyTheme();
            return;
        }
        ResetHoverWave();
        ApplyExpandedContentInset();
        if (_itemReorderSession is not null) CancelItemReorder();
        if ((changes & (OrganizerVisualChange.ExpandedContentMode | OrganizerVisualChange.PlacementMode)) != 0)
        {
            _gridScrollState = _gridScrollState with { Remainder = 0 };
            _compactListScrollState = _compactListScrollState with { Remainder = 0 };
        }
        if ((changes & (OrganizerVisualChange.PlacementMode | OrganizerVisualChange.ExpandedContentMode)) != 0)
        {
            ApplyExpandedContentInset();
            if ((changes & OrganizerVisualChange.PlacementMode) != 0) ApplyLanguage();
        }
        if ((changes & (OrganizerVisualChange.Name | OrganizerVisualChange.NameScale)) != 0) UpdateOrganizerName();
        if ((changes & (OrganizerVisualChange.CompactScale | OrganizerVisualChange.NameScale | OrganizerVisualChange.PlacementMode)) != 0)
        {
            ApplyCompactScale(repositionWindow: !_expanded && !_animating);
        }

        if ((changes & OrganizerVisualChange.ItemScale) != 0) UpdateCompactPreviewItemScale();
        bool changesExpandedGeometry = (changes & (OrganizerVisualChange.Layout | OrganizerVisualChange.CanvasScale | OrganizerVisualChange.ExpandedContentMode)) != 0 ||
            _definition.PlacementMode == OrganizerPlacementMode.Station && (changes & OrganizerVisualChange.ItemScale) != 0;
        if ((_expanded || _animating) && changesExpandedGeometry)
        {
            _transitionCancellation?.Cancel();
            _transitionCancellation?.Dispose();
            _transitionCancellation = null;
            if (!TryGetLogicalWindowRect(out NativeMethods.RECT current)) current = CalculateExpandedBounds(_compactBounds);
            NativeMethods.RECT target = _definition.PlacementMode == OrganizerPlacementMode.Station
                ? CalculateExpandedBounds(_compactBounds)
                : CalculateExpandedBoundsAroundCenter(current);
            _expanded = true;
            _animating = false;
            _host.NotifyDockOpenStateChanged();
            _transitionProgress = 1;
            _transitionVelocity = 0;
            ClearStationTransitionVisuals();
            ApplyBounds(target, show: true);
            CompactView.Visibility = Visibility.Collapsed;
            ExpandedView.Visibility = Visibility.Visible;
            ExpandedView.Opacity = 1;
            GetExpandedCompositionVisual().Scale = Vector3.One;
            ConfigureItemsLayout();
            UpdateSurfaceClips();
            QueueFlushPendingDisplayTopologyRefresh();
        }
        else if (_expanded && (changes & (OrganizerVisualChange.ItemScale | OrganizerVisualChange.CompactListItemScale)) != 0)
        {
            ClearStationTransitionVisuals();
            ConfigureItemsLayout();
        }
        if ((changes & OrganizerVisualChange.PlacementMode) != 0) RefreshPerformanceSettings();
        if (IsPermanentlyExpanded && _expanded && changesExpandedGeometry) CaptureExpandedPosition(userInitiated: false);
    }

    internal void RecreateStorage()
    {
        _storage.EnsureCreated();
        StartWatcher();
        _ = RefreshCatalogAsync(notifyUnsupported: false, refreshIcons: true);
    }

    private void ApplyTheme()
    {
        _animationTrace?.Metrics.RecordWork(AnimationTraceWork.ThemeApplication);
        ThemeValues theme = _host.State.GlobalSettings.GetTheme(OrganizerKinds.ThemeFor(_definition.PlacementMode));
        bool highContrast = _accessibilitySettings.HighContrast;
        var contrastText = highContrast ? _uiSettings.UIElementColor(UIElementType.WindowText) : default;
        var captionBrush = (SolidColorBrush)WindowRoot.Resources["OrganizerCaptionBrush"];
        var captionColor = highContrast ? _uiSettings.UIElementColor(UIElementType.Window) :
            ColorHelper.FromArgb(170, 23, 34, 42);
        if (captionBrush.Color != captionColor) captionBrush.Color = captionColor;
        if (highContrast)
        {
            uint argb = 0xff000000u | (uint)captionColor.R << 16 | (uint)captionColor.G << 8 | captionColor.B;
            // This is a rendering override. FullyTransparent still takes precedence for the Dock.
            theme = theme with { ColorArgb = argb, SolidColorMode = true, SolidOpacity = 1 };
        }
        bool dark = ThemePalette.IsDark(theme);
        WindowRoot.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        if (_dockDotBrush is not null)
            _dockDotBrush.Color = highContrast ? contrastText : dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        bool useEffects = _uiSettings.AdvancedEffectsEnabled && !highContrast;
        _compactBackdrop.SetTheme(theme, useEffects);
        _expandedBackdrop.SetTheme(theme, useEffects);
        _compactSurface.SetTheme(theme, useEffects);
        _expandedSurface.SetTheme(theme, useEffects);
        _compactEdgeSurface.SetTheme(theme, useEffects);
        _expandedEdgeSurface.SetTheme(theme, useEffects);
        _compactEdgeSurface.SetEnabled(_host.State.GlobalSettings.EdgeGlowEnabled && !highContrast);
        _expandedEdgeSurface.SetEnabled(_host.State.GlobalSettings.EdgeGlowEnabled && !highContrast);
        var foregroundColor = highContrast ? contrastText : ThemePalette.ForegroundColor(theme);
        var foreground = new SolidColorBrush(foregroundColor);
        DockEmptyAddIcon.Foreground = foreground;
        var textColor = highContrast ? contrastText :
            ThemePalette.ResolveOrganizerTextColor(_host.State.GlobalSettings.OrganizerTextColor, theme);
        if (_organizerTextBrush.Color != textColor) _organizerTextBrush.Color = textColor;
        CompactNameText.Foreground = _organizerTextBrush;
        ExpandedNameText.Foreground = _organizerTextBrush;
        _hoveredItemBrush.Color = ColorHelper.FromArgb(22, foregroundColor.R, foregroundColor.G, foregroundColor.B);
        _pressedItemBrush.Color = ColorHelper.FromArgb(38, foregroundColor.R, foregroundColor.G, foregroundColor.B);
        _collapseHoverBrush.Color = ColorHelper.FromArgb(26, foregroundColor.R, foregroundColor.G, foregroundColor.B);
        _collapsePressedBrush.Color = ColorHelper.FromArgb(46, foregroundColor.R, foregroundColor.G, foregroundColor.B);
        CompactWarningBadge.Background = new SolidColorBrush(highContrast
            ? _uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent)
            : ColorHelper.FromArgb(184, 29, 35, 43));
        CompactWarningIcon.Foreground = new SolidColorBrush(highContrast
            ? _uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background)
            : ColorHelper.FromArgb(255, 255, 200, 87));
        ExpandedStorageWarning.Background = CompactWarningBadge.Background;
        ExpandedStorageWarningIcon.Foreground = CompactWarningIcon.Foreground;
        CollapseDash.Background = foreground;
        RefreshCollapseIndicator();
        CollapseButtonSurface.Background = CollapseButton.IsPointerOver ? _collapseHoverBrush : _transparentItemBrush;
        bool previewEdgeGlow = _host.State.GlobalSettings.EdgeGlowEnabled;
        if (_lastPreviewEdgeGlow != previewEdgeGlow)
        {
            _lastPreviewEdgeGlow = previewEdgeGlow;
            UpdateRealizedItems();
        }
    }

    private void Host_ThemeChanged(ThemeTarget? target)
    {
        if (target is null || target == OrganizerKinds.ThemeFor(_definition.PlacementMode)) ApplyTheme();
    }

    internal void MoveToPositionedPlacement(NativeMethods.RECT bounds, double runtimeScale)
    {
        _runtimeVisible = true;
        DisplayInfo display = DisplayPlacementService.ForBounds(bounds);
        _positionedCompactWidthDip = bounds.Width / display.Scale;
        _positionedCompactHeightDip = bounds.Height / display.Scale;
        ApplyCompactScale(repositionWindow: false, runtimeScale: runtimeScale, persistPosition: false);
        ShowCompactPlacement(bounds);
    }

    internal void MoveToFloatingPlacement(NativeMethods.RECT bounds)
    {
        _runtimeVisible = true;
        ApplyCompactScale(repositionWindow: false, persistPosition: false);
        ShowCompactPlacement(bounds);
    }

    internal void MoveToStationPlacement(NativeMethods.RECT anchor)
    {
        ApplyExpandedContentInset();
        UpdateOrganizerName();
        _transitionCancellation?.Cancel();
        _outsideClickHook?.Stop();
        UpdateCanvasResizeEdgeWindows(show: false);
        _expanded = false;
        _animating = false;
        _host.NotifyDockOpenStateChanged();
        _transitionProgress = 0;
        _transitionVelocity = 0;
        _compactBounds = anchor;
        _stationDisplay = DisplayPlacementService.ForBounds(anchor);
        CompactView.Visibility = Visibility.Collapsed;
        ExpandedView.Visibility = Visibility.Collapsed;
        ExpandedView.Opacity = 0;
        _desktopLayer?.SetExpanded(false, showWindow: false);
        _appWindow?.Hide();
        _host.NotifyCollapsed(this);
        ResetStationPointerDelay();
        RefreshPerformanceSettings();
        ApplyLanguage();
    }

    private void ShowCompactPlacement(NativeMethods.RECT bounds)
    {
        if (IsPermanentlyExpanded && _expanded)
        {
            _compactBounds = bounds;
            ApplyExpandedContentInset();
            UpdateOrganizerName();
            ApplyLanguage();
            ClearWindowAlignment();
            return;
        }
        ApplyExpandedContentInset();
        EnsureCompactBackdropAttached();
        UpdateOrganizerName();
        _transitionCancellation?.Cancel();
        _outsideClickHook?.Stop();
        UpdateCanvasResizeEdgeWindows(show: false);
        _expanded = false;
        _animating = false;
        _host.NotifyDockOpenStateChanged();
        _transitionProgress = 0;
        _transitionVelocity = 0;
        _compactBounds = bounds;
        ExpandedView.Visibility = Visibility.Collapsed;
        ExpandedView.Opacity = 0;
        CompactView.Visibility = Visibility.Visible;
        CompactView.Opacity = 1;
        UpdateSurfaceClips();
        _desktopLayer?.SetExpanded(false, showWindow: false);
        ApplyBounds(_compactBounds, show: true);
        _host.NotifyCollapsed(this);
        RefreshPerformanceSettings();
        ApplyLanguage();
    }

    internal bool IsCompactOrganizerDragActive => _widgetDragging && _widgetDragTopmost && !_draggingExpanded;

    internal bool IsOrganizerDragVisualActive => !_closing && (IsCompactOrganizerDragActive || _hasContainedDragPreview);

    internal void RaiseActiveCompactOrganizerDrag()
    {
        if (!IsOrganizerDragVisualActive) return;
        // Re-raise independently of pointer movement or preview geometry.
        _ = NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER);
    }

    private void ApplyCompactScale(bool repositionWindow = true, double? runtimeScale = null, bool persistPosition = true)
    {
        bool positioned = _definition.PlacementMode == OrganizerPlacementMode.Positioned;
        if (!positioned)
        {
            _positionedCompactWidthDip = 0;
            _positionedCompactHeightDip = 0;
        }
        double scale = runtimeScale ?? (_definition.PlacementMode == OrganizerPlacementMode.Positioned
            ? _appliedCompactScale
            : _definition.CompactScale);
        double previousScale = _appliedCompactScale > 0 ? _appliedCompactScale : scale;
        double compactNameScale = _host.State.GlobalSettings.ResolveCompactNameScale(_definition.PlacementMode);
        _appliedCompactScale = scale;
        CompactView.Width = GetCompactWidthDip();
        CompactView.Height = GetCompactHeightDip();
        CompactTile.Width = 39 * scale;
        CompactTile.Height = 39 * scale;
        UpdateCompactThumbnailMetrics();
        UpdateCompactPreviewItemScale();
        double captionWidth = CompactView.Width - 12;
        CompactNameText.MaxWidth = Math.Max(1, positioned ? captionWidth :
            Math.Min(captionWidth, 72 * scale * compactNameScale));
        CompactNameText.FontSize = positioned
            ? 13 * compactNameScale
            : 13 * scale * compactNameScale;
        CompactView.RowDefinitions[0].Height = new GridLength(39 * scale);
        CompactView.RowDefinitions[1].Height = new GridLength(positioned ? 4 : 4 * scale);
        CompactView.RowDefinitions[2].Height = new GridLength(positioned
            ? Math.Max(1, CompactView.Height - 39 * scale - 4)
            : 23 * scale * compactNameScale);

        if (_hwnd != IntPtr.Zero && HasInitializedPlacementBounds)
        {
            if (_definition.PlacementMode == OrganizerPlacementMode.Station)
            {
                DisplayInfo stationDisplay = DisplayPlacementService.ResolveDisplay(_definition.Position, out _);
                _compactBounds = DisplayPlacementService.CalculateStationAnchor(stationDisplay, _definition.DockEdge, _definition.Position);
                if (repositionWindow && NativeMethods.IsWindowVisible(_hwnd)) _appWindow?.Hide();
                UpdateSurfaceClips();
                return;
            }
            NativeMethods.RECT previousBounds = _compactBounds;
            DisplayInfo display = DisplayPlacementService.ForBounds(_compactBounds);
            int width = DipToPx(GetCompactWidthDip(), display.Scale);
            int height = DipToPx(GetCompactHeightDip(), display.Scale);
            int iconCenterX = _compactBounds.Left + _compactBounds.Width / 2;
            int iconCenterY = _compactBounds.Top + DipToPx(19.5 * previousScale, display.Scale);
            _compactBounds.Left = iconCenterX - width / 2;
            _compactBounds.Top = iconCenterY - DipToPx(19.5 * scale, display.Scale);
            _compactBounds.Right = _compactBounds.Left + width;
            _compactBounds.Bottom = _compactBounds.Top + height;
            bool useCompactAlignment = _definition.PlacementMode == OrganizerPlacementMode.Floating &&
                (_host.State.GlobalSettings.WindowAlignmentEnabled ||
                 _compactBounds.Left < display.Work.Left || _compactBounds.Top < display.Work.Top ||
                 _compactBounds.Right > display.Work.Right || _compactBounds.Bottom > display.Work.Bottom);
            _compactBounds = useCompactAlignment
                ? WindowAlignmentMath.ClampFrame(_compactBounds, display.Work, CalculateCompactAlignmentInsets(width, height, display.Scale))
                : DisplayPlacementService.Clamp(_compactBounds, display.Work);
            if (repositionWindow && !IsContained)
            {
                ApplyBounds(_compactBounds, show: true);
            }
            if (persistPosition && !IsContained && !_positionOnFallbackDisplay && !IsDock &&
                _definition.PlacementMode == OrganizerPlacementMode.Floating &&
                !RectsEqual(previousBounds, _compactBounds))
            {
                _definition.Position = DisplayPlacementService.Capture(_compactBounds, _hwnd);
                _interactionSaveTimer.Stop();
                _interactionSaveTimer.Start();
            }
        }
        UpdateSurfaceClips();
    }

    private double GetCompactWidthDip() =>
        _definition.PlacementMode == OrganizerPlacementMode.Positioned && _positionedCompactWidthDip > 0
            ? _positionedCompactWidthDip
            : OrganizerLimits.CalculateCompactWindowWidthDip(
                _appliedCompactScale,
                _host.State.GlobalSettings.ResolveCompactNameScale(_definition.PlacementMode));

    private double GetCompactHeightDip() =>
        _definition.PlacementMode == OrganizerPlacementMode.Positioned && _positionedCompactHeightDip > 0
            ? _positionedCompactHeightDip
            : OrganizerLimits.CalculateCompactWindowHeightDip(
                _appliedCompactScale,
                _host.State.GlobalSettings.ResolveCompactNameScale(_definition.PlacementMode));

    private int GetExpandedTitleBandPx(double displayScale) =>
        _definition.PlacementMode == OrganizerPlacementMode.Station
            ? 0
            : (int)Math.Round(DisplayPlacementService.ExpandedTitleBandDip * displayScale);

    private NativeMethods.RECT CalculateExpandedBoundsAroundCenter(NativeMethods.RECT current)
    {
        var compactAtCenter = _compactBounds;
        int centerX = current.Left + current.Width / 2;
        DisplayInfo display = DisplayPlacementService.ForBounds(current) with
        {
            Scale = Math.Max(1, NativeMethods.GetDpiForWindow(_hwnd) / 96d)
        };
        int titleHeightPx = GetExpandedTitleBandPx(display.Scale);
        int panelHeightPx = Math.Max(1, current.Height - titleHeightPx);
        int centerY = current.Top + titleHeightPx + panelHeightPx / 2;
        compactAtCenter.Left = centerX - compactAtCenter.Width / 2;
        compactAtCenter.Right = compactAtCenter.Left + _compactBounds.Width;
        compactAtCenter.Top = centerY - DipToPx(19.5 * _appliedCompactScale, display.Scale);
        compactAtCenter.Bottom = compactAtCenter.Top + _compactBounds.Height;
        return CalculateExpandedBounds(compactAtCenter, _host.UsesUnifiedExpanded(_definition) ? display : null);
    }

    private bool NormalizeVisualScales(DisplayInfo display)
    {
        if (IsDock) return false;
        if (_host.UsesUnifiedExpanded(_definition)) return false;
        bool station = _definition.PlacementMode == OrganizerPlacementMode.Station;
        double canvas;
        double maximumItem;
        if (station)
        {
            canvas = Math.Clamp(_definition.CanvasScale, .1, 1.2);
            maximumItem = DisplayPlacementService.CalculateMaximumStationItemScale(display, _definition.Layout);
        }
        else
        {
            double minimumCanvas;
            if (_definition.ManualCanvasBaseWidthDip is double baseWidth &&
                _definition.ManualCanvasBaseHeightDip is double baseHeight)
            {
                (double minimumWidth, double minimumHeight) =
                    DisplayPlacementService.CalculateMinimumExpandedSizeDip(_definition.Layout, .5);
                minimumCanvas = Math.Min(1.2,
                    Math.Max(.1, Math.Max(minimumWidth / baseWidth, minimumHeight / baseHeight)));
            }
            else
            {
                minimumCanvas = DisplayPlacementService.CalculateMinimumCanvasScale(display, _definition.Layout);
            }
            canvas = Math.Clamp(_definition.CanvasScale, minimumCanvas, 1.2);
            maximumItem = DisplayPlacementService.CalculateMaximumIconItemScaleForPanel(
                display, _definition.Layout, canvas, _definition.ManualCanvasBaseWidthDip,
                _definition.ManualCanvasBaseHeightDip, _definition.IconContentScale);
        }
        double item = station ? Math.Clamp(_definition.ItemScale, .5, maximumItem)
            : OrganizerContentScale.StoreIconItemScale(
                Math.Min(OrganizerContentScale.IconItemScale(_definition.ItemScale, _definition.IconContentScale), maximumItem),
                _definition.IconContentScale);
        bool changed = Math.Abs(canvas - _definition.CanvasScale) > .0001 || Math.Abs(item - _definition.ItemScale) > .0001;
        _definition.CanvasScale = canvas;
        _definition.ItemScale = item;
        return changed;
    }

    private void ApplyBounds(NativeMethods.RECT bounds, bool show, bool preserveZOrder = false)
    {
        if (HasHoverPresentation) ResetHoverWave();
        bounds = DockPhysicalBounds(bounds);
        _animationTrace?.Metrics.RecordWork(AnimationTraceWork.ApplyBounds);
        uint flags = NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOOWNERZORDER |
            (preserveZOrder ? NativeMethods.SWP_NOZORDER : 0) |
            (show ? NativeMethods.SWP_SHOWWINDOW : 0);
        IntPtr insertAfter = preserveZOrder
            ? IntPtr.Zero
            : _definition.PlacementMode == OrganizerPlacementMode.Station && _expanded
                ? NativeMethods.HWND_TOPMOST
                : NativeMethods.HWND_TOP;
        _ = NativeMethods.SetWindowPos(_hwnd, insertAfter,
            bounds.Left, bounds.Top, bounds.Width, bounds.Height, flags);
        if (_expanded && !_animating && _canvasResizeEdgeWindows.Count > 0)
            UpdateCanvasResizeEdgeWindows(show);
        if (_expanded && show && !preserveZOrder) _host.RaiseActiveCompactOrganizerDrags(this);
    }

    private static int DipToPx(double dip, double scale) => Math.Max(1, (int)Math.Round(dip * scale));

    private static bool RectsEqual(NativeMethods.RECT first, NativeMethods.RECT second) =>
        first.Left == second.Left && first.Top == second.Top && first.Right == second.Right && first.Bottom == second.Bottom;

    private static bool PositionsEqual(WidgetPosition? first, WidgetPosition second) =>
        first is not null &&
        string.Equals(first.MonitorDevice, second.MonitorDevice, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(first.MonitorId ?? string.Empty, second.MonitorId ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
        Math.Abs(first.XDip - second.XDip) < .01 && Math.Abs(first.YDip - second.YDip) < .01 &&
        Math.Abs(first.SavedWorkAreaWidthDip - second.SavedWorkAreaWidthDip) < .01 &&
        Math.Abs(first.SavedWorkAreaHeightDip - second.SavedWorkAreaHeightDip) < .01;

    private sealed record CollapseTransitionGeometry(
        NativeMethods.RECT ExpandedBounds,
        NativeMethods.RECT CompactBounds,
        int EndExpandedLeft,
        int EndExpandedTop);

    private void UpdateCompactThumbnailMetrics()
    {
        CompactThumbnailHost.Width = CompactThumbnailHost.Height = 39 * _appliedCompactScale;
    }

    private bool NeedsCompactSurface => !IsDock && _definition.PlacementMode != OrganizerPlacementMode.Station && !IsContained;

    private void EnsureCompactBackdropAttached()
    {
        if (_compactBackdropAttached || _closing) return;
        _compactBackdropAttached = true;
        _compactBackdrop.Attach(CompactSurfaceHost);
    }

    private void SurfaceHost_SizeChanged(object sender, SizeChangedEventArgs e) => QueueUpdateSurfaceClips();

    private void ExpandedPanel_LayoutUpdated(object? sender, object e)
    {
        if (_expanded && !_animating && !IsDock && _definition.PlacementMode != OrganizerPlacementMode.Station)
        {
            RefreshCanvasResizeLayout();
        }
    }

    private void WindowRoot_Loaded(object sender, RoutedEventArgs e)
    {
        XamlRoot? next = WindowRoot.XamlRoot;
        if (!ReferenceEquals(_subscribedXamlRoot, next))
        {
            if (_subscribedXamlRoot is not null) _subscribedXamlRoot.Changed -= WindowRootXamlRoot_Changed;
            _subscribedXamlRoot = next;
            if (_subscribedXamlRoot is not null) _subscribedXamlRoot.Changed += WindowRootXamlRoot_Changed;
        }
        UpdateSurfaceClips();
    }

    private void WindowRootXamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args) => QueueUpdateSurfaceClips();

    private void QueueUpdateSurfaceClips()
    {
        if (_surfaceClipsQueued || _closing || !WindowRoot.IsLoaded) return;
        _surfaceClipsQueued = true;
        if (!DispatcherQueue.TryEnqueue(() =>
            {
                _surfaceClipsQueued = false;
                if (!_closing) UpdateSurfaceClips();
            }))
        {
            _surfaceClipsQueued = false;
        }
    }

    private void UpdateSurfaceClips()
    {
        if (!WindowRoot.IsLoaded) return;
        _lastAnimatedCornerRadius = double.NaN;
        RefreshCanvasResizeLayout();
        _hoverGeometryDirty = true;
        _animationTrace?.Metrics.RecordWork(AnimationTraceWork.SurfaceGeometry);
        double expandedRadius = IsDock ? CurrentDockCornerRadius : SnapDip(ExpandedCornerRadiusDip);
        if (_compactBackdropAttached)
        {
            RoundedSurfaceGeometry compactGeometry = RoundedSurfaceGeometry.Create(
                CompactThumbnailHost.ActualWidth, CompactThumbnailHost.ActualHeight,
                CompactCornerRadiusDip * _appliedCompactScale, WindowRoot.XamlRoot?.RasterizationScale ?? 1);
            double compactRadius = compactGeometry.Radius;
            _compactBackdrop.SetRoundedGeometry(compactGeometry);
            _compactSurface.SetCornerRadius(compactRadius);
            _compactEdgeSurface.SetCornerRadius(compactRadius);
            Visual compactBackdropVisual = ElementCompositionPreview.GetElementVisual(CompactSurfaceHost);
            Visual compactContentVisual = ElementCompositionPreview.GetElementVisual(CompactIconPresenter);
            compactBackdropVisual.BorderMode = CompositionBorderMode.Soft;
            compactContentVisual.BorderMode = CompositionBorderMode.Soft;
            _compactClip ??= compactContentVisual.Compositor.CreateRectangleClip();
            ApplyPixelAlignedClip(_compactClip, CompactThumbnailHost, compactRadius);
            compactContentVisual.Clip = _compactClip;
        }
        if (IsDock)
        {
            // A single arranged body owns every visible edge; the animation gutter
            // and independently arranged overlay must not change the material outline.
            RoundedSurfaceGeometry dockSurface = RoundedSurfaceGeometry.Create(ExpandedPanel.ActualWidth,
                ExpandedPanel.ActualHeight, expandedRadius, WindowRoot.XamlRoot?.RasterizationScale ?? 1);
            expandedRadius = dockSurface.Radius;
            _expandedBackdrop.SetRoundedGeometry(dockSurface);
            _expandedSurface.SetRoundedGeometry(dockSurface);
            _expandedEdgeSurface.SetRoundedGeometry(dockSurface);
        }
        else
        {
            ExpandedSurfaceHost.CornerRadius = new CornerRadius(expandedRadius);
            _expandedSurface.SetCornerRadius(expandedRadius);
            _expandedEdgeSurface.SetCornerRadius(expandedRadius);
        }
        Visual expandedBackdropVisual = ElementCompositionPreview.GetElementVisual(ExpandedSurfaceHost);
        Visual expandedContentVisual = ElementCompositionPreview.GetElementVisual(ExpandedContentLayer);
        expandedBackdropVisual.BorderMode = CompositionBorderMode.Soft;
        expandedContentVisual.BorderMode = CompositionBorderMode.Soft;
        _expandedClip ??= expandedContentVisual.Compositor.CreateRectangleClip();
        ApplyPixelAlignedClip(_expandedClip, ExpandedContentLayer, expandedRadius);
        expandedContentVisual.Clip = IsDock ? null : _expandedClip;
        if (IsDock) UpdateDockInputRegion();
    }

    private Visual GetExpandedCompositionVisual() =>
        _expandedCompositionVisual ??= ElementCompositionPreview.GetElementVisual(ExpandedView);

    private void UpdateExpandedClipRadius(double progress)
    {
        if (_expandedClip is null) UpdateSurfaceClips();
        if (_expandedClip is null) return;
        double radius = CompactCornerRadiusDip * _appliedCompactScale +
            (ExpandedCornerRadiusDip - CompactCornerRadiusDip * _appliedCompactScale) * progress;
        double snappedRadius = SnapDip(radius);
        if (_lastAnimatedCornerRadius == snappedRadius) return;
        _animationTrace?.Metrics.RecordWork(AnimationTraceWork.AnimatedCorner);
        SetClipRadius(_expandedClip, snappedRadius);
        ExpandedSurfaceHost.CornerRadius = new CornerRadius(snappedRadius);
        _expandedSurface.SetCornerRadius(snappedRadius);
        _expandedEdgeSurface.SetCornerRadius(snappedRadius);
        _lastAnimatedCornerRadius = snappedRadius;
    }

    private void ApplyPixelAlignedClip(RectangleClip clip, FrameworkElement element, double radius)
    {
        RoundedSurfaceGeometry surface = RoundedSurfaceGeometry.Create(
            element.ActualWidth, element.ActualHeight, radius, WindowRoot.XamlRoot?.RasterizationScale ?? 1);
        clip.Left = 0;
        clip.Top = 0;
        clip.Right = surface.Width;
        clip.Bottom = surface.Height;
        SetClipRadius(clip, surface.Radius);
    }

    private static void SetClipRadius(RectangleClip clip, double radius)
    {
        var value = new Vector2((float)Math.Max(0, radius));
        clip.TopLeftRadius = value;
        clip.TopRightRadius = value;
        clip.BottomLeftRadius = value;
        clip.BottomRightRadius = value;
    }

    private double SnapDip(double value)
    {
        double scale = Math.Max(1, WindowRoot.XamlRoot?.RasterizationScale ?? 1);
        return Math.Round(value * scale) / scale;
    }
}
