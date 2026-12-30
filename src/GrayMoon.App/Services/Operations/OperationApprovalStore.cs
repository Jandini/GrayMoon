using GrayMoon.App.Data;
using GrayMoon.App.Models.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Operations;

public enum ApprovalUseResult
{
    /// <summary>Approved, unexpired and matching: it is now Consumed and the operation may run once.</summary>
    Granted,

    /// <summary>Still waiting for a person.</summary>
    Pending,

    Denied,
    Expired,

    /// <summary>Already used once.</summary>
    Consumed,

    /// <summary>No approval with this id, or it was made for another grant, intent, scope or arguments.</summary>
    NotFound,

    /// <summary>The state the person saw has changed since (evidence fingerprint differs): ask again.</summary>
    Stale,
}

/// <summary>
/// One-time approvals of AI operations (contract step C; design "Approval and authorization primitive"). The agent asks
/// (<see cref="RequestAsync"/>) and later uses the approval (<see cref="TryUseAsync"/>); only a person decides it, in
/// GrayMoon (<see cref="ApproveAsync"/>, <see cref="DenyAsync"/>). An approval is bound to the grant, the intent, the
/// scope, the argument fingerprint and the evidence fingerprint, expires, and works once. No lock is held while it waits.
/// A denial places a hold on the scope, because it means "stop this AI work".
/// </summary>
public sealed class OperationApprovalStore(
    IDbContextFactory<AppDbContext> dbContextFactory,
    OperationHoldStore holds,
    TimeProvider timeProvider,
    ILogger<OperationApprovalStore>? logger = null)
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(30);
    internal const int SummaryLimit = 4000;

    /// <summary>Raised after an approval is requested, decided or used (the Agents page re-reads).</summary>
    public event Action? Changed;

    public async Task<OperationApproval> RequestAsync(
        int grantId,
        string intent,
        OperationScope scope,
        string argumentsFingerprint,
        string evidenceFingerprint,
        string summary,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var row = new OperationApprovalRecord
        {
            ApprovalId = OperationId.New().Value,
            McpGrantId = grantId,
            Intent = intent,
            WorkspaceId = scope.WorkspaceId,
            ContextId = scope.ContextId?.Value,
            ArgumentsFingerprint = argumentsFingerprint,
            EvidenceFingerprint = evidenceFingerprint,
            Summary = summary.Length <= SummaryLimit ? summary : summary[..(SummaryLimit - 3)] + "...",
            State = (int)ApprovalState.Pending,
            RequestedAt = now,
            ExpiresAt = now + DefaultLifetime,
        };
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        db.OperationApprovals.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("AI approval {ApprovalId} requested: {Intent}, grant {GrantId}, workspace {WorkspaceId}, context {ContextId}. {Summary}",
            row.ApprovalId, intent, grantId, scope.WorkspaceId, scope.ContextId?.Value, row.Summary);
        Changed?.Invoke();
        return ToApproval(row);
    }

    /// <summary>
    /// The approval once a person decided it (or it expired), or as it still is after <paramref name="wait"/>. A
    /// decision only changes a row, so this is what lets a waiting MCP call go on by itself.
    /// </summary>
    public async Task<OperationApproval?> WaitForDecisionAsync(string approvalId, TimeSpan wait, CancellationToken cancellationToken = default)
    {
        var deadline = timeProvider.GetUtcNow() + wait;
        while (true)
        {
            // Subscribed before the read, so a decision made between the read and the wait is not missed.
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged() => changed.TrySetResult();
            Changed += OnChanged;
            try
            {
                var current = await GetAsync(approvalId, cancellationToken);
                var remaining = deadline - timeProvider.GetUtcNow();
                if (current is not { State: ApprovalState.Pending } || remaining <= TimeSpan.Zero)
                    return current;

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                await Task.WhenAny(changed.Task, Task.Delay(remaining, timeProvider, timeout.Token));
                await timeout.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                Changed -= OnChanged;
            }
        }
    }

    public async Task<OperationApproval?> GetAsync(string approvalId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.OperationApprovals.AsNoTracking().SingleOrDefaultAsync(a => a.ApprovalId == approvalId, cancellationToken);
        return row is null ? null : ToApproval(ExpireIfDue(row));
    }

    /// <summary>The approvals waiting for a person, oldest first. For the GrayMoon UI only.</summary>
    public async Task<IReadOnlyList<OperationApproval>> ListPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.OperationApprovals.AsNoTracking()
            .Where(a => a.State == (int)ApprovalState.Pending)
            .OrderBy(a => a.RequestedAt)
            .ToListAsync(cancellationToken);
        return rows.Select(ExpireIfDue).Where(r => r.State == (int)ApprovalState.Pending).Select(ToApproval).ToList();
    }

    /// <summary>A person approves, in GrayMoon. False when it is no longer pending (decided, used or expired).</summary>
    public Task<bool> ApproveAsync(string approvalId, CancellationToken cancellationToken = default) =>
        DecideAsync(approvalId, ApprovalState.Approved, placedBy: null, cancellationToken);

    /// <summary>A person denies, in GrayMoon; AI work in the approval's scope is held until a person resumes it.</summary>
    public Task<bool> DenyAsync(string approvalId, string placedBy, CancellationToken cancellationToken = default) =>
        DecideAsync(approvalId, ApprovalState.Denied, placedBy, cancellationToken);

    /// <summary>
    /// The agent uses an approval for the exact operation it was made for. Granted only once, only while unexpired,
    /// and only when the grant, intent, scope and arguments match and the evidence is unchanged.
    /// </summary>
    /// <param name="operationId">The operation that uses it, recorded in the same update: a repeated call answers with its receipt.</param>
    public async Task<ApprovalUseResult> TryUseAsync(
        string approvalId,
        int grantId,
        string intent,
        OperationScope scope,
        string argumentsFingerprint,
        string evidenceFingerprint,
        OperationId operationId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.OperationApprovals.SingleOrDefaultAsync(a => a.ApprovalId == approvalId, cancellationToken);
        if (row is null
            || row.McpGrantId != grantId
            || !string.Equals(row.Intent, intent, StringComparison.Ordinal)
            || row.WorkspaceId != scope.WorkspaceId
            || row.ContextId != scope.ContextId?.Value
            || !string.Equals(row.ArgumentsFingerprint, argumentsFingerprint, StringComparison.Ordinal))
            return ApprovalUseResult.NotFound;

        ExpireIfDue(row);
        switch ((ApprovalState)row.State)
        {
            case ApprovalState.Pending:
                return ApprovalUseResult.Pending;
            case ApprovalState.Denied:
                return ApprovalUseResult.Denied;
            case ApprovalState.Expired:
                await db.SaveChangesAsync(cancellationToken);
                return ApprovalUseResult.Expired;
            case ApprovalState.Consumed:
                return ApprovalUseResult.Consumed;
        }

        if (!string.Equals(row.EvidenceFingerprint, evidenceFingerprint, StringComparison.Ordinal))
            return ApprovalUseResult.Stale;

        // One use: the update only succeeds while the row is still Approved, so two racing callers cannot both win.
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var won = await db.OperationApprovals
            .Where(a => a.ApprovalId == approvalId && a.State == (int)ApprovalState.Approved)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, (int)ApprovalState.Consumed)
                .SetProperty(a => a.ConsumedAt, now)
                .SetProperty(a => a.ConsumedByOperationId, operationId.Value), cancellationToken);
        if (won != 1)
            return ApprovalUseResult.Consumed;
        logger?.LogInformation("AI approval {ApprovalId} used by operation {OperationId}: {Intent}, grant {GrantId}", approvalId, operationId.Value, intent, grantId);
        Changed?.Invoke();
        return ApprovalUseResult.Granted;
    }

    /// <summary>
    /// GrayMoon expires the pending and the approved, not yet used rows of a removed Feature, or of a whole removed Workspace
    /// when <paramref name="contextId"/> is null, inside the caller's transaction: nobody can be asked about them or use them
    /// any more, and nobody denied them. Returns how many. Only for <see cref="RemovedContextApprovals"/>.
    /// </summary>
    internal static Task<int> ExpireRowsOfRemovedAsync(AppDbContext db, int workspaceId, int? contextId, DateTime now, CancellationToken cancellationToken) =>
        db.OperationApprovals
            .Where(a => a.WorkspaceId == workspaceId && (contextId == null || a.ContextId == contextId)
                && (a.State == (int)ApprovalState.Pending || a.State == (int)ApprovalState.Approved) && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, (int)ApprovalState.Expired), cancellationToken);

    /// <summary>For <see cref="RemovedContextApprovals"/>, once the transaction of <see cref="ExpireRowsOfRemovedAsync"/> is committed.</summary>
    internal void NotifyChanged() => Changed?.Invoke();

    private async Task<bool> DecideAsync(string approvalId, ApprovalState decision, string? placedBy, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.OperationApprovals.SingleOrDefaultAsync(a => a.ApprovalId == approvalId, cancellationToken);
        if (row is null)
            return false;

        ExpireIfDue(row);
        if (row.State != (int)ApprovalState.Pending)
        {
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }

        var decidedAt = timeProvider.GetUtcNow().UtcDateTime;
        row.State = (int)decision;
        row.DecidedAt = decidedAt;
        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("AI approval {ApprovalId} {Decision} by a person: {Intent}, grant {GrantId}, {WaitedSeconds:0} s after the request",
            approvalId, decision == ApprovalState.Approved ? "approved" : "denied", row.Intent, row.McpGrantId, (decidedAt - row.RequestedAt).TotalSeconds);

        if (decision == ApprovalState.Denied)
        {
            var scope = row.ContextId is { } c
                ? OperationScope.Context(row.WorkspaceId, new WorkspaceFeatureContextId(c))
                : OperationScope.Structural(row.WorkspaceId);
            await holds.PlaceAsync(scope, OperationHoldReason.ApprovalDenied, operationId: null, placedBy ?? "GrayMoon");
        }

        Changed?.Invoke();
        return true;
    }

    private OperationApprovalRecord ExpireIfDue(OperationApprovalRecord row)
    {
        if (row.State is (int)ApprovalState.Pending or (int)ApprovalState.Approved
            && timeProvider.GetUtcNow().UtcDateTime >= row.ExpiresAt)
            row.State = (int)ApprovalState.Expired;
        return row;
    }

    private static OperationApproval ToApproval(OperationApprovalRecord row) => new(
        row.ApprovalId,
        row.McpGrantId,
        row.Intent,
        row.ContextId is { } c ? OperationScope.Context(row.WorkspaceId, new WorkspaceFeatureContextId(c)) : OperationScope.Structural(row.WorkspaceId),
        row.ArgumentsFingerprint,
        row.EvidenceFingerprint,
        row.Summary,
        (ApprovalState)row.State,
        new DateTimeOffset(DateTime.SpecifyKind(row.RequestedAt, DateTimeKind.Utc)),
        new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAt, DateTimeKind.Utc)),
        row.DecidedAt is { } d ? new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)) : null,
        row.ConsumedByOperationId is { } usedBy ? new OperationId(usedBy) : null);
}
