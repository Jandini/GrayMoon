using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GrayMoon.App.Data;
using GrayMoon.App.Models.Operations;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Operations;

/// <summary>Stored as an integer. The filtered unique index of the table names Pending and Approved by value.</summary>
public enum WorkAuthorizationState
{
    Pending = 0,
    Approved = 1,
    Denied = 2,
    Expired = 3,
    Revoked = 4,

    /// <summary>The agent gave it back (<c>gm_authorization</c> release), or its Feature was removed (<see cref="RemovedContextApprovals"/>).</summary>
    Closed = 5,
}

/// <summary>A work authorization as readers see it. A row past its time reads as <see cref="WorkAuthorizationState.Expired"/>.</summary>
/// <param name="Capabilities">Commit, or Commit and RemotePush.</param>
/// <param name="Note">What the agent wrote, for the person. Never a fact GrayMoon vouches for.</param>
/// <param name="ExpiresAt">Pending: when the request lapses. Approved: when the authorization ends.</param>
public sealed record WorkAuthorization(
    string AuthorizationId,
    int GrantId,
    int WorkspaceId,
    int ContextId,
    McpCapabilities Capabilities,
    string? Note,
    int? RequestedHours,
    WorkAuthorizationState State,
    DateTimeOffset RequestedAt,
    DateTimeOffset? DecidedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LastUsedAt)
{
    /// <summary>The lifetime the approval offers first: the default, or the shorter one the agent asked for.</summary>
    public TimeSpan SuggestedLifetime =>
        RequestedHours is { } hours && TimeSpan.FromHours(hours) < WorkAuthorizationStore.DefaultLifetime
            ? TimeSpan.FromHours(hours)
            : WorkAuthorizationStore.DefaultLifetime;
}

/// <summary>What a request led to: a new row, or the open one of the same grant and context.</summary>
/// <param name="Conflict">The open row has other capabilities than the ones asked for; nothing was requested.</param>
public sealed record WorkAuthorizationRequest(WorkAuthorization Authorization, bool Created, bool Conflict);

/// <summary>
/// The work authorizations: what a person lets one MCP grant commit, or commit and push, in one Feature for a time. The
/// agent requests one; only a person approves, denies or revokes it, in GrayMoon (<see cref="ApproveAsync"/>,
/// <see cref="DenyAsync"/>, <see cref="RevokeAsync"/>; <c>HumanOnlyDecisionConventionTests</c>). What it allows is decided
/// by <see cref="McpEffectiveAccess"/>, on every call. A denial only denies: unlike a merge authorization it places no
/// hold. Every transition is a conditional update, so of two decisions that race only one wins.
/// </summary>
public sealed class WorkAuthorizationStore(
    IDbContextFactory<AppDbContext> dbContextFactory,
    TimeProvider timeProvider,
    ILogger<WorkAuthorizationStore>? logger = null)
{
    /// <summary>How long a request waits for a person.</summary>
    public static readonly TimeSpan RequestLifetime = TimeSpan.FromMinutes(30);

    /// <summary>How long an approved authorization lasts unless the person chooses another time.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(8);

    public static readonly TimeSpan MinLifetime = TimeSpan.FromHours(1);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(7);

    /// <summary>The most hours an agent may ask for: it can only shorten the default.</summary>
    public const int MaxRequestedHours = 8;

    public const int NoteLimit = 500;

    private const int Pending = (int)WorkAuthorizationState.Pending;
    private const int Approved = (int)WorkAuthorizationState.Approved;

    /// <summary>
    /// Raised after an authorization is requested, decided, used, released, revoked or ended with its Feature (the Agents page re-reads). The change
    /// is stored by then, so a subscriber that throws is logged and changes neither the result nor the other subscribers.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Requests an authorization for a Feature, or returns the open one of this grant and context. The caller has
    /// checked that the context is a Feature and that the grant may be given <paramref name="capabilities"/>.
    /// </summary>
    public async Task<WorkAuthorizationRequest> RequestAsync(
        int grantId, int workspaceId, WorkspaceFeatureContextId contextId, McpCapabilities capabilities, string? note, int? hours,
        CancellationToken cancellationToken = default)
    {
        if (capabilities is not (McpCapabilities.Commit or (McpCapabilities.Commit | McpCapabilities.RemotePush)))
            throw new ArgumentException("A work authorization gives Commit, or Commit and RemotePush.", nameof(capabilities));
        if (hours is < 1 or > MaxRequestedHours)
            throw new ArgumentOutOfRangeException(nameof(hours), hours, $"An agent asks for 1 to {MaxRequestedHours} hours.");

        // Two requests at once: the unique index refuses the second insert, and reading again finds the first one's row.
        var result = await DbWriteConflict.RetryAsync(async () =>
        {
            var now = Now;
            await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
            await db.WorkAuthorizations
                .Where(a => a.McpGrantId == grantId && a.ContextId == contextId.Value && (a.State == Pending || a.State == Approved) && a.ExpiresAt <= now)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, (int)WorkAuthorizationState.Expired), cancellationToken);
            var open = await Open(db, grantId, contextId.Value, now).FirstOrDefaultAsync(cancellationToken);
            if (open is not null)
                return new WorkAuthorizationRequest(ToAuthorization(open), Created: false, Conflict: open.Capabilities != (int)capabilities);

            var row = new WorkAuthorizationRecord
            {
                AuthorizationId = "wa_" + RandomNumberGenerator.GetHexString(32, lowercase: true),
                McpGrantId = grantId,
                WorkspaceId = workspaceId,
                ContextId = contextId.Value,
                Capabilities = (int)capabilities,
                Note = CleanNote(note),
                RequestedHours = hours,
                State = Pending,
                RequestedAt = now,
                ExpiresAt = now + RequestLifetime,
            };
            db.WorkAuthorizations.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            return new WorkAuthorizationRequest(ToAuthorization(row), Created: true, Conflict: false);
        }, cancellationToken);

        if (result.Created)
        {
            logger?.LogInformation("Work authorization {AuthorizationId} requested: grant {GrantId}, workspace {WorkspaceId}, context {ContextId}, {Capabilities}",
                result.Authorization.AuthorizationId, grantId, workspaceId, contextId.Value, capabilities);
            RaiseChanged();
        }

        return result;
    }

    /// <summary>
    /// The authorization once a person decided it (or it lapsed), or as it still is after <paramref name="wait"/>. A
    /// decision only changes a row, so this is what lets a waiting MCP call go on by itself.
    /// </summary>
    public async Task<WorkAuthorization?> WaitForDecisionAsync(string authorizationId, TimeSpan wait, CancellationToken cancellationToken = default)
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
                if (current is not { State: WorkAuthorizationState.Pending } || remaining <= TimeSpan.Zero)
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

    public async Task<WorkAuthorization?> GetAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await db.WorkAuthorizations.AsNoTracking().SingleOrDefaultAsync(a => a.AuthorizationId == authorizationId, cancellationToken);
        return row is null ? null : ToAuthorization(row);
    }

    /// <summary>The pending or approved authorization of a grant in a context, unless its time has passed.</summary>
    public async Task<WorkAuthorization?> FindOpenAsync(int grantId, int contextId, CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await Open(db, grantId, contextId, Now).FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : ToAuthorization(row);
    }

    /// <summary>The requests waiting for a person, oldest first. For the GrayMoon UI only.</summary>
    public Task<IReadOnlyList<WorkAuthorization>> ListPendingAsync(CancellationToken cancellationToken = default) =>
        ListAsync(WorkAuthorizationState.Pending, cancellationToken);

    /// <summary>The approved authorizations a person can revoke, oldest first. For the GrayMoon UI only.</summary>
    public Task<IReadOnlyList<WorkAuthorization>> ListApprovedAsync(CancellationToken cancellationToken = default) =>
        ListAsync(WorkAuthorizationState.Approved, cancellationToken);

    /// <summary>A person approves, in GrayMoon, for <paramref name="lifetime"/> from now (<see cref="MinLifetime"/> to <see cref="MaxLifetime"/>).</summary>
    public async Task<bool> ApproveAsync(string authorizationId, TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        if (lifetime < MinLifetime || lifetime > MaxLifetime)
            throw new ArgumentOutOfRangeException(nameof(lifetime), lifetime, "A work authorization lasts 1 hour to 7 days.");

        var now = Now;
        var expiresAt = now + lifetime;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var approved = await db.WorkAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State == Pending && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, Approved)
                .SetProperty(a => a.DecidedAt, now)
                .SetProperty(a => a.ExpiresAt, expiresAt), cancellationToken) == 1;
        return Report(approved, authorizationId, $"approved by a person for {lifetime}");
    }

    /// <summary>A person denies, in GrayMoon. Nothing is held: the agent goes on with what it may do anyway.</summary>
    public Task<bool> DenyAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        DecideAsync(authorizationId, Pending, WorkAuthorizationState.Denied, "denied by a person", cancellationToken);

    /// <summary>A person revokes an approved authorization, in GrayMoon: no operation starts with it after this.</summary>
    public Task<bool> RevokeAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        DecideAsync(authorizationId, Approved, WorkAuthorizationState.Revoked, "revoked by a person", cancellationToken);

    /// <summary>The agent gives back its own pending or approved authorization. False when it is not that grant's or not open.</summary>
    public async Task<bool> ReleaseAsync(string authorizationId, int grantId, CancellationToken cancellationToken = default)
    {
        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var released = await db.WorkAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.McpGrantId == grantId && (a.State == Pending || a.State == Approved) && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, (int)WorkAuthorizationState.Closed), cancellationToken) == 1;
        return Report(released, authorizationId, "released by the agent");
    }

    /// <summary>
    /// Records that an admitted operation relies on the authorization, only while it is still approved and in time. False
    /// means the operation must do no work: it was revoked, released or ran out since it was read.
    /// </summary>
    public async Task<bool> TryUseAsync(string authorizationId, CancellationToken cancellationToken = default)
    {
        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var used = await db.WorkAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State == Approved && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.LastUsedAt, now), cancellationToken) == 1;
        if (used)
            RaiseChanged();
        return used;
    }

    /// <summary>
    /// A person stopped a running AI operation: the approved authorization of its grant in its context ends too. Called
    /// only by the operation coordinator, for a person's cancel. Synchronous like the hold it goes with: the cancel is
    /// acknowledged only after both are stored.
    /// </summary>
    internal bool RevokeForHumanCancel(int grantId, int contextId)
    {
        var now = Now;
        using var db = dbContextFactory.CreateDbContext();
        var revoked = db.WorkAuthorizations
            .Where(a => a.McpGrantId == grantId && a.ContextId == contextId && a.State == Approved && a.ExpiresAt > now)
            .ExecuteUpdate(s => s
                .SetProperty(a => a.State, (int)WorkAuthorizationState.Revoked)
                .SetProperty(a => a.DecidedAt, now)) > 0;
        if (revoked)
        {
            logger?.LogInformation("The work authorization of grant {GrantId} in context {ContextId} was revoked: a person stopped its operation", grantId, contextId);
            RaiseChanged();
        }

        return revoked;
    }

    /// <summary>
    /// Marks the open rows of a grant that is revoked or narrowed, inside the caller's transaction. Returns how many.
    /// </summary>
    /// <param name="narrowed">
    /// The grant as it is after the change: a row stays open while it is within the ceiling and still adds something to the
    /// base. Null for a grant that is revoked: every row ends.
    /// </param>
    internal static Task<int> RevokeRowsOfGrantAsync(
        AppDbContext db, int grantId, DateTime now, CancellationToken cancellationToken, McpCaller? narrowed = null)
    {
        var aboveCeiling = ~(int)(narrowed?.Ceiling ?? McpCapabilities.None);
        var extras = (int)(narrowed?.Extras ?? McpCapabilities.None);
        return db.WorkAuthorizations
            .Where(a => a.McpGrantId == grantId && (a.State == Pending || a.State == Approved) && a.ExpiresAt > now
                && ((a.Capabilities & aboveCeiling) != 0 || (a.Capabilities & extras) == 0))
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, (int)WorkAuthorizationState.Revoked)
                .SetProperty(a => a.DecidedAt, now), cancellationToken);
    }

    /// <summary>
    /// GrayMoon closes the open rows of a removed Feature, or of a whole removed Workspace when <paramref name="contextId"/>
    /// is null, inside the caller's transaction. Nobody decided anything, so <c>DecidedAt</c> stays. Returns how many. Only
    /// for <see cref="RemovedContextApprovals"/>.
    /// </summary>
    internal static Task<int> CloseRowsOfRemovedAsync(AppDbContext db, int workspaceId, int? contextId, DateTime now, CancellationToken cancellationToken) =>
        db.WorkAuthorizations
            .Where(a => a.WorkspaceId == workspaceId && (contextId == null || a.ContextId == contextId)
                && (a.State == Pending || a.State == Approved) && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.State, (int)WorkAuthorizationState.Closed), cancellationToken);

    /// <summary>For a caller whose own transaction changed rows (<see cref="RevokeRowsOfGrantAsync"/>, <see cref="CloseRowsOfRemovedAsync"/>), once it is committed.</summary>
    internal void NotifyChanged() => RaiseChanged();

    private void RaiseChanged()
    {
        foreach (var subscriber in Changed?.GetInvocationList() ?? [])
        {
            try
            {
                ((Action)subscriber)();
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "A subscriber to the work authorizations failed on a change; the change is stored");
            }
        }
    }

    private DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    private static IQueryable<WorkAuthorizationRecord> Open(AppDbContext db, int grantId, int contextId, DateTime now) =>
        db.WorkAuthorizations.AsNoTracking()
            .Where(a => a.McpGrantId == grantId && a.ContextId == contextId && (a.State == Pending || a.State == Approved) && a.ExpiresAt > now);

    private async Task<IReadOnlyList<WorkAuthorization>> ListAsync(WorkAuthorizationState state, CancellationToken cancellationToken)
    {
        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await db.WorkAuthorizations.AsNoTracking()
            .Where(a => a.State == (int)state && a.ExpiresAt > now)
            .OrderBy(a => a.RequestedAt)
            .ToListAsync(cancellationToken);
        return rows.Select(ToAuthorization).ToList();
    }

    private async Task<bool> DecideAsync(string authorizationId, int from, WorkAuthorizationState to, string what, CancellationToken cancellationToken)
    {
        var now = Now;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var decided = await db.WorkAuthorizations
            .Where(a => a.AuthorizationId == authorizationId && a.State == from && a.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s
                .SetProperty(a => a.State, (int)to)
                .SetProperty(a => a.DecidedAt, now), cancellationToken) == 1;
        return Report(decided, authorizationId, what);
    }

    private bool Report(bool changed, string authorizationId, string what)
    {
        if (changed)
        {
            logger?.LogInformation("Work authorization {AuthorizationId} {Decision}", authorizationId, what);
            RaiseChanged();
        }

        return changed;
    }

    /// <summary>
    /// The note as the person reads it: a line break (CR LF counts as one) or a tab becomes a space, and the other control
    /// and format characters (Unicode Cc and Cf), which are invisible or turn the text around, go. By rune, because some
    /// format characters are surrogate pairs; the cut at the limit never splits a pair either.
    /// </summary>
    private static string? CleanNote(string? note)
    {
        var oneLine = (note ?? string.Empty).Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        var clean = string.Concat(oneLine.EnumerateRunes()
            .Where(r => Rune.GetUnicodeCategory(r) is not (UnicodeCategory.Control or UnicodeCategory.Format))).Trim();
        if (clean.Length > NoteLimit)
            clean = clean[..(char.IsHighSurrogate(clean[NoteLimit - 1]) ? NoteLimit - 1 : NoteLimit)];
        return clean.Length == 0 ? null : clean;
    }

    private WorkAuthorization ToAuthorization(WorkAuthorizationRecord row)
    {
        var state = (WorkAuthorizationState)row.State;
        if (state is WorkAuthorizationState.Pending or WorkAuthorizationState.Approved && Now >= row.ExpiresAt)
            state = WorkAuthorizationState.Expired;
        return new WorkAuthorization(
            row.AuthorizationId, row.McpGrantId, row.WorkspaceId, row.ContextId, (McpCapabilities)row.Capabilities, row.Note, row.RequestedHours, state,
            Utc(row.RequestedAt), row.DecidedAt is { } decided ? Utc(decided) : null, Utc(row.ExpiresAt), row.LastUsedAt is { } used ? Utc(used) : null);
    }

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}
