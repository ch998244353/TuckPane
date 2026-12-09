using TuckPane;
using TuckPane.Core;
using TuckPane.Models;
using TuckPane.Services;

internal static class Release437Checks
{
    private const string MonitorIdA = @"\\?\DISPLAY#DELA100#5&11111111&0&UID256#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private const string MonitorIdB = @"\\?\DISPLAY#SAM0200#5&22222222&0&UID512#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";
    private const string MonitorIdC = @"\\?\DISPLAY#LG0300#5&33333333&0&UID768#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}";

    internal static void Run(string? area)
    {
        if (area is not (null or "all" or "positions" or "naming" or "perf"))
            throw new ArgumentException("Expected --release-437 [all|positions|naming|perf].");

        string isolatedRoot = Path.Combine(Path.GetTempPath(), "TuckPane-release437-root-" + Guid.NewGuid().ToString("N"));
        string? previousTestRoot = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT");
        Directory.CreateDirectory(isolatedRoot);
        Environment.SetEnvironmentVariable("TUCKPANE_TEST_ROOT", isolatedRoot);
        try
        {
            if (area is null or "all" or "positions") CheckPositions();
            if (area is null or "all" or "naming") CheckNaming();
            if (area is null or "all" or "perf") CheckPerf();
        }
        finally
        {
            try { AppLogger.FlushAsync().GetAwaiter().GetResult(); }
            finally
            {
                Environment.SetEnvironmentVariable("TUCKPANE_TEST_ROOT", previousTestRoot);
                CleanupIsolatedTempDir(isolatedRoot, "TuckPane-release437-root-");
            }
        }

        Console.WriteLine($"PASS --release-437 {area ?? "all"}: focused pure-logic checks complete. No GUI/OS control.");
    }

    private static void CheckPositions()
    {
        CheckDualMonitorResolution();
        CheckConsolePlacementAndStateStore();
        CheckClampOverlappedWindow();
        CheckNoteAndTodoPlacementRecovery();
    }

    private static void CheckDualMonitorResolution()
    {
        DisplayInfo primaryA = MakeDisplay(@"\\.\DISPLAY1", 0, 0, 1920, 1080, 1040, 1.0, MonitorIdA, isPrimary: true);
        DisplayInfo secondaryB = MakeDisplay(@"\\.\DISPLAY2", 1920, 0, 2560, 1440, 1400, 1.25, MonitorIdB, isPrimary: false);

        // (a) MonitorId swap (\\.\DISPLAY1 <-> \\.\DISPLAY2): matches physical monitor regardless of swapped Device.
        DisplayInfo swappedA = primaryA with { Device = @"\\.\DISPLAY2" };
        DisplayInfo swappedB = secondaryB with { Device = @"\\.\DISPLAY1" };
        DisplayInfo[] swapped = [swappedA, swappedB];

        DisplayInfo resolvedB = DisplayPlacementService.ResolveDisplay(swapped, MonitorIdB, @"\\.\DISPLAY2", out bool fallbackB);
        Require(!fallbackB && resolvedB.MonitorId == MonitorIdB && resolvedB.Device == @"\\.\DISPLAY1" && resolvedB.Work.Left == 1920,
            "Swapped secondary display must match by MonitorId regardless of Device name.");

        DisplayInfo resolvedA = DisplayPlacementService.ResolveDisplay(swapped, MonitorIdA.ToLowerInvariant(), @"\\.\DISPLAY1", out bool fallbackA);
        Require(!fallbackA && resolvedA.MonitorId == MonitorIdA && resolvedA.Device == @"\\.\DISPLAY2" && resolvedA.Work.Left == 0,
            "Swapped primary display must match case-insensitively by MonitorId.");

        // (b) Offline physical monitor: returns primary with isFallback == true and never falsely matches another monitor on \\.\DISPLAY1.
        DisplayInfo replacementC = MakeDisplay(@"\\.\DISPLAY1", 1920, 0, 1920, 1080, 1040, 1.0, MonitorIdC, isPrimary: false);
        DisplayInfo[] offlineDisplays = [replacementC, swappedA];

        DisplayInfo resolvedOffline = DisplayPlacementService.ResolveDisplay(offlineDisplays, MonitorIdB, @"\\.\DISPLAY1", out bool offlineFallback);
        Require(offlineFallback && resolvedOffline.MonitorId == MonitorIdA && resolvedOffline.IsPrimary,
            "Offline MonitorId must fall back to primary instead of matching a different monitor that took over \\\\.\\DISPLAY1.");

        DisplayInfo resolvedSingleOffline = DisplayPlacementService.ResolveDisplay([primaryA], MonitorIdB, @"\\.\DISPLAY1", out bool singleFallback);
        Require(singleFallback && resolvedSingleOffline.MonitorId == MonitorIdA,
            "Offline MonitorId with only primary connected must still report isFallback == true.");

        // (c) Legacy upgrade (null/empty MonitorId, valid MonitorDevice): matches by Device and backfills MonitorId cleanly.
        DisplayInfo[] normal = [primaryA, secondaryB];
        var legacyWidget = new WidgetPosition { MonitorId = null, MonitorDevice = @"\\.\DISPLAY2", XDip = 240, YDip = 120 };
        DisplayInfo legacyResolved = DisplayPlacementService.ResolveDisplay(normal, legacyWidget.MonitorId, legacyWidget.MonitorDevice, out bool legacyFallback);
        Require(!legacyFallback && legacyResolved.MonitorId == MonitorIdB && legacyResolved.Device == @"\\.\DISPLAY2",
            "Legacy saved placement without MonitorId must resolve by MonitorDevice.");
        Require(DisplayPlacementService.BackfillMonitorIdentity(legacyWidget, legacyResolved, legacyFallback),
            "Legacy WidgetPosition must backfill MonitorId.");
        Require(legacyWidget.MonitorId == MonitorIdB && legacyWidget.MonitorDevice == @"\\.\DISPLAY2",
            "Backfilled WidgetPosition must store the resolved MonitorId and Device.");
        Require(!DisplayPlacementService.BackfillMonitorIdentity(legacyWidget, legacyResolved, legacyFallback),
            "Repeated BackfillMonitorIdentity on an already matching placement must be a no-op.");

        var legacyConsole = new ConsolePlacement { MonitorId = string.Empty, MonitorDevice = @"\\.\DISPLAY2", XDip = 100, YDip = 80 };
        var legacyNote = new NoteWindowPlacement { MonitorId = null, MonitorDevice = @"\\.\DISPLAY2", XDip = 40, YDip = 60 };
        var legacyPortable = new PortableNotePlacement { MonitorId = "", MonitorDevice = @"\\.\DISPLAY2", XDip = 40, YDip = 60 };
        DisplayInfo emptyIdResolved = DisplayPlacementService.ResolveDisplay(normal, legacyConsole.MonitorId, legacyConsole.MonitorDevice, out bool emptyIdFallback);
        Require(!emptyIdFallback && emptyIdResolved.MonitorId == MonitorIdB,
            "Empty MonitorId must fall through to legacy Device matching.");
        Require(DisplayPlacementService.BackfillMonitorIdentity(legacyConsole, emptyIdResolved, emptyIdFallback) && legacyConsole.MonitorId == MonitorIdB,
            "Legacy ConsolePlacement must backfill MonitorId.");
        Require(DisplayPlacementService.BackfillMonitorIdentity(legacyNote, emptyIdResolved, emptyIdFallback) && legacyNote.MonitorId == MonitorIdB,
            "Legacy NoteWindowPlacement must backfill MonitorId.");
        Require(DisplayPlacementService.BackfillMonitorIdentity(legacyPortable, emptyIdResolved, emptyIdFallback) && legacyPortable.MonitorId == MonitorIdB,
            "Legacy PortableNotePlacement must backfill MonitorId.");

        // (d) Offline monitor: BackfillMonitorIdentity returns false and never mutates saved MonitorId/MonitorDevice.
        var offlineWidget = new WidgetPosition { MonitorId = MonitorIdB, MonitorDevice = @"\\.\DISPLAY1", XDip = 240, YDip = 120 };
        var offlineConsole = new ConsolePlacement { MonitorId = MonitorIdB, MonitorDevice = @"\\.\DISPLAY1", XDip = 100, YDip = 80 };
        var offlineNote = new NoteWindowPlacement { MonitorId = MonitorIdB, MonitorDevice = @"\\.\DISPLAY1", XDip = 40, YDip = 60 };
        var offlinePortable = new PortableNotePlacement { MonitorId = MonitorIdB, MonitorDevice = @"\\.\DISPLAY1", XDip = 40, YDip = 60 };

        Require(!DisplayPlacementService.BackfillMonitorIdentity(offlineWidget, resolvedOffline, offlineFallback) &&
            offlineWidget.MonitorId == MonitorIdB && offlineWidget.MonitorDevice == @"\\.\DISPLAY1",
            "Offline fallback must not mutate WidgetPosition identity.");
        Require(!DisplayPlacementService.BackfillMonitorIdentity(offlineConsole, resolvedOffline, offlineFallback) &&
            offlineConsole.MonitorId == MonitorIdB && offlineConsole.MonitorDevice == @"\\.\DISPLAY1",
            "Offline fallback must not mutate ConsolePlacement identity.");
        Require(!DisplayPlacementService.BackfillMonitorIdentity(offlineNote, resolvedOffline, offlineFallback) &&
            offlineNote.MonitorId == MonitorIdB && offlineNote.MonitorDevice == @"\\.\DISPLAY1",
            "Offline fallback must not mutate NoteWindowPlacement identity.");
        Require(!DisplayPlacementService.BackfillMonitorIdentity(offlinePortable, resolvedOffline, offlineFallback) &&
            offlinePortable.MonitorId == MonitorIdB && offlinePortable.MonitorDevice == @"\\.\DISPLAY1",
            "Offline fallback must not mutate PortableNotePlacement identity.");

        // (e) Reconnect: when physical monitor returns, ResolveDisplay returns isFallback == false and exact saved coordinates restore.
        DisplayInfo reconnected = DisplayPlacementService.ResolveDisplay(normal, offlineWidget.MonitorId, offlineWidget.MonitorDevice, out bool reconnectFallback);
        Require(!reconnectFallback && reconnected.MonitorId == MonitorIdB && reconnected.Device == @"\\.\DISPLAY2",
            "Reconnected physical monitor must resolve without fallback.");
        NativeMethods.RECT restored = DisplayPlacementService.RestoreToDisplay(offlineWidget, reconnected, widthPx: 400, heightPx: 300);
        Require(restored.Left == 1920 + 300 && restored.Top == 150 && restored.Width == 400 && restored.Height == 300,
            $"Reconnected restore coordinates mismatch: got ({restored.Left},{restored.Top},{restored.Width}x{restored.Height}).");
        Require(DisplayPlacementService.BackfillMonitorIdentity(offlineWidget, reconnected, reconnectFallback) &&
            offlineWidget.MonitorId == MonitorIdB && offlineWidget.MonitorDevice == @"\\.\DISPLAY2",
            "Reconnect backfill should refresh volatile Device while preserving MonitorId.");

        Console.WriteLine("PASS release-437 positions/displays: swap, offline isolation, legacy backfill, offline non-mutation, and reconnect restore.");
    }

    private static void CheckConsolePlacementAndStateStore()
    {
        // (a) IsValidConsolePlacement rejects minimized coordinates and Normalize clears corrupt placement while keeping valid placement and SchemaVersion == 16.
        ConsolePlacement minimizedScaled = new() { XDip = -23552, YDip = -25723.2, WidthDip = 960, HeightDip = 680, MonitorDevice = @"\\.\DISPLAY1", MonitorId = MonitorIdA };
        ConsolePlacement minimizedClassic = new() { XDip = -32000, YDip = -32000, WidthDip = 960, HeightDip = 680, MonitorDevice = @"\\.\DISPLAY1", MonitorId = MonitorIdA };
        ConsolePlacement validPlacement = new() { XDip = 140, YDip = 90, WidthDip = 1020, HeightDip = 700, MonitorDevice = @"\\.\DISPLAY1", MonitorId = MonitorIdA };
        ConsolePlacement leftMonitorPlacement = new() { XDip = -1200, YDip = 100, WidthDip = 960, HeightDip = 680, MonitorDevice = @"\\.\DISPLAY2", MonitorId = MonitorIdB };

        Require(!StateStore.IsValidConsolePlacement(minimizedScaled), "Minimized (-23552, -25723.2) ConsolePlacement must be rejected.");
        Require(!StateStore.IsValidConsolePlacement(minimizedClassic), "Minimized (-32000, -32000) ConsolePlacement must be rejected.");
        Require(!StateStore.IsValidConsolePlacement(new ConsolePlacement { XDip = double.NaN, YDip = 100, WidthDip = 960, HeightDip = 680 }),
            "Non-finite ConsolePlacement must be rejected.");
        Require(!StateStore.IsValidConsolePlacement(new ConsolePlacement { XDip = 100, YDip = 100, WidthDip = 0, HeightDip = 680 }),
            "Zero-width ConsolePlacement must be rejected.");
        Require(StateStore.IsValidConsolePlacement(validPlacement), "Valid primary ConsolePlacement must be accepted.");
        Require(StateStore.IsValidConsolePlacement(leftMonitorPlacement), "Valid negative-X secondary monitor ConsolePlacement must be accepted.");

        foreach (ConsolePlacement corrupt in new[] { minimizedScaled, minimizedClassic })
        {
            var corruptState = new AppStateV2 { ConsolePlacement = corrupt };
            AppStateV2 normalizedCorrupt = StateStore.Normalize(corruptState);
            Require(normalizedCorrupt.ConsolePlacement is null && normalizedCorrupt.SchemaVersion == 16,
                "Normalize must clear corrupt ConsolePlacement and keep SchemaVersion == 16.");
        }

        var validState = new AppStateV2
        {
            ConsolePlacement = new() { XDip = 140, YDip = 90, WidthDip = 1020, HeightDip = 700, MonitorDevice = @"\\.\DISPLAY1", MonitorId = MonitorIdA }
        };
        AppStateV2 normalizedValid = StateStore.Normalize(validState);
        Require(normalizedValid.SchemaVersion == 16 &&
            normalizedValid.ConsolePlacement is { } kept &&
            kept.XDip == 140 && kept.YDip == 90 && kept.WidthDip == 1020 && kept.HeightDip == 700 &&
            kept.MonitorDevice == @"\\.\DISPLAY1" && kept.MonitorId == MonitorIdA,
            "Normalize must preserve valid ConsolePlacement fields and SchemaVersion == 16.");

        // (b) SaveImmediateSync writes state.json atomically to an isolated temp path and preserves MonitorId round-trip.
        string tempDir = Path.Combine(Path.GetTempPath(), "TuckPane-release437-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string statePath = Path.Combine(tempDir, "state.json");
            var store = new StateStore(statePath);
            var toSave = new AppStateV2
            {
                ConsolePlacement = new()
                {
                    XDip = 140,
                    YDip = 90,
                    WidthDip = 1020,
                    HeightDip = 700,
                    MonitorDevice = @"\\.\DISPLAY1",
                    MonitorId = MonitorIdA
                },
                Organizers =
                [
                    new OrganizerDefinition
                    {
                        Name = "TestOrg",
                        StorageAbsolutePath = Path.Combine(tempDir, "org"),
                        Position = new() { MonitorDevice = @"\\.\DISPLAY2", MonitorId = MonitorIdB, XDip = 240, YDip = 120 },
                        ExpandedPosition = new() { MonitorDevice = @"\\.\DISPLAY2", MonitorId = MonitorIdB, XDip = 300, YDip = 150 },
                        DockCenter = new() { MonitorDevice = @"\\.\DISPLAY1", MonitorId = MonitorIdA, XDip = 960, YDip = 48 },
                        Notes =
                        [
                            new NoteDefinition
                            {
                                Name = "Note1",
                                Placement = new() { MonitorDevice = @"\\.\DISPLAY2", MonitorId = MonitorIdB, XDip = 50, YDip = 60, WidthDip = 380, HeightDip = 310 }
                            }
                        ]
                    }
                ]
            };

            store.SaveImmediateSync(toSave);
            Require(File.Exists(statePath), "SaveImmediateSync did not create state.json.");
            Require(!File.Exists(statePath + ".tmp"), "SaveImmediateSync left a temporary .tmp file behind.");

            AppStateV2 reloaded = new StateStore(statePath).LoadAsync().GetAwaiter().GetResult();
            Require(reloaded.SchemaVersion == 16, "Reloaded state must have SchemaVersion == 16.");
            Require(reloaded.ConsolePlacement is { } cp &&
                cp.MonitorId == MonitorIdA && cp.MonitorDevice == @"\\.\DISPLAY1" &&
                cp.XDip == 140 && cp.YDip == 90 && cp.WidthDip == 1020 && cp.HeightDip == 700,
                "ConsolePlacement MonitorId/geometry did not round-trip through SaveImmediateSync.");
            Require(reloaded.Organizers.Count == 1 &&
                reloaded.Organizers[0].Position?.MonitorId == MonitorIdB &&
                reloaded.Organizers[0].ExpandedPosition?.MonitorId == MonitorIdB &&
                reloaded.Organizers[0].DockCenter?.MonitorId == MonitorIdA &&
                reloaded.Organizers[0].Notes.Count == 1 &&
                reloaded.Organizers[0].Notes[0].Placement?.MonitorId == MonitorIdB,
                "Organizer and note MonitorId fields did not round-trip through SaveImmediateSync.");

            // Second synchronous save verifies atomic overwrite + backup rotation without leftover .tmp.
            toSave.ConsolePlacement!.XDip = 210;
            store.SaveImmediateSync(toSave);
            Require(File.Exists(statePath + ".bak") && !File.Exists(statePath + ".tmp"),
                "Second SaveImmediateSync must rotate backup cleanly without leaving .tmp.");
            AppStateV2 reloadedSecond = new StateStore(statePath).LoadAsync().GetAwaiter().GetResult();
            Require(reloadedSecond.ConsolePlacement?.XDip == 210 && reloadedSecond.ConsolePlacement?.MonitorId == MonitorIdA,
                "Updated SaveImmediateSync snapshot did not persist.");
        }
        finally
        {
            string fullRoot = Path.GetFullPath(tempDir);
            Require(Path.GetDirectoryName(fullRoot) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
                Path.GetFileName(fullRoot).StartsWith("TuckPane-release437-", StringComparison.Ordinal),
                "Unsafe temp cleanup path.");
            Directory.Delete(fullRoot, recursive: true);
        }

        Console.WriteLine("PASS release-437 positions/state: ConsolePlacement validation, Normalize sanitization, and atomic SaveImmediateSync MonitorId round-trip.");
    }

    private static void CheckClampOverlappedWindow()
    {
        var work = new NativeMethods.RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1040 };
        var insets = new WindowAlignmentInsets(7, 0, 7, 7);

        // Outer Left = -7 corresponds to visible frame flush at Left = 0 (must not drift inward by 7px).
        var flushLeft = new NativeMethods.RECT { Left = -7, Top = 0, Right = 967, Bottom = 687 };
        NativeMethods.RECT clampedFlush = DisplayPlacementService.ClampOverlappedWindow(flushLeft, work, insets);
        Require(clampedFlush.Left == -7 && clampedFlush.Top == 0 && clampedFlush.Right == 967 && clampedFlush.Bottom == 687 &&
            insets.ToFrame(clampedFlush).Left == 0,
            $"Flush overlapped window drifted inward: got Left={clampedFlush.Left}.");

        // Outer Left = -50 pushes visible frame off-screen (-43) and must clamp cleanly to Left = -7.
        var offscreenLeft = new NativeMethods.RECT { Left = -50, Top = 40, Right = 924, Bottom = 727 };
        NativeMethods.RECT clampedOffscreen = DisplayPlacementService.ClampOverlappedWindow(offscreenLeft, work, insets);
        Require(clampedOffscreen.Left == -7 && clampedOffscreen.Top == 40 && clampedOffscreen.Right == 967 && clampedOffscreen.Bottom == 727 &&
            insets.ToFrame(clampedOffscreen).Left == 0,
            $"Off-screen overlapped window did not clamp cleanly to -7: got Left={clampedOffscreen.Left}.");

        // Flush right/bottom edge (visible right = 1920, visible bottom = 1040) must also stay flush without inward drift.
        var flushRightBottom = new NativeMethods.RECT { Left = 953, Top = 360, Right = 1927, Bottom = 1047 };
        NativeMethods.RECT clampedRightBottom = DisplayPlacementService.ClampOverlappedWindow(flushRightBottom, work, insets);
        Require(clampedRightBottom.Left == 953 && clampedRightBottom.Top == 360 &&
            clampedRightBottom.Right == 1927 && clampedRightBottom.Bottom == 1047,
            "Flush right/bottom overlapped window drifted inward.");

        Console.WriteLine("PASS release-437 positions/clamp: ClampOverlappedWindow keeps -7 flush frame intact and clamps -50 cleanly to -7.");
    }

    private static void CheckNoteAndTodoPlacementRecovery()
    {
        // NotePlacementRecovery preserves MonitorId across Copy and ToPortable, and ignores mutations/minimized events.
        var initialNote = new NoteWindowPlacement
        {
            MonitorDevice = @"\\.\DISPLAY2",
            MonitorId = MonitorIdB,
            XDip = 40,
            YDip = 60,
            WidthDip = 360,
            HeightDip = 300
        };
        var noteRecovery = new NotePlacementRecovery(initialNote);
        initialNote.MonitorId = "mutated-externally";

        NoteWindowPlacement savedNote = noteRecovery.CaptureForSave(null);
        Require(savedNote.MonitorId == MonitorIdB && savedNote.MonitorDevice == @"\\.\DISPLAY2",
            "NotePlacementRecovery must preserve MonitorId in defensive Copy.");

        PortableNotePlacement portableFromNote = NotePlacementRecovery.ToPortable(savedNote);
        Require(portableFromNote.MonitorId == MonitorIdB && portableFromNote.MonitorDevice == @"\\.\DISPLAY2" &&
            portableFromNote.XDip == 40 && portableFromNote.YDip == 60 &&
            portableFromNote.WidthDip == 360 && portableFromNote.HeightDip == 300,
            "NotePlacementRecovery.ToPortable must preserve MonitorId and geometry.");

        Require(noteRecovery.CaptureWindowChange(new NoteWindowPlacement
        {
            MonitorDevice = @"\\.\DISPLAY1",
            MonitorId = MonitorIdA,
            WidthDip = 400,
            HeightDip = 320
        }, isRestored: false) is null, "Minimized Note window change must be ignored.");
        Require(noteRecovery.CaptureForSave(null).MonitorId == MonitorIdB,
            "Ignored Note window change must not overwrite retained MonitorId.");

        NoteWindowPlacement? movedNote = noteRecovery.CaptureWindowChange(new NoteWindowPlacement
        {
            MonitorDevice = @"\\.\DISPLAY1",
            MonitorId = MonitorIdA,
            XDip = 12,
            YDip = 24,
            WidthDip = 400,
            HeightDip = 320
        }, isRestored: true);
        Require(movedNote is not null && movedNote.MonitorId == MonitorIdA,
            "Restored Note window change must capture updated MonitorId.");
        Require(NotePlacementRecovery.ToPortable(new NoteWindowPlacement { MonitorDevice = @"\\.\DISPLAY1", MonitorId = "   " }).MonitorId is null,
            "Whitespace MonitorId must normalize to null in NotePlacementRecovery.ToPortable.");

        // TodoPlacementRecovery preserves MonitorId across Copy and ignores minimized events.
        var initialTodo = new PortableNotePlacement
        {
            MonitorDevice = @"\\.\DISPLAY2",
            MonitorId = MonitorIdB,
            XDip = 75,
            YDip = 95,
            WidthDip = 360,
            HeightDip = 480
        };
        var todoRecovery = new TodoPlacementRecovery(initialTodo);
        initialTodo.MonitorId = "mutated-externally";

        PortableNotePlacement savedTodo = todoRecovery.CaptureForSave(null);
        Require(savedTodo.MonitorId == MonitorIdB && savedTodo.MonitorDevice == @"\\.\DISPLAY2",
            "TodoPlacementRecovery must preserve MonitorId in defensive Copy.");

        Require(todoRecovery.CaptureWindowChange(new PortableNotePlacement
        {
            MonitorDevice = @"\\.\DISPLAY1",
            MonitorId = MonitorIdA,
            WidthDip = 360,
            HeightDip = 480
        }, isRestored: false) is null, "Minimized Todo window change must be ignored.");
        Require(todoRecovery.CaptureForSave(null).MonitorId == MonitorIdB,
            "Ignored Todo window change must not overwrite retained MonitorId.");

        PortableNotePlacement? movedTodo = todoRecovery.CaptureWindowChange(new PortableNotePlacement
        {
            MonitorDevice = @"\\.\DISPLAY1",
            MonitorId = MonitorIdA,
            XDip = 30,
            YDip = 50,
            WidthDip = 380,
            HeightDip = 500
        }, isRestored: true);
        Require(movedTodo is not null && movedTodo.MonitorId == MonitorIdA,
            "Restored Todo window change must capture updated MonitorId.");

        // NoteWindow.PortableSnapshotsMatch detects MonitorId changes (and matches case-insensitively).
        var snapA = new PortableNoteDocument
        {
            Html = "<p>hello</p>",
            Theme = NoteTheme.SunYellow,
            Placement = new() { MonitorDevice = @"\\.\DISPLAY1", MonitorId = MonitorIdA, XDip = 28, YDip = 94, WidthDip = 360, HeightDip = 300 }
        };
        var snapB = new PortableNoteDocument
        {
            Html = "<p>hello</p>",
            Theme = NoteTheme.SunYellow,
            Placement = new() { MonitorDevice = @"\\.\DISPLAY1", MonitorId = MonitorIdA.ToLowerInvariant(), XDip = 28, YDip = 94, WidthDip = 360, HeightDip = 300 }
        };
        Require(NoteWindow.PortableSnapshotsMatch(snapA, snapB, ignoreTheme: true),
            "PortableSnapshotsMatch should treat identical MonitorId differing only by case as matching.");

        snapB.Placement.MonitorId = MonitorIdB;
        Require(!NoteWindow.PortableSnapshotsMatch(snapA, snapB, ignoreTheme: true),
            "PortableSnapshotsMatch must detect MonitorId changes even when Device and coordinates are identical.");

        snapA.Placement.MonitorId = null;
        snapB.Placement.MonitorId = MonitorIdA;
        Require(!NoteWindow.PortableSnapshotsMatch(snapA, snapB, ignoreTheme: true),
            "PortableSnapshotsMatch must detect legacy null -> populated MonitorId backfill.");

        snapB.Placement.MonitorId = string.Empty;
        Require(NoteWindow.PortableSnapshotsMatch(snapA, snapB, ignoreTheme: true),
            "PortableSnapshotsMatch should treat null and empty MonitorId as equivalent.");

        Console.WriteLine("PASS release-437 positions/recovery: NotePlacementRecovery, TodoPlacementRecovery, and PortableSnapshotsMatch MonitorId checks.");
    }

    private static void CheckNaming()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TuckPane-release437-naming-" + Guid.NewGuid().ToString("N"));
        string root = Path.Combine(tempDir, "DefaultRoot");
        string overlapRoot = Path.Combine(tempDir, "OverlapRoot");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(overlapRoot);
        try
        {
            string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string normalizedOverlapRoot = Path.GetFullPath(overlapRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            // 1. Normal window name -> <root>\工作资料, created on disk.
            string work1 = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "工作资料", []);
            Require(work1 == Path.Combine(normalizedRoot, "工作资料") && Directory.Exists(work1),
                $"Normal window name folder mismatch: {work1}");

            // 2. Duplicate folder on disk & occupied/overlapping paths -> auto-numbers 2, 3.
            string work2 = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "工作资料", []);
            Require(work2 == Path.Combine(normalizedRoot, "工作资料 2") && Directory.Exists(work2),
                $"Duplicate folder on disk did not auto-number to 2: {work2}");

            string work3 = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "工作资料", [work1, work2]);
            Require(work3 == Path.Combine(normalizedRoot, "工作资料 3") && Directory.Exists(work3),
                $"Third duplicate folder did not auto-number to 3: {work3}");

            string overlapOccupiedSub = Path.Combine(normalizedOverlapRoot, "工作资料", "Sub");
            string overlap2 = AppPaths.CreateDefaultOrganizerStorageDirectory(overlapRoot, "工作资料", [overlapOccupiedSub]);
            Require(overlap2 == Path.Combine(normalizedOverlapRoot, "工作资料 2") &&
                !Directory.Exists(Path.Combine(normalizedOverlapRoot, "工作资料")) &&
                Directory.Exists(overlap2),
                $"Occupied overlapping path did not skip to 2: {overlap2}");

            string overlap3 = AppPaths.CreateDefaultOrganizerStorageDirectory(overlapRoot, "工作资料", [overlapOccupiedSub]);
            Require(overlap3 == Path.Combine(normalizedOverlapRoot, "工作资料 3") && Directory.Exists(overlap3),
                $"Second creation after overlapping + on-disk collision did not auto-number to 3: {overlap3}");

            // 3. Repeated default "收纳窗" -> 收纳窗, 收纳窗 2, 收纳窗 3.
            string default1 = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "收纳窗", []);
            string default2 = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "收纳窗", []);
            string default3 = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "收纳窗", []);
            Require(default1 == Path.Combine(normalizedRoot, "收纳窗") && Directory.Exists(default1) &&
                default2 == Path.Combine(normalizedRoot, "收纳窗 2") && Directory.Exists(default2) &&
                default3 == Path.Combine(normalizedRoot, "收纳窗 3") && Directory.Exists(default3),
                "Repeated default organizer name did not auto-number 收纳窗 / 2 / 3.");

            // 4. Copy name ("工作 - 副本") -> <root>\工作 - 副本.
            string copyDir = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "工作 - 副本", []);
            Require(copyDir == Path.Combine(normalizedRoot, "工作 - 副本") && Directory.Exists(copyDir),
                $"Copy name folder mismatch: {copyDir}");

            // 5. Station 4 edges -> distinct edge-qualified names and matching folder names.
            (OrganizerDockEdge Edge, string ExpectedZh)[] stationEdges =
            [
                (OrganizerDockEdge.Left, "左侧中转站"),
                (OrganizerDockEdge.Top, "顶部中转站"),
                (OrganizerDockEdge.Right, "右侧中转站"),
                (OrganizerDockEdge.Bottom, "底部中转站")
            ];
            var stationNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (edge, expectedZh) in stationEdges)
            {
                string stationName = AppPaths.ResolveDefaultOrganizerName(OrganizerPlacementMode.Station, edge);
                Require(!string.IsNullOrWhiteSpace(stationName) && stationNames.Add(stationName),
                    $"Station edge {edge} produced blank or duplicate default name: '{stationName}'.");
                if (AppStrings.Language == AppLanguage.ChineseSimplified)
                {
                    Require(stationName == expectedZh,
                        $"Station edge {edge} expected '{expectedZh}', got '{stationName}'.");
                }
                string stationDir = AppPaths.CreateDefaultOrganizerStorageDirectory(root, stationName, [], fallbackName: stationName);
                Require(stationDir == Path.Combine(normalizedRoot, stationName) && Directory.Exists(stationDir),
                    $"Station edge {edge} folder did not match resolved name: {stationDir}");
            }
            Require(stationNames.Count == 4, "Station 4 edges must produce 4 distinct names.");

            // 6. Dock default name -> AppStrings.Get("NavDocks") (differs from "收纳窗"), blank fallback uses fallbackName.
            string dockName = AppPaths.ResolveDefaultOrganizerName(OrganizerPlacementMode.Dock, OrganizerDockEdge.Right);
            Require(!string.IsNullOrWhiteSpace(dockName) &&
                dockName == AppStrings.Get("NavDocks") &&
                dockName != "收纳窗",
                $"Dock default name mismatch: '{dockName}'.");
            string dockDir = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "   ", [], fallbackName: dockName);
            Require(dockDir == Path.Combine(normalizedRoot, dockName) && Directory.Exists(dockDir),
                $"Blank Dock name did not fall back to fallbackName '{dockName}': {dockDir}");

            // 7. Sanitization: illegal chars, trailing spaces/dots, reserved names, only dots, >80-char surrogate boundary.
            Require(AppPaths.SanitizeOrganizerFolderName("项目: A/B*C?") == "项目_ A_B_C_",
                $"Illegal character sanitization mismatch: '{AppPaths.SanitizeOrganizerFolderName("项目: A/B*C?")}'.");
            Require(AppPaths.SanitizeOrganizerFolderName("报告.. ") == "报告",
                $"Trailing spaces/dots sanitization mismatch: '{AppPaths.SanitizeOrganizerFolderName("报告.. ")}'.");
            Require(AppPaths.SanitizeOrganizerFolderName("CON") == "_CON", "CON reserved name was not prefixed.");
            Require(AppPaths.SanitizeOrganizerFolderName("COM1.txt") == "_COM1.txt", "COM1.txt reserved name was not prefixed.");
            Require(AppPaths.SanitizeOrganizerFolderName("NUL") == "_NUL", "NUL reserved name was not prefixed.");
            Require(AppPaths.SanitizeOrganizerFolderName("LPT\u00B2") == "_LPT\u00B2", "LPT² reserved name was not prefixed.");

            string dotsFallback = AppPaths.SanitizeOrganizerFolderName("...", "兜底名称");
            Require(dotsFallback == "兜底名称", $"Only-dots name did not fall back to fallbackName: '{dotsFallback}'.");
            string dotsDefault = AppPaths.SanitizeOrganizerFolderName("...");
            Require(!string.IsNullOrWhiteSpace(dotsDefault) && dotsDefault != "...",
                $"Only-dots name did not fall back cleanly to default: '{dotsDefault}'.");

            string surrogateBoundaryInput = new string('a', 79) + "😀" + "tail";
            string truncatedSurrogate = AppPaths.SanitizeOrganizerFolderName(surrogateBoundaryInput);
            Require(truncatedSurrogate.Length == 79 &&
                truncatedSurrogate == new string('a', 79) &&
                !char.IsHighSurrogate(truncatedSurrogate[^1]) &&
                !char.IsLowSurrogate(truncatedSurrogate[^1]),
                $"Surrogate boundary truncation failed: len={truncatedSurrogate.Length}.");

            string longPlain = AppPaths.SanitizeOrganizerFolderName(new string('汉', 100));
            Require(longPlain.Length == 80, $"Long name truncation expected 80 chars, got {longPlain.Length}.");

            string reservedCreated = AppPaths.CreateDefaultOrganizerStorageDirectory(root, "CON", []);
            Require(reservedCreated == Path.Combine(normalizedRoot, "_CON") && Directory.Exists(reservedCreated),
                $"Sanitized reserved folder creation failed: {reservedCreated}");

            // 8. Missing root dir -> throws DirectoryNotFoundException without creating root.
            string missingRoot = Path.Combine(tempDir, "MissingRoot");
            bool missingThrew = false;
            try { _ = AppPaths.CreateDefaultOrganizerStorageDirectory(missingRoot, "工作资料", []); }
            catch (DirectoryNotFoundException) { missingThrew = true; }
            Require(missingThrew && !Directory.Exists(missingRoot),
                "Missing default root must throw DirectoryNotFoundException without creating the root.");

            // 9. Post-creation rename decoupling: OrganizerNameChange.RenameAsync updates Name only and never alters StorageAbsolutePath.
            var organizer = new OrganizerDefinition
            {
                Name = "工作资料",
                StorageAbsolutePath = work1,
                StorageOwnedByApp = false
            };
            int persistCount = 0;
            OrganizerNameChange.RenameAsync(organizer, "归档文档", () =>
            {
                persistCount++;
                return Task.CompletedTask;
            }).GetAwaiter().GetResult();
            Require(persistCount == 1 &&
                organizer.Name == "归档文档" &&
                organizer.StorageAbsolutePath == work1 &&
                Directory.Exists(work1) &&
                !Directory.Exists(Path.Combine(normalizedRoot, "归档文档")),
                "Post-creation rename must update Name only and leave StorageAbsolutePath and disk folder untouched.");

            // 10. Root-overlap pre-check throws InvalidOperationException immediately (never loops).
            bool rootOccupiedThrew = false;
            try { _ = AppPaths.CreateDefaultOrganizerStoragePath(root, "工作", [root]); }
            catch (InvalidOperationException) { rootOccupiedThrew = true; }
            Require(rootOccupiedThrew, "Occupied defaultRoot itself must throw InvalidOperationException immediately.");

            bool parentOccupiedThrew = false;
            try { _ = AppPaths.CreateDefaultOrganizerStoragePath(root, "工作", [Path.GetDirectoryName(root)!]); }
            catch (InvalidOperationException) { parentOccupiedThrew = true; }
            Require(parentOccupiedThrew, "Occupied ancestor of defaultRoot must throw InvalidOperationException immediately.");

            // 11. StateStore.Normalize resets drive-root DefaultStorageDirectory (e.g. "C:\") to null.
            var driveRootState = new AppStateV2
            {
                GlobalSettings = new GlobalSettings { DefaultStorageDirectory = @"C:\" }
            };
            AppStateV2 normalizedDriveRoot = StateStore.Normalize(driveRootState);
            Require(normalizedDriveRoot.GlobalSettings.DefaultStorageDirectory is null,
                "StateStore.Normalize must reset drive-root DefaultStorageDirectory to null.");

            Console.WriteLine("PASS release-437 naming: default/copy/station/dock naming, collision numbering, sanitization, root-overlap/drive-root guards, missing-root rejection, and rename decoupling.");
        }
        finally
        {
            string fullRoot = Path.GetFullPath(tempDir);
            Require(Path.GetDirectoryName(fullRoot) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
                Path.GetFileName(fullRoot).StartsWith("TuckPane-release437-naming-", StringComparison.Ordinal),
                "Unsafe temp cleanup path.");
            Directory.Delete(fullRoot, recursive: true);
        }
    }

    private static void CheckPerf()
    {
        CheckCompositorClockBooster();
        CheckSecondaryWindowIdleTracker();
        CheckPointerPollDispatch();
        CheckWatcherRecoveryReset();
        CheckStateStorePerfAndCoalescing();
        CheckNoteStoreThemeSkip();
        CheckIconSupportedImageExtensions();
        CheckDiagnosticLogWriterBatching();
    }

    private static void CheckCompositorClockBooster()
    {
        var calls = new List<bool>();
        var booster = new CompositorClockBooster(enable =>
        {
            calls.Add(enable);
            return true;
        });

        CompositorClockBoostLease lease1 = booster.Acquire();
        Require(lease1.IsActive && booster.ActiveCount == 1 && calls.SequenceEqual([true]),
            "First boost lease must report IsActive == true and call setBoost(true) once.");

        CompositorClockBoostLease lease2 = booster.Acquire();
        Require(lease2.IsActive && booster.ActiveCount == 2 && calls.SequenceEqual([true]),
            "Overlapping boost lease must report IsActive == true without redundantly calling setBoost(true).");

        lease1.Dispose();
        Require(booster.ActiveCount == 1 && calls.SequenceEqual([true]),
            "Disposing first overlapping lease must keep boost active.");

        lease1.Dispose();
        Require(booster.ActiveCount == 1 && calls.SequenceEqual([true]),
            "Double-disposing a lease must be idempotent and not release another active lease.");

        lease2.Dispose();
        Require(booster.ActiveCount == 0 && calls.SequenceEqual([true, false]),
            "Disposing last lease must call setBoost(false) once.");

        lease2.Dispose();
        Require(booster.ActiveCount == 0 && calls.SequenceEqual([true, false]),
            "Double-disposing last lease must not underflow or repeat setBoost(false).");

        var failCalls = new List<bool>();
        var failing = new CompositorClockBooster(enable =>
        {
            failCalls.Add(enable);
            return false;
        });
        CompositorClockBoostLease failedLease = failing.Acquire();
        Require(!failedLease.IsActive && !CompositorClockBoostLease.Inactive.IsActive &&
            failing.ActiveCount == 0 && failCalls.SequenceEqual([true]),
            "Failed setBoost(true) must return IsActive == false and leave ActiveCount at 0.");
        failedLease.Dispose();
        Require(failing.ActiveCount == 0 && failCalls.SequenceEqual([true]),
            "Disposing a failed boost lease must not call setBoost(false).");

        Console.WriteLine("PASS release-437 perf/clock: CompositorClockBooster & Lease.IsActive, overlapping leases, idempotent double-dispose, and failed-acquire guard.");
    }

    private static void CheckSecondaryWindowIdleTracker()
    {
        TimeSpan timeout = SecondaryWindowIdleTracker.DefaultIdleTimeout;
        Require(timeout == TimeSpan.FromMinutes(5),
            $"Default idle timeout expected 5 minutes, got {timeout}.");

        var tracker = new SecondaryWindowIdleTracker();
        Require(!tracker.IsScheduled && !tracker.ShouldReclaim(0, 1_000_000, timeout),
            "Fresh tracker must not be scheduled or reclaimable.");

        long gen1 = tracker.MarkHiddenEligible(10_000);
        Require(tracker.IsScheduled && tracker.Generation == gen1,
            "MarkHiddenEligible must schedule tracker and return current generation.");
        Require(!tracker.ShouldReclaim(gen1, 10_000 + 299_999, timeout),
            "Tracker must return false before timeout elapses.");
        Require(tracker.ShouldReclaim(gen1, 10_000 + 300_000, timeout),
            "Tracker must return true right at timeout.");
        Require(tracker.ShouldReclaim(gen1, 10_000 + 450_000, timeout),
            "Tracker must return true after timeout.");

        tracker.Cancel();
        Require(!tracker.IsScheduled &&
            !tracker.ShouldReclaim(gen1, 1_000_000, timeout) &&
            !tracker.ShouldReclaim(tracker.Generation, 1_000_000, timeout),
            "Cancel must clear eligibility and reject prior/current generations.");

        long gen2 = tracker.MarkHiddenEligible(500_000);
        Require(gen2 > gen1 &&
            !tracker.ShouldReclaim(gen1, 900_000, timeout) &&
            !tracker.ShouldReclaim(gen2, 500_000 + 299_999, timeout) &&
            tracker.ShouldReclaim(gen2, 500_000 + 300_000, timeout),
            "Re-marking must invalidate stale generations and track new timeout from re-mark tick.");

        Console.WriteLine("PASS release-437 perf/idle: SecondaryWindowIdleTracker 5-min default, boundaries, Cancel, and stale-generation rejection.");
    }

    private static void CheckPointerPollDispatch()
    {
        Require(!AppHost.ShouldDispatchPointerPoll(cursorMoved: false, needsWindowHit: false, hitWindowChanged: false, needsStationaryTick: false),
            "Stationary cursor with no dwell/hit-change must not dispatch.");
        Require(!AppHost.ShouldDispatchPointerPoll(cursorMoved: false, needsWindowHit: true, hitWindowChanged: false, needsStationaryTick: false),
            "Stationary cursor with unchanged window hit must not dispatch.");
        Require(!AppHost.ShouldDispatchPointerPoll(cursorMoved: false, needsWindowHit: false, hitWindowChanged: true, needsStationaryTick: false),
            "Hit change for window that does not need window hit must not dispatch.");
        Require(AppHost.ShouldDispatchPointerPoll(cursorMoved: true, needsWindowHit: false, hitWindowChanged: false, needsStationaryTick: false),
            "Cursor movement must dispatch.");
        Require(AppHost.ShouldDispatchPointerPoll(cursorMoved: false, needsWindowHit: false, hitWindowChanged: false, needsStationaryTick: true),
            "Active dwell/stationary tick must dispatch.");
        Require(AppHost.ShouldDispatchPointerPoll(cursorMoved: false, needsWindowHit: true, hitWindowChanged: true, needsStationaryTick: false),
            "Hover hit change for hit-aware window must dispatch.");

        Console.WriteLine("PASS release-437 perf/pointer: AppHost.ShouldDispatchPointerPoll stationary skip and movement/dwell/hit-change dispatch.");
    }

    private static void CheckWatcherRecoveryReset()
    {
        var delays = new List<TimeSpan>();
        int restartAttempts = 0;
        int refreshCalls = 0;
        using var recovery = new WatcherRecovery((delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        recovery.RequestAsync(() =>
        {
            restartAttempts++;
            return false;
        }, () => refreshCalls++).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

        Require(restartAttempts == 4 && refreshCalls == 1 &&
            delays.SequenceEqual([
                TimeSpan.FromMilliseconds(250),
                TimeSpan.FromMilliseconds(500),
                TimeSpan.FromMilliseconds(1000),
                TimeSpan.FromMilliseconds(2000)
            ]),
            $"WatcherRecovery burst expected 4 failed attempts + 1 initial refresh, got attempts={restartAttempts}, refreshes={refreshCalls}.");

        // 5th request after exhaustion stops retrying.
        Task exhaustedTask = recovery.RequestAsync(() =>
        {
            restartAttempts++;
            return true;
        }, () => refreshCalls++);
        Require(exhaustedTask.IsCompleted && restartAttempts == 4 && refreshCalls == 1,
            "WatcherRecovery must stop retrying on the 5th request once the 4-attempt budget is exhausted.");

        // HealthyChange resets the retry budget so a subsequent RequestAsync reconnects and runs refresh.
        recovery.HealthyChange();
        recovery.RequestAsync(() =>
        {
            restartAttempts++;
            return true;
        }, () => refreshCalls++).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

        Require(restartAttempts == 5 && refreshCalls == 3 &&
            delays.Count == 5 && delays[4] == TimeSpan.FromMilliseconds(250),
            $"WatcherRecovery did not reconnect and refresh after HealthyChange reset (attempts={restartAttempts}, refreshes={refreshCalls}).");

        Console.WriteLine("PASS release-437 perf/watcher: WatcherRecovery 4-attempt exhaustion stops retrying and HealthyChange resets reconnect budget.");
    }

    private static void CheckStateStorePerfAndCoalescing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TuckPane-release437-perf-state-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // (a) O(N) containment ordering + cycle rejection + note name dedup.
            var parent = new OrganizerDefinition { Name = "Parent", StorageAbsolutePath = Path.Combine(tempDir, "parent") };
            var child1 = new OrganizerDefinition { Name = "Child1", StorageAbsolutePath = Path.Combine(tempDir, "child1"), ContainerOrganizerId = parent.Id };
            var child2 = new OrganizerDefinition { Name = "Child2", StorageAbsolutePath = Path.Combine(tempDir, "child2"), ContainerOrganizerId = parent.Id };
            var cycA = new OrganizerDefinition { Name = "CycA", StorageAbsolutePath = Path.Combine(tempDir, "cyca") };
            var cycB = new OrganizerDefinition { Name = "CycB", StorageAbsolutePath = Path.Combine(tempDir, "cycb") };
            cycA.ContainerOrganizerId = cycB.Id;
            cycB.ContainerOrganizerId = cycA.Id;
            var selfCycle = new OrganizerDefinition { Name = "Self", StorageAbsolutePath = Path.Combine(tempDir, "self") };
            selfCycle.ContainerOrganizerId = selfCycle.Id;
            var station = new OrganizerDefinition
            {
                Name = "Station",
                PlacementMode = OrganizerPlacementMode.Station,
                StorageAbsolutePath = Path.Combine(tempDir, "station"),
                ContainerOrganizerId = parent.Id
            };

            string staleKey = OrganizerContainment.ItemKey(Guid.NewGuid());
            string child1Key = OrganizerContainment.ItemKey(child1.Id);
            string child2Key = OrganizerContainment.ItemKey(child2.Id);
            parent.ItemOrder = [staleKey, child2Key, "file.txt", child2Key];
            parent.Notes =
            [
                new NoteDefinition { Name = "Plan" },
                new NoteDefinition { Name = "plan" },
                new NoteDefinition { Name = "   " },
                new NoteDefinition { Name = "PLAN" },
                new NoteDefinition { Name = "Notes" }
            ];

            var normalizeState = new AppStateV2
            {
                Organizers = [parent, child1, child2, cycA, cycB, selfCycle, station]
            };
            StateStore.Normalize(normalizeState);

            Require(child1.ContainerOrganizerId == parent.Id && child2.ContainerOrganizerId == parent.Id,
                "Valid parent-child containment must be preserved.");
            Require(!(cycA.ContainerOrganizerId == cycB.Id && cycB.ContainerOrganizerId == cycA.Id) &&
                cycB.ContainerOrganizerId is null,
                "Containment cycle must be broken.");
            Require(selfCycle.ContainerOrganizerId is null && station.ContainerOrganizerId is null,
                "Self-containment and station containment must be rejected.");
            Require(parent.ItemOrder.SequenceEqual([child2Key, "file.txt", child1Key]),
                $"Containment ordering mismatch: [{string.Join(", ", parent.ItemOrder)}].");
            Require(parent.Notes.Count == 5 &&
                parent.Notes.All(note => !string.IsNullOrWhiteSpace(note.Name)) &&
                parent.Notes.Select(note => note.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count() == 5 &&
                parent.Notes[0].Name == "Plan" &&
                parent.Notes[4].Name == "Notes",
                "Note name deduplication must preserve unique names and rename case/blank duplicates.");

            // (b) Concurrent callback-less SaveAsync burst coalesces to fewer writes while persisting latest mutated state.
            string statePath = Path.Combine(tempDir, "state.json");
            var store = new StateStore(statePath);
            var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var enteredGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var seedState = new AppStateV2
            {
                ConsolePlacement = new() { XDip = 50, YDip = 60, WidthDip = 960, HeightDip = 680 }
            };
            Task holdSave = store.SaveAsync(seedState, snapshotCaptured: null, beforeSnapshot: async () =>
            {
                enteredGate.TrySetResult();
                await releaseGate.Task;
            });
            enteredGate.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

            const int burstCount = 12;
            var burstTasks = new Task[burstCount];
            for (int i = 1; i <= burstCount; i++)
            {
                var burstState = new AppStateV2
                {
                    ConsolePlacement = new() { XDip = 100 + i, YDip = 80, WidthDip = 960, HeightDip = 680 }
                };
                burstTasks[i - 1] = store.SaveAsync(burstState);
            }

            // All follower calls in the pending coalesced batch share a single completion task.
            for (int i = 2; i < burstCount; i++)
            {
                Require(ReferenceEquals(burstTasks[1], burstTasks[i]),
                    "Callback-less burst followers should share the coalesced batch completion task.");
            }

            releaseGate.TrySetResult();
            Task.WhenAll(burstTasks.Prepend(holdSave)).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

            AppStateV2 persisted = new StateStore(statePath).LoadAsync().GetAwaiter().GetResult();
            Require(persisted.ConsolePlacement?.XDip == 100 + burstCount,
                $"Coalesced burst did not persist latest state: got {persisted.ConsolePlacement?.XDip}.");

            // Because all 12 burst calls coalesced into 1 write after seedState, the rotated .bak must still contain seedState (50), not an intermediate burst write.
            string backupPath = statePath + ".bak";
            Require(File.Exists(backupPath), "Expected backup file after coalesced write.");
            AppStateV2 backupState = new StateStore(backupPath).LoadAsync().GetAwaiter().GetResult();
            Require(backupState.ConsolePlacement?.XDip == 50,
                $"Coalesced burst wrote intermediate states instead of coalescing to 1 write (backup XDip={backupState.ConsolePlacement?.XDip}).");

            // (c) Direct SaveAsync with beforeSnapshot/snapshotCaptured executes callbacks in order.
            var callbackOrder = new List<string>();
            var directState = new AppStateV2
            {
                ConsolePlacement = new() { XDip = 200, YDip = 90, WidthDip = 960, HeightDip = 680 }
            };
            store.SaveAsync(
                directState,
                snapshotCaptured: () =>
                {
                    callbackOrder.Add("snapshotCaptured");
                    directState.ConsolePlacement!.XDip = 333;
                },
                beforeSnapshot: async () =>
                {
                    await Task.Yield();
                    callbackOrder.Add("beforeSnapshot");
                }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Require(callbackOrder.SequenceEqual(["beforeSnapshot", "snapshotCaptured"]),
                $"Direct SaveAsync callback order mismatch: [{string.Join(", ", callbackOrder)}].");
            AppStateV2 afterDirect = new StateStore(statePath).LoadAsync().GetAwaiter().GetResult();
            Require(afterDirect.ConsolePlacement?.XDip == 333,
                "Direct SaveAsync must serialize mutations made during snapshotCaptured.");

            // (d) SaveImmediateSync writes cleanly and reloads exact state.
            var syncState = new AppStateV2
            {
                ConsolePlacement = new() { XDip = 444, YDip = 95, WidthDip = 960, HeightDip = 680, MonitorId = MonitorIdA, MonitorDevice = @"\\.\DISPLAY1" }
            };
            store.SaveImmediateSync(syncState);
            AppStateV2 afterSync = new StateStore(statePath).LoadAsync().GetAwaiter().GetResult();
            Require(afterSync.ConsolePlacement is { XDip: 444, YDip: 95, MonitorId: MonitorIdA },
                "SaveImmediateSync must write cleanly and persist updated state.");

            // (e) Coalesced SaveAsync propagates write failure (target path blocked by directory) without leaving an unobserved fault.
            string blockedStatePath = Path.Combine(tempDir, "blocked-state.json");
            Directory.CreateDirectory(blockedStatePath);
            var blockedStore = new StateStore(blockedStatePath);
            int unobservedFaults = 0;
            void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
            {
                Interlocked.Increment(ref unobservedFaults);
                e.SetObserved();
            }
            TaskScheduler.UnobservedTaskException += OnUnobserved;
            try
            {
                var blockEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var blockRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task directBlocker = blockedStore.SaveAsync(new AppStateV2(), null, async () =>
                {
                    blockEntered.TrySetResult();
                    await blockRelease.Task;
                });
                blockEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

                Task coalesced1 = blockedStore.SaveAsync(new AppStateV2 { ConsolePlacement = new() { XDip = 10, YDip = 10 } });
                Task coalesced2 = blockedStore.SaveAsync(new AppStateV2 { ConsolePlacement = new() { XDip = 20, YDip = 20 } });
                Require(ReferenceEquals(coalesced1, coalesced2),
                    "Coalesced failure batch must share the same completion task.");

                blockRelease.TrySetResult();

                bool directFailed = false;
                try { directBlocker.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { directFailed = true; }
                Require(directFailed, "Direct save targeting a directory path must fail with IO/access exception.");

                bool coalescedFailed = false;
                try { coalesced1.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { coalescedFailed = true; }
                Require(coalescedFailed && coalesced2.IsFaulted,
                    "Coalesced SaveAsync batch must propagate write exception to callers.");

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                Require(Volatile.Read(ref unobservedFaults) == 0,
                    $"Coalesced SaveAsync left {unobservedFaults} unobserved task exception(s).");
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= OnUnobserved;
            }

            Console.WriteLine("PASS release-437 perf/state: O(N) containment/cycle/note dedup, SaveAsync coalescing (12 -> 1 write), SaveImmediateSync, direct callback order, and coalesced fault propagation.");
        }
        finally
        {
            CleanupIsolatedTempDir(tempDir, "TuckPane-release437-perf-state-");
        }
    }

    private static void CheckNoteStoreThemeSkip()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TuckPane-release437-perf-notes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new NoteStore();
            DateTime baselineUtc = new(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc);

            string sameNote = store.CreatePortableAsync(tempDir, "SameNote", new PortableNoteDocument
            {
                Theme = NoteTheme.Graphite,
                Html = "<p>same</p>",
                Placement = new PortableNotePlacement()
            }).GetAwaiter().GetResult();
            string diffNote = store.CreatePortableAsync(tempDir, "DiffNote", new PortableNoteDocument
            {
                Theme = NoteTheme.SunYellow,
                Html = "<p>diff</p>",
                Placement = new PortableNotePlacement()
            }).GetAwaiter().GetResult();
            File.SetLastWriteTimeUtc(sameNote, baselineUtc);
            File.SetLastWriteTimeUtc(diffNote, baselineUtc);
            DateTime sameNoteStamp = File.GetLastWriteTimeUtc(sameNote);

            IReadOnlyList<string> noteFailed = store.ApplyThemeToTopLevelPortableFilesAsync(tempDir, NoteTheme.Graphite)
                .GetAwaiter().GetResult();
            Require(noteFailed.Count == 0, "Portable note theme sync reported unexpected failures.");
            Require(File.GetLastWriteTimeUtc(sameNote) == sameNoteStamp,
                "Portable note already matching target theme must be skipped without rewriting.");
            Require(File.GetLastWriteTimeUtc(diffNote) > sameNoteStamp &&
                store.LoadPortableAsync(diffNote).GetAwaiter().GetResult().Theme == NoteTheme.Graphite,
                "Portable note with different theme must be updated on disk.");

            string sameTodo = store.CreateTodoAsync(tempDir, "SameTodo", new PortableTodoDocument
            {
                Theme = NoteTheme.InkBlack,
                Placement = new PortableNotePlacement { WidthDip = 360, HeightDip = 480 }
            }).GetAwaiter().GetResult();
            string diffTodo = store.CreateTodoAsync(tempDir, "DiffTodo", new PortableTodoDocument
            {
                Theme = NoteTheme.RainBlue,
                Placement = new PortableNotePlacement { WidthDip = 360, HeightDip = 480 }
            }).GetAwaiter().GetResult();
            File.SetLastWriteTimeUtc(sameTodo, baselineUtc);
            File.SetLastWriteTimeUtc(diffTodo, baselineUtc);
            DateTime sameTodoStamp = File.GetLastWriteTimeUtc(sameTodo);

            IReadOnlyList<string> todoFailed = store.ApplyThemeToTopLevelTodoFilesAsync(tempDir, NoteTheme.InkBlack)
                .GetAwaiter().GetResult();
            Require(todoFailed.Count == 0, "Portable todo theme sync reported unexpected failures.");
            Require(File.GetLastWriteTimeUtc(sameTodo) == sameTodoStamp,
                "Portable todo already matching target theme must be skipped without rewriting.");
            Require(File.GetLastWriteTimeUtc(diffTodo) > sameTodoStamp &&
                store.LoadTodoAsync(diffTodo).GetAwaiter().GetResult().Theme == NoteTheme.InkBlack,
                "Portable todo with different theme must be updated on disk.");

            Console.WriteLine("PASS release-437 perf/notes: top-level portable note/todo theme sync skips matching files and updates mismatched files.");
        }
        finally
        {
            CleanupIsolatedTempDir(tempDir, "TuckPane-release437-perf-notes-");
        }
    }

    private static void CheckIconSupportedImageExtensions()
    {
        foreach (string ext in new[] { ".png", ".jpg", ".webp", ".PNG", ".JPG", ".WEBP" })
            Require(IconCacheService.IsSupportedImageExtension(ext), $"Expected supported image extension: '{ext}'.");

        foreach (string ext in new[] { ".exe", ".lnk", ".pdf", ".ico", "" })
            Require(!IconCacheService.IsSupportedImageExtension(ext), $"Expected unsupported extension: '{ext}'.");

        Console.WriteLine("PASS release-437 perf/icons: IconCacheService.IsSupportedImageExtension allowlist.");
    }

    private static void CheckDiagnosticLogWriterBatching()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "TuckPane-release437-perf-diag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // (a) Batch writes persist all abnormal records and skip normal records.
            string batchDir = Path.Combine(tempDir, "batch");
            var batchWriter = new DiagnosticLogWriter(batchDir, capacity: 128, maximumBytes: 64 * 1024, fileCount: 4);
            try
            {
                for (int i = 0; i < 10; i++)
                {
                    batchWriter.Write(DiagnosticRecord.Create(DiagnosticArea.Runtime, DiagnosticStage.Failed, count: i, origin: "CheckPerf"));
                }
                for (int i = 0; i < 3; i++)
                {
                    batchWriter.Write(DiagnosticRecord.Create(DiagnosticArea.Runtime, DiagnosticStage.Notice, count: i, origin: "CheckPerf"));
                }
                Require(batchWriter.FlushAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(),
                    "Batched DiagnosticLogWriter FlushAsync timed out.");
                DiagnosticLogWriter.Snapshot snap = batchWriter.SnapshotWithStatusAsync().GetAwaiter().GetResult();
                Require(snap.Records.Count == 10 && snap.UnreadableFiles == 0 && snap.InvalidRecords == 0 &&
                    batchWriter.Dropped == 0 && batchWriter.WriteFailures == 0,
                    $"Expected 10 abnormal records persisted cleanly, got {snap.Records.Count} (dropped={batchWriter.Dropped}, failures={batchWriter.WriteFailures}).");
            }
            finally
            {
                batchWriter.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            // (b) Rotation honors _maximumBytes and _fileCount in batched mode.
            string rotateDir = Path.Combine(tempDir, "rotate");
            const int maxBytes = 512;
            const int maxFiles = 3;
            var rotateWriter = new DiagnosticLogWriter(rotateDir, capacity: 64, maximumBytes: maxBytes, fileCount: maxFiles);
            try
            {
                for (int i = 0; i < 6; i++)
                {
                    rotateWriter.Write(DiagnosticRecord.Create(DiagnosticArea.Transfer, DiagnosticStage.Failed, count: i, origin: "RotateCheck"));
                }
                Require(rotateWriter.FlushAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(),
                    "Rotating DiagnosticLogWriter FlushAsync timed out.");
                for (int index = 0; index < maxFiles; index++)
                {
                    string path = Path.Combine(rotateDir, $"runtime.{index}.jsonl");
                    Require(File.Exists(path), $"Expected rotated diagnostic file runtime.{index}.jsonl.");
                    Require(new FileInfo(path).Length <= maxBytes,
                        $"Diagnostic file runtime.{index}.jsonl exceeded maxBytes ({new FileInfo(path).Length} > {maxBytes}).");
                }
                Require(!File.Exists(Path.Combine(rotateDir, $"runtime.{maxFiles}.jsonl")),
                    "DiagnosticLogWriter exceeded configured fileCount.");
                DiagnosticLogWriter.Snapshot rotateSnap = rotateWriter.SnapshotWithStatusAsync().GetAwaiter().GetResult();
                Require(rotateSnap.Records.Count >= maxFiles && rotateSnap.UnreadableFiles == 0 && rotateSnap.InvalidRecords == 0,
                    $"Rotated snapshot unexpected: count={rotateSnap.Records.Count}, unreadable={rotateSnap.UnreadableFiles}, invalid={rotateSnap.InvalidRecords}.");
            }
            finally
            {
                rotateWriter.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            // (c) Write failures are isolated in batched mode without blocking FlushAsync.
            string blockedPath = Path.Combine(tempDir, "blocked-by-file");
            File.WriteAllText(blockedPath, "block directory creation");
            var failingWriter = new DiagnosticLogWriter(blockedPath, capacity: 32, maximumBytes: 4096, fileCount: 2);
            try
            {
                failingWriter.Write(DiagnosticRecord.Create(DiagnosticArea.Runtime, DiagnosticStage.Failed, count: 1, origin: "FailCheck"));
                failingWriter.Write(DiagnosticRecord.Create(DiagnosticArea.Runtime, DiagnosticStage.Failed, count: 2, origin: "FailCheck"));
                Require(failingWriter.FlushAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(),
                    "DiagnosticLogWriter FlushAsync must not block when batched writes fail.");
                Require(failingWriter.WriteFailures == 2 && failingWriter.Dropped == 2,
                    $"Expected 2 isolated write failures, got failures={failingWriter.WriteFailures}, dropped={failingWriter.Dropped}.");
            }
            finally
            {
                failingWriter.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }

            Console.WriteLine("PASS release-437 perf/diag: DiagnosticLogWriter batch persistence, maxBytes/fileCount rotation, and failure isolation.");
        }
        finally
        {
            CleanupIsolatedTempDir(tempDir, "TuckPane-release437-perf-diag-");
        }
    }

    private static void CleanupIsolatedTempDir(string tempDir, string expectedPrefix)
    {
        string fullRoot = Path.GetFullPath(tempDir);
        Require(Path.GetDirectoryName(fullRoot) == Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) &&
            Path.GetFileName(fullRoot).StartsWith(expectedPrefix, StringComparison.Ordinal),
            "Unsafe temp cleanup path.");
        Directory.Delete(fullRoot, recursive: true);
    }

    private static DisplayInfo MakeDisplay(
        string device, int left, int top, int width, int height, int workHeight, double scale, string monitorId, bool isPrimary) =>
        new(
            device,
            new NativeMethods.RECT { Left = left, Top = top, Right = left + width, Bottom = top + height },
            new NativeMethods.RECT { Left = left, Top = top, Right = left + width, Bottom = top + workHeight },
            scale,
            monitorId,
            isPrimary);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
