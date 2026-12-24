namespace TuckPane.Core;

internal enum CanvasResizeFrameAction
{
    None,
    Commit,
    Complete
}

internal static class CanvasResizeTracker
{
    internal static bool IsPrimaryButtonDown(short leftButtonState, short rightButtonState, bool buttonsSwapped) =>
        ((buttonsSwapped ? rightButtonState : leftButtonState) & 0x8000) != 0;

    internal static bool IsEscapeDown(short escapeState) => (escapeState & 0x8000) != 0;

    internal static (int X, int Y) UnpackSignedPoint(IntPtr lParam)
    {
        long packed = lParam.ToInt64();
        return (unchecked((short)(packed & 0xFFFF)), unchecked((short)((packed >> 16) & 0xFFFF)));
    }

    internal static CanvasResizeFrameAction ResolveFrame(
        bool probeRunning,
        bool primaryButtonDown,
        bool escapeDown,
        bool hasCursor,
        int cursorX,
        int cursorY,
        bool hasLastCursor,
        int lastCursorX,
        int lastCursorY)
    {
        if (probeRunning) return CanvasResizeFrameAction.None;
        if (!primaryButtonDown || escapeDown) return CanvasResizeFrameAction.Complete;
        if (!hasCursor) return CanvasResizeFrameAction.None;
        if (hasLastCursor && cursorX == lastCursorX && cursorY == lastCursorY) return CanvasResizeFrameAction.None;
        return CanvasResizeFrameAction.Commit;
    }

    internal static bool ShouldCompleteOnCaptureChanged(bool hasSession, bool captured) =>
        hasSession && captured;

    internal static bool ShouldApplyLiveCursorAfterStart(
        bool probeRunning,
        bool hasLiveCursor,
        int startX,
        int startY,
        int liveX,
        int liveY) =>
        !probeRunning && hasLiveCursor && (liveX != startX || liveY != startY);
}
