using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using TuckPane.Core;

namespace TuckPane.Services;

// Shell COM objects and file/process identities are owned by one lazily started background STA.
internal sealed class DockRunningService : IDisposable
{
    private const long IdentityRefreshIntervalMs = 5000;

    private readonly record struct CachedItemIdentity(
        long Stamp,
        long Length,
        long CheckedAtMs,
        DockItemIdentity Identity);

    private readonly record struct CachedProcessIdentity(
        long CreationTime,
        string? Path,
        string? AppId,
        bool AccessDenied);

    private readonly Dictionary<string, CachedItemIdentity> _identities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, CachedProcessIdentity> _processCache = [];
    private readonly HashSet<uint> _seenPids = [];
    private readonly List<uint> _stalePids = [];
    private readonly HashSet<string> _activePathSet = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _staleIdentityKeys = [];
    private readonly List<DockOpenWindow> _windowBuffer = [];
    private readonly HashSet<string> _folderBuffer = new(StringComparer.OrdinalIgnoreCase);
    private readonly BlockingCollection<(string[] Paths, TaskCompletionSource<Dictionary<string, bool>> Completion)> _requests = new(1);
    private readonly object _sync = new();
    private readonly Func<string[], Dictionary<string, bool>> _sample;
    private StringBuilder? _processPathBuffer;
    private StringBuilder? _appIdBuffer;
    private IShellWindows? _shellWindows;
    private object? _shortcutShell;
    private Thread? _worker;
    private bool _disposed;

    internal DockRunningService(Func<string[], Dictionary<string, bool>>? sample = null) => _sample = sample ?? Sample;

    private long _requestedEpoch, _cacheEpoch;
    internal void Invalidate() => Interlocked.Increment(ref _requestedEpoch);

    internal Task<Dictionary<string, bool>> SampleAsync(string[] paths)
    {
        var completion = new TaskCompletionSource<Dictionary<string, bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_worker is null)
            {
                var worker = new Thread(Work) { IsBackground = true, Name = "TuckPane Dock open-state" };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
                _worker = worker;
            }
            if (!_requests.TryAdd((paths, completion))) throw new InvalidOperationException("A Dock sample is already queued.");
        }
        return completion.Task;
    }

    private void Work()
    {
        try
        {
            foreach (var request in _requests.GetConsumingEnumerable())
            {
                lock (_sync)
                {
                    if (_disposed) { request.Completion.SetCanceled(); continue; }
                }
                try { request.Completion.SetResult(_sample(request.Paths)); }
                catch (Exception ex) { request.Completion.SetException(ex); }
            }
        }
        finally
        {
            Release(ref _shellWindows);
            Release(ref _shortcutShell);
            lock (_sync) _requests.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            if (_worker is null) _requests.Dispose();
            else _requests.CompleteAdding();
        }
        // An in-flight COM call still belongs to this STA. Shutdown never joins it.
    }

    private Dictionary<string, bool> Sample(string[] paths)
    {
        long epoch = Interlocked.Read(ref _requestedEpoch);
        if (_cacheEpoch != epoch)
        {
            _identities.Clear();
            _cacheEpoch = epoch;
        }

        long nowMs = Environment.TickCount64;
        var identities = new DockItemIdentity[paths.Length];
        Func<object?> getShortcutShell = GetShortcutShell;
        bool needsWindows = false, needsFolders = false;
        for (int index = 0; index < paths.Length; index++)
        {
            DockItemIdentity identity = ResolveCached(paths[index], nowMs, getShortcutShell);
            identities[index] = identity;
            needsWindows |= identity.Kind is DockIdentityKind.Executable or DockIdentityKind.AppId;
            needsFolders |= identity.Kind is DockIdentityKind.Folder;
        }

        IReadOnlyList<DockOpenWindow> windows = needsWindows
            ? CaptureWindows(_processPathBuffer ??= new StringBuilder(32768), _appIdBuffer ??= new StringBuilder(512))
            : Array.Empty<DockOpenWindow>();

        _folderBuffer.Clear();
        if (needsFolders)
        {
            CaptureFolders(_folderBuffer);
        }

        var result = new Dictionary<string, bool>(paths.Length, StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < paths.Length; index++)
        {
            result[paths[index]] = DockRunningState.IsOpen(identities[index], windows, _folderBuffer);
        }

        PruneStaleIdentities(paths);
        return result;
    }

    private void PruneStaleIdentities(string[] paths)
    {
        if (_identities.Count <= paths.Length) return;
        _activePathSet.Clear();
        for (int i = 0; i < paths.Length; i++) _activePathSet.Add(paths[i]);
        _staleIdentityKeys.Clear();
        foreach (string key in _identities.Keys)
        {
            if (!_activePathSet.Contains(key)) _staleIdentityKeys.Add(key);
        }
        for (int i = 0; i < _staleIdentityKeys.Count; i++)
        {
            _identities.Remove(_staleIdentityKeys[i]);
        }
    }

    private object? GetShortcutShell()
    {
        if (_shortcutShell is not null) return _shortcutShell;
        try
        {
            Type? type = Type.GetTypeFromProgID("Shell.Application");
            if (type is not null) _shortcutShell = Activator.CreateInstance(type);
        }
        catch
        {
            Release(ref _shortcutShell);
        }
        return _shortcutShell;
    }

    private DockItemIdentity ResolveCached(string path, long nowMs, Func<object?> getShell)
    {
        try
        {
            if (_identities.TryGetValue(path, out CachedItemIdentity cached) &&
                nowMs - cached.CheckedAtMs < IdentityRefreshIntervalMs)
            {
                return cached.Identity;
            }

            if (Directory.Exists(path))
            {
                var folderIdentity = new DockItemIdentity(DockIdentityKind.Folder, Path.GetFullPath(path));
                _identities[path] = new CachedItemIdentity(0, -1, nowMs, folderIdentity);
                return folderIdentity;
            }
            if (!CanResolveFile(path))
            {
                _identities[path] = new CachedItemIdentity(0, -2, nowMs, default);
                return default;
            }
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                _identities.Remove(path);
                return default;
            }
            long stamp = file.LastWriteTimeUtc.Ticks, length = file.Length;
            if (cached.Identity.Kind != DockIdentityKind.Unknown && cached.Stamp == stamp && cached.Length == length)
            {
                _identities[path] = cached with { CheckedAtMs = nowMs };
                return cached.Identity;
            }
            DockItemIdentity identity = Resolve(path, getShell, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            // Retry unresolved shell identities on later samples (a COM failure is not permanent).
            if (identity.Kind != DockIdentityKind.Unknown)
                _identities[path] = new CachedItemIdentity(stamp, length, nowMs, identity);
            else
                _identities.Remove(path);
            return identity;
        }
        catch { return default; }
    }

    private static bool CanResolveFile(string path)
    {
        ReadOnlySpan<char> extension = Path.GetExtension(path.AsSpan());
        return DockRunningState.IsExecutableExtension(extension) ||
            extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase);
    }

    private static DockItemIdentity Resolve(string path, Func<object?> getShell, HashSet<string> visited)
    {
        if (visited.Count >= 8 || !visited.Add(path)) return default;
        if (Directory.Exists(path)) return new(DockIdentityKind.Folder, Path.GetFullPath(path));
        string extension = Path.GetExtension(path);
        if (DockRunningState.IsExecutableExtension(extension))
            return new(DockIdentityKind.Executable, Path.GetFullPath(path));
        if (!extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return default;
        if (ShellLinkTarget.TryRead(path, out string target, out string arguments))
        {
            target = Environment.ExpandEnvironmentVariables(target.Trim().Trim('"'));
            if (!Path.IsPathRooted(target)) target = Path.GetFullPath(target, Path.GetDirectoryName(path)!);
            if (!DockRunningState.CanMatchExecutableShortcut(arguments))
            {
                const string appsFolder = @"shell:AppsFolder\";
                string normalizedArguments = arguments.Trim().Trim('"');
                if (!string.Equals(Path.GetFileName(target), "explorer.exe", StringComparison.OrdinalIgnoreCase) ||
                    !normalizedArguments.StartsWith(appsFolder, StringComparison.OrdinalIgnoreCase)) return default;
                string? explicitAppId = ReadShortcutAppId(path, getShell());
                return !string.IsNullOrWhiteSpace(explicitAppId) &&
                    string.Equals(normalizedArguments, appsFolder + explicitAppId, StringComparison.OrdinalIgnoreCase)
                        ? new(DockIdentityKind.AppId, explicitAppId)
                        : default;
            }
            DockItemIdentity resolved = Resolve(target, getShell, visited);
            if (resolved.Kind != DockIdentityKind.Unknown) return resolved;
        }
        string? appId = ReadShortcutAppId(path, getShell());
        return !string.IsNullOrWhiteSpace(appId) ? new(DockIdentityKind.AppId, appId) : default;
    }

    private static string? ReadShortcutAppId(string path, object? shell)
    {
        if (shell is null) return null;
        object? folder = null, item = null;
        try
        {
            folder = ((dynamic)shell).NameSpace(Path.GetDirectoryName(path));
            if (folder is null) return null;
            item = ((dynamic)folder).ParseName(Path.GetFileName(path));
            return item is null ? null : ((dynamic)item).ExtendedProperty("System.AppUserModel.ID") as string;
        }
        catch { return null; }
        finally { ReleaseObject(item); ReleaseObject(folder); }
    }

    private List<DockOpenWindow> CaptureWindows(StringBuilder pathBuffer, StringBuilder appIdBuffer)
    {
        _windowBuffer.Clear();
        _seenPids.Clear();

        (string? Path, string? Id) Identity(IntPtr hwnd)
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return default;
            bool firstSightThisSweep = _seenPids.Add(pid);
            if (_processCache.TryGetValue(pid, out CachedProcessIdentity cached))
            {
                if (!firstSightThisSweep)
                {
                    return cached.AccessDenied ? default : (cached.Path, cached.AppId);
                }
                if (cached.AccessDenied)
                {
                    return default;
                }
                // Verify PID has not been recycled by checking process creation timestamp once per sweep.
                IntPtr verify = OpenProcess(0x1000, false, pid);
                if (verify != IntPtr.Zero)
                {
                    try
                    {
                        if (NativeMethods.GetProcessTimes(verify, out long creation, out _, out _, out _) &&
                            creation == cached.CreationTime)
                        {
                            return (cached.Path, cached.AppId);
                        }
                        return ReadAndCacheProcessIdentity(pid, verify, pathBuffer, appIdBuffer);
                    }
                    finally { CloseHandle(verify); }
                }
                _processCache[pid] = new CachedProcessIdentity(0, null, null, AccessDenied: true);
                return default;
            }

            IntPtr process = OpenProcess(0x1000, false, pid);
            if (process == IntPtr.Zero)
            {
                _processCache[pid] = new CachedProcessIdentity(0, null, null, AccessDenied: true);
                return default;
            }
            try
            {
                return ReadAndCacheProcessIdentity(pid, process, pathBuffer, appIdBuffer);
            }
            finally { CloseHandle(process); }
        }

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            try
            {
                if (!IsApplicationWindow(hwnd)) return true;
                var identity = Identity(hwnd);
                _windowBuffer.Add(new(identity.Path, identity.Id, true));
                // Classic UWP frames belong to ApplicationFrameHost; the child
                // owns the actual app identity. Do not descend arbitrary apps.
                if (identity.Path is not null &&
                    Path.GetFileName(identity.Path.AsSpan()).Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                {
                    EnumChildWindows(hwnd, (child, _) =>
                    {
                        var app = Identity(child);
                        if (!string.IsNullOrEmpty(app.Id)) _windowBuffer.Add(new(app.Path, app.Id, true));
                        return true;
                    }, IntPtr.Zero);
                }
            }
            catch { /* A window may disappear between any two Win32 reads. */ }
            return true;
        }, IntPtr.Zero);

        // Prune exited PIDs so recycled PIDs never inherit stale cache entries.
        if (_processCache.Count > _seenPids.Count)
        {
            _stalePids.Clear();
            foreach (uint pid in _processCache.Keys)
            {
                if (!_seenPids.Contains(pid)) _stalePids.Add(pid);
            }
            for (int i = 0; i < _stalePids.Count; i++)
            {
                _processCache.Remove(_stalePids[i]);
            }
        }

        return _windowBuffer;
    }

    private (string? Path, string? Id) ReadAndCacheProcessIdentity(
        uint pid,
        IntPtr process,
        StringBuilder pathBuffer,
        StringBuilder appIdBuffer)
    {
        NativeMethods.GetProcessTimes(process, out long creation, out _, out _, out _);
        pathBuffer.Clear();
        int length = pathBuffer.Capacity;
        string? executable = QueryFullProcessImageName(process, 0, pathBuffer, ref length) ? pathBuffer.ToString() : null;
        uint idLength = (uint)appIdBuffer.Capacity;
        string? id = null;
        appIdBuffer.Clear();
        int status = GetApplicationUserModelId(process, ref idLength, appIdBuffer);
        if (status == 0 && idLength > 1)
        {
            id = appIdBuffer.ToString();
        }
        else if (status == 122 && idLength is > 1 and < 32768)
        {
            appIdBuffer.EnsureCapacity((int)idLength);
            appIdBuffer.Clear();
            if (GetApplicationUserModelId(process, ref idLength, appIdBuffer) == 0)
                id = appIdBuffer.ToString();
        }
        _processCache[pid] = new CachedProcessIdentity(creation, executable, id, AccessDenied: false);
        return (executable, id);
    }

    private static bool IsApplicationWindow(IntPtr hwnd) => IsWindowVisible(hwnd) &&
        (NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64() & NativeMethods.WS_EX_TOOLWINDOW) == 0 &&
        (NativeMethods.DwmGetWindowAttribute(hwnd, 14, out int cloaked, sizeof(int)) < 0 || cloaked == 0);

    private void CaptureFolders(HashSet<string> paths)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            IShellWindows? shellWindows = EnsureShellWindows();
            if (shellWindows is null) return;
            try
            {
                int count = shellWindows.Count;
                for (int i = 0; i < count; i++)
                {
                    object? item = null;
                    try
                    {
                        item = shellWindows.Item(i);
                        if (item is not IWebBrowserApp browser) continue;
                        IntPtr hwnd = new IntPtr(browser.HWND);
                        if (hwnd == IntPtr.Zero || !IsApplicationWindow(hwnd)) continue;
                        string? url = browser.LocationURL;
                        if (!string.IsNullOrEmpty(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile)
                            paths.Add(Path.GetFullPath(uri.LocalPath));
                    }
                    catch { /* Closed/inaccessible Explorer tabs remain unconfirmed. */ }
                    finally { ReleaseObject(item); }
                }
                return;
            }
            catch (COMException)
            {
                // Explorer restarted or RPC server disconnected; recreate IShellWindows once.
                Release(ref _shellWindows);
            }
            catch
            {
                return;
            }
        }
    }

    private IShellWindows? EnsureShellWindows()
    {
        if (_shellWindows is not null) return _shellWindows;
        try
        {
            Type? type = Type.GetTypeFromCLSID(ShellWindowsClsid);
            if (type is not null) _shellWindows = Activator.CreateInstance(type) as IShellWindows;
        }
        catch
        {
            Release(ref _shellWindows);
        }
        return _shellWindows;
    }

    private static void Release<T>(ref T? value) where T : class
    {
        ReleaseObject(value);
        value = null;
    }

    private static void ReleaseObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }

    private static readonly Guid ShellWindowsClsid = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");

    [ComImport]
    [Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellWindows
    {
        [DispId(0x60020000)]
        int Count { get; }

        [DispId(0)]
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object? Item([In, MarshalAs(UnmanagedType.Struct)] object index);
    }

    [ComImport]
    [Guid("0002DF05-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IWebBrowserApp
    {
        [DispId(0x000000D3)]
        string? LocationURL { get; }

        [DispId(unchecked((int)0xFFFFFDFD))]
        long HWND { get; }
    }

    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr hwnd, NativeMethods.EnumWindowsProc callback, IntPtr param);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetApplicationUserModelId(IntPtr process, ref uint length, StringBuilder? id);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}

internal static class ShellLinkTarget
{
    internal static bool TryRead(string shortcutPath, out string targetPath) =>
        TryRead(shortcutPath, out targetPath, out _) || !string.IsNullOrEmpty(targetPath);

    internal static bool TryRead(string shortcutPath, out string targetPath, out string arguments)
    {
        targetPath = string.Empty;
        arguments = string.Empty;
        NativeMethods.IShellLinkW? link = null;
        try
        {
            link = (NativeMethods.IShellLinkW)new NativeMethods.ShellLink();
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)link).Load(shortcutPath, 0);
            var value = new StringBuilder(32768);
            if (link.GetPath(value, value.Capacity, IntPtr.Zero, 0) < 0 || value.Length == 0) return false;
            targetPath = value.ToString();
            value.Clear();
            if (link.GetArguments(value, value.Capacity) < 0) return false;
            arguments = value.ToString();
            return true;
        }
        catch { return false; }
        finally { if (link is not null && Marshal.IsComObject(link)) Marshal.FinalReleaseComObject(link); }
    }
}
