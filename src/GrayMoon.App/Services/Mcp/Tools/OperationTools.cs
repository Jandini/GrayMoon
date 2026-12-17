using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>Arguments the operation tools share.</summary>
internal static class McpOperationArguments
{
    public static McpProperty OperationId { get; } =
        McpProperty.String("operationId", "Operation id from the receipt of a mutation tool.", required: true, maxLength: 64);

    public static McpProperty WaitMs { get; } =
        McpProperty.Integer("waitMs", "Milliseconds to wait for it to settle or change (default 5000).", minimum: 0, maximum: 15000);

    public static McpProperty IdempotencyKey { get; } =
        McpProperty.String("idempotencyKey", "Retry key: the same key and arguments return the first operation.", maxLength: 100);

    public static CallToolResult NotFound(string id) =>
        McpResult.Refused("OperationNotFound", McpNextAction.None, $"Operation {id} was not found or was not started by this client.");
}

/// <summary>
/// <c>gm_operation_status</c>: the receipt of an operation this client started, from the live operation or, once it
/// settled long ago or GrayMoon restarted, from the journal. Waits up to <c>waitMs</c> for it to settle, or with
/// <c>afterSequence</c> for any change; an unchanged result says so. The receipt always carries the counts by status
/// and the first targets. <c>targets</c> asks for the per-target results themselves, all of them or only the ones
/// that are not a success, paged with <c>limit</c> and <c>cursor</c>, in the same answer as the receipt.
/// </summary>
public sealed class OperationStatusTool(McpOperations operations, McpWorkspaceAccess access) : IMcpTool
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 200;

    public McpToolDefinition Definition { get; } = new(
        "gm_operation_status",
        "Operation status",
        "Follow an operation this client started: state, outcome, progress (a one-line message plus its stage, wait and per-repository CI rows), per-target counts and first results, nextAction. Waits up to waitMs for it to settle, or for a change after afterSequence. targets returns every per-repository result, or only the problems, paged.",
        McpSchema.Object(
            McpOperationArguments.OperationId,
            McpOperationArguments.WaitMs,
            McpProperty.Integer("afterSequence", "Sequence from the previous receipt; return as soon as anything changed after it.", minimum: 0, maximum: long.MaxValue),
            McpProperty.Enum("targets", "Return per-target results (target, status, message), paged: all, or problems (failed, blocked, partial, unknown, cancelled).", ["all", "problems"]),
            McpProperty.Integer("limit", $"With targets: most results to return (default {DefaultLimit}, at most {MaxLimit}).", minimum: 1, maximum: MaxLimit),
            McpProperty.String("cursor", "With targets: cursor from the previous page. Never waits.", maxLength: 200)),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var id = call.Arguments.StringOrNull("operationId")!;
        var selection = call.Arguments.StringOrNull("targets");
        var cursor = call.Arguments.StringOrNull("cursor");
        if (selection is null && (cursor is not null || call.Arguments.Has("limit")))
        {
            return McpResult.Refused("TargetsRequired", McpNextAction.FixArguments,
                "limit and cursor page the target results. Pass targets: \"all\" or \"problems\" with them, or leave them out.");
        }

        if (cursor is not null && call.Arguments.Has("afterSequence"))
        {
            return McpResult.Refused("CursorWithAfterSequence", McpNextAction.FixArguments,
                "cursor continues a page of results already read; afterSequence waits for new ones. Use one of them.");
        }

        // A next page is read from what is there now: waiting would change the list the cursor belongs to.
        var wait = cursor is null ? McpOperations.WaitOf(call.Arguments) : TimeSpan.Zero;
        var view = await operations.ViewAsync(call.Caller, new OperationId(id), call.Arguments.LongOrNull("afterSequence"), wait, cancellationToken, access);
        if (view is null)
            return McpOperationArguments.NotFound(id);

        var receipt = view.Receipt with { Unchanged = view.Unchanged ? true : null };
        if (selection is null)
            return McpOperations.ToResult(receipt);

        var selected = selection == "problems" ? view.Targets.Where(IsProblem).ToList() : view.Targets;
        // Bound to the operation, the selection and what the list was: a running operation adds targets, and a cursor
        // taken before that is refused instead of skipping or repeating one.
        var scope = $"targets:{id}:{selection}:{receipt.State}:{view.Targets.Count}";
        if (McpToolArguments.DecodeCursor(cursor, scope) is not int offset)
            return McpToolArguments.StaleCursor();

        var page = selected.Skip(offset).Take(call.Arguments.IntOrNull("limit") ?? DefaultLimit).Select(McpReceiptTarget.From).ToList();
        return McpOperations.ToResult(receipt with
        {
            Targets = page,
            TargetsTruncated = null,
            TargetsTotal = selected.Count,
            NextCursor = offset + page.Count < selected.Count ? McpToolArguments.EncodeCursor(scope, offset + page.Count) : null,
        });
    }

    /// <summary>Everything that is not a success, a no-op or a deliberate skip: what a person or the agent has to look at.</summary>
    private static bool IsProblem(OperationTargetResult target) =>
        target.Status is not (OperationOutcomeStatus.Succeeded or OperationOutcomeStatus.NoOp or OperationOutcomeStatus.Skipped);
}

/// <summary><c>gm_operation_list</c>: the operations this client started, newest first, from the journal.</summary>
public sealed class OperationListTool(OperationJournal journal, McpWorkspaceAccess access) : IMcpTool
{
    private const int DefaultLimit = 20;

    public McpToolDefinition Definition { get; } = new(
        "gm_operation_list",
        "Operation list",
        "Find an operation after a lost reply, timeout or restart: the operations this client started, newest first, with id, intent, state and outcome. Optionally one workspace, or only those not settled.",
        McpSchema.Object(
            McpProperty.Integer("workspaceId", "Only this workspace."),
            McpProperty.Boolean("unresolvedOnly", "Only operations still running or needing review."),
            McpToolArguments.Limit(DefaultLimit, 100),
            McpToolArguments.Cursor),
        McpCapabilities.Read,
        ReadOnly: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var workspaceId = call.Arguments.IntOrNull("workspaceId");
        if (workspaceId is { } w && await access.GetAsync(w, cancellationToken) is null)
            return McpResult.WorkspaceNotFound(w);

        var scope = $"operations:{call.Caller.GrantId}:{workspaceId}:{call.Arguments.BoolOrNull("unresolvedOnly")}";
        int? before = null;
        if (call.Arguments.StringOrNull("cursor") is { } cursor)
        {
            if (McpToolArguments.DecodeCursor(cursor, scope) is not int b || b == 0)
                return McpToolArguments.StaleCursor();
            before = b;
        }

        var visible = (await access.ListAsync(cancellationToken)).Select(v => v.WorkspaceId).ToHashSet();
        var (items, next) = await journal.ListAsync(
            workspaceId, call.Caller.GrantId, call.Arguments.BoolOrNull("unresolvedOnly") == true,
            call.Arguments.IntOrNull("limit") ?? DefaultLimit, before, cancellationToken);
        var shown = items.Where(i => visible.Contains(i.Scope.WorkspaceId)).ToList();
        return McpResult.Query(
            shown.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Matches,
            McpCoverage.Complete,
            new
            {
                operations = shown.Select(i => new
                {
                    operationId = i.Id.Value,
                    intent = i.Intent,
                    workspaceId = i.Scope.WorkspaceId,
                    contextId = i.Scope.ContextId?.Value,
                    state = McpResult.Name(i.State),
                    outcome = i.Outcome?.ToString(),
                    acceptedAt = i.AcceptedAt,
                }),
                nextCursor = next is { } n ? McpToolArguments.EncodeCursor(scope, n) : null,
            });
    }
}

/// <summary>
/// <c>gm_operation_cancel</c>: asks to cancel one operation this client's grant started (design: an agent cancels only
/// with this tool, and only its own operations). A cancel is a request: the work stops at its next safe point and the
/// receipt says what was done. Another grant's or a person's operation looks like an unknown one.
/// </summary>
public sealed class OperationCancelTool(OperationCoordinator coordinator, McpOperations operations, McpWorkspaceAccess access) : IMcpTool
{
    public McpToolDefinition Definition { get; } = new(
        "gm_operation_cancel",
        "Cancel operation",
        "Ask GrayMoon to cancel one operation this client started. The work stops at its next safe point; the receipt reports what was done. It places no hold.",
        McpSchema.Object(
            McpOperationArguments.OperationId,
            McpProperty.String("reason", "Why, in a few words, for the record of the operation.", maxLength: 200),
            McpOperationArguments.WaitMs),
        McpCapabilities.Read,
        ReadOnly: false,
        Idempotent: true);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var id = call.Arguments.StringOrNull("operationId")!;
        var operationId = new OperationId(id);
        var snapshot = coordinator.Get(operationId);
        if (snapshot is null || OperationJournal.GrantIdOf(snapshot.Actor) != call.Caller.GrantId
            || await access.GetAsync(snapshot.Scope.WorkspaceId, cancellationToken) is null)
        {
            // A settled operation that left memory is still answered from the journal: there is nothing to cancel.
            return await operations.ReceiptAsync(call.Caller, operationId, null, TimeSpan.Zero, replayed: false, cancellationToken, access)
                   ?? McpOperationArguments.NotFound(id);
        }

        var result = coordinator.RequestCancel(operationId, McpOperations.Actor(call.Caller), call.Arguments.StringOrNull("reason"));
        if (result is CancelResult.NotFound or CancelResult.NotAllowed)
            return McpOperationArguments.NotFound(id);

        return await operations.ReceiptAsync(call.Caller, operationId, null, McpOperations.WaitOf(call.Arguments), replayed: false, cancellationToken, access)
               ?? McpOperationArguments.NotFound(id);
    }
}
