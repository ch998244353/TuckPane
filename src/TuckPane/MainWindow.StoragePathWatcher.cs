using TuckPane.Services;

namespace TuckPane;

public sealed partial class MainWindow
{
    private FileSystemWatcher? _storagePathWatcher;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _storagePathRetryTimer;
    private int _storagePathErrorBackoffSeconds;
    private int _storagePathRefreshPosted;

    // ReadDirectoryChangesW keeps watching the old directory handle after a root rename.
    // Watch its name in the parent so the configured path can reconnect to a new handle.
    private void StartStoragePathWatcher()
    {
        if (_storagePathWatcher is not null) return;
        string? parent = Path.GetDirectoryName(_storage.ItemsRoot);
        if (!Directory.Exists(parent)) return;
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(parent!, Path.GetFileName(_storage.ItemsRoot))
            {
                InternalBufferSize = 65536,
                NotifyFilter = NotifyFilters.DirectoryName
            };
            watcher.Created += StoragePathWatcher_Changed;
            watcher.Deleted += StoragePathWatcher_Changed;
            watcher.Renamed += StoragePathWatcher_Changed;
            watcher.Error += StoragePathWatcher_Error;
            _storagePathWatcher = watcher;
            watcher.EnableRaisingEvents = true;
            _storagePathErrorBackoffSeconds = 0;
            _storagePathRetryTimer?.Stop();
        }
        catch (Exception ex)
        {
            _storagePathWatcher = null;
            watcher?.Dispose();
            AppLogger.Error("Storage path watcher start failed", ex);
        }
    }

    private void StoragePathWatcher_Changed(object sender, FileSystemEventArgs args)
    {
        if (_closing || !ReferenceEquals(sender, _storagePathWatcher)) return;
        Interlocked.Increment(ref _catalogRefreshGeneration);
        if (Interlocked.Exchange(ref _storagePathRefreshPosted, 1) == 0 &&
            !DispatcherQueue.TryEnqueue(() =>
            {
                Volatile.Write(ref _storagePathRefreshPosted, 0);
                if (!_closing && ReferenceEquals(sender, _storagePathWatcher))
                {
                    _storagePathErrorBackoffSeconds = 0;
                    ReconnectStorageWatcher();
                }
            })) Volatile.Write(ref _storagePathRefreshPosted, 0);
    }

    private void StoragePathWatcher_Error(object sender, ErrorEventArgs args)
    {
        if (_closing || !ReferenceEquals(sender, _storagePathWatcher)) return;
        AppLogger.Error("Storage path watcher lost notifications", args.GetException());
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (_closing || !ReferenceEquals(sender, _storagePathWatcher)) return;
            _storagePathWatcher.Dispose();
            _storagePathWatcher = null;
            ScheduleStoragePathRetry();
        });
    }

    private void ScheduleStoragePathRetry()
    {
        if (_closing) return;
        _storagePathErrorBackoffSeconds = _storagePathErrorBackoffSeconds <= 0
            ? 1
            : Math.Min(30, _storagePathErrorBackoffSeconds * 2);
        if (_storagePathRetryTimer is null)
        {
            _storagePathRetryTimer = DispatcherQueue.CreateTimer();
            _storagePathRetryTimer.IsRepeating = false;
            _storagePathRetryTimer.Tick += (_, _) =>
            {
                if (_closing) return;
                ReconnectStorageWatcher();
                if (_storagePathWatcher is null) ScheduleStoragePathRetry();
            };
        }
        _storagePathRetryTimer.Stop();
        _storagePathRetryTimer.Interval = TimeSpan.FromSeconds(_storagePathErrorBackoffSeconds);
        _storagePathRetryTimer.Start();
    }

    private void StopStoragePathRetryTimer()
    {
        _storagePathRetryTimer?.Stop();
    }

    private void ReconnectStorageWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
        _watcherRecovery.HealthyChange();
        StartWatcher();
        _ = RunSafelyAsync(() => RefreshCatalogAsync(false, true), "收纳目录可用性刷新失败");
    }
}
