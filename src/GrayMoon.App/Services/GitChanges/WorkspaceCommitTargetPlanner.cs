namespace GrayMoon.App.Services.GitChanges;

/// <summary>What a workspace commit run commits, decided when the commit starts and not when the button was clicked.</summary>
/// <param name="Targets">Repositories to commit, as they are now.</param>
/// <param name="LeftOut">Repositories that are not committed, each with the reason to report.</param>
/// <param name="AddedSinceClick">Names of the targets that were not part of the click (they got changes afterwards).</param>
/// <param name="LeftForNextCommit">
/// Names of repositories that got changes after the click and are not committed, because the AI wrote the message for
/// the click's repositories only (null or empty when nothing was left).
/// </param>
public sealed record WorkspaceCommitTargetPlan(
    IReadOnlyList<WorkspaceGitChangesRepositoryView> Targets,
    IReadOnlyList<(WorkspaceGitChangesRepositoryView Repository, string Reason)> LeftOut,
    IReadOnlyList<string> AddedSinceClick,
    IReadOnlyList<string>? LeftForNextCommit = null);

/// <summary>
/// The click fixes the mode and what the user confirmed; the repositories are read again when the commit starts.
/// Between the two the user may answer the default-branch dialog and the AI may spend minutes on the message, and a
/// repository that got changes in that time used to be left uncommitted without a word.
/// </summary>
public static class WorkspaceCommitTargetPlanner
{
    /// <summary>The reason reported for a read-only repository that has changes the commit leaves alone.</summary>
    public const string ReferenceReason = "it is read only";

    /// <summary>The reason reported for a repository on a tag that has changes the commit leaves alone.</summary>
    public const string OnTagReason = "it is on a tag; checkout a branch to commit";

    /// <summary>
    /// Why the given repositories are left out, for a sentence: "read only", "on a tag" or "read only or on a tag".
    /// Every repository passed is <see cref="WorkspaceGitChangesRepositoryView.IsLocked"/>.
    /// </summary>
    public static string DescribeLocked(IReadOnlyCollection<WorkspaceGitChangesRepositoryView> locked)
    {
        var reference = locked.Any(repository => repository.IsReference);
        var onTag = locked.Any(repository => !repository.IsReference && repository.IsOnTag);
        return reference && onTag ? "read only or on a tag" : onTag ? "on a tag" : "read only";
    }

    /// <summary>The report for <see cref="WorkspaceCommitTargetPlan.LeftForNextCommit"/>, for the toast and the terminal.</summary>
    public static string DescribeLeftForNextCommit(IReadOnlyCollection<string> repositoryNames) =>
        repositoryNames.Count == 1
            ? $"{repositoryNames.First()} changed while the commit message was being written - left for the next commit."
            : $"{repositoryNames.Count} repositories changed while the commit message was being written - left for the next commit ({string.Join(", ", repositoryNames)}).";

    public static bool IsOnDefaultBranch(WorkspaceGitChangesRepositoryView repository) =>
        !string.IsNullOrWhiteSpace(repository.DefaultBranchName)
        && string.Equals(repository.BranchName, repository.DefaultBranchName, StringComparison.Ordinal);

    /// <param name="mode">The mode of the click.</param>
    /// <param name="atClick">The targets of the click. Those on their default branch were confirmed by the user.</param>
    /// <param name="current">Every repository of the context as persisted now.</param>
    /// <param name="messageWrittenForClick">
    /// True when the AI wrote the message for the click's repositories before the commit started. A repository that got
    /// changes in the meantime is then not committed under a message that does not describe it: it is named in
    /// <see cref="WorkspaceCommitTargetPlan.LeftForNextCommit"/> and its changes stay for the next commit.
    /// </param>
    public static WorkspaceCommitTargetPlan Plan(
        WorkspaceCommitMode mode,
        IReadOnlyList<WorkspaceGitChangesRepositoryView> atClick,
        IReadOnlyList<WorkspaceGitChangesRepositoryView> current,
        bool messageWrittenForClick = false)
    {
        var clickIds = atClick.Select(r => r.WorkspaceRepositoryId).ToHashSet();
        var confirmedOnDefaultBranch = atClick.Where(IsOnDefaultBranch).Select(r => r.WorkspaceRepositoryId).ToHashSet();
        var currentIds = current.Select(r => r.WorkspaceRepositoryId).ToHashSet();

        var targets = new List<WorkspaceGitChangesRepositoryView>();
        var leftOut = new List<(WorkspaceGitChangesRepositoryView, string)>();
        var added = new List<string>();
        var leftForNextCommit = new List<string>();

        foreach (var repository in current)
        {
            // A target of the click stays one even when its persisted counts are zero now: the Worker decides, and
            // "nothing to commit" comes back as a skip.
            var wasClicked = clickIds.Contains(repository.WorkspaceRepositoryId);
            if (!wasClicked && !WorkspaceCommitModeHelper.IsRepositoryTarget(mode, repository.StagedCount, repository.ChangedCount))
                continue;

            // The AI's message describes the click's repositories only: one that changed while it was written waits.
            if (!wasClicked && messageWrittenForClick)
            {
                leftForNextCommit.Add(repository.RepositoryName);
                continue;
            }

            // A read-only repository is never committed. It is named so its changes are not taken for committed.
            if (repository.IsReference)
            {
                leftOut.Add((repository, ReferenceReason));
                continue;
            }

            // Neither is a repository on a tag: there is no branch, and the commit would leave the tag behind.
            if (repository.IsOnTag)
            {
                leftOut.Add((repository, OnTagReason));
                continue;
            }

            // Never commit to a default branch the user did not confirm.
            if (IsOnDefaultBranch(repository) && !confirmedOnDefaultBranch.Contains(repository.WorkspaceRepositoryId))
            {
                leftOut.Add((repository, $"it is on its default branch ({repository.DefaultBranchName}) and that was not confirmed for this commit; commit again to include it"));
                continue;
            }

            targets.Add(repository);
            if (!wasClicked)
                added.Add(repository.RepositoryName);
        }

        foreach (var repository in atClick.Where(r => !currentIds.Contains(r.WorkspaceRepositoryId)))
            leftOut.Add((repository, "it is no longer part of this context"));

        return new WorkspaceCommitTargetPlan(targets, leftOut, added, leftForNextCommit);
    }
}
