using TuckPane.Core;
using TuckPane.Services;

internal static class Issue18And19Checks
{
    internal static void Run(string? area)
    {
        if (area is not (null or "all" or "reorder" or "desktop-layer" or "properties" or "job"))
            throw new ArgumentException("Expected --issue-18-19 [all|reorder|desktop-layer|properties|job].");

        string sourceRoot = FindSourceRoot();
        if (area is null or "all" or "reorder") CheckIconReorderAndBlankIcons(sourceRoot);
        if (area is null or "all" or "desktop-layer") CheckDesktopLayerZOrder(sourceRoot);
        if (area is null or "all" or "properties") CheckFilePropertiesRouting(sourceRoot);
        if (area is null or "all" or "job") CheckStartupJobDetachment(sourceRoot);

        Console.WriteLine($"PASS --issue-18-19 {area ?? "all"}: focused logic, Win32 query, and source contract checks complete.");
    }

    private static void CheckIconReorderAndBlankIcons(string sourceRoot)
    {
        // 1. RealizedItemRegistry.CopyHostsTo snapshots realized hosts cleanly and tolerates mutation during iteration.
        var registry = new RealizedItemRegistry<object>();
        object hostA = new();
        object hostB = new();
        object hostC = new();
        registry.Register("a.lnk", hostA);
        registry.Register("b.lnk", hostB);
        registry.Register("c.lnk", hostC);

        var scratch = new List<object>();
        registry.CopyHostsTo(scratch);
        Require(scratch.Count == 3 && scratch.Contains(hostA) && scratch.Contains(hostB) && scratch.Contains(hostC),
            "CopyHostsTo must capture every registered realized host.");

        foreach (object host in scratch)
        {
            if (ReferenceEquals(host, hostB)) registry.Unregister(hostB);
        }
        registry.CopyHostsTo(scratch);
        Require(scratch.Count == 2 && !scratch.Contains(hostB),
            "CopyHostsTo must reflect unregistrations and survive mutation during iteration.");

        // 2. MainWindow reorder & hover proxy capture invariants.
        string mainWindow = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.xaml.cs"));
        string hoverPresentation = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.HoverPresentation.cs"));
        string hoverWave = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.HoverWave.cs"));

        string provisional = ExtractMethodBlock(mainWindow, "private void ApplyAllProvisionalItemVisuals(");
        Require(provisional.Contains("_realizedItemHosts.CopyHostsTo(_realizedHostScratch);", StringComparison.Ordinal) &&
                !provisional.Contains("foreach (Border host in _itemMotionStates.Keys)", StringComparison.Ordinal),
            "ApplyAllProvisionalItemVisuals must iterate realized hosts instead of _itemMotionStates (which NormalizeItemMotionsToLayout clears on press).");

        string gapFrame = ExtractMethodBlock(mainWindow, "private void ApplyGapTransitionFrame(");
        Require(gapFrame.Contains("_realizedItemHosts.CopyHostsTo(_realizedHostScratch);", StringComparison.Ordinal) &&
                gapFrame.Contains("GetItemMotion(host)", StringComparison.Ordinal) &&
                !gapFrame.Contains("foreach ((Border host, ItemMotionState motion) in _itemMotionStates)", StringComparison.Ordinal),
            "ApplyGapTransitionFrame must iterate realized hosts and lazily resolve motion state so neighbor icons animate during drag.");

        string startReorder = ExtractMethodBlock(mainWindow, "private void StartItemReorder(");
        Require(!startReorder.Contains("previousOwner.ReleasePointerCaptures()", StringComparison.Ordinal) &&
                !startReorder.Contains("_itemDragHost.CapturePointer(", StringComparison.Ordinal),
            "StartItemReorder must keep pointer capture on the press owner instead of transferring capture off hover proxies during PointerMoved.");

        string hideProxy = ExtractMethodBlock(hoverPresentation, "private static void HideHoverProxy(");
        Require(hideProxy.Contains("ReferenceEquals(activeCaptureOwner, proxy)", StringComparison.Ordinal) &&
                hideProxy.Contains("proxy.Opacity = 0;", StringComparison.Ordinal),
            "HideHoverProxy must keep IsHitTestVisible=true while the proxy holds active drag pointer capture.");

        string resetHover = ExtractMethodBlock(hoverWave, "private void ResetHoverVisual(");
        Require(resetHover.Contains("HideHoverProxy(item, _itemPointerCaptureOwner);", StringComparison.Ordinal),
            "ResetHoverVisual must pass _itemPointerCaptureOwner to HideHoverProxy so drag start does not drop proxy capture.");

        string releaseCapture = ExtractMethodBlock(mainWindow, "private void ReleaseItemPointerCapture(");
        Require(releaseCapture.Contains("!IsPresentedHoverProxy(captureBorder)", StringComparison.Ordinal) &&
                releaseCapture.Contains("captureBorder.IsHitTestVisible = false;", StringComparison.Ordinal),
            "ReleaseItemPointerCapture must restore IsHitTestVisible=false on hidden capture proxies once drag finishes.");

        string released = ExtractMethodBlock(mainWindow, "private async Task HandleItemPointerReleasedAsync(");
        Require(released.Contains("if (_itemDragHost is { } host)", StringComparison.Ordinal) &&
                !released.Contains("if (!IsCompactList && _itemDragHost is { } host)", StringComparison.Ordinal),
            "HandleItemPointerReleasedAsync must also update the final drop target for CompactList.");

        // 3. Issue #18 Bug 1: _itemParts eviction after Child rotation + reload on itemChanged.
        string commit = ExtractMethodBlock(mainWindow, "private async Task CommitItemReorderAsync(");
        Require(commit.Contains("foreach (int slot in affectedSlots) _itemParts.Remove(realizedSlots[slot]!);", StringComparison.Ordinal),
            "CommitItemReorderAsync must evict stale _itemParts entries after rotating realized Child subtrees.");

        string prepare = ExtractMethodBlock(mainWindow, "private void PrepareItemElement(");
        Require(prepare.Contains("else if (itemChanged || (loadIcon && image.Source is null))", StringComparison.Ordinal),
            "PrepareItemElement must reload icons whenever itemChanged cleared Image.Source, even when loadIcon is false.");

        Console.WriteLine("PASS issue-18-19 reorder: realized host iteration, hover proxy capture retention, _itemParts eviction, and itemChanged reload.");
    }

    private static void CheckDesktopLayerZOrder(string sourceRoot)
    {
        IntPtr w1 = new(0x101);
        IntPtr w2 = new(0x102);
        IntPtr w3 = new(0x103);
        IntPtr hiddenHelper = new(0x201);
        IntPtr cloakedUwp = new(0x202);
        IntPtr notepad = new(0x301);
        IntPtr taskbar = new(0x401);

        // 1. All peers cleanly stacked above Progman below Notepad (with hidden/cloaked helpers interleaved) -> NoOp on timer tick.
        DesktopZOrderPeer[] healthyBand =
        [
            new(w3, IsVisible: true, IsCloaked: false, IsTopmost: false, IsDesktopPeer: true),
            new(hiddenHelper, IsVisible: false, IsCloaked: false, IsTopmost: false, IsDesktopPeer: false),
            new(w2, IsVisible: true, IsCloaked: false, IsTopmost: false, IsDesktopPeer: true),
            new(cloakedUwp, IsVisible: true, IsCloaked: true, IsTopmost: false, IsDesktopPeer: false),
            new(w1, IsVisible: true, IsCloaked: false, IsTopmost: false, IsDesktopPeer: true),
            new(notepad, IsVisible: true, IsCloaked: false, IsTopmost: false, IsDesktopPeer: false)
        ];
        foreach (IntPtr peer in new[] { w1, w2, w3 })
        {
            DesktopLayerRepairPlan idlePlan = DesktopLayerZOrder.PlanCompactReattach(peer, windowIsTopmost: false, healthyBand, showWindow: false);
            Require(idlePlan.Kind == DesktopLayerRepairKind.NoOp,
                $"Healthy peer 0x{peer.ToInt64():X} must be NoOp on idle repair to avoid Z-order churn.");
            DesktopLayerRepairPlan showPlan = DesktopLayerZOrder.PlanCompactReattach(peer, windowIsTopmost: false, healthyBand, showWindow: true);
            Require(showPlan.Kind == DesktopLayerRepairKind.ShowOnly,
                $"Healthy peer 0x{peer.ToInt64():X} with showWindow=true must only show without altering Z-order.");
        }

        // 2. Compact organizer dropped below Progman (missing from aboveDesktopHost) -> reposition directly above Progman (after w3).
        IntPtr droppedWindow = new(0x108);
        DesktopLayerRepairPlan droppedPlan = DesktopLayerZOrder.PlanCompactReattach(droppedWindow, windowIsTopmost: false, healthyBand, showWindow: false);
        Require(droppedPlan.Kind == DesktopLayerRepairKind.Reposition &&
                droppedPlan.InsertAfter == w3 &&
                !droppedPlan.ClearTopmostFirst &&
                !droppedPlan.UseNotopmostAnchor,
            "A compact window dropped below Progman must be placed immediately above Progman (below existing peers and normal apps).");

        // 3. Compact organizer floated above Notepad -> reposition back directly above Progman (below Notepad).
        DesktopZOrderPeer[] floatedAboveApp =
        [
            new(notepad, IsVisible: true, IsCloaked: false, IsTopmost: false, IsDesktopPeer: false),
            new(w1, IsVisible: true, IsCloaked: false, IsTopmost: false, IsDesktopPeer: true)
        ];
        DesktopLayerRepairPlan floatedPlan = DesktopLayerZOrder.PlanCompactReattach(w1, windowIsTopmost: false, floatedAboveApp, showWindow: false);
        Require(floatedPlan.Kind == DesktopLayerRepairKind.Reposition &&
                floatedPlan.InsertAfter == notepad &&
                !floatedPlan.UseNotopmostAnchor,
            "A compact window floating above a normal app window must be repaired back below it.");

        // 4. Compact organizer stuck WS_EX_TOPMOST -> must demote topmost first and insert below Notepad.
        DesktopLayerRepairPlan topmostPlan = DesktopLayerZOrder.PlanCompactReattach(w1, windowIsTopmost: true, healthyBand, showWindow: false);
        Require(topmostPlan.Kind == DesktopLayerRepairKind.Reposition &&
                topmostPlan.ClearTopmostFirst &&
                topmostPlan.InsertAfter == w3,
            "A compact window stuck topmost must clear topmost before repositioning into the desktop band.");

        // 5. Win+D / Show Desktop where Progman is at the top of the normal band and only Taskbar (topmost) is above it.
        DesktopZOrderPeer[] showDesktop =
        [
            new(taskbar, IsVisible: true, IsCloaked: false, IsTopmost: true, IsDesktopPeer: false)
        ];
        DesktopLayerRepairPlan showDesktopPlan = DesktopLayerZOrder.PlanCompactReattach(droppedWindow, windowIsTopmost: false, showDesktop, showWindow: false);
        Require(showDesktopPlan.Kind == DesktopLayerRepairKind.Reposition &&
                showDesktopPlan.UseNotopmostAnchor,
            "When only topmost windows sit above Progman (e.g. Win+D), compact repair must use HWND_NOTOPMOST to sit right above Progman without becoming topmost.");

        // 6. Empty aboveDesktopHost -> UseNotopmostAnchor.
        DesktopLayerRepairPlan emptyPlan = DesktopLayerZOrder.PlanCompactReattach(droppedWindow, windowIsTopmost: true, [], showWindow: true);
        Require(emptyPlan.Kind == DesktopLayerRepairKind.Reposition &&
                emptyPlan.ClearTopmostFirst &&
                emptyPlan.UseNotopmostAnchor,
            "Empty above-host list must use HWND_NOTOPMOST.");

        // 7. BringAboveDesktopPeers places compact organizer above peer windows but still below Notepad.
        DesktopLayerRepairPlan bringAbovePlan = DesktopLayerZOrder.PlanBringAboveDesktopPeers(w3, windowIsTopmost: false, healthyBand);
        Require(bringAbovePlan.Kind == DesktopLayerRepairKind.Reposition &&
                bringAbovePlan.InsertAfter == notepad &&
                !bringAbovePlan.UseNotopmostAnchor,
            "BringAboveDesktopPeers must place a compact window above desktop peers while staying below normal application windows.");

        DesktopLayerRepairPlan bringAboveShowDesktop = DesktopLayerZOrder.PlanBringAboveDesktopPeers(w3, windowIsTopmost: false, showDesktop);
        Require(bringAboveShowDesktop.Kind == DesktopLayerRepairKind.Reposition &&
                bringAboveShowDesktop.UseNotopmostAnchor,
            "BringAboveDesktopPeers under Show Desktop must stay below topmost windows.");

        // 8. Source invariants for DesktopLayerService.
        string desktopLayer = File.ReadAllText(Path.Combine(sourceRoot, "Services", "DesktopLayerService.cs"));
        string reattach = ExtractMethodBlock(desktopLayer, "public void Reattach(");
        Require(reattach.Contains("PlaceCompactAboveDesktopHost(", StringComparison.Ordinal) &&
                !reattach.Contains("if (!ownerChanged)", StringComparison.Ordinal),
            "DesktopLayerService.Reattach must always evaluate desktop-layer Z-order instead of returning early when owner is unchanged.");

        Console.WriteLine("PASS issue-18-19 desktop-layer: Z-order band preservation, Progman recovery, Win+D, topmost demotion, and BringAboveDesktopPeers.");
    }

    private static void CheckFilePropertiesRouting(string sourceRoot)
    {
        string fileMenu = File.ReadAllText(Path.Combine(sourceRoot, "MainWindow.FileContextMenu.cs"));
        string handler = ExtractMethodBlock(fileMenu, "private async Task<bool> HandleFileMenuSelectionAsync(");
        int propertiesIdx = handler.IndexOf("if (verb == \"properties\")", StringComparison.Ordinal);
        int earlyReturnIdx = handler.IndexOf("if (!selection.IsFallback && !IsDocumentItem(item)) return false;", StringComparison.Ordinal);
        Require(propertiesIdx > 0 && earlyReturnIdx > propertiesIdx,
            "HandleFileMenuSelectionAsync must intercept verb == \"properties\" BEFORE returning false for non-document items.");
        Require(handler.Contains("_host.ShellLauncher.PropertiesAsync(item.FullPath)", StringComparison.Ordinal),
            "Properties verb must route through the long-lived ShellLauncher.PropertiesAsync STA worker.");

        Console.WriteLine("PASS issue-18-19 properties: Properties verb routes through long-lived ShellLaunchService STA for all file types.");
    }

    private static void CheckStartupJobDetachment(string sourceRoot)
    {
        const uint killOnClose = StartupJobPolicy.JobObjectLimitKillOnJobClose;
        const uint breakaway = StartupJobPolicy.JobObjectLimitBreakawayOk;

        Require(StartupJobPolicy.ShouldAttemptDetach(["--startup"], testRoot: null, primaryAlreadyRunning: false, inJob: true, limitFlags: killOnClose),
            "Should detach when in a kill-on-close Job with no primary running and no guard flag.");
        Require(!StartupJobPolicy.ShouldAttemptDetach(["--startup"], testRoot: null, primaryAlreadyRunning: false, inJob: false, limitFlags: killOnClose),
            "Must not detach when process is not in a Job.");
        Require(!StartupJobPolicy.ShouldAttemptDetach(["--startup"], testRoot: null, primaryAlreadyRunning: false, inJob: true, limitFlags: breakaway),
            "Must not detach when Job does not have KILL_ON_JOB_CLOSE.");
        Require(!StartupJobPolicy.ShouldAttemptDetach(["--startup"], testRoot: @"C:\temp\test", primaryAlreadyRunning: false, inJob: true, limitFlags: killOnClose),
            "Must not detach under TUCKPANE_TEST_ROOT.");
        Require(!StartupJobPolicy.ShouldAttemptDetach(["--startup"], testRoot: null, primaryAlreadyRunning: true, inJob: true, limitFlags: killOnClose),
            "Must not detach secondary activation redirects when a primary instance is already running.");
        Require(!StartupJobPolicy.ShouldAttemptDetach(["--startup", StartupJobPolicy.DetachedArgument], testRoot: null, primaryAlreadyRunning: false, inJob: true, limitFlags: killOnClose),
            "Must not detach again when --job-detached anti-loop flag is present.");
        Require(!StartupJobPolicy.ShouldAttemptDetach([StartupJobPolicy.NoDetachArgument], testRoot: null, primaryAlreadyRunning: false, inJob: true, limitFlags: killOnClose),
            "Must respect --no-job-detach opt-out.");

        string[] stripped = StartupJobPolicy.StripInternalArguments(["--startup", StartupJobPolicy.DetachedArgument, @"C:\My Folder\a.tucknote", StartupJobPolicy.NoDetachArgument]);
        Require(stripped.SequenceEqual(["--startup", @"C:\My Folder\a.tucknote"]),
            "StripInternalArguments must remove internal job flags while preserving user arguments.");

        string built = StartupJobPolicy.BuildDetachedArgumentString(["--create-organizer-in", @"C:\My Folder\Dir\", "say \"hi\""]);
        Require(built == "--create-organizer-in \"C:\\My Folder\\Dir\\\\\" \"say \\\"hi\\\"\" --job-detached",
            $"Unexpected quoted argument line: {built}");

        // Live Windows API check on current process.
        Require(StartupJobDetachment.TryQueryCurrentJobLimitFlags(out _, out _),
            "TryQueryCurrentJobLimitFlags must succeed on Windows.");

        string appSource = File.ReadAllText(Path.Combine(sourceRoot, "App.xaml.cs"));
        string runMethod = ExtractMethodBlock(appSource, "private static int Run(");
        int detachIdx = runMethod.IndexOf("StartupJobDetachment.TryRelaunchOutsideKillOnCloseJob(", StringComparison.Ordinal);
        int registerIdx = runMethod.IndexOf("AppInstance.FindOrRegisterForKey(", StringComparison.Ordinal);
        Require(detachIdx > 0 && registerIdx > detachIdx &&
                runMethod.Contains("StartupJobPolicy.StripInternalArguments(args)", StringComparison.Ordinal),
            "Program.Run must attempt Job detachment before AppInstance registration and strip internal flags.");

        Console.WriteLine("PASS issue-18-19 job: kill-on-close Job policy, quoting, anti-loop guard, live Win32 query, and Program.Run wiring.");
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
