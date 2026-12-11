using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Operations;

public enum IntegrationAuthorizationState
{
    Pending,
    Approved,
    Denied,
    Expired,
    Revoked,

    /// <summary>A run started with it; it stays active for that run until it ends, expires or is revoked.</summary>
    Running,

    /// <summary>The run ended. Never used again.</summary>
    Closed,
}

public sealed record IntegrationAuthorization(
    string AuthorizationId,
    int GrantId,
    int WorkspaceId,
    int ContextId,
    IReadOnlySet<int> RepositoryIds,
    MergeMethod Method,
    int MaxWaves,
    string PlanFingerprint,
    string Summary,
    IntegrationAuthorizationState State,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt);

public enum IntegrationStartResult
{
    Started,
    Pending,
    Denied,
    Expired,
    Revoked,
    Used,
    NotFound,
}

/// <summary>
/// The integration workflow's authorizations (design 12.3.1). The agent requests one for a plan; only a person
/// approves, denies or revokes it, in GrayMoon (<see cref="ApproveAsync"/>, <see cref="DenyAsync"/>,
/// <see cref="RevokeAsync"/>; <c>HumanOnlyDecisionConventionTests</c>). An approved authorization starts exactly one run
/// for the same grant and Feature (<see cref="TryStartAsync"/>), is checked before every merge
/// (<see cref="CheckActiveAsync"/>) and is closed when the run ends. A denial holds AI work in the Feature.
/// </summary>
public sealed class IntegrationAuthorizationStore(
    IDbContextFactory<AppDbContext> dbContextFactory,
    OperationHoldStore holds,
    TimeProvider timeProvider)
{
    /// <summary>How long a request waits for a person.</summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(30);

    /// <summary>How long an approved authorization lasts, from the approval: a bounded run, never an open-ended grant.</summary>
    public static readonly TimeSpan RunLifetime = TimeSpan.FromHours(4);

    public const int DefaultMaxWaves = 10;
    private const int SummaryLimit = 4000;

    /// <summary>Raised after an authorization is requested, decided, started or closed (the AI Operations page re-reads).</summary>
    public event Action? Changed;

    public async Task<IntegrationAuthorization> RequestAsync(
        int grantId, int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds,
        MergeMethod method, int maxWaves, string planFingerprint, string summary, CancellationToken cancellationToken = default)
    {
        var now = Now;
        var row = new IntegrationAuthorizationRecord
        {
            AuthorizationId = OperationId.New().Value,
            McpGrantId = grantId,
            WorkspaceId = workspaceId,
            ContextId = contextId.Value,
            RepositoryIds = string.Join(",", repositoryIds.Distinct().Order()),
            Method = (int)method,
            MaxWaves = maxWaves,
            PlanFingerprint = planFingerprint,
            Summary = summary.Length <= SummaryLimit ? summary : summary[..(SummaryLimit - 3)] + "...",
            State = (int)IntegrationAuthorizationState.Pending,
            RequestedAt = now,
            ExpiresAt = now + RequestLifetime,
        };
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        db.IntegrationAuthorizations.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        Changed?.Invoke();
        return ToAuthorization(row);
    }

    public async Task<IntegrationAuthorization?> GetAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.IntegrationAuthorizations.AsNoTracking().SingleOrDefaultAsync(a => a.AuthorizationId == authorizationId, cancellationToken);
        return row is null ? null : ToAuthorization(ExpireIfDue(row));
    }

    /// <summary>The requests waiting for a person, oldest first. For the GrayMoon UI only.</summary>
    public async Task<IReadOnlyList<IntegrationAuthorization>> ListPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.IntegrationAuthorizations.AsNoTracking()
            .Where(a => a.State == (int)IntegrationAuthorizationState.Pending)
            .OrderBy(a => a.RequestedAt)
            .ToListAsync(cancellationToken);
        return rows.Select(ExpireIfDue).Where(r => r.State == (int)IntegrationAuthorizationState.Pending).Select(ToAuthorization).ToList();
    }

    /// <summary>The requests waiting for a person and the approved or running authorizations a person can revoke, oldest first.</summary>
    public async Task<IReadOnlyList<IntegrationAuthorization>> ListOpenAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.IntegrationAuthorizations.AsNoTracking()
            .Where(a => a.State == (int)IntegrationAuthorizationState.Pending
                        || a.State == (int)IntegrationAuthorizationState.Approved
                        || a.State == (int)IntegrationAuthorizationState.Running)
            .OrderBy(a => a.RequestedAt)
            .ToListAsync(cancellationToken);
        return rows.Select(ExpireIfDue).Where(r => r.State != (int)IntegrationAuthorizationState.Expired).Select(ToAuthorization).ToList();
    }

    /// <summary>A person approves, in GrayMoon. The authorization then lasts <see cref="RunLifetime"/>.</summary>
    public async Task<bool> ApproveAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var approved = await db.IntegrationAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State == (int)IntegrationAuthorizationState.Pending && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, (int)IntegrationAuthorizationState.Approved)
                .SetProperty(a => a.DecidedAt, now)
                .SetProperty(a => a.ExpiresAt, now + RunLifetime), cancellationToken) == 1;
        if (approved)
            Changed?.Invoke();
        return approved;
    }

    /// <summary>A person denies, in GrayMoon: AI work in the Feature is held until a person resumes it.</summary>
    public async Task<bool> DenyAsync(string authorizationId, string placedBy, CancellationToken cancellationToken = default)
    {
        var row = await DecideAsync(authorizationId, [IntegrationAuthorizationState.Pending], IntegrationAuthorizationState.Denied, cancellationToken);
        if (row is null)
            return false;
        holds.Place(OperationScope.Context(row.WorkspaceId, new WorkspaceFeatureContextId(row.ContextId)), OperationHoldReason.ApprovalDenied, operationId: null, placedBy);
        return true;
    }

    /// <summary>A person revokes an approved or running authorization, in GrayMoon: no merge starts after this.</summary>
    public async Task<bool> RevokeAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        await DecideAsync(authorizationId, [IntegrationAuthorizationState.Approved, IntegrationAuthorizationState.Running], IntegrationAuthorizationState.Revoked, cancellationToken) is not null;

    /// <summary>Starts the one run an approved authorization allows, for the grant and Feature it was made for.</summary>
    public async Task<IntegrationStartResult> TryStartAsync(string authorizationId, int grantId, int workspaceId, int contextId, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(authorizationId, cancellationToken);
        if (current is null || current.GrantId != grantId || current.WorkspaceId != workspaceId || current.ContextId != contextId)
            return IntegrationStartResult.NotFound;
        switch (current.State)
        {
            case IntegrationAuthorizationState.Pending: return IntegrationStartResult.Pending;
            case IntegrationAuthorizationState.Denied: return IntegrationStartResult.Denied;
            case IntegrationAuthorizationState.Expired: return IntegrationStartResult.Expired;
            case IntegrationAuthorizationState.Revoked: return IntegrationStartResult.Revoked;
            case IntegrationAuthorizationState.Running or IntegrationAuthorizationState.Closed: return IntegrationStartResult.Used;
        }

        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var won = await db.IntegrationAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State == (int)IntegrationAuthorizationState.Approved && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, (int)IntegrationAuthorizationState.Running), cancellationToken);
        if (won != 1)
            return IntegrationStartResult.Used;
        Changed?.Invoke();
        return IntegrationStartResult.Started;
    }

    /// <summary>Null while a running authorization is still active; otherwise why the run must not merge again.</summary>
    public async Task<string?> CheckActiveAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(authorizationId, cancellationToken);
        return current?.State switch
        {
            IntegrationAuthorizationState.Running => null,
            IntegrationAuthorizationState.Revoked => "A person revoked the integration authorization; nothing more is merged.",
            IntegrationAuthorizationState.Expired => "The integration authorization expired; nothing more is merged. A person can authorize a new plan.",
            _ => "The integration authorization is no longer active; nothing more is merged.",
        };
    }

    /// <summary>The run ended: the authorization is never used again.</summary>
    public async Task CloseAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await db.IntegrationAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State != (int)IntegrationAuthorizationState.Revoked && a.State != (int)IntegrationAuthorizationState.Denied)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, (int)IntegrationAuthorizationState.Closed)
                .SetProperty(a => a.ClosedAt, now), cancellationToken);
        Changed?.Invoke();
    }

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    private async Task<IntegrationAuthorizationRecord?> DecideAsync(
        string authorizationId, IntegrationAuthorizationState[] from, IntegrationAuthorizationState to, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.IntegrationAuthorizations.SingleOrDefaultAsync(a => a.AuthorizationId == authorizationId, cancellationToken);
        if (row is null || !from.Contains((IntegrationAuthorizationState)ExpireIfDue(row).State))
            return null;
        row.State = (int)to;
        row.DecidedAt = Now;
        await db.SaveChangesAsync(cancellationToken);
        Changed?.Invoke();
        return row;
    }

    private IntegrationAuthorizationRecord ExpireIfDue(IntegrationAuthorizationRecord row)
    {
        if (row.State is (int)IntegrationAuthorizationState.Pending or (int)IntegrationAuthorizationState.Approved or (int)IntegrationAuthorizationState.Running
            && Now >= row.ExpiresAt)
            row.State = (int)IntegrationAuthorizationState.Expired;
        return row;
    }

    private static IntegrationAuthorization ToAuthorization(IntegrationAuthorizationRecord row) => new(
        row.AuthorizationId,
        row.McpGrantId,
        row.WorkspaceId,
        row.ContextId,
        row.RepositoryIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet(),
        (MergeMethod)row.Method,
        row.MaxWaves,
        row.PlanFingerprint,
        row.Summary,
        (IntegrationAuthorizationState)row.State,
        new DateTimeOffset(DateTime.SpecifyKind(row.RequestedAt, DateTimeKind.Utc)),
        new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAt, DateTimeKind.Utc)));
}
