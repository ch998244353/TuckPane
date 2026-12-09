using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace TuckPane.Services;

public sealed class IconCacheService : IDisposable
{
    private const int JumboSize = 256;
    private const int FallbackSize = 32;
    private const int MaximumShortcutIconDepth = 4;
    private const string CacheVersion = "v8-resource-icon-bounds";
    private const int MaximumMemoryIcons = 256;
    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff", ".jfif", ".heic", ".heif", ".avif"
    };
    private static readonly object SnapshotGate = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<IconSnapshot?>>> PendingSnapshots =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly IconCacheDiskMaintenance DiskMaintenance = new(AppPaths.IconCacheRoot, SnapshotGate, PendingSnapshots.ContainsKey);
    private readonly OrderedDictionary<string, (string Identity, BitmapSource Image)> _memoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<BitmapSource?>> _inflightLoads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _latestBitmapLoads = new(StringComparer.OrdinalIgnoreCase);
    private long _bitmapLoadVersion;

    public void Dispose()
    {
        _memoryCache.Clear();
        _inflightLoads.Clear();
        _latestBitmapLoads.Clear();
    }

    internal static bool IsSupportedImageExtension(string extension) =>
        !string.IsNullOrEmpty(extension) && SupportedImageExtensions.Contains(extension);

    private static class ShellStaIconWorker
    {
        private const uint COINIT_APARTMENTTHREADED = 0x2;
        private const uint COINIT_DISABLE_OLE1DDE = 0x4;
        private static readonly BlockingCollection<Action> Queue = [];
        private static readonly object StartGate = new();
        private static bool _started;

        [DllImport("ole32.dll")]
        private static extern int CoInitializeEx(IntPtr reserved, uint concurrencyModel);

        [DllImport("ole32.dll")]
        private static extern void CoUninitialize();

        internal static Task<T> RunAsync<T>(Func<T> work)
        {
            EnsureStarted();
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Queue.Add(() =>
            {
                try { completion.TrySetResult(work()); }
                catch (Exception ex) { completion.TrySetException(ex); }
            });
            return completion.Task;
        }

        private static void EnsureStarted()
        {
            if (Volatile.Read(ref _started)) return;
            lock (StartGate)
            {
                if (_started) return;
                var worker = new Thread(RunLoop)
                {
                    IsBackground = true,
                    Name = "TuckPane.IconStaWorker"
                };
                worker.SetApartmentState(ApartmentState.STA);
                worker.Start();
                Volatile.Write(ref _started, true);
            }
        }

        private static void RunLoop()
        {
            int hr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
            bool initialized = hr is 0 or 1;
            try
            {
                foreach (Action action in Queue.GetConsumingEnumerable())
                {
                    action();
                }
            }
            finally
            {
                if (initialized) CoUninitialize();
            }
        }
    }

    internal static IntPtr CreateDragBitmap(string path, int size)
    {
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
        IntPtr icon = GetPreferredIcon(path, size, out _);

        try
        {
            byte[] pixels = DrawIconPixels(icon, size);
            UnpremultiplyAlpha(pixels);
            return CreateBitmap(pixels, size);
        }
        finally
        {
            _ = NativeMethods.DestroyIcon(icon);
        }
    }

    public Task<BitmapSource?> GetIconAsync(string path, bool refresh = false) =>
        GetIconCoreAsync(path, refresh, dockPresentation: false);

    internal Task<BitmapSource?> GetDockIconAsync(string path, bool refresh = false) =>
        GetIconCoreAsync(path, refresh, dockPresentation: true);

    private Task<BitmapSource?> GetIconCoreAsync(string path, bool refresh, bool dockPresentation)
    {
        string key = Path.GetFullPath(path);
        string memoryKey = dockPresentation ? $"dock-visible-v1|{key}" : key;
        if (!refresh && TryGetMemoryIcon(memoryKey, identity: null) is { } hotImage)
            return Task.FromResult<BitmapSource?>(hotImage);
        if (!refresh && _inflightLoads.TryGetValue(memoryKey, out Task<BitmapSource?>? inflight))
            return inflight;

        long version = ++_bitmapLoadVersion;
        _latestBitmapLoads[memoryKey] = version;
        Task<BitmapSource?> task = LoadIconBitmapAsync(key, memoryKey, dockPresentation, version);
        if (!task.IsCompleted)
            _inflightLoads[memoryKey] = task;
        return task;
    }

    private async Task<BitmapSource?> LoadIconBitmapAsync(string key, string memoryKey, bool dockPresentation, long version)
    {
        bool IsLatestLoad() => _latestBitmapLoads.TryGetValue(memoryKey, out long latest) && latest == version;
        try
        {
            string ext = Path.GetExtension(key);
            string identity = ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                              ext.Equals(".url", StringComparison.OrdinalIgnoreCase)
                ? await ShellStaIconWorker.RunAsync(() => BuildCacheIdentity(key))
                : await Task.Run(() => BuildCacheIdentity(key));
            if (dockPresentation) identity = $"dock-visible-v1|{identity}";
            if (TryGetMemoryIcon(memoryKey, identity) is { } currentImage) return currentImage;
            if (IsLatestLoad()) _memoryCache.Remove(memoryKey);

            string cachePath = Path.Combine(AppPaths.IconCacheRoot, $"{Hash(identity)}.png");
            IconSnapshot? snapshot = await Task.Run(() => LoadIconSnapshotAsync(key, cachePath, dockPresentation));
            if (snapshot is null) return null;
            if (TryGetMemoryIcon(memoryKey, identity) is { } sharedImage) return sharedImage;

            var image = new WriteableBitmap(snapshot.Width, snapshot.Height);
            using (Stream pixels = image.PixelBuffer.AsStream())
                pixels.Write(snapshot.Pixels);
            image.Invalidate();

            // A fallback stays retryable, and an older request cannot replace a refreshed image.
            if (!snapshot.IsTypeIcon && IsLatestLoad())
            {
                _memoryCache.Remove(memoryKey);
                if (_memoryCache.Count == MaximumMemoryIcons) _memoryCache.RemoveAt(0);
                _memoryCache.Add(memoryKey, (identity, image));
            }
            return image;
        }
        finally
        {
            if (IsLatestLoad())
            {
                _latestBitmapLoads.Remove(memoryKey);
                _inflightLoads.Remove(memoryKey);
            }
        }
    }

    private BitmapSource? TryGetMemoryIcon(string key, string? identity)
    {
        if (!_memoryCache.TryGetValue(key, out var cached) ||
            (identity is not null && !string.Equals(cached.Identity, identity, StringComparison.Ordinal))) return null;

        _memoryCache.Remove(key);
        _memoryCache.Add(key, cached);
        return cached.Image;
    }

    internal static string BuildCacheIdentity(string path)
    {
        string fullPath = Path.GetFullPath(path);
        return BuildCacheIdentity(fullPath, visited: null);
    }

    private static string BuildCacheIdentity(string fullPath, HashSet<string>? visited)
    {
        try
        {
            var file = new FileInfo(fullPath);
            if (file.Exists)
            {
                string identity = $"{fullPath}|file|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
                string extension = file.Extension;
                if (!extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                    !extension.Equals(".url", StringComparison.OrdinalIgnoreCase)) return identity;

                visited ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!visited.Add(fullPath)) return identity;
                if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                    TryReadShellLinkIconLocation(fullPath, out string iconPath, out int iconIndex))
                {
                    iconPath = NormalizeShortcutResourcePath(fullPath, iconPath);
                    identity += $"|icon-index|{iconIndex}|target|{BuildCacheIdentity(iconPath, visited)}";
                }
                else if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                         TryReadShellLinkTarget(fullPath, out string targetPath))
                {
                    targetPath = NormalizeShortcutResourcePath(fullPath, targetPath);
                    identity += $"|target-path|{BuildCacheIdentity(targetPath, visited)}";
                }
                else if (extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
                {
                    string iconPathValue = ReadInternetShortcutValue(fullPath, "IconFile");
                    if (!string.IsNullOrWhiteSpace(iconPathValue))
                    {
                        iconPathValue = NormalizeShortcutResourcePath(fullPath, iconPathValue.Trim().Trim('"'));
                        int urlIconIndex = int.TryParse(
                            ReadInternetShortcutValue(fullPath, "IconIndex"),
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out int parsedIndex) ? parsedIndex : 0;
                        identity += $"|icon-index|{urlIconIndex}|target|{BuildCacheIdentity(iconPathValue, visited)}";
                    }
                }
                return identity;
            }
            var directory = new DirectoryInfo(fullPath);
            if (directory.Exists)
                return $"{fullPath}|directory|0|{directory.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{fullPath}|unavailable|0|0";
        }
        return $"{fullPath}|missing|0|0";
    }

    private static string NormalizeShortcutResourcePath(string shortcutPath, string resourcePath)
    {
        string normalized = Environment.ExpandEnvironmentVariables(resourcePath.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(normalized))
            normalized = Path.Combine(Path.GetDirectoryName(shortcutPath)!, normalized);
        return Path.GetFullPath(normalized);
    }

    internal static async Task<IconSnapshot?> LoadIconSnapshotAsync(string path, string cachePath, bool dockPresentation)
    {
        // The cache file hashes source metadata and presentation, so only concurrent
        // requests for the same snapshot share the read, extraction and publication.
        Lazy<Task<IconSnapshot?>> work;
        lock (SnapshotGate)
            work = PendingSnapshots.GetOrAdd(cachePath,
                static (cache, request) => new Lazy<Task<IconSnapshot?>>(() =>
                    ReadOrCreateSnapshotAsync(request.Path, cache, request.Dock)), (Path: path, Dock: dockPresentation));
        try { return await work.Value.ConfigureAwait(false); }
        finally { PendingSnapshots.TryRemove(KeyValuePair.Create(cachePath, work)); }
    }

    private static async Task<IconSnapshot?> ReadOrCreateSnapshotAsync(string path, string cachePath, bool dockPresentation)
    {
        if (File.Exists(cachePath))
        {
            try
            {
                byte[] encoded = await File.ReadAllBytesAsync(cachePath);
                // Keep the WinRT decoder off the file so it cannot leave the PNG mapped after the read.
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync(encoded.AsBuffer());
                stream.Seek(0);
                BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
                using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                IconSnapshot cached = CopyIconPixels(bitmap);
                if (cached.HasVisiblePixels())
                {
                    DiskMaintenance.NoteRead(cachePath);
                    return cached;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error($"图标缓存读取失败：{cachePath}", ex);
            }
        }

        return await RefreshAsync(path, cachePath, dockPresentation);
    }

    private static async Task<IconSnapshot?> RefreshAsync(string path, string cachePath, bool dockPresentation)
    {
        IconSnapshot? snapshot = await TryExtractImageThumbnailAsync(path).ConfigureAwait(false);
        if (snapshot?.HasVisiblePixels() != true)
        {
            try
            {
                snapshot = await ShellStaIconWorker.RunAsync(() => ExtractShellIconPixels(path)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLogger.Error($"Shell 图标提取失败：{path}", ex);
            }

            if (snapshot?.HasVisiblePixels() != true)
                return await ShellStaIconWorker.RunAsync(() => TryExtractTypeIconPixels(path, dockPresentation)).ConfigureAwait(false);
            if (dockPresentation) snapshot = NormalizeDockIcon(snapshot);
        }

        try
        {
            await WriteIconCacheAsync(cachePath, snapshot).ConfigureAwait(false);
            DiskMaintenance.NoteWrite(cachePath);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"图标缓存写入失败：{cachePath}", ex);
        }
        return snapshot;
    }

    private static async Task WriteIconCacheAsync(string cachePath, IconSnapshot snapshot)
    {
        string directory = Path.GetDirectoryName(cachePath)!;
        Directory.CreateDirectory(directory);
        string temporaryPath = Path.Combine(directory, $"{Path.GetFileNameWithoutExtension(cachePath)}.{Guid.NewGuid():N}.tmp");
        var temporary = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 4096, FileOptions.Asynchronous);
        try
        {
            using (temporary)
            using (IRandomAccessStream output = temporary.AsRandomAccessStream())
            {
                using SoftwareBitmap bitmap = SoftwareBitmap.CreateCopyFromBuffer(
                    snapshot.Pixels.AsBuffer(),
                    BitmapPixelFormat.Bgra8,
                    snapshot.Width,
                    snapshot.Height,
                    BitmapAlphaMode.Premultiplied);
                BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                encoder.SetSoftwareBitmap(bitmap);
                await encoder.FlushAsync();
            }
            File.Move(temporaryPath, cachePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    private static async Task<IconSnapshot?> TryExtractImageThumbnailAsync(string path)
    {
        string extension = Path.GetExtension(path);
        if (!IsSupportedImageExtension(extension) || !File.Exists(path)) return null;
        try
        {
            await using var fileStream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using IRandomAccessStream randomAccess = fileStream.AsRandomAccessStream();
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(randomAccess);
            uint pixelWidth = decoder.OrientedPixelWidth;
            uint pixelHeight = decoder.OrientedPixelHeight;
            if (pixelWidth == 0 || pixelHeight == 0) return null;

            uint targetWidth = pixelWidth;
            uint targetHeight = pixelHeight;
            uint longest = Math.Max(pixelWidth, pixelHeight);
            if (longest > JumboSize)
            {
                double scale = (double)JumboSize / longest;
                targetWidth = Math.Max(1u, (uint)Math.Round(pixelWidth * scale));
                targetHeight = Math.Max(1u, (uint)Math.Round(pixelHeight * scale));
            }
            var transform = new BitmapTransform
            {
                ScaledWidth = targetWidth,
                ScaledHeight = targetHeight,
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            using SoftwareBitmap bitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            return CopyIconPixels(bitmap);
        }
        catch (Exception ex)
        {
            AppLogger.Error($"图片缩略图提取失败，已回退 Shell 图标：{path}", ex);
            return null;
        }
    }

    private static IconSnapshot CopyIconPixels(SoftwareBitmap bitmap)
    {
        uint byteCount = checked((uint)(bitmap.PixelWidth * bitmap.PixelHeight * 4));
        var buffer = new Windows.Storage.Streams.Buffer(byteCount);
        bitmap.CopyToBuffer(buffer);
        return new IconSnapshot(buffer.ToArray(), bitmap.PixelWidth, bitmap.PixelHeight);
    }

    internal static IconSnapshot ExtractShellIconPixels(string path)
    {
        string extension = Path.GetExtension(path);
        if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".url", StringComparison.OrdinalIgnoreCase) ||
            IsIconResourceExtension(extension))
        {
            IntPtr icon = GetPreferredIcon(path, JumboSize, out int sourceSize);
            try
            {
                return new(DrawIconPixels(icon, sourceSize), sourceSize, sourceSize);
            }
            finally
            {
                _ = NativeMethods.DestroyIcon(icon);
            }
        }
        if (TryExtractShellItemImage(path, JumboSize, out IconSnapshot shellItemImage))
        {
            return shellItemImage;
        }

        IntPtr fallbackIcon = GetPreferredIcon(path, JumboSize, out int fallbackSourceSize);
        try
        {
            return new(DrawIconPixels(fallbackIcon, fallbackSourceSize), fallbackSourceSize, fallbackSourceSize);
        }
        finally
        {
            _ = NativeMethods.DestroyIcon(fallbackIcon);
        }
    }

    private static IntPtr GetPreferredIcon(string path, int requestedSize, out int sourceSize)
    {
        if (TryGetShortcutIcon(path, requestedSize, out IntPtr shortcutIcon))
        {
            sourceSize = requestedSize;
            return shortcutIcon;
        }
        if (TryGetResourceIcon(path, requestedSize, out IntPtr resourceIcon))
        {
            sourceSize = requestedSize;
            return resourceIcon;
        }
        if (TryGetJumboIcon(path, out IntPtr jumboIcon))
        {
            sourceSize = JumboSize;
            return jumboIcon;
        }
        sourceSize = FallbackSize;
        return GetFallbackIcon(path);
    }

    private static bool IsIconResourceExtension(string extension) =>
        extension.Equals(".ico", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".scr", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".cpl", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".ocx", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".sys", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetResourceIcon(string path, int size, out IntPtr icon)
    {
        icon = IntPtr.Zero;
        if (!IsIconResourceExtension(Path.GetExtension(path)) || !File.Exists(path)) return false;
        try
        {
            int result = NativeMethods.SHDefExtractIcon(path, 0, 0, out icon, out IntPtr smallIcon, (uint)size);
            if (smallIcon != IntPtr.Zero) _ = NativeMethods.DestroyIcon(smallIcon);
            if (result == 0 && icon != IntPtr.Zero) return true;
            if (icon != IntPtr.Zero) _ = NativeMethods.DestroyIcon(icon);
        }
        catch
        {
            // Fall through to the Shell image list/fallback path.
        }
        icon = IntPtr.Zero;
        return false;
    }

    private static string ReadInternetShortcutValue(string path, string key)
    {
        var value = new StringBuilder(32768);
        _ = NativeMethods.GetPrivateProfileString("InternetShortcut", key, string.Empty, value, (uint)value.Capacity, path);
        return value.ToString();
    }

    private static bool TryGetShortcutIcon(string path, int size, out IntPtr icon)
    {
        icon = IntPtr.Zero;
        string extension = Path.GetExtension(path);
        if ((!extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
             !extension.Equals(".url", StringComparison.OrdinalIgnoreCase)) ||
            !File.Exists(path)) return false;
        return TryGetShortcutIcon(path, size, new HashSet<string>(StringComparer.OrdinalIgnoreCase), out icon);
    }

    private static bool TryGetShortcutIcon(
        string path,
        int size,
        HashSet<string> visited,
        out IntPtr icon)
    {
        icon = IntPtr.Zero;
        string current = Path.GetFullPath(path);
        if (!visited.Add(current) || visited.Count > MaximumShortcutIconDepth) return false;
        try
        {
            string extension = Path.GetExtension(current);
            string iconPath;
            int iconIndex;
            if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryReadShellLinkIconLocation(current, out iconPath, out iconIndex))
                {
                    if (!TryReadShellLinkTarget(current, out iconPath)) return false;
                    iconIndex = 0;
                }
            }
            else if (extension.Equals(".url", StringComparison.OrdinalIgnoreCase))
            {
                iconPath = ReadInternetShortcutValue(current, "IconFile");
                if (string.IsNullOrWhiteSpace(iconPath)) return false;
                iconIndex = int.TryParse(
                    ReadInternetShortcutValue(current, "IconIndex"),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int parsedIndex) ? parsedIndex : 0;
            }
            else return false;

            iconPath = NormalizeShortcutResourcePath(current, iconPath);
            if (iconPath.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(iconPath)) return false;
            string targetExtension = Path.GetExtension(iconPath);
            if (targetExtension.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                targetExtension.Equals(".url", StringComparison.OrdinalIgnoreCase))
                return TryGetShortcutIcon(iconPath, size, visited, out icon);

            int result = NativeMethods.SHDefExtractIcon(
                iconPath, iconIndex, 0, out icon, out IntPtr smallIcon, (uint)size);
            if (smallIcon != IntPtr.Zero) _ = NativeMethods.DestroyIcon(smallIcon);
            if (result == 0 && icon != IntPtr.Zero) return true;
            if (icon != IntPtr.Zero) _ = NativeMethods.DestroyIcon(icon);
        }
        catch
        {
            // Fall through to the normal Shell icon fallback.
        }
        icon = IntPtr.Zero;
        return false;
    }

    private static bool TryReadShellLinkIconLocation(string shortcutPath, out string iconPath, out int iconIndex)
    {
        iconPath = string.Empty;
        iconIndex = 0;
        NativeMethods.IShellLinkW? shellLink = null;
        try
        {
            shellLink = (NativeMethods.IShellLinkW)new NativeMethods.ShellLink();
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)shellLink).Load(shortcutPath, 0);
            var value = new StringBuilder(32768);
            if (shellLink.GetIconLocation(value, value.Capacity, out iconIndex) < 0 || value.Length == 0) return false;
            iconPath = value.ToString();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (shellLink is not null && Marshal.IsComObject(shellLink)) _ = Marshal.FinalReleaseComObject(shellLink);
        }
    }

    private static bool TryReadShellLinkTarget(string shortcutPath, out string targetPath) =>
        ShellLinkTarget.TryRead(shortcutPath, out targetPath);

    private static bool TryExtractShellItemImage(string path, int size, out IconSnapshot snapshot)
    {
        snapshot = null!;
        if (!File.Exists(path) && !Directory.Exists(path)) return false;

        NativeMethods.IShellItemImageFactory? imageFactory = null;
        IntPtr bitmap = IntPtr.Zero;
        try
        {
            Guid interfaceId = typeof(NativeMethods.IShellItemImageFactory).GUID;
            if (NativeMethods.SHCreateItemFromParsingName(path, IntPtr.Zero, ref interfaceId, out imageFactory) < 0)
                return false;
            if (imageFactory.GetImage(
                    new NativeMethods.SIZE { Width = size, Height = size },
                    NativeMethods.SIIGBF_ICONONLY,
                    out bitmap) < 0 || bitmap == IntPtr.Zero)
            {
                return false;
            }
            if (NativeMethods.GetObject(bitmap, Marshal.SizeOf<NativeMethods.BITMAP>(), out NativeMethods.BITMAP details) == 0 ||
                details.Width <= 0 || details.Height == 0)
            {
                return false;
            }

            int width = details.Width;
            int height = Math.Abs(details.Height);
            byte[] pixels = new byte[checked(width * height * 4)];
            var bitmapInfo = new NativeMethods.BITMAPINFO
            {
                Header = new NativeMethods.BITMAPINFOHEADER
                {
                    Size = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                    Width = width,
                    Height = -height,
                    Planes = 1,
                    BitCount = 32,
                    Compression = NativeMethods.BI_RGB,
                    SizeImage = (uint)pixels.Length
                }
            };
            IntPtr dc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
            try
            {
                if (dc == IntPtr.Zero || NativeMethods.GetDIBits(
                        dc,
                        bitmap,
                        0,
                        (uint)height,
                        pixels,
                        ref bitmapInfo,
                        NativeMethods.DIB_RGB_COLORS) == 0)
                {
                    return false;
                }
            }
            finally
            {
                if (dc != IntPtr.Zero) _ = NativeMethods.DeleteDC(dc);
            }

            RepairMissingAlpha(pixels);
            snapshot = new IconSnapshot(pixels, width, height);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (bitmap != IntPtr.Zero) _ = NativeMethods.DeleteObject(bitmap);
            if (imageFactory is not null && Marshal.IsComObject(imageFactory)) _ = Marshal.FinalReleaseComObject(imageFactory);
        }
    }

    private static bool TryGetJumboIcon(string path, out IntPtr icon)
    {
        icon = IntPtr.Zero;
        var shellInfo = new NativeMethods.SHFILEINFO { DisplayName = string.Empty, TypeName = string.Empty };
        UIntPtr result = NativeMethods.SHGetFileInfo(
            path,
            0,
            ref shellInfo,
            (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>(),
            NativeMethods.SHGFI_SYSICONINDEX);
        if (result == UIntPtr.Zero) return false;

        if (shellInfo.Icon != IntPtr.Zero) _ = NativeMethods.DestroyIcon(shellInfo.Icon);

        Guid interfaceId = typeof(NativeMethods.IImageList).GUID;
        int hr = NativeMethods.SHGetImageList(NativeMethods.SHIL_JUMBO, ref interfaceId, out NativeMethods.IImageList imageList);
        if (hr < 0) return false;
        try
        {
            int imageIndex = shellInfo.IconIndex & 0x00FFFFFF;
            return imageList.GetIcon(imageIndex, NativeMethods.ILD_TRANSPARENT, out icon) >= 0 && icon != IntPtr.Zero;
        }
        finally
        {
            if (Marshal.IsComObject(imageList)) _ = Marshal.FinalReleaseComObject(imageList);
        }
    }

    private static IconSnapshot? TryExtractTypeIconPixels(string path, bool dockPresentation)
    {
        bool isDirectory = Directory.Exists(path);
        string extension = Path.GetExtension(path);
        string lookup = isDirectory ? "folder" : string.IsNullOrEmpty(extension) ? "file" : extension;
        uint attributes = isDirectory ? NativeMethods.FILE_ATTRIBUTE_DIRECTORY : NativeMethods.FILE_ATTRIBUTE_NORMAL;
        try
        {
            IntPtr icon = GetFallbackIcon(lookup, attributes, NativeMethods.SHGFI_USEFILEATTRIBUTES);
            try
            {
                var snapshot = new IconSnapshot(DrawIconPixels(icon, FallbackSize), FallbackSize, FallbackSize);
                if (!snapshot.HasVisiblePixels()) return null;
                if (dockPresentation) snapshot = NormalizeDockIcon(snapshot);
                return snapshot with { IsTypeIcon = true };
            }
            finally
            {
                _ = NativeMethods.DestroyIcon(icon);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Windows 类型图标提取失败：{path}", ex);
            return null;
        }
    }

    private static IntPtr GetFallbackIcon(string path, uint attributes = 0, uint flags = 0)
    {
        var shellInfo = new NativeMethods.SHFILEINFO { DisplayName = string.Empty, TypeName = string.Empty };
        UIntPtr result = NativeMethods.SHGetFileInfo(
            path,
            attributes,
            ref shellInfo,
            (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>(),
            NativeMethods.SHGFI_ICON | NativeMethods.SHGFI_LARGEICON | flags);
        if (result == UIntPtr.Zero || shellInfo.Icon == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Windows Shell 未返回图标：{path}");
        }
        return shellInfo.Icon;
    }

    private static byte[] DrawIconPixels(IntPtr icon, int size)
    {
        var bitmapInfo = new NativeMethods.BITMAPINFO
        {
            Header = new NativeMethods.BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                Width = size,
                Height = -size,
                Planes = 1,
                BitCount = 32,
                Compression = NativeMethods.BI_RGB,
                SizeImage = (uint)(size * size * 4)
            }
        };
        IntPtr dc = NativeMethods.CreateCompatibleDC(IntPtr.Zero);
        IntPtr bitmap = NativeMethods.CreateDIBSection(dc, ref bitmapInfo, NativeMethods.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
        IntPtr previous = IntPtr.Zero;
        try
        {
            if (dc == IntPtr.Zero || bitmap == IntPtr.Zero || bits == IntPtr.Zero)
            {
                throw new InvalidOperationException("无法创建图标缓冲区。");
            }
            previous = NativeMethods.SelectObject(dc, bitmap);
            byte[] pixels = new byte[size * size * 4];
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            if (!NativeMethods.DrawIconEx(dc, 0, 0, icon, size, size, 0, IntPtr.Zero, NativeMethods.DI_NORMAL))
            {
                throw new InvalidOperationException("无法绘制 Shell 图标。");
            }
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            RepairMissingAlpha(pixels);
            return pixels;
        }
        finally
        {
            if (previous != IntPtr.Zero && dc != IntPtr.Zero) _ = NativeMethods.SelectObject(dc, previous);
            if (bitmap != IntPtr.Zero) _ = NativeMethods.DeleteObject(bitmap);
            if (dc != IntPtr.Zero) _ = NativeMethods.DeleteDC(dc);
        }
    }

    private static void RepairMissingAlpha(byte[] pixels)
    {
        bool hasAlpha = false;
        for (int index = 3; index < pixels.Length; index += 4)
        {
            if (pixels[index] != 0)
            {
                hasAlpha = true;
                break;
            }
        }
        if (hasAlpha) return;
        for (int index = 0; index < pixels.Length; index += 4)
        {
            if (pixels[index] != 0 || pixels[index + 1] != 0 || pixels[index + 2] != 0) pixels[index + 3] = 255;
        }
    }

    private static void UnpremultiplyAlpha(byte[] pixels)
    {
        for (int index = 0; index < pixels.Length; index += 4)
        {
            int alpha = pixels[index + 3];
            if (alpha is 0 or 255) continue;
            pixels[index] = (byte)Math.Min(255, pixels[index] * 255 / alpha);
            pixels[index + 1] = (byte)Math.Min(255, pixels[index + 1] * 255 / alpha);
            pixels[index + 2] = (byte)Math.Min(255, pixels[index + 2] * 255 / alpha);
        }
    }

    private static IntPtr CreateBitmap(byte[] pixels, int size)
    {
        var bitmapInfo = new NativeMethods.BITMAPINFO
        {
            Header = new NativeMethods.BITMAPINFOHEADER
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>(),
                Width = size,
                Height = -size,
                Planes = 1,
                BitCount = 32,
                Compression = NativeMethods.BI_RGB,
                SizeImage = (uint)pixels.Length
            }
        };
        IntPtr bitmap = NativeMethods.CreateDIBSection(IntPtr.Zero, ref bitmapInfo, NativeMethods.DIB_RGB_COLORS, out IntPtr bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (bitmap != IntPtr.Zero) _ = NativeMethods.DeleteObject(bitmap);
            throw new InvalidOperationException("无法创建Shell拖动图像。");
        }
        Marshal.Copy(pixels, 0, bits, pixels.Length);
        return bitmap;
    }

    internal static IconSnapshot NormalizeDockIcon(IconSnapshot snapshot)
    {
        if (!TryGetVisiblePixelBounds(snapshot, out IconVisibleBounds bounds) ||
            bounds.Width == snapshot.Width && bounds.Height == snapshot.Height) return snapshot;
        byte[] pixels = new byte[checked(bounds.Width * bounds.Height * 4)];
        for (int y = 0; y < bounds.Height; y++)
            System.Buffer.BlockCopy(snapshot.Pixels, ((bounds.Top + y) * snapshot.Width + bounds.Left) * 4,
                pixels, y * bounds.Width * 4, bounds.Width * 4);
        // Keep the actual aspect ratio. Image.Stretch=Uniform fits its longest edge to the Dock slot.
        return new(pixels, bounds.Width, bounds.Height);
    }

    internal static bool TryGetVisiblePixelBounds(
        IconSnapshot snapshot,
        out IconVisibleBounds bounds,
        byte alphaThreshold = 16)
    {
        int left = snapshot.Width;
        int top = snapshot.Height;
        int right = -1;
        int bottom = -1;
        for (int y = 0; y < snapshot.Height; y++)
        {
            for (int x = 0; x < snapshot.Width; x++)
            {
                int alphaIndex = (y * snapshot.Width + x) * 4 + 3;
                if (snapshot.Pixels[alphaIndex] < alphaThreshold) continue;
                left = Math.Min(left, x);
                top = Math.Min(top, y);
                right = Math.Max(right, x);
                bottom = Math.Max(bottom, y);
            }
        }
        if (right < left || bottom < top)
        {
            bounds = default;
            return false;
        }
        bounds = new(left, top, right + 1, bottom + 1);
        return true;
    }

    private static string Hash(string path)
    {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{CacheVersion}|{path.ToUpperInvariant()}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    internal readonly record struct IconVisibleBounds(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
    }

    internal sealed record IconSnapshot(byte[] Pixels, int Width, int Height)
    {
        internal int Size => Width;
        internal bool IsTypeIcon { get; init; }

        internal bool HasVisiblePixels()
        {
            for (int index = 3; index < Pixels.Length; index += 4)
                if (Pixels[index] >= 16) return true;
            return false;
        }
    }
}
