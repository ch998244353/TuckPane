using Microsoft.UI.Dispatching;
using TuckPane.Services;

namespace TuckPane;

public sealed partial class AppHost
{
    private DispatcherQueueTimer? _organizerPointerTimer;
    private MainWindow[] _organizerPointerWindows = [];
    private bool _hasLastPolledCursor;
    private NativeMethods.POINT _lastPolledCursor;
    private IntPtr _lastPolledHit;

    internal void SetOrganizerPointerPolling(MainWindow window, bool enabled)
    {
        bool subscribed = Array.IndexOf(_organizerPointerWindows, window) >= 0;
        if (enabled != subscribed)
        {
            _organizerPointerWindows = enabled
                ? [.. _organizerPointerWindows, window]
                : _organizerPointerWindows.Where(candidate => candidate != window).ToArray();
            _hasLastPolledCursor = false;
            _lastPolledHit = IntPtr.Zero;
        }

        if (_organizerPointerWindows.Length == 0)
        {
            if (_organizerPointerTimer is { IsRunning: true }) _organizerPointerTimer.Stop();
            return;
        }

        if (_organizerPointerTimer is null)
        {
            _organizerPointerTimer = _dispatcher.CreateTimer();
            _organizerPointerTimer.IsRepeating = true;
            _organizerPointerTimer.Tick += OrganizerPointerTimer_Tick;
        }

        TimeSpan interval = TimeSpan.FromMilliseconds(State.GlobalSettings.PerformanceTuning.PointerPollMilliseconds);
        if (_organizerPointerTimer.Interval != interval) _organizerPointerTimer.Interval = interval;
        if (!_organizerPointerTimer.IsRunning) _organizerPointerTimer.Start();
    }

    internal void DisposePointerPolling()
    {
        _organizerPointerTimer?.Stop();
        _organizerPointerWindows = [];
        _hasLastPolledCursor = false;
        _lastPolledHit = IntPtr.Zero;
    }

    internal static bool ShouldDispatchPointerPoll(
        bool cursorMoved,
        bool needsWindowHit,
        bool hitWindowChanged,
        bool needsStationaryTick)
    {
        if (cursorMoved || needsStationaryTick) return true;
        return needsWindowHit && hitWindowChanged;
    }

    private void OrganizerPointerTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        MainWindow[] windows = _organizerPointerWindows;
        if (windows.Length == 0) return;

        NativeMethods.POINT? point = NativeMethods.GetCursorPos(out var cursor) ? cursor : null;
        bool cursorMoved = !point.HasValue || !_hasLastPolledCursor ||
            point.Value.X != _lastPolledCursor.X || point.Value.Y != _lastPolledCursor.Y;
        if (point.HasValue)
        {
            _hasLastPolledCursor = true;
            _lastPolledCursor = point.Value;
        }
        else
        {
            _hasLastPolledCursor = false;
        }

        IntPtr hit = IntPtr.Zero;
        bool hitRead = false;
        bool hitChanged = false;
        foreach (MainWindow window in windows)
        {
            // A previous window's poll can synchronously change subscriptions.
            if (windows != _organizerPointerWindows && Array.IndexOf(_organizerPointerWindows, window) < 0) continue;
            bool needsHit = window.NeedsPointerWindowHit;
            if (!hitRead && point.HasValue && needsHit)
            {
                hit = NativeMethods.WindowFromPoint(point.Value);
                hitRead = true;
                hitChanged = hit != _lastPolledHit;
                _lastPolledHit = hit;
            }
            if (!ShouldDispatchPointerPoll(cursorMoved, needsHit, hitChanged, window.NeedsStationaryPointerTick))
            {
                continue;
            }
            window.PollOrganizerPointer(point, hit);
        }
    }
}
