using TuckPane.Core;
using TuckPane.Models;
using Microsoft.Win32;
using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace TuckPane.Services;

public sealed class StorageService
{
    private static readonly EnumerationOptions CatalogEnumeration = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };
    private static readonly EnumerationOptions ManifestEnumeration = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };
    private const long ExplorerPreferenceCacheTtlMs = 30_000;
    private static readonly object ExplorerPreferenceGate = new();
    private static long _explorerPreferenceExpiresAtMs;
    private static bool _explorerShowsExtensionsCached = true;
    private readonly string _itemsRoot;
    private readonly string? _ownedContainerPath;
    private readonly bool _exportEmptyDirectory;

    public StorageService(
        string? itemsRoot = null,
        bool createIfMissing = true,
        string? ownedContainerPath = null,
        bool exportEmptyDirectory = false)
    {
        _itemsRoot = Path.GetFullPath(itemsRoot ?? AppPaths.ItemsRoot).TrimEnd(Path.DirectorySeparatorChar);
        _ownedContainerPath = string.IsNullOrWhiteSpace(ownedContainerPath)
            ? null
            : Path.GetFullPath(ownedContainerPath).TrimEnd(Path.DirectorySeparatorChar);
        _exportEmptyDirectory = exportEmptyDirectory;
        if (createIfMissing) Directory.CreateDirectory(_itemsRoot);
    }

    public string ItemsRoot => _itemsRoot;
    public bool Exists => Directory.Exists(_itemsRoot);
    public bool IsEmpty => !Exists || !Directory.EnumerateFileSystemEntries(_itemsRoot).Any();

    public void EnsureCreated() => Directory.CreateDirectory(_itemsRoot);

    public Task<IReadOnlyList<TransferOutcome>> ImportBatchAsync(
        IReadOnlyList<string> sourcePaths,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken) =>
        TransferBatchAsync(sourcePaths, progress, move: true, cancellationToken);

    public Task<IReadOnlyList<TransferOutcome>> CopyBatchAsync(
        IReadOnlyList<string> sourcePaths,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken) =>
        TransferBatchAsync(sourcePaths, progress, move: false, cancellationToken);

    private Task<IReadOnlyList<TransferOutcome>> TransferBatchAsync(
        IReadOnlyList<string> sourcePaths, IProgress<TransferProgress>? progress, bool move,
        CancellationToken cancellationToken) => Task.Run<IReadOnlyList<TransferOutcome>>(async () =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_itemsRoot);
        DropValidationResult validation = DropValidator.ValidateBatch(sourcePaths, _itemsRoot, cancellationToken, out List<string> normalizedSources);
        if (!validation.IsValid) throw new InvalidOperationException(string.Join(Environment.NewLine, validation.Errors));

        var outcomes = new List<TransferOutcome>();
        foreach (string sourcePath in normalizedSources)
        {
            TransferOutcome outcome;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (DropValidator.IsExecutable(sourcePath))
                    outcome = await CreateExecutableShortcutAsync(sourcePath, cancellationToken).ConfigureAwait(false);
                else if (move)
                    outcome = await MoveOneAsync(sourcePath, progress, cancellationToken).ConfigureAwait(false);
                else
                    outcome = await CopyOneAsync(sourcePath, progress, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && outcomes.Count > 0)
            {
                outcome = new(sourcePath, null, TransferStatus.Cancelled, AppStrings.Get(move ? "MoveCancelled" : "CopyCancelled"));
            }
            catch (Exception ex) when (outcomes.Count > 0 && ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                outcome = new(sourcePath, null, TransferStatus.Failed, ex.Message);
            }

            outcomes.Add(outcome);
            if (outcome.Status is TransferStatus.Failed or TransferStatus.Cancelled) break;
        }
        return outcomes;
    }, cancellationToken);

    internal TransferOutcome AddFileShortcut(string sourcePath) => AddItemShortcut(sourcePath);

    internal TransferOutcome AddItemShortcut(string sourcePath)
    {
        string? staging = null;
        try
        {
            string source = Path.GetFullPath(sourcePath);
            bool directory = Directory.Exists(source);
            if (!directory && !File.Exists(source)) throw new FileNotFoundException(AppStrings.Get("AddItemSourceMissing"), source);
            if (directory) source = Path.TrimEndingDirectorySeparator(source);
            if (!Exists) throw new DirectoryNotFoundException(AppStrings.Get("MissingStorage"));
            bool existingLink = !directory && Path.GetExtension(source).Equals(".lnk", StringComparison.OrdinalIgnoreCase);
            staging = Path.Combine(_itemsRoot, $".glassfolder-staging-{Guid.NewGuid():N}.lnk");
            if (existingLink)
            {
                // Preserve arguments, icon locations and Shell namespace targets verbatim.
                File.Copy(source, staging, overwrite: false);
            }
            else
            {
                object instance = new NativeMethods.ShellLink();
                try
                {
                    var link = (NativeMethods.IShellLinkW)instance;
                    Marshal.ThrowExceptionForHR(link.SetPath(source));
                    Marshal.ThrowExceptionForHR(link.SetWorkingDirectory(directory ? source : Path.GetDirectoryName(source)!));
                    ((IPersistFile)instance).Save(staging, true);
                }
                finally { Marshal.FinalReleaseComObject(instance); }
            }
            string directoryName = Path.GetFileName(source);
            if (directory && directoryName.Length == 0) directoryName = source.TrimEnd('\\', '/').Replace(':', '_');
            string name = existingLink ? Path.GetFileName(source) : (directory ? directoryName : Path.GetFileNameWithoutExtension(source)) + ".lnk";
            string requested = Path.Combine(_itemsRoot, name);
            for (int attempt = 0; attempt < 32; attempt++)
            {
                string destination = GetUniquePath(requested);
                try
                {
                    File.Move(staging, destination, overwrite: false);
                    return new(source, destination, TransferStatus.ShortcutCreated, AppStrings.Get("ShortcutCreated"));
                }
                catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                {
                    // Another writer claimed the name; publish under a fresh name, never overwrite.
                }
            }
            throw new IOException(AppStrings.Get("AddItemNameConflict"));
        }
        catch (Exception ex)
        {
            AppLogger.Error($"添加项目快捷方式失败：{sourcePath}", ex);
            return new(sourcePath, null, TransferStatus.Failed, ex.Message);
        }
        finally
        {
            if (staging is not null)
            {
                try { if (File.Exists(staging)) File.Delete(staging); }
                catch (Exception ex) { AppLogger.Error("添加项目临时文件清理失败。", ex); }
            }
        }
    }

    internal string CreateUniqueFolder(string requestedName)
    {
        string name = ValidateNewFolderName(requestedName);
        Directory.CreateDirectory(_itemsRoot);
        string destination = GetUniquePath(Path.Combine(_itemsRoot, name), isDirectory: true);
        Directory.CreateDirectory(destination);
        return destination;
    }

    internal static string ValidateNewFolderName(string requestedName)
    {
        string name = requestedName.Trim();
        if (name.Length == 0) throw new InvalidOperationException(AppStrings.Get("FolderNameEmptyError"));
        if (name.Length > 120 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
            throw new InvalidOperationException(AppStrings.Get("FolderNameInvalidError"));
        string deviceName = name.Split('.')[0].ToUpperInvariant();
        if (deviceName is "CON" or "PRN" or "AUX" or "NUL" or
            "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
            "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
            throw new InvalidOperationException(AppStrings.Get("FolderNameReservedError"));
        return name;
    }

    public IReadOnlyList<WidgetItem> ReadItems() => ReadItems(ExplorerShowsExtensions);

    internal IReadOnlyList<WidgetItem> ReadItems(Func<bool> readExplorerExtensionPreference) =>
        Directory.Exists(_itemsRoot) ? EnumerateItems(readExplorerExtensionPreference) : [];

    internal IReadOnlyList<WidgetItem>? ReadCatalogItems()
    {
        try { return EnumerateItems(ExplorerShowsExtensions); }
        catch (DirectoryNotFoundException) { return null; }
    }

    private IReadOnlyList<WidgetItem> EnumerateItems(Func<bool> readExplorerExtensionPreference)
    {
        var items = new List<WidgetItem>();
        bool? showFileExtensions = null;
        var entries = new FileSystemEnumerable<(string Path, string Name, FileAttributes Attributes)>(_itemsRoot,
            static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.FileName.ToString(), entry.Attributes),
            CatalogEnumeration);
        foreach ((string path, string relativeName, FileAttributes attributes) in entries)
        {
            if (relativeName.StartsWith(".glassfolder-staging-", StringComparison.OrdinalIgnoreCase) ||
                PortableDocumentCatalogChanges.IsInternalTemporary(relativeName)) continue;
            // Keep the path check for reparse points. Ordinary entries already carry their type.
            WidgetItemKind kind = DropValidator.GetEnumeratedKind(relativeName, (attributes & FileAttributes.Directory) != 0);
            if ((attributes & FileAttributes.ReparsePoint) != 0 && !DropValidator.TryGetKind(path, out kind)) continue;
            bool showFullName = kind == WidgetItemKind.Folder ||
                (kind == WidgetItemKind.File && (showFileExtensions ??= readExplorerExtensionPreference()));
            string displayName = showFullName ? relativeName : Path.GetFileNameWithoutExtension(relativeName);
            items.Add(new WidgetItem(displayName, path, relativeName, kind));
        }
        return items;
    }

    public IReadOnlyList<string> ReadUnsupportedNames() => [];

    public Task<TransferOutcome> ExportToDesktopAsync(
        string windowName,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken) => Task.Run<TransferOutcome>(async () =>
    {
        if (!Directory.Exists(_itemsRoot)) return new(_itemsRoot, null, TransferStatus.Moved, AppStrings.Get("StorageMissingDeleted"));
        if (!_exportEmptyDirectory && !Directory.EnumerateFileSystemEntries(_itemsRoot).Any())
        {
            Directory.Delete(_itemsRoot);
            return PublishedMoveCompletion.Complete(_itemsRoot, _itemsRoot, () => { }, DeleteEmptyParent)
                with { DestinationPath = null, Message = AppStrings.Get("EmptyDeleted") };
        }

        string desktop = AppPaths.DesktopRoot;
        if (string.IsNullOrWhiteSpace(desktop)) return new(_itemsRoot, null, TransferStatus.Failed, AppStrings.Get("DesktopUnavailable"));
        Directory.CreateDirectory(desktop);
        string destination = GetUniquePath(Path.Combine(desktop, AppStrings.Format("ExportFolderFormat", SanitizeName(windowName))), isDirectory: true);

        try
        {
            if (SameVolume(_itemsRoot, destination))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(_itemsRoot, destination);
                return PublishedMoveCompletion.Complete(_itemsRoot, destination, () => { }, DeleteEmptyParent);
            }

            string staging = Path.Combine(desktop, $".glassfolder-staging-{Guid.NewGuid():N}");
            try
            {
                DirectoryManifest manifest = BuildManifest(_itemsRoot, cancellationToken);
                long copied = 0;
                await CopyDirectoryAsync(_itemsRoot, staging, bytes =>
                {
                    copied += bytes;
                    progress?.Report(new TransferProgress(windowName, copied, manifest.TotalBytes));
                }, cancellationToken).ConfigureAwait(false);
                VerifyEquivalent(_itemsRoot, staging, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(staging, destination);
                return PublishedMoveCompletion.Complete(_itemsRoot, destination, () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.Delete(_itemsRoot, recursive: true);
                }, DeleteEmptyParent);
            }
            catch
            {
                TryDelete(staging);
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            return new(_itemsRoot, null, TransferStatus.Cancelled, AppStrings.Get("ExportCancelled"));
        }
        catch (Exception ex)
        {
            AppLogger.Error($"导出收纳窗失败：{_itemsRoot}", ex);
            return new(_itemsRoot, null, TransferStatus.Failed, ex.Message);
        }
    }, cancellationToken);

    public async Task<TransferOutcome> MoveItemToDesktopAsync(
        string sourcePath,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        string source = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar);
        bool isDirectory = Directory.Exists(source);
        if (!isDirectory && !File.Exists(source))
            return new(source, null, TransferStatus.Failed, AppStrings.Get("ShellDragMissing"));
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop))
            return new(source, null, TransferStatus.Failed, AppStrings.Get("DesktopUnavailable"));
        return await Task.Run(
            () => MoveItemToDirectoryAsync(source, desktop, progress, cancellationToken),
            cancellationToken);
    }

    public async Task<TransferOutcome> CopyItemToDesktopAsync(
        string sourcePath,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrWhiteSpace(desktop))
            return new(sourcePath, null, TransferStatus.Failed, AppStrings.Get("DesktopUnavailable"));
        IReadOnlyList<TransferOutcome> outcomes = await new StorageService(desktop)
            .CopyBatchAsync([sourcePath], progress, cancellationToken);
        return outcomes[0];
    }

    internal static async Task<TransferOutcome> MoveItemToDirectoryAsync(
        string sourcePath,
        string destinationDirectory,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        string source = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar);
        bool isDirectory = Directory.Exists(source);
        if (!isDirectory && !File.Exists(source))
            return new(source, null, TransferStatus.Failed, AppStrings.Get("ShellDragMissing"));
        string destinationRoot = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destinationRoot);
        string requestedDestination = Path.Combine(destinationRoot, Path.GetFileName(source));
        for (int attempt = 0; attempt < 128; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destination = GetUniquePath(requestedDestination, isDirectory);
            TransferOutcome outcome = await MovePathAsync(
                source,
                destination,
                progress,
                cancellationToken);
            if (outcome.Status != TransferStatus.Failed ||
                (!File.Exists(destination) && !Directory.Exists(destination))) return outcome;
            AppLogger.Info($"目标名称被并发占用，重新编号：{destination}");
        }
        return new(source, null, TransferStatus.Failed, "目标目录冲突过于频繁，源项目已保留。");
    }

    private Task<TransferOutcome> CreateExecutableShortcutAsync(string sourcePath, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<TransferOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested) completion.SetCanceled(cancellationToken);
                else completion.SetResult(AddItemShortcut(sourcePath));
            }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "TuckPane executable shortcut" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private async Task<TransferOutcome> MoveOneAsync(
        string sourcePath,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        string source = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar);
        bool isDirectory = Directory.Exists(source);
        string destination = GetUniquePath(Path.Combine(_itemsRoot, Path.GetFileName(source)), isDirectory);
        return await MovePathAsync(source, destination, progress, cancellationToken);
    }

    private async Task<TransferOutcome> CopyOneAsync(
        string sourcePath,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        string source = Path.GetFullPath(sourcePath).TrimEnd(Path.DirectorySeparatorChar);
        bool isDirectory = Directory.Exists(source);
        string destination = GetUniquePath(Path.Combine(_itemsRoot, Path.GetFileName(source)), isDirectory);
        string staging = Path.Combine(_itemsRoot, $".glassfolder-staging-{Guid.NewGuid():N}");
        string itemName = Path.GetFileName(source);
        try
        {
            long totalBytes = isDirectory ? BuildManifest(source, cancellationToken).TotalBytes : new FileInfo(source).Length;
            long copiedBytes = 0;
            Action<long> report = bytes =>
            {
                copiedBytes += bytes;
                progress?.Report(new TransferProgress(itemName, copiedBytes, totalBytes));
            };
            if (isDirectory)
            {
                await CopyDirectoryAsync(source, staging, report, cancellationToken);
                VerifyEquivalent(source, staging, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Move(staging, destination);
            }
            else
            {
                await CopyFileAsync(source, staging, report, cancellationToken);
                if (new FileInfo(source).Length != new FileInfo(staging).Length) throw new IOException(AppStrings.Get("CopySizeMismatch"));
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(staging, destination);
            }
            return new(source, destination, TransferStatus.Copied, AppStrings.Get("Copied"));
        }
        catch (OperationCanceledException)
        {
            TryDelete(staging);
            return new(source, null, TransferStatus.Cancelled, AppStrings.Get("CopyCancelled"));
        }
        catch (Exception ex)
        {
            TryDelete(staging);
            AppLogger.Error($"复制导入失败：{source}", ex);
            return new(source, null, TransferStatus.Failed, ex.Message);
        }
    }

    private static async Task<TransferOutcome> MovePathAsync(
        string source,
        string destination,
        IProgress<TransferProgress>? progress,
        CancellationToken cancellationToken)
    {
        bool isDirectory = Directory.Exists(source);
        string itemName = Path.GetFileName(source);
        try
        {
            if (SameVolume(source, destination))
            {
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (isDirectory) Directory.Move(source, destination);
                    else File.Move(source, destination);
                    progress?.Report(new TransferProgress(itemName, 1, 1));
                    return new(source, destination, TransferStatus.Moved, AppStrings.Get("Moved"));
                }
                catch (IOException ex) when (IsSharingViolation(ex) &&
                                             (File.Exists(source) || Directory.Exists(source)) &&
                                             !File.Exists(destination) && !Directory.Exists(destination))
                {
                    AppLogger.Info($"源项目正被占用，改为验证复制后保留源项目：{source}");
                }
            }

            string destinationRoot = Path.GetDirectoryName(destination) ?? throw new IOException(AppStrings.Get("MoveToDesktopFailed"));
            Directory.CreateDirectory(destinationRoot);
            string staging = Path.Combine(destinationRoot, $".glassfolder-staging-{Guid.NewGuid():N}");
            try
            {
                long totalBytes = isDirectory ? BuildManifest(source, cancellationToken).TotalBytes : new FileInfo(source).Length;
                long copiedBytes = 0;
                if (isDirectory)
                {
                    await CopyDirectoryAsync(source, staging, bytes =>
                    {
                        copiedBytes += bytes;
                        progress?.Report(new TransferProgress(itemName, copiedBytes, totalBytes));
                    }, cancellationToken);
                    VerifyEquivalent(source, staging, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.Move(staging, destination);
                }
                else
                {
                    await CopyFileAsync(source, staging, bytes =>
                    {
                        copiedBytes += bytes;
                        progress?.Report(new TransferProgress(itemName, copiedBytes, totalBytes));
                    }, cancellationToken);
                    if (new FileInfo(source).Length != new FileInfo(staging).Length) throw new IOException(AppStrings.Get("CopySizeMismatch"));
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(staging, destination);
                }
            }
            catch (OperationCanceledException)
            {
                TryDelete(staging);
                return new(source, null, TransferStatus.Cancelled, AppStrings.Get("MoveSourceRetained"));
            }
            catch
            {
                TryDelete(staging);
                throw;
            }

            return PublishedMoveCompletion.Complete(source, destination, () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (isDirectory) Directory.Delete(source, recursive: true);
                else File.Delete(source);
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error($"移动失败：{source}", ex);
            return new(source, null, TransferStatus.Failed, ex.Message);
        }
    }

    internal static string GetUniquePath(string requestedPath) => GetUniquePath(requestedPath, isDirectory: false);

    internal static string GetUniquePath(string requestedPath, bool isDirectory)
    {
        if (!File.Exists(requestedPath) && !Directory.Exists(requestedPath)) return requestedPath;
        string directory = Path.GetDirectoryName(requestedPath)!;
        string extension = isDirectory ? string.Empty : Path.GetExtension(requestedPath);
        string name = isDirectory ? Path.GetFileName(requestedPath) : Path.GetFileNameWithoutExtension(requestedPath);
        for (int number = 2; ; number++)
        {
            string candidate = Path.Combine(directory, $"{name} {number}{extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
    }

    internal static void InvalidateExplorerPreferencesCache()
    {
        lock (ExplorerPreferenceGate) _explorerPreferenceExpiresAtMs = 0;
    }

    private static bool ExplorerShowsExtensions()
    {
        long now = Environment.TickCount64;
        lock (ExplorerPreferenceGate)
        {
            if (now < _explorerPreferenceExpiresAtMs) return _explorerShowsExtensionsCached;
        }
        bool value;
        try
        {
            using RegistryKey? advanced = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            object? hidden = advanced?.GetValue("HideFileExt");
            value = hidden is not int hideValue || hideValue == 0;
        }
        catch
        {
            value = true;
        }
        lock (ExplorerPreferenceGate)
        {
            _explorerShowsExtensionsCached = value;
            _explorerPreferenceExpiresAtMs = now + ExplorerPreferenceCacheTtlMs;
        }
        return value;
    }

    private void DeleteEmptyParent()
    {
        string? parent = Path.GetDirectoryName(_itemsRoot);
        if (parent is not null && _ownedContainerPath is not null &&
            parent.Equals(_ownedContainerPath, StringComparison.OrdinalIgnoreCase) &&
            Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
        {
            Directory.Delete(parent);
        }
    }

    private static string SanitizeName(string name)
    {
        string safe = string.Concat((string.IsNullOrWhiteSpace(name) ? AppStrings.DefaultOrganizerName : name.Trim())
            .Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        return safe.Length <= 80 ? safe : safe[..80];
    }

    private static bool SameVolume(string first, string second) =>
        string.Equals(Path.GetPathRoot(first), Path.GetPathRoot(second), StringComparison.OrdinalIgnoreCase);

    private static bool IsSharingViolation(IOException exception) =>
        (exception.HResult & 0xFFFF) is 32 or 33;

    private static async Task CopyDirectoryAsync(string source, string destination, Action<long> reportBytes, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException(AppStrings.Format("UnsupportedReparsePathFormat", directory));
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new IOException(AppStrings.Format("UnsupportedReparsePathFormat", file));
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await CopyFileAsync(file, target, reportBytes, cancellationToken);
        }
    }

    private static Task CopyFileAsync(string source, string destination, Action<long> reportBytes, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            const uint continueCopy = 0;
            const uint cancelCopy = 1;
            const uint failIfExists = 1;
            cancellationToken.ThrowIfCancellationRequested();
            // Keep the source stable and let Windows preserve its attributes and named streams.
            using var sourceGuard = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            long reported = 0;
            ExceptionDispatchInfo? reportingFailure = null;
            bool copied = CopyFileEx(ToExtendedCopyPath(source), ToExtendedCopyPath(destination), (_, _, _, streamBytes, streamNumber, _, _, _, _) =>
            {
                if (cancellationToken.IsCancellationRequested) return cancelCopy;
                // Progress totals count the primary file data, including for folder copies.
                if (streamNumber == 1 && streamBytes > reported)
                {
                    try { reportBytes(streamBytes - reported); }
                    catch (Exception ex)
                    {
                        reportingFailure = ExceptionDispatchInfo.Capture(ex);
                        return cancelCopy;
                    }
                    reported = streamBytes;
                }
                return cancellationToken.IsCancellationRequested ? cancelCopy : continueCopy;
            }, IntPtr.Zero, IntPtr.Zero, failIfExists);
            int error = Marshal.GetLastPInvokeError();
            reportingFailure?.Throw();
            cancellationToken.ThrowIfCancellationRequested();
            if (!copied)
            {
                var failure = new Win32Exception(error);
                throw new IOException(failure.Message, failure);
            }
        }, cancellationToken);

    private static string ToExtendedCopyPath(string path)
    {
        if (path.Length < 260 || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return path;
        // Preserve the long paths already accepted by the .NET path and staging operations.
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint CopyProgress(long totalBytes, long transferredBytes, long streamSize, long streamBytes,
        uint streamNumber, uint reason, IntPtr source, IntPtr destination, IntPtr data);

    [DllImport("kernel32.dll", EntryPoint = "CopyFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(string source, string destination, CopyProgress progress,
        IntPtr data, IntPtr cancel, uint flags);

    private static void VerifyEquivalent(string source, string destination, CancellationToken cancellationToken)
    {
        DirectoryManifest sourceManifest = BuildManifest(source, cancellationToken);
        DirectoryManifest destinationManifest = BuildManifest(destination, cancellationToken);
        if (sourceManifest.TotalBytes != destinationManifest.TotalBytes ||
            !sourceManifest.Entries.SequenceEqual(destinationManifest.Entries, StringComparer.OrdinalIgnoreCase))
        {
            throw new IOException(AppStrings.Get("CopyVerificationFailed"));
        }
    }

    private static DirectoryManifest BuildManifest(string root, CancellationToken cancellationToken = default)
    {
        var entries = new List<string>();
        long totalBytes = 0;
        var enumerable = new FileSystemEnumerable<(string FullPath, bool IsDirectory, FileAttributes Attributes, long Length)>(
            root,
            static (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory, entry.Attributes, entry.Length),
            ManifestEnumeration);
        foreach ((string fullPath, bool isDirectory, FileAttributes attributes, long length) in enumerable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException(AppStrings.Format("UnsupportedReparsePathFormat", fullPath));
            if (isDirectory)
            {
                entries.Add($"D|{Path.GetRelativePath(root, fullPath)}");
            }
            else
            {
                totalBytes += length;
                entries.Add($"F|{Path.GetRelativePath(root, fullPath)}|{length}");
            }
        }
        entries.Sort(StringComparer.OrdinalIgnoreCase);
        return new(entries, totalBytes);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                try { Directory.Delete(path, recursive: true); }
                catch (UnauthorizedAccessException)
                {
                    var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
                    foreach (string file in Directory.EnumerateFiles(path, "*", options)) ClearReadOnly(file);
                    Directory.Delete(path, recursive: true);
                }
            }
            else if (File.Exists(path))
            {
                ClearReadOnly(path);
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"无法清理临时路径：{path}", ex);
        }
    }

    private static void ClearReadOnly(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
    }

    private sealed record DirectoryManifest(IReadOnlyList<string> Entries, long TotalBytes);
}
