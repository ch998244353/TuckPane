namespace TuckPane.Services;

using TuckPane.Models;

public static class AppPaths
{
    private const string ProductDirectoryName = "TuckPane";
    private const string LegacyProductDirectoryName = "GlassFolder";
    private static readonly string? TestRoot = Environment.GetEnvironmentVariable("TUCKPANE_TEST_ROOT");
    private static readonly (string UserRoot, string LocalRoot) SelectedRoots = SelectRoots();
    private static int _noteStagingCleanupStarted;

    public static string UserRoot { get; } = SelectedRoots.UserRoot;
    public static string ItemsRoot { get; } = Path.Combine(UserRoot, "Items");
    public static string WindowsRoot { get; } = Path.Combine(UserRoot, "Windows");
    public static string LocalRoot { get; } = SelectedRoots.LocalRoot;
    public static string IconCacheRoot { get; } = Path.Combine(LocalRoot, "icon-cache");
    public static string NotesRoot { get; } = Path.Combine(LocalRoot, "notes");
    public static string NoteStagingRoot { get; } = Path.Combine(LocalRoot, "note-staging");
    public static string StatePath { get; } = Path.Combine(LocalRoot, "state.json");
    public static string BackupStatePath { get; } = Path.Combine(LocalRoot, "state.json.bak");
    public static string LogPath { get; } = Path.Combine(LocalRoot, "TuckPane.log");
    internal static string DesktopRoot { get; } = TestRoot is null
        ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        : Path.Combine(Path.GetFullPath(TestRoot), "Desktop");

    internal static bool IsTestMode => TestRoot is not null;

    internal static bool UsesLegacyRoots { get; } = Path.GetFileName(UserRoot)
        .Equals(LegacyProductDirectoryName, StringComparison.OrdinalIgnoreCase);

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(ItemsRoot);
        Directory.CreateDirectory(WindowsRoot);
        Directory.CreateDirectory(LocalRoot);
        Directory.CreateDirectory(IconCacheRoot);
        Directory.CreateDirectory(NotesRoot);
        Directory.CreateDirectory(NoteStagingRoot);
        if (Interlocked.Exchange(ref _noteStagingCleanupStarted, 1) == 0) CleanupNoteStaging();
    }

    internal static void CleanupNoteStaging()
    {
        string root = Path.GetFullPath(NoteStagingRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("The note staging root cannot be a reparse point.");
            foreach (string candidate in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
            {
                string fullPath = Path.GetFullPath(candidate)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(Path.GetDirectoryName(fullPath), root, StringComparison.OrdinalIgnoreCase) ||
                    !Guid.TryParseExact(Path.GetFileName(fullPath), "N", out _)) continue;
                try
                {
                    bool reparsePoint = (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0;
                    Directory.Delete(fullPath, recursive: !reparsePoint);
                }
                catch (Exception ex)
                {
                    LogNoteStagingCleanupFailure($"无法清理旧便签暂存目录：{fullPath}", ex);
                }
            }
        }
        catch (Exception ex)
        {
            LogNoteStagingCleanupFailure($"无法枚举便签暂存目录：{root}", ex);
        }
    }

    private static void LogNoteStagingCleanupFailure(string message, Exception exception)
    {
        AppLogger.Error("Note staging cleanup failed", exception);
    }

    public static string ResolveStoragePath(string relativePath)
    {
        string normalized = string.IsNullOrWhiteSpace(relativePath) ? "Items" : relativePath;
        string fullPath = Path.GetFullPath(Path.Combine(UserRoot, normalized));
        string root = Path.GetFullPath(UserRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(AppStrings.Get("StorageOutsideRoot"));
        }
        return fullPath;
    }

    public static string ResolveStoragePath(OrganizerDefinition definition)
    {
        if (!string.IsNullOrWhiteSpace(definition.StorageAbsolutePath))
        {
            string path = definition.StorageAbsolutePath.Trim();
            if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException(AppStrings.Get("StorageAbsoluteRequired"));
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        }
        return ResolveStoragePath(definition.StorageRelativePath);
    }

    public static string CreateStorageRelativePath(string name, Guid id)
    {
        return Path.Combine("Windows", CreateOwnedContainerName(name, id));
    }

    public static string ResolveDefaultStorageDirectory(GlobalSettings settings)
    {
        string path = string.IsNullOrWhiteSpace(settings.DefaultStorageDirectory)
            ? WindowsRoot
            : settings.DefaultStorageDirectory.Trim();
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException(AppStrings.Get("StorageAbsoluteRequired"));
        return NormalizeDirectory(path);
    }

    private static readonly HashSet<char> InvalidFolderNameChars = new(
        Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']));
    private const int MaximumDefaultFolderNameLength = 80;

    internal static string ResolveDefaultOrganizerName(OrganizerPlacementMode placementMode, OrganizerDockEdge dockEdge) =>
        placementMode switch
        {
            OrganizerPlacementMode.Station => AppStrings.Format("StationListNameFormat", AppStrings.Get(dockEdge switch
            {
                OrganizerDockEdge.Left => "DockLeft",
                OrganizerDockEdge.Top => "DockTop",
                OrganizerDockEdge.Bottom => "DockBottom",
                _ => "DockRight"
            })),
            OrganizerPlacementMode.Dock => AppStrings.Get("NavDocks"),
            _ => AppStrings.DefaultOrganizerName
        };

    internal static string SanitizeOrganizerFolderName(string? windowName, string? fallbackName = null)
    {
        string sanitized = SanitizeFolderNameSegment(windowName);
        if (sanitized.Length > 0) return sanitized;

        sanitized = SanitizeFolderNameSegment(fallbackName);
        if (sanitized.Length > 0) return sanitized;

        sanitized = SanitizeFolderNameSegment(AppStrings.DefaultOrganizerName);
        return sanitized.Length > 0 ? sanitized : "Organizer";
    }

    private static string SanitizeFolderNameSegment(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim();
        char[] buffer = new char[trimmed.Length];
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            buffer[i] = InvalidFolderNameChars.Contains(c) || char.IsControl(c) ? '_' : c;
        }
        string safe = new string(buffer).Trim().TrimEnd(' ', '.');
        if (safe.Length > MaximumDefaultFolderNameLength)
        {
            int limit = MaximumDefaultFolderNameLength;
            if (char.IsHighSurrogate(safe[limit - 1])) limit--;
            safe = safe[..limit].Trim().TrimEnd(' ', '.');
        }
        if (safe.Length == 0 || safe.All(static c => c == '.')) return string.Empty;
        if (IsReservedWindowsDeviceName(safe)) safe = "_" + safe;
        return safe;
    }

    private static bool IsReservedWindowsDeviceName(string name)
    {
        int dot = name.IndexOf('.');
        string stem = (dot >= 0 ? name[..dot] : name).TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)))
        {
            char suffix = stem[3];
            return suffix is (>= '1' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3';
        }
        return false;
    }

    private const int MaximumDefaultFolderCollisionAttempts = 10_000;

    public static string CreateDefaultOrganizerStoragePath(
        string defaultDirectory,
        string? windowName,
        IEnumerable<string>? occupiedPaths = null,
        string? fallbackName = null)
    {
        string root = NormalizeDirectory(defaultDirectory);
        string baseName = SanitizeOrganizerFolderName(windowName, fallbackName);
        string[] occupied = occupiedPaths is null ? [] : occupiedPaths as string[] ?? occupiedPaths.ToArray();
        EnsureDefaultRootNotOccupied(root, occupied);
        for (int attempt = 1; attempt <= MaximumDefaultFolderCollisionAttempts; attempt++)
        {
            string candidate = FormatDefaultCandidate(root, baseName, attempt);
            if (!IsStorageCandidateOccupied(candidate, occupied))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException(AppStrings.Get("DefaultStoragePathOccupied"));
    }

    internal static string CreateDefaultOrganizerStorageDirectory(
        string defaultDirectory,
        string? windowName,
        IEnumerable<string> occupiedPaths,
        string? fallbackName = null)
    {
        if (string.IsNullOrWhiteSpace(defaultDirectory) || !Path.IsPathFullyQualified(defaultDirectory) ||
            defaultDirectory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException(AppStrings.Get("StorageAbsoluteRequired"));
        string root = NormalizeDirectory(defaultDirectory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException(AppStrings.Get("DefaultStorageDirectoryMissing"));
        root = ValidateCustomStoragePath(root);
        string baseName = SanitizeOrganizerFolderName(windowName, fallbackName);
        string[] occupied = occupiedPaths as string[] ?? occupiedPaths.ToArray();
        EnsureDefaultRootNotOccupied(root, occupied);
        for (int attempt = 1; attempt <= MaximumDefaultFolderCollisionAttempts; attempt++)
        {
            string candidate = FormatDefaultCandidate(root, baseName, attempt);
            if (IsStorageCandidateOccupied(candidate, occupied)) continue;
            if (NativeMethods.CreateDirectory(candidate, IntPtr.Zero))
            {
                return candidate;
            }
            int error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            if (error == NativeMethods.ERROR_ALREADY_EXISTS) continue;
            System.Runtime.InteropServices.Marshal.ThrowExceptionForHR(
                System.Runtime.InteropServices.Marshal.GetHRForLastWin32Error());
        }
        throw new InvalidOperationException(AppStrings.Get("DefaultStoragePathOccupied"));
    }

    private static string FormatDefaultCandidate(string root, string baseName, int attempt) =>
        attempt == 1 ? Path.Combine(root, baseName) : Path.Combine(root, $"{baseName} {attempt}");

    private static void EnsureDefaultRootNotOccupied(string root, IReadOnlyList<string> occupied)
    {
        for (int i = 0; i < occupied.Count; i++)
        {
            string existing = NormalizeDirectory(occupied[i]);
            if (SamePath(root, existing) || IsAncestor(existing, root))
            {
                throw new InvalidOperationException(AppStrings.Get("DefaultStoragePathOccupied"));
            }
        }
    }

    private static bool IsStorageCandidateOccupied(string candidate, IReadOnlyList<string> occupied)
    {
        if (File.Exists(candidate) || Directory.Exists(candidate)) return true;
        for (int i = 0; i < occupied.Count; i++)
        {
            if (PathsOverlap(candidate, occupied[i])) return true;
        }
        return false;
    }

    public static string ValidateCustomStoragePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException(AppStrings.Get("StorageAbsoluteRequired"));
        string fullPath = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string root = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (fullPath.Equals(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(AppStrings.Get("StorageProtectedPath"));
        if (new DriveInfo(root).DriveType == DriveType.Network)
            throw new InvalidOperationException(AppStrings.Get("StorageProtectedPath"));
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException(AppStrings.Get("StorageFolderMissing"));

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] protectedPaths =
        [
            userProfile,
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(userProfile, "Downloads"),
            UserRoot,
            LocalRoot
        ];
        if (protectedPaths.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(NormalizeDirectory)
            .Any(protectedPath => SamePath(fullPath, protectedPath) || IsAncestor(fullPath, protectedPath)))
        {
            throw new InvalidOperationException(AppStrings.Get("StorageProtectedPath"));
        }
        return fullPath;
    }

    internal static bool PathsOverlap(string first, string second)
    {
        string left = NormalizeDirectory(first);
        string right = NormalizeDirectory(second);
        return SamePath(left, right) || IsAncestor(left, right) || IsAncestor(right, left);
    }

    public static string? GetOwnedStorageContainer(OrganizerDefinition definition)
    {
        if (!definition.StorageOwnedByApp) return null;
        string itemsPath;
        try { itemsPath = ResolveStoragePath(definition); }
        catch { return null; }
        // A legacy owned container can keep its layout after its Items directory is renamed.
        string? container = Path.GetDirectoryName(itemsPath);
        if (container is null) return null;
        string suffix = "-" + definition.Id.ToString("N")[..8];
        return Path.GetFileName(container).EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? container : null;
    }

    private static string CreateOwnedContainerName(string name, Guid id)
    {
        string safeName = string.Concat((string.IsNullOrWhiteSpace(name) ? AppStrings.DefaultOrganizerName : name.Trim())
            .Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)).Trim();
        if (safeName.Length > 36) safeName = safeName[..36];
        return $"{safeName}-{id.ToString("N")[..8]}";
    }

    private static string NormalizeDirectory(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool SamePath(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase);

    private static bool IsAncestor(string ancestor, string descendant) =>
        descendant.StartsWith(ancestor + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static (string UserRoot, string LocalRoot) SelectRoots()
    {
        string userProfile = TestRoot is null
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.Combine(Path.GetFullPath(TestRoot), "UserProfile");
        string localAppData = TestRoot is null
            ? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            : Path.Combine(Path.GetFullPath(TestRoot), "LocalAppData");

        string userRoot = Path.Combine(userProfile, ProductDirectoryName);
        string localRoot = Path.Combine(localAppData, ProductDirectoryName);
        if (Directory.Exists(userRoot) || Directory.Exists(localRoot)) return (userRoot, localRoot);

        string legacyUserRoot = Path.Combine(userProfile, LegacyProductDirectoryName);
        string legacyLocalRoot = Path.Combine(localAppData, LegacyProductDirectoryName);
        return Directory.Exists(legacyUserRoot) || Directory.Exists(legacyLocalRoot)
            ? (legacyUserRoot, legacyLocalRoot)
            : (userRoot, localRoot);
    }
}
