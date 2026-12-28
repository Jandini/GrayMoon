using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// The operation currently running on this async flow, set by <see cref="WorkspaceOperationRunner"/> around an
/// operation's work. A lock request made inside it joins it instead of taking a second lock (join, never nest).
/// </summary>
internal static class OperationAmbient
{
    private static readonly AsyncLocal<WorkspaceOperation?> CurrentOperation = new();

    /// <summary>
    /// The operation whose work runs on this flow, while it has not recorded an outcome. Work the operation started
    /// and left running (a background stage) inherits the flow but, once the operation settled, is outside it.
    /// </summary>
    public static WorkspaceOperation? Current => CurrentOperation.Value is { Outcome: null } current ? current : null;

    public static IDisposable Enter(WorkspaceOperation operation)
    {
        var previous = CurrentOperation.Value;
        CurrentOperation.Value = operation;
        return new Restore(previous);
    }

    private sealed class Restore(WorkspaceOperation? previous) : IDisposable
    {
        public void Dispose() => CurrentOperation.Value = previous;
    }
}

/// <summary>An operation's label ("Committing...") as a part of a sentence.</summary>
internal static class OperationLabel
{
    public static string Plain(string text) => text.Trim().TrimEnd('.', '\u2026', ' ');
}

/// <summary>Descriptors of the intents that do not have one of their own yet. Every one is structural (contract step 1).</summary>
public static class OperationDescriptors
{
    /// <summary>A page job (Blazor <c>BackgroundJobService</c>) on a Workspace mutation key.</summary>
    public static OperationDescriptor PageJob(string displayMessage) =>
        new("page-job", OperationRisk.Local, Structural: true, displayMessage);

    /// <summary>A REST mutation (<c>WorkspaceOperationsEndpoints</c>).</summary>
    public static OperationDescriptor RestCommand(string displayMessage) =>
        new("rest-command", OperationRisk.Local, Structural: true, displayMessage);

    private const string ChangesScopeReason =
        "Writes only the index, worktree and checked-out branch of the context's own checkouts and that context's Git Changes rows.";

    /// <summary>Git Changes: stage files, a repository or many repositories of the selected context.</summary>
    public static OperationDescriptor ChangesStage { get; } = new("changes.stage", OperationRisk.Local, Structural: false, "Staging...", ChangesScopeReason);

    /// <summary>Git Changes: unstage files, a repository or many repositories of the selected context.</summary>
    public static OperationDescriptor ChangesUnstage { get; } = new("changes.unstage", OperationRisk.Local, Structural: false, "Unstaging...", ChangesScopeReason);

    /// <summary>Git Changes: commit (optionally staging first) in the selected context.</summary>
    public static OperationDescriptor ChangesCommit { get; } = new("changes.commit", OperationRisk.Local, Structural: false, "Committing...", ChangesScopeReason);

    /// <summary>
    /// Git Changes: commit, then push what committed ("Push committed" ticked). The push writes rows every context
    /// shares (the repository's branch rows, pull request refresh), so this stays structural until push moves to a
    /// context lock.
    /// </summary>
    public static OperationDescriptor ChangesCommitAndPush { get; } = new("changes.commit-push", OperationRisk.Remote, Structural: true, "Committing and pushing...");

    /// <summary>Git Changes: undo (discard) working-tree changes of the selected context. Destructive for that work, confirmed in the page.</summary>
    public static OperationDescriptor ChangesDiscard { get; } = new("changes.discard", OperationRisk.Destructive, Structural: false, "Undoing changes...", ChangesScopeReason);

    private const string FetchScopeReason =
        "Fetches the context's own checkouts and writes only what a fetch changes for that context (commit counts, upstream flag, tag and branch rows); nothing says what is checked out.";

    /// <summary>Repositories: Fetch of all, one level or chosen repositories of the selected context (no pull, no Sync).</summary>
    public static OperationDescriptor RepositoriesFetch { get; } = new("repositories.fetch", OperationRisk.Local, Structural: false, "Fetching...", FetchScopeReason);

    /// <summary>Repositories: Fetch branches of one repository or of all repositories of the selected context (branch dialogs).</summary>
    public static OperationDescriptor RepositoriesFetchBranches { get; } = new("repositories.fetch-branches", OperationRisk.Local, Structural: false, "Fetching branches...", FetchScopeReason);

    /// <summary>
    /// The pull of the main checkouts before a Feature is removed. Its context is the special Workspace, whose files it
    /// changes; the shared rows it writes besides are the ones the lock-free hook sync writes the same way.
    /// </summary>
    public static OperationDescriptor PullMainCheckouts { get; } = new(
        "workspace.pull-behind", OperationRisk.Local, Structural: false, "Pulling the main checkouts...",
        "Pulls only the main checkouts and writes that context's state and its recompute; it adds no repository and pushes nothing.");

    /// <summary>An application facade that takes the structural lock itself (Create Feature, enable the Workspace repository, ...).</summary>
    public static OperationDescriptor Facade(string operationKind, string displayMessage) =>
        new(operationKind, OperationRisk.Local, Structural: true, displayMessage);
}

/// <summary>
/// Admits, runs, cancels and lists Workspace operations over <see cref="WorkspaceOperationRunner"/>, which stays the
/// lock. It is also the facade-facing <see cref="IWorkspaceOperationLock"/>: a facade's start goes through
/// <see cref="TryAdmit"/> with a human actor, or joins the operation already running on its async flow.
/// No queue and no preemption: a refused caller gets a snapshot of the holder and nothing that can control it.
/// </summary>
/// <remarks>
/// Step C: an MCP operation is refused while a person's hold covers its scope; its journal row is written before its
/// work can change anything (a failed write runs nothing) and settled before its lock is released; a person's cancel
/// of it places the hold, and revokes the work authorization of its grant and context, before the cancel is acknowledged.
/// The journal, the holds and the authorizations are optional so the lock's own tests can run without a database.
/// </remarks>
public sealed class OperationCoordinator(
    WorkspaceOperationRunner runner,
    TimeProvider timeProvider,
    ILogger<OperationCoordinator> logger,
    Operations.OperationJournal? journal = null,
    Operations.OperationHoldStore? holds = null,
    Operations.WorkAuthorizationStore? authorizations = null) : IOperationCoordinator, IWorkspaceOperationLock
{
    internal const string JournalFailedText = "GrayMoon could not record this operation, so it did not run it.";

    private const int SettledKept = 256;

    private readonly ConcurrentDictionary<OperationId, WorkspaceOperation> _active = new();
    private readonly ConcurrentQueue<WorkspaceOperation> _settledOrder = new();
    private readonly ConcurrentDictionary<OperationId, WorkspaceOperation> _settled = new();
    private int _subscribed;

    public event Action<OperationSnapshot>? Changed;

    /// <summary>The read side, for callers that need both.</summary>
    public IWorkspaceOperationRunner Runner => runner;

    public AdmissionResult TryAdmit(
        OperationRequest request,
        Func<IOperationContext, CancellationToken, Task<OperationOutcomeReport>> work)
    {
        TryAdmit(request, async (op, ct) => await work(op, ct), out var operation, out var result);
        return result.Admitted ? AdmissionResult.Accepted(operation!.Id) : result;
    }

    /// <summary>
    /// The App-side start: like <see cref="TryAdmit(OperationRequest, Func{IOperationContext, CancellationToken, Task{OperationOutcomeReport}})"/>,
    /// and hands back the operation so a page can attach its overlay. When refused, <paramref name="holder"/> is the
    /// operation holding the lock, for display only. <paramref name="configure"/> sets what is known of the operation
    /// before its work or a cancel can run. <paramref name="holder"/> is null when nothing holds the lock: a person's hold,
    /// or a Feature that is being removed.
    /// </summary>
    internal bool TryAdmit(
        OperationRequest request,
        Func<WorkspaceOperation, CancellationToken, Task<OperationOutcomeReport?>> work,
        out WorkspaceOperation? holder,
        out AdmissionResult result,
        Action<WorkspaceOperation>? configure = null)
    {
        EnsureSubscribed();
        var isAi = request.Actor.Origin == OperationOrigin.Mcp;
        if (isAi && holds?.FindHolding(request.Scope) is not null)
        {
            holder = null;
            result = AdmissionResult.Refused(AdmissionRefusal.Held, holder: null);
            return false;
        }

        if (isAi && journal is { } j)
        {
            var inner = work;
            work = async (op, ct) =>
            {
                try
                {
                    await j.RecordStartedAsync(op, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Operation {OperationId} ({Intent}) could not be journaled; it did not run.", op.Id, op.Descriptor.Intent);
                    return OperationOutcomeReport.Failed(JournalFailedText);
                }

                return await inner(op, ct);
            };
        }

        var started = runner.TryStart(
            request.Descriptor,
            request.Scope,
            request.Actor,
            request.OverlayKey ?? string.Empty,
            request.DisplayMessage ?? request.Descriptor.DisplayText,
            work,
            out var operation,
            out var refusal,
            request.WorkingContextId,
            configure: op =>
            {
                op.BeforeCancel = OnHumanCancel;
                op.IdempotencyKey = request.IdempotencyKey;
                op.ArgumentsFingerprint = request.ArgumentsFingerprint;
                if (isAi && journal is { } jr)
                    op.BeforeRelease = jr.RecordSettledAsync;
                configure?.Invoke(op);
            });
        holder = operation;
        if (started && operation is not null)
        {
            _active[operation.Id] = operation;
            if (operation.ExecutionState.IsFinished())
                MarkSettled(operation);
            result = AdmissionResult.Accepted(operation.Id);
            return true;
        }

        if (refusal == AdmissionRefusal.ContextRemoving)
            logger.LogInformation(
                "Operation {Intent} ({Scope}) was not started: the Feature it is for is being removed. ContextId={ContextId}",
                request.Descriptor.Intent, request.Scope, (request.Scope.ContextId ?? request.WorkingContextId)?.Value);
        result = AdmissionResult.Refused(refusal ?? AdmissionRefusal.Busy, operation?.ToSnapshot());
        return false;
    }

    /// <summary>
    /// <see cref="RequestCancel"/> for a page. A person's cancel of AI work stores the hold first and blocks its thread until
    /// then; on the circuit it would also stop a transaction of the page, and wait for it.
    /// </summary>
    public Task<CancelResult> RequestCancelAsync(OperationId id, OperationActor by, string? reason) =>
        Task.Run(() => RequestCancel(id, by, reason));

    public CancelResult RequestCancel(OperationId id, OperationActor by, string? reason)
    {
        var operation = Find(id);
        if (operation is null)
            return CancelResult.NotFound;
        if (!MayCancel(by, operation.Actor))
            return CancelResult.NotAllowed;

        var result = operation.RequestCancel(by, reason);
        if (result == CancelResult.Requested)
            logger.LogInformation("Cancel requested for operation {OperationId} ({Intent}) by {Origin} {Actor}", id, operation.Descriptor.Intent, by.Origin, by.Label);
        return result;
    }

    /// <summary>
    /// A human may cancel anything in a Workspace they can see, System anything, an MCP grant or a REST request only
    /// what it started itself.
    /// </summary>
    internal static bool MayCancel(OperationActor by, OperationActor owner) => by.Origin switch
    {
        OperationOrigin.Ui or OperationOrigin.System => true,
        _ => owner.Origin == by.Origin && owner.Id == by.Id,
    };

    public OperationSnapshot? Get(OperationId id) => Find(id)?.ToSnapshot();

    public IReadOnlyList<OperationSnapshot> ListActive(int workspaceId) =>
        runner.ListActive(workspaceId).Select(o => o.ToSnapshot()).ToList();

    /// <summary>Every admitted operation that has not settled, in every Workspace, oldest first (Agents page).</summary>
    public IReadOnlyList<OperationSnapshot> ListAllActive() =>
        _active.Values.Select(o => o.ToSnapshot()).Where(s => !s.State.IsFinished()).OrderBy(s => s.StartedAt).ToList();

    public async Task<OperationSnapshot?> WaitAsync(OperationId id, long afterSequence, TimeSpan timeout, CancellationToken waitToken)
    {
        var operation = Find(id);
        if (operation is null)
            return null;

        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged() => Volatile.Read(ref changed).TrySetResult();
        operation.Changed += OnChanged;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(waitToken);
        var delay = Task.Delay(timeout, timeProvider, timeoutCts.Token);
        try
        {
            while (operation.Sequence <= afterSequence && !operation.ExecutionState.IsFinished())
            {
                var signal = Volatile.Read(ref changed);
                if (operation.Sequence > afterSequence || operation.ExecutionState.IsFinished())
                    break;
                if (await Task.WhenAny(signal.Task, operation.WhenCompleted, delay) == delay)
                    break;
                if (signal.Task.IsCompleted)
                    Volatile.Write(ref changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }

            waitToken.ThrowIfCancellationRequested();
        }
        finally
        {
            operation.Changed -= OnChanged;
            timeoutCts.Cancel();
        }

        return operation.ToSnapshot();
    }

    // ---- IWorkspaceOperationLock: the facades' port ----

    public bool IsWorkspaceStructurallyBusy(int workspaceId) => runner.IsWorkspaceStructurallyBusy(workspaceId);

    public bool IsContextBusy(WorkspaceFeatureContextId contextId) => runner.IsContextBusy(contextId);

    public bool TryStartContext(
        WorkspaceFeatureContextId contextId,
        int workspaceId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        out IWorkspaceLockedOperation operation)
        => StartForFacade(
            OperationDescriptors.Facade(operationKind, displayMessage) with { Structural = false },
            OperationScope.Context(workspaceId, contextId),
            workingContextId: null,
            overlayKey,
            displayMessage,
            work,
            out operation!,
            out _);

    public bool TryStartStructural(
        int workspaceId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        out IWorkspaceLockedOperation operation)
        => StartForFacade(
            OperationDescriptors.Facade(operationKind, displayMessage),
            OperationScope.Structural(workspaceId),
            workingContextId: null,
            overlayKey,
            displayMessage,
            work,
            out operation!,
            out _);

    public bool TryStartStructural(
        int workspaceId,
        WorkspaceFeatureContextId workingContextId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        [NotNullWhen(true)] out IWorkspaceLockedOperation? operation,
        [NotNullWhen(false)] out AdmissionRefusal? refusal)
        => StartForFacade(
            OperationDescriptors.Facade(operationKind, displayMessage),
            OperationScope.Structural(workspaceId),
            workingContextId,
            overlayKey,
            displayMessage,
            work,
            out operation,
            out refusal);

    public bool TryEnterContextUse(WorkspaceFeatureContextId contextId, string what, [NotNullWhen(true)] out IDisposable? use) =>
        runner.TryEnterContextUse(contextId, what, OperationAmbient.Current, out use);

    /// <summary>The operation on this flow is the owner: at the end of a merge run it waits for the removal it asks for.</summary>
    public bool TryBeginClosing(WorkspaceFeatureContextId contextId, int workspaceId, [NotNullWhen(true)] out IContextClosing? closing) =>
        runner.TryBeginClosing(contextId, workspaceId, OperationAmbient.Current, out closing);

    public bool IsContextClosing(WorkspaceFeatureContextId contextId) => runner.IsClosedTo(contextId, operation: null);

    /// <summary>
    /// Join, never nest: inside an admitted operation whose scope covers the request, the work runs as a phase of
    /// that operation (same id, token and terminal, no new lock). A request the ambient scope does not cover is refused
    /// as Busy and logged as an error: it is a wrong descriptor. Outside any operation, the start is admitted for a human.
    /// A phase in a Feature that is being removed joins only an operation the removal still waits for, or that asked for it.
    /// </summary>
    private bool StartForFacade(
        OperationDescriptor descriptor,
        OperationScope scope,
        WorkspaceFeatureContextId? workingContextId,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        [NotNullWhen(true)] out IWorkspaceLockedOperation? operation,
        [NotNullWhen(false)] out AdmissionRefusal? refusal)
    {
        if (OperationAmbient.Current is { } ambient)
        {
            if ((scope.ContextId ?? workingContextId) is { } changed && runner.IsClosedTo(changed, ambient))
            {
                logger.LogInformation(
                    "Phase {Intent} of operation {OperationId} was not started: the Feature it is for is being removed. ContextId={ContextId}",
                    descriptor.Intent, ambient.Id, changed.Value);
                operation = null;
                refusal = AdmissionRefusal.ContextRemoving;
                return false;
            }

            if (ambient.Scope.Covers(scope))
            {
                operation = JoinedPhase.Start(ambient, work, logger);
                refusal = null;
                return true;
            }

            logger.LogError(
                "Operation {OperationId} ({Intent}, {Scope}) asked for a lock its scope does not cover: {Requested} for {RequestedIntent}. Refused.",
                ambient.Id, ambient.Descriptor.Intent, ambient.Scope, scope, descriptor.Intent);
            operation = ambient;
            refusal = AdmissionRefusal.Busy;
            return false;
        }

        var started = TryAdmit(
            new OperationRequest(descriptor, scope, OperationActor.Human, overlayKey, displayMessage, WorkingContextId: workingContextId),
            async (op, ct) =>
            {
                await work(op, ct);
                return null;
            },
            out var holder,
            out var result);
        operation = holder;
        refusal = started ? null : result.Refusal ?? AdmissionRefusal.Busy;
        return started;
    }

    /// <summary>
    /// A person's cancel of AI work holds AI mutations in that scope (a context, or the Workspace for structural work)
    /// before the cancel is acknowledged, and ends the work authorization of the agent in the operation's context. A cancel
    /// by System (shutdown) or by the agent itself does neither.
    /// </summary>
    private void OnHumanCancel(WorkspaceOperation operation, OperationActor by)
    {
        if (operation.Actor.Origin != OperationOrigin.Mcp || by.Origin != OperationOrigin.Ui)
            return;

        try
        {
            holds?.Place(operation.Scope, OperationHoldReason.UserAbort, operation.Id, by.Label);
        }
        catch (Exception ex)
        {
            // The cancel itself must still happen; the failure is loud.
            logger.LogError(ex, "The AI hold for operation {OperationId} could not be written: {Message}", operation.Id, ex.Message);
        }

        if (authorizations is null || Operations.OperationJournal.GrantIdOf(operation.Actor) is not { } grantId
            || (operation.WorkContextId ?? operation.ContextId?.Value) is not { } contextId)
            return;

        try
        {
            authorizations.RevokeForHumanCancel(grantId, contextId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The work authorization of operation {OperationId} could not be revoked: {Message}", operation.Id, ex.Message);
        }
    }

    private WorkspaceOperation? Find(OperationId id) =>
        _active.TryGetValue(id, out var active) ? active
        : _settled.TryGetValue(id, out var settled) ? settled
        : runner.Find(id);

    private void EnsureSubscribed()
    {
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
            runner.OperationChanged += OnOperationChanged;
    }

    private void OnOperationChanged(WorkspaceOperation operation)
    {
        if (operation.ExecutionState.IsFinished())
            MarkSettled(operation);

        var snapshot = operation.ToSnapshot();
        Listeners.Tell(Changed, listener => listener(snapshot), logger);
    }

    /// <summary>Keeps the newest settled operations readable by id (the journal keeps them for good from step C).</summary>
    private void MarkSettled(WorkspaceOperation operation)
    {
        // Kept before it is taken out, so Find always knows it: the lock is already released, and a waiter that is told
        // "unknown" here would answer with the state it read before.
        var added = _settled.TryAdd(operation.Id, operation);
        _active.TryRemove(operation.Id, out _);
        if (!added)
            return;
        _settledOrder.Enqueue(operation);
        while (_settledOrder.Count > SettledKept && _settledOrder.TryDequeue(out var old))
            _settled.TryRemove(old.Id, out _);
    }

    /// <summary>A facade's start that joined the operation already running on its async flow.</summary>
    private sealed class JoinedPhase : IWorkspaceLockedOperation
    {
        private readonly WorkspaceOperation _owner;
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private JoinedPhase(WorkspaceOperation owner) => _owner = owner;

        public static JoinedPhase Start(WorkspaceOperation owner, Func<IWorkspaceLockedOperation, CancellationToken, Task> work, ILogger logger)
        {
            var phase = new JoinedPhase(owner);
            _ = Task.Run(async () =>
            {
                try
                {
                    await work(phase, owner.CancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // The owner's token: the owner's own work sees the same cancellation and settles the operation.
                }
                catch (Exception ex)
                {
                    // The facade reports its result through its own completion source before it rethrows.
                    logger.LogWarning(ex, "A joined phase of operation {OperationId} threw: {Message}", owner.Id, ex.Message);
                }
                finally
                {
                    phase._completed.TrySetResult();
                }
            });
            return phase;
        }

        public int WorkspaceId => _owner.WorkspaceId;
        public WorkspaceFeatureContextId? ContextId => _owner.ContextId;
        public string OperationKind => _owner.OperationKind;
        public string OverlayKey => _owner.OverlayKey;
        public string DisplayMessage => _owner.DisplayMessage;
        public Task WhenCompleted => _completed.Task;
        public CancellationToken CancellationToken => _owner.CancellationToken;
        public void ReportProgress(string message) => _owner.ReportProgress(message);
        public void ReportProgress(OperationProgress progress) => _owner.ReportProgress(progress);
        public Task RunBackgroundableAsync(Func<CancellationToken, Task> work) => _owner.RunBackgroundableAsync(work);
    }
}
