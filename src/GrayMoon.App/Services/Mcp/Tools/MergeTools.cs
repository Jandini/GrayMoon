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
    /// The merge run of a Feature: Update and Push of a level, the merges, a Sync of the Feature only and, when nothing is
    /// left to merge, the Feature's removal. It returns nothing to the default branch, a Feature's Sync never touches the
    /// Workspace definition, and the removal goes through the queue of the Remove dialog, which takes no lock, so it
    /// locks only the Feature (triage 2026-12-17, #3).
    /// </summary>
    public static OperationDescriptor FeatureIntent { get; } = Intent with
    {
        Structural = false,
        ScopeReason = McpMutationStarts.ContextPublishScopeReason,
    };

    /// <summary>
    /// The descriptor of a merge run in <paramref name="context"/>. A wrap is structural in a Feature too: it pulls the
    /// main checkouts, and updates and pushes them (decision 7).
    /// </summary>
    public static OperationDescriptor IntentOf(McpContextRef context, bool wrap = false) => context.IsWorkspace || wrap ? Intent : FeatureIntent;

    /// <summary>The lock of a merge run in <paramref name="context"/>: the whole Workspace for the Workspace context or a wrap, else the Feature.</summary>
    public static OperationScope ScopeOf(McpContextRef context, bool wrap = false) => McpMutationStarts.ScopeOf(context, IntentOf(context, wrap));

    /// <summary>Levels a wrap may merge: every one (the tool's maxWaves maximum).</summary>
    public const int WrapMaxWaves = 20;

    /// <summary>How many differences a refused run names; the log has all of them.</summary>
    public const int DifferencesShown = 8;

    public static string Lifetime => $"The person's authorization lasts {MergeAuthorizationStore.RunLifetime.TotalHours:0} hours and starts one run.";

    public const string AuthorizeText =
        "Tell the user to authorize the run once in GrayMoon, on the Agents page: the operation waits for the decision and then needs no other approval. Follow it with gm_operation until it settles.";

    /// <summary>The method the caller named; null when each repository uses its own default.</summary>
    public static MergeMethod? RequestedMethod(McpArguments arguments) => arguments.StringOrNull("method") switch
    {
        "squash" => MergeMethod.Squash,
        "rebase" => MergeMethod.Rebase,
        "merge" => MergeMethod.Merge,
        _ => null,
    };

    /// <summary>The pull requests a run merges: every open one, whether it can merge now or not yet.</summary>
    public static IEnumerable<MergeTarget> ScopeOf(MergePlan plan) =>
        plan.Targets.Where(t => t.State is MergeTargetState.Pending or MergeTargetState.Blocked);

    /// <summary>
    /// What the person authorizes, one fact per line (<c>id|repository|field|value</c>): the pull requests in scope with
    /// their level, number, head and method, and the repositories the run returns to the default branch. A repository the
    /// run does not touch is not part of it: the run plans again before every wave and checks each return again, so a
    /// change there cannot make the run unsafe. <paramref name="removesFeature"/>: the run ends with the Feature's removal.
    /// </summary>
    public static IReadOnlyList<string> PlanLines(MergePlan plan, IReadOnlyDictionary<int, MergeMethod> methods, bool returnToDefault, bool removesFeature = false)
    {
        var lines = new List<string>();
        foreach (var t in ScopeOf(plan).OrderBy(t => t.RepositoryId))
        {
            lines.Add(Line(t.RepositoryId, t.RepositoryName, "level", $"{t.Level}"));
            lines.Add(Line(t.RepositoryId, t.RepositoryName, "pull request", $"{t.PullRequestNumber}"));
            lines.Add(Line(t.RepositoryId, t.RepositoryName, "head", t.HeadCommit));
            if (methods.TryGetValue(t.RepositoryId, out var method))
                lines.Add(Line(t.RepositoryId, t.RepositoryName, "method", method.ToGitHubValue()));
        }

        if (returnToDefault)
            lines.AddRange(plan.Targets.Where(t => t.ReturnsToDefault).OrderBy(t => t.RepositoryId).Select(t => Line(t.RepositoryId, t.RepositoryName, "returns to default", "yes")));
        if (removesFeature)
            lines.Add(Line(0, "the run", "removes the Feature", "yes"));
        return lines;
    }

    /// <summary>The wrap the person saw: the merge plan, the pull requests to open, the main checkouts and the follow-up.</summary>
    public static IReadOnlyList<string> PlanLines(WrapPlan wrap, IReadOnlyDictionary<int, MergeMethod> methods) =>
    [
        .. PlanLines(wrap.Merge, methods, wrap.Merge.IsWorkspaceContext),
        .. wrap.PullRequestsToOpen.OrderBy(p => p.RepositoryId).Select(p => Line(p.RepositoryId, p.RepositoryName, "pull request to open", $"{p.HeadBranch} into {p.BaseBranch}")),
        .. wrap.BaseCheckouts.OrderBy(b => b.RepositoryId).Select(b => Line(b.RepositoryId, b.RepositoryName, "main checkout", b.BaseBranch)),
        Line(0, "the wrap", "updates the main checkouts", wrap.UpdatesWorkspace ? "yes" : "no"),
        Line(0, "the wrap", "removes the Feature", wrap.RemovesFeature ? "yes" : "no"),
    ];

    private static string Line(int id, string name, string field, string? value) => $"{id}|{name}|{field}|{value}";

    /// <summary>What differs between the lines the person authorized and the ones read now: "example-core: head a1b2c3d4 -> e5f6a7b8".</summary>
    public static IReadOnlyList<string> Differences(IReadOnlyList<string> approved, IReadOnlyList<string> now)
    {
        static Dictionary<(string Id, string Field), (string Name, string Value)> Read(IReadOnlyList<string> lines) =>
            lines.Select(l => l.Split('|', 4)).ToDictionary(p => (p[0], p[2]), p => (p[1], p[3]));
        static string Show(string field, string? value) => string.IsNullOrEmpty(value) ? "none" : field == "head" && value.Length > 8 ? value[..8] : value;

        var before = Read(approved);
        var after = Read(now);
        return [.. before.Keys.Union(after.Keys)
            .Where(k => before.GetValueOrDefault(k).Value != after.GetValueOrDefault(k).Value)
            .Select(k =>
            {
                var (was, isNow) = (before.GetValueOrDefault(k), after.GetValueOrDefault(k));
                return $"{isNow.Name ?? was.Name}: {k.Field} {Show(k.Field, was.Value)} -> {Show(k.Field, isNow.Value)}";
            })];
    }

    /// <summary>"squash", or with more than one "squash: a, b; merge: c".</summary>
    public static string MethodText(IReadOnlyDictionary<int, string> names, IReadOnlyDictionary<int, MergeMethod> methods)
    {
        var groups = methods.GroupBy(m => m.Value).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).ToList();
        return groups.Count == 1
            ? groups[0].Key.ToGitHubValue()
            : string.Join("; ", groups.Select(g => $"{g.Key.ToGitHubValue()}: {string.Join(", ", g.Select(m => names[m.Key]).Order(StringComparer.OrdinalIgnoreCase))}"));
    }

    /// <summary>The person is told when the plan rests on the repository's switches alone. Null when every ruleset was read.</summary>
    public static string? RulesNote(MergeMethodPlan plan) => plan.RulesUnread.Count == 0
        ? null
        : $"Rulesets could not be read for {string.Join(", ", plan.RulesUnread)}; GitHub may still refuse the method.";

    /// <summary>Null when every repository has a method GitHub permits; nothing is requested otherwise.</summary>
    public static CallToolResult? RefuseMethods(MergeMethodPlan plan, MergeMethod? requested)
    {
        if (plan.NotAllowed.Count > 0)
        {
            var repositories = string.Join("; ", plan.NotAllowed.Select(r => $"{r.RepositoryName} (allowed: {WorkspaceMergeOperations.MethodNames(r.Allowed)})"));
            return McpResult.Refused(WorkspaceMergeOperations.MethodNotAllowedCode, requested is null ? McpNextAction.AskUser : McpNextAction.FixArguments,
                requested is { } method
                    ? $"{method.ToGitHubValue()} is not allowed in {repositories}. Leave method out to use each repository's default, or ask the user. Nothing was requested."
                    : $"No merge method is allowed in {repositories}. Ask the user to check the repository's settings and rulesets on GitHub. Nothing was requested.",
                new { notAllowed = plan.NotAllowed.Select(r => new { repository = r.RepositoryName, allowed = r.Allowed.Select(m => m.ToGitHubValue()) }) });
        }

        return plan.Unknown.Count == 0
            ? null
            : McpResult.Refused("MergeMethodsUnknown", McpNextAction.Wait,
                $"GitHub did not answer which merge methods are allowed in {string.Join(", ", plan.Unknown)}. Nothing was requested; try again in a moment, and ask the user when it stays.");
    }

    /// <summary>
    /// Merging, committing and pushing: the workflow needs every one of them. A person authorizes each run, so commit and
    /// push may come from the grant's ceiling; the merge itself must be in its base (<see cref="McpEffectiveAccess.CoversWithOwnApproval"/>).
    /// </summary>
    public const McpCapabilities Needed = McpCapabilities.Destructive | McpCapabilities.Commit | McpCapabilities.RemotePush;

    public static CallToolResult? RefuseWithoutCapabilities(McpCaller caller) =>
        McpEffectiveAccess.CoversWithOwnApproval(caller, Needed)
            ? null
            : McpResult.Refused("CapabilityRequired", McpNextAction.AskUser,
                McpCapabilityPresets.MissingMessageOfListedTool("Merge (it merges, commits and pushes)", McpCapabilityPresets.NamesOf(Needed & ~caller.Ceiling)),
                new { missing = McpCapabilityPresets.NamesOf(Needed & ~caller.Ceiling) });

    /// <summary>The Feature's removal at the end of a run, as the person reads it before approving: the same in a merge and a wrap.</summary>
    public static string RemovalText(string where) =>
        $"{where} is removed, with its pushed branches on the remote, only when nothing can be lost; otherwise it is kept and the reason named.";

    /// <summary>What the run does to the checkouts, in the words the person and the agent read before the run.</summary>
    public static string Effects(bool isWorkspaceContext, bool usesDependencyLevels = true, bool removesFeature = false) =>
        MergeEffects(isWorkspaceContext, usesDependencyLevels)
        + (isWorkspaceContext ? ""
            : removesFeature ? $" When everything is merged, {RemovalText("the Feature")}"
            : " The Feature is kept: pull requests of higher levels stay open.");

    private static string MergeEffects(bool isWorkspaceContext, bool usesDependencyLevels) => !usesDependencyLevels
        ? SingleWaveEffects(isWorkspaceContext)
        : isWorkspaceContext
        ? "Merges one dependency level per wave, lowest first. Each wave: first the repositories at or below the level still on the merged branch with no pull request and no commits of their own (or a merged pull request) return to the default branch, so the level never pins their branch versions; then Update and Push of that level only (its pins move to the versions its merged producers have on the default branch, and the push waits until those packages exist), then waits until the CI of every pull request of the level is green (GitHub Actions) and tries each merge at its pushed head (a required review the person's GitHub access may override; a refusal stops the merge run), then the merged repositories and the level's others still on the merged branch return to the default branch like the merge dialog's Return To Default (checkout, pull, local branch deleted, and the remote branch of a merged pull request too). When nothing is left to merge, every other repository still on the merged branch returns too, lowest level first; with no open pull request at all the run is only that return. A return runs only where no commit can be lost; any other stops the run for a person. With returnToDefault false nothing returns and one level is merged. Stops at the first wave that does not update, push or merge completely, before a dependency commit on a default branch, or at a repository that gains commits without an open pull request."
        : "Merges one dependency level per wave, lowest first. Each wave: Update and Push of that level only in this Feature (the push waits until the packages of its merged producers exist), then waits until the CI of every pull request of the level is green (GitHub Actions) and tries each merge at its pushed head (a refusal stops the merge run), then refreshes the Feature. The merges delete no branch or worktree; a repository set to delete merged branches on the provider does so on its own. Stops at the first wave that does not update, push or merge completely, before a dependency commit on a default branch, or at a repository that gains commits without an open pull request.";

    /// <summary>The words of a Workspace without dependency levels (Basic profile): one wave, nothing updated.</summary>
    public const string NoLevelsNote = "This Workspace has no dependency levels (Basic profile), so the order of the merges does not matter: every pull request merges in one wave, and nothing is updated or pushed before it.";

    private static string SingleWaveEffects(bool isWorkspaceContext) => isWorkspaceContext
        ? $"{NoLevelsNote} The wave waits until the CI of every pull request is green (GitHub Actions) and tries each merge at its pushed head (a required review the person's GitHub access may override; a refusal stops the merge run); nothing merges while one of them cannot. Then the merged repositories and the others still on the merged branch with no pull request return to the default branch like the merge dialog's Return To Default (checkout, pull, local branch deleted, and the remote branch of a merged pull request too), where no commit can be lost; with no open pull request at all the run is only that return. With returnToDefault false nothing returns."
        : $"{NoLevelsNote} The wave waits until the CI of every pull request is green (GitHub Actions) and tries each merge at its pushed head (a refusal stops the merge run); nothing merges while one of them cannot. Then it refreshes the Feature. The merges delete no branch or worktree; a repository set to delete merged branches on the provider does so on its own.";
}

/// <summary>
/// <c>gm_merge</c>: merges the pull requests of a Feature or of the main checkouts in dependency waves, or wraps the
/// context up. One call plans, requests a person's one authorization of the whole run and starts the run, which waits
/// for the decision itself, so the agent follows one operation. <c>dryRun</c> stops after the plan. The run starts
/// only while the plan is what the person saw (<see cref="McpMerge.PlanLines(MergePlan, IReadOnlyDictionary{int, MergeMethod}, bool, bool)"/>),
/// merges stop as soon as the authorization is revoked or expires, and the authorization is closed when the run ends. A
/// <c>repositoryId</c> merges that repository's one pull request instead (<see cref="McpSinglePullRequestMerge"/>). A
/// plan that cannot run (uncommitted changes, a repository that needs a pull request, a merge method a repository
/// forbids) is refused before anything is requested. A run that merges every open pull request of a Feature ends with
/// the Feature's removal under the same authorization, only when nothing can be lost; a run that leaves some open keeps it.
/// </summary>
public sealed class MergeTool(
    McpWorkspaceAccess access,
    McpOperations operations,
    MergeAuthorizationStore authorizations,
    IServiceScopeFactory scopeFactory,
    IWorkerBridge worker,
    McpGrantStore grants,
    McpSinglePullRequestMerge single,
    ILogger<MergeTool> logger) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_merge",
        "Merge pull requests",
        "Merge a context's pull requests in dependency waves, or wrap it up. Returns the plan and starts one operation that waits for a person to authorize it in GrayMoon, then runs every level. A fully merged Feature is then removed if safe. repositoryId merges one pull request only. dryRun only plans. Follow with gm_operation.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.Enum("method", "Only when the user named one. Omit for each repository's default.", ["merge", "squash", "rebase"]),
            McpProperty.Integer("maxWaves", "Levels to merge, lowest first (1 = next only). Default 10.", minimum: 1, maximum: 20),
            McpProperty.Boolean("returnToDefault", "Workspace only. Default true; false merges one level."),
            McpProperty.Boolean("wrap", "Wrap up: open missing PRs, merge all, end on default. Omit maxWaves, returnToDefault."),
            McpProperty.Boolean("dryRun", "Only return the plan; request and change nothing."),
            McpProperty.Integer("repositoryId", "Only this repository's open pull request."),
            McpProperty.String("approvalId", "With repositoryId: the id an earlier call returned.", maxLength: 64),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.Destructive,
        ReadOnly: false,
        Destructive: true,
        Idempotent: false,
        OpenWorld: true);

    private static readonly string[] NotForOnePullRequest = ["maxWaves", "returnToDefault", "wrap", "dryRun"];

    /// <summary>
    /// Checked before every wave: the authorization is still running, the client still has its access with every
    /// capability merge run needs, and the Workspace still lets agents use GrayMoon. Null while all hold.
    /// </summary>
    internal async Task<string?> CheckRunAllowedAsync(string authorizationId, int grantId, int workspaceId, CancellationToken cancellationToken)
    {
        if (await authorizations.CheckActiveAsync(authorizationId, cancellationToken) is { } inactive)
            return inactive;
        var grant = await grants.GetActiveAsync(grantId, cancellationToken);
        if (grant is null || !McpEffectiveAccess.CoversWithOwnApproval(grant, McpMerge.Needed))
            return "A person revoked or narrowed this client's access; nothing more is merged.";
        if (await access.GetAsync(workspaceId, cancellationToken) is null)
            return "The Workspace no longer lets AI agents use GrayMoon; nothing more is merged.";
        return null;
    }

    /// <summary>What the person is asked to authorize and the agent shows: fixed here, compared again before the run.</summary>
    private sealed record Proposal(
        IReadOnlyList<int> Scope,
        IReadOnlyDictionary<int, MergeMethod> Methods,
        int MaxWaves,
        bool ReturnToDefault,
        bool Wrap,
        IReadOnlyList<string> Lines,
        string Summary,
        object Payload,
        bool RemovesFeature = false);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (call.Arguments.IntOrNull("repositoryId") is { } repositoryId)
        {
            var foreign = NotForOnePullRequest.Where(call.Arguments.Has).ToList();
            return foreign.Count > 0
                ? McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, $"{string.Join(", ", foreign)} does not go with repositoryId, which merges one pull request. Nothing was requested.")
                : await single.RunAsync(call, context!, repositoryId, cancellationToken);
        }

        if (call.Arguments.Has("approvalId"))
            return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "approvalId belongs to the merge of one pull request: pass its repositoryId too. A merge run waits for its authorization itself. Nothing was requested.");
        if (McpMerge.RefuseWithoutCapabilities(call.Caller) is { } noCapability)
            return noCapability;

        var requested = McpMerge.RequestedMethod(call.Arguments);
        var wrap = call.Arguments.BoolOrNull("wrap") == true;
        var dryRun = call.Arguments.BoolOrNull("dryRun") == true;
        var start = McpMutationStarts.Start(call, McpMerge.IntentOf(context!, wrap), McpMerge.ScopeOf(context!, wrap), context, McpMerge.Needed, ownApproval: true);
        if (!dryRun)
        {
            // Before the plan: after the run ended, a plan made now would say there is nothing left to merge.
            if (await operations.ReplayAsync(start, cancellationToken) is { } replayed)
                return replayed;
            if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
                return noWorker;
        }

        var contextId = new WorkspaceFeatureContextId(context!.ContextId);
        var (proposal, notPlanned) = wrap
            ? await ProposeWrapAsync(call, context, contextId, requested, cancellationToken)
            : await ProposeAsync(call, context, contextId, requested, cancellationToken);
        if (proposal is null)
            return notPlanned!;
        if (dryRun)
            return McpResult.Query(McpQueryState.Matches, McpCoverage.Complete, new { DryRun = true, Plan = proposal.Payload });

        var workspaceId = context.Workspace.WorkspaceId;
        return await operations.StartAsync(start, async (op, ct) =>
        {
            // Requested inside the admitted work, so a busy or held scope never leaves a request nobody runs.
            var authorization = await authorizations.RequestAsync(call.Caller.GrantId, workspaceId, contextId, proposal.Scope, requested, proposal.Methods,
                proposal.MaxWaves, proposal.ReturnToDefault, proposal.Lines, proposal.Summary, ct, proposal.Wrap);
            var authorizationId = authorization.AuthorizationId;
            try
            {
                op.ReportProgress("Waiting for a person to authorize the merge run in GrayMoon, on the Agents page.");
                await authorizations.WaitForDecisionAsync(authorizationId, MergeAuthorizationStore.RequestLifetime, ct);
                var started = await authorizations.TryStartAsync(authorizationId, call.Caller.GrantId, workspaceId, context.ContextId, ct);
                if (started != MergeStartResult.Started)
                {
                    return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, started switch
                    {
                        MergeStartResult.Denied => "A person denied this merge run. Nothing was merged; do not retry, ask the user.",
                        MergeStartResult.Pending or MergeStartResult.Expired => "Nobody authorized the merge run in time. Nothing was merged; call gm_merge again when the user asks.",
                        MergeStartResult.Revoked => "A person revoked this authorization. Nothing was merged.",
                        _ => "The authorization is no longer approved. Nothing was merged.",
                    });
                }

                await using var services = scopeFactory.CreateAsyncScope();
                var merging = services.ServiceProvider.GetRequiredService<IWorkspaceMergeOperations>();
                string? notPlannable;
                IReadOnlyList<string> now;
                if (proposal.Wrap)
                {
                    var wrapNow = await merging.PlanWrapAsync(workspaceId, contextId, ct);
                    (notPlannable, now) = (wrapNow.Refusal, McpMerge.PlanLines(wrapNow, proposal.Methods));
                }
                else
                {
                    var planNow = await merging.PlanAsync(workspaceId, contextId, ct);
                    (notPlannable, now) = (planNow.Refusal, McpMerge.PlanLines(planNow, proposal.Methods, proposal.ReturnToDefault, proposal.RemovesFeature));
                }

                if (notPlannable is not null)
                    return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, $"ChangedSinceReview: {notPlannable} Nothing was merged.");
                var changes = McpMerge.Differences(authorization.PlanLines, now);
                if (changes.Count > 0)
                {
                    logger.LogInformation("Merge authorization {AuthorizationId} not run, the plan changed: {Changes}", authorizationId, string.Join("; ", changes));
                    return new OperationOutcomeReport(OperationOutcomeStatus.Blocked,
                        $"ChangedSinceReview: since the plan was made, {string.Join("; ", changes.Take(McpMerge.DifferencesShown))}"
                        + (changes.Count > McpMerge.DifferencesShown ? $"; and {changes.Count - McpMerge.DifferencesShown} more" : "")
                        + ". Nothing was merged. Plan again with gm_merge; the person must authorize the new plan.");
                }

                var result = await merging.RunAsync(
                    new MergeRun(workspaceId, contextId, proposal.Scope.ToHashSet(), proposal.Methods, proposal.MaxWaves, proposal.ReturnToDefault,
                        token => CheckRunAllowedAsync(authorizationId, call.Caller.GrantId, workspaceId, token), proposal.Wrap, proposal.RemovesFeature),
                    op.ToOperationProgress(),
                    ct);
                return new OperationOutcomeReport(result.Status, result.Summary, result.Targets);
            }
            finally
            {
                await authorizations.CloseAsync(authorizationId, CancellationToken.None);
            }
        }, cancellationToken, plan: proposal.Payload);
    }

    private async Task<(Proposal? Proposal, CallToolResult? Refusal)> ProposeAsync(
        McpToolCall call, McpContextRef context, WorkspaceFeatureContextId contextId, MergeMethod? requested, CancellationToken cancellationToken)
    {
        var maxWaves = call.Arguments.IntOrNull("maxWaves") ?? MergeAuthorizationStore.DefaultMaxWaves;
        var returnToDefaultArgument = call.Arguments.BoolOrNull("returnToDefault");
        if (returnToDefaultArgument is not null && !context.IsWorkspace)
            return (null, McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "returnToDefault applies to the Workspace's main checkouts only; a Feature is never returned. Leave it out. Nothing was requested."));
        var returnToDefault = context.IsWorkspace && returnToDefaultArgument != false;

        await using var services = scopeFactory.CreateAsyncScope();
        var merging = services.ServiceProvider.GetRequiredService<IWorkspaceMergeOperations>();
        var plan = await merging.PlanAsync(context.Workspace.WorkspaceId, contextId, cancellationToken);
        // A plan with repositories was refused for them (a level not computed yet): a person looks; else the context is gone.
        if (plan.Refusal is not null)
            return (null, McpResult.Refused("PlanUnavailable", plan.Targets.Count > 0 ? McpNextAction.AskUser : McpNextAction.ListContexts, plan.Refusal));
        // Without levels there is one wave, so nothing is left on a branch for a next level to pin.
        if (context.IsWorkspace && plan.UsesDependencyLevels && !returnToDefault && maxWaves > 1)
            return (null, McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "Without returnToDefault the merged producers stay on the branch and the next level would pin their branch versions: pass maxWaves 1. Nothing was requested."));

        List<object> Targets(IReadOnlyDictionary<int, MergeMethod>? methods = null) => [.. plan.Targets.Select(t => (object)new
        {
            t.RepositoryId,
            Repository = t.RepositoryName,
            t.Level,
            t.Branch,
            PullRequest = t.PullRequestNumber,
            Head = t.HeadCommit,
            Method = methods is not null && methods.TryGetValue(t.RepositoryId, out var m) ? m.ToGitHubValue() : null,
            State = McpResult.Name(t.State),
            t.Reason,
            Uncommitted = t.UncommittedChanges > 0 ? t.UncommittedChanges : (int?)null,
            ReturnsToDefault = returnToDefault && t.ReturnsToDefault ? true : (bool?)null,
        })];
        if (plan.Uncommitted.Count > 0)
        {
            return (null, McpResult.Refused("UncommittedChanges", McpNextAction.AskUser,
                $"{WorkspaceMergeOperations.UncommittedText(plan.Uncommitted)} on the merged branch; the run would push and switch it. "
                + WorkspaceMergeOperations.UncommittedFiles(plan.Uncommitted)
                + "Ask the user before anything starts: commit them (gm_changes_commit), or they discard or move them. Then plan again. Nothing was requested. "
                + WorkspaceMergeOperations.OwnFilesNote,
                new { Targets = Targets() }));
        }

        var needPullRequests = plan.Targets.Where(t => t.State == MergeTargetState.NeedsPullRequest).ToList();
        if (needPullRequests.Count > 0)
        {
            return (null, McpResult.Refused("NeedsPullRequest", McpNextAction.FixArguments,
                $"{string.Join(", ", needPullRequests.Select(t => t.RepositoryName))} has commits beyond the default branch on the merged branch but no open pull request; "
                + "a merge run would leave its default branch on old versions. Open the pull requests with gm_pull_request_create, then plan again. Nothing was requested.",
                new { Targets = Targets() }));
        }

        var where = context.IsWorkspace ? "the main checkouts" : $"Feature {context.FeatureName}";
        if (!plan.CanRun || !plan.HasPullRequestsToMerge && !returnToDefault)
        {
            return (null, McpResult.Query(McpQueryState.NoMatch, McpCoverage.Complete,
                new { Message = $"No pull request in {where} is open and pushed; there is nothing to merge.", Targets = Targets() }));
        }

        // The main checkouts with no open pull request: the run only returns the repositories still on the branch to
        // the default branch, lowest level first, as the merge would at its end.
        if (!plan.HasPullRequestsToMerge)
            return (ProposeReturnOnly(context, plan, maxWaves, Targets()), null);

        var merged = McpMerge.ScopeOf(plan).ToList();
        var methods = await merging.PlanMethodsAsync(context.Workspace.WorkspaceId,
            [.. merged.Select(t => new MergeMethodTarget(t.RepositoryId, t.RepositoryName, t.PullRequestNumber))], requested, cancellationToken);
        if (McpMerge.RefuseMethods(methods, requested) is { } noMethod)
            return (null, noMethod);

        var byLevel = merged.GroupBy(plan.WaveOf).OrderBy(g => g.Key ?? int.MaxValue).ToList();
        // A wave is one dependency level: the run does the first maxWaves of them and leaves the rest open. Without
        // levels every pull request is in the one wave.
        var waves = byLevel.Take(maxWaves).Select((g, i) => new
        {
            Wave = i + 1,
            Key = plan.UsesDependencyLevels ? g.Key : null,
            Repositories = g.Select(t => t.RepositoryName).ToList(),
        }).ToList();
        var later = byLevel.Skip(maxWaves).Sum(g => g.Count());
        // The Feature is finished when this run leaves no pull request open: its removal is part of the same approval.
        var removesFeature = !context.IsWorkspace && later == 0;
        var methodText = McpMerge.MethodText(merged.ToDictionary(t => t.RepositoryId, t => t.RepositoryName), methods.Methods);
        string summary;
        if (plan.UsesDependencyLevels)
        {
            var levels = waves.Count == 1 ? $"level {waves[0].Key}" : $"levels {waves[0].Key} to {waves[^1].Key}";
            summary = $"Merge {where} of {context.Workspace.Name}, {levels} ({waves.Count} waves, {waves.Sum(w => w.Repositories.Count)} pull requests, {methodText}).";
            summary += " Each wave updates and pushes the dependencies of its level, waits for the packages and checks, then merges.";
        }
        else
        {
            summary = $"Merge {where} of {context.Workspace.Name}: {merged.Count} pull requests ({methodText}) together in one wave. {McpMerge.NoLevelsNote} The wave waits for the checks of all of them, then merges.";
        }

        if (later > 0)
            summary += $" {later} pull requests of higher levels stay open for a later plan{(context.IsWorkspace ? "" : ", and the Feature is kept")}.";
        if (removesFeature)
            summary += $" When everything is merged, {McpMerge.RemovalText(where)}";
        if (plan.IsWorkspaceContext && !returnToDefault)
            summary += " Return to Default is off: the merged repositories stay on their branch.";
        else if (plan.IsWorkspaceContext)
        {
            var branches = WorkspaceMergeOperations.MergedBranches(merged);
            if (plan.UsesDependencyLevels)
            {
                summary += " Before each level's Update and Push, the repositories up to that level still on the branch with no pull request and no commits of their own return to the default branch.";
                summary += " Each merged level returns to the default branch like the merge dialog's Return To Default: local branches are deleted, and remote branches of merged pull requests too";
                summary += later > 0
                    ? "."
                    : $"; at the end every other repository still on {string.Join(", ", branches)} returns too, where no commit can be lost.";
            }
            else
            {
                summary += $" Then every repository still on {string.Join(", ", branches)} returns to the default branch like the merge dialog's Return To Default (local branches deleted, and remote branches of merged pull requests too), where no commit can be lost.";
            }
        }

        var note = McpMerge.RulesNote(methods);
        return (new Proposal([.. merged.Select(t => t.RepositoryId)], methods.Methods, maxWaves, returnToDefault, Wrap: false,
            McpMerge.PlanLines(plan, methods.Methods, returnToDefault, removesFeature), note is null ? summary : $"{summary} {note}", new
            {
                Method = methodText,
                MethodNote = note,
                MaxWaves = maxWaves,
                ReturnToDefault = returnToDefault,
                RemovesFeature = context.IsWorkspace ? (bool?)null : removesFeature,
                Waves = waves.Select(w => new
                {
                    w.Wave,
                    Level = w.Key,
                    Steps = (plan.UsesDependencyLevels ? "update and push this level (waits for the packages of the merged levels), wait for checks, merge" : "wait for checks, merge")
                        + (returnToDefault ? ", return to default" : ""),
                    w.Repositories,
                }).ToList(),
                LaterPullRequests = later,
                DependencyLevels = plan.UsesDependencyLevels ? (bool?)null : false,
                Targets = Targets(methods.Methods),
                Effects = McpMerge.Effects(plan.IsWorkspaceContext, plan.UsesDependencyLevels, removesFeature),
                Lifetime = McpMerge.Lifetime,
                Message = $"Show the waves to the user{(removesFeature ? ", and that the Feature is removed at the end" : "")}. {McpMerge.AuthorizeText}",
            }, removesFeature), null);
    }

    /// <summary>
    /// The wrap of a context (<see cref="WrapPlan"/>): GrayMoon decides every step from its state, the person authorizes
    /// the whole of it once, before anything runs.
    /// </summary>
    private async Task<(Proposal? Proposal, CallToolResult? Refusal)> ProposeWrapAsync(
        McpToolCall call, McpContextRef context, WorkspaceFeatureContextId contextId, MergeMethod? requested, CancellationToken cancellationToken)
    {
        if (call.Arguments.IntOrNull("maxWaves") is not null || call.Arguments.BoolOrNull("returnToDefault") is not null)
            return (null, McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "A wrap merges every level and ends on the default branch: leave maxWaves and returnToDefault out. Nothing was requested."));

        await using var services = scopeFactory.CreateAsyncScope();
        var merging = services.ServiceProvider.GetRequiredService<IWorkspaceMergeOperations>();
        var wrap = await merging.PlanWrapAsync(context.Workspace.WorkspaceId, contextId, cancellationToken);
        if (wrap.Refusal is not null)
        {
            return (null, McpResult.Refused("WrapUnavailable", McpNextAction.AskUser,
                wrap.Refusal + " Do not wrap part of it with single merges."));
        }

        var scope = wrap.Scope;
        var byId = wrap.Merge.Targets.ToDictionary(t => t.RepositoryId);
        var opening = wrap.PullRequestsToOpen.ToDictionary(p => p.RepositoryId);
        var names = scope.ToDictionary(id => id, id => opening.TryGetValue(id, out var p) ? p.RepositoryName : byId[id].RepositoryName);
        var methods = await merging.PlanMethodsAsync(context.Workspace.WorkspaceId,
            [.. scope.Select(id => opening.TryGetValue(id, out var p)
                ? new MergeMethodTarget(id, p.RepositoryName, null, p.BaseBranch)
                : new MergeMethodTarget(id, byId[id].RepositoryName, byId[id].PullRequestNumber))], requested, cancellationToken);
        if (McpMerge.RefuseMethods(methods, requested) is { } noMethod)
            return (null, noMethod);

        var methodText = scope.Count == 0 ? null : McpMerge.MethodText(names, methods.Methods);
        var levels = scope.Select(id => byId.TryGetValue(id, out var t) ? t.Level : opening[id].Level)
            .Distinct().OrderBy(l => l ?? int.MaxValue).ToList();
        var steps = new List<string>();
        if (wrap.PullRequestsToOpen.Count > 0)
        {
            steps.Add($"Open {wrap.PullRequestsToOpen.Count} pull requests ({string.Join(", ", wrap.PullRequestsToOpen.Select(p => $"{p.RepositoryName} into {p.BaseBranch}"))}); "
                + "GrayMoon's pinned AI provider writes the title and description, and branches not pushed are pushed first.");
        }

        var usesLevels = wrap.Merge.UsesDependencyLevels;
        if (scope.Count > 0 && usesLevels)
        {
            // Every level is known here: a plan with a pull request without one is refused (PlanWrapAsync).
            steps.Add($"Merge {scope.Count} pull requests ({methodText}) one dependency level per wave, lowest first ({string.Join(", ", levels.Select(l => $"level {l}"))}): "
                + "each wave updates and pushes its level, waits for the packages and checks, then merges.");
        }
        else if (scope.Count > 0)
        {
            steps.Add($"Merge {scope.Count} pull requests ({methodText}) together in one wave: this Workspace has no dependency levels (Basic profile), so their order does not matter and nothing is updated or pushed before it. "
                + "The wave waits for the checks of all of them, then merges; nothing merges while one of them cannot.");
        }

        var where = context.IsWorkspace ? "the main checkouts" : $"Feature {context.FeatureName}";
        if (wrap.Merge.IsWorkspaceContext)
        {
            steps.Add((usesLevels ? "Each merged level returns" : "The merged repositories return")
                + " to the default branch like the merge dialog's Return To Default (local branches deleted, and remote branches of merged pull requests); "
                + "at the end every other repository still on the branch returns too, where no commit can be lost.");
        }
        else
        {
            var bases = string.Join(", ", wrap.BaseCheckouts.Select(b => b.BaseBranch).Distinct(StringComparer.Ordinal));
            steps.Add(usesLevels
                ? $"After each wave the main checkouts are pulled on the branch it merged into ({bases}), so the next level uses the merged versions."
                : $"After the wave the main checkouts are pulled on the branch it merged into ({bases}), so they have the merged work.");
            if (wrap.UpdatesWorkspace)
                steps.Add($"At the end Update and Push of the main checkouts, so {string.Join(", ", wrap.BaseCheckouts.Where(b => !b.IsDefaultBranch).Select(b => b.BaseBranch).Distinct(StringComparer.Ordinal))} use the merged packages.");
            steps.Add($"Last, {McpMerge.RemovalText(where)}");
        }

        var note = McpMerge.RulesNote(methods);
        var summary = $"Wrap up {where} of {context.Workspace.Name}: {string.Join(" ", steps.Select((s, i) => $"{i + 1}. {s}"))} The run stops at the first step that does not complete."
            + (note is null ? "" : $" {note}");
        string? MethodOf(int id) => methods.Methods.TryGetValue(id, out var m) ? m.ToGitHubValue() : null;
        return (new Proposal(scope, methods.Methods, McpMerge.WrapMaxWaves, wrap.Merge.IsWorkspaceContext, Wrap: true, McpMerge.PlanLines(wrap, methods.Methods), summary, new
        {
            Wrap = true,
            Method = methodText,
            MethodNote = note,
            Steps = steps,
            DependencyLevels = usesLevels ? (bool?)null : false,
            PullRequestsToOpen = wrap.PullRequestsToOpen.Select(p => new { p.RepositoryId, Repository = p.RepositoryName, p.Level, Head = p.HeadBranch, Base = p.BaseBranch, Method = MethodOf(p.RepositoryId) }).ToList(),
            Merges = wrap.Merge.Targets.Where(t => scope.Contains(t.RepositoryId))
                .Select(t => new { t.RepositoryId, Repository = t.RepositoryName, t.Level, PullRequest = t.PullRequestNumber, Method = MethodOf(t.RepositoryId), State = McpResult.Name(t.State), t.Reason }).ToList(),
            Lifetime = McpMerge.Lifetime,
            Message = $"Show these steps to the user. {McpMerge.AuthorizeText}",
        }), null);
    }

    /// <summary>A plan of the main checkouts with no open pull request: one authorization for returning the branch, lowest level first.</summary>
    private static Proposal ProposeReturnOnly(McpContextRef context, MergePlan plan, int maxWaves, object targets)
    {
        var returning = plan.Targets.Where(t => t.ReturnsToDefault).ToList();
        var levels = returning.GroupBy(t => t.Level).OrderBy(g => g.Key ?? int.MaxValue).Select(g => new
        {
            Level = g.Key,
            Repositories = g.Select(t => t.RepositoryName).ToList(),
        }).ToList();
        var summary = $"Return {McpReturnToDefault.Repositories(returning.Count)} of the main checkouts of {context.Workspace.Name} on {string.Join(", ", plan.Branches.Order(StringComparer.Ordinal))} to the default branch, lowest level first. "
            + "No pull request is open, so nothing is merged or pushed. Like the merge dialog's Return To Default: local branches are deleted, where no commit can be lost.";
        var methods = new Dictionary<int, MergeMethod>();
        return new Proposal([], methods, maxWaves, ReturnToDefault: true, Wrap: false, McpMerge.PlanLines(plan, methods, returnToDefault: true), summary, new
        {
            ReturnToDefault = true,
            Waves = Array.Empty<object>(),
            Returns = levels,
            Targets = targets,
            Effects = McpMerge.Effects(isWorkspaceContext: true, plan.UsesDependencyLevels),
            Lifetime = McpMerge.Lifetime,
            Message = $"No pull request is open: the run only returns these repositories to the default branch, lowest level first. Show them to the user. {McpMerge.AuthorizeText}",
        });
    }
}
