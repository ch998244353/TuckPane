namespace TuckPane.Core;

// Pure-logic idle reclamation tracker for hidden secondary windows (NoteWindow / TodoWindow / ConsoleWindow).
// Distinguishes user-closed hides (eligible for idle reclaim) from tray-hide / drag-hide (never reclaimed).
internal sealed class SecondaryWindowIdleTracker
{
    private long _hiddenSinceTickMs;
    private long _generation;
    private bool _eligible;

    internal static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(5);

    internal bool IsScheduled => _eligible;
    internal long Generation => _generation;

    internal long MarkHiddenEligible(long nowTickMs)
    {
        _eligible = true;
        _hiddenSinceTickMs = nowTickMs;
        return ++_generation;
    }

    internal void Cancel()
    {
        _eligible = false;
        _hiddenSinceTickMs = 0;
        ++_generation;
    }

    internal bool ShouldReclaim(long generation, long nowTickMs, TimeSpan timeout) =>
        _eligible && generation == _generation && nowTickMs - _hiddenSinceTickMs >= (long)timeout.TotalMilliseconds;
}
