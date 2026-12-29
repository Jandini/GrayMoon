using System.Collections.Concurrent;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Workspaces;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_workspace_prepare</c>: the existing Prepare Workspace of a context. It fetches the repositories first (the
/// sync-before-prepare gate in the shared orchestrator, so UI, REST and MCP get it alike), creates the branch from the
/// fresh remote base in every selected repository, and updates and commits the dependencies, all in one call. Its
/// defaults are those of the Prepare Workspace dialog: the update is on where the profile has one, and repositories on
/// a tag are left out unless the call names them. Unlike the dialog it never pushes: a push goes through
/// <c>gm_publish</c>. An update commits, so it needs the commit capability; without it the
/// call is refused instead of leaving the dependencies out of date. Structural, as the update writes rows every context reads.
/// </summary>
public sealed class WorkspacePrepareTool(
    McpWorkspaceAccess access, McpOperations operations, IServiceScopeFactory scopeFactory, IWorkerBridge worker, IWorkspaceCapabilitiesResolver capabilities,
    McpContextReads reads) : IMcpTool
{
    public static OperationDescriptor Intent { get; } = new("workspace.prepare", OperationRisk.Local, Structural: true, "Preparing workspace...");

    public McpToolDefinition Definition { get; } = new(
        "gm_workspace_prepare",
        "Prepare workspace",
        "Prepare a context for new work in one call, never git checkout -b each: fetch, create the branch from the fresh remote base, then GrayMoon resolves versions, updates dependencies per level and commits. Isolated worktrees are gm_feature_create. Never pushes.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId,
            McpToolArguments.ContextId,
            McpProperty.String("branchName", "The new branch.", required: true, maxLength: 250),
            McpProperty.String("baseBranch", "Omit for each default branch.", maxLength: 250),
            McpProperty.IntegerArray("repositoryIds", "Only these. Omit for all not on a tag.", maxItems: 200),
            McpProperty.Boolean("updateDependencies", "Default true where supported; needs the commit permission. False only if the user wants branches alone."),
            McpProperty.String("commitMessage", "Update commit message; omit for the default.", maxLength: 5000),
            McpOperationArguments.IdempotencyKey,
            McpOperationArguments.WaitMs),
        McpCapabilities.LocalMutation,
        ReadOnly: false,
        Idempotent: false,
        OpenWorld: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var branchName = call.Arguments.StringOrNull("branchName")!.Trim();
        if (branchName.Length == 0 || branchName.StartsWith('-'))
            return McpResult.Refused("BranchNameInvalid", McpNextAction.FixArguments, "The branch name is empty or not a branch name.");
        var profileUpdates = (await capabilities.GetAsync(context!.Workspace.WorkspaceId, cancellationToken)).UsesDependencyAwareUpdate;
        var askedUpdate = call.Arguments.BoolOrNull("updateDependencies");
        if (askedUpdate == true && !profileUpdates)
            return McpResult.Refused("NotSupportedByProfile", McpNextAction.FixArguments, "This workspace's profile does not update dependencies. Omit updateDependencies.");
        var update = askedUpdate ?? profileUpdates;
        var start = McpMutationStarts.Start(call, Intent, McpMutationStarts.ScopeOf(context, Intent), context,
            update ? McpCapabilities.LocalMutation | McpCapabilities.Commit : McpCapabilities.LocalMutation);
        const string updateText = "The dependency update of Prepare Workspace";
        const string withoutUpdate = "Pass updateDependencies: false only when the user wants the branches without the update.";
        if (update && await operations.RefuseUnlessAllowedAsync(start, McpCapabilities.Commit, updateText,
                () => McpResult.Refused("CapabilityRequired", McpNextAction.AskUser,
                    McpCapabilityPresets.MissingMessageOfListedTool(updateText, ["commit"])
                    + " Nothing was changed. " + withoutUpdate,
                    new { missing = new[] { "commit" } }), cancellationToken, withoutUpdate) is { } mayNotCommit)
            return mayNotCommit;

        var repositoryIds = call.Arguments.IntListOrNull("repositoryIds");
        if (repositoryIds is { Count: 0 })
            return McpResult.Refused("EmptyScope", McpNextAction.FixArguments, "repositoryIds is empty. Omit it for every repository.");
        if (McpMutationStarts.RefuseWithoutWorker(worker) is { } noWorker)
            return noWorker;

        var baseBranch = call.Arguments.StringOrNull("baseBranch")?.Trim() is { Length: > 0 } b ? b : "__default__";
        var commitMessage = call.Arguments.StringOrNull("commitMessage") is { } m && !string.IsNullOrWhiteSpace(m) ? m : null;
        return await operations.StartAsync(start, async (op, ct) =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            // Read under the lock. As in the dialog, a repository on a tag stays there unless the call names it.
            var rows = await reads.LoadAsync(context, null, ct);
            var onTag = repositoryIds is null ? rows.Where(r => !string.IsNullOrWhiteSpace(r.State?.CheckedOutTag)).ToList() : [];
            var selected = repositoryIds?.ToHashSet() ?? rows.Except(onTag).Select(r => r.RepositoryId).ToHashSet();
            var repositoryErrors = new ConcurrentDictionary<int, string>();
            var levelErrors = new ConcurrentDictionary<int, string>();
            var result = await scope.ServiceProvider.GetRequiredService<IWorkspacePreparationOperations>().PrepareAsync(
                context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), branchName, baseBranch,
                selected, updateDependencies: update, pushChanges: false, restorePackages: false, commitMessage,
                op.ToOperationProgress(),
                (id, error) => repositoryErrors[id] = error,
                (level, error) => levelErrors[level] = error,
                ct);
            return ToReport(result, repositoryErrors, levelErrors, branchName, selected, rows.ToDictionary(r => r.RepositoryId, r => r.Name), onTag.Select(r => r.Name));
        }, cancellationToken);
    }

    internal static OperationOutcomeReport ToReport(
        PrepareWorkspaceResult result, IReadOnlyDictionary<int, string> repositoryErrors, IReadOnlyDictionary<int, string> levelErrors, string branchName,
        IReadOnlySet<int> selected, IReadOnlyDictionary<int, string> names, IEnumerable<string> onTag)
    {
        string NameOf(int id) => names.GetValueOrDefault(id) ?? $"repository {id}";
        // The stop before any branch is the summary; a level the update failed on is named with its reason.
        var updateErrors = result.BranchesCreated ? levelErrors.OrderBy(e => e.Key) : Enumerable.Empty<KeyValuePair<int, string>>();
        var targets = repositoryErrors.OrderBy(e => e.Key)
            .Select(e => new OperationTargetResult(NameOf(e.Key), OperationOutcomeStatus.Failed, e.Value))
            .Concat(updateErrors.Select(e => new OperationTargetResult($"level {e.Key}", OperationOutcomeStatus.Failed, e.Value)))
            .Concat(result.SyncedRepoIds.Order().Where(id => !repositoryErrors.ContainsKey(id))
                .Select(id => new OperationTargetResult(NameOf(id), OperationOutcomeStatus.Succeeded, "dependencies updated and committed")))
            .Concat(onTag.Select(name => new OperationTargetResult(name, OperationOutcomeStatus.Skipped, "On a tag; left as it is.")))
            .Concat(result.Skipped.Where(s => selected.Contains(s.RepositoryId)).Select(s => new OperationTargetResult(s.RepositoryName, OperationOutcomeStatus.Skipped, s.Message)))
            .Concat(McpNonMember.TargetsOf(result.Update))
            .Concat(result.BranchAlreadyExisted.Select(n => new OperationTargetResult(n, OperationOutcomeStatus.Succeeded, $"{branchName} already existed and was checked out as it is.")))
            .ToList();
        var stop = levelErrors.TryGetValue(0, out var level) ? level : null;
        if (!result.BranchesCreated)
            return new OperationOutcomeReport(OperationOutcomeStatus.Blocked, stop ?? "No branch was created.", targets);
        if (result.Update is { Success: false })
            return new OperationOutcomeReport(OperationOutcomeStatus.Partial, $"{branchName} was created, but the dependency update failed. Nothing was pushed.", targets);
        return new OperationOutcomeReport(OperationOutcomeStatus.Succeeded,
            result.Update is null ? $"{branchName} was created from the fetched base. Nothing was pushed." : $"{branchName} was created and GrayMoon brought the dependencies up to date ({result.SyncedRepoIds.Count} repositories updated and committed). Nothing was pushed.",
            targets);
    }
}
