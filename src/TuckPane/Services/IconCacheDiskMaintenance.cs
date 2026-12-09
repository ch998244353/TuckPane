namespace TuckPane.Services;

internal sealed class IconCacheDiskMaintenance(string root, object snapshotGate, Func<string, bool> snapshotInUse)
{
    private const int MaximumFiles = 4096;
    private const int TargetFiles = 3584;
    private const long MaximumBytes = 192L * 1024 * 1024;
    private const long TargetBytes = 160L * 1024 * 1024;
    private const int WritesPerPass = 64;
    private const int RecentKeyCount = 1024;
    private static readonly TimeSpan StaleTemporaryAge = TimeSpan.FromDays(1);
    private readonly string _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    private readonly OrderedDictionary<string, byte> _recent = new(StringComparer.OrdinalIgnoreCase);
    private bool _started, _running;
    private int _newWrites;

    internal void NoteRead(string path)
    {
        if (!OwnsPath(path)) return;
        lock (snapshotGate) Remember(path);
    }

    internal void NoteWrite(string path)
    {
        if (!OwnsPath(path)) return;
        lock (snapshotGate)
        {
            Remember(path);
            ++_newWrites;
            if (_running || (_started && _newWrites < WritesPerPass)) return;
            _started = _running = true;
            _newWrites = 0;
            _ = Task.Run(Run);
        }
    }

    private bool OwnsPath(string path) => string.Equals(Path.GetDirectoryName(path), _root, StringComparison.OrdinalIgnoreCase) &&
        IsPngName(Path.GetFileName(path));

    private void Remember(string path)
    {
        _recent.Remove(path);
        if (_recent.Count == RecentKeyCount) _recent.RemoveAt(0);
        _recent.Add(path, 0);
    }

    private void Run()
    {
        while (true)
        {
            try { Trim(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.Error("Icon disk cache maintenance failed", ex);
            }
            lock (snapshotGate)
            {
                if (_newWrites < WritesPerPass)
                {
                    _running = false;
                    return;
                }
                _newWrites = 0;
            }
        }
    }

    private void Trim()
    {
        var directory = new DirectoryInfo(_root);
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0) return;
        var pngs = new List<FileInfo>();
        DateTime staleBefore = DateTime.UtcNow - StaleTemporaryAge;
        long bytes = 0;
        foreach (FileInfo file in directory.EnumerateFiles())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (IsPngName(file.Name))
            {
                pngs.Add(file);
                bytes += file.Length;
            }
            else if (IsTemporaryName(file.Name) && file.LastWriteTimeUtc < staleBefore)
            {
                string destination = Path.Combine(_root, string.Concat(file.Name.AsSpan(0, 64), ".png"));
                lock (snapshotGate)
                {
                    if (!snapshotInUse(destination)) _ = TryDelete(file);
                }
            }
        }
        int count = pngs.Count;
        if (count > MaximumFiles || bytes > MaximumBytes)
        {
            pngs.Sort(static (left, right) => left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));
            foreach (FileInfo file in pngs)
            {
                if (count <= TargetFiles && bytes <= TargetBytes) break;
                long length = file.Length;
                lock (snapshotGate)
                {
                    if (_recent.ContainsKey(file.FullName) || snapshotInUse(file.FullName) || !TryDelete(file)) continue;
                }
                --count;
                bytes -= length;
            }
        }
    }

    private static bool TryDelete(FileInfo file)
    {
        try { file.Delete(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsPngName(ReadOnlySpan<char> name) => name.Length == 68 &&
        name.EndsWith(".png", StringComparison.Ordinal) && IsHash(name[..64]);

    private static bool IsTemporaryName(ReadOnlySpan<char> name) => name.Length == 101 && name[64] == '.' &&
        name.EndsWith(".tmp", StringComparison.Ordinal) && IsHash(name[..64]) && Guid.TryParseExact(name[65..97], "N", out _);

    private static bool IsHash(ReadOnlySpan<char> value) => value.IndexOfAnyExcept("0123456789abcdef") < 0;
}
