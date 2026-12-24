using TuckPane.Core;
using TuckPane.Models;
using TuckPane.Services;

internal static class Release438Checks
{
    private const string MonitorIdSecondary = @"\\?\DISPLAY#BOE0B38#5&391a0754&0&UID4357#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private const string MonitorIdPrimary = @"\\?\DISPLAY#SAC2463#5&391a0754&0&UID4356#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";

    internal static void Run(string? area)
    {
        if (area is not (null or "all" or "bounce" or "positions"))
            throw new ArgumentException("Expected --release-438 [all|bounce|positions].");

        string sourceRoot = FindSourceRoot();
        if (area is null or "all" or "bounce") CheckBounceRegressions(sourceRoot);
        if (area is null or "all" or "positions") CheckRebootPositionRegressions(sourceRoot);

        Console.WriteLine($"PASS --release-438 {area ?? "all"}: focused regression checks complete. No GUI/OS control.");
    }

    private static void CheckBounceRegressions(string sourceRoot)
    {
        string hoverPresentation = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.HoverPresentation.cs"));
        string hoverWave = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.HoverWave.cs"));
        string itemBounce = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.ItemBounce.cs"));

        // Bug 1A: Hover proxy must stay Visibility.Visible (hidden via Opacity = 0) so WinUI 3 measures ActualWidth/Height
        // and HoverLayoutMath.IsPresentationReady can become true for Dock hover magnification and click-bounce.
        string ensureBlock = ExtractMethodBlock(hoverPresentation, "private void EnsureHoverProxy(");
        Require(!ensureBlock.Contains("Visibility.Collapsed", StringComparison.Ordinal),
            "EnsureHoverProxy must NOT set Visibility.Collapsed on hover proxy (causes ActualWidth==0 layout deadlock).");
        Require(ensureBlock.Contains("Opacity = 0", StringComparison.Ordinal),
            "EnsureHoverProxy must initialize proxy with Opacity = 0 so WinUI measures it before presentation.");
        Require(ensureBlock.Contains("Mirror(content, UIElement.OpacityProperty, host, nameof(UIElement.Opacity))", StringComparison.Ordinal),
            "EnsureHoverProxy must bind content.Opacity once to host.Opacity so proxy.Opacity can toggle cleanly without Binding churn.");

        string hideBlock = ExtractMethodBlock(hoverPresentation, "private static void HideHoverProxy(");
        Require(!hideBlock.Contains("Visibility.Collapsed", StringComparison.Ordinal),
            "HideHoverProxy must NOT collapse hover proxy with Visibility.Collapsed.");
        Require(hideBlock.Contains("proxy.Opacity = 0;", StringComparison.Ordinal),
            "HideHoverProxy must hide proxy via proxy.Opacity = 0.");

        string removeBlock = ExtractMethodBlock(hoverPresentation, "private void RemoveHoverProxy(");
        Require(removeBlock.Contains("child.ClearValue(UIElement.OpacityProperty)", StringComparison.Ordinal),
            "RemoveHoverProxy must clear the opacity binding on proxy.Child to avoid leaked Binding references.");

        string renderBlock = ExtractMethodBlock(hoverWave, "private void RenderHoverPresentation(");
        Require(!renderBlock.Contains("proxy.Visibility = Visibility.Visible", StringComparison.Ordinal),
            "RenderHoverPresentation must reveal proxy via proxy.Opacity = 1, not Visibility toggle.");
        Require(renderBlock.Contains("proxy.Opacity = 1;", StringComparison.Ordinal),
            "RenderHoverPresentation must reveal proxy via proxy.Opacity = 1.");

        // Bug 1B: Horizontal Dock bounce must still animate item.Icon as a fallback on frames where !item.Presented.
        string advanceBlock = ExtractMethodBlock(itemBounce, "private bool AdvanceItemBounces(");
        Require(advanceBlock.Contains("if (item.Bounce.IsActive && !item.Presented) ApplyItemBounce(item);", StringComparison.Ordinal),
            "AdvanceItemBounces must fall back to ApplyItemBounce(item) for active HorizontalHover items that are not presented yet.");

        // Bug 1C: Horizontal Dock bounce overflow HRGN must extend through the top rounded-corner tangent to avoid clipping edge icons.
        string regionBlock = ExtractMethodBlock(hoverPresentation, "private void ApplyHoverInputRegion(");
        Require(regionBlock.Contains("diameter / 2 + 1", StringComparison.Ordinal),
            "ApplyHoverInputRegion bounce overflow strip must cover the top rounded-corner arc (frame.Top + diameter / 2 + 1).");

        Console.WriteLine("PASS release-438 bounce: hover proxy measurement, bounce fallback, and edge-icon overflow HRGN checks.");
    }

    private static void CheckRebootPositionRegressions(string sourceRoot)
    {
        string mainWindow = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.xaml.cs"));
        string dockWindow = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.Dock.cs"));
        string trayService = File.ReadAllText(Path.Combine(sourceRoot, "Services", "TrayIconService.cs"));
        string displayService = File.ReadAllText(Path.Combine(sourceRoot, "Services", "DisplayPlacementService.cs"));
        string appHost = File.ReadAllText(Path.Combine(sourceRoot, "AppHost.cs"));
        string stateStore = File.ReadAllText(Path.Combine(sourceRoot, "Services", "StateStore.cs"));

        // Bug 2A + 2B: InitializeCoreAsync must create _desktopLayer (WS_POPUP + WM_GETMINMAXINFO) before ApplyBounds,
        // and compact alignment insets must be deterministic (not derived from stale ClientToScreen(_hwnd)).
        string initCore = ExtractMethodBlock(mainWindow, "private async Task InitializeCoreAsync(");
        int desktopLayerIdx = initCore.IndexOf("_desktopLayer = new DesktopLayerService(_hwnd, IntPtr.Zero);",
            initCore.IndexOf("if (!IsContained) await WaitForLoadedAsync();", StringComparison.Ordinal),
            StringComparison.Ordinal);
        int firstApplyBoundsIdx = initCore.IndexOf("ApplyBounds(_compactBounds", StringComparison.Ordinal);
        Require(desktopLayerIdx > 0 && firstApplyBoundsIdx > 0 && desktopLayerIdx < firstApplyBoundsIdx,
            "InitializeCoreAsync must construct DesktopLayerService (WS_POPUP + MinTrackSize) BEFORE the first ApplyBounds.");
        Require(!initCore.Contains("TryGetCompactAlignmentInsets(", StringComparison.Ordinal),
            "InitializeCoreAsync must use deterministic compact alignment insets instead of stale live HWND TryGetCompactAlignmentInsets.");

        string topologyBlock = ExtractMethodBlock(mainWindow, "internal void HandleDisplayTopologyChanged(");
        Require(!topologyBlock.Contains("TryGetCompactAlignmentInsets(", StringComparison.Ordinal),
            "HandleDisplayTopologyChanged must use deterministic compact alignment insets instead of mixing live ClientToScreen with target bounds.");
        Require(topologyBlock.Contains("_pendingDisplayTopologyRefresh = true;", StringComparison.Ordinal),
            "HandleDisplayTopologyChanged must defer refresh via _pendingDisplayTopologyRefresh instead of dropping boot-time notifications.");

        // Bug 2C: DesktopRepairTimer_Tick must never silently overwrite saved Floating _definition.Position,
        // and must detect when a previously offline monitor returns.
        string repairBlock = ExtractMethodBlock(mainWindow, "private void DesktopRepairTimer_Tick(");
        Require(!repairBlock.Contains("TryGetCompactAlignmentInsets(", StringComparison.Ordinal),
            "DesktopRepairTimer_Tick must use deterministic compact alignment insets.");
        int floatingBranchIdx = repairBlock.IndexOf("else\r\n", StringComparison.Ordinal);
        if (floatingBranchIdx < 0) floatingBranchIdx = repairBlock.IndexOf("else\n", StringComparison.Ordinal);
        Require(floatingBranchIdx > 0, "Could not locate Floating branch in DesktopRepairTimer_Tick.");
        string floatingBranch = repairBlock[floatingBranchIdx..];
        Require(!floatingBranch.Contains("_definition.Position =", StringComparison.Ordinal),
            "DesktopRepairTimer_Tick must NOT overwrite saved Floating _definition.Position on transient work-area or layout drift.");
        Require(!floatingBranch.Contains("SaveStateAsync()", StringComparison.Ordinal),
            "DesktopRepairTimer_Tick must NOT persist mutated Floating positions to state.json.");
        Require(repairBlock.Contains("stillFallback", StringComparison.Ordinal),
            "DesktopRepairTimer_Tick must re-check ResolveDisplay when _positionOnFallbackDisplay is true so windows recover automatically.");

        // Bug 2D: WM_SETTINGCHANGE (SPI_SETWORKAREA) & TaskbarCreated must trigger display topology refresh (late taskbar / AppBar on reboot).
        string trayProc = ExtractMethodBlock(trayService, "private IntPtr WindowProc(");
        Require(trayProc.Contains("SPI_SETWORKAREA", StringComparison.Ordinal),
            "TrayIconService must handle WM_SETTINGCHANGE with SPI_SETWORKAREA to trigger _onDisplayChanged after late taskbar/AppBar registration.");
        Require(trayProc.Contains("_sessionEndFlushed", StringComparison.Ordinal),
            "TrayIconService must deduplicate WM_QUERYENDSESSION + WM_ENDSESSION flushes to preserve pre-shutdown backup.");

        string taskbarBlock = ExtractMethodBlock(appHost, "private void HandleTaskbarRecreated(");
        Require(taskbarBlock.Contains("QueueDisplayTopologyRefresh()", StringComparison.Ordinal),
            "AppHost.HandleTaskbarRecreated must call QueueDisplayTopologyRefresh() so windows and Dock re-align to updated work area.");

        // Dock must track fallback state and flush deferred display topology notifications after init.
        string dockInit = ExtractMethodBlock(dockWindow, "private async Task InitializeDockAsync(");
        string dockLayout = ExtractMethodBlock(dockWindow, "private void ApplyDockLayout(");
        Require(dockLayout.Contains("_positionOnFallbackDisplay = isFallback;", StringComparison.Ordinal),
            "ApplyDockLayout must record _positionOnFallbackDisplay so Dock can track monitor fallback state.");
        Require(dockInit.Contains("FlushPendingDisplayTopologyRefresh()", StringComparison.Ordinal),
            "InitializeDockAsync must flush any display topology change that arrived during startup load.");

        // Bug 2E: GetMonitorHardwareId must ignore inactive monitors and not cap enumeration at 8;
        // NormalizePositionedPlacementsOnStartup must skip when DesktopIconCenters is empty;
        // StateStore.SaveImmediateSync must not write unsynchronized if lock wait times out.
        string hwIdBlock = ExtractMethodBlock(displayService, "private static string GetMonitorHardwareId(");
        Require(!hwIdBlock.Contains("fallbackId", StringComparison.Ordinal),
            "GetMonitorHardwareId must NOT return inactive historical monitors (such as offline virtual display adapters).");
        Require(!hwIdBlock.Contains("index < 8", StringComparison.Ordinal),
            "GetMonitorHardwareId must not truncate monitor enumeration at 8 entries.");

        string positionedStartup = ExtractMethodBlock(appHost, "private bool NormalizePositionedPlacementsOnStartup(");
        Require(positionedStartup.Contains("!snapshot.HasExplorerIconPositionsReady", StringComparison.Ordinal),
            "NormalizePositionedPlacementsOnStartup must use HasExplorerIconPositionsReady to skip early-boot empty Explorer without blocking empty secondary monitors.");

        string positionedCurrent = ExtractMethodBlock(appHost, "internal DesktopGridPlacement? FindCurrentPositionedPlacement(");
        Require(positionedCurrent.Contains("!snapshot.HasExplorerIconPositionsReady", StringComparison.Ordinal),
            "FindCurrentPositionedPlacement must apply the same HasExplorerIconPositionsReady early-boot guard.");

        string positionedCurrentAsync = ExtractMethodBlock(appHost, "internal async Task<DesktopGridPlacement?> FindCurrentPositionedPlacementAsync(");
        Require(positionedCurrentAsync.Contains("!snapshot.HasExplorerIconPositionsReady", StringComparison.Ordinal),
            "FindCurrentPositionedPlacementAsync must apply the same HasExplorerIconPositionsReady early-boot guard.");

        // DesktopRepairTimer_Tick must never race with drag/resize completion awaits.
        Require(repairBlock.Contains("_widgetGesture.IsCompleting", StringComparison.Ordinal) &&
            repairBlock.Contains("_resizeGesture.IsCompleting", StringComparison.Ordinal),
            "DesktopRepairTimer_Tick must guard against _widgetGesture.IsCompleting and _resizeGesture.IsCompleting.");

        string saveSyncBlock = ExtractMethodBlock(stateStore, "internal void SaveImmediateSync(");
        Require(saveSyncBlock.Contains("if (!acquired)", StringComparison.Ordinal),
            "StateStore.SaveImmediateSync must guard against writing without holding _diskIoGate.");

        // ApplyCompactScale must preserve alignment insets and sync _definition.Position even when scaled while expanded.
        string compactScaleBlock = ExtractMethodBlock(mainWindow, "private void ApplyCompactScale(");
        Require(compactScaleBlock.Contains("CalculateCompactAlignmentInsets(", StringComparison.Ordinal),
            "ApplyCompactScale must clamp edge-aligned Floating organizers using deterministic compact alignment insets.");
        Require(compactScaleBlock.Contains("bool persistPosition = true", StringComparison.Ordinal) &&
            compactScaleBlock.Contains("if (persistPosition && !IsContained", StringComparison.Ordinal),
            "ApplyCompactScale must sync _definition.Position for Floating organizers even when repositionWindow is false (scaled while expanded).");

        Console.WriteLine("PASS release-438 positions/invariants: desktop layer ordering, deterministic insets, work-area refresh, and hardware ID checks.");

        CheckDeterministicCompactInsetsAndRebootMath();
    }

    private static void CheckDeterministicCompactInsetsAndRebootMath()
    {
        // Exact user geometry: DISPLAY1 BOE0B38 (-2560,154,2560x1440), DISPLAY2 SAC2463 (0,0,2560x1440),
        // Work=2560x1380 (2048x1104 DIP), Scale=1.25, CompactScale=2.2, NameScale=0.77.
        const double scale = 1.25;
        const double compactScale = 2.2;
        const double nameScale = 0.77;
        int compactWidth = Math.Max(1, (int)Math.Round(OrganizerLimits.CalculateCompactWindowWidthDip(compactScale, nameScale) * scale));
        int compactHeight = Math.Max(1, (int)Math.Round(OrganizerLimits.CalculateCompactWindowHeightDip(compactScale, nameScale) * scale));
        int thumbPx = Math.Max(1, (int)Math.Round(39 * compactScale * scale));
        Require(compactWidth == 161 && compactHeight == 167 && thumbPx == 107,
            $"Unexpected compact baseline geometry: {compactWidth}x{compactHeight}, thumb={thumbPx}.");

        WindowAlignmentInsets insets = WindowAlignmentMath.CalculateCompactInsets(compactWidth, compactHeight, thumbPx);
        Require(insets == new WindowAlignmentInsets(27, 0, 27, 60),
            $"Expected deterministic compact insets (27,0,27,60), got {insets}.");

        // Small nameScale where compactWidth < thumbPx must still produce non-negative insets.
        WindowAlignmentInsets tightInsets = WindowAlignmentMath.CalculateCompactInsets(90, 140, 107);
        Require(tightInsets.Left >= 0 && tightInsets.Top >= 0 && tightInsets.Right >= 0 && tightInsets.Bottom >= 0,
            $"Compact insets must never go negative when width < thumb size, got {tightInsets}.");

        // TryFrom must reject stale cross-monitor live frames and oversized CW_USEDEFAULT centered frames.
        var display2 = new DisplayInfo(
            @"\\.\DISPLAY2",
            new NativeMethods.RECT { Left = 0, Top = 0, Right = 2560, Bottom = 1440 },
            new NativeMethods.RECT { Left = 0, Top = 0, Right = 2560, Bottom = 1380 },
            scale, MonitorIdPrimary, IsPrimary: true);
        var targetOnDisplay2 = new NativeMethods.RECT { Left = 195, Top = 972, Right = 356, Bottom = 1139 };
        var staleFrameOnDisplay1 = new NativeMethods.RECT { Left = -2338, Top = 1109, Right = -2231, Bottom = 1216 };
        Require(!WindowAlignmentInsets.TryFrom(targetOnDisplay2, staleFrameOnDisplay1, out _),
            "TryFrom must reject a live frame located on a different monitor from the target window rect.");

        var oversizedCenteredFrame = new NativeMethods.RECT { Left = 222, Top = 1320, Right = 329, Bottom = 1427 };
        Require(!WindowAlignmentInsets.TryFrom(targetOnDisplay2, oversizedCenteredFrame, out _),
            "TryFrom must reject a live frame extending outside the target window rect (e.g., pre-shrink CW_USEDEFAULT WindowRoot).");

        var validLiveFrame = new NativeMethods.RECT { Left = 222, Top = 972, Right = 329, Bottom = 1079 };
        Require(WindowAlignmentInsets.TryFrom(targetOnDisplay2, validLiveFrame, out WindowAlignmentInsets parsed) && parsed == insets,
            $"TryFrom must accept a valid in-bounds live frame and produce (27,0,27,60), got {parsed}.");

        // Play at (156, 777.6) restores to exact (195, 972, 356, 1139) with 0px shift.
        var playSaved = new WidgetPosition
        {
            MonitorDevice = @"\\.\DISPLAY2",
            MonitorId = MonitorIdPrimary,
            XDip = 156,
            YDip = 777.6,
            SavedWorkAreaWidthDip = 2048,
            SavedWorkAreaHeightDip = 1104
        };
        NativeMethods.RECT restoredPlay = DisplayPlacementService.RestoreToDisplay(playSaved, display2, compactWidth, compactHeight, insets);
        Require(restoredPlay.Left == 195 && restoredPlay.Top == 972 && restoredPlay.Width == 161 && restoredPlay.Height == 167,
            $"Play shifted on restore: expected (195,972,161x167), got ({restoredPlay.Left},{restoredPlay.Top},{restoredPlay.Width}x{restoredPlay.Height}).");

        // Edge-aligned Floating organizers (thumbnail flush to left, right, or bottom work edge) must restore with 0px shift.
        var bottomEdgeSaved = new WidgetPosition { MonitorDevice = @"\\.\DISPLAY2", MonitorId = MonitorIdPrimary, XDip = 156, YDip = 1273 / scale };
        NativeMethods.RECT restoredBottom = DisplayPlacementService.RestoreToDisplay(bottomEdgeSaved, display2, compactWidth, compactHeight, insets);
        Require(restoredBottom.Top == 1273 && restoredBottom.Bottom == 1440,
            $"Bottom-edge-aligned organizer shifted: expected Top=1273, got Top={restoredBottom.Top}.");

        var leftEdgeSaved = new WidgetPosition { MonitorDevice = @"\\.\DISPLAY2", MonitorId = MonitorIdPrimary, XDip = -27 / scale, YDip = 200 };
        NativeMethods.RECT restoredLeft = DisplayPlacementService.RestoreToDisplay(leftEdgeSaved, display2, compactWidth, compactHeight, insets);
        Require(restoredLeft.Left == -27,
            $"Left-edge-aligned organizer shifted: expected Left=-27, got Left={restoredLeft.Left}.");

        var rightEdgeSaved = new WidgetPosition { MonitorDevice = @"\\.\DISPLAY2", MonitorId = MonitorIdPrimary, XDip = (2560 - 161 + 27) / scale, YDip = 200 };
        NativeMethods.RECT restoredRight = DisplayPlacementService.RestoreToDisplay(rightEdgeSaved, display2, compactWidth, compactHeight, insets);
        Require(restoredRight.Right == 2587,
            $"Right-edge-aligned organizer shifted: expected Right=2587, got Right={restoredRight.Right}.");

        // Transient work-area shrink (e.g. boot/wake 1280x720) clamps visually without mutating saved WidgetPosition,
        // and restoring again after full work area (2560x1380) returns exact original coordinates.
        var shrunkDisplay = display2 with
        {
            Monitor = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1280, Bottom = 720 },
            Work = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1280, Bottom = 660 }
        };
        NativeMethods.RECT clampedDuringBoot = DisplayPlacementService.RestoreToDisplay(playSaved, shrunkDisplay, compactWidth, compactHeight, insets);
        Require(insets.ToFrame(clampedDuringBoot).Bottom <= shrunkDisplay.Work.Bottom,
            "Transient work-area shrink must keep visible thumbnail within the shrunk work area.");
        NativeMethods.RECT recoveredPlay = DisplayPlacementService.RestoreToDisplay(playSaved, display2, compactWidth, compactHeight, insets);
        Require(recoveredPlay.Left == 195 && recoveredPlay.Top == 972,
            $"Organizer failed to recover exact saved coordinates after transient work-area shrink: got ({recoveredPlay.Left},{recoveredPlay.Top}).");

        // Pre-taskbar boot (Work=2560x1440) -> post-taskbar SPI_SETWORKAREA (Work=2560x1380) recovers bottom-aligned organizer cleanly.
        var preTaskbarDisplay = display2 with { Work = new NativeMethods.RECT { Left = 0, Top = 0, Right = 2560, Bottom = 1440 } };
        NativeMethods.RECT preTaskbar = DisplayPlacementService.RestoreToDisplay(bottomEdgeSaved, preTaskbarDisplay, compactWidth, compactHeight, insets);
        NativeMethods.RECT postTaskbar = DisplayPlacementService.RestoreToDisplay(bottomEdgeSaved, display2, compactWidth, compactHeight, insets);
        Require(preTaskbar.Top == 1273 && postTaskbar.Top == 1273,
            $"Pre/post taskbar work-area transition shifted bottom-aligned organizer: pre={preTaskbar.Top}, post={postTaskbar.Top}.");

        // DesktopGridSnapshot.HasExplorerIconPositionsReady distinguishes early-boot empty Explorer (0 total icons)
        // from a secondary monitor that legitimately has 0 icons while primary has desktop icons.
        var display1 = new DisplayInfo(
            @"\\.\DISPLAY1",
            new NativeMethods.RECT { Left = -2560, Top = 154, Right = 0, Bottom = 1594 },
            new NativeMethods.RECT { Left = -2560, Top = 154, Right = 0, Bottom = 1534 },
            scale, MonitorIdSecondary, IsPrimary: false);
        var earlyBootUnavailable = new DesktopGridSnapshot(display2, 96, 110, [], ExplorerPositionsAvailable: false, TotalExplorerIconCount: 0);
        var earlyBootEmptyListView = new DesktopGridSnapshot(display2, 96, 110, [], ExplorerPositionsAvailable: true, TotalExplorerIconCount: 0);
        var emptySecondaryReady = new DesktopGridSnapshot(display1, 96, 110, [], ExplorerPositionsAvailable: true, TotalExplorerIconCount: 12);
        var populatedPrimaryReady = new DesktopGridSnapshot(display2, 96, 110, [new NativeMethods.POINT { X = 48, Y = 55 }], ExplorerPositionsAvailable: true, TotalExplorerIconCount: 12);
        Require(!earlyBootUnavailable.HasExplorerIconPositionsReady, "Unavailable Explorer must not be marked ready.");
        Require(!earlyBootEmptyListView.HasExplorerIconPositionsReady, "Early-boot Explorer ListView with 0 total icons must not be marked ready.");
        Require(emptySecondaryReady.HasExplorerIconPositionsReady, "Secondary monitor with 0 local icons while Explorer has icons elsewhere must remain ready.");
        Require(populatedPrimaryReady.HasExplorerIconPositionsReady, "Populated primary monitor must be ready.");

        Console.WriteLine("PASS release-438 positions/math: deterministic insets, TryFrom validation, edge-aligned restore, transient work-area recovery, and Explorer grid readiness.");
    }

    private static string ExtractMethodBlock(string source, string signaturePrefix)
    {
        int start = source.IndexOf(signaturePrefix, StringComparison.Ordinal);
        Require(start >= 0, $"Could not find '{signaturePrefix}' in source.");
        int braceStart = source.IndexOf('{', start);
        Require(braceStart >= 0, $"Could not find opening brace for '{signaturePrefix}'.");
        int depth = 0;
        for (int i = braceStart; i < source.Length; i++)
        {
            char ch = source[i];
            if (ch == '{') depth++;
            else if (ch == '}')
            {
                depth--;
                if (depth == 0) return source[start..(i + 1)];
            }
        }
        throw new InvalidOperationException($"Unclosed block for '{signaturePrefix}'.");
    }

    private static string FindSourceRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "src", "TuckPane");
            if (File.Exists(Path.Combine(candidate, "MainWindow.xaml.cs"))) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        throw new DirectoryNotFoundException("Could not locate src/TuckPane from test output directory.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
