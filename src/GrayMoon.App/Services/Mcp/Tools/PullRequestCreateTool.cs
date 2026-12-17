using GrayMoon.App.Data;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.PullRequests;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.Application.Ai;
using GrayMoon.Common.Ai;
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
    McpPullRequestPlans plans,
    McpEvidenceSnapshots snapshots) : IMcpTool
{
    public const int MaxPullRequests = 50;

    public static OperationDescriptor Intent { get; } = new("pull-request.create", OperationRisk.Remote, Structural: false, "Creating pull requests...",
        McpMutationStarts.ContextPublishScopeReason);

    public McpToolDefinition Definition { get; } = new(
        "gm_pull_request_create",
        "Create pull requests",
        "Create PR for a context in one operation, as the New Pull Request dialog: every repository with commits to merge and no open pull request (or only repositoryIds), each to the base GrayMoon resolves (its parent branch, else the default branch), one title and body for all. Unpushed branches are pushed first. Never force-pushes or merges; safe to repeat.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for every eligible repository.", maxItems: 200),
            McpProperty.String("title", "One title for all; default: made from the branch name, as the dialog does.", maxLength: 256),
            McpProperty.String("body", "One description (Markdown) for all.", maxLength: 20000),
            McpProperty.Boolean("draft", "Open as drafts."),
            McpProperty.String("evidenceId", "Overview the text is from.", maxLength: 40),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs)
            .AcceptingLegacy(McpChangesMutation.LegacyRepositoryId),
        McpCapabilities.RemotePush,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    private sealed record Planned(McpRepositoryRow Repository, CreatePullRequestRequest Request);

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

        // The dialog's eligibility, then the dialog's base. The whole batch is checked first: a base that cannot be
        // resolved refuses the call, and nothing is pushed or sent.
        var scopePlan = await plans.PlanAsync(context!, selection, cancellationToken);
        if (scopePlan.Refusal is { } planRefusal)
            return planRefusal;
        var skipped = scopePlan.Skipped;
        if (scopePlan.Planned.Count > MaxPullRequests)
        {
            return McpResult.Refused("TooManyRepositories", McpNextAction.FixArguments,
                $"{scopePlan.Planned.Count} repositories need a pull request; at most {MaxPullRequests} per call. Name them in repositoryIds.");
        }

        // Bound to evidence: the pull requests are exactly the ones the evidence describes, and their commits have not
        // moved since. Checked here and again under the lock, before anything is pushed or sent.
        var evidenceId = call.Arguments.StringOrNull("evidenceId")?.Trim();
        McpEvidenceSnapshot? evidence = null;
        if (!string.IsNullOrEmpty(evidenceId))
        {
            var (snapshot, lookup) = snapshots.Get(evidenceId, context!.Workspace.WorkspaceId, context.ContextId);
            if (lookup == McpEvidenceLookup.Expired)
                return McpResult.Refused("EvidenceExpired", McpNextAction.FixArguments, "This evidence is no longer kept. Ask gm_git_evidence for a new overview, or omit evidenceId. Nothing was sent.");
            if (lookup == McpEvidenceLookup.ScopeMismatch || !SameComparison(snapshot!, scopePlan.Planned))
                return McpResult.Refused("EvidenceScopeMismatch", McpNextAction.FixArguments, "The evidence describes other pull requests than this call would open. Ask for a new overview with the same repositories. Nothing was sent.");
            if (await StaleEvidenceAsync(snapshot!, context, cancellationToken) is { } stale)
                return stale;
            evidence = snapshot;
        }

        var title = call.Arguments.StringOrNull("title")?.Trim() is { Length: > 0 } given
            ? given
            : PullRequestTitleHelper.BuildDefaultTitle(scopePlan.Planned[0].Repository.State!.BranchName);
        if (string.IsNullOrWhiteSpace(title))
            return McpResult.Refused("TitleRequired", McpNextAction.FixArguments, "No title could be made from the branch name. Pass a title.");
        var body = call.Arguments.StringOrNull("body") is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
        var draft = call.Arguments.BoolOrNull("draft") == true;

        var planned = scopePlan.Planned.Select(p => new Planned(p.Repository, new CreatePullRequestRequest
        {
            RepositoryId = p.Repository.RepositoryId,
            Owner = p.Owner,
            RepositoryName = p.Name,
            HeadBranch = p.HeadBranch,
            BaseBranch = p.BaseBranch,
            Title = title,
            Body = body,
            IsDraft = draft,
        })).ToList();

        if (planned.Any(p => NeedsPush(p.Repository)) && McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var start = McpMutationStarts.Start(call, Intent, McpMutationStarts.ScopeOf(context!, Intent));
        return await operations.StartAsync(start, async (op, ct) =>
        {
            // The evidence the text was written from is checked once more under the lock, before any push: when a branch
            // moved in between, nothing is pushed or sent.
            if (evidence is not null && await StaleEvidenceAsync(evidence, context!, ct) is not null)
            {
                return new OperationOutcomeReport(OperationOutcomeStatus.Failed,
                    "EvidenceStale: a branch moved since the evidence was read, so the text may not describe it. Nothing was pushed or sent.",
                    planned.Select(p => new OperationTargetResult(p.Repository.Name, OperationOutcomeStatus.Failed, "EvidenceStale: nothing was pushed or sent.")).ToList());
            }

            // Read again under the lock: what was checked may have moved, and a pull request may exist by now.
            var current = (await reads.LoadAsync(context!, planned.Select(p => p.Repository.RepositoryId).ToList(), ct)).ToDictionary(r => r.RepositoryId);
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
            var contextId = new WorkspaceFeatureContextId(context!.ContextId);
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

    private static bool NeedsPush(McpRepositoryRow row) =>
        row.State is { } state && (state.BranchHasUpstream != true || state.OutgoingCommits > 0);

    /// <summary>The evidence describes exactly these pull requests: the same repositories, sources and targets.</summary>
    internal static bool SameComparison(McpEvidenceSnapshot evidence, IReadOnlyList<McpPlannedPullRequest> planned) =>
        evidence.Commits.Count == planned.Count
        && planned.All(p => evidence.Commits.Any(c => c.RepositoryId == p.Repository.RepositoryId
                                                       && string.Equals(c.HeadBranch, p.HeadBranch, StringComparison.Ordinal)
                                                       && string.Equals(c.BaseBranch, p.BaseBranch, StringComparison.Ordinal)));

    /// <summary>
    /// Reads the commits of the evidence's comparison again (discovery only when nothing moved) and refuses when any
    /// source or target commit differs from the ones the evidence was read between.
    /// </summary>
    private async Task<CallToolResult?> StaleEvidenceAsync(McpEvidenceSnapshot evidence, McpContextRef context, CancellationToken cancellationToken)
    {
        var scope = new AiPullRequestScope(
            context.Workspace.WorkspaceId,
            new WorkspaceFeatureContextId(context.ContextId),
            evidence.Commits.Select(c => new AiPullRequestRepository(c.RepositoryId, c.HeadBranch, c.BaseBranch)).ToList());
        await using var services = scopeFactory.CreateAsyncScope();
        var now = await services.ServiceProvider.GetRequiredService<IWorkspaceAiGenerationOperations>()
            .PreparePullRequestEvidenceAsync(scope, progress: null, cancellationToken);
        if (now.Failure is { Kind: AiGenerationErrorKind.WorkerUnavailable } unavailable)
            return McpResult.Refused("WorkerUnavailable", McpNextAction.StartWorker, unavailable.Message + " The evidence could not be checked. Nothing was sent.");
        if (now.Failure is not null || !string.Equals(now.Fingerprint, evidence.Fingerprint, StringComparison.Ordinal))
            return McpResult.Refused("EvidenceStale", McpNextAction.FixArguments,
                "A branch moved since the evidence was read, so the text may not describe it. Ask gm_git_evidence for a new overview and write the text again. Nothing was sent.");
        return null;
    }
}
