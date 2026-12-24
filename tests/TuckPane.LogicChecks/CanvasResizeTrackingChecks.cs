using TuckPane.Core;

internal static class CanvasResizeTrackingChecks
{
    internal static void Run()
    {
        CheckTrackerLogic();
        CheckMainWindowWiring();
        Console.WriteLine("PASS --canvas-resize-tracking: background frame tracking, press coordinate unpacking, double-click edge press, and wiring checks (no live desktop UI).");
    }

    private static void CheckTrackerLogic()
    {
        const short Down = unchecked((short)0x8000);
        const short StaleLowBit = 0x0001;

        Require(CanvasResizeTracker.IsPrimaryButtonDown(Down, 0, buttonsSwapped: false),
            "Normal mouse must detect pressed left button via high bit.");
        Require(!CanvasResizeTracker.IsPrimaryButtonDown(StaleLowBit, 0, buttonsSwapped: false),
            "Stale low bit from GetAsyncKeyState must not be treated as button down.");
        Require(!CanvasResizeTracker.IsPrimaryButtonDown(0, Down, buttonsSwapped: false),
            "Right button must not count as primary when buttons are not swapped.");
        Require(CanvasResizeTracker.IsPrimaryButtonDown(0, Down, buttonsSwapped: true) &&
            !CanvasResizeTracker.IsPrimaryButtonDown(Down, 0, buttonsSwapped: true),
            "Swapped mouse buttons must track VK_RBUTTON as primary.");

        Require(CanvasResizeTracker.IsEscapeDown(Down) && !CanvasResizeTracker.IsEscapeDown(StaleLowBit),
            "Escape detection must check high bit only.");

        // Positive and negative (multi-monitor left/above primary) lParam unpacking.
        IntPtr positive = PackPoint(1920, 1080);
        Require(CanvasResizeTracker.UnpackSignedPoint(positive) == (1920, 1080),
            "Positive lParam coordinates must unpack accurately.");
        IntPtr negative = PackPoint(-340, -25);
        Require(CanvasResizeTracker.UnpackSignedPoint(negative) == (-340, -25),
            "Negative multi-monitor lParam coordinates must sign-extend accurately.");

        // Background outward drag: cursor moves outside HWND with primary button held -> Commit.
        Require(CanvasResizeTracker.ResolveFrame(
                probeRunning: false, primaryButtonDown: true, escapeDown: false,
                hasCursor: true, cursorX: 1205, cursorY: 600,
                hasLastCursor: true, lastCursorX: 1200, lastCursorY: 600) == CanvasResizeFrameAction.Commit,
            "Cursor movement while primary button is held must commit even without WM_MOUSEMOVE.");

        // Unchanged cursor must not trigger redundant SetWindowPos churn.
        Require(CanvasResizeTracker.ResolveFrame(
                probeRunning: false, primaryButtonDown: true, escapeDown: false,
                hasCursor: true, cursorX: 1205, cursorY: 600,
                hasLastCursor: true, lastCursorX: 1205, lastCursorY: 600) == CanvasResizeFrameAction.None,
            "Unchanged cursor position must skip redundant commits.");

        // Releasing mouse outside non-foreground window (no WM_LBUTTONUP) must complete immediately.
        Require(CanvasResizeTracker.ResolveFrame(
                probeRunning: false, primaryButtonDown: false, escapeDown: false,
                hasCursor: true, cursorX: 1300, cursorY: 650,
                hasLastCursor: true, lastCursorX: 1205, lastCursorY: 600) == CanvasResizeFrameAction.Complete,
            "Button release outside window must complete the resize session.");

        // Escape cancels/completes even while button is still held.
        Require(CanvasResizeTracker.ResolveFrame(
                probeRunning: false, primaryButtonDown: true, escapeDown: true,
                hasCursor: true, cursorX: 1300, cursorY: 650,
                hasLastCursor: true, lastCursorX: 1205, lastCursorY: 600) == CanvasResizeFrameAction.Complete,
            "Escape key must finish an active resize session.");

        // Synthetic resize probe runs without a physical mouse button held.
        Require(CanvasResizeTracker.ResolveFrame(
                probeRunning: true, primaryButtonDown: false, escapeDown: false,
                hasCursor: true, cursorX: 1300, cursorY: 650,
                hasLastCursor: false, lastCursorX: 0, lastCursorY: 0) == CanvasResizeFrameAction.None,
            "Synthetic resize probe must not be terminated or overridden by live button polling.");

        // Fast flick-drag: cursor already moved past the 6-DIP edge before WM_LBUTTONDOWN ran.
        Require(CanvasResizeTracker.ShouldApplyLiveCursorAfterStart(
                probeRunning: false, hasLiveCursor: true, startX: 500, startY: 300, liveX: 514, liveY: 300),
            "Live cursor movement after press must be applied immediately after session start.");
        Require(!CanvasResizeTracker.ShouldApplyLiveCursorAfterStart(
                probeRunning: false, hasLiveCursor: true, startX: 500, startY: 300, liveX: 500, liveY: 300) &&
            !CanvasResizeTracker.ShouldApplyLiveCursorAfterStart(
                probeRunning: true, hasLiveCursor: true, startX: 500, startY: 300, liveX: 514, liveY: 300),
            "Unmoved cursor or synthetic probe must not queue extra live catch-up.");

        Require(CanvasResizeTracker.ShouldCompleteOnCaptureChanged(hasSession: true, captured: true) &&
            !CanvasResizeTracker.ShouldCompleteOnCaptureChanged(hasSession: true, captured: false) &&
            !CanvasResizeTracker.ShouldCompleteOnCaptureChanged(hasSession: false, captured: true),
            "WM_CAPTURECHANGED should only complete when the resize session actually held native capture.");
    }

    private static void CheckMainWindowWiring()
    {
        string root = Environment.CurrentDirectory;
        string main = File.ReadAllText(Path.Combine(root, "src", "TuckPane", "MainWindow.xaml.cs"));
        string input = File.ReadAllText(Path.Combine(root, "src", "TuckPane", "MainWindow.CanvasResizeInput.cs"));

        string begin = Body(main, "private bool TryBeginCanvasResize(");
        Require(begin.Contains("StartCanvasResizeRendering();", StringComparison.Ordinal) &&
            begin.Contains("ShouldApplyLiveCursorAfterStart(", StringComparison.Ordinal) &&
            !begin.Contains("if (NativeMethods.GetCapture() != _hwnd) return false;", StringComparison.Ordinal),
            "TryBeginCanvasResize must start frame-driven tracking, catch up live cursor, and not abort solely on background capture.");

        string msg = Body(main, "private bool TryHandleCanvasResizeWindowMessage(");
        Require(msg.Contains("WM_LBUTTONDOWN or NativeMethods.WM_LBUTTONDBLCLK", StringComparison.Ordinal) &&
            msg.Contains("WM_NCLBUTTONDOWN or NativeMethods.WM_NCLBUTTONDBLCLK", StringComparison.Ordinal) &&
            msg.Contains("TryGetMouseMessageScreenPoint(", StringComparison.Ordinal) &&
            msg.Contains("ShouldCompleteOnCaptureChanged(", StringComparison.Ordinal),
            "Window message handler must unpack press lParam coordinates and handle double-click edge presses.");

        Require(input.Contains("CompositionTarget.Rendering += CanvasResizeRendering;", StringComparison.Ordinal) &&
            input.Contains("CompositionTarget.Rendering -= CanvasResizeRendering;", StringComparison.Ordinal) &&
            input.Contains("SM_SWAPBUTTON", StringComparison.Ordinal) &&
            input.Contains("CanvasResizeTracker.ResolveFrame(", StringComparison.Ordinal) &&
            input.Contains("TryGetPointerScreenPoint(pointer.Position", StringComparison.Ordinal),
            "CanvasResizeInput must run frame-synced tracking and forward exact XAML press coordinates.");
    }

    private static IntPtr PackPoint(short x, short y) =>
        new IntPtr((int)(((uint)(ushort)y << 16) | (ushort)x));

    private static string Body(string source, string signature)
    {
        int start = source.IndexOf(signature, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException($"Missing method signature: {signature}");
        int end = source.IndexOf("\n    private ", start + signature.Length, StringComparison.Ordinal);
        return source[start..(end < 0 ? source.Length : end)];
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
