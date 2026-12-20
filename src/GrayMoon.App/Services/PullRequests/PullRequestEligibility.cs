using GrayMoon.App.Services.GitHub;

namespace GrayMoon.App.Services.PullRequests;

/// <summary>Why a repository gets no pull request from Create PR (New Pull Request and <c>gm_pull_request_create</c>).</summary>
public enum PullRequestSkipReason
{
    /// <summary>The repository policy forbids it (a tag, a reference repository or a read only snapshot).</summary>
    NotAllowed,
    NotOnBranch,
    DefaultBranchUnknown,
    OnDefaultBranch,
    /// <summary>No commits beyond the base (the default branch, or in a Feature the commit it was created at).</summary>
    NothingToMerge,
    NotGitHub,
    PullRequestOpen,
}

/// <summary>
/// The facts Create PR decides on for one repository of the selected context. The page fills it from its row, MCP
/// from the stored context state, so both offer the same repositories.
/// </summary>
/// <param name="PolicyAllows">The policy allows <c>RepositoryOperation.CreatePullRequest</c> for this checkout.</param>
/// <param name="AheadOfBase">Commits ahead of the default branch; in a Feature, ahead of its parent branch.</param>
/// <param name="BranchPointCommit">A Feature's base commit (where its branch was created); null in the Workspace context.</param>
public sealed record PullRequestEligibilityFacts(
    bool PolicyAllows,
    string? BranchName,
    string? DefaultBranch,
    int? AheadOfBase,
    string? HeadCommit,
    string? BranchPointCommit,
    string? CloneUrl,
    bool HasOpenPullRequest);

/// <summary>The answer of <see cref="PullRequestEligibility.Check"/>: the GitHub owner and name when eligible, else the reason.</summary>
public sealed record PullRequestEligibilityResult(PullRequestSkipReason? Skip, string? Owner, string? RepositoryName)
{
    public bool IsEligible => Skip is null;
}

/// <summary>
/// The one rule for which repositories Create PR covers, used by the New Pull Request dialog and by
/// <c>gm_pull_request_create</c>: on a branch that is not the default branch, allowed by the policy, with commits to
/// merge, hosted on GitHub, and without an open pull request (in the repository or its upstream fork).
/// </summary>
public static class PullRequestEligibility
{
    public static PullRequestEligibilityResult Check(PullRequestEligibilityFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.PolicyAllows)
            return Skip(PullRequestSkipReason.NotAllowed);
        if (string.IsNullOrWhiteSpace(facts.BranchName))
            return Skip(PullRequestSkipReason.NotOnBranch);
        if (string.IsNullOrWhiteSpace(facts.DefaultBranch))
            return Skip(PullRequestSkipReason.DefaultBranchUnknown);
        if (string.Equals(facts.BranchName, facts.DefaultBranch, StringComparison.Ordinal))
            return Skip(PullRequestSkipReason.OnDefaultBranch);
        // A Feature compares with its parent branch (the ahead count is against it), or with the commit it was created at.
        if ((facts.AheadOfBase ?? 0) <= 0
            && (string.IsNullOrWhiteSpace(facts.BranchPointCommit)
                || string.IsNullOrWhiteSpace(facts.HeadCommit)
                || string.Equals(facts.HeadCommit.Trim(), facts.BranchPointCommit.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return Skip(PullRequestSkipReason.NothingToMerge);
        }
        if (!RepositoryUrlHelper.TryParseGitHubOwnerRepo(facts.CloneUrl, out var owner, out var repositoryName) || owner == null || repositoryName == null)
            return Skip(PullRequestSkipReason.NotGitHub);
        if (facts.HasOpenPullRequest)
            return Skip(PullRequestSkipReason.PullRequestOpen);
        return new PullRequestEligibilityResult(null, owner, repositoryName);
    }

    /// <summary>An open pull request in the cloned repository or in its upstream (fork) already covers the branch.</summary>
    public static bool HasOpenPullRequest(string? state, int? parentPullRequestNumber, string? parentState) =>
        string.Equals(state, "open", StringComparison.OrdinalIgnoreCase)
        || (parentPullRequestNumber.HasValue && string.Equals(parentState, "open", StringComparison.OrdinalIgnoreCase));

    /// <summary>The sentence a skipped repository is reported with.</summary>
    public static string Describe(PullRequestSkipReason reason) => reason switch
    {
        PullRequestSkipReason.NotAllowed => "Pull requests are not created for this repository (tag, reference repository or read only snapshot).",
        PullRequestSkipReason.NotOnBranch => "The repository is not on a branch in this context.",
        PullRequestSkipReason.DefaultBranchUnknown => "The default branch of the repository is not known yet.",
        PullRequestSkipReason.OnDefaultBranch => "The repository is on its default branch.",
        PullRequestSkipReason.NothingToMerge => "The branch has no commits beyond its base.",
        PullRequestSkipReason.NotGitHub => "The repository is not on GitHub.",
        PullRequestSkipReason.PullRequestOpen => "A pull request is already open for this branch.",
        _ => reason.ToString(),
    };

    private static PullRequestEligibilityResult Skip(PullRequestSkipReason reason) => new(reason, null, null);
}
