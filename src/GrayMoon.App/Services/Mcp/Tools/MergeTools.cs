using GrayMoon.App.Models;
using GrayMoon.App.Services.Merging;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Merging;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

internal static class McpMerge
{
    /// <summary>
    /// The merge run of the Workspace context. It stays structural: after each wave its Sync of the special Workspace
    /// links the repositories the Workspace definition (<c>graymoon.json</c>) adds, imports its version files and
    /// records tag pins in it, and its Return to Default recomputes the Workspace state; all of that is Workspace-wide.
    /// </summary>
    public static OperationDescriptor Intent { get; } = new("merge.run", OperationRisk.Destructive, Structural: true, "Merging...");

    /// <summary>
    /// The merge run of a Feature: Update and Push of a level, the merges and a Sync of the Feature only. It returns
    /// nothing to the default branch and a Feature's Sync never touches the Workspace definition, so it locks only the
    /// Feature (triage 2026-12-17, #3).
    /// </summary>
    public static OperationDescriptor FeatureIntent { get; } = Intent with
    {
        Structural = false,
        ScopeReason = McpMutationStarts.ContextPublishScopeReason,
    };

    /// <summary>
    /// The descriptor of a merge run in <paramref name="context"/>. A wrap is structural in a Feature too: it pulls the
    /// main checkouts, updates and pushes them, and removes the Feature (decision 7).
    /// </summary>
    public static OperationDescriptor IntentOf(McpContextRef context, bool wrap = false) => context.IsWorkspace || wrap ? Intent : FeatureIntent;

    /// <summary>The lock of a merge run in <paramref name="context"/>: the whole Workspace for the Workspace context or a wrap, else the Feature.</summary>
    public static OperationScope ScopeOf(McpContextRef context, bool wrap = false) => McpMutationStarts.ScopeOf(context, IntentOf(context, wrap));

    /// <summary>Levels a wrap may merge: every one (the tool's maxWaves maximum).</summary>
    public const int WrapMaxWaves = 20;

    /// <summary>The wrap the person saw: the merge plan, the pull requests to open, the main checkouts and the follow-up.</summary>
    public static string WrapFingerprint(WrapPlan wrap) => McpApprovalGate.Hash(
    [
        Fingerprint(wrap.Merge),
        .. wrap.PullRequestsToOpen.OrderBy(p => p.RepositoryId).Select(p => string.Join("|", "open", p.RepositoryId, p.HeadBranch, p.BaseBranch)),
        .. wrap.BaseCheckouts.OrderBy(b => b.RepositoryId).Select(b => string.Join("|", "base", b.RepositoryId, b.BaseBranch)),
        $"update={wrap.UpdatesWorkspace}|remove={wrap.RemovesFeature}",
    ]);

    /// <summary>Merging, committing and pushing: the workflow needs every one of them.</summary>
    public const McpCapabilities Needed = McpCapabilities.Destructive | McpCapabilities.Commit | McpCapabilities.RemotePush;

    public static string Fingerprint(MergePlan plan) => McpApprovalGate.Hash(
        [.. plan.Targets.OrderBy(t => t.RepositoryId).Select(t => string.Join("|", t.RepositoryId, t.Level, t.PullRequestNumber, t.HeadCommit, t.State, t.ReturnsToDefault))]);

    public static CallToolResult? RefuseWithoutCapabilities(McpCaller caller) =>
        caller.Has(Needed)
            ? null
            : McpResult.Refused("CapabilityRequired", McpNextAction.AskUser,
                McpCapabilityPresets.MissingMessage("Merge (it merges, commits and pushes)", McpCapabilityPresets.MissingFor(caller, Needed)),
                new { missing = McpCapabilityPresets.MissingFor(caller, Needed) });

    /// <summary>What the run does to the checkouts, in the words the person and the agent read before the run.</summary>
    public static string Effects(bool isWorkspaceContext) => isWorkspaceContext
        ? "Merges one dependency level per wave, lowest first. Each wave: first the repositories at or below the level still on the merged branch with no pull request and no commits of their own (or a merged pull request) return to the default branch, so the level never pins their branch versions; then Update and Push of that level only (its pins move to the versions its merged producers have on the default branch, and the push waits until those packages exist), then waits until the CI of every pull request of the level is green (GitHub Actions) and tries each merge at its pushed head (a required review the person's GitHub access may override; a refusal stops the merge run), then the merged repositories and the level's others still on the merged branch return to the default branch like the merge dialog's Return To Default (checkout, pull, local branch deleted, and the remote branch of a merged pull request too). When nothing is left to merge, every other repository still on the merged branch returns too, lowest level first; with no open pull request at all the run is only that return. A return runs only where no commit can be lost; any other stops the run for a person. With returnToDefault false nothing returns and one level is merged. Stops at the first wave that does not update, push or merge completely, before a dependency commit on a default branch, or at a repository that gains commits without an open pull request."
        : "Merges one dependency level per wave, lowest first. Each wave: Update and Push of that level only in this Feature (the push waits until the packages of its merged producers exist), then waits until the CI of every pull request of the level is green (GitHub Actions) and tries each merge at its pushed head (a refusal stops the merge run), then refreshes the Feature. Deletes no branch or worktree; a repository set to delete merged branches on the provider does so on its own. Stops at the first wave that does not update, push or merge completely, before a dependency commit on a default branch, or at a repository that gains commits without an open pull request. Remove the Feature when it is done.";
}

/// <summary>
/// <c>gm_merge_plan</c>: the pull requests of a Feature or of the main checkouts in dependency waves, what blocks
/// them, and a request for a person's one authorization of the whole workflow (design 12.3.1). Changes nothing in any
/// repository. A plan with a repository that needs a pull request first requests nothing.
/// </summary>
public sealed class MergePlanTool(
    McpWorkspaceAccess access, IServiceScopeFactory scopeFactory, MergeAuthorizationStore authorizations) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_merge_plan",
        "Plan merge run",
        "Plan merging a context's pull requests in dependency waves, or wrap it up, for one person's authorization in GrayMoon. Changes nothing.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Enum("method", "Merge method.", ["merge", "squash", "rebase"], required: true),
            McpProperty.Integer("maxWaves", "Levels to merge, lowest first (1 = next only). Default 10.", minimum: 1, maximum: 20),
            McpProperty.Boolean("returnToDefault", "Workspace only. Default true; false merges one level."),
            McpProperty.Boolean("wrap", "Wrap up: open missing PRs, merge all, end on default, remove a Feature if safe. Omit maxWaves, returnToDefault.")),
        McpCapabilities.Destructive,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (McpMerge.RefuseWithoutCapabilities(call.Caller) is { } noCapability)
            return noCapability;

        var method = call.Arguments.StringOrNull("method") switch { "squash" => MergeMethod.Squash, "rebase" => MergeMethod.Rebase, _ => MergeMethod.Merge };
        var maxWaves = call.Arguments.IntOrNull("maxWaves") ?? MergeAuthorizationStore.DefaultMaxWaves;
        var contextId = new WorkspaceFeatureContextId(context!.ContextId);
        if (call.Arguments.BoolOrNull("wrap") == true)
        {
            if (call.Arguments.IntOrNull("maxWaves") is not null || call.Arguments.BoolOrNull("returnToDefault") is not null)
                return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "A wrap merges every level and ends on the default branch: leave maxWaves and returnToDefault out. Nothing was requested.");
            return await RequestWrapAsync(call, context, contextId, method, cancellationToken);
        }

        var returnToDefaultArgument = call.Arguments.BoolOrNull("returnToDefault");
        if (returnToDefaultArgument is not null && !context.IsWorkspace)
            return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "returnToDefault applies to the Workspace's main checkouts only; a Feature is never returned. Leave it out. Nothing was requested.");
        var returnToDefault = returnToDefaultArgument ?? true;
        if (context.IsWorkspace && !returnToDefault && maxWaves > 1)
            return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "Without returnToDefault the merged producers stay on the branch and the next level would pin their branch versions: pass maxWaves 1. Nothing was requested.");
        MergePlan plan;
        await using (var services = scopeFactory.CreateAsyncScope())
            plan = await services.ServiceProvider.GetRequiredService<IWorkspaceMergeOperations>().PlanAsync(context.Workspace.WorkspaceId, contextId, cancellationToken);
        if (plan.Refusal is not null)
            return McpResult.Refused("PlanUnavailable", McpNextAction.ListContexts, plan.Refusal);

        var targets = plan.Targets.Select(t => new
        {
            t.RepositoryId,
            Repository = t.RepositoryName,
            t.Level,
            t.Branch,
            PullRequest = t.PullRequestNumber,
            Head = t.HeadCommit,
            State = McpResult.Name(t.State),
            t.Reason,
            Uncommitted = t.UncommittedChanges > 0 ? t.UncommittedChanges : (int?)null,
            ReturnsToDefault = plan.IsWorkspaceContext && returnToDefault && t.ReturnsToDefault ? true : (bool?)null,
        }).ToList();
        if (plan.Uncommitted.Count > 0)
        {
            return McpResult.Refused("UncommittedChanges", McpNextAction.AskUser,
                $"{WorkspaceMergeOperations.UncommittedText(plan.Uncommitted)} on the merged branch; the run would push and switch it. "
                + "Ask the user before anything starts: commit them (gm_changes_commit), or they discard or move them. Then plan again. Nothing was requested.",
                new { Targets = targets });
        }

        var needPullRequests = plan.Targets.Where(t => t.State == MergeTargetState.NeedsPullRequest).ToList();
        if (needPullRequests.Count > 0)
        {
            return McpResult.Refused("NeedsPullRequest", McpNextAction.FixArguments,
                $"{string.Join(", ", needPullRequests.Select(t => t.RepositoryName))} has commits beyond the default branch on the merged branch but no open pull request; "
                + "a merge run would leave its default branch on old versions. Open the pull requests with gm_pull_request_create, then plan again. Nothing was requested.",
                new { Targets = targets });
        }

        var where = context.IsWorkspace ? "the main checkouts" : $"Feature {context.FeatureName}";
        if (!plan.CanRun || !plan.HasPullRequestsToMerge && !returnToDefault)
            return McpResult.Query(McpQueryState.NoMatch, McpCoverage.Complete, new { Message = $"No pull request in {where} is open and pushed; there is nothing to merge.", Targets = targets });

        // The main checkouts with no open pull request: the run only returns the repositories still on the branch to
        // the default branch, lowest level first, as the merge would at its end.
        if (!plan.HasPullRequestsToMerge)
            return await RequestReturnOnlyAsync(call, context, contextId, plan, method, maxWaves, targets, cancellationToken);

        var scope = plan.Targets.Where(t => t.State is MergeTargetState.Pending or MergeTargetState.Blocked).Select(t => t.RepositoryId).ToList();
        var byLevel = plan.Targets.Where(t => scope.Contains(t.RepositoryId)).GroupBy(t => t.Level).OrderBy(g => g.Key ?? int.MaxValue).ToList();
        // A wave is one dependency level: the run does the first maxWaves of them and leaves the rest open.
        var waves = byLevel.Take(maxWaves).Select((g, i) => new
        {
            Wave = i + 1,
            g.Key,
            Repositories = g.Select(t => t.RepositoryName).ToList(),
        }).ToList();
        var later = byLevel.Skip(maxWaves).Sum(g => g.Count());
        var levels = waves.Count == 1 ? $"level {waves[0].Key}" : $"levels {waves[0].Key} to {waves[^1].Key}";
        var summary = $"Merge {where} of {context.Workspace.Name}, {levels} ({waves.Count} waves, {waves.Sum(w => w.Repositories.Count)} pull requests, {method.ToString().ToLowerInvariant()}).";
        summary += " Each wave updates and pushes the dependencies of its level, waits for the packages and checks, then merges.";
        if (later > 0)
            summary += $" {later} pull requests of higher levels stay open for a later plan.";
        if (plan.IsWorkspaceContext && !returnToDefault)
            summary += " Return to Default is off: the merged repositories stay on their branch.";
        else if (plan.IsWorkspaceContext)
        {
            var branches = WorkspaceMergeOperations.MergedBranches(plan.Targets.Where(t => scope.Contains(t.RepositoryId)));
            summary += " Before each level's Update and Push, the repositories up to that level still on the branch with no pull request and no commits of their own return to the default branch.";
            summary += " Each merged level returns to the default branch like the merge dialog's Return To Default: local branches are deleted, and remote branches of merged pull requests too";
            summary += later > 0
                ? "."
                : $"; at the end every other repository still on {string.Join(", ", branches)} returns too, where no commit can be lost.";
        }
        var authorization = await authorizations.RequestAsync(call.Caller.GrantId, context.Workspace.WorkspaceId, contextId, scope, method, maxWaves, plan.IsWorkspaceContext && returnToDefault,
            McpMerge.Fingerprint(plan), summary, cancellationToken);

        return McpResult.ApprovalRequested(authorization.AuthorizationId, new
        {
            authorization.AuthorizationId,
            authorization.ExpiresAt,
            Method = method.ToString().ToLowerInvariant(),
            MaxWaves = maxWaves,
            ReturnToDefault = plan.IsWorkspaceContext && returnToDefault,
            Waves = waves.Select(w => new
            {
                w.Wave,
                Level = w.Key,
                Steps = plan.IsWorkspaceContext && returnToDefault
                    ? "update and push this level (waits for the packages of the merged levels), wait for checks, merge, return to default"
                    : "update and push this level (waits for the packages of the merged levels), wait for checks, merge",
                w.Repositories,
            }).ToList(),
            LaterPullRequests = later,
            Targets = targets,
            Effects = McpMerge.Effects(plan.IsWorkspaceContext),
            Lifetime = $"The person's authorization lasts {MergeAuthorizationStore.RunLifetime.TotalHours:0} hours and starts one run.",
            Message = "Show the waves to the user and tell them to authorize the merge run once in GrayMoon, on the Agents page. Call gm_merge_execute with the authorizationId now: the run waits for the decision and then needs no other approval. Follow it with gm_operation_status until it settles.",
        });
    }

    /// <summary>
    /// The wrap of a context (<see cref="WrapPlan"/>): GrayMoon decides every step from its state, the person authorizes
    /// the whole of it once, before anything runs.
    /// </summary>
    private async Task<CallToolResult> RequestWrapAsync(McpToolCall call, McpContextRef context, WorkspaceFeatureContextId contextId, MergeMethod method, CancellationToken cancellationToken)
    {
        WrapPlan wrap;
        await using (var services = scopeFactory.CreateAsyncScope())
            wrap = await services.ServiceProvider.GetRequiredService<IWorkspaceMergeOperations>().PlanWrapAsync(context.Workspace.WorkspaceId, contextId, cancellationToken);
        if (wrap.Refusal is not null)
            return McpResult.Refused("WrapUnavailable", McpNextAction.AskUser, wrap.Refusal);

        var scope = wrap.Scope;
        var byId = wrap.Merge.Targets.ToDictionary(t => t.RepositoryId);
        var levels = scope.Select(id => byId.TryGetValue(id, out var t) ? t.Level : wrap.PullRequestsToOpen.First(p => p.RepositoryId == id).Level)
            .Distinct().OrderBy(l => l ?? int.MaxValue).ToList();
        var steps = new List<string>();
        if (wrap.PullRequestsToOpen.Count > 0)
        {
            steps.Add($"Open {wrap.PullRequestsToOpen.Count} pull requests ({string.Join(", ", wrap.PullRequestsToOpen.Select(p => $"{p.RepositoryName} into {p.BaseBranch}"))}); "
                + "GrayMoon's pinned AI provider writes the title and description, and branches not pushed are pushed first.");
        }

        if (scope.Count > 0)
        {
            steps.Add($"Merge {scope.Count} pull requests ({method.ToString().ToLowerInvariant()}) one dependency level per wave, lowest first ({string.Join(", ", levels.Select(l => l is null ? "level unknown" : $"level {l}"))}): "
                + "each wave updates and pushes its level, waits for the packages and checks, then merges.");
        }

        var where = context.IsWorkspace ? "the main checkouts" : $"Feature {context.FeatureName}";
        if (wrap.Merge.IsWorkspaceContext)
        {
            steps.Add("Each merged level returns to the default branch like the merge dialog's Return To Default (local branches deleted, and remote branches of merged pull requests); "
                + "at the end every other repository still on the branch returns too, where no commit can be lost.");
        }
        else
        {
            steps.Add($"After each wave the main checkouts are pulled on the branch it merged into ({string.Join(", ", wrap.BaseCheckouts.Select(b => b.BaseBranch).Distinct(StringComparer.Ordinal))}), so the next level uses the merged versions.");
            if (wrap.UpdatesWorkspace)
                steps.Add($"At the end Update and Push of the main checkouts, so {string.Join(", ", wrap.BaseCheckouts.Where(b => !b.IsDefaultBranch).Select(b => b.BaseBranch).Distinct(StringComparer.Ordinal))} use the merged packages.");
            steps.Add($"Last, {where} is removed, with its pushed branches on the remote, only when nothing can be lost; otherwise it is kept and the reason named.");
        }

        var summary = $"Wrap up {where} of {context.Workspace.Name}: {string.Join(" ", steps.Select((s, i) => $"{i + 1}. {s}"))} The run stops at the first step that does not complete.";
        var authorization = await authorizations.RequestAsync(call.Caller.GrantId, context.Workspace.WorkspaceId, contextId, scope, method, McpMerge.WrapMaxWaves,
            returnToDefault: wrap.Merge.IsWorkspaceContext, McpMerge.WrapFingerprint(wrap), summary, cancellationToken, wrap: true);

        return McpResult.ApprovalRequested(authorization.AuthorizationId, new
        {
            authorization.AuthorizationId,
            authorization.ExpiresAt,
            Wrap = true,
            Method = method.ToString().ToLowerInvariant(),
            Steps = steps,
            PullRequestsToOpen = wrap.PullRequestsToOpen.Select(p => new { p.RepositoryId, Repository = p.RepositoryName, p.Level, Head = p.HeadBranch, Base = p.BaseBranch }).ToList(),
            Merges = wrap.Merge.Targets.Where(t => scope.Contains(t.RepositoryId)).Select(t => new { t.RepositoryId, Repository = t.RepositoryName, t.Level, PullRequest = t.PullRequestNumber, State = McpResult.Name(t.State), t.Reason }).ToList(),
            Lifetime = $"The person's authorization lasts {MergeAuthorizationStore.RunLifetime.TotalHours:0} hours and starts one run.",
            Message = "Show these steps to the user and tell them to authorize the wrap once in GrayMoon, on the Agents page. Call gm_merge_execute with the authorizationId now: the run waits for the decision and then needs no other approval. Follow it with gm_operation_status until it settles.",
        });
    }

    /// <summary>A plan of the main checkouts with no open pull request: one authorization for returning the branch, lowest level first.</summary>
    private async Task<CallToolResult> RequestReturnOnlyAsync(
        McpToolCall call, McpContextRef context, WorkspaceFeatureContextId contextId, MergePlan plan, MergeMethod method, int maxWaves, object targets, CancellationToken cancellationToken)
    {
        var returning = plan.Targets.Where(t => t.ReturnsToDefault).ToList();
        var levels = returning.GroupBy(t => t.Level).OrderBy(g => g.Key ?? int.MaxValue).Select(g => new
        {
            Level = g.Key,
            Repositories = g.Select(t => t.RepositoryName).ToList(),
        }).ToList();
        var summary = $"Return {returning.Count} repositories of the main checkouts of {context.Workspace.Name} on {string.Join(", ", plan.Branches.Order(StringComparer.Ordinal))} to the default branch, lowest level first. "
            + "No pull request is open, so nothing is merged or pushed. Like the merge dialog's Return To Default: local branches are deleted, where no commit can be lost.";
        var authorization = await authorizations.RequestAsync(call.Caller.GrantId, context.Workspace.WorkspaceId, contextId, [], method, maxWaves, returnToDefault: true,
            McpMerge.Fingerprint(plan), summary, cancellationToken);

        return McpResult.ApprovalRequested(authorization.AuthorizationId, new
        {
            authorization.AuthorizationId,
            authorization.ExpiresAt,
            ReturnToDefault = true,
            Waves = Array.Empty<object>(),
            Returns = levels,
            Targets = targets,
            Effects = McpMerge.Effects(isWorkspaceContext: true),
            Lifetime = $"The person's authorization lasts {MergeAuthorizationStore.RunLifetime.TotalHours:0} hours and starts one run.",
            Message = "No pull request is open: the run only returns these repositories to the default branch, lowest level first. Show them to the user and tell them to authorize it once in GrayMoon, on the Agents page. Call gm_merge_execute with the authorizationId now and follow it with gm_operation_status until it settles.",
        });
    }
}

/// <summary>
/// <c>gm_merge_execute</c>: the authorized run. Starts only for the grant and context the authorization was made
/// for, only once, and only while the plan is what the person saw. Merges stop as soon as the authorization is revoked
/// or expires; the authorization is closed when the run ends.
/// </summary>
public sealed class MergeExecuteTool(
    McpWorkspaceAccess access,
    McpOperations operations,
    MergeAuthorizationStore authorizations,
    IServiceScopeFactory scopeFactory,
    IWorkerBridge worker,
    McpGrantStore grants) : IMcpTool
{
    /// <summary>
    /// Checked before every wave: the authorization is still running, the client still has its access with every
    /// capability merge run needs, and the Workspace still lets agents use GrayMoon. Null while all hold.
    /// </summary>
    internal async Task<string?> CheckRunAllowedAsync(string authorizationId, int grantId, int workspaceId, CancellationToken cancellationToken)
    {
        if (await authorizations.CheckActiveAsync(authorizationId, cancellationToken) is { } inactive)
            return inactive;
        var grant = await grants.GetActiveAsync(grantId, cancellationToken);
        if (grant is null || !grant.Has(McpMerge.Needed))
            return "A person revoked or narrowed this client's access; nothing more is merged.";
        if (await access.GetAsync(workspaceId, cancellationToken) is null)
            return "The Workspace no longer lets AI agents use GrayMoon; nothing more is merged.";
        return null;
    }

    public McpToolDefinition Definition { get; } = new(
        "gm_merge_execute",
        "Run merge run",
        "Run an authorized merge run or wrap from gm_merge_plan, level by level. Follow with gm_operation_status.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.String("authorizationId", "The authorization id from gm_merge_plan. Waits for the person's decision.", required: true, maxLength: 64),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.Destructive,
        ReadOnly: false,
        Destructive: true,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (McpMerge.RefuseWithoutCapabilities(call.Caller) is { } noCapability)
            return noCapability;

        var authorizationId = call.Arguments.StringOrNull("authorizationId")!;
        var authorization = await authorizations.GetAsync(authorizationId, cancellationToken);
        if (authorization is null || authorization.GrantId != call.Caller.GrantId
            || authorization.WorkspaceId != context!.Workspace.WorkspaceId || authorization.ContextId != context.ContextId)
            return McpResult.Refused("AuthorizationNotFound", McpNextAction.FixArguments, "No merge authorization with this id was made for this client and context.");

        // A pending authorization does not hold the call: the run starts now and waits for the person's decision itself,
        // so the agent follows one operation instead of a tool call that a client may cancel before the person decides.
        // A Running one is that run: the same key returns its receipt.
        switch (authorization.State)
        {
            case MergeAuthorizationState.Denied:
                return McpResult.Refused("ApprovalDenied", McpNextAction.AskUser, "A person denied this merge run. Do not retry; ask the user.");
            case MergeAuthorizationState.Expired:
                return McpResult.Refused("AuthorizationExpired", McpNextAction.FixArguments, "The authorization expired. Plan again.");
            case MergeAuthorizationState.Revoked:
                return McpResult.Refused("AuthorizationRevoked", McpNextAction.AskUser, "A person revoked this authorization.");
            case MergeAuthorizationState.Closed:
                return McpResult.Refused("AuthorizationUsed", McpNextAction.CheckOperation, "This authorization already started a run. An authorization starts one run.");
        }

        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var workspaceId = context.Workspace.WorkspaceId;
        var contextId = new WorkspaceFeatureContextId(context.ContextId);
        // One operation per authorization, whatever key or wait a call passes: calling again follows the same run.
        var start = McpMutationStarts.Start(call, McpMerge.IntentOf(context, authorization.Wrap), McpMerge.ScopeOf(context, authorization.Wrap)) with
        {
            IdempotencyKey = $"authorization:{authorizationId}",
            ArgumentsFingerprint = McpApprovalGate.Hash([McpMerge.Intent.Intent, context.ContextId.ToString(System.Globalization.CultureInfo.InvariantCulture), authorizationId]),
        };
        return await operations.StartAsync(start, async (op, ct) =>
        {
            var started = await authorizations.TryStartAsync(authorizationId, call.Caller.GrantId, workspaceId, context.ContextId, ct);
            if (started == MergeStartResult.Pending)
            {
                op.ReportProgress("Waiting for a person to authorize the merge run in GrayMoon, on the Agents page.");
                await authorizations.WaitForDecisionAsync(authorizationId, MergeAuthorizationStore.RequestLifetime, ct);
                started = await authorizations.TryStartAsync(authorizationId, call.Caller.GrantId, workspaceId, context.ContextId, ct);
            }

            if (started != MergeStartResult.Started)
            {
                return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, started switch
                {
                    MergeStartResult.Denied => "A person denied this merge run. Nothing was merged; do not retry, ask the user.",
                    MergeStartResult.Pending or MergeStartResult.Expired => "Nobody authorized the merge run in time. Nothing was merged; plan again when the user asks.",
                    MergeStartResult.Revoked => "A person revoked this authorization. Nothing was merged.",
                    _ => "The authorization is no longer approved. Nothing was merged.",
                });
            }
            try
            {
                await using var services = scopeFactory.CreateAsyncScope();
                var merging = services.ServiceProvider.GetRequiredService<IWorkspaceMergeOperations>();
                var fingerprint = authorization.Wrap
                    ? McpMerge.WrapFingerprint(await merging.PlanWrapAsync(workspaceId, contextId, ct))
                    : McpMerge.Fingerprint(await merging.PlanAsync(workspaceId, contextId, ct));
                if (fingerprint != authorization.PlanFingerprint)
                    return new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
                        "ChangedSinceReview: the pull requests or heads changed since the person authorized the plan. Nothing was merged; plan again.");

                var result = await merging.RunAsync(
                    new MergeRun(workspaceId, contextId, authorization.RepositoryIds, authorization.Method, authorization.MaxWaves, authorization.ReturnToDefault,
                        token => CheckRunAllowedAsync(authorizationId, call.Caller.GrantId, workspaceId, token), authorization.Wrap),
                    op.ToOperationProgress(),
                    ct);
                return new OperationOutcomeReport(result.Status, result.Summary, result.Targets);
            }
            finally
            {
                await authorizations.CloseAsync(authorizationId, CancellationToken.None);
            }
        }, cancellationToken);
    }
}
