using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>Arguments the operation tools share.</summary>
internal static class McpOperationArguments
{
    public static McpProperty OperationId { get; } =
        McpProperty.String("operationId", "Id from a receipt. Omit to list this client's operations.", maxLength: 64);

    public static McpProperty WaitMs { get; } =
        McpProperty.Integer("waitMs", "Milliseconds to wait for it to settle or change (default 5000).", minimum: 0, maximum: 15000);

    public static McpProperty IdempotencyKey { get; } =
        McpProperty.String("idempotencyKey", "Retry key: the same key and arguments return the first operation.", maxLength: 100);

    public static CallToolResult NotFound(string id) =>
        McpResult.Refused("OperationNotFound", McpNextAction.None, $"Operation {id} was not found or was not started by this client.");
}

/// <summary>
/// <c>gm_operation</c>: the operations this client started, and only those.
/// With <c>operationId</c>, the receipt of one, from the live operation or, once it settled long ago or GrayMoon
/// restarted, from the journal. It waits up to <c>waitMs</c> for it to settle, or with <c>afterSequence</c> for any
/// change; an unchanged result says so. <c>targets</c> asks for the per-target results themselves, all of them or only
/// the ones that are not a success, paged in the same answer. <c>cancel</c> asks to cancel it: the work stops at its next
/// safe point and the receipt says what was done. Another grant's or a person's operation looks like an unknown one.
/// Without <c>operationId</c> it lists the operations newest first, which is how one is found after a lost reply.
/// </summary>
public sealed class OperationTool(OperationCoordinator coordinator, McpOperations operations, OperationJournal journal, McpWorkspaceAccess access,
    McpCallWait callWait) : IMcpTool
{
    private const int DefaultTargets = 50;
    private const int DefaultList = 20;
    private const int MaxLimit = 200;

    private static readonly string[] OnlyWithId = ["cancel", "waitMs", "afterSequence", "targets"];
    private static readonly string[] OnlyForList = ["workspaceId", "unresolvedOnly"];

    public McpToolDefinition Definition { get; } = new(
        "gm_operation",
        "Operation",
        "Follow an operation this client started: state, outcome, progress, per-target counts and first results, nextAction. Waits up to waitMs for it to settle. cancel: true asks to stop it at its next safe point. Without operationId: lists this client's operations, newest first, to find one after a lost reply, timeout or restart.",
        McpSchema.Object(
            McpOperationArguments.OperationId,
            McpProperty.Integer("waitMs", "Milliseconds to wait for it to settle or change (default 5000). No other work: the maximum.", minimum: 0, maximum: McpCallWait.MaxWaitMs),
            McpProperty.Integer("afterSequence", "Sequence of the previous receipt; return as soon as anything changed after it.", minimum: 0, maximum: long.MaxValue),
            McpProperty.Enum("targets", "Every per-repository result, paged: all, or problems.", ["all", "problems"]),
            McpProperty.Boolean("cancel", "Only when the user wants it stopped."),
            McpProperty.Integer("workspaceId", "List: only this workspace."),
            McpProperty.Boolean("unresolvedOnly", "List: only those running or needing review."),
            McpProperty.Integer("limit", "Most targets or operations.", minimum: 1, maximum: MaxLimit),
            McpToolArguments.Cursor),
        McpCapabilities.Read,
        ReadOnly: false);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var id = call.Arguments.StringOrNull("operationId");
        var wrong = (id is null ? OnlyWithId : OnlyForList).Where(call.Arguments.Has).ToList();
        if (wrong.Count > 0)
        {
            return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments,
                id is null ? $"{string.Join(", ", wrong)} needs operationId." : $"{string.Join(", ", wrong)} filters the list. Leave it out with operationId.");
        }

        if (id is null)
            return await ListAsync(call, cancellationToken);
        return call.Arguments.BoolOrNull("cancel") == true
            ? await CancelAsync(call, id, cancellationToken)
            : await StatusAsync(call, id, cancellationToken);
    }

    private async Task<CallToolResult> StatusAsync(McpToolCall call, string id, CancellationToken cancellationToken)
    {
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
        var asked = cursor is null ? WaitOf(call.Arguments) : TimeSpan.Zero;
        var waited = await callWait.RunAsync(call, asked, expiresAt: null,
            (wait, token) => operations.ViewAsync(call.Caller, new OperationId(id), call.Arguments.LongOrNull("afterSequence"), wait, token, access), cancellationToken);
        if (waited.Refusal is not null)
            return waited.Refusal;
        if (waited.Value is not { } view)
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

        var page = selected.Skip(offset).Take(call.Arguments.IntOrNull("limit") ?? DefaultTargets).Select(McpReceiptTarget.From).ToList();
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

    private async Task<CallToolResult> ListAsync(McpToolCall call, CancellationToken cancellationToken)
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
            call.Arguments.IntOrNull("limit") ?? DefaultList, before, cancellationToken);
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

    private async Task<CallToolResult> CancelAsync(McpToolCall call, string id, CancellationToken cancellationToken)
    {
        if (call.Arguments.Has("targets") || call.Arguments.Has("afterSequence"))
            return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "cancel goes with operationId and waitMs only. Nothing was cancelled.");

        var operationId = new OperationId(id);
        var snapshot = coordinator.Get(operationId);
        if (snapshot is null || OperationJournal.GrantIdOf(snapshot.Actor) != call.Caller.GrantId
            || await access.GetAsync(snapshot.Scope.WorkspaceId, cancellationToken) is null)
        {
            // A settled operation that left memory is still answered from the journal: there is nothing to cancel.
            return await operations.ReceiptAsync(call.Caller, operationId, null, TimeSpan.Zero, replayed: false, cancellationToken, access)
                   ?? McpOperationArguments.NotFound(id);
        }

        var result = coordinator.RequestCancel(operationId, McpOperations.Actor(call.Caller), reason: null);
        if (result is CancelResult.NotFound or CancelResult.NotAllowed)
            return McpOperationArguments.NotFound(id);

        var waited = await callWait.RunAsync(call, WaitOf(call.Arguments), expiresAt: null,
            (wait, token) => operations.ReceiptAsync(call.Caller, operationId, null, wait, replayed: false, token, access), cancellationToken);
        return waited.Refusal ?? waited.Value ?? McpOperationArguments.NotFound(id);
    }

    private static TimeSpan WaitOf(McpArguments arguments) =>
        arguments.IntOrNull("waitMs") is { } ms ? TimeSpan.FromMilliseconds(ms) : McpOperations.DefaultWait;
}
