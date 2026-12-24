using GrayMoon.App.Data;
using GrayMoon.App.Models.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Operations;

/// <summary>
/// The person's stops on AI work (design section "human abort hold"). A hold refuses every MCP mutation in its scope,
/// for every grant, at admission; it never refuses a person and never refuses a read. It is written to the database
/// before <see cref="Place"/> returns, so the abort or denial that placed it is acknowledged only once it is durable.
/// Released only by a person in GrayMoon (<see cref="ReleaseAsync"/>); no tool and no REST route can release one.
/// The active holds are cached in memory so admission can check them without I/O.
/// </summary>
public sealed class OperationHoldStore(
    IDbContextFactory<AppDbContext> dbContextFactory,
    TimeProvider timeProvider,
    ILogger<OperationHoldStore> logger)
{
    /// <summary>
    /// Held while a hold is checked and stored, so also while it waits for its turn to write. Never taken by code that a
    /// page runs: the write before it can be a transaction of that page, which then could not go on.
    /// </summary>
    private readonly object _storing = new();

    /// <summary>Guards <see cref="_active"/> only; never held across I/O.</summary>
    private readonly object _gate = new();

    /// <summary>Raised after a hold is placed or released (the Agents page and its navigation count re-read).</summary>
    public event Action? Changed;
    private List<OperationHold> _active = [];
    private bool _loaded;

    /// <summary>Loads the active holds. Called once at App start, after the migrations.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.OperationHolds.AsNoTracking().Where(h => h.ReleasedAt == null).ToListAsync(cancellationToken);
        lock (_gate)
        {
            _active = rows.Select(ToHold).ToList();
            _loaded = true;
        }
    }

    /// <summary>
    /// The hold that refuses an AI start of <paramref name="scope"/>, or null. Waits for a hold that is being stored, so an
    /// agent cannot slip in meanwhile. Only for the admission of AI work, which never runs on a page's thread.
    /// </summary>
    public OperationHold? FindHolding(OperationScope scope)
    {
        EnsureLoaded();
        lock (_storing)
        {
            lock (_gate)
                return _active.FirstOrDefault(h => h.Holds(scope));
        }
    }

    /// <summary>The stored holds, for the UI. Does not wait for one that is being stored; <see cref="Changed"/> follows it.</summary>
    public IReadOnlyList<OperationHold> ListActive(int? workspaceId = null)
    {
        EnsureLoaded();
        lock (_gate)
            return _active.Where(h => workspaceId is null || h.WorkspaceId == workspaceId).ToList();
    }

    /// <summary>
    /// Places a hold on <paramref name="scope"/> (a context, or the whole Workspace for a structural scope) and writes
    /// it before returning. Synchronous on purpose: a person's Abort is acknowledged only after the hold is durable.
    /// A scope already held by an active hold gets no second row. Blocks its thread while other writes are before it, so a
    /// page calls <see cref="PlaceAsync"/>.
    /// </summary>
    public OperationHold Place(OperationScope scope, OperationHoldReason reason, OperationId? operationId, string placedBy)
    {
        EnsureLoaded();
        OperationHold placed;
        lock (_storing)
        {
            OperationHold? existing;
            lock (_gate)
                existing = _active.FirstOrDefault(h => h.WorkspaceId == scope.WorkspaceId && h.ContextId == scope.ContextId);
            if (existing is not null)
                return existing;

            var row = new OperationHoldRecord
            {
                WorkspaceId = scope.WorkspaceId,
                ContextId = scope.ContextId?.Value,
                Reason = (int)reason,
                OperationId = operationId?.Value,
                PlacedBy = placedBy.Length <= 200 ? placedBy : placedBy[..200],
                PlacedAt = timeProvider.GetUtcNow().UtcDateTime,
            };
            using (var db = dbContextFactory.CreateDbContext())
            {
                db.OperationHolds.Add(row);
                db.SaveChanges();
            }

            var hold = ToHold(row);
            lock (_gate)
                _active.Add(hold);
            logger.LogInformation("AI work is held in {Scope} ({Reason}) by {PlacedBy}", scope, reason, placedBy);
            placed = hold;
        }

        Changed?.Invoke();
        return placed;
    }

    /// <summary>
    /// <see cref="Place"/> on a thread of its own, for a caller that a page's circuit can be waiting on: blocking the
    /// circuit would also stop a transaction it runs, and the hold would wait for that transaction.
    /// </summary>
    public Task<OperationHold> PlaceAsync(OperationScope scope, OperationHoldReason reason, OperationId? operationId, string placedBy) =>
        Task.Run(() => Place(scope, reason, operationId, placedBy));

    /// <summary>A person resumes AI work in the hold's scope. Starts nothing again. Returns false for an unknown or released hold.</summary>
    public async Task<bool> ReleaseAsync(int holdId, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.OperationHolds.SingleOrDefaultAsync(h => h.OperationHoldRecordId == holdId && h.ReleasedAt == null, cancellationToken);
        if (row is null)
            return false;

        row.ReleasedAt = timeProvider.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
        lock (_gate)
            _active.RemoveAll(h => h.HoldId == holdId);
        logger.LogInformation("AI hold {HoldId} on workspace {WorkspaceId} was released", holdId, row.WorkspaceId);
        Changed?.Invoke();
        return true;
    }

    private void EnsureLoaded()
    {
        if (Volatile.Read(ref _loaded))
            return;

        // Normally loaded at start; a caller that comes first (a test, a tool during start-up) loads it here.
        var rows = LoadRows();
        lock (_gate)
        {
            if (_loaded)
                return;
            _active = rows.Select(ToHold).ToList();
            _loaded = true;
        }
    }

    private List<OperationHoldRecord> LoadRows()
    {
        using var db = dbContextFactory.CreateDbContext();
        return db.OperationHolds.AsNoTracking().Where(h => h.ReleasedAt == null).ToList();
    }

    private static OperationHold ToHold(OperationHoldRecord row) => new(
        row.OperationHoldRecordId,
        row.WorkspaceId,
        row.ContextId is { } c ? new WorkspaceFeatureContextId(c) : null,
        (OperationHoldReason)row.Reason,
        row.OperationId is { } id ? new OperationId(id) : null,
        row.PlacedBy,
        new DateTimeOffset(DateTime.SpecifyKind(row.PlacedAt, DateTimeKind.Utc)));
}
