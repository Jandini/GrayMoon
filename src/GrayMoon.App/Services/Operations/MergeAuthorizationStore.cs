using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Models.Operations;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Operations;

public enum MergeAuthorizationState
{
    Pending,
    Approved,
    Denied,
    Expired,
    Revoked,

    /// <summary>A run started with it; it stays active for that run until it ends, expires or is revoked.</summary>
    Running,

    /// <summary>The run ended, or the Feature was removed before one started (<see cref="RemovedContextApprovals"/>). Never used again.</summary>
    Closed,
}

public sealed record MergeAuthorization(
    string AuthorizationId,
    int GrantId,
    int WorkspaceId,
    int ContextId,
    IReadOnlySet<int> RepositoryIds,
    IReadOnlyDictionary<int, MergeMethod> Methods,
    int MaxWaves,
    bool ReturnToDefault,
    IReadOnlyList<string> PlanLines,
    string Summary,
    MergeAuthorizationState State,
    DateTimeOffset RequestedAt,
    DateTimeOffset ExpiresAt,
    bool Wrap = false)
{
    /// <summary>The plan line of a run that merges nothing and only removes a Feature with nothing left to merge.</summary>
    public const string OnlyRemovesFeatureLine = "0|the run|only removes the Feature|yes";

    /// <summary>The person authorizes the Feature's removal alone; the Agents page then does not speak of a merge.</summary>
    public bool OnlyRemovesFeature => PlanLines.Contains(OnlyRemovesFeatureLine);
}

public enum MergeStartResult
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
/// The merge workflow's authorizations (design 12.3.1). The agent requests one for a plan; only a person
/// approves, denies or revokes it, in GrayMoon (<see cref="ApproveAsync"/>, <see cref="DenyAsync"/>,
/// <see cref="RevokeAsync"/>; <c>HumanOnlyDecisionConventionTests</c>). An approved authorization starts exactly one run
/// for the same grant and Feature (<see cref="TryStartAsync"/>), is checked before every merge
/// (<see cref="CheckActiveAsync"/>) and is closed when the run ends. A denial holds AI work in the Feature.
/// </summary>
public sealed class MergeAuthorizationStore(
    IDbContextFactory<AppDbContext> dbContextFactory,
    OperationHoldStore holds,
    TimeProvider timeProvider,
    ILogger<MergeAuthorizationStore>? logger = null)
{
    /// <summary>How long a request waits for a person.</summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(30);

    /// <summary>How long an approved authorization lasts, from the approval: a bounded run, never an open-ended grant.</summary>
    public static readonly TimeSpan RunLifetime = TimeSpan.FromHours(4);

    public const int DefaultMaxWaves = 10;
    private const int SummaryLimit = 4000;
    private const int PerRepositoryMethod = -1;

    private static string Fingerprint(IReadOnlyList<string> lines) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines))));

    /// <summary>Raised after an authorization is requested, decided, started or closed (the Agents page re-reads).</summary>
    public event Action? Changed;

    /// <param name="requestedMethod">The method the caller asked for; null when each repository uses its own default.</param>
    /// <param name="planLines">What the person approves, one fact per line; a run compares them with the plan read again.</param>
    public async Task<MergeAuthorization> RequestAsync(
        int grantId, int workspaceId, WorkspaceFeatureContextId contextId, IReadOnlyCollection<int> repositoryIds,
        MergeMethod? requestedMethod, IReadOnlyDictionary<int, MergeMethod> methods, int maxWaves, bool returnToDefault,
        IReadOnlyList<string> planLines, string summary, CancellationToken cancellationToken = default, bool wrap = false)
    {
        var now = Now;
        var row = new MergeAuthorizationRecord
        {
            AuthorizationId = OperationId.New().Value,
            McpGrantId = grantId,
            WorkspaceId = workspaceId,
            ContextId = contextId.Value,
            RepositoryIds = string.Join(",", repositoryIds.Distinct().Order()),
            Method = requestedMethod is { } method ? (int)method : PerRepositoryMethod,
            Methods = string.Join(",", methods.OrderBy(m => m.Key).Select(m => $"{m.Key}={(int)m.Value}")),
            MaxWaves = maxWaves,
            ReturnToDefault = returnToDefault,
            Wrap = wrap,
            PlanFingerprint = Fingerprint(planLines),
            PlanLines = string.Join("\n", planLines),
            Summary = summary.Length <= SummaryLimit ? summary : summary[..(SummaryLimit - 3)] + "...",
            State = (int)MergeAuthorizationState.Pending,
            RequestedAt = now,
            ExpiresAt = now + RequestLifetime,
        };
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        db.MergeAuthorizations.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("Merge authorization {AuthorizationId} requested: grant {GrantId}, workspace {WorkspaceId}, context {ContextId}. {Summary}",
            row.AuthorizationId, grantId, workspaceId, contextId.Value, row.Summary);
        Changed?.Invoke();
        return ToAuthorization(row);
    }

    /// <summary>
    /// The authorization once a person decided it (or it expired), or as it still is after <paramref name="wait"/>. A
    /// decision only changes a row, so this is what lets a waiting MCP call go on by itself.
    /// </summary>
    public async Task<MergeAuthorization?> WaitForDecisionAsync(string authorizationId, TimeSpan wait, CancellationToken cancellationToken = default)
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
                var current = await GetAsync(authorizationId, cancellationToken);
                var remaining = deadline - timeProvider.GetUtcNow();
                if (current is not { State: MergeAuthorizationState.Pending } || remaining <= TimeSpan.Zero)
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

    public async Task<MergeAuthorization?> GetAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.MergeAuthorizations.AsNoTracking().SingleOrDefaultAsync(a => a.AuthorizationId == authorizationId, cancellationToken);
        return row is null ? null : ToAuthorization(ExpireIfDue(row));
    }

    /// <summary>The requests waiting for a person, oldest first. For the GrayMoon UI only.</summary>
    public async Task<IReadOnlyList<MergeAuthorization>> ListPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.MergeAuthorizations.AsNoTracking()
            .Where(a => a.State == (int)MergeAuthorizationState.Pending)
            .OrderBy(a => a.RequestedAt)
            .ToListAsync(cancellationToken);
        return rows.Select(ExpireIfDue).Where(r => r.State == (int)MergeAuthorizationState.Pending).Select(ToAuthorization).ToList();
    }

    /// <summary>The requests waiting for a person and the approved or running authorizations a person can revoke, oldest first.</summary>
    public async Task<IReadOnlyList<MergeAuthorization>> ListOpenAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.MergeAuthorizations.AsNoTracking()
            .Where(a => a.State == (int)MergeAuthorizationState.Pending
                        || a.State == (int)MergeAuthorizationState.Approved
                        || a.State == (int)MergeAuthorizationState.Running)
            .OrderBy(a => a.RequestedAt)
            .ToListAsync(cancellationToken);
        return rows.Select(ExpireIfDue).Where(r => r.State != (int)MergeAuthorizationState.Expired).Select(ToAuthorization).ToList();
    }

    /// <summary>A person approves, in GrayMoon. The authorization then lasts <see cref="RunLifetime"/>.</summary>
    public async Task<bool> ApproveAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var approved = await db.MergeAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State == (int)MergeAuthorizationState.Pending && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, (int)MergeAuthorizationState.Approved)
                .SetProperty(a => a.DecidedAt, now)
                .SetProperty(a => a.ExpiresAt, now + RunLifetime), cancellationToken) == 1;
        if (approved)
        {
            logger?.LogInformation("Merge authorization {AuthorizationId} approved by a person", authorizationId);
            Changed?.Invoke();
        }

        return approved;
    }

    /// <summary>A person denies, in GrayMoon: AI work in the Feature is held until a person resumes it.</summary>
    public async Task<bool> DenyAsync(string authorizationId, string placedBy, CancellationToken cancellationToken = default)
    {
        var row = await DecideAsync(authorizationId, [MergeAuthorizationState.Pending], MergeAuthorizationState.Denied, cancellationToken);
        if (row is null)
            return false;
        await holds.PlaceAsync(OperationScope.Context(row.WorkspaceId, new WorkspaceFeatureContextId(row.ContextId)), OperationHoldReason.ApprovalDenied, operationId: null, placedBy);
        return true;
    }

    /// <summary>A person revokes an approved or running authorization, in GrayMoon: no merge starts after this.</summary>
    public async Task<bool> RevokeAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        await DecideAsync(authorizationId, [MergeAuthorizationState.Approved, MergeAuthorizationState.Running], MergeAuthorizationState.Revoked, cancellationToken) is not null;

    /// <summary>Starts the one run an approved authorization allows, for the grant and Feature it was made for.</summary>
    public async Task<MergeStartResult> TryStartAsync(string authorizationId, int grantId, int workspaceId, int contextId, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(authorizationId, cancellationToken);
        if (current is null || current.GrantId != grantId || current.WorkspaceId != workspaceId || current.ContextId != contextId)
            return MergeStartResult.NotFound;
        switch (current.State)
        {
            case MergeAuthorizationState.Pending: return MergeStartResult.Pending;
            case MergeAuthorizationState.Denied: return MergeStartResult.Denied;
            case MergeAuthorizationState.Expired: return MergeStartResult.Expired;
            case MergeAuthorizationState.Revoked: return MergeStartResult.Revoked;
            case MergeAuthorizationState.Running or MergeAuthorizationState.Closed: return MergeStartResult.Used;
        }

        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var won = await db.MergeAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State == (int)MergeAuthorizationState.Approved && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, (int)MergeAuthorizationState.Running), cancellationToken);
        if (won != 1)
            return MergeStartResult.Used;
        logger?.LogInformation("Merge authorization {AuthorizationId} started its run: grant {GrantId}", authorizationId, grantId);
        Changed?.Invoke();
        return MergeStartResult.Started;
    }

    /// <summary>Null while a running authorization is still active; otherwise why the run must not merge again.</summary>
    public async Task<string?> CheckActiveAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        var current = await GetAsync(authorizationId, cancellationToken);
        if (current is { OnlyRemovesFeature: true })
        {
            return current.State switch
            {
                MergeAuthorizationState.Running => null,
                MergeAuthorizationState.Revoked => "A person revoked the authorization; the Feature was not removed.",
                MergeAuthorizationState.Expired => "The authorization expired; the Feature was not removed. A person can authorize a new plan.",
                _ => "The authorization is no longer active; the Feature was not removed.",
            };
        }

        return current?.State switch
        {
            MergeAuthorizationState.Running => null,
            MergeAuthorizationState.Revoked => "A person revoked the merge authorization; nothing more is merged.",
            MergeAuthorizationState.Expired => "The merge authorization expired; nothing more is merged. A person can authorize a new plan.",
            _ => "The merge authorization is no longer active; nothing more is merged.",
        };
    }

    /// <summary>The run ended: the authorization is never used again.</summary>
    public async Task CloseAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        await db.MergeAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State != (int)MergeAuthorizationState.Revoked && a.State != (int)MergeAuthorizationState.Denied)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, (int)MergeAuthorizationState.Closed)
                .SetProperty(a => a.ClosedAt, now), cancellationToken);
        Changed?.Invoke();
    }

    /// <summary>
    /// GrayMoon closes the pending and approved rows of a removed Feature, or of a whole removed Workspace when
    /// <paramref name="contextId"/> is null, inside the caller's transaction. A running one belongs to its run, which can be
    /// the one that removes the Feature and closes it at its end (<see cref="CloseAsync"/>). Returns how many. Only for
    /// <see cref="RemovedContextApprovals"/>.
    /// </summary>
    internal static Task<int> CloseRowsOfRemovedAsync(AppDbContext db, int workspaceId, int? contextId, DateTime now, CancellationToken cancellationToken) =>
        db.MergeAuthorizations
            .Where(a => a.WorkspaceId == workspaceId && (contextId == null || a.ContextId == contextId)
                && (a.State == (int)MergeAuthorizationState.Pending || a.State == (int)MergeAuthorizationState.Approved) && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, (int)MergeAuthorizationState.Closed)
                .SetProperty(a => a.ClosedAt, now), cancellationToken);

    /// <summary>For <see cref="RemovedContextApprovals"/>, once the transaction of <see cref="CloseRowsOfRemovedAsync"/> is committed.</summary>
    internal void NotifyChanged() => Changed?.Invoke();

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    private async Task<MergeAuthorizationRecord?> DecideAsync(
        string authorizationId, MergeAuthorizationState[] from, MergeAuthorizationState to, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.MergeAuthorizations.SingleOrDefaultAsync(a => a.AuthorizationId == authorizationId, cancellationToken);
        if (row is null || !from.Contains((MergeAuthorizationState)ExpireIfDue(row).State))
            return null;
        row.State = (int)to;
        row.DecidedAt = Now;
        await db.SaveChangesAsync(cancellationToken);
        logger?.LogInformation("Merge authorization {AuthorizationId} {Decision} by a person", authorizationId, to.ToString().ToLowerInvariant());
        Changed?.Invoke();
        return row;
    }

    private MergeAuthorizationRecord ExpireIfDue(MergeAuthorizationRecord row)
    {
        if (row.State is (int)MergeAuthorizationState.Pending or (int)MergeAuthorizationState.Approved or (int)MergeAuthorizationState.Running
            && Now >= row.ExpiresAt)
            row.State = (int)MergeAuthorizationState.Expired;
        return row;
    }

    private static MergeAuthorization ToAuthorization(MergeAuthorizationRecord row) => new(
        row.AuthorizationId,
        row.McpGrantId,
        row.WorkspaceId,
        row.ContextId,
        row.RepositoryIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToHashSet(),
        (row.Methods ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(m => m.Split('='))
            .ToDictionary(m => int.Parse(m[0]), m => (MergeMethod)int.Parse(m[1])),
        row.MaxWaves,
        row.ReturnToDefault,
        (row.PlanLines ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries),
        row.Summary,
        (MergeAuthorizationState)row.State,
        new DateTimeOffset(DateTime.SpecifyKind(row.RequestedAt, DateTimeKind.Utc)),
        new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresAt, DateTimeKind.Utc)),
        row.Wrap);
}
