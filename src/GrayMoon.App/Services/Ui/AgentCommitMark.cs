using GrayMoon.App.Services.Queries;

namespace GrayMoon.App.Services.Ui;

/// <summary>
/// The mark of one repository in one context: the agent commits at the top of its branch, each one directly on the one
/// before. The first one lies on a commit that had nothing to push, so no other commit is below them.
/// </summary>
/// <param name="HeadCommit">The full SHA of the last agent commit.</param>
/// <param name="OutgoingCommits">How many agent commits there are.</param>
public sealed record AgentCommitMark(string HeadCommit, int OutgoingCommits)
{
    /// <summary>
    /// True when every commit to push of the repository is an agent commit: the mark is for the stored last commit, and
    /// the stored count is not more than the marked one. An unknown value never counts as covered.
    /// </summary>
    public static bool Covers(WorkspaceRepositoryLinkListItemDto link) =>
        link.AgentHeadCommit is { } marked
        && string.Equals(marked, link.VersionHeadCommit, StringComparison.Ordinal)
        && link.OutgoingCommits <= link.AgentOutgoingCommits;

    /// <summary>
    /// The mark after an agent commit, or null for none. <paramref name="stored"/> is the state from before the commit, and
    /// <paramref name="parentSha"/> the parent the Worker read from the new commit. The commit starts a new run on a stored
    /// last commit that had nothing to push, or continues the marked one, also when the hook of the commit before is late.
    /// </summary>
    public static AgentCommitMark? After(WorkspaceRepositoryLinkListItemDto? stored, string commitSha, string? parentSha)
    {
        if (stored is null || parentSha is null)
            return null;
        if (string.Equals(parentSha, stored.VersionHeadCommit, StringComparison.Ordinal) && stored.OutgoingCommits == 0)
            return new AgentCommitMark(commitSha, 1);
        return string.Equals(parentSha, stored.AgentHeadCommit, StringComparison.Ordinal) && stored.AgentOutgoingCommits is { } count
            ? new AgentCommitMark(commitSha, count + 1)
            : null;
    }
}
