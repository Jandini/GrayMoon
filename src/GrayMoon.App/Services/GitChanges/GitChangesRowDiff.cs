using GrayMoon.App.Models;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>What git says about a changed path: every stored column except the key, the owner and the stamp of the file.</summary>
internal readonly record struct GitChangesRow(
    string Path,
    string? OriginalPath,
    GitChangeKind IndexChange,
    GitChangeKind WorktreeChange,
    bool IsTracked,
    bool IsConflicted,
    bool IsSubmodule,
    string? IndexId)
{
    public static GitChangesRow Of(GitChangeEntry entry) =>
        new(entry.Path, entry.OriginalPath, entry.IndexChange, entry.WorktreeChange, entry.IsTracked, entry.IsConflicted, entry.IsSubmodule, entry.IndexId);

    public WorkspaceGitContextChangeEntry ToContextEntry(int contextId, int workspaceRepositoryId, GitFileStamp? stamp) => new()
    {
        WorkspaceFeatureContextId = contextId,
        WorkspaceRepositoryId = workspaceRepositoryId,
        Path = Path,
        OriginalPath = OriginalPath,
        IndexChange = IndexChange,
        WorktreeChange = WorktreeChange,
        IsTracked = IsTracked,
        IsConflicted = IsConflicted,
        IsSubmodule = IsSubmodule,
        IndexId = IndexId,
        FileWriteTicks = stamp?.WriteTicks,
        FileLength = stamp?.Length,
    };

    public WorkspaceGitChangeEntry ToLegacyEntry(int workspaceRepositoryId) => new()
    {
        WorkspaceRepositoryId = workspaceRepositoryId,
        Path = Path,
        OriginalPath = OriginalPath,
        IndexChange = IndexChange,
        WorktreeChange = WorktreeChange,
        IsTracked = IsTracked,
        IsConflicted = IsConflicted,
        IsSubmodule = IsSubmodule,
    };
}

internal sealed record StoredGitChangesRow(int Id, GitChangesRow Row, GitFileStamp? Stamp);

/// <summary>
/// What has to be written so the stored rows become the rows of a snapshot. A row that git describes in another way is one removed and
/// one added; a file that was only saved again keeps its row and gets the new stamp.
/// </summary>
internal sealed record GitChangesRowDiff(
    IReadOnlyList<int> RemovedIds,
    IReadOnlyList<(GitChangesRow Row, GitFileStamp? Stamp)> Added,
    IReadOnlyList<(int Id, GitFileStamp? Stamp)> Saved)
{
    public bool IsEmpty => RemovedIds.Count == 0 && Added.Count == 0 && Saved.Count == 0;

    /// <summary>
    /// Compares whole rows, not paths, and counts equal ones: git can report one path twice (deleted in the index,
    /// untracked on disk), and two rows in the snapshot stay two rows in the table.
    /// </summary>
    public static GitChangesRowDiff Compute(IReadOnlyCollection<StoredGitChangesRow> stored, IReadOnlyCollection<(GitChangesRow Row, GitFileStamp? Stamp)> snapshot)
    {
        var unmatched = new Dictionary<GitChangesRow, Stack<StoredGitChangesRow>>(stored.Count);
        foreach (var row in stored)
        {
            if (!unmatched.TryGetValue(row.Row, out var same))
                unmatched[row.Row] = same = new Stack<StoredGitChangesRow>(1);
            same.Push(row);
        }

        var added = new List<(GitChangesRow, GitFileStamp?)>();
        var saved = new List<(int, GitFileStamp?)>();
        foreach (var file in snapshot)
        {
            if (!unmatched.TryGetValue(file.Row, out var same) || !same.TryPop(out var row))
                added.Add(file);
            else if (row.Stamp != file.Stamp)
                saved.Add((row.Id, file.Stamp));
        }

        return new GitChangesRowDiff([.. unmatched.Values.SelectMany(same => same.Select(row => row.Id))], added, saved);
    }
}
