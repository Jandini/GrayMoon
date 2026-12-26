using System.Security.Cryptography;
using GrayMoon.Application.Features;

namespace GrayMoon.Application.Operations;

/// <summary>
/// The one id of an operation: its lock, its log scope (<c>GrayMoonOperationContext</c>), the journal and an MCP receipt.
/// 128 random bits as URL-safe text.
/// </summary>
public readonly record struct OperationId(string Value)
{
    public static OperationId New()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return new OperationId(Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
    }

    public override string ToString() => Value;
}

/// <summary>Who started an operation. Explicit at every start, never inferred from a page key.</summary>
public enum OperationOrigin
{
    Ui,
    Rest,
    Mcp,
    System,
}

/// <summary>
/// The caller of a start or a cancel: its origin plus the id that owns it (a grant id for MCP). The cancel rule reads
/// it: an MCP grant may cancel only its own operations, a human any.
/// </summary>
public sealed record OperationActor(OperationOrigin Origin, string Id, string Label)
{
    public static OperationActor Human { get; } = new(OperationOrigin.Ui, "ui", "GrayMoon");

    public static OperationActor Rest { get; } = new(OperationOrigin.Rest, "rest", "REST API");

    public static OperationActor SystemActor(string reason) => new(OperationOrigin.System, "system", reason);

    public static OperationActor McpGrant(int grantId, string label) => new(OperationOrigin.Mcp, $"grant:{grantId}", label);
}

/// <summary>What an operation locks: a whole Workspace, or one context of it.</summary>
public sealed record OperationScope(int WorkspaceId, WorkspaceFeatureContextId? ContextId)
{
    public bool IsStructural => ContextId is null;

    public static OperationScope Structural(int workspaceId) => new(workspaceId, null);

    public static OperationScope Context(int workspaceId, WorkspaceFeatureContextId contextId) => new(workspaceId, contextId);

    /// <summary>True when an operation of this scope already holds every lock <paramref name="requested"/> would take.</summary>
    public bool Covers(OperationScope requested) =>
        requested.WorkspaceId == WorkspaceId && (IsStructural || requested.ContextId == ContextId);

    public override string ToString() => IsStructural ? $"workspace {WorkspaceId}" : $"workspace {WorkspaceId} context {ContextId!.Value.Value}";
}

/// <summary>How far an operation reaches. Destructive work needs a human's confirmation in GrayMoon.</summary>
public enum OperationRisk
{
    Read,
    Local,
    Remote,
    Destructive,
}

/// <summary>
/// One intent, described once and shared by the page action and the MCP tool that start it. <see cref="Structural"/>
/// is the lock it takes; <see cref="ScopeReason"/> says in one line why, when the intent could look per-context.
/// </summary>
public sealed record OperationDescriptor(
    string Intent,
    OperationRisk Risk,
    bool Structural,
    string DisplayText,
    string? ScopeReason = null);

/// <summary>Where the work is. Independent of what it did (<see cref="OperationOutcomeStatus"/>) and of who asked to cancel it.</summary>
public enum ExecutionState
{
    Accepted,
    AwaitingApproval,
    Running,
    Cancelling,
    Settled,
    RecoveryRequired,
}

public static class ExecutionStates
{
    /// <summary>
    /// True once the work has returned and the lock is released: Settled, or RecoveryRequired (the outcome is Unknown
    /// because a Worker command was sent and its reply was lost, or the App restarted while the work ran).
    /// </summary>
    public static bool IsFinished(this ExecutionState state) => state is ExecutionState.Settled or ExecutionState.RecoveryRequired;
}

/// <summary>A request to cancel: who asked, why, when. Recorded once; a later request changes nothing.</summary>
public sealed record OperationCancelRequest(OperationActor Actor, string? Reason, DateTimeOffset RequestedAt);

/// <summary>The result of one target (usually a repository) of an operation.</summary>
public sealed record OperationTargetResult(string Target, OperationOutcomeStatus Status, string? Message = null);

/// <summary>What the work reports when it returns. <see cref="Unclassified"/> marks a legacy delegate that reported nothing.</summary>
public sealed record OperationOutcomeReport(
    OperationOutcomeStatus Status,
    string? Message = null,
    IReadOnlyList<OperationTargetResult>? Targets = null,
    bool Unclassified = false)
{
    public static OperationOutcomeReport Succeeded(string? message = null) => new(OperationOutcomeStatus.Succeeded, message);

    public static OperationOutcomeReport NoChange(string? message = null) => new(OperationOutcomeStatus.NoOp, message);

    public static OperationOutcomeReport Failed(string message) => new(OperationOutcomeStatus.Failed, message);
}

/// <summary>
/// An immutable picture of one operation, for every reader (pages, REST, MCP). <see cref="Progress"/> is the latest
/// progress message; <see cref="ProgressDetail"/> is the whole latest report, with its stage, wait and repository rows
/// (null before the first report).
/// </summary>
public sealed record OperationSnapshot(
    OperationId Id,
    string Intent,
    OperationScope Scope,
    OperationActor Actor,
    ExecutionState State,
    OperationOutcomeStatus? Outcome,
    bool Unclassified,
    string? OutcomeMessage,
    OperationCancelRequest? CancelRequest,
    string Progress,
    long Sequence,
    DateTimeOffset StartedAt,
    DateTimeOffset? SettledAt,
    IReadOnlyList<OperationTargetResult> Targets,
    OperationProgress? ProgressDetail = null);

/// <summary>
/// A request to start one operation. <see cref="IdempotencyKey"/> and <see cref="ArgumentsFingerprint"/> are an MCP
/// caller's retry key and the hash of its arguments; they are journaled with the operation.
/// <see cref="WorkingContextId"/> is the context the work changes when that is not the locked scope itself: a structural
/// operation started for a Feature names it, so it is refused while that Feature is being removed. It locks nothing.
/// </summary>
public sealed record OperationRequest(
    OperationDescriptor Descriptor,
    OperationScope Scope,
    OperationActor Actor,
    string? OverlayKey = null,
    string? DisplayMessage = null,
    string? IdempotencyKey = null,
    string? ArgumentsFingerprint = null,
    WorkspaceFeatureContextId? WorkingContextId = null);

public enum AdmissionRefusal
{
    Busy,
    Held,
    WorkerUnavailable,
    PolicyBlocked,
    IdempotencyMismatch,

    /// <summary>
    /// The removal of the Feature the work is for was confirmed. Waiting does not help: the context is going away, and
    /// there is no holder. Nothing is queued or tried again.
    /// </summary>
    ContextRemoving,
}

public static class AdmissionRefusals
{
    /// <summary>What a person or an agent reads for <see cref="AdmissionRefusal.ContextRemoving"/>.</summary>
    public const string ContextRemovingText = "This Feature is being removed.";
}

/// <summary>
/// The answer to a start. A refusal names who holds the lock as a snapshot only: nothing in it can cancel, extend or
/// attach to the holder's work.
/// </summary>
public sealed record AdmissionResult(OperationId? Id, AdmissionRefusal? Refusal, OperationSnapshot? Holder)
{
    public bool Admitted => Id is not null;

    public static AdmissionResult Accepted(OperationId id) => new(id, null, null);

    public static AdmissionResult Refused(AdmissionRefusal reason, OperationSnapshot? holder) => new(null, reason, holder);
}

public enum CancelResult
{
    /// <summary>The cancel was recorded now and the work's token was cancelled.</summary>
    Requested,

    /// <summary>A cancel had already been requested; nothing changed.</summary>
    AlreadyRequested,

    /// <summary>The operation had already settled.</summary>
    AlreadySettled,

    /// <summary>No such operation.</summary>
    NotFound,

    /// <summary>This caller may not cancel this operation (another grant's, or a human's).</summary>
    NotAllowed,
}

/// <summary>What the work of an admitted operation receives.</summary>
public interface IOperationContext
{
    OperationId Id { get; }

    CancellationToken CancellationToken { get; }

    void ReportProgress(string message);

    /// <summary>Reports the whole progress record (stage, wait, repositories). The default keeps only the message.</summary>
    void ReportProgress(OperationProgress progress) => ReportProgress(progress.Message);

    /// <summary>Records the result of one target; kept in the snapshot and used to tell Cancelled from Partial.</summary>
    void ReportTarget(OperationTargetResult result);

    Task RunBackgroundableAsync(Func<CancellationToken, Task> work);
}

public static class OperationContextExtensions
{
    /// <summary>A progress sink that keeps the whole record (stage, wait, repositories) on the operation.</summary>
    public static IProgress<OperationProgress> ToOperationProgress(this IOperationContext operation)
        => new SynchronousOperationProgress(operation.ReportProgress);
}

/// <summary>
/// Admits, runs, cancels and lists Workspace operations. A singleton over the Workspace lock: nothing else starts a
/// lock. No queue and no preemption: a refused caller is told who holds the lock.
/// </summary>
public interface IOperationCoordinator
{
    AdmissionResult TryAdmit(OperationRequest request, Func<IOperationContext, CancellationToken, Task<OperationOutcomeReport>> work);

    CancelResult RequestCancel(OperationId id, OperationActor by, string? reason);

    OperationSnapshot? Get(OperationId id);

    IReadOnlyList<OperationSnapshot> ListActive(int workspaceId);

    /// <summary>
    /// Returns as soon as the operation's sequence passes <paramref name="afterSequence"/> or it settles, or after
    /// <paramref name="timeout"/>. <paramref name="waitToken"/> ends the wait only, never the operation.
    /// </summary>
    Task<OperationSnapshot?> WaitAsync(OperationId id, long afterSequence, TimeSpan timeout, CancellationToken waitToken);

    event Action<OperationSnapshot>? Changed;
}

/// <summary>Why AI work in a scope is held.</summary>
public enum OperationHoldReason
{
    /// <summary>A person aborted an operation an AI agent started.</summary>
    UserAbort,

    /// <summary>A person denied an AI agent's request to run a destructive operation.</summary>
    ApprovalDenied,
}

/// <summary>
/// A stop on AI mutations in one context (or, with no context, the whole Workspace), for every agent grant. Placed by a
/// person and released only by a person in GrayMoon. Never stops a person and never stops reads.
/// </summary>
public sealed record OperationHold(
    int HoldId,
    int WorkspaceId,
    WorkspaceFeatureContextId? ContextId,
    OperationHoldReason Reason,
    OperationId? OperationId,
    string PlacedBy,
    DateTimeOffset PlacedAt)
{
    /// <summary>True when this hold refuses an AI start of <paramref name="scope"/>.</summary>
    public bool Holds(OperationScope scope) =>
        scope.WorkspaceId == WorkspaceId && (ContextId is null || scope.IsStructural || scope.ContextId == ContextId);
}

public enum ApprovalState
{
    Pending,
    Approved,
    Denied,
    Expired,
    Consumed,
}

/// <summary>
/// A person's one-time permission for exactly one AI operation: the grant, the intent, the scope, the argument
/// fingerprint and the evidence fingerprint (the state the person saw). Any difference, a second use or the expiry
/// time makes it useless. Decided only in GrayMoon.
/// </summary>
public sealed record OperationApproval(
    string ApprovalId,
    int GrantId,
    string Intent,
    OperationScope Scope,
    string ArgumentsFingerprint,
    string EvidenceFingerprint,
    string Summary,
    ApprovalState State,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DecidedAt);
