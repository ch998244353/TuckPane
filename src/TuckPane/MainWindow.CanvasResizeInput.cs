using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TuckPane.Core;
using TuckPane.Services;
using Windows.Foundation;

namespace TuckPane;

public sealed partial class MainWindow
{
    private CanvasResizeFrame? _canvasResizeAppliedFrame;

    private bool TryGetCanvasResizeFrame(out CanvasResizeFrame frame, out NativeMethods.POINT clientOrigin)
    {
        frame = default;
        clientOrigin = default;
        if (!WindowRoot.IsLoaded || !TryGetElementScreenBounds(ExpandedPanel, out var panel) ||
            !NativeMethods.GetClientRect(_hwnd, out var client) ||
            !NativeMethods.ClientToScreen(_hwnd, ref clientOrigin)) return false;
        int left = Math.Max(0, panel.Left - clientOrigin.X);
        int top = Math.Max(0, panel.Top - clientOrigin.Y);
        int right = Math.Min(client.Width, panel.Right - clientOrigin.X);
        int bottom = Math.Min(client.Height, panel.Bottom - clientOrigin.Y);
        frame = new(left, top, right - left, bottom - top, WindowRoot.XamlRoot.RasterizationScale);
        return frame.IsValid;
    }

    private void RefreshCanvasResizeLayout()
    {
        if (_closing || !_expanded || _animating || IsDock ||
            _definition.PlacementMode == Models.OrganizerPlacementMode.Station) return;
        if (!TryGetCanvasResizeFrame(out var frame, out _) || _canvasResizeAppliedFrame != frame)
            UpdateCanvasResizeEdgeWindows(show: true);
    }

    private bool TryHandleCanvasResizePress(PointerRoutedEventArgs args)
    {
        if (args.Handled || args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return false;
        PointerPoint pointer = args.GetCurrentPoint(WindowRoot);
        if (!pointer.Properties.IsLeftButtonPressed) return false;
        NativeMethods.POINT? pressCursor = TryGetPointerScreenPoint(pointer.Position, out NativeMethods.POINT screenPoint)
            ? screenPoint
            : null;
        if (_canvasResize is null && !TryBeginCanvasResize(pressCursor: pressCursor)) return false;
        args.Handled = true;
        return true;
    }

    private bool TryGetPointerScreenPoint(Point windowPosition, out NativeMethods.POINT screenPoint)
    {
        screenPoint = default;
        if (_hwnd == IntPtr.Zero || WindowRoot.XamlRoot is null) return false;
        var origin = new NativeMethods.POINT();
        if (!NativeMethods.ClientToScreen(_hwnd, ref origin)) return false;
        double scale = Math.Max(1, WindowRoot.XamlRoot.RasterizationScale);
        screenPoint = new NativeMethods.POINT
        {
            X = origin.X + (int)Math.Round(windowPosition.X * scale),
            Y = origin.Y + (int)Math.Round(windowPosition.Y * scale)
        };
        return true;
    }

    private static bool TryGetMouseMessageScreenPoint(
        IntPtr hWnd,
        IntPtr lParam,
        bool screenCoordinates,
        out NativeMethods.POINT point)
    {
        (int x, int y) = CanvasResizeTracker.UnpackSignedPoint(lParam);
        point = new NativeMethods.POINT { X = x, Y = y };
        if (screenCoordinates) return true;
        if (hWnd != IntPtr.Zero && NativeMethods.ClientToScreen(hWnd, ref point)) return true;
        return NativeMethods.GetCursorPos(out point);
    }

    private static bool IsPrimaryMouseButtonDown()
    {
        bool swapped = NativeMethods.GetSystemMetrics(NativeMethods.SM_SWAPBUTTON) != 0;
        short left = NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON);
        short right = swapped ? NativeMethods.GetAsyncKeyState(NativeMethods.VK_RBUTTON) : (short)0;
        return CanvasResizeTracker.IsPrimaryButtonDown(left, right, swapped);
    }

    private void StartCanvasResizeRendering()
    {
        if (!_canvasResizeRenderingSubscribed)
        {
            CompositionTarget.Rendering += CanvasResizeRendering;
            _canvasResizeRenderingSubscribed = true;
        }
        _canvasResizeClockBoostLease ??= NativeMethods.AcquireCompositorClockBoost();
    }

    private void StopCanvasResizeRendering()
    {
        if (_canvasResizeRenderingSubscribed)
        {
            CompositionTarget.Rendering -= CanvasResizeRendering;
            _canvasResizeRenderingSubscribed = false;
        }
        if (_canvasResizeClockBoostLease is not null)
        {
            _canvasResizeClockBoostLease.Dispose();
            _canvasResizeClockBoostLease = null;
        }
        _canvasResizeCommitQueued = false;
        _hasPendingCanvasResizeCursor = false;
        _hasLastCanvasResizeCursor = false;
    }

    private void CanvasResizeRendering(object? sender, object args)
    {
        if (_closing || _canvasResize is not { } session)
        {
            StopCanvasResizeRendering();
            return;
        }
        bool primaryDown = IsPrimaryMouseButtonDown();
        bool escapeDown = CanvasResizeTracker.IsEscapeDown(NativeMethods.GetAsyncKeyState(NativeMethods.VK_ESCAPE));
        bool hasCursor = NativeMethods.GetCursorPos(out NativeMethods.POINT cursor);
        CanvasResizeFrameAction action = CanvasResizeTracker.ResolveFrame(
            _canvasResizeProbeRunning,
            primaryDown,
            escapeDown,
            hasCursor,
            cursor.X,
            cursor.Y,
            _hasLastCanvasResizeCursor,
            _lastCanvasResizeCursor.X,
            _lastCanvasResizeCursor.Y);
        if (action == CanvasResizeFrameAction.Complete)
        {
            StopCanvasResizeRendering();
            QueueCanvasResizeCompletion(
                finalCursor: !escapeDown && hasCursor ? cursor : null,
                commitCurrentCursor: !escapeDown);
            return;
        }
        if (action == CanvasResizeFrameAction.Commit)
        {
            _hasPendingCanvasResizeCursor = false;
            CommitCanvasResize(cursor);
            if (_canvasResize is { } active) SetCanvasResizeCursor(active.Edge);
        }
    }
}
