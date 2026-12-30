using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The rules of the Feature removal that ends a Feature's complete merge run or wrap, or that is the whole run of a
/// Feature with nothing left to merge (<c>gm_merge</c>). Agents have no other way to remove a Feature, and a person
/// authorizes each one; everything else about removing a Feature is a person's work in GrayMoon.
/// </summary>
internal static class FeatureRemoval
{
    /// <summary>
    /// Whether the removal deletes the remote Feature branches, by the Remove dialog's rule: ticked when any repository's
    /// Feature branch was pushed (<see cref="RemoveFeatureRepositoryPlan.HasRemoteFeatureBranchToDelete"/>). The person
    /// who authorizes the run reads it in the plan.
    /// </summary>
    public static bool RemoteChoice(RemoveFeaturePlan plan) => plan.Repositories.Any(r => r.HasRemoteFeatureBranchToDelete);

    /// <summary>
    /// The risks of a removal by <c>gm_merge</c>, the same at the end of a merge run or wrap and for a leftover Feature. A
    /// merged pull request speaks only for the commit it merged: the repository may have been worked in since, and the
    /// removal also deletes the remote branch. So the branch must be that commit
    /// (<see cref="RemoveFeatureRepositoryPlan.NeedsForceDeleteAuthorization"/>, what the Remove dialog asks a person
    /// about), the worktree must be on it, a pull request must not be open, and a count that is missing is not zero.
    /// </summary>
    public static IReadOnlyList<string> Risks(RemoveFeatureRepositoryPlan r, bool pullRequestStatusUnknown) =>
        [.. Read(r, pullRequestStatusUnknown).Select(risk => risk.Text)];

    /// <summary>The repositories with a risk, each with its risks and their kinds.</summary>
    public static IReadOnlyList<LeftoverFeatureRisk> Risks(RemoveFeaturePlan plan) =>
        [.. plan.Repositories
            .Select(r => (r.RepositoryName, r.Changes, Risks: Read(r, plan.PullRequestStatusUnknown)))
            .Where(r => r.Risks.Count > 0)
            .Select(r => new LeftoverFeatureRisk(r.RepositoryName, [.. r.Risks.Select(risk => risk.Text)],
                r.Risks.Aggregate(FeatureRemovalRiskKinds.None, (all, risk) => all | risk.Kind)) { Changes = r.Changes })];

    private static List<(string Text, FeatureRemovalRiskKinds Kind)> Read(RemoveFeatureRepositoryPlan r, bool pullRequestStatusUnknown)
    {
        var risks = new List<(string Text, FeatureRemovalRiskKinds Kind)>();
        void Add(string text, FeatureRemovalRiskKinds kind = FeatureRemovalRiskKinds.Other) => risks.Add((text, kind));

        var merged = r.PullRequestMerged == true;
        var open = !merged && string.Equals(r.PullRequestState, "open", StringComparison.OrdinalIgnoreCase);
        var ownCommits = !merged && r.HasOwnCommitsNotOnDefault;
        // Commits a push or a pull request takes care of. Without a branch, or without GitHub's answer, that is not known.
        var commits = r.FeatureBranchName is null || pullRequestStatusUnknown ? FeatureRemovalRiskKinds.Other
            : open ? FeatureRemovalRiskKinds.PullRequestOpen
            : ownCommits ? FeatureRemovalRiskKinds.NeedsPullRequest
            : FeatureRemovalRiskKinds.Other;

        if (r.WorktreeStatusUnknown) Add("status unknown", FeatureRemovalRiskKinds.CanPass);
        if (r.HasUncommittedChanges || r.HasStagedChanges) Add($"uncommitted changes [{r.Changes?.Describe() ?? "the review could not name the files"}]", FeatureRemovalRiskKinds.Uncommitted
            | (r.IsReferenceSnapshot || r.FeatureBranchName is null ? FeatureRemovalRiskKinds.NotToCommit : FeatureRemovalRiskKinds.None));
        if (r.HasConflicts) Add("conflicts or an unfinished merge, rebase, revert or bisect", FeatureRemovalRiskKinds.Uncommitted | FeatureRemovalRiskKinds.NotToCommit);
        if (r.OutgoingCommits is > 0) Add($"{r.OutgoingCommits} unpushed commits", commits);
        if (ownCommits) Add($"{r.AheadOfDefault} commits not on the default branch", commits);
        // Without a branch nothing else speaks for commits added there, so a count that is missing is not zero.
        if (!merged && r.AheadOfDefault is null && (r.IsReferenceSnapshot || r.IsPinnedToTag) && !r.IsUnchangedDetachedCheckout)
            Add("commits not on the default branch could not be counted", FeatureRemovalRiskKinds.CanPass);
        if (r.IsLocked) Add("worktree locked");
        // Nothing below is known when the worktree could not be read.
        if (r.WorktreeStatusUnknown)
            return risks;

        // Only a repository with a Feature branch can be off it; a folder that is gone is on no other branch.
        if (r.IsOffFeatureBranch && r.WorktreeExists) Add("not on the Feature branch");
        if (open) Add($"pull request {r.PullRequestNumber} is open", commits);
        if (!ownCommits && r.NeedsForceDeleteAuthorization(pullRequestStatusUnknown))
        {
            Add(pullRequestStatusUnknown ? "GitHub did not answer whether its commits are merged"
                : merged ? $"{r.FeatureBranchName} is not at the commit its pull request merged"
                : $"{r.EffectiveAheadOfDefault} commits on {r.FeatureBranchName} that are not on the default branch",
                pullRequestStatusUnknown ? FeatureRemovalRiskKinds.CanPass : FeatureRemovalRiskKinds.Other);
        }

        if (r.HasLocalFeatureBranchToDelete && r.FeatureBranchAheadOfDefault is null && !r.LocalBranchCoveredByMergedPullRequest)
            Add("commits not on the default branch could not be counted", FeatureRemovalRiskKinds.CanPass);
        return risks;
    }

    public static OperationOutcomeReport ToReport(OperationResult result)
    {
        // What a removal did is in its outcome: one target per repository, with a step for each thing it was to remove.
        var targets = (result.Outcome?.Targets ?? [])
            .Where(t => t.Status is not (OperationOutcomeStatus.Succeeded or OperationOutcomeStatus.NoOp or OperationOutcomeStatus.Skipped))
            .Select(t => new OperationTargetResult(t.Target.Name, t.Status, Describe(t)))
            .ToList();
        if (!result.Success)
            return new OperationOutcomeReport(OperationOutcomeStatus.Failed, result.Error ?? "The removal did not complete.", targets);
        if (targets.Count > 0)
            return new OperationOutcomeReport(OperationOutcomeStatus.Partial, "The Feature was removed in part; what git kept is listed.", targets);
        return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, "The Feature was removed.", targets);
    }

    private static string Describe(OperationTargetOutcome target) =>
        string.Join(" ", target.Steps
            .Where(s => s.Status is not (OperationOutcomeStatus.Succeeded or OperationOutcomeStatus.NoOp or OperationOutcomeStatus.Skipped))
            .Select(s => s.Message ?? $"{s.Step}: {s.ReasonCode}."));
}
