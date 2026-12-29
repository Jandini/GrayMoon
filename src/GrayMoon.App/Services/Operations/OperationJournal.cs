using System.Text.Json;
using System.Text.Json.Serialization;
using GrayMoon.App.Data;
using GrayMoon.App.Models.Operations;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Operations;

/// <summary>A journal row as readers see it: the receipt of an AI operation that may have settled long ago or before a restart.</summary>
public sealed record OperationReceiptView(
    OperationId Id,
    string Intent,
    OperationScope Scope,
    OperationOrigin Origin,
    int? GrantId,
    string ActorLabel,
    ExecutionState State,
    OperationOutcomeStatus? Outcome,
    bool Unclassified,
    string? Summary,
    IReadOnlyList<OperationTargetResult> Targets,
    OperationOrigin? CancelOrigin,
    string? CancelActorLabel,
    string? CancelReason,
    DateTime? CancelRequestedAt,
    DateTime AcceptedAt,
    DateTime? SettledAt,
    string? AuthorizationId = null,
    OperationReportDetail? Detail = null);

/// <summary>
/// The durable journal of AI (MCP) operations (coordinator contract, step C). The coordinator writes a row when an MCP
/// operation's work starts, before the work can change anything, and again when it settles, before the lock is
/// released. At App start every row that never settled becomes RecoveryRequired with outcome Unknown: GrayMoon never
/// runs it again. Settled rows are pruned after <see cref="RetentionDays"/> days or past <see cref="KeptPerWorkspace"/>
/// per Workspace; a RecoveryRequired row is kept until a person resolves it.
/// </summary>
public sealed class OperationJournal(
    IDbContextFactory<AppDbContext> dbContextFactory,
    TimeProvider timeProvider,
    ILogger<OperationJournal> logger)
{
    public const int RetentionDays = 7;
    public const int KeptPerWorkspace = 1000;
    internal const int SummaryLimit = 2000;
    internal const int TargetLimit = 200;
    internal const int TargetMessageLimit = 300;

    internal const string RecoveryText =
        "GrayMoon stopped while this operation ran. What it changed is not known; check the repositories before you run it again.";

    private static readonly JsonSerializerOptions TargetJson = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The first write: the operation is Running and nothing has happened yet. Throws when the row cannot be written.</summary>
    public async Task RecordStartedAsync(WorkspaceOperation operation, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        db.OperationReceipts.Add(new OperationReceipt
        {
            OperationId = operation.Id.Value,
            Intent = operation.Descriptor.Intent,
            WorkspaceId = operation.WorkspaceId,
            ContextId = operation.ContextId?.Value,
            Origin = (int)operation.Actor.Origin,
            McpGrantId = GrantIdOf(operation.Actor),
            ActorLabel = Bound(operation.Actor.Label, 200)!,
            IdempotencyKey = operation.IdempotencyKey,
            ArgumentsFingerprint = operation.ArgumentsFingerprint,
            AuthorizationId = operation.WorkAuthorizationId,
            ExecutionState = (int)ExecutionState.Running,
            AcceptedAt = operation.StartedAt.UtcDateTime,
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The settle write: outcome, per-target results and the cancel request. Called before the lock is released.</summary>
    public async Task RecordSettledAsync(WorkspaceOperation operation)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync();
        var row = await db.OperationReceipts.SingleOrDefaultAsync(r => r.OperationId == operation.Id.Value);
        if (row is null)
        {
            logger.LogWarning("Operation {OperationId} settled without a journal row; nothing was recorded.", operation.Id);
            return;
        }

        var outcome = operation.RecordedOutcome;
        row.ExecutionState = (int)(outcome == OperationOutcomeStatus.Unknown ? ExecutionState.RecoveryRequired : ExecutionState.Settled);
        row.Outcome = outcome is null ? null : (int)outcome.Value;
        row.Unclassified = operation.Unclassified;
        row.Summary = Bound(operation.OutcomeMessage, SummaryLimit);
        row.TargetsJson = SerializeResults(operation.Targets, operation.OutcomeDetail);
        if (operation.CancelRequest is { } cancel)
        {
            row.CancelOrigin = (int)cancel.Actor.Origin;
            row.CancelActorLabel = Bound(cancel.Actor.Label, 200);
            row.CancelReason = Bound(cancel.Reason, 500);
            row.CancelRequestedAt = cancel.RequestedAt.UtcDateTime;
        }

        row.SettledAt = timeProvider.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// At App start: every row that never settled is RecoveryRequired with outcome Unknown. Returns how many. Never
    /// starts any work again.
    /// </summary>
    public async Task<int> MarkUnfinishedForRecoveryAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var unfinished = await db.OperationReceipts
            .Where(r => r.ExecutionState != (int)ExecutionState.Settled && r.ExecutionState != (int)ExecutionState.RecoveryRequired)
            .ToListAsync(cancellationToken);
        foreach (var row in unfinished)
        {
            row.ExecutionState = (int)ExecutionState.RecoveryRequired;
            row.Outcome = (int)OperationOutcomeStatus.Unknown;
            row.Summary = RecoveryText;
            row.SettledAt = timeProvider.GetUtcNow().UtcDateTime;
        }

        await db.SaveChangesAsync(cancellationToken);
        if (unfinished.Count > 0)
            logger.LogWarning("{Count} AI operation(s) were running when GrayMoon stopped; they need review and were not run again.", unfinished.Count);
        return unfinished.Count;
    }

    /// <summary>
    /// A person reviewed an operation that was running when GrayMoon stopped, in GrayMoon. The row becomes Settled and
    /// keeps its Unknown outcome; nothing is run again. False when the row is not RecoveryRequired.
    /// </summary>
    public async Task<bool> ResolveRecoveryAsync(OperationId id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var resolved = await db.OperationReceipts
            .Where(r => r.OperationId == id.Value && r.ExecutionState == (int)ExecutionState.RecoveryRequired)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ExecutionState, (int)ExecutionState.Settled), cancellationToken);
        return resolved == 1;
    }

    /// <summary>Deletes settled rows past the retention. Never an unsettled or RecoveryRequired row. Returns how many.</summary>
    public async Task<int> PruneAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var cutoff = timeProvider.GetUtcNow().UtcDateTime.AddDays(-RetentionDays);
        var settled = (int)ExecutionState.Settled;
        var old = await db.OperationReceipts
            .Where(r => r.ExecutionState == settled && r.SettledAt != null && r.SettledAt < cutoff)
            .ToListAsync(cancellationToken);

        var surplus = new List<OperationReceipt>();
        var crowded = await db.OperationReceipts
            .Where(r => r.ExecutionState == settled)
            .GroupBy(r => r.WorkspaceId)
            .Where(g => g.Count() > KeptPerWorkspace)
            .Select(g => g.Key)
            .ToListAsync(cancellationToken);
        foreach (var workspaceId in crowded)
        {
            surplus.AddRange(await db.OperationReceipts
                .Where(r => r.WorkspaceId == workspaceId && r.ExecutionState == settled)
                .OrderByDescending(r => r.OperationReceiptId)
                .Skip(KeptPerWorkspace)
                .ToListAsync(cancellationToken));
        }

        var doomed = old.Concat(surplus).DistinctBy(r => r.OperationReceiptId).ToList();
        db.OperationReceipts.RemoveRange(doomed);
        await db.SaveChangesAsync(cancellationToken);
        return doomed.Count;
    }

    /// <summary>The operation a grant started under <paramref name="idempotencyKey"/> for <paramref name="intent"/>, with its fingerprint.</summary>
    public async Task<(OperationId Id, string? Fingerprint)?> FindByKeyAsync(int grantId, string intent, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.OperationReceipts.AsNoTracking()
            .Where(r => r.McpGrantId == grantId && r.Intent == intent && r.IdempotencyKey == idempotencyKey)
            .Select(r => new { r.OperationId, r.ArgumentsFingerprint })
            .FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : (new OperationId(row.OperationId), row.ArgumentsFingerprint);
    }

    public async Task<OperationReceiptView?> GetAsync(OperationId id, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.OperationReceipts.AsNoTracking().SingleOrDefaultAsync(r => r.OperationId == id.Value, cancellationToken);
        return row is null ? null : ToView(row);
    }

    /// <summary>
    /// Newest first, at most <paramref name="limit"/>, after the row id <paramref name="beforeReceiptId"/> (a stable
    /// cursor). Filters are optional.
    /// </summary>
    public async Task<(IReadOnlyList<OperationReceiptView> Items, int? NextCursor)> ListAsync(
        int? workspaceId,
        int? grantId,
        bool unresolvedOnly,
        int limit,
        int? beforeReceiptId,
        CancellationToken cancellationToken = default)
    {
        limit = Math.Clamp(limit, 1, 100);
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = db.OperationReceipts.AsNoTracking().AsQueryable();
        if (workspaceId is { } w)
            query = query.Where(r => r.WorkspaceId == w);
        if (grantId is { } g)
            query = query.Where(r => r.McpGrantId == g);
        if (unresolvedOnly)
            query = query.Where(r => r.ExecutionState != (int)ExecutionState.Settled);
        if (beforeReceiptId is { } before)
            query = query.Where(r => r.OperationReceiptId < before);

        var rows = await query.OrderByDescending(r => r.OperationReceiptId).Take(limit + 1).ToListAsync(cancellationToken);
        var next = rows.Count > limit ? rows[limit - 1].OperationReceiptId : (int?)null;
        return (rows.Take(limit).Select(ToView).ToList(), next);
    }

    internal static int? GrantIdOf(OperationActor actor) =>
        actor.Origin == OperationOrigin.Mcp && actor.Id.StartsWith("grant:", StringComparison.Ordinal)
        && int.TryParse(actor.Id.AsSpan("grant:".Length), out var id)
            ? id
            : null;

    private static OperationReceiptView ToView(OperationReceipt row) => ToView(row, DeserializeResults(row.TargetsJson));

    private static OperationReceiptView ToView(OperationReceipt row, StoredResults results) => new(
        new OperationId(row.OperationId),
        row.Intent,
        row.ContextId is { } c ? OperationScope.Context(row.WorkspaceId, new WorkspaceFeatureContextId(c)) : OperationScope.Structural(row.WorkspaceId),
        (OperationOrigin)row.Origin,
        row.McpGrantId,
        row.ActorLabel,
        (ExecutionState)row.ExecutionState,
        row.Outcome is { } o ? (OperationOutcomeStatus)o : null,
        row.Unclassified,
        row.Summary,
        results.Targets,
        row.CancelOrigin is { } co ? (OperationOrigin)co : null,
        row.CancelActorLabel,
        row.CancelReason,
        row.CancelRequestedAt,
        row.AcceptedAt,
        row.SettledAt,
        row.AuthorizationId,
        results.Detail);

    private sealed record StoredResults(OperationTargetResult[] Targets, OperationReportDetail? Detail);

    /// <summary>
    /// The targets as a list, or with the detail of the report as an object that holds both. Each is a format of its own: most
    /// operations have no detail, and the rows of an earlier GrayMoon are lists.
    /// </summary>
    private static string? SerializeResults(IReadOnlyList<OperationTargetResult> targets, OperationReportDetail? detail)
    {
        if (targets.Count == 0 && detail is null)
            return null;
        var bounded = targets.Take(TargetLimit).Select(t => t with { Target = Bound(t.Target, 200)!, Message = Bound(t.Message, TargetMessageLimit), Detail = Bound(t.Detail) }).ToArray();
        return detail is null
            ? JsonSerializer.Serialize(bounded, TargetJson)
            : JsonSerializer.Serialize(new StoredResults(bounded, detail), TargetJson);
    }

    private static StoredResults DeserializeResults(string? json) =>
        string.IsNullOrEmpty(json) ? new StoredResults([], null)
        : json[0] == '{' ? JsonSerializer.Deserialize<StoredResults>(json, TargetJson)!
        : new StoredResults(JsonSerializer.Deserialize<OperationTargetResult[]>(json, TargetJson) ?? [], null);

    private static OperationTargetDetail? Bound(OperationTargetDetail? detail) => detail is null ? null : detail with
    {
        Folder = Bound(detail.Folder, TargetMessageLimit),
        Branch = Bound(detail.Branch, TargetMessageLimit),
        ParentBranch = Bound(detail.ParentBranch, TargetMessageLimit),
        BaseCommit = Bound(detail.BaseCommit, TargetMessageLimit),
        Reason = Bound(detail.Reason, TargetMessageLimit),
        NextAction = Bound(detail.NextAction, TargetMessageLimit),
        UsedDefaultBranch = Bound(detail.UsedDefaultBranch, TargetMessageLimit),
        PublishedParent = Bound(detail.PublishedParent, TargetMessageLimit),
        UnpublishedParent = Bound(detail.UnpublishedParent, TargetMessageLimit),
    };

    private static string? Bound(string? text, int limit) =>
        text is null || text.Length <= limit ? text : text[..(limit - 3)] + "...";
}
