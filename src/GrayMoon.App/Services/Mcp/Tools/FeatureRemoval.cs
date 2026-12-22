using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The rules of the Feature removal that ends a Feature's complete merge run or wrap (<c>gm_merge</c>). Agents have no other way to
/// remove a Feature: a person removes or repairs one in GrayMoon.
/// </summary>
internal static class FeatureRemoval
{
    /// <summary>
    /// Whether the removal deletes the remote Feature branches, by the Remove dialog's rule: ticked when any repository's
    /// Feature branch was pushed (<see cref="RemoveFeatureRepositoryPlan.HasRemoteFeatureBranchToDelete"/>). The person
    /// who authorizes the run reads it in the plan.
    /// </summary>
    public static bool RemoteChoice(RemoveFeaturePlan plan) => plan.Repositories.Any(r => r.HasRemoteFeatureBranchToDelete);

    public static IReadOnlyList<string> Risks(RemoveFeatureRepositoryPlan r)
    {
        var risks = new List<string>();
        if (r.WorktreeStatusUnknown) risks.Add("status unknown");
        if (r.HasUncommittedChanges || r.HasStagedChanges) risks.Add("uncommitted changes");
        if (r.HasConflicts) risks.Add("conflicts");
        if (r.OutgoingCommits is > 0) risks.Add($"{r.OutgoingCommits} unpushed commits");
        if (r.PullRequestMerged != true && r.HasOwnCommitsNotOnDefault) risks.Add($"{r.AheadOfDefault} commits not on the default branch");
        // Without a branch nothing else speaks for commits added there, so a count that is missing is not zero.
        if (r.PullRequestMerged != true && r.AheadOfDefault is null && (r.IsReferenceSnapshot || r.IsPinnedToTag) && !r.IsUnchangedDetachedCheckout)
            risks.Add("commits not on the default branch could not be counted");
        if (r.IsLocked) risks.Add("worktree locked");
        return risks;
    }

    public static OperationOutcomeReport ToReport(OperationResult result, RemoveFeaturePlan plan)
    {
        var names = plan.Repositories.ToDictionary(r => r.WorkspaceRepositoryId, r => r.RepositoryName);
        var targets = (result.RepoErrors ?? new Dictionary<int, string>())
            .Select(e => new OperationTargetResult(names.GetValueOrDefault(e.Key, $"repository {e.Key}"), OperationOutcomeStatus.Failed, e.Value))
            .ToList();
        if (!result.Success)
            return new OperationOutcomeReport(OperationOutcomeStatus.Failed, result.Error ?? "The removal did not complete.", targets);
        if (result.Outcome?.Status is OperationOutcomeStatus.Partial || targets.Count > 0)
            return new OperationOutcomeReport(OperationOutcomeStatus.Partial, "The Feature was removed in part; what git kept is listed.", targets);
        return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, "The Feature was removed.", targets);
    }
}
