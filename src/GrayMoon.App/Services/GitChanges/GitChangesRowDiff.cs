using GrayMoon.App.Models;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>Every stored column of a change row except its key and owner: two rows with equal values are the same row.</summary>
internal readonly record struct GitChangesRow(
    string Path,
    string? OriginalPath,
    GitChangeKind IndexChange,
    GitChangeKind WorktreeChange,
    bool IsTracked,
    bool IsConflicted,
    bool IsSubmodule)
{
    public static GitChangesRow Of(GitChangeEntry entry) =>
        new(entry.Path, entry.OriginalPath, entry.IndexChange, entry.WorktreeChange, entry.IsTracked, entry.IsConflicted, entry.IsSubmodule);

    public WorkspaceGitContextChangeEntry ToContextEntry(int contextId, int workspaceRepositoryId) => new()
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

internal sealed record StoredGitChangesRow(int Id, GitChangesRow Row);

/// <summary>What has to be written so the stored rows become the rows of a snapshot. A changed row is one removed and one added.</summary>
internal sealed record GitChangesRowDiff(IReadOnlyList<int> RemovedIds, IReadOnlyList<GitChangesRow> Added)
{
    /// <summary>
    /// Compares whole rows, not paths, and counts equal ones: git can report one path twice (deleted in the index,
    /// untracked on disk), and two rows in the snapshot stay two rows in the table.
    /// </summary>
    public static GitChangesRowDiff Compute(IReadOnlyCollection<StoredGitChangesRow> stored, IReadOnlyCollection<GitChangesRow> snapshot)
    {
        var unmatched = new Dictionary<GitChangesRow, Stack<int>>(stored.Count);
        foreach (var row in stored)
        {
            if (!unmatched.TryGetValue(row.Row, out var ids))
                unmatched[row.Row] = ids = new Stack<int>(1);
            ids.Push(row.Id);
        }

        var added = new List<GitChangesRow>();
        foreach (var row in snapshot)
        {
            if (!unmatched.TryGetValue(row, out var ids) || !ids.TryPop(out _))
                added.Add(row);
        }

        return new GitChangesRowDiff([.. unmatched.Values.SelectMany(ids => ids)], added);
    }
}
