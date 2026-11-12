using MediaMan.Core.Domain;

namespace MediaMan.Server.LibraryApi;

/// <summary>
/// Rules for library root folders, shared by setup and the library API: a root is a readable folder given by its full
/// path, and roots never overlap, since a file belongs to one library. Only reads the folder (SPEC §5).
/// </summary>
public static class LibraryRoots
{
    /// <summary>Windows and macOS paths are case-insensitive by default; Linux paths aren't.</summary>
    public static StringComparison Comparison { get; } =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Why the folder can't be a library root, or null with its normalized full path.</summary>
    public static string? PathProblem(string? path, out string rootPath)
    {
        rootPath = "";
        path = path?.Trim();
        if (string.IsNullOrEmpty(path))
        {
            return "Enter the folder that holds your media.";
        }

        if (FullPathProblem(path, out rootPath) is { } problem)
        {
            return problem;
        }

        if (!Directory.Exists(rootPath))
        {
            return "This folder doesn't exist or can't be reached. Check the path, and that the drive is connected.";
        }

        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(rootPath).GetEnumerator();
            entries.MoveNext();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return "MediaMan can't read this folder. Give the account the server runs as permission to read it, or pick another folder.";
        }

        return null;
    }

    /// <summary>Why the path isn't a full path, or null with it normalized; the folder needn't exist.</summary>
    public static string? FullPathProblem(string? path, out string fullPath)
    {
        fullPath = "";
        path = path?.Trim();
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path))
        {
            return "Enter the full path to the folder, starting from the drive or root.";
        }

        fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return null;
    }

    /// <summary>
    /// Creates a managed folder if it's missing and proves it's writable, or says why not. Call it only after the
    /// folder is checked against every External root (SPEC §5).
    /// </summary>
    public static string? WriteProblem(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var probe = Path.Combine(folder, $".mediaman-write-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return "MediaMan can't create or write to this folder. Give the account the server runs as permission to write here, or pick another folder.";
        }
    }

    /// <summary>
    /// The folder "Create a folder for me" uses (PLAN 3.5.6): <c>Movies</c>, <c>Shows</c>, <c>Anime</c> or <c>Media</c>
    /// in <paramref name="mediaDirectory"/>, numbered past any that overlaps a <paramref name="taken"/> folder or already
    /// holds files, so it never adopts files nobody chose. Null when none of the first 100 is free.
    /// </summary>
    public static string? DefaultManagedRoot(string mediaDirectory, ContentType contentType, IReadOnlyCollection<string> taken)
    {
        var name = contentType switch
        {
            ContentType.Movies => "Movies",
            ContentType.Shows => "Shows",
            ContentType.Anime => "Anime",
            _ => "Media",
        };
        var parent = Path.GetFullPath(mediaDirectory);
        for (var n = 1; n <= 100; n++)
        {
            var root = Path.Combine(parent, n == 1 ? name : $"{name} {n}");
            if (!taken.Any(t => Overlap(t, root)) && IsMissingOrEmpty(root))
            {
                return root;
            }
        }

        return null;
    }

    /// <summary>The error when <see cref="DefaultManagedRoot"/> finds no free folder.</summary>
    public static string NoFreeFolder(string mediaDirectory) =>
        $"MediaMan couldn't find a free folder to create in {mediaDirectory}. Enter a folder for the library instead.";

    private static bool IsMissingOrEmpty(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? !Directory.EnumerateFileSystemEntries(folder).Any() : !File.Exists(folder);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>Why the root can't hold the server's data directory, or null; the cache and database must stay out of External roots.</summary>
    public static string? DataDirectoryProblem(string rootPath, string dataDirectory) =>
        IsUnder(Path.GetFullPath(dataDirectory), rootPath)
            ? "This folder contains MediaMan's own data folder, which must stay outside your media. Pick a folder inside it instead."
            : null;

    /// <summary>True when the two folders are the same, or one is inside the other.</summary>
    public static bool Overlap(string a, string b) => IsUnder(a, b) || IsUnder(b, a);

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or anything inside it. Both are full, normalized paths.</summary>
    public static bool IsUnder(string path, string root)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        root = Path.TrimEndingDirectorySeparator(root);
        if (path.Equals(root, Comparison))
        {
            return true;
        }

        // A drive or filesystem root keeps its separator.
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, Comparison);
    }

    /// <summary>The folder's name; a drive or filesystem root has none, so it's named by its path.</summary>
    public static string NameOf(string rootPath) =>
        Path.GetFileName(rootPath) is { Length: > 0 } name ? name : rootPath;
}
