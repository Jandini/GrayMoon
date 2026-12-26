using GrayMoon.App.Models;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.BranchHistory;

/// <summary>Where one commit stands in the range it was read with.</summary>
public sealed record PlacedCommit(GitHistoryCommit Commit, int Ordinal, int? SpineIndex, string? MergedBySha, BranchHistoryCommitFlags Flags);

/// <summary>
/// Derives the playback line of a range from the parents of its commits. The line is the first-parent chain from HEAD
/// while it stays inside the range; every step on it is a change from one real tree to the next. The commits a merge
/// brought in hang on that merge.
/// </summary>
/// <param name="AnchorSha">See <see cref="WorkspaceGitContextBranchHistory.AnchorSha"/>.</param>
/// <param name="Commits">Oldest first.</param>
public sealed record BranchHistoryLayout(string? AnchorSha, int SpineCount, IReadOnlyList<PlacedCommit> Commits)
{
    /// <param name="commits">Newest first, children before their parents, as the Worker lists them.</param>
    public static BranchHistoryLayout Create(GitBranchHistory history, IReadOnlyList<GitHistoryCommit> commits)
    {
        if (commits.Count == 0)
            return new BranchHistoryLayout(history.HeadSha, 0, []);

        var bySha = commits.ToDictionary(c => c.Sha, StringComparer.Ordinal);
        var boundary = history.ShallowBoundaryShas.ToHashSet(StringComparer.Ordinal);
        var integration = history.IntegrationMergeShas.ToHashSet(StringComparer.Ordinal);

        var spine = new List<GitHistoryCommit>();
        string? anchor = null;
        for (var commit = bySha.GetValueOrDefault(history.HeadSha!); commit is not null; commit = anchor is null ? null : bySha.GetValueOrDefault(anchor))
        {
            spine.Add(commit);
            if (boundary.Contains(commit.Sha))
            {
                // What it changed is not known, so playback cannot show it as a step: it starts from its tree.
                anchor = commit.Sha;
                break;
            }

            anchor = commit.Parents.Count > 0 ? commit.Parents[0] : null;
        }

        spine.Reverse();
        var first = boundary.Contains(spine[0].Sha) ? 0 : 1;
        var spineIndex = spine.Select((commit, i) => (commit.Sha, Index: i + first)).ToDictionary(s => s.Sha, s => s.Index, StringComparer.Ordinal);

        // Oldest merge first, so a commit that several merges can reach belongs to the one that brought it in.
        var mergedBy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var merge in spine.Where(c => c.Parents.Count > 1))
        {
            var open = new Stack<string>(merge.Parents.Skip(1));
            while (open.TryPop(out var sha))
            {
                if (spineIndex.ContainsKey(sha) || !bySha.TryGetValue(sha, out var side) || !mergedBy.TryAdd(sha, merge.Sha))
                    continue;
                foreach (var parent in side.Parents)
                    open.Push(parent);
            }
        }

        var placed = commits
            .Select((commit, i) => new PlacedCommit(
                commit,
                commits.Count - i,
                spineIndex.TryGetValue(commit.Sha, out var index) ? index : null,
                mergedBy.GetValueOrDefault(commit.Sha),
                (commit.Parents.Count > 1 ? BranchHistoryCommitFlags.IsMerge : 0)
                | (integration.Contains(commit.Sha) ? BranchHistoryCommitFlags.IsIntegration : 0)
                | (boundary.Contains(commit.Sha) ? BranchHistoryCommitFlags.IsShallowBoundary : 0)))
            .Reverse()
            .ToList();
        return new BranchHistoryLayout(anchor, spine.Count - (1 - first), placed);
    }
}
