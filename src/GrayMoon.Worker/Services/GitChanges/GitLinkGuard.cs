using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Services.GitChanges;

/// <summary>
/// Asked before the first git command that discards, stages or resets with <c>--hard</c>. Git for Windows takes a junction for a plain folder: it deletes,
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

    public const string NothingStaged = "Nothing was staged.";
    private const string NothingDiscarded = "Nothing was discarded.";
    private const string NothingUndone = "Nothing was undone.";
    private const string RemoveLink = "Remove the link and try again.";
    private const string RemoveLinkOrKeep = "Remove the link and try again, or undo with \"Keep changes\".";

    /// <param name="paths">What is staged, files and folders; null for everything.</param>
    /// <param name="state">What the person has now when it is refused.</param>
    /// <returns>Why nothing may be staged, or null.</returns>
    public async Task<string?> GetStageRefusalAsync(IReadOnlyList<string>? paths, CancellationToken cancellationToken, string state = NothingStaged)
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
                return StageRefusal(path, reason, state);
        }

        if (paths is not null && folders.Count == 0)
            return null;

        var (changes, error) = await ListAsync(paths is null ? null : folders, cancellationToken);
        if (error is not null)
            return error;
        foreach (var change in changes)
        {
            if (Reason(change.Path) is { } reason)
                return StageRefusal(change.Path, reason, state);
        }

        return null;
    }

    /// <param name="changes">What git restores or deletes.</param>
    /// <returns>Why nothing may be discarded, or null.</returns>
    public string? GetDiscardRefusal(IReadOnlyList<GitChangeEntry> changes)
    {
        foreach (var change in OperatingSystem.IsWindows() ? changes : [])
        {
            if (Reason(change.Path) is { } reason)
                return DiscardRefusal(change.Path, reason);
            if (GetReplacedRefusal(change) is { } refusal)
                return refusal;
        }

        return GetLossRefusal(changes);
    }

    /// <summary>A file with a conflict is never discarded, and never left out without a word: then the person believes that it was.</summary>
    /// <returns>Why nothing may be discarded, or null.</returns>
    public static string? GetConflictRefusal(IReadOnlyList<GitChangeEntry> changes) =>
        changes.FirstOrDefault(c => c.IsConflicted) is { } conflict
            ? $"{conflict.Path}: This file has a conflict. {NothingDiscarded} Resolve the conflict and try again."
            : null;

    /// <summary>
    /// For the discard of everything. An untracked link that leaves is removed here, as a link: git clean does that too, but it goes
    /// into the folder when something in it stays, as an ignored file, and deletes the rest.
    /// <para>
    /// Only the tracked files that Git lists are to be restored. To restore <c>:/</c> writes every file again whose time is not the one
    /// that Git remembers, also behind a junction to files that equal those of the last commit.
    /// </para>
    /// </summary>
    /// <param name="confirmed">The only files that are taken; null for all. A conflict refuses whether it is one of them or not.</param>
    public async Task<DiscardPlan> PrepareDiscardOfEverythingAsync(ConfirmedFiles? confirmed, CancellationToken cancellationToken)
    {
        // Without renames: a renamed file is one to restore and one to empty. The person confirmed one file under its new name, so there it is found by that.
        var (changes, error) = await ListAsync(null, cancellationToken, confirmed is null ? ["--no-renames"] : []);
        if (error is not null)
            return new DiscardPlan([], [], [], error);

        // Git restores nothing during a conflict, and says so only after the new files are deleted.
        if (GetConflictRefusal(changes) is { } conflict)
            return new DiscardPlan([], [], [], conflict);

        if (confirmed is not null)
            changes = confirmed.Take(changes);

        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var removed = new List<string>();
        var refusal = confirmed?.GetNothingLeftRefusal(changes) ?? FindUntrackedLinks(changes, links) ?? GetLossRefusal(changes)
            ?? await RemoveLinksAsync(links, removed, cancellationToken);
        return new DiscardPlan(
            [.. changes.Where(c => c.IsTracked).Select(c => c.Path)],
            [.. changes.Where(c => !c.IsTracked && !removed.Exists(link => c.Path.StartsWith(link + "/", StringComparison.OrdinalIgnoreCase))).Select(c => c.Path)],
            removed,
            refusal);
    }

    /// <summary>
    /// For <c>git reset --hard</c>. It writes every file of the commit again that does not have the time that Git remembers, deletes
    /// what is in the place of one, also when it is ignored, and deletes the files that only the index has. The list of changes shows
    /// little of that. So this looks at the folder of every file of the index and of the commit, each folder once.
    /// </summary>
    /// <param name="target">The id of the commit that the branch goes to. The reset must get the same one.</param>
    /// <returns>Why nothing may be undone, or null.</returns>
    public async Task<string?> GetUndoRefusalAsync(string target, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var (indexExit, indexOut, indexErr) = await git(["ls-files", "-z"], cancellationToken);
        if (indexExit != 0)
            return (indexErr ?? indexOut ?? "git ls-files failed").Trim();
        var (treeExit, treeOut, treeErr) = await git(["ls-tree", "-r", "-z", "--full-tree", target], cancellationToken);
        if (treeExit != 0)
            return (treeErr ?? treeOut ?? "git ls-tree failed").Trim();

        // "100644 blob <id>\t<path>"
        var modes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (treeOut ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries))
            modes[entry[(entry.IndexOf('\t') + 1)..]] = entry[..entry.IndexOf(' ')];

        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in (indexOut ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries).Concat(modes.Keys))
        {
            if (folders.Add(path[..(path.LastIndexOf('/') + 1)]) && Reason(path) is { } reason)
                return $"{path}: {reason} {NothingUndone} {RemoveLinkOrKeep}";
        }

        foreach (var folder in folders)
        {
            var parent = new DirectoryInfo(FullPath(folder));
            if (!parent.Exists)
                continue;
            if (GetFolders(parent) is not { } children)
                return $"{(folder.Length == 0 ? "The repository folder" : $"{folder}: This folder")} could not be read, so a link in it would not be seen. {NothingUndone} Allow access to it and try again.";
            foreach (var child in children)
            {
                if (modes.TryGetValue(folder + child.Name, out var mode) && !IsCommittedLink(child, mode)
                    && GetReplacedRefusal(child, folder + child.Name, mode == "160000", NothingUndone, RemoveLinkOrKeep) is { } refusal)
                    return refusal;
            }
        }

        return null;
    }

    /// <summary>
    /// A link of the commit as Git writes it, which it also replaces as a link. A junction always has the full path of its target, and
    /// a link to a folder with a full path is taken for one.
    /// </summary>
    private static bool IsCommittedLink(DirectoryInfo folder, string mode) =>
        mode == "120000" && IsLink(folder) && folder.LinkTarget is { } target && !Path.IsPathFullyQualified(target);

    /// <param name="Restore">The tracked files that Git lists as changed.</param>
    /// <param name="NewFiles">The untracked files, without those behind a removed link.</param>
    /// <param name="RemovedLinks">Gone already, each as a link only.</param>
    /// <param name="Refusal">Why nothing may be discarded, or null.</param>
    public sealed record DiscardPlan(
        IReadOnlyList<string> Restore, IReadOnlyList<string> NewFiles, IReadOnlyList<string> RemovedLinks, string? Refusal);

    /// <summary>
    /// To write a file Git deletes what is in its place, a folder with all that is in it, also ignored files, or a file where a folder has to be. Git lists
    /// that as changes of their own, or not at all. So only what the same discard deletes anyway may be there. An empty folder is no loss.
    /// </summary>
    /// <param name="changes">All that is discarded.</param>
    /// <returns>Why nothing may be discarded, or null.</returns>
    private string? GetLossRefusal(IReadOnlyList<GitChangeEntry> changes)
    {
        var deleted = changes.Where(c => !c.IsTracked).Select(c => c.Path)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in changes.Where(c => c.IsTracked))
        {
            for (var end = change.Path.LastIndexOf('/'); end > 0 && parents.Add(change.Path[..end]); end = change.Path.LastIndexOf('/', end - 1))
            {
                if (!deleted.Contains(change.Path[..end]) && IsEntry(ExactPath(change.Path[..end])))
                    return LossRefusal(change.Path[..end], change.Path);
            }

            var place = new DirectoryInfo(ExactPath(change.Path));
            // A link there is the change itself.
            if (IsSubmodule(change) || !place.Exists || IsLink(place))
                continue;
            var pending = new Stack<(DirectoryInfo Folder, string Path)>([(place, change.Path)]);
            while (pending.TryPop(out var current))
            {
                if (GetEntries(current.Folder) is not { } entries)
                    return $"{current.Path}: This folder is in the place of {change.Path} and could not be read, so a file in it would not be seen. {NothingDiscarded} Allow access to it and try again.";
                foreach (var entry in entries)
                {
                    var path = current.Path + "/" + entry.Name;
                    if (entry is DirectoryInfo folder && !IsLink(folder))
                        pending.Push((folder, path));
                    else if (!deleted.Contains(path))
                        return LossRefusal(path, change.Path);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Whether Git has this as one entry and not as a folder: a file, or a link. A junction is a folder for Git for Windows; it always has the full path
    /// of its target.
    /// </summary>
    private static bool IsEntry(string fullPath) =>
        new FileInfo(fullPath) is { Exists: true }
        || new DirectoryInfo(fullPath) is { LinkTarget: { } target } && !(OperatingSystem.IsWindows() && Path.IsPathFullyQualified(target));

    private static string LossRefusal(string path, string restored) =>
        $"{path}: This is in the place of {restored}, and Git would delete it. {NothingDiscarded} Move it away and try again.";

    /// <param name="links">Gets each untracked link that leaves the repository, with a file behind it.</param>
    /// <returns>Why nothing may be discarded, or null.</returns>
    private string? FindUntrackedLinks(IReadOnlyList<GitChangeEntry> changes, Dictionary<string, string> links)
    {
        foreach (var change in OperatingSystem.IsWindows() ? changes : [])
        {
            if (GetReplacedRefusal(change) is { } refusal)
                return refusal;
            if (Reason(change.Path) is not { } reason)
                continue;
            if (change.IsTracked || FindLink(change.Path) is not { } link)
                return DiscardRefusal(change.Path, reason);
            links.TryAdd(link, change.Path);
        }

        return null;
    }

    /// <param name="removed">Gets each link that is gone.</param>
    private async Task<string?> RemoveLinksAsync(Dictionary<string, string> links, List<string> removed, CancellationToken cancellationToken)
    {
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
                {
                    Directory.Delete(FullPath(link), recursive: false);
                    removed.Add(link);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var gone = removed.Count > 0 ? $" Already removed, as a link only: {string.Join(", ", removed)}." : "";
                return $"The link {link} could not be removed. {ex.Message}{gone} No other change was discarded.";
            }
        }

        return null;
    }

    private static string StageRefusal(string path, string reason, string state) =>
        $"{path}: {reason} {state} Remove the link, or add it to .gitignore if its folder was never committed.";

    private static string DiscardRefusal(string path, string reason) =>
        $"{path}: {reason} {NothingDiscarded} {RemoveLink}";

    private string? GetReplacedRefusal(GitChangeEntry change)
    {
        var place = new DirectoryInfo(FullPath(change.Path));
        return change.IsTracked && place.Exists ? GetReplacedRefusal(place, change.Path, IsSubmodule(change), NothingDiscarded, RemoveLink) : null;
    }

    /// <summary>The mark is also there when only the last commit has a submodule in this place and a file is staged. That one is deleted.</summary>
    private static bool IsSubmodule(GitChangeEntry change) => change.IsSubmodule && change.WorktreeChange == GitChangeKind.Modified;

    /// <summary>
    /// A folder can be in the place of a file or link of the commit. Git deletes it with all that is in it before it writes the
    /// file, and on Windows it goes through a junction there. It lists only the file, and nothing of what is behind the link. So any
    /// such link refuses, wherever it leads.
    /// </summary>
    /// <param name="place">The folder that is there now.</param>
    /// <param name="path">The file or link of the commit.</param>
    /// <param name="isSubmodule">Git leaves the folder of a submodule alone. A link in its place only keeps the submodule from coming back.</param>
    private static string? GetReplacedRefusal(DirectoryInfo place, string path, bool isSubmodule, string nothing, string help)
    {
        if (isSubmodule)
        {
            return IsLink(place)
                ? $"{path}: This link to a folder is in the place of a submodule, and Git cannot put the submodule back there. {nothing} {help}"
                : null;
        }

        // Windows takes the dot or space at the end of a folder's name away, and looks into another folder, unless the path starts like this.
        var exact = place.FullName.StartsWith('\\') ? place : new DirectoryInfo(@"\\?\" + place.FullName);
        var pending = new Stack<(DirectoryInfo Folder, string Path)>([(exact, path)]);
        while (pending.TryPop(out var current))
        {
            if (IsLink(current.Folder))
                return $"{current.Path}: This link to a folder is in the place of {path}, and Git would delete what it leads to. {nothing} {help}";
            if (GetFolders(current.Folder) is not { } children)
                return $"{current.Path}: This folder is in the place of {path} and could not be read, so a link in it would not be seen. {nothing} Allow access to it and try again.";
            foreach (var child in children)
                pending.Push((child, current.Path + "/" + child.Name));
        }

        return null;
    }

    /// <summary>The folders in a folder; null when it cannot be read.</summary>
    private static DirectoryInfo[]? GetFolders(DirectoryInfo folder) => Read(folder.GetDirectories);

    /// <summary>What is in a folder; null when it cannot be read.</summary>
    private static FileSystemInfo[]? GetEntries(DirectoryInfo folder) => Read(folder.GetFileSystemInfos);

    private static T[]? Read<T>(Func<T[]> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string FullPath(string path) => Path.Combine(repoPath, path);

    /// <summary>For the disk as it is: Windows takes the dot or space at the end of a name away unless the path starts like this.</summary>
    private string ExactPath(string path)
    {
        var root = Path.GetFullPath(repoPath);
        return OperatingSystem.IsWindows() && !root.StartsWith('\\') ? @"\\?\" + Path.Combine(root, path).Replace('/', '\\') : Path.Combine(root, path);
    }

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

    private bool IsFolderLink(string path) => new DirectoryInfo(FullPath(path)) is { Exists: true } folder && IsLink(folder);

    private static bool IsLink(DirectoryInfo folder) => folder.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private async Task<(IReadOnlyList<GitChangeEntry> Changes, string? Error)> ListAsync(
        IReadOnlyList<string>? paths, CancellationToken cancellationToken, params string[] options)
    {
        var changes = new List<GitChangeEntry>();
        foreach (var batch in paths is null ? [[]] : GitPathspecStdinWriter.BuildBoundedBatches(paths))
        {
            var (exitCode, stdout, stderr) = await git(
                ["--no-optional-locks", "--literal-pathspecs", "status", "--porcelain=v2", "-z", "--untracked-files=all", .. options, "--", .. batch], cancellationToken);
            if (exitCode != 0)
                return ([], (stderr ?? stdout ?? "git status failed").Trim());
            changes.AddRange(GitPorcelainV2Parser.Parse(stdout).Changes.Where(c => c.IsChanged || c.IsConflicted));
        }

        return (changes, null);
    }
}
