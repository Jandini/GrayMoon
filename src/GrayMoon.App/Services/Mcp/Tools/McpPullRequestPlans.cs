using GrayMoon.App.Data;
using GrayMoon.App.Services.PullRequests;
using GrayMoon.Application.Features;
using GrayMoon.Application.Repositories.Policy;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>One pull request the New Pull Request dialog would open: the repository, its GitHub identity, source and target.</summary>
public sealed record McpPlannedPullRequest(McpRepositoryRow Repository, string Owner, string Name, string HeadBranch, string BaseBranch);

/// <summary>A repository of the scope that needs no pull request, and why.</summary>
public sealed record McpPullRequestSkip(McpRepositoryRow Repository, string Reason, string Message);

/// <summary>The pull requests of a context, or the refusal that stops the call before anything is read or sent.</summary>
public sealed record McpPullRequestPlan(
    IReadOnlyList<McpPlannedPullRequest> Planned,
    IReadOnlyList<McpPullRequestSkip> Skipped,
    CallToolResult? Refusal)
{
    public static McpPullRequestPlan Refuse(CallToolResult refusal) => new([], [], refusal);
}

/// <summary>
/// The scope and the targets of the pull requests of one context, decided once for <c>gm_pull_request_create</c> and the
/// pull request overview of <c>gm_git_evidence</c>, so evidence describes exactly what create would open: every
/// repository the dialog offers (<see cref="PullRequestEligibility"/>, after the operation policy), or only the named
/// ones; each target the one the dialog preselects (<see cref="PullRequestBaseResolver"/>). A target that cannot be
/// resolved refuses the whole call with <c>ask_user</c>.
/// </summary>
public sealed class McpPullRequestPlans(
    McpContextReads reads,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceRepositoryOperationPolicy policy)
{
    /// <param name="refuseWhenNone">False for the wrap of a merge run: no pull request to open is an empty plan, not a refusal.</param>
    public async Task<McpPullRequestPlan> PlanAsync(McpContextRef context, IReadOnlyList<int>? selection, CancellationToken cancellationToken, bool refuseWhenNone = true)
    {
        IReadOnlyList<McpRepositoryRow> rows;
        if (selection is null)
            rows = await reads.LoadAsync(context, null, cancellationToken);
        else
        {
            var (selected, missing) = await McpChangesMutation.RowsAsync(reads, context, selection.Distinct().ToList(), cancellationToken);
            if (missing is not null)
                return McpPullRequestPlan.Refuse(missing);
            rows = selected!.Values.OrderBy(r => r.State?.DependencyLevel ?? int.MaxValue).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        var policyCheck = await policy.PartitionAsync(
            context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), RepositoryOperation.CreatePullRequest,
            rows.Select(r => r.RepositoryId).ToList(), cancellationToken: cancellationToken);
        var allowed = policyCheck.Eligible.ToHashSet();
        var policyMessages = policyCheck.Skipped.GroupBy(s => s.RepositoryId).ToDictionary(g => g.Key, g => g.First().Message);
        var eligible = new List<(McpRepositoryRow Row, string Owner, string Name)>();
        var skipped = new List<McpPullRequestSkip>();
        foreach (var row in rows)
        {
            var check = PullRequestEligibility.Check(Facts(row, allowed.Contains(row.RepositoryId)));
            if (check.IsEligible)
                eligible.Add((row, check.Owner!, check.RepositoryName!));
            else
                skipped.Add(new McpPullRequestSkip(row, check.Skip!.Value.ToString(),
                    check.Skip == PullRequestSkipReason.NotAllowed && policyMessages.TryGetValue(row.RepositoryId, out var why)
                        ? why
                        : PullRequestEligibility.Describe(check.Skip.Value)));
        }

        if (eligible.Count == 0 && !refuseWhenNone)
            return new McpPullRequestPlan([], skipped, null);
        if (eligible.Count == 0)
        {
            var reason = skipped.Count == 1 ? skipped[0].Reason : "NothingToCreate";
            return McpPullRequestPlan.Refuse(McpResult.Refused(reason, McpNextAction.None,
                skipped.Count == 1
                    ? $"{skipped[0].Repository.Name}: {skipped[0].Message} Nothing was sent."
                    : "No repository of this context needs a pull request. Nothing was sent.",
                new { skipped = Describe(skipped) }));
        }

        Dictionary<int, string> parents;
        Dictionary<int, List<string>> remotes;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            parents = await PullRequestBaseResolver.LoadParentBranchesAsync(
                db, context.ContextId, eligible.ToDictionary(e => e.Row.RepositoryId, e => e.Row.State?.BranchName), cancellationToken);
            remotes = await PullRequestBaseResolver.LoadRemoteBranchesAsync(
                db, context.Workspace.WorkspaceId, eligible.Select(e => e.Row.RepositoryId).ToList(), cancellationToken);
        }

        var planned = new List<McpPlannedPullRequest>();
        var problems = new List<(int RepositoryId, string Name, string Reason, string Message)>();
        foreach (var (row, owner, name) in eligible)
        {
            var head = row.State!.BranchName!;
            var remote = remotes.GetValueOrDefault(row.RepositoryId) ?? [];
            var choice = PullRequestBaseResolver.Choose(
                parents.GetValueOrDefault(row.RepositoryId), row.DefaultBranch, head,
                PullRequestBaseResolver.Candidates(remote, row.DefaultBranch), remoteBranchesKnown: remote.Count > 0);
            if (choice.Problem is { } problem)
                problems.Add((row.RepositoryId, row.Name, problem.ToString(), choice.Message!));
            else if (string.IsNullOrWhiteSpace(choice.BaseBranch) || string.Equals(choice.BaseBranch, head, StringComparison.OrdinalIgnoreCase))
                problems.Add((row.RepositoryId, row.Name, "BaseBranchUnknown", "There is no branch to open the pull request to."));
            else
                planned.Add(new McpPlannedPullRequest(row, owner, name, head, choice.BaseBranch));
        }

        if (problems.Count > 0)
        {
            var first = problems[0];
            return McpPullRequestPlan.Refuse(McpResult.Refused(first.Reason, McpNextAction.AskUser,
                (problems.Count == 1 ? string.Empty : $"{problems.Count} of {eligible.Count} pull requests have no base. ")
                + $"{first.Name}: {first.Message} Nothing was pushed or sent.",
                new { problems = problems.Select(p => new { repositoryId = p.RepositoryId, name = p.Name, reason = p.Reason, message = p.Message }) }));
        }

        return new McpPullRequestPlan(planned, skipped, null);
    }

    /// <summary>The facts the dialog decides on, from the stored state of the context and the policy's answer.</summary>
    private static PullRequestEligibilityFacts Facts(McpRepositoryRow row, bool policyAllows) =>
        new(
            PolicyAllows: policyAllows,
            BranchName: row.State?.BranchName,
            DefaultBranch: row.DefaultBranch,
            AheadOfBase: row.State?.DefaultBranchAheadCommits,
            HeadCommit: row.State?.HeadCommit,
            BranchPointCommit: row.BranchPointCommit,
            CloneUrl: row.CloneUrl,
            HasOpenPullRequest: PullRequestEligibility.HasOpenPullRequest(row.PullRequest?.State, row.PullRequest?.ParentNumber, row.PullRequest?.ParentState));

    public static object Describe(IReadOnlyList<McpPullRequestSkip> skipped) =>
        skipped.Select(s => new { repositoryId = s.Repository.RepositoryId, name = s.Repository.Name, reason = s.Reason, message = s.Message }).ToList();
}
