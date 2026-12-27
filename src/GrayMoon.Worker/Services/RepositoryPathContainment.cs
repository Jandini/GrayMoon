namespace GrayMoon.Worker.Services;

/// <summary>
/// Checks that a path under a repository still lands inside it once symbolic links and junctions are followed.
/// <c>GitRepositoryPathValidator</c> compares text only, so <c>link/file.txt</c> passes it even when <c>link</c> is a
/// junction to another folder. Asked before the Worker reads, measures, writes or deletes a file of a repository. A link
/// whose target stays inside the repository is accepted, and so is a repository that itself lives behind a link.
/// <para>
/// One instance is for one look at many files: it asks the file system about each folder once and remembers the answer, so
/// it must not outlive that look. Nothing guarantees the answer for a link that another program makes after it.
/// </para>
/// </summary>
public sealed class RepositoryPathContainment(string repositoryRoot)
{
    public const string LeavesThroughLink = "The path leaves the repository through a link.";

    private const int MaxLinkHops = 40;

    /// <summary>On Linux two folders can have names that differ in case only, and a link from one to the other leaves it.</summary>
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly Dictionary<string, string?> _folders = new(StringComparer.Ordinal);

    /// <summary>
    /// Null when <paramref name="fullPath"/> resolves inside <paramref name="repositoryRoot"/>; otherwise why it is
    /// refused. A path that does not exist yet is judged by the part of it that does.
    /// </summary>
    public static string? GetEscapeReason(string repositoryRoot, string fullPath) =>
        new RepositoryPathContainment(repositoryRoot).GetEscapeReason(fullPath);

    /// <inheritdoc cref="GetEscapeReason(string, string)"/>
    public string? GetEscapeReason(string fullPath) => Check(fullPath, followFile: true);

    /// <summary>
    /// The same for the folder that holds <paramref name="fullPath"/>. For a caller that looks at the file itself without
    /// following it when it is a link.
    /// </summary>
    public string? GetFolderEscapeReason(string fullPath) => Check(fullPath, followFile: false);

    private string? Check(string fullPath, bool followFile)
    {
        try
        {
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
            var realRoot = ResolveFolder(Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot)));
            var folder = Path.GetDirectoryName(path);
            var realPath = folder is null ? path : ResolveFolder(folder);
            if (followFile && folder is not null && realPath is not null)
                realPath = Follow(Path.Combine(realPath, Path.GetFileName(path)));
            if (realRoot == null || realPath == null)
                return "The path passes through too many links.";

            // The root of a drive already ends with the separator.
            var rootPrefix = Path.EndsInDirectorySeparator(realRoot) ? realRoot : realRoot + Path.DirectorySeparatorChar;
            var inside = string.Equals(realPath, realRoot, PathComparison) || realPath.StartsWith(rootPrefix, PathComparison);
            return inside ? null : LeavesThroughLink;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A link that cannot be read is not followed.
            return $"The path could not be checked for links: {ex.Message}";
        }
    }

    /// <summary>The folder with every link in its path replaced by its target; null when that does not end.</summary>
    private string? ResolveFolder(string folder)
    {
        if (_folders.TryGetValue(folder, out var known))
            return known;
        var parent = Path.GetDirectoryName(folder);
        var real = parent is null ? folder
            : ResolveFolder(parent) is { } realParent ? Follow(Path.Combine(realParent, Path.GetFileName(folder)))
            : null;
        _folders[folder] = real;
        return real;
    }

    /// <summary>Where the last part of a path leads whose folders have no link any more.</summary>
    private static string? Follow(string path)
    {
        var hops = 1;
        return LinkTarget(path) is { } target ? ResolveLinks(Path.GetFullPath(target), ref hops) : path;
    }

    /// <summary>The path with every link in it replaced by its target; null when the hop limit is reached.</summary>
    private static string? ResolveLinks(string fullPath, ref int hops)
    {
        var root = Path.GetPathRoot(fullPath) ?? "";
        var segments = fullPath[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < segments.Length; i++)
        {
            var next = Path.Combine(current, segments[i]);
            var target = LinkTarget(next);
            if (target == null)
            {
                current = next;
                continue;
            }

            if (++hops > MaxLinkHops)
                return null;
            // The target can contain links itself, so resolve it together with the rest of the path.
            var rest = segments[(i + 1)..];
            var redirected = rest.Length == 0 ? target : Path.Combine([target, .. rest]);
            return ResolveLinks(Path.GetFullPath(redirected), ref hops);
        }

        return current;
    }

    /// <summary>Full path a link points to; null for anything that is not a link (or does not exist).</summary>
    private static string? LinkTarget(string path)
    {
        // The file first: with thousands of files that is one question for each, and it is not a folder.
        FileSystemInfo info = new FileInfo(path);
        if (!info.Exists)
            info = new DirectoryInfo(path);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) == 0)
            return null;
        // Null for a reparse point that is not a link (a cloud placeholder, for example).
        return info.ResolveLinkTarget(returnFinalTarget: false)?.FullName;
    }
}
