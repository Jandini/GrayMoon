using System.Collections.Concurrent;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Operations;
using GrayMoon.App.Services.Policy;
using GrayMoon.Application.Operations;
using GrayMoon.Application.Repositories.Policy;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Components.AiOperations;

/// <summary>What the Agents page shows: GrayMoon-observed AI work only, never an agent's own thinking or edits.</summary>
public sealed record AiOperationsView(
    IReadOnlyList<OperationSnapshot> Active,
    IReadOnlyList<OperationApproval> Approvals,
    IReadOnlyList<MergeAuthorization> Authorizations,
    IReadOnlyList<OperationHold> Holds,
    IReadOnlyList<OperationReceiptView> NeedsReview,
    IReadOnlyList<OperationReceiptView> Recent,
    IReadOnlyDictionary<int, string> WorkspaceNames,
    IReadOnlyDictionary<int, string> ContextNames,
    IReadOnlyDictionary<int, string> ClientNames)
{
    /// <summary>Agents waiting for CI through <c>gm_ci</c>: reads, so they are no operations and cannot be aborted.</summary>
    public IReadOnlyList<McpCiWaitView> CiWaits { get; init; } = [];

    /// <summary>Requests to commit or push in one Feature for a time that wait for a person, then the approved ones.</summary>
    public IReadOnlyList<WorkAuthorizationView> WorkAuthorizations { get; init; } = [];

    /// <summary>The name <see cref="ContextNames"/> gives a Workspace's own context (its main checkouts).</summary>
    public const string WorkspaceContextName = "Workspace";

    public static AiOperationsView Empty { get; } = new([], [], [], [], [], [],
        new Dictionary<int, string>(), new Dictionary<int, string>(), new Dictionary<int, string>());

    /// <summary>The name of the client a grant belongs to; a revoked grant is no longer listed.</summary>
    public string ClientName(int grantId) => ClientNames.TryGetValue(grantId, out var name) ? name : "a client whose access was revoked";

    /// <summary>
    /// What the Agents navigation dot shows. <paramref name="workspaceId"/> limits it to one Workspace (the Workspace
    /// menu); null counts every Workspace (the main menu). Items that need a person are requests to approve, merge and
    /// work authorizations to decide, holds to resume and operations to review after a restart. Running AI work, a wait for CI included, needs
    /// no person and is counted apart.
    /// </summary>
    public AiOperationsAttention Attention(int? workspaceId)
    {
        bool InScope(int id) => workspaceId is not { } wanted || id == wanted;

        var needsPerson = Approvals.Select(a => a.Scope.WorkspaceId)
            .Concat(Authorizations.Where(a => a.State == MergeAuthorizationState.Pending).Select(a => a.WorkspaceId))
            .Concat(WorkAuthorizations.Where(w => w.IsPending).Select(w => w.Authorization.WorkspaceId))
            .Concat(Holds.Select(h => h.WorkspaceId))
            .Concat(NeedsReview.Select(r => r.Scope.WorkspaceId))
            .Where(InScope)
            .ToList();
        var running = Active.Count(s => InScope(s.Scope.WorkspaceId)) + CiWaits.Count(w => InScope(w.WorkspaceId));
        var workspaces = needsPerson.Distinct()
            .Select(id => WorkspaceNames.TryGetValue(id, out var name) ? name : $"Workspace {id}")
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new AiOperationsAttention(needsPerson.Count, running, workspaces);
    }

    public string ScopeName(OperationScope scope) => ScopeName(scope.WorkspaceId, scope.ContextId?.Value);

    public string ScopeName(int workspaceId, int? contextId)
    {
        var (workspace, context) = ScopeNames(workspaceId, contextId);
        return context is null ? workspace : $"{workspace} / {context}";
    }

    /// <summary>The names <see cref="ScopeName(int, int?)"/> joins; no context name for work in the whole Workspace.</summary>
    public (string Workspace, string? Context) ScopeNames(int workspaceId, int? contextId)
    {
        var workspace = WorkspaceNames.TryGetValue(workspaceId, out var name) ? name : $"Workspace {workspaceId}";
        if (contextId is not { } id)
            return (workspace, null);
        return (workspace, ContextNames.TryGetValue(id, out var context) ? context : $"context {id}");
    }

    /// <summary>
    /// Where a tile's work is, on the page of <paramref name="pageWorkspaceId"/>. Outside that Workspace (0 on
    /// <c>/ai-operations</c> and in the corner cards) the Workspace and Feature; inside it only the Feature, and nothing
    /// for work in the Workspace itself or Workspace-wide (the page's header already names the Workspace).
    /// </summary>
    public string? PlaceSeenFrom(int pageWorkspaceId, int workspaceId, int? contextId)
    {
        if (pageWorkspaceId <= 0 || workspaceId != pageWorkspaceId)
            return ScopeName(workspaceId, contextId);
        if (contextId is not { } id || !ContextNames.TryGetValue(id, out var name) || name == WorkspaceContextName)
            return null;
        return name;
    }
}

/// <summary>A work authorization with the facts GrayMoon knows about its Feature; only the note comes from the agent.</summary>
/// <param name="Branches">The branches the <paramref name="Repositories"/> are on: one, unless some were switched. Empty when not known.</param>
/// <param name="Repositories">The Feature's repositories GrayMoon may commit to: never a read only one or one on a tag.</param>
public sealed record WorkAuthorizationView(
    WorkAuthorization Authorization, IReadOnlyList<string> Branches, IReadOnlyList<string> Repositories)
{
    public bool IsPending => Authorization.State == WorkAuthorizationState.Pending;
}

/// <summary>
/// The Agents navigation dot's counts: <see cref="NeedsPerson"/> items wait for a person (solid dot), and
/// <see cref="Running"/> AI operations only run (hollow dot). <see cref="NeedsPersonWorkspaces"/> names the
/// Workspaces of the items that need a person, sorted by name.
/// </summary>
public sealed record AiOperationsAttention(int NeedsPerson, int Running, IReadOnlyList<string> NeedsPersonWorkspaces)
{
    public static AiOperationsAttention None { get; } = new(0, 0, []);
}

/// <summary>
/// The person's controls over AI work (plan 5.3): Abort, Resume, approve or deny one request, approve, deny or revoke
/// a merge or work authorization, and mark a recovered operation reviewed. Every control is a trusted owner action in
/// this App and is the only caller of the human-only store methods (<c>HumanOnlyDecisionConventionTests</c>).
/// Nothing here starts, retries or resumes AI work: Resume only releases a hold.
/// <para>
/// One instance per circuit. <see cref="Changed"/> is raised when an approval, authorization or hold changes and when
/// an AI operation starts, changes execution state or settles, or an agent's wait for CI starts, changes or ends. Its
/// readers load from the database, so progress does not raise it: <see cref="ProgressChanged"/> does, and only the
/// Agents page listens to that. A work authorization that runs out changes no row, so it is also
/// raised when the next one loaded reaches its end; the same holds for a one-time approval and a merge authorization.
/// </para>
/// </summary>
public sealed class AiOperationsControls : IDisposable
{
    internal const string PlacedBy = "GrayMoon (Agents)";
    internal const string AbortReason = "Aborted by a person in GrayMoon.";
    internal const string RevokedReason = "A person revoked this client's access in GrayMoon.";
    private const int RecentLimit = 50;

    /// <summary>
    /// The rate limit of <see cref="ProgressChanged"/>: a run can report many times a second, and a person reads one text.
    /// </summary>
    internal static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long after a failed read a passed end is announced again.</summary>
    private static readonly TimeSpan FailedReadDelay = TimeSpan.FromSeconds(10);

    private readonly OperationCoordinator _coordinator;
    private readonly OperationApprovalStore _approvals;
    private readonly MergeAuthorizationStore _authorizations;
    private readonly OperationHoldStore _holds;
    private readonly OperationJournal _journal;
    private readonly McpGrantStore _grants;
    private readonly McpCiWaits _ciWaits;
    private readonly WorkAuthorizationStore? _workAuthorizations;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _expiryGate = new();
    private ITimer? _expiry;
    private int _loads;
    private int _expiryLoad;
    private bool _expiryRan;
    private readonly Lock _progressGate = new();
    private readonly ITimer _progress;
    private bool _progressDue;
    private bool _disposed;
    private readonly ILogger<AiOperationsControls> _logger;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ConcurrentDictionary<OperationId, ExecutionState> _seen = new();

    public AiOperationsControls(
        OperationCoordinator coordinator,
        OperationApprovalStore approvals,
        MergeAuthorizationStore authorizations,
        OperationHoldStore holds,
        OperationJournal journal,
        McpGrantStore grants,
        McpCiWaits ciWaits,
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<AiOperationsControls>? logger = null,
        WorkAuthorizationStore? workAuthorizations = null,
        TimeProvider? timeProvider = null)
    {
        _workAuthorizations = workAuthorizations;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _grants = grants;
        _ciWaits = ciWaits;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<AiOperationsControls>.Instance;
        _coordinator = coordinator;
        _approvals = approvals;
        _authorizations = authorizations;
        _holds = holds;
        _journal = journal;
        _dbContextFactory = dbContextFactory;
        _progress = _timeProvider.CreateTimer(_ => OnProgressDue(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _coordinator.Changed += OnOperationChanged;
        _approvals.Changed += RaiseChanged;
        _authorizations.Changed += RaiseChanged;
        _holds.Changed += RaiseChanged;
        _ciWaits.Changed += RaiseChanged;
        if (_workAuthorizations is not null)
            _workAuthorizations.Changed += RaiseChanged;
    }

    /// <summary>Raised on a background thread; a component applies it inside <c>InvokeAsync</c>.</summary>
    public event Action? Changed;

    /// <summary>
    /// Raised on a background thread at most once per <see cref="ProgressInterval"/> while running AI operations report
    /// progress. A subscriber applies <see cref="WithCurrentProgress"/> to what it shows; there is nothing to load.
    /// </summary>
    public event Action? ProgressChanged;

    /// <summary>
    /// <paramref name="view"/> with the running operations as they are now, from memory. Which operations it lists stays
    /// as loaded: one that started or settled raises <see cref="Changed"/>. The same instance when nothing is new.
    /// A load reads the operations before the database, so a loaded view needs this too before it is shown.
    /// </summary>
    public AiOperationsView WithCurrentProgress(AiOperationsView view)
    {
        var active = view.Active
            .Select(shown => _coordinator.Get(shown.Id) is { } now && !now.State.IsFinished() && now.Sequence != shown.Sequence ? now : shown)
            .ToList();
        return active.SequenceEqual(view.Active, ReferenceEqualityComparer.Instance) ? view : view with { Active = active };
    }

    public async Task<AiOperationsView> LoadAsync(CancellationToken cancellationToken = default)
    {
        var load = Interlocked.Increment(ref _loads);
        try
        {
            return await LoadAsync(load, cancellationToken);
        }
        catch
        {
            KeepExpiry();
            throw;
        }
    }

    private async Task<AiOperationsView> LoadAsync(int load, CancellationToken cancellationToken)
    {
        var active = _coordinator.ListAllActive().Where(s => s.Actor.Origin == OperationOrigin.Mcp).ToList();
        var approvals = await _approvals.ListPendingAsync(cancellationToken);
        var authorizations = await _authorizations.ListOpenAsync(cancellationToken);
        var holds = _holds.ListActive();
        var (unresolved, _) = await _journal.ListAsync(null, null, unresolvedOnly: true, 100, null, cancellationToken);
        var needsReview = unresolved.Where(r => r.State == ExecutionState.RecoveryRequired).ToList();
        var (recent, _) = await _journal.ListAsync(null, null, unresolvedOnly: false, RecentLimit, null, cancellationToken);

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspaceNames = await db.Workspaces.AsNoTracking().ToDictionaryAsync(w => w.WorkspaceId, w => w.Name, cancellationToken);
        var contexts = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Select(c => new { c.WorkspaceFeatureContextId, c.Kind, Name = c.WorkspaceFeature == null ? null : c.WorkspaceFeature.Name })
            .ToListAsync(cancellationToken);
        var contextNames = contexts.ToDictionary(
            c => c.WorkspaceFeatureContextId,
            c => c.Kind == WorkspaceFeatureContextKind.Workspace ? AiOperationsView.WorkspaceContextName : c.Name ?? $"context {c.WorkspaceFeatureContextId}");

        var clientNames = (await _grants.ListActiveAsync(cancellationToken)).ToDictionary(g => g.GrantId, g => g.Name);
        var workAuthorizations = await LoadWorkAuthorizationsAsync(db, cancellationToken);
        ScheduleExpiry(load,
        [
            .. approvals.Select(a => a.ExpiresAt),
            .. authorizations.Select(a => a.ExpiresAt),
            .. workAuthorizations.Select(w => w.Authorization.ExpiresAt),
        ]);

        foreach (var snapshot in active)
            _seen[snapshot.Id] = snapshot.State;

        return new AiOperationsView(active, approvals, authorizations, holds, needsReview, recent, workspaceNames, contextNames, clientNames)
        {
            CiWaits = _ciWaits.List(),
            WorkAuthorizations = workAuthorizations,
        };
    }

    private async Task<IReadOnlyList<WorkAuthorizationView>> LoadWorkAuthorizationsAsync(
        AppDbContext db, CancellationToken cancellationToken)
    {
        if (_workAuthorizations is null)
            return [];
        List<WorkAuthorization> authorizations =
            [.. await _workAuthorizations.ListPendingAsync(cancellationToken), .. await _workAuthorizations.ListApprovedAsync(cancellationToken)];
        if (authorizations.Count == 0)
            return [];

        var contextIds = authorizations.Select(a => a.ContextId).Distinct().ToList();
        var repositories = (await (
                from row in db.WorkspaceFeatureRepositories.AsNoTracking()
                where contextIds.Contains(row.WorkspaceFeatureContextId) && row.State == WorkspaceFeatureRepositoryState.Ready
                join link in db.WorkspaceRepositories on row.WorkspaceRepositoryId equals link.WorkspaceRepositoryId
                from state in db.WorkspaceRepositoryContextStates
                    .Where(s => s.WorkspaceFeatureContextId == row.WorkspaceFeatureContextId && s.WorkspaceRepositoryId == row.WorkspaceRepositoryId)
                    .DefaultIfEmpty()
                where RepositoryOperationPolicyExpressions.Allows(
                    RepositoryOperation.Commit, state!.CheckedOutTag, link.Role, link.IsReference, row.IsReferenceSnapshot, link.Repository!.Archived)
                select new { row.WorkspaceFeatureContextId, Name = link.Repository!.RepositoryName, state!.BranchName })
            .ExpandRepositoryPolicy()
            .ToListAsync(cancellationToken))
            .ToLookup(r => r.WorkspaceFeatureContextId);

        return authorizations.Select(a => new WorkAuthorizationView(
            a,
            repositories[a.ContextId].Select(r => r.BranchName).OfType<string>().Where(b => b.Length > 0)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            repositories[a.ContextId].Select(r => r.Name).Order(StringComparer.OrdinalIgnoreCase).ToList())).ToList();
    }

    /// <summary>
    /// Raises <see cref="Changed"/> at the first of <paramref name="ends"/>, the ends of the requests and authorizations a
    /// load found. A timer that fires a moment early finds the row still there and is set again, at least a second later.
    /// The components of a tab load at the same time, so a load that began before the last one that set the timer
    /// (<paramref name="load"/> is lower) knows less and leaves the timer alone.
    /// </summary>
    private void ScheduleExpiry(int load, IReadOnlyList<DateTimeOffset> ends)
    {
        lock (_expiryGate)
        {
            if (load < _expiryLoad)
                return;
            _expiryLoad = load;
            _expiryRan = false;
            _expiry?.Dispose();
            _expiry = null;
            if (_disposed || ends.Count == 0)
                return;
            var left = ends.Min() - _timeProvider.GetUtcNow();
            StartExpiry(left < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : left);
        }
    }

    /// <summary>
    /// A load failed. The timer runs once and only a load sets the next one, so when it already ran, the end it stood for
    /// would never be seen: it is set again. A timer that still runs is left alone.
    /// </summary>
    private void KeepExpiry()
    {
        lock (_expiryGate)
        {
            if (_disposed || !_expiryRan)
                return;
            _expiryRan = false;
            _expiry?.Dispose();
            StartExpiry(FailedReadDelay);
        }
    }

    /// <summary>Called inside <see cref="_expiryGate"/>.</summary>
    private void StartExpiry(TimeSpan delay) =>
        _expiry = _timeProvider.CreateTimer(_ => OnExpiry(), null, delay, Timeout.InfiniteTimeSpan);

    private void OnExpiry()
    {
        lock (_expiryGate)
            _expiryRan = true;
        RaiseChanged();
    }

    /// <summary>
    /// Asks the exact AI operation to stop. The coordinator places a hold on its scope for every agent, and the
    /// operation shows Cancelling until its work returns; the lock is held until then.
    /// </summary>
    public Task<CancelResult> AbortAsync(OperationId operationId) =>
        _coordinator.RequestCancelAsync(operationId, OperationActor.Human, AbortReason);

    /// <summary>Releases a hold: AI agents may start work in its scope again. Starts nothing.</summary>
    public Task<bool> ResumeAsync(int holdId, CancellationToken cancellationToken = default) =>
        _holds.ReleaseAsync(holdId, cancellationToken);

    public Task<bool> ApproveAsync(string approvalId, CancellationToken cancellationToken = default) =>
        _approvals.ApproveAsync(approvalId, cancellationToken);

    public Task<bool> DenyAsync(string approvalId, CancellationToken cancellationToken = default) =>
        _approvals.DenyAsync(approvalId, PlacedBy, cancellationToken);

    public Task<bool> ApproveMergeAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        _authorizations.ApproveAsync(authorizationId, cancellationToken);

    public Task<bool> DenyMergeAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        _authorizations.DenyAsync(authorizationId, PlacedBy, cancellationToken);

    public Task<bool> RevokeMergeAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        _authorizations.RevokeAsync(authorizationId, cancellationToken);

    /// <summary>Lets the agent do what it asked for in that Feature, for <paramref name="lifetime"/> from now.</summary>
    public Task<bool> ApproveWorkAsync(string authorizationId, TimeSpan lifetime, CancellationToken cancellationToken = default) =>
        WorkAuthorizations.ApproveAsync(authorizationId, lifetime, cancellationToken);

    /// <summary>Refuses the request. Unlike a denied merge it holds nothing: the agent goes on with what it may do anyway.</summary>
    public Task<bool> DenyWorkAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        WorkAuthorizations.DenyAsync(authorizationId, cancellationToken);

    /// <summary>Ends an approved work authorization: nothing starts with it any more. What already runs goes on.</summary>
    public Task<bool> RevokeWorkAsync(string authorizationId, CancellationToken cancellationToken = default) =>
        WorkAuthorizations.RevokeAsync(authorizationId, cancellationToken);

    private WorkAuthorizationStore WorkAuthorizations =>
        _workAuthorizations ?? throw new InvalidOperationException("Work authorizations are not registered.");

    /// <summary>
    /// Revokes a client's access (Settings, AI agents): its token is refused at once, its open work
    /// authorizations and its approved or running merge authorizations are revoked, and its running operations are asked to stop as an abort does, so nothing
    /// the client was allowed goes on after a person took the access away. Returns how many operations were asked to stop.
    /// </summary>
    public async Task<int> RevokeGrantAsync(int grantId, CancellationToken cancellationToken = default)
    {
        await _grants.RevokeAsync(grantId, cancellationToken);
        foreach (var authorization in await _authorizations.ListOpenAsync(cancellationToken))
        {
            if (authorization.GrantId == grantId && authorization.State != MergeAuthorizationState.Pending)
                await _authorizations.RevokeAsync(authorization.AuthorizationId, cancellationToken);
        }

        var actorId = OperationActor.McpGrant(grantId, string.Empty).Id;
        var stopped = 0;
        foreach (var operation in _coordinator.ListAllActive().Where(o => o.Actor.Origin == OperationOrigin.Mcp && o.Actor.Id == actorId))
        {
            if (await _coordinator.RequestCancelAsync(operation.Id, OperationActor.Human, RevokedReason) == CancelResult.Requested)
                stopped++;
        }

        return stopped;
    }

    /// <summary>A person reviewed an operation that was running when GrayMoon stopped. Runs nothing again.</summary>
    public async Task<bool> MarkReviewedAsync(OperationId operationId, CancellationToken cancellationToken = default)
    {
        var resolved = await _journal.ResolveRecoveryAsync(operationId, cancellationToken);
        if (resolved)
            RaiseChanged();
        return resolved;
    }

    private void OnOperationChanged(OperationSnapshot snapshot)
    {
        if (snapshot.Actor.Origin != OperationOrigin.Mcp)
            return;

        if (snapshot.State.IsFinished())
        {
            _seen.TryRemove(snapshot.Id, out _);
            RaiseChanged();
            return;
        }

        if (_seen.TryGetValue(snapshot.Id, out var previous) && previous == snapshot.State)
        {
            OnProgress();
            return;
        }

        _seen[snapshot.Id] = snapshot.State;
        RaiseChanged();
    }

    /// <summary>The first report starts the interval; the ones that follow within it are announced together at its end.</summary>
    private void OnProgress()
    {
        // The dot and the corner cards have controls in every tab; without an open Agents page nobody shows progress.
        if (ProgressChanged is null)
            return;
        lock (_progressGate)
        {
            if (_disposed || _progressDue)
                return;
            _progressDue = true;
            _progress.Change(ProgressInterval, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnProgressDue()
    {
        lock (_progressGate)
        {
            if (_disposed)
                return;
            // Before the subscribers read, so a report that comes while they do starts the next interval.
            _progressDue = false;
        }

        Raise(ProgressChanged);
    }

    private void RaiseChanged() => Raise(Changed);

    /// <summary>
    /// Calls each subscriber on its own. The stores and the coordinator raise their events inside a write (an approval
    /// use, a hold, an operation settling), so a subscriber that throws, such as a component of a closed tab, must
    /// never reach them.
    /// </summary>
    private void Raise(Action? handlers)
    {
        if (handlers is null)
            return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "An Agents page subscriber failed");
            }
        }
    }

    public void Dispose()
    {
        _coordinator.Changed -= OnOperationChanged;
        _approvals.Changed -= RaiseChanged;
        _authorizations.Changed -= RaiseChanged;
        _holds.Changed -= RaiseChanged;
        _ciWaits.Changed -= RaiseChanged;
        if (_workAuthorizations is not null)
            _workAuthorizations.Changed -= RaiseChanged;
        lock (_expiryGate)
        lock (_progressGate)
        {
            _disposed = true;
            _expiry?.Dispose();
            _expiry = null;
            _progress.Dispose();
        }
    }
}
