using TuckPane.Models;
using TuckPane.Services;

namespace TuckPane.Core;

public sealed record DropValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static DropValidationResult Success { get; } = new(true, []);
}

public static class DropValidator
{
    public static DropValidationResult ValidateBatch(
        IEnumerable<string> sourcePaths,
        string itemsRoot,
        CancellationToken cancellationToken = default) =>
        ValidateBatch(sourcePaths, itemsRoot, cancellationToken, out _);

    internal static DropValidationResult ValidateBatch(
        IEnumerable<string> sourcePaths,
        string itemsRoot,
        CancellationToken cancellationToken,
        out List<string> normalizedSources)
    {
        string normalizedRoot = Path.GetFullPath(itemsRoot).TrimEnd(Path.DirectorySeparatorChar);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        normalizedSources = [];

        foreach (string source in sourcePaths)
        {
            if (string.IsNullOrWhiteSpace(source)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            string fullPath;
            try
            {
                fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
            }
            catch
            {
                if (seen.Add(source)) errors.Add(AppStrings.Format("InvalidPathFormat", source));
                continue;
            }
            if (!seen.Add(fullPath)) continue;

            bool isDirectory = Directory.Exists(fullPath);
            bool isFile = File.Exists(fullPath);
            if (!isDirectory && !isFile)
            {
                errors.Add(AppStrings.Format("MissingItemFormat", Path.GetFileName(fullPath)));
                continue;
            }

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(fullPath);
            }
            catch (Exception ex)
            {
                errors.Add(AppStrings.Format("CannotReadFormat", Path.GetFileName(fullPath), ex.Message));
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                errors.Add(AppStrings.Format("UnsupportedReparseFormat", Path.GetFileName(fullPath)));
                continue;
            }

            if (isDirectory && !TryValidateTree(fullPath, cancellationToken, out string? treeError))
            {
                errors.Add(treeError!);
                continue;
            }

            string trimmedSource = fullPath.TrimEnd(Path.DirectorySeparatorChar);
            if (trimmedSource.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                normalizedRoot.StartsWith(trimmedSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                trimmedSource.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(AppStrings.Format("RecursiveImportFormat", Path.GetFileName(fullPath)));
                continue;
            }
            normalizedSources.Add(fullPath);
        }

        if (normalizedSources.Count == 0 && errors.Count == 0) errors.Add(AppStrings.Get("NoImportableItems"));
        return errors.Count == 0 ? DropValidationResult.Success : new(false, errors);
    }

    public static bool TryGetKind(string path, out WidgetItemKind kind)
    {
        if (Directory.Exists(path))
        {
            kind = WidgetItemKind.Folder;
            return true;
        }

        kind = GetFileKind(Path.GetExtension(path.AsSpan()));
        if (kind is WidgetItemKind.Shortcut or WidgetItemKind.InternetShortcut || File.Exists(path)) return true;

        kind = default;
        return false;
    }

    internal static WidgetItemKind GetEnumeratedKind(string name, bool isDirectory) =>
        isDirectory ? WidgetItemKind.Folder : GetFileKind(Path.GetExtension(name.AsSpan()));

    private static WidgetItemKind GetFileKind(ReadOnlySpan<char> extension)
    {
        if (extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase)) return WidgetItemKind.Shortcut;
        if (extension.Equals(".url", StringComparison.OrdinalIgnoreCase)) return WidgetItemKind.InternetShortcut;
        if (extension.Equals(".tucknote", StringComparison.OrdinalIgnoreCase)) return WidgetItemKind.PortableNote;
        if (extension.Equals(".tucktodo", StringComparison.OrdinalIgnoreCase)) return WidgetItemKind.PortableTodo;
        return WidgetItemKind.File;
    }

    public static bool IsExecutable(string path) => File.Exists(path) && Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".com" or ".scr";

    private static bool TryValidateTree(string root, CancellationToken cancellationToken, out string? error)
    {
        try
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string directory = pending.Pop();
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        error = AppStrings.Format("DirectoryReparseFormat", Path.GetFileName(entry));
                        return false;
                    }
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                }
            }
            error = null;
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            error = AppStrings.Format("DirectoryReadErrorFormat", Path.GetFileName(root), ex.Message);
            return false;
        }
    }
}
