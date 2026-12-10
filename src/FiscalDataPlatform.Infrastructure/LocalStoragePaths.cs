namespace FiscalDataPlatform.Infrastructure;

internal static class LocalStoragePaths
{
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string NormalizeRoot(string rootPath)
    {
        if (!Path.IsPathFullyQualified(rootPath))
        {
            throw new ArgumentException("The storage root must be an absolute local path.", nameof(rootPath));
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        if (Path.GetPathRoot(root) == root || (OperatingSystem.IsWindows() && root.StartsWith(@"\\", StringComparison.Ordinal)))
        {
            throw new ArgumentException("The storage root must be a private local directory.", nameof(rootPath));
        }

        return root;
    }

    internal static bool RootsOverlap(string first, string second) =>
        string.Equals(first, second, Comparison) || IsBelow(first, second) || IsBelow(second, first);

    internal static string UnderRoot(string root, string parent, string name)
    {
        var path = Path.GetFullPath(Path.Combine(parent, name));
        return IsBelow(path, root) ? path : throw new IOException("The path is outside the configured storage root.");
    }

    private static bool IsBelow(string path, string root) =>
        path.StartsWith(root + Path.DirectorySeparatorChar, Comparison);

    internal static bool EnsureDirectory(string path, bool create)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is not null && !EnsureDirectory(parent, create))
        {
            return false;
        }

        var attributes = GetAttributes(path);
        if (attributes is null && create)
        {
            CreatePrivateDirectory(path);
            attributes = File.GetAttributes(path);
        }

        if (attributes is null)
        {
            return false;
        }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new IOException("Unsafe storage directory.");
        }

        return true;
    }

    internal static bool IsReadableFile(string path)
    {
        const FileAttributes unsafeAttributes = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;
        if (GetAttributes(path) is not { } attributes)
        {
            return false;
        }

        return (attributes & unsafeAttributes) == 0 ? true : throw new IOException("Unsafe storage file.");
    }

    private static FileAttributes? GetAttributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    internal static FileStream OpenFile(string path, FileMode mode, FileAccess access) =>
        new(path, new FileStreamOptions
        {
            Mode = mode,
            Access = access,
            Share = access == FileAccess.Read ? FileShare.Read : FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
        });
}
