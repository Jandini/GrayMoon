using GrayMoon.App.Services.PullRequests;
using GrayMoon.Application;

namespace GrayMoon.App.Components.Modals;

/// <summary>Pure helpers for New PR target/base branch resolution (unit-tested without the Blazor host).</summary>
public static class NewPullRequestTargetBranch
{
    /// <summary>Remote short branch names suitable as GitHub PR bases (no local checkout mutation).</summary>
    public static IReadOnlyList<string> BuildBaseCandidates(WorkspaceBranchesSnapshot snapshot) =>
        PullRequestBaseResolver.Candidates(snapshot.RemoteBranches, snapshot.DefaultBranch);

    /// <summary>
    /// Target-branch state for one repository from persisted (cached) branch data. <paramref name="currentSelection"/> is the
    /// user's choice before a refresh; it is kept while it is still a valid base. <see cref="NewPrBranchResolution.NeedsRefresh"/>
    /// is true when no remote branches are persisted yet (never synced or refreshed), so the dialog fetches that repository in the
    /// background instead of every repository on open. The preselected base is <see cref="PullRequestBaseResolver.Choose"/>'s,
    /// the same rule <c>gm_pull_request_create</c> uses: when the parent branch is not on the remote nothing is preselected
    /// (never the default branch in its place) and <see cref="NewPrBranchResolution.Notice"/> asks the user to push it first.
    /// </summary>
    public static NewPrBranchResolution Resolve(NewPrTargetRepo target, WorkspaceBranchesSnapshot? snapshot, string? currentSelection = null)
    {
        if (snapshot is null)
            return new NewPrBranchResolution([], string.Empty, NeedsRefresh: true);

        var candidates = BuildBaseCandidates(snapshot);
        var remoteKnown = snapshot.RemoteBranches.Count > 0;
        var keep = !string.IsNullOrWhiteSpace(currentSelection)
                   && candidates.Any(c => string.Equals(c, currentSelection, StringComparison.OrdinalIgnoreCase))
                   && !string.Equals(currentSelection, target.HeadBranch, StringComparison.OrdinalIgnoreCase);
        if (keep)
            return new NewPrBranchResolution(candidates, currentSelection!, NeedsRefresh: !remoteKnown);

        var choice = PullRequestBaseResolver.Choose(target.ParentBranchName, target.DefaultBranch, target.HeadBranch, candidates, remoteKnown);
        return new NewPrBranchResolution(candidates, choice.BaseBranch ?? string.Empty, NeedsRefresh: !remoteKnown)
        {
            Notice = choice.Problem is null ? null : $"Push {choice.ParentBranch} first",
            NoticeDetail = choice.Message,
        };
    }

    /// <summary>
    /// The candidate to select when <paramref name="branch"/> is applied as the base, using that repository's own
    /// spelling. Null when it is missing, blank, or the head branch (a pull request cannot target its own head).
    /// </summary>
    public static string? BaseToApply(string? branch, string? headBranch, IReadOnlyList<string>? candidates)
    {
        if (string.IsNullOrWhiteSpace(branch) || candidates is null || candidates.Count == 0)
            return null;

        var wanted = branch.Trim();
        var match = candidates.FirstOrDefault(c => string.Equals(c, wanted, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(match))
            return null;
        if (string.Equals(match, headBranch, StringComparison.OrdinalIgnoreCase))
            return null;
        return match;
    }
}

/// <summary>Result of <see cref="NewPullRequestTargetBranch.Resolve"/>.</summary>
public sealed record NewPrBranchResolution(IReadOnlyList<string> Candidates, string SelectedBase, bool NeedsRefresh)
{
    /// <summary>Short request shown in place of a target when nothing is preselected ("Push develop first"); null when a base is selected.</summary>
    public string? Notice { get; init; }

    /// <summary>The full sentence behind <see cref="Notice"/> (the tooltip).</summary>
    public string? NoticeDetail { get; init; }
}
