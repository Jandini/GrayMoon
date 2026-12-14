using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The shared part of the Git Changes mutation tools. One call names one or many repositories of a context; the whole
/// selection is checked before anything starts (every repository in the context), then one operation with one receipt does the work, repository by repository, through
/// <see cref="IWorkspaceGitChangesOperations"/> with the intent descriptor the Git Changes page uses.
/// </summary>
internal static class McpChangesMutation
{
    public const int MaxRepositories = 50;

    private static McpProperty ItemRepositoryId { get; } = McpProperty.Integer("repositoryId", "Repository id.", required: true);

    /// <summary>The arguments of the single-repository form this tool had before; still accepted, no longer listed.</summary>
    public static McpProperty LegacyRepositoryId { get; } = McpProperty.Integer("repositoryId", "Repository id.");

    public static McpProperty CommitSelections { get; } = McpProperty.ObjectArray(
        "repositories",
        "Repositories to commit.",
        MaxRepositories,
        McpSchema.Object(
            ItemRepositoryId,
            McpProperty.String("message", "Own message; else the shared one.", maxLength: ChangesCommitTool.MaxMessageLength)));

    /// <summary>One repository of a call, as the caller asked for it.</summary>
    public sealed record Selection(McpRepositoryRow Repository, string Message);

    /// <summary>The items of a call: the <c>repositories</c> array, or the one repository of the earlier form.</summary>
    public static (IReadOnlyList<McpArguments>? Items, CallToolResult? Refusal) Items(McpArguments arguments)
    {
        var items = arguments.ObjectListOrNull("repositories");
        var legacy = arguments.Has("repositoryId");
        if (items is { Count: > 0 } == legacy)
        {
            return (null, McpResult.Refused("ScopeRequired", McpNextAction.FixArguments,
                "Name the repositories in the repositories array, at least one."));
        }

        items ??= [arguments];
        var duplicate = items.GroupBy(i => i.Int("repositoryId")).FirstOrDefault(g => g.Count() > 1);
        return duplicate is null
            ? (items, null)
            : (null, McpResult.Refused("RepositoryRepeated", McpNextAction.FixArguments, $"Repository {duplicate.Key} is named more than once."));
    }

    /// <summary>The rows of the named repositories in the context, or the refusal naming every id that is not in it.</summary>
    public static async Task<(IReadOnlyDictionary<int, McpRepositoryRow>? Rows, CallToolResult? Refusal)> RowsAsync(
        McpContextReads reads, McpContextRef context, IReadOnlyList<int> repositoryIds, CancellationToken cancellationToken)
    {
        var rows = (await reads.LoadAsync(context, repositoryIds.ToList(), cancellationToken)).ToDictionary(r => r.RepositoryId);
        var missing = repositoryIds.Where(id => !rows.ContainsKey(id)).ToList();
        return missing.Count == 0
            ? (rows, null)
            : (null, McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments,
                $"Not in this context: {string.Join(", ", missing)}. Nothing was changed.", new { repositoryIds = missing }));
    }

    public static McpOperationStart Start(McpToolCall call, OperationDescriptor descriptor, McpContextRef context) => new(
        call.Caller,
        descriptor,
        OperationScope.Context(context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId)),
        call.Arguments.StringOrNull("idempotencyKey"),
        McpOperations.Fingerprint(descriptor.Intent, call.Arguments.Raw),
        McpOperations.WaitOf(call.Arguments));

    /// <summary>
    /// Runs <paramref name="one"/> for each selection in turn inside the one admitted operation and reports every
    /// repository on its own. A cancel stops before the next repository; what was done stays reported as done.
    /// </summary>
    public static async Task<OperationOutcomeReport> RunAsync(
        IOperationContext operation, IReadOnlyList<Selection> selections, string verb,
        Func<Selection, CancellationToken, Task<(bool Success, string? Message)>> one, CancellationToken cancellationToken)
    {
        var targets = new List<OperationTargetResult>();
        foreach (var selection in selections)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                targets.Add(new OperationTargetResult(selection.Repository.Name, OperationOutcomeStatus.Cancelled, "Not started: the operation was cancelled."));
                continue;
            }

            if (selections.Count > 1)
                operation.ReportProgress($"{verb} {selection.Repository.Name} ({targets.Count + 1} of {selections.Count})...");
            var (success, message) = await one(selection, cancellationToken);
            targets.Add(new OperationTargetResult(selection.Repository.Name, success ? OperationOutcomeStatus.Succeeded : OperationOutcomeStatus.Failed, message));
        }

        var succeeded = targets.Count(t => t.Status == OperationOutcomeStatus.Succeeded);
        var status = succeeded == targets.Count ? OperationOutcomeStatus.Succeeded
            : targets.All(t => t.Status == OperationOutcomeStatus.Cancelled) ? OperationOutcomeStatus.Cancelled
            : succeeded == 0 && targets.All(t => t.Status == OperationOutcomeStatus.Failed) ? OperationOutcomeStatus.Failed
            : OperationOutcomeStatus.Partial;
        var summary = targets.Count == 1
            ? targets[0].Message ?? (succeeded == 1 ? "Done." : "The Worker reported a failure.")
            : $"{verb}: {succeeded} of {targets.Count} repositories.";
        return new OperationOutcomeReport(status, summary, targets);
    }
}

/// <summary>
/// <c>gm_changes_commit</c>: commits one or many repositories of a context in one operation, with a shared message or
/// one per repository. It commits what is staged; <c>stageAll</c> stages every change of each named repository first,
/// only when the caller says so and may also change local files. It never pushes.
/// </summary>
public sealed class ChangesCommitTool(
    McpWorkspaceAccess access, McpContextReads reads, McpOperations operations, IServiceScopeFactory scopeFactory) : IMcpTool
{
    public const int MaxMessageLength = 5000;

    public McpToolDefinition Definition { get; } = new(
        "gm_changes_commit",
        "Commit changes",
        "Commit one or many repositories of a context in one operation, instead of git commit each, with a shared message or one each. Commits what is staged; stageAll only on request. Never pushes. Reports each commit.",
        McpSchema.Object(
            McpToolArguments.WorkspaceId, McpToolArguments.ContextId, McpChangesMutation.CommitSelections,
            McpProperty.String("message", "Shared commit message.", maxLength: MaxMessageLength),
            McpProperty.Boolean("stageAll", "True to stage every change of the named repositories first. Never assumed."),
            McpOperationArguments.IdempotencyKey, McpOperationArguments.WaitMs)
            .AcceptingLegacy(McpChangesMutation.LegacyRepositoryId),
        McpCapabilities.Commit,
        ReadOnly: false,
        Idempotent: false);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        var stageAll = call.Arguments.BoolOrNull("stageAll") == true;
        if (stageAll && !call.Caller.Has(McpCapabilities.LocalMutation))
        {
            var missing = McpCapabilityPresets.MissingFor(call.Caller, McpCapabilities.LocalMutation);
            return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser, McpCapabilityPresets.MissingMessage("stageAll", missing), new { missing });
        }

        var (items, itemsRefusal) = McpChangesMutation.Items(call.Arguments);
        if (itemsRefusal is not null)
            return itemsRefusal;
        var (rows, missingRows) = await McpChangesMutation.RowsAsync(reads, context!, items!.Select(i => i.Int("repositoryId")).ToList(), cancellationToken);
        if (missingRows is not null)
            return missingRows;

        var shared = call.Arguments.StringOrNull("message");
        var selections = new List<McpChangesMutation.Selection>();
        foreach (var item in items!)
        {
            var row = rows![item.Int("repositoryId")];
            // In the earlier single-repository form the item is the call itself, so its message is the shared one.
            var message = item.StringOrNull("message") ?? shared;
            if (string.IsNullOrWhiteSpace(message))
                return McpResult.Refused("MessageRequired", McpNextAction.FixArguments, $"Repository {row.RepositoryId} has no commit message. Nothing was committed.");
            selections.Add(new McpChangesMutation.Selection(row, message));
        }

        return await operations.StartAsync(McpChangesMutation.Start(call, OperationDescriptors.ChangesCommit, context!), async (op, ct) =>
        {
            await using var workScope = scopeFactory.CreateAsyncScope();
            var changes = workScope.ServiceProvider.GetRequiredService<IWorkspaceGitChangesOperations>();
            return await McpChangesMutation.RunAsync(op, selections, "Committing", async (selection, token) =>
            {
                var result = await changes.CommitAsync(
                    context!.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), selection.Repository.RepositoryId,
                    selection.Message, stageAllFirst: stageAll, token);
                return result.Success
                    ? (true, result.CommitSha is { } sha ? $"Committed {sha[..Math.Min(12, sha.Length)]}. Not pushed." : "Committed. Not pushed.")
                    : (false, result.ErrorMessage ?? result.ErrorCode ?? "The Worker reported a failure.");
            }, ct);
        }, cancellationToken);
    }
}
