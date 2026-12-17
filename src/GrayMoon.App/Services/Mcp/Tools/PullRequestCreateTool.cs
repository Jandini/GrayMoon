using GrayMoon.App.Data;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.PullRequests;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_pull_request_create</c>: Create PR of the Repositories page for a whole context in one operation, through the
/// batch <see cref="IWorkspacePullRequestOperations.CreateAsync"/> New Pull Request uses, with the dialog's defaults:
/// every repository the dialog offers (<see cref="PullRequestEligibility"/>), or only <c>repositoryIds</c>; each base is
/// the one the dialog preselects (<see cref="PullRequestBaseResolver"/>), never a name the caller picks; one title (the
/// dialog's default title when none is given) and one body for every pull request; branches that are not pushed are
/// pushed first, as Push &amp; Create does. A parent branch that is not on the remote refuses the call with
/// <c>ask_user</c> before anything is pushed or sent. Inside the admitted operation the stored state is read again: a
/// repository that already has an open pull request is skipped, so a retry after a partial success never opens a second one.
/// </summary>
public sealed class PullRequestCreateTool(
    McpWorkspaceAccess access,
    McpContextReads reads,
    McpOperations operations,
    IServiceScopeFactory scopeFactory,
    IWorkerBridge worker,
    IDbContextFactory<AppDbContext> dbContextFactory,
    IWorkspaceRepositoryOperationPolicy policy) : IMcpTool
{
    public const int MaxPullRequests = 50;

    public static OperationDescriptor Intent { get; } = new("pull-request.create", OperationRisk.Remote, Structural: false, "Creating pull requests...",
        McpMutationStarts.ContextPublishScopeReason);

    public McpToolDefinition Definition { get; } = new(
        "gm_pull_request_create",
        "Create pull requests",
        "Create PR for a context in one operation, as the New Pull Request dialog: every repository with commits to merge and no open pull request (or only repositoryIds), each to the base GrayMoon resolves (the parent branch it was created from, else the default branch), one title and body for all. Unpushed branches are pushed first. Never force-pushes; merges nothing; safe to repeat.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for every eligible repository.", maxItems: 200),
            McpProperty.String("title", "One title for all; default: made from the branch name, as the dialog does.", maxLength: 256),
            McpProperty.String("body", "One description (Markdown) for all.", maxLength: 20000),
            McpProperty.Boolean("draft", "Open as drafts."),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs)
            .AcceptingLegacy(McpChangesMutation.LegacyRepositoryId),
        McpCapabilities.RemotePush,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    private sealed record Planned(McpRepositoryRow Repository, CreatePullRequestRequest Request);

    private sealed record Skip(McpRepositoryRow Repository, string Reason, string Message);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;

        var selection = call.Arguments.IntListOrNull("repositoryIds");
        if (call.Arguments.Has("repositoryId"))
        {
            if (selection is not null)
                return McpResult.Refused("ScopeConflict", McpNextAction.FixArguments, "Name the repositories in repositoryIds only.");
            selection = [call.Arguments.Int("repositoryId")];
        }
        if (selection is { Count: 0 })
            return McpResult.Refused("EmptySelection", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository, or omit it for every eligible repository. Nothing was sent.");

        IReadOnlyList<McpRepositoryRow> rows;
        if (selection is null)
            rows = await reads.LoadAsync(context!, null, cancellationToken);
        else
        {
            var (selected, missing) = await McpChangesMutation.RowsAsync(reads, context!, selection.Distinct().ToList(), cancellationToken);
            if (missing is not null)
                return missing;
            rows = selected!.Values.OrderBy(r => r.State?.DependencyLevel ?? int.MaxValue).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // The dialog's eligibility, then the dialog's base. The whole batch is checked first: a base that cannot be
        // resolved refuses the call, and nothing is pushed or sent.
        var policyCheck = await policy.PartitionAsync(
            context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), RepositoryOperation.CreatePullRequest,
            rows.Select(r => r.RepositoryId).ToList(), cancellationToken: cancellationToken);
        var allowed = policyCheck.Eligible.ToHashSet();
        var policyMessages = policyCheck.Skipped.GroupBy(s => s.RepositoryId).ToDictionary(g => g.Key, g => g.First().Message);
        var eligible = new List<(McpRepositoryRow Row, string Owner, string Name)>();
        var skipped = new List<Skip>();
        foreach (var row in rows)
        {
            var check = PullRequestEligibility.Check(Facts(row, allowed.Contains(row.RepositoryId)));
            if (check.IsEligible)
                eligible.Add((row, check.Owner!, check.RepositoryName!));
            else
                skipped.Add(new Skip(row, check.Skip!.Value.ToString(),
                    check.Skip == PullRequestSkipReason.NotAllowed && policyMessages.TryGetValue(row.RepositoryId, out var why)
                        ? why
                        : PullRequestEligibility.Describe(check.Skip.Value)));
        }

        if (eligible.Count == 0)
        {
            var reason = skipped.Count == 1 ? skipped[0].Reason : "NothingToCreate";
            return McpResult.Refused(reason, McpNextAction.None,
                skipped.Count == 1
                    ? $"{skipped[0].Repository.Name}: {skipped[0].Message} Nothing was sent."
                    : "No repository of this context needs a pull request. Nothing was sent.",
                new { skipped = Describe(skipped) });
        }
        if (eligible.Count > MaxPullRequests)
        {
            return McpResult.Refused("TooManyRepositories", McpNextAction.FixArguments,
                $"{eligible.Count} repositories need a pull request; at most {MaxPullRequests} per call. Name them in repositoryIds.");
        }

        Dictionary<int, string> parents;
        Dictionary<int, List<string>> remotes;
        await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
        {
            parents = await PullRequestBaseResolver.LoadParentBranchesAsync(
                db, context!.ContextId, eligible.ToDictionary(e => e.Row.RepositoryId, e => e.Row.State?.BranchName), cancellationToken);
            remotes = await PullRequestBaseResolver.LoadRemoteBranchesAsync(
                db, context.Workspace.WorkspaceId, eligible.Select(e => e.Row.RepositoryId).ToList(), cancellationToken);
        }

        var title = call.Arguments.StringOrNull("title")?.Trim() is { Length: > 0 } given
            ? given
            : PullRequestTitleHelper.BuildDefaultTitle(eligible[0].Row.State!.BranchName);
        if (string.IsNullOrWhiteSpace(title))
            return McpResult.Refused("TitleRequired", McpNextAction.FixArguments, "No title could be made from the branch name. Pass a title.");
        var body = call.Arguments.StringOrNull("body") is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
        var draft = call.Arguments.BoolOrNull("draft") == true;

        var planned = new List<Planned>();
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
            {
                planned.Add(new Planned(row, new CreatePullRequestRequest
                {
                    RepositoryId = row.RepositoryId,
                    Owner = owner,
                    RepositoryName = name,
                    HeadBranch = head,
                    BaseBranch = choice.BaseBranch,
                    Title = title,
                    Body = body,
                    IsDraft = draft,
                }));
            }
        }

        if (problems.Count > 0)
        {
            var first = problems[0];
            return McpResult.Refused(first.Reason, McpNextAction.AskUser,
                (problems.Count == 1 ? string.Empty : $"{problems.Count} of {eligible.Count} pull requests have no base. ")
                + $"{first.Name}: {first.Message} Nothing was pushed or sent.",
                new { problems = problems.Select(p => new { repositoryId = p.RepositoryId, name = p.Name, reason = p.Reason, message = p.Message }) });
        }

        if (planned.Any(p => NeedsPush(p.Repository)) && McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var start = McpMutationStarts.Start(call, Intent, McpMutationStarts.ScopeOf(context!, Intent));
        return await operations.StartAsync(start, async (op, ct) =>
        {
            // Read again under the lock: what was checked may have moved, and a pull request may exist by now.
            var current = (await reads.LoadAsync(context, planned.Select(p => p.Repository.RepositoryId).ToList(), ct)).ToDictionary(r => r.RepositoryId);
            var targets = new List<OperationTargetResult>();
            var send = new List<Planned>();
            foreach (var plan in planned)
            {
                current.TryGetValue(plan.Repository.RepositoryId, out var now);
                if (now?.PullRequest is { Number: { } number } existing && string.Equals(existing.State, "open", StringComparison.OrdinalIgnoreCase))
                    targets.Add(new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Skipped, $"Pull request #{number} is already open: {existing.Url}"));
                else if (now?.State?.BranchName != plan.Request.HeadBranch)
                    targets.Add(new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Failed, "The branch changed since the request was checked. Nothing was sent for this repository."));
                else
                    send.Add(plan);
            }

            await using var scope = scopeFactory.CreateAsyncScope();
            var contextId = new WorkspaceFeatureContextId(context.ContextId);
            var pushed = new HashSet<int>();
            if (send.Any(p => NeedsPush(current[p.Repository.RepositoryId])))
            {
                // Push & Create: the branches that are not pushed, or have commits to push, go first, as the dialog does.
                var push = scope.ServiceProvider.GetRequiredService<IWorkspacePushOperations>();
                var toPush = await push.GetRepositoryIdsNeedingPushAsync(
                    context.Workspace.WorkspaceId, contextId, send.Select(p => p.Repository.RepositoryId).ToHashSet(), ct);
                if (toPush.Count > 0)
                {
                    op.ReportProgress(toPush.Count == 1 ? "Pushing 1 repository..." : $"Pushing {toPush.Count} repositories...");
                    var progress = new SynchronousOperationProgress(p => op.ReportProgress(p.Message));
                    var result = await push.PushAsync(context.Workspace.WorkspaceId, contextId, toPush, synchronizedPush: false,
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase), progress, cancellationToken: ct);
                    var errors = result.RepoErrors ?? new Dictionary<int, string>();
                    foreach (var plan in send.Where(p => toPush.Contains(p.Repository.RepositoryId)).ToList())
                    {
                        var id = plan.Repository.RepositoryId;
                        // A push-wide failure that names no repository cannot tell which branches reached the remote.
                        var error = errors.GetValueOrDefault(id) ?? (!result.Success && errors.Count == 0 ? result.Error ?? "The push failed." : null);
                        if (error is null)
                        {
                            pushed.Add(id);
                            continue;
                        }

                        targets.Add(new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Failed, $"The push failed, so no pull request was opened: {error}"));
                        send.Remove(plan);
                    }
                }
            }

            if (send.Count > 0)
            {
                op.ReportProgress(send.Count == 1 ? "Creating 1 pull request..." : $"Creating {send.Count} pull requests...");
                var pullRequests = scope.ServiceProvider.GetRequiredService<IWorkspacePullRequestOperations>();
                var results = await pullRequests.CreateAsync(context.Workspace.WorkspaceId, send.Select(p => p.Request).ToList(), null, ct, contextId);
                foreach (var plan in send)
                {
                    var result = results.FirstOrDefault(r => r.RepositoryId == plan.Repository.RepositoryId);
                    var into = $"into {plan.Request.BaseBranch}" + (pushed.Contains(plan.Repository.RepositoryId) ? ", branch pushed first" : string.Empty);
                    targets.Add(result is null
                        ? new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Unknown, $"No result came back for this repository ({into}); check the provider before trying again.")
                        : result.Success
                            ? new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Succeeded, $"#{result.PullRequestNumber} {result.PullRequestUrl} ({into})")
                            : new OperationTargetResult(plan.Repository.Name, OperationOutcomeStatus.Failed, $"{result.ErrorMessage ?? "The pull request was not created."} ({into})"));
                }
            }

            var attempted = targets.Count;
            var opened = targets.Count(t => t.Status == OperationOutcomeStatus.Succeeded);
            var alreadyOpen = targets.Count(t => t.Status == OperationOutcomeStatus.Skipped);
            var status = opened + alreadyOpen == attempted ? OperationOutcomeStatus.Succeeded
                : targets.Any(t => t.Status == OperationOutcomeStatus.Unknown) ? OperationOutcomeStatus.Unknown
                : opened + alreadyOpen == 0 ? OperationOutcomeStatus.Failed
                : OperationOutcomeStatus.Partial;
            var summary = attempted == 1 && opened == 1
                ? $"Pull request opened: {targets[0].Message}"
                : $"Opened {opened} of {attempted} pull requests"
                  + (alreadyOpen > 0 ? $"; {alreadyOpen} already open" : string.Empty)
                  + (skipped.Count > 0 ? $"; {skipped.Count} other repositories need none" : string.Empty) + ".";
            // The repositories that need no pull request are reported too, each with its reason.
            targets.AddRange(skipped.Select(s => new OperationTargetResult(s.Repository.Name, OperationOutcomeStatus.Skipped, $"{s.Reason}: {s.Message}")));
            return new OperationOutcomeReport(status, summary, targets);
        }, cancellationToken);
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

    private static bool NeedsPush(McpRepositoryRow row) =>
        row.State is { } state && (state.BranchHasUpstream != true || state.OutgoingCommits > 0);

    private static object Describe(IReadOnlyList<Skip> skipped) =>
        skipped.Select(s => new { repositoryId = s.Repository.RepositoryId, name = s.Repository.Name, reason = s.Reason, message = s.Message }).ToList();
}
