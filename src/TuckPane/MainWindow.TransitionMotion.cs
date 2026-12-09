using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using TuckPane.Core;
using TuckPane.Models;

namespace TuckPane;

public sealed partial class MainWindow
{
    private static readonly TimeSpan TransitionWatchInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan TransitionRenderTimeout = TimeSpan.FromMilliseconds(100);

    private async Task RunTransitionFramesAsync(double target, bool reducedMotion, long previous, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AnimationTraceMetrics? metrics = _animationTrace?.Metrics;
        DispatcherQueue queue = DispatcherQueue;
        DispatcherQueueTimer watchdog = queue.CreateTimer();
        watchdog.Interval = TransitionWatchInterval;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        double response = _definition.PlacementMode == OrganizerPlacementMode.Station
            ? StationTransitionResponseSeconds
            : TransitionResponseSeconds;
        double omega = 9.2 / response;
        DispatcherQueueHandler processFrame = AdvanceFrame;
        bool queued = false;
        bool subscribed = false;

        void AdvanceFrame()
        {
            queued = false;
            if (completion.Task.IsCompleted) return;
            try
            {
                long now = Stopwatch.GetTimestamp();
                double seconds = Math.Clamp(Stopwatch.GetElapsedTime(previous, now).TotalSeconds, 1d / 240d, 1d / 30d);
                previous = now;
                bool settled = AdvanceTransitionProgress(target, reducedMotion, omega, seconds);
                ApplyTransitionFrame(_transitionProgress, reducedMotion);
                if (settled) completion.TrySetResult();
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        }

        void QueueFrame(bool fromRendering)
        {
            if (queued || completion.Task.IsCompleted) return;
            long now = Stopwatch.GetTimestamp();
            if (!fromRendering && Stopwatch.GetElapsedTime(previous, now) < TransitionRenderTimeout) return;
            queued = true;
            if (fromRendering) metrics?.RecordRendering(now);
            metrics?.RecordWait(rendered: false, completed: fromRendering);
            // Keep window geometry updates out of the compositor event itself.
            if (!queue.TryEnqueue(processFrame)) completion.TrySetCanceled(cancellationToken);
        }

        void Rendering(object? sender, object args) => QueueFrame(fromRendering: true);
        void CheckForStalledRendering(DispatcherQueueTimer sender, object args) => QueueFrame(fromRendering: false);

        try
        {
            AdvanceFrame();
            if (!completion.Task.IsCompleted)
            {
                CompositionTarget.Rendering += Rendering;
                subscribed = true;
                watchdog.Tick += CheckForStalledRendering;
                watchdog.Start();
            }
            await completion.Task;
        }
        finally
        {
            if (subscribed) CompositionTarget.Rendering -= Rendering;
            watchdog.Stop();
            watchdog.Tick -= CheckForStalledRendering;
        }
    }

    private bool AdvanceTransitionProgress(double target, bool reducedMotion, double omega, double seconds)
    {
        if (reducedMotion)
        {
            _transitionProgress = MoveTowards(_transitionProgress, target, seconds / (ReducedMotionDurationMs / 1000d));
            _transitionVelocity = 0;
        }
        else
        {
            double displacement = _transitionProgress - target;
            double helper = _transitionVelocity + omega * displacement;
            double decay = Math.Exp(-omega * seconds);
            _transitionProgress = Math.Clamp(target + (displacement + helper * seconds) * decay, 0, 1);
            _transitionVelocity = (_transitionVelocity - omega * helper * seconds) * decay;
        }
        if (Math.Abs(target - _transitionProgress) > .001 || Math.Abs(_transitionVelocity) > .01) return false;
        _transitionProgress = target;
        _transitionVelocity = 0;
        return true;
    }
}
