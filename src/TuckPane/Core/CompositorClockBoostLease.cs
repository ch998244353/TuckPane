namespace TuckPane.Core;

internal sealed class CompositorClockBoostLease : IDisposable
{
    internal static readonly CompositorClockBoostLease Inactive = new(null);

    private readonly CompositorClockBooster? _owner;
    private int _disposed;

    internal CompositorClockBoostLease(CompositorClockBooster? owner) => _owner = owner;

    internal bool IsActive => _owner is not null;

    public void Dispose()
    {
        if (_owner is not null && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _owner.Release();
        }
    }
}

// Reference-counted guard ensuring every DCompositionBoostCompositorClock(true) is paired with exactly one (false),
// even when animations overlap, get interrupted, or tear down concurrently.
internal sealed class CompositorClockBooster
{
    private readonly Func<bool, bool> _setBoost;
    private readonly object _gate = new();
    private int _activeCount;

    internal CompositorClockBooster(Func<bool, bool> setBoost) => _setBoost = setBoost;

    internal int ActiveCount
    {
        get { lock (_gate) return _activeCount; }
    }

    internal CompositorClockBoostLease Acquire()
    {
        bool acquired;
        lock (_gate)
        {
            if (_activeCount == 0)
            {
                acquired = _setBoost(true);
                if (acquired) _activeCount = 1;
            }
            else
            {
                _activeCount++;
                acquired = true;
            }
        }
        return acquired ? new CompositorClockBoostLease(this) : CompositorClockBoostLease.Inactive;
    }

    internal void Release()
    {
        lock (_gate)
        {
            if (_activeCount <= 0) return;
            _activeCount--;
            if (_activeCount == 0)
            {
                _ = _setBoost(false);
            }
        }
    }
}
