using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Asked before the first git command that discards or stages. Git for Windows takes a junction for a plain folder: it deletes,
/// overwrites and stages the files that it leads to. One path behind a link that leaves the repository refuses the whole action.
/// On Linux Git has a link as one entry and never goes through it, so nothing is asked there.
/// <para>
/// The caller holds the write lock of the repository from before the question until its git command ended. A link that another
/// program makes in between is not seen; Git has no option that keeps it out of a junction.
/// </para>
/// </summary>
/// <param name="git">Runs git in the repository under the lock that the caller holds.</param>
internal sealed class GitLinkGuard(
    string repoPath, Func<IReadOnlyList<string>, CancellationToken, Task<(int ExitCode, string? Stdout, string? Stderr)>> git)
{
    private readonly RepositoryPathContainment _containment = new(repoPath);

    /// <param name="paths">What is staged, files and folders; null for everything.</param>
    /// <returns>Why nothing may be staged, or null.</returns>
    public async Task<string?> GetStageRefusalAsync(IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var folders = new List<string>();
        foreach (var path in paths ?? [])
        {
            // What is in a folder only git knows.
            if (Directory.Exists(FullPath(path)))
                folders.Add(path);
            else if (Reason(path) is { } reason)
                return StageRefusal(path, reason);
        }

        if (paths is not null && folders.Count == 0)
            return null;

        var (changes, error) = await ListAsync(paths is null ? null : folders, cancellationToken);
        if (error is not null)
            return error;
        foreach (var change in changes)
        {
            if (Reason(change.Path) is { } reason)
                return StageRefusal(change.Path, reason);
        }

        return null;
    }

    /// <param name="paths">The files that git restores or deletes.</param>
    /// <returns>Why nothing may be discarded, or null.</returns>
    public string? GetDiscardRefusal(IEnumerable<string> paths)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        foreach (var path in paths)
        {
            if (Reason(path) is { } reason)
                return DiscardRefusal(path, reason);
        }

        return null;
    }

    /// <summary>
    /// For the discard of everything. An untracked link that leaves is removed here, as a link: git clean does that too, but it goes
    /// into the folder when something in it stays, as an ignored file, and deletes the rest.
    /// </summary>
    /// <returns>Why nothing may be discarded, or null.</returns>
    public async Task<string?> PrepareDiscardOfEverythingAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var (changes, error) = await ListAsync(null, cancellationToken);
        if (error is not null)
            return error;

        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            if (Reason(change.Path) is not { } reason)
                continue;
            if (change.IsTracked || FindLink(change.Path) is not { } link)
                return DiscardRefusal(change.Path, reason);
            links.TryAdd(link, change.Path);
        }

        if (links.Count == 0)
            return null;

        // Git lists only what is different: the other files of a committed folder can be behind the same link.
        foreach (var batch in GitPathspecStdinWriter.BuildBoundedBatches([.. links.Keys]))
        {
            var (exitCode, stdout, stderr) = await git(["--literal-pathspecs", "ls-files", "-z", "--", .. batch], cancellationToken);
            if (exitCode != 0)
                return (stderr ?? stdout ?? "git ls-files failed").Trim();
            if (stdout?.Split('\0', StringSplitOptions.RemoveEmptyEntries) is [var tracked, ..])
                return DiscardRefusal(tracked, Reason(tracked) ?? RepositoryPathContainment.LeavesThroughLink);
        }

        foreach (var link in links.Keys)
        {
            try
            {
                // Not recursive: for a link this removes the link, and a folder that has something in it is an error.
                if (IsFolderLink(link))
                    Directory.Delete(FullPath(link), recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"The link {link} could not be removed, and the changes were not discarded. {ex.Message}";
            }
        }

        return null;
    }

    private static string StageRefusal(string path, string reason) =>
        $"{path}: {reason} Nothing was staged. Remove the link, or add it to .gitignore if its folder was never committed.";

    private static string DiscardRefusal(string path, string reason) =>
        $"{path}: {reason} Nothing was discarded. Remove the link and try again.";

    private string FullPath(string path) => Path.GetFullPath(Path.Combine(repoPath, path));

    /// <summary>Of the folder that holds the path. The entry itself can be a link, or a repository behind one: git has those as one entry.</summary>
    private string? Reason(string path) => _containment.GetFolderEscapeReason(FullPath(path));

    /// <summary>The first folder of the path that is a link out of the repository; null when that is not what refused it.</summary>
    private string? FindLink(string path)
    {
        for (var end = path.IndexOf('/'); end > 0; end = path.IndexOf('/', end + 1))
        {
            if (_containment.GetEscapeReason(FullPath(path[..end])) is not null)
                return IsFolderLink(path[..end]) ? path[..end] : null;
        }

        return null;
    }

    private bool IsFolderLink(string path) =>
        new DirectoryInfo(FullPath(path)) is { Exists: true } folder && folder.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private async Task<(IReadOnlyList<GitChangeEntry> Changes, string? Error)> ListAsync(IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        var changes = new List<GitChangeEntry>();
        foreach (var batch in paths is null ? [[]] : GitPathspecStdinWriter.BuildBoundedBatches(paths))
        {
            var (exitCode, stdout, stderr) = await git(
                ["--no-optional-locks", "--literal-pathspecs", "status", "--porcelain=v2", "-z", "--untracked-files=all", "--", .. batch], cancellationToken);
            if (exitCode != 0)
                return ([], (stderr ?? stdout ?? "git status failed").Trim());
            changes.AddRange(GitPorcelainV2Parser.Parse(stdout).Changes.Where(c => c.IsChanged || c.IsConflicted));
        }

        return (changes, null);
    }
}
