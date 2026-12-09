using System.Diagnostics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TuckPane.Core;
using TuckPane.Services;
using Windows.Foundation;

namespace TuckPane;

public sealed partial class MainWindow
{
    private bool _dropScrollRendering;
    private bool _dropScrollUsesMouse;
    private Point _dropScrollPointer;
    private long _dropScrollLastFrame;
    private double _dropScrollTarget;

    private void TrackDropScroll(DragEventArgs e)
    {
        if (IsDock || !HoverViewportVisible || ItemsScrollView.ScrollableHeight <= .5)
        {
            StopDropScroll();
            return;
        }
        _dropScrollUsesMouse = _itemDragPointerType == PointerDeviceType.Mouse &&
            (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
        if (_dropScrollUsesMouse)
        {
            if (!RefreshDropScrollMousePosition())
            {
                StopDropScroll();
                return;
            }
        }
        else _dropScrollPointer = e.GetPosition(ItemsScrollView);
        double speed = GetDropEdgeDelta(1);
        if (speed == 0)
        {
            StopDropScroll();
            return;
        }
        if (_dropScrollRendering) return;

        double offset = ItemsScrollView.VerticalOffset;
        if (speed < 0 && offset <= .5 ||
            speed > 0 && offset >= ItemsScrollView.ScrollableHeight - .5) return;

        StopSmoothScrollRendering();
        _dropScrollTarget = offset;
        _dropScrollLastFrame = Stopwatch.GetTimestamp();
        _dropScrollRendering = true;
        ItemsScrollView.ViewChanged += DropScroll_ViewChanged;
        CompositionTarget.Rendering += DropScroll_Rendering;
    }

    private double GetDropEdgeDelta(double seconds) =>
        OrganizerScrollMath.DropEdgeDelta(_dropScrollPointer.X, _dropScrollPointer.Y,
            ItemsScrollView.ActualWidth, ItemsScrollView.ActualHeight, seconds);

    private bool RefreshDropScrollMousePosition()
    {
        if ((NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) == 0 ||
            (NativeMethods.GetAsyncKeyState(NativeMethods.VK_ESCAPE) & 0x8000) != 0 ||
            !NativeMethods.GetCursorPos(out var screen) ||
            !TryScreenToHoverViewport(screen, out Point point)) return false;
        IntPtr hit = NativeMethods.WindowFromPoint(screen);
        if (hit != _hwnd && (hit == IntPtr.Zero || !NativeMethods.IsChild(_hwnd, hit))) return false;
        _dropScrollPointer = point;
        return true;
    }

    // A virtualized item can lose the routed drop target as its row scrolls out.
    // Keep the scroll only while that same window still owns the physical drag.
    private bool DropScrollRemainsAtMouseEdge() =>
        _dropScrollRendering && _dropScrollUsesMouse && RefreshDropScrollMousePosition() && GetDropEdgeDelta(1) != 0;

    private void DropScroll_Rendering(object? sender, object args)
    {
        if (!_dropScrollRendering) return;
        if (!HoverViewportVisible ||
            !_dragHasLocalFile && _itemReorderSession is not { IsNativeDragging: true } ||
            _dropScrollUsesMouse && !DropScrollRemainsAtMouseEdge())
        {
            StopDropScroll();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        double elapsed = Math.Clamp(Stopwatch.GetElapsedTime(_dropScrollLastFrame, now).TotalSeconds, 0, .05);
        _dropScrollLastFrame = now;
        double delta = GetDropEdgeDelta(elapsed);
        double next = Math.Clamp(_dropScrollTarget + delta, 0, Math.Max(0, ItemsScrollView.ScrollableHeight));
        if (next != _dropScrollTarget)
        {
            _dropScrollTarget = next;
            if (ItemsScrollView.ScrollTo(0, next, _immediateScrollOptions) < 0) StopDropScroll();
        }
        else if (Math.Abs(ItemsScrollView.VerticalOffset - _dropScrollTarget) <= .5)
        {
            StopDropScroll();
        }
    }

    private void DropScroll_ViewChanged(ScrollView sender, object args)
    {
        if (_itemReorderSession is not { IsNativeDragging: true, State: ItemDragState.InternalPreview } session) return;
        Point position = ItemsScrollView.TransformToVisual(ItemsRepeater).TransformPoint(_dropScrollPointer);
        UpdateInternalOleTarget(session, position);
    }

    private void StopDropScroll()
    {
        if (!_dropScrollRendering) return;
        _dropScrollRendering = false;
        ItemsScrollView.ViewChanged -= DropScroll_ViewChanged;
        CompositionTarget.Rendering -= DropScroll_Rendering;
    }
}
