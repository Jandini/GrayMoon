namespace GrayMoon.Worker.Services;

/// <summary>
/// Checks that a path under a repository still lands inside it once symbolic links and junctions are followed.
/// <c>GitRepositoryPathValidator</c> compares text only, so <c>link/file.txt</c> passes it even when <c>link</c> is a
/// junction to another folder. Asked before the Worker reads, measures, writes or deletes a file of a repository. A link
/// whose target stays inside the repository is accepted, and so is a repository that itself lives behind a link. A target in
/// another repository below the root (a <c>.git</c> folder or file on the way to it) is not inside: a Workspace repository has
/// the other repositories of the Workspace in its own folder.
/// <para>
/// One instance is for one look at many files: it asks the file system about each folder once and remembers the answer, so
/// it must not outlive that look. Nothing guarantees the answer for a link that another program makes after it.
/// </para>
/// </summary>
/// <param name="hasOtherRepositories">
/// The root is not one repository but a Workspace folder with all that is in it, as for the Documents page. A link from one repository
/// in it to another one stays inside.
/// </param>
public sealed class RepositoryPathContainment(string repositoryRoot, bool hasOtherRepositories = false)
{
    public const string LeavesThroughLink = "The path leaves the repository through a link.";

    private const int MaxLinkHops = 40;

    /// <summary>On Linux two folders can have names that differ in case only, and a link from one to the other leaves it.</summary>
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly Dictionary<string, string?> _folders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _isInOther = new(StringComparer.Ordinal);

    /// <summary>
    /// Null when <paramref name="fullPath"/> resolves inside <paramref name="repositoryRoot"/>; otherwise why it is
    /// refused. A path that does not exist yet is judged by the part of it that does.
    /// </summary>
    public static string? GetEscapeReason(string repositoryRoot, string fullPath, bool hasOtherRepositories = false) =>
        new RepositoryPathContainment(repositoryRoot, hasOtherRepositories).GetEscapeReason(fullPath);

    /// <inheritdoc cref="GetEscapeReason(string, string, bool)"/>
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
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
            var realRoot = ResolveFolder(root);
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
            // Windows makes the device "\\.\nul" of a file "nul" in any folder. The file is in its folder all the same.
            if (path.StartsWith(@"\\.\", StringComparison.Ordinal) && !fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
                path = Path.Combine(Path.GetFullPath(Path.GetDirectoryName(fullPath) ?? ""), Path.GetFileName(fullPath));
            var folder = Path.GetDirectoryName(path);
            var realPath = folder is null ? path : ResolveFolder(folder);
            if (followFile && folder is not null && realPath is not null)
                realPath = Follow(Path.Combine(realPath, Path.GetFileName(path)));
            if (realRoot == null || realPath == null)
                return "The path passes through too many links.";

            // The root of a drive already ends with the separator.
            var rootPrefix = Path.EndsInDirectorySeparator(realRoot) ? realRoot : realRoot + Path.DirectorySeparatorChar;
            var inside = string.Equals(realPath, realRoot, PathComparison) || realPath.StartsWith(rootPrefix, PathComparison);
            if (!inside)
                return LeavesThroughLink;

            // Only a path that went through a link below the root is somewhere else than its text says.
            var asWritten = followFile ? path : folder ?? path;
            return hasOtherRepositories || string.Equals(realPath, realRoot + asWritten[Math.Min(root.Length, asWritten.Length)..], PathComparison)
                || !IsInOtherRepository(realPath, realRoot)
                ? null
                : LeavesThroughLink;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A link that cannot be read is not followed.
            return $"The path could not be checked for links: {ex.Message}";
        }
    }

    /// <summary>Whether a folder between the root and the path, or the path itself, is a repository or a worktree of one.</summary>
    private bool IsInOtherRepository(string realPath, string realRoot)
    {
        if (realPath.Length <= realRoot.Length)
            return false;
        if (_isInOther.TryGetValue(realPath, out var known))
            return known;
        var isIn = Path.Exists(Path.Combine(realPath, ".git"))
            || (Path.GetDirectoryName(realPath) is { } parent && IsInOtherRepository(parent, realRoot));
        _isInOther[realPath] = isIn;
        return isIn;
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
