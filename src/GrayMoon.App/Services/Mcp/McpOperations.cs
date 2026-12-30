using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

/// <summary>What an MCP mutation tool asks the coordinator to start.</summary>
/// <param name="WaitUntil">When the waits of the call end at the latest (<see cref="McpCallWait.EndOf"/>), also before <paramref name="Wait"/> is over.</param>
/// <param name="ContextId">
/// The context the work is for, also when it locks the whole Workspace; null only for work that has none (Create Feature).
/// </param>
/// <param name="Needed">What the caller must be allowed to do for this start, checked again at admission.</param>
/// <param name="OwnApproval">
/// The work waits for its own approval by a person (a merge, a reviewed return to default), so commit and push come from
/// the grant's ceiling and no work authorization is needed or used.
/// </param>
/// <param name="BriefOnSuccess">
/// A finished, complete success is answered with its summary alone, which then has to say all the caller needs. Every other
/// result, and gm_operation, gives the whole receipt.
/// </param>
public sealed record McpOperationStart(
    McpCaller Caller,
    OperationDescriptor Descriptor,
    OperationScope Scope,
    string? IdempotencyKey,
    string ArgumentsFingerprint,
    TimeSpan Wait,
    DateTimeOffset WaitUntil,
    int? ContextId,
    McpCapabilities Needed,
    bool OwnApproval = false,
    bool BriefOnSuccess = false);

/// <summary>
/// The one path every MCP mutation tool takes (coordinator contract section 4): the idempotency key is checked first, a
/// retry with the same key and arguments gets the original operation's receipt (even when a person has since stopped AI
/// work there or ended the authorization), then what the caller may do now is read from the database, then the coordinator
/// admits the work (hold, lock), and the call waits a bounded time for it to settle. Work that relies on a work
/// authorization starts only after its use was recorded while it was still approved.
/// The request never owns the work: a dropped request or a timed-out wait changes nothing about the operation, and
/// only <c>gm_operation</c> with <c>cancel</c> or a person cancels it. The wait here is short and needs no
/// progress token; the long ones are <see cref="McpCallWait"/>'s.
/// </summary>
public sealed class McpOperations
{
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait of a call that starts an operation; a longer one is followed with <c>gm_operation</c>.</summary>
    public static readonly TimeSpan LongestStartWait = TimeSpan.FromSeconds(15);

    /// <summary>The argument names that never take part in the fingerprint: they do not change what is done.</summary>
    private static readonly HashSet<string> UnfingerprintedArguments = new(StringComparer.Ordinal) { "idempotencyKey", "waitMs" };

    private readonly OperationCoordinator _coordinator;
    private readonly OperationJournal _journal;
    private readonly OperationHoldStore _holds;
    private readonly TimeProvider _timeProvider;
    private readonly McpEffectiveAccess _effective;
    private readonly WorkAuthorizationStore _authorizations;
    private readonly SemaphoreSlim _admission = new(1, 1);

    // Keys of operations admitted but maybe not journaled yet (the row is written when the work starts).
    private readonly ConcurrentDictionary<string, (OperationId Id, string Fingerprint)> _inFlight = new(StringComparer.Ordinal);

    /// <summary>The outcome of an operation whose authorization ended at admission. It keeps its key, so a replay reads this.</summary>
    internal const string AuthorizationEndedText = "The work authorization ended before the work started. Nothing was changed. A retry needs a new idempotencyKey.";

    public McpOperations(
        OperationCoordinator coordinator, OperationJournal journal, OperationHoldStore holds, TimeProvider timeProvider,
        McpEffectiveAccess effective, WorkAuthorizationStore authorizations)
    {
        _effective = effective;
        _authorizations = authorizations;
        _coordinator = coordinator;
        _journal = journal;
        _holds = holds;
        _timeProvider = timeProvider;
        _coordinator.Changed += OnOperationChanged;
    }

    public static OperationActor Actor(McpCaller caller) => OperationActor.McpGrant(caller.GrantId, McpClients.NameOf(caller.ClientId));

    /// <summary>SHA-256 of the intent and the arguments (keys sorted, <c>idempotencyKey</c> and <c>waitMs</c> left out).</summary>
    public static string Fingerprint(string intent, IDictionary<string, JsonElement>? arguments)
    {
        var text = new StringBuilder(intent);
        foreach (var (name, value) in (arguments ?? new Dictionary<string, JsonElement>())
                     .Where(a => !UnfingerprintedArguments.Contains(a.Key))
                     .OrderBy(a => a.Key, StringComparer.Ordinal))
        {
            text.Append('\n').Append(name).Append('=').Append(value.GetRawText());
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>The wait a call asked for with <c>waitMs</c>, at most <see cref="LongestStartWait"/>.</summary>
    public static TimeSpan WaitOf(McpArguments arguments, TimeSpan? unlessAsked = null) =>
        arguments.IntOrNull("waitMs") is { } ms ? TimeSpan.FromMilliseconds(Math.Min(ms, (int)LongestStartWait.TotalMilliseconds)) : unlessAsked ?? DefaultWait;

    /// <summary>
    /// The receipt of the operation this key already started (or the refusal of a key used with other arguments); null when
    /// the call is new. For a tool that plans before it starts: a retry must get its receipt, not a plan of what is left.
    /// </summary>
    public async Task<CallToolResult?> ReplayAsync(McpOperationStart start, CancellationToken requestToken)
    {
        if (await FindExistingAsync(start, requestToken) is not { } found)
            return null;
        if (!string.Equals(found.Fingerprint, start.ArgumentsFingerprint, StringComparison.Ordinal))
            return KeyReused();
        return await ReceiptAsync(start.Caller, found.Id, afterSequence: null, WaitLeft(start), replayed: true, requestToken, brief: start.BriefOnSuccess);
    }

    /// <summary>
    /// A tool's own check before it plans: null when the caller may do <paramref name="needed"/> in the start's context. A
    /// client that may do the same everywhere gets <paramref name="notAllowed"/>, the tool's refusal for a missing permission; an
    /// other one the answer of <see cref="RefuseUnlessAuthorizedAsync"/>.
    /// </summary>
    public async Task<CallToolResult?> RefuseUnlessAllowedAsync(
        McpOperationStart start, McpCapabilities needed, string what, Func<CallToolResult> notAllowed, CancellationToken requestToken, string? without = null) =>
        start.Caller.DependsOnContext ? await RefuseUnlessAuthorizedAsync(start, needed, what, requestToken, without)
        : start.Caller.Has(needed) ? null
        : notAllowed();

    /// <summary>
    /// The check of a client that may do more in a Feature, or ask for more there, and is listed the tools for it; null for every other client, whose
    /// permission for the tool the catalog checked. A retried operation gets its receipt, whatever became of its
    /// authorization since; else the refusal says how to ask, and <paramref name="without"/>, how to do the call without it.
    /// </summary>
    public async Task<CallToolResult?> RefuseUnlessAuthorizedAsync(
        McpOperationStart start, McpCapabilities needed, string what, CancellationToken requestToken, string? without = null)
    {
        if (!start.Caller.DependsOnContext)
            return null;
        var access = await _effective.ResolveAsync(start.Caller, start.Scope.WorkspaceId, start.ContextId, requestToken, start.OwnApproval);
        if (access.Covers(needed))
            return null;
        return await ReplayAsync(start, requestToken)
            ?? await _effective.RefuseAsync(access, needed, start.Scope.WorkspaceId, start.ContextId, what, requestToken, without: without);
    }

    private TimeSpan WaitLeft(McpOperationStart start)
    {
        var left = start.WaitUntil - _timeProvider.GetUtcNow();
        return left <= TimeSpan.Zero ? TimeSpan.Zero : left < start.Wait ? left : start.Wait;
    }

    private static string? KeyOf(McpOperationStart start) =>
        start.IdempotencyKey is { } k ? $"{start.Caller.GrantId}|{start.Descriptor.Intent}|{k}" : null;

    private async Task<(OperationId Id, string? Fingerprint)?> FindExistingAsync(McpOperationStart start, CancellationToken requestToken)
    {
        if (KeyOf(start) is not { } key)
            return null;
        return _inFlight.TryGetValue(key, out var live)
            ? (live.Id, live.Fingerprint)
            : await _journal.FindByKeyAsync(start.Caller.GrantId, start.Descriptor.Intent, start.IdempotencyKey!, requestToken);
    }

    private static CallToolResult KeyReused() => McpResult.Refused("IdempotencyKeyReused", McpNextAction.FixArguments,
        "This idempotency key was already used with other arguments. Use a new key for a new request.");

    /// <param name="plan">What the work was planned as, shown once, in the receipt of the call that starts it.</param>
    public async Task<CallToolResult> StartAsync(
        McpOperationStart start,
        Func<IOperationContext, CancellationToken, Task<OperationOutcomeReport>> work,
        CancellationToken requestToken,
        object? plan = null)
    {
        OperationId id;
        var replayed = false;
        await _admission.WaitAsync(requestToken);
        try
        {
            var key = KeyOf(start);
            if (await FindExistingAsync(start, requestToken) is { } found)
            {
                if (!string.Equals(found.Fingerprint, start.ArgumentsFingerprint, StringComparison.Ordinal))
                    return KeyReused();

                id = found.Id;
                replayed = true;
            }
            else
            {
                var access = await _effective.ResolveAsync(start.Caller, start.Scope.WorkspaceId, start.ContextId, requestToken, start.OwnApproval);
                if (!access.Covers(start.Needed))
                    return await RefuseStartAsync(start, access, requestToken);

                var authorization = access.ReliesOn(start.Needed);
                var request = new OperationRequest(start.Descriptor, start.Scope, Actor(start.Caller),
                    IdempotencyKey: start.IdempotencyKey, ArgumentsFingerprint: start.ArgumentsFingerprint,
                    WorkingContextId: start.ContextId is { } changed ? new WorkspaceFeatureContextId(changed) : null);
                var mayWork = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (authorization is null)
                    mayWork.SetResult(true);
                _coordinator.TryAdmit(
                    request,
                    async (op, ct) => await mayWork.Task
                        ? await work(op, ct)
                        : new OperationOutcomeReport(OperationOutcomeStatus.Blocked, AuthorizationEndedText),
                    out var operation,
                    out var admission,
                    op =>
                    {
                        op.WorkContextId = start.ContextId;
                        op.WorkAuthorizationId = authorization?.AuthorizationId;
                    });
                if (!admission.Admitted)
                    return Refusal(admission, start.Scope);

                id = admission.Id!.Value;
                if (authorization is not null && !await UseAsync(authorization, mayWork))
                {
                    await operation!.WhenCompleted;
                    var now = await _effective.ResolveAsync(start.Caller, start.Scope.WorkspaceId, start.ContextId, requestToken);
                    // Only what needs no authorization: this start's authorization is gone, whatever else was approved in this moment.
                    return await RefuseStartAsync(start, now with { Capabilities = now.Standing }, requestToken, stopped: id);
                }

                if (key is not null && _coordinator.Get(id) is { State: not (ExecutionState.Settled or ExecutionState.RecoveryRequired) })
                    _inFlight[key] = (id, start.ArgumentsFingerprint);
            }
        }
        finally
        {
            _admission.Release();
        }

        return await ReceiptAsync(start.Caller, id, afterSequence: null, WaitLeft(start), replayed, requestToken, plan: replayed ? null : plan, brief: start.BriefOnSuccess)
               ?? McpResult.Refused("OperationNotFound", McpNextAction.None, $"Operation {id} is no longer known.");
    }

    /// <summary>
    /// Records the use and lets the waiting work go on, or not. The request's token plays no part: the operation is
    /// admitted, so it always gets its answer, also when the use could not be recorded.
    /// </summary>
    private async Task<bool> UseAsync(WorkAuthorization authorization, TaskCompletionSource<bool> mayWork)
    {
        var used = false;
        try
        {
            return used = await _authorizations.TryUseAsync(authorization.AuthorizationId, CancellationToken.None);
        }
        finally
        {
            mayWork.SetResult(used);
        }
    }

    /// <summary>The refusal at admission. The tools check first, so this is what changed while the call was prepared.</summary>
    /// <param name="stopped">The operation that was admitted and did no work, because its authorization ended in between.</param>
    private async Task<CallToolResult> RefuseStartAsync(McpOperationStart start, McpEffective access, CancellationToken requestToken, OperationId? stopped = null)
    {
        // From the grant as it is now, not as the call came with it. A stopped operation relied on an authorization: its refusal
        // names it, also when the grant now has the permission everywhere and nothing is missing.
        if (stopped is not null || access.Grant is not { DependsOnContext: false } grant)
            return await _effective.RefuseAsync(access, start.Needed, start.Scope.WorkspaceId, start.ContextId, "This operation", requestToken, stopped);
        var missing = McpCapabilityPresets.MissingFor(grant, start.Needed);
        return McpResult.Refused("CapabilityRequired", McpNextAction.AskUser, McpCapabilityPresets.MissingMessageOfListedTool("This operation", missing), new { missing });
    }

    /// <summary>
    /// The receipt of an operation this grant started, after waiting up to <paramref name="wait"/> for it to settle or, with
    /// <paramref name="afterSequence"/>, to change. Null when the grant did not start it or it is not known.
    /// </summary>
    public async Task<CallToolResult?> ReceiptAsync(
        McpCaller caller, OperationId id, long? afterSequence, TimeSpan wait, bool replayed, CancellationToken requestToken,
        McpWorkspaceAccess? access = null, object? plan = null, bool brief = false) =>
        await ViewAsync(caller, id, afterSequence, wait, requestToken, access) is not { } view ? null
            : brief && view.Receipt is { Outcome: nameof(OperationOutcomeStatus.Succeeded), Cancel: null, Summary: { Length: > 0 } summary }
                ? new CallToolResult { Content = [new TextContentBlock { Text = replayed ? summary + " (Same request as before: nothing new was done.)" : summary }], IsError = false }
            : ToResult(view.Receipt with { Replayed = replayed ? true : null, Unchanged = view.Unchanged ? true : null, Plan = plan });

    /// <summary>
    /// What <see cref="ReceiptAsync"/> answers from: the receipt, every target result behind it, and whether nothing
    /// changed after <paramref name="afterSequence"/>. Same ownership rule and the same wait.
    /// </summary>
    public async Task<McpOperationView?> ViewAsync(
        McpCaller caller, OperationId id, long? afterSequence, TimeSpan wait, CancellationToken requestToken, McpWorkspaceAccess? access = null)
    {
        var snapshot = _coordinator.Get(id);
        if (snapshot is not null)
        {
            if (OperationJournal.GrantIdOf(snapshot.Actor) != caller.GrantId)
                return null;
            if (access is not null && await access.GetAsync(snapshot.Scope.WorkspaceId, requestToken) is null)
                return null;

            var deadline = _timeProvider.GetUtcNow() + wait;
            var target = afterSequence ?? long.MaxValue;
            while (!snapshot.State.IsFinished() && snapshot.Sequence <= target)
            {
                var remaining = deadline - _timeProvider.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                    break;
                var next = await _coordinator.WaitAsync(id, snapshot.Sequence, remaining, requestToken);
                if (next is null)
                    break;
                var changed = next.Sequence != snapshot.Sequence || next.State != snapshot.State;
                snapshot = next;
                if (!changed)
                    break;
            }

            // The Workspace can have been closed to agents during the wait.
            if (wait > TimeSpan.Zero && access is not null && await access.GetAsync(snapshot.Scope.WorkspaceId, requestToken) is null)
                return null;

            var unchanged = afterSequence is { } after && snapshot.Sequence <= after && !snapshot.State.IsFinished();
            return new McpOperationView(McpReceipt.From(snapshot), snapshot.Targets, unchanged);
        }

        var view = await _journal.GetAsync(id, requestToken);
        if (view is null || view.GrantId != caller.GrantId)
            return null;
        if (access is not null && await access.GetAsync(view.Scope.WorkspaceId, requestToken) is null)
            return null;
        return new McpOperationView(McpReceipt.From(view), view.Targets, Unchanged: false);
    }

    private CallToolResult Refusal(AdmissionResult admission, OperationScope scope)
    {
        switch (admission.Refusal)
        {
            case AdmissionRefusal.Held:
                var hold = _holds.FindHolding(scope);
                var reason = hold?.Reason == OperationHoldReason.ApprovalDenied ? "ApprovalDenied" : "UserAbortPending";
                return McpResult.Refused(reason, McpNextAction.AskUser,
                    hold?.Reason == OperationHoldReason.ApprovalDenied
                        ? "A person denied an AI operation here and stopped AI work in this scope. Ask the user; only they can resume it, in GrayMoon."
                        : "A person stopped AI work in this scope in GrayMoon. Ask the user whether that was deliberate; only they can resume it, in GrayMoon. Reading is still allowed.",
                    new { workspaceId = hold?.WorkspaceId ?? scope.WorkspaceId, contextId = hold?.ContextId?.Value, heldSince = hold?.PlacedAt });
            case AdmissionRefusal.Busy:
                var holder = admission.Holder;
                return McpResult.Refused("OperationBusy", McpNextAction.Wait,
                    "Another operation holds this scope. Wait and try again, or ask the user.",
                    holder is null ? null : new
                    {
                        intent = holder.Intent,
                        contextId = holder.Scope.ContextId?.Value,
                        wholeWorkspace = holder.Scope.IsStructural ? true : (bool?)null,
                        startedBy = McpReceipt.ActorName(holder.Actor.Origin),
                        startedAt = holder.StartedAt,
                    });
            case AdmissionRefusal.ContextRemoving:
                return McpResult.Refused("ContextRemoving", McpNextAction.ListContexts,
                    AdmissionRefusals.ContextRemovingText + " Nothing was started. Do not repeat the call. "
                    + "The removal may still wait for running work: until it begins, gm_workspace_status with view contexts still shows it as before. "
                    + "If the removal fails, the Feature stays and can be used again.");
            default:
                return McpResult.Refused(admission.Refusal?.ToString() ?? "Refused", McpNextAction.AskUser, "GrayMoon did not start the operation.");
        }
    }

    /// <summary>The tool result of a receipt: the status line, then the receipt as compact JSON.</summary>
    public static CallToolResult ToResult(McpReceipt receipt) => new()
    {
        Content =
        [
            new TextContentBlock
            {
                Text = $"operationId={receipt.OperationId} state={receipt.State} outcome={receipt.Outcome ?? "-"} nextAction={receipt.NextAction}"
                       + "\n" + McpResult.Serialize(receipt),
            },
        ],
        IsError = false,
    };

    private void OnOperationChanged(OperationSnapshot snapshot)
    {
        if (!snapshot.State.IsFinished())
            return;
        foreach (var entry in _inFlight.Where(e => e.Value.Id == snapshot.Id).ToList())
            _inFlight.TryRemove(entry.Key, out _);
    }
}

/// <summary>A receipt with every target result behind it, for the tool that pages them.</summary>
public sealed record McpOperationView(McpReceipt Receipt, IReadOnlyList<OperationTargetResult> Targets, bool Unchanged);

/// <summary>
/// The operation receipt an agent reads (design section 4): state, outcome, who cancelled, per-target counts and the
/// first targets, and what to do next. Built from a live snapshot or from the journal.
/// </summary>
public sealed record McpReceipt(
    string OperationId,
    string Intent,
    int WorkspaceId,
    int? ContextId,
    string State,
    string? Outcome,
    long? Sequence,
    McpReceiptProgress? Progress,
    string? Summary,
    McpReceiptCancel? Cancel,
    IReadOnlyDictionary<string, int>? Counts,
    IReadOnlyList<McpReceiptTarget>? Targets,
    bool? TargetsTruncated,
    DateTimeOffset AcceptedAt,
    DateTimeOffset? SettledAt,
    string NextAction)
{
    /// <summary>The targets a receipt carries; <c>gm_operation</c> with <c>targets</c> pages all of them.</summary>
    public const int TargetsShown = 20;

    /// <summary>How many targets the asked selection has, when <c>targets</c> was asked for.</summary>
    public int? TargetsTotal { get; init; }

    /// <summary>The cursor of the next page of targets, when there is one.</summary>
    public string? NextCursor { get; init; }

    public bool? Replayed { get; init; }

    public bool? Unchanged { get; init; }

    /// <summary>The Feature that the operation made or changed, for an operation that reports it.</summary>
    public OperationFeature? Feature { get; init; }

    /// <summary>The plan of the work, only in the receipt of the call that started it.</summary>
    public object? Plan { get; init; }

    public static McpReceipt From(OperationSnapshot s) => Build(
        s.Id, s.Intent, s.Scope, s.State, s.Outcome, s.Sequence,
        s.State.IsFinished() ? null : McpReceiptProgress.From(s.Progress, s.ProgressDetail), s.OutcomeMessage,
        s.CancelRequest is { } c ? new McpReceiptCancel(ActorName(c.Actor.Origin), c.Reason, c.Actor.Origin == OperationOrigin.Ui ? true : null) : null,
        s.Targets, s.StartedAt, s.SettledAt, s.State.IsFinished() ? s.Detail : null);

    public static McpReceipt From(OperationReceiptView v) => Build(
        v.Id, v.Intent, v.Scope, v.State, v.Outcome, null, null, v.Summary,
        v.CancelOrigin is { } origin ? new McpReceiptCancel(ActorName(origin), v.CancelReason, origin == OperationOrigin.Ui ? true : null) : null,
        v.Targets, new DateTimeOffset(DateTime.SpecifyKind(v.AcceptedAt, DateTimeKind.Utc)),
        v.SettledAt is { } settled ? new DateTimeOffset(DateTime.SpecifyKind(settled, DateTimeKind.Utc)) : null, v.Detail);

    public static string ActorName(OperationOrigin origin) => origin switch
    {
        OperationOrigin.Ui => "user_ui",
        OperationOrigin.Mcp => "agent_client",
        OperationOrigin.Rest => "rest",
        _ => "system",
    };

    private static McpReceipt Build(
        OperationId id, string intent, OperationScope scope, ExecutionState state, OperationOutcomeStatus? outcome, long? sequence,
        McpReceiptProgress? progress, string? summary, McpReceiptCancel? cancel, IReadOnlyList<OperationTargetResult> targets,
        DateTimeOffset acceptedAt, DateTimeOffset? settledAt, OperationReportDetail? detail)
    {
        // What the work says of itself comes before what follows from its outcome, and a person's stop before both.
        var next = !state.IsFinished() ? McpResult.Name(McpNextAction.CheckOperation)
            : cancel?.RetryRequiresUser == true ? McpResult.Name(McpNextAction.AskUser)
            : detail?.NextAction is { } own ? own
            : state == ExecutionState.RecoveryRequired || outcome is OperationOutcomeStatus.Unknown or OperationOutcomeStatus.Blocked ? McpResult.Name(McpNextAction.AskUser)
            : McpResult.Name(McpNextAction.None);
        return new McpReceipt(
            id.Value,
            intent,
            scope.WorkspaceId,
            scope.ContextId?.Value ?? detail?.ContextId,
            McpResult.Name(state),
            outcome?.ToString(),
            sequence,
            progress,
            summary,
            cancel,
            CountsOf(targets),
            targets.Count == 0 ? null : targets.Take(TargetsShown).Select(McpReceiptTarget.From).ToList(),
            targets.Count > TargetsShown ? true : null,
            acceptedAt,
            settledAt,
            next) { Feature = detail?.Feature };
    }

    private static Dictionary<string, int>? CountsOf(IReadOnlyList<OperationTargetResult> targets) =>
        targets.Count == 0 ? null : targets.GroupBy(t => t.Status.ToString().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.Count());

    /// <summary>
    /// The answer of a call that had nothing to do, with the fields of a receipt. No operation was started, so it has no id
    /// and no pages: it holds every target.
    /// </summary>
    public static CallToolResult WithoutOperation(McpContextRef context, OperationOutcomeReport report)
    {
        var next = report.Detail?.NextAction ?? McpResult.Name(McpNextAction.None);
        var targets = report.Targets ?? [];
        return new CallToolResult
        {
            Content =
            [
                new TextContentBlock
                {
                    Text = $"outcome={report.Status} nextAction={next}\n" + McpResult.Serialize(new
                    {
                        workspaceId = context.Workspace.WorkspaceId,
                        contextId = context.ContextId,
                        outcome = report.Status.ToString(),
                        summary = report.Message,
                        counts = CountsOf(targets),
                        targets = targets.Select(McpReceiptTarget.From),
                        feature = report.Detail?.Feature,
                        nextAction = next,
                    }),
                },
            ],
            IsError = false,
        };
    }
}

public sealed record McpReceiptCancel(string RequestedBy, string? Reason, bool? RetryRequiresUser);

/// <summary>
/// Where a running operation is, as state the agent reads instead of prose: <see cref="Message"/> is one short line;
/// <see cref="Stage"/> is the dependency level or wave (<c>kind</c>, <c>number</c>, <c>of</c>); <see cref="Wait"/> says
/// what it waits for (<c>reason</c>, <c>since</c>, <c>deadline</c>, <c>found</c> of <c>needed</c>); and
/// <see cref="Repositories"/> has one row per repository of the current step with its phase, pull request, full SHA
/// and CI check counts. Absent parts are left out.
/// </summary>
public sealed record McpReceiptProgress(
    string Message,
    int? Completed,
    int? Total,
    OperationStage? Stage,
    OperationWait? Wait,
    IReadOnlyList<OperationRepositoryProgress>? Repositories)
{
    /// <summary>Null when there is neither a message nor a structured part.</summary>
    public static McpReceiptProgress? From(string? message, OperationProgress? detail)
    {
        var line = OneLine(detail?.Message ?? message);
        if (string.IsNullOrEmpty(line) && detail is not { HasDetail: true })
            return null;
        return new McpReceiptProgress(
            line,
            detail?.Completed,
            detail?.Total,
            detail?.Stage,
            detail?.Wait,
            detail?.Repositories is { Count: > 0 } rows ? rows : null);
    }

    private static string OneLine(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? string.Empty
            : string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

public sealed record McpReceiptTarget(string Target, string Status, string? Message, OperationTargetDetail? Detail = null)
{
    public static McpReceiptTarget From(OperationTargetResult t) => new(t.Target, t.Status.ToString(), t.Message, t.Detail);
}
