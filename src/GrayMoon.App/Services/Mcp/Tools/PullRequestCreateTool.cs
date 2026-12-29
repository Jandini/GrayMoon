using GrayMoon.App.Data;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.PullRequests;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application;
using GrayMoon.App.Services.Merging;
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
    McpOperations operations,
    IServiceScopeFactory scopeFactory,
    IWorkerBridge worker,
    McpPullRequestPlans plans,
    McpPullRequestOpener opener) : IMcpTool
{
    public const int MaxPullRequests = 50;

    public static OperationDescriptor Intent { get; } = new("pull-request.create", OperationRisk.Remote, Structural: false, "Creating pull requests...",
        McpMutationStarts.ContextPublishScopeReason);

    public McpToolDefinition Definition { get; } = new(
        "gm_pull_request_create",
        "Create pull requests",
        "Create PR for a context in one operation, as the New Pull Request dialog: every repository with commits to merge and no open pull request (or only repositoryIds), each to the base GrayMoon resolves (its parent branch, else the default branch), one title and body for all. Omit title and body: GrayMoon's pinned AI provider writes them. Unpushed branches are pushed first. Never force-pushes or merges; safe to repeat.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.IntegerArray("repositoryIds", "Only these repositories. Omit for every eligible repository.", maxItems: 200),
            McpProperty.String("title", "One title for all. With body only: made from the branch name.", maxLength: 256),
            McpProperty.String("body", "One description (Markdown) for all.", maxLength: 20000),
            McpProperty.Boolean("draft", "Open as drafts."),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs)
            .AcceptingLegacy(McpChangesMutation.LegacyRepositoryId),
        McpCapabilities.RemotePush,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var start = McpMutationStarts.Start(call, Intent, McpMutationStarts.ScopeOf(context!, Intent), context, McpCapabilities.RemotePush);
        if (await operations.RefuseUnlessAuthorizedAsync(start, start.Needed, "Opening pull requests (it pushes)", cancellationToken) is { } notAuthorized)
            return notAuthorized;

        var selection = call.Arguments.IntListOrNull("repositoryIds");
        if (call.Arguments.Has("repositoryId"))
        {
            if (selection is not null)
                return McpResult.Refused("ScopeConflict", McpNextAction.FixArguments, "Name the repositories in repositoryIds only.");
            selection = [call.Arguments.Int("repositoryId")];
        }
        if (selection is { Count: 0 })
            return McpResult.Refused("EmptySelection", McpNextAction.FixArguments, "repositoryIds is empty: name at least one repository, or omit it for every eligible repository. Nothing was sent.");

        if (await access.RefuseWhileNeedsRepairAsync(context!, cancellationToken) is { } needsRepair)
            return needsRepair;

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

        var givenTitle = call.Arguments.StringOrNull("title")?.Trim() is { Length: > 0 } given ? given : null;
        var givenBody = call.Arguments.StringOrNull("body") is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
        var draft = call.Arguments.BoolOrNull("draft") == true;

        // Neither given: GrayMoon writes the text with the provider a person pinned, as a wrap does, at no agent tokens.
        // Without a usable one the call is refused; a title made from the branch name is never a silent replacement.
        string? providerId = null;
        var title = givenTitle;
        if (givenTitle is null && givenBody is null)
        {
            if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorkerForText)
                return noWorkerForText;
            await using var services = scopeFactory.CreateAsyncScope();
            (providerId, var noProvider) = await MergeWrapSteps.PinnedProviderAsync(
                services.ServiceProvider.GetRequiredService<IWorkspaceAiGenerationOperations>(), context!.Workspace.WorkspaceId, cancellationToken);
            if (providerId is null)
            {
                return McpResult.Refused("NoAiProvider", McpNextAction.FixArguments,
                    $"{noProvider} Pass a title and body, or ask the user to pin a provider. Nothing was sent.");
            }
        }
        else
        {
            title ??= PullRequestTitleHelper.BuildDefaultTitle(scopePlan.Planned[0].Repository.State!.BranchName);
            if (string.IsNullOrWhiteSpace(title))
                return McpResult.Refused("TitleRequired", McpNextAction.FixArguments, "No title could be made from the branch name. Pass a title.");
        }

        if (scopePlan.Planned.Any(p => McpPullRequestOpener.NeedsPush(p.Repository)) && McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        return await operations.StartAsync(start, async (op, ct) =>
        {
            var (useTitle, useBody) = (title, givenBody);
            if (providerId is not null)
            {
                op.ReportProgress("Writing the pull request text...");
                await using var services = scopeFactory.CreateAsyncScope();
                var written = await services.ServiceProvider.GetRequiredService<IWorkspaceAiGenerationOperations>().GeneratePullRequestTextAsync(
                    new AiPullRequestScope(context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId),
                        [.. scopePlan.Planned.Select(p => new AiPullRequestRepository(p.Repository.RepositoryId, p.HeadBranch, p.BaseBranch))]),
                    providerId, ct);
                if (written.Value is null)
                {
                    return new OperationOutcomeReport(OperationOutcomeStatus.Failed,
                        $"GrayMoon could not write the pull request text: {(written.Failure?.Message ?? "no text came back").TrimEnd('.', ' ')}. Nothing was pushed or sent. Try again, or pass a title and body.",
                        scopePlan.Planned.Select(p => new OperationTargetResult(p.Repository.Name, OperationOutcomeStatus.Failed, "Nothing was pushed or sent.")).ToList());
                }

                (useTitle, useBody) = (written.Value.Title, written.Value.Description);
            }

            var opening = await opener.OpenAsync(context!, scopePlan.Planned, useTitle!, useBody, draft, op.ReportProgress, ct);
            var targets = opening.Targets.ToList();
            var summary = opening.Single ? opening.Summary : opening.Summary + (skipped.Count > 0 ? $"; {skipped.Count} other repositories need none" : string.Empty) + ".";
            var status = opening.Status;
            // The repositories that need no pull request are reported too, each with its reason.
            targets.AddRange(skipped.Select(s => new OperationTargetResult(s.Repository.Name, OperationOutcomeStatus.Skipped, $"{s.Reason}: {s.Message}")));
            return new OperationOutcomeReport(status, summary, targets);
        }, cancellationToken);
    }
}
