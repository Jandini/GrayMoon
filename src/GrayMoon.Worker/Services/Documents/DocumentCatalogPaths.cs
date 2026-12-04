namespace GrayMoon.Worker.Services.Documents;

/// <summary>Names of the Documents cache inside a context root, and the rules for a context-root-relative path.</summary>
public static class DocumentCatalogPaths
{
    /// <summary>The cache folder directly under the context root. It ignores itself, so Git never sees it.</summary>
    public const string CacheFolderName = ".graymoon";

    public const string DatabaseFileName = "documents.db";

    public const string JournalFileName = "documents.db-journal";

    public const string IgnoreFileName = ".gitignore";

    /// <summary>Content of the cache folder's own ignore file: everything in the folder, the file itself included.</summary>
    public const string IgnoreFileContent = "*\n";

    public static string CacheFolder(string contextRoot) => Path.Combine(contextRoot, CacheFolderName);

    public static string DatabaseFile(string contextRoot) => Path.Combine(contextRoot, CacheFolderName, DatabaseFileName);

    /// <summary>
    /// True for the cache folder directly under <paramref name="repositoryRoot"/>, or a path below it. Used by the
    /// file watcher, which must not report cache writes. Only the folder directly under the root counts: the name
    /// is also the name of the Feature storage folder, so every file of a Feature has it somewhere above it.
    /// </summary>
    public static bool IsUnderCacheFolder(string repositoryRoot, string fullPath)
    {
        var root = Path.TrimEndingDirectorySeparator(repositoryRoot);
        if (fullPath.Length <= root.Length + 1
            || !fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            || !IsSeparator(fullPath[root.Length]))
            return false;

        var below = fullPath.AsSpan(root.Length + 1);
        return below.StartsWith(CacheFolderName, StringComparison.OrdinalIgnoreCase)
            && (below.Length == CacheFolderName.Length || IsSeparator(below[CacheFolderName.Length]));
    }

    private static bool IsSeparator(char c) => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

    /// <summary>
    /// Checks a context-root-relative path the App sent. Accepted: segments joined by <c>/</c> (a <c>\</c> is read
    /// as <c>/</c>). Refused: empty, rooted, drive or UNC paths, <c>.</c> and <c>..</c>, control characters, and any
    /// segment that names Git metadata or the cache folder.
    /// </summary>
    /// <param name="normalized">The path with <c>/</c> separators; null when refused.</param>
    /// <returns>Null when accepted; otherwise why the path is refused.</returns>
    public static string? GetRejection(string? relativePath, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(relativePath))
            return "Path is empty.";

        var path = relativePath.Replace('\\', '/');
        if (path.StartsWith('/') || (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':'))
            return "Absolute paths are not allowed.";

        var segments = path.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
                return "Path has an empty segment.";
            if (segment is "." or "..")
                return "Path traversal is not allowed.";
            if (segment.Any(char.IsControl))
                return "Path has a control character.";
            if (string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase))
                return "Git metadata is not readable here.";
            if (string.Equals(segment, CacheFolderName, StringComparison.OrdinalIgnoreCase))
                return "The documents cache is not readable here.";
        }

        normalized = path;
        return null;
    }
}
