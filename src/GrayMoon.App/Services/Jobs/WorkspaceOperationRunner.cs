using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using GrayMoon.Abstractions.Logging;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Serilog.Context;

namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// The hierarchical process-wide lock under <see cref="OperationCoordinator"/>: a structural operation locks the whole
/// Workspace and blocks every context; a context operation locks only its context, so different contexts run
/// concurrently. It also holds the shared uses of a context and the reservation of a context whose Feature is being
/// removed; neither counts as a context mutation. Its start methods are internal: production code starts work only through the coordinator
/// (<c>OperationStartConventionTests</c>); readers use <see cref="IWorkspaceOperationRunner"/>.
/// </summary>
public sealed class WorkspaceOperationRunner(ILogger<WorkspaceOperationRunner> logger, TimeProvider? timeProvider = null)
    : IWorkspaceOperationRunner
{
    private static readonly OperationDescriptor UntypedDescriptor = new("workspace", OperationRisk.Local, Structural: true, "Working...");

    private readonly object _gate = new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<int, WorkspaceOperation> _structuralByWorkspace = new();
    private readonly ConcurrentDictionary<int, WorkspaceOperation> _contextByContextId = new();
    private readonly ConcurrentDictionary<int, ConcurrentDictionary<int, byte>> _contextIdsByWorkspace = new();
    // Both by context id, read and written under _gate only.
    private readonly Dictionary<int, ContextClosing> _closingByContextId = [];
    private readonly Dictionary<int, List<ContextUse>> _usesByContextId = [];

    public event Action? Changed;

    /// <summary>Raised with the operation on every change of any operation, including its settling. Background thread.</summary>
    internal event Action<WorkspaceOperation>? OperationChanged;

    public WorkspaceOperation? GetRunning(int workspaceId)
    {
        if (_structuralByWorkspace.TryGetValue(workspaceId, out var structural))
            return structural;

        if (_contextIdsByWorkspace.TryGetValue(workspaceId, out var set))
        {
            foreach (var contextId in set.Keys.Order())
            {
                if (_contextByContextId.TryGetValue(contextId, out var op))
                    return op;
            }
        }

        return null;
    }

    public IReadOnlyList<WorkspaceOperation> ListActive(int workspaceId)
    {
        var list = new List<WorkspaceOperation>();
        if (_structuralByWorkspace.TryGetValue(workspaceId, out var structural))
            list.Add(structural);
        if (_contextIdsByWorkspace.TryGetValue(workspaceId, out var set))
        {
            foreach (var contextId in set.Keys.Order())
            {
                if (_contextByContextId.TryGetValue(contextId, out var op))
                    list.Add(op);
            }
        }

        return list;
    }

    /// <summary>The unsettled operation with this id, wherever it holds its lock.</summary>
    internal WorkspaceOperation? Find(OperationId id) =>
        _structuralByWorkspace.Values.FirstOrDefault(o => o.Id == id)
        ?? _contextByContextId.Values.FirstOrDefault(o => o.Id == id);

    public WorkspaceOperation? GetRunningForContext(WorkspaceFeatureContextId contextId)
        => _contextByContextId.TryGetValue(contextId.Value, out var op) ? op : null;

    public bool IsBusy(int workspaceId)
        => IsWorkspaceStructurallyBusy(workspaceId) || HasAnyContextMutation(workspaceId);

    public bool IsWorkspaceStructurallyBusy(int workspaceId)
        => _structuralByWorkspace.ContainsKey(workspaceId);

    public bool IsContextBusy(WorkspaceFeatureContextId contextId)
        => _contextByContextId.ContainsKey(contextId.Value);

    /// <summary>
    /// Reserves the context for the removal of its Feature and captures, in the same step, what runs there: the operation
    /// of the context, the structural operation of the Workspace and the open uses. <paramref name="owner"/> is the
    /// operation that asks for the removal and waits for it, so it is not waited for.
    /// </summary>
    internal bool TryBeginClosing(
        WorkspaceFeatureContextId contextId,
        int workspaceId,
        WorkspaceOperation? owner,
        [NotNullWhen(true)] out IContextClosing? closing)
    {
        ContextClosing created;
        var operations = new List<WorkspaceOperation>();
        lock (_gate)
        {
            closing = null;
            if (_closingByContextId.ContainsKey(contextId.Value))
                return false;

            if (_structuralByWorkspace.TryGetValue(workspaceId, out var structural))
                operations.Add(structural);
            if (_contextByContextId.TryGetValue(contextId.Value, out var ofContext))
                operations.Add(ofContext);
            operations.RemoveAll(o => ReferenceEquals(o, owner));
            var uses = _usesByContextId.TryGetValue(contextId.Value, out var open)
                ? open.Where(u => owner is null || !ReferenceEquals(u.Operation, owner)).ToList()
                : [];

            created = new ContextClosing(_gate, owner, operations, uses, c => EndClosing(contextId, c));
            created.CompleteIfQuiet();
            _closingByContextId[contextId.Value] = created;
        }

        foreach (var operation in operations)
            _ = LeaveWhenSettledAsync(created, operation);
        closing = created;
        return true;
    }

    private async Task LeaveWhenSettledAsync(ContextClosing closing, WorkspaceOperation operation)
    {
        await operation.WhenCompleted.ConfigureAwait(false);
        lock (_gate)
        {
            closing.Remove(operation);
            closing.CompleteIfQuiet();
        }

        closing.TellChanged(logger);
    }

    private void EndClosing(WorkspaceFeatureContextId contextId, ContextClosing closing)
    {
        lock (_gate)
        {
            if (_closingByContextId.TryGetValue(contextId.Value, out var current) && ReferenceEquals(current, closing))
                _closingByContextId.Remove(contextId.Value);
        }

        Listeners.Tell(Changed, listener => listener(), logger);
    }

    /// <summary>
    /// True when <paramref name="contextId"/> is reserved for a removal and <paramref name="operation"/> (null for work of
    /// no operation) is not one the removal still waits for, or that asked for it while it waits.
    /// </summary>
    internal bool IsClosedTo(WorkspaceFeatureContextId contextId, WorkspaceOperation? operation)
    {
        lock (_gate)
            return IsClosedToLocked(contextId, operation);
    }

    private bool IsClosedToLocked(WorkspaceFeatureContextId contextId, WorkspaceOperation? operation) =>
        _closingByContextId.TryGetValue(contextId.Value, out var closing) && !closing.Admits(operation);

    /// <summary>Opens a shared use of the context (see <see cref="IWorkspaceOperationLock.TryEnterContextUse"/>), as a step of <paramref name="operation"/> if any.</summary>
    internal bool TryEnterContextUse(
        WorkspaceFeatureContextId contextId,
        string what,
        WorkspaceOperation? operation,
        [NotNullWhen(true)] out IDisposable? use)
    {
        ContextClosing? closing;
        lock (_gate)
        {
            use = null;
            if (IsClosedToLocked(contextId, operation))
                return false;

            var opened = new ContextUse(what, operation, ended => EndUse(contextId, ended));
            if (!_usesByContextId.TryGetValue(contextId.Value, out var uses))
                _usesByContextId[contextId.Value] = uses = [];
            uses.Add(opened);
            closing = _closingByContextId.GetValueOrDefault(contextId.Value);
            closing?.Add(opened);
            use = opened;
        }

        closing?.TellChanged(logger);
        return true;
    }

    private void EndUse(WorkspaceFeatureContextId contextId, ContextUse use)
    {
        ContextClosing? closing;
        lock (_gate)
        {
            if (_usesByContextId.TryGetValue(contextId.Value, out var uses) && uses.Remove(use) && uses.Count == 0)
                _usesByContextId.Remove(contextId.Value);
            closing = _closingByContextId.GetValueOrDefault(contextId.Value);
            closing?.Remove(use);
            closing?.CompleteIfQuiet();
        }

        closing?.TellChanged(logger);
    }

    /// <summary>
    /// The one start: takes the lock <paramref name="scope"/> needs, or returns the operation that holds it. The work
    /// runs on the thread pool; a null report marks a legacy delegate that reports no outcome.
    /// A start in a context that is being removed is refused first, with no holder: the scope's own context, or the
    /// <paramref name="workingContextId"/> a structural start names.
    /// </summary>
    internal bool TryStart(
        OperationDescriptor descriptor,
        OperationScope scope,
        OperationActor actor,
        string overlayKey,
        string displayMessage,
        Func<WorkspaceOperation, CancellationToken, Task<OperationOutcomeReport?>> work,
        out WorkspaceOperation? operation,
        [NotNullWhen(false)] out AdmissionRefusal? refusal,
        WorkspaceFeatureContextId? workingContextId = null,
        Action<WorkspaceOperation>? configure = null)
    {
        var workspaceId = scope.WorkspaceId;
        refusal = AdmissionRefusal.Busy;
        lock (_gate)
        {
            if ((scope.ContextId ?? workingContextId) is { } changed && IsClosedToLocked(changed, operation: null))
            {
                operation = null;
                refusal = AdmissionRefusal.ContextRemoving;
                return false;
            }

            if (_structuralByWorkspace.TryGetValue(workspaceId, out var structural))
            {
                operation = structural;
                return false;
            }

            WorkspaceOperation created;
            Action releaseLock;
            if (scope.ContextId is { } contextId)
            {
                if (_contextByContextId.TryGetValue(contextId.Value, out var existing))
                {
                    operation = existing;
                    return false;
                }

                created = new WorkspaceOperation(descriptor, actor, workspaceId, overlayKey, displayMessage, contextId, _time, logger);
                _contextByContextId[contextId.Value] = created;
                _contextIdsByWorkspace.GetOrAdd(workspaceId, _ => new ConcurrentDictionary<int, byte>())[contextId.Value] = 0;
                releaseLock = () =>
                {
                    lock (_gate)
                    {
                        _contextByContextId.TryRemove(new KeyValuePair<int, WorkspaceOperation>(contextId.Value, created));
                        if (_contextIdsByWorkspace.TryGetValue(workspaceId, out var wsSet))
                        {
                            wsSet.TryRemove(contextId.Value, out _);
                            if (wsSet.IsEmpty)
                                _contextIdsByWorkspace.TryRemove(workspaceId, out _);
                        }
                    }
                };
            }
            else
            {
                if (HasAnyContextMutation(workspaceId))
                {
                    operation = GetRunning(workspaceId)!;
                    return false;
                }

                created = new WorkspaceOperation(descriptor, actor, workspaceId, overlayKey, displayMessage, contextId: null, _time, logger);
                _structuralByWorkspace[workspaceId] = created;
                releaseLock = () =>
                {
                    lock (_gate)
                        _structuralByWorkspace.TryRemove(new KeyValuePair<int, WorkspaceOperation>(workspaceId, created));
                };
            }

            operation = created;
            created.Changed += () => RaiseChanged(created);
            // Before the work can run or be cancelled: the coordinator's hooks (journal, holds).
            configure?.Invoke(created);
            _ = RunAsync(created, work, releaseLock);
        }

        refusal = null;
        Listeners.Tell(Changed, listener => listener(), logger);
        return true;
    }

    /// <summary>Test convenience: a context start of an untyped intent by a human.</summary>
    internal bool TryStartContext(
        WorkspaceFeatureContextId contextId,
        int workspaceId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        out IWorkspaceLockedOperation operation)
    {
        var started = TryStart(
            UntypedDescriptor with { Intent = operationKind, Structural = false },
            OperationScope.Context(workspaceId, contextId),
            OperationActor.Human,
            overlayKey,
            displayMessage,
            async (op, ct) =>
            {
                await work(op, ct);
                return null;
            },
            out var concrete,
            out _);
        operation = concrete!;
        return started;
    }

    /// <summary>Test convenience: a structural start of an untyped intent by a human.</summary>
    internal bool TryStartStructural(
        int workspaceId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<IWorkspaceLockedOperation, CancellationToken, Task> work,
        out IWorkspaceLockedOperation operation)
    {
        var started = TryStart(workspaceId, operationKind, overlayKey, displayMessage, async (op, ct) => await work(op, ct), out var concrete);
        operation = concrete;
        return started;
    }

    /// <summary>Test convenience: a structural start of an untyped intent by a human.</summary>
    internal bool TryStart(
        int workspaceId,
        string operationKind,
        string overlayKey,
        string displayMessage,
        Func<WorkspaceOperation, CancellationToken, Task> work,
        out WorkspaceOperation operation)
    {
        var started = TryStart(
            UntypedDescriptor with { Intent = operationKind },
            OperationScope.Structural(workspaceId),
            OperationActor.Human,
            overlayKey,
            displayMessage,
            async (op, ct) =>
            {
                await work(op, ct);
                return null;
            },
            out var concrete,
            out _);
        operation = concrete!;
        return started;
    }

    /// <summary>
    /// Runs the work and settles the operation, in a fixed order: record the outcome, release the lock, publish the
    /// Settled state, complete <see cref="WorkspaceOperation.WhenCompleted"/>. The lock is released before anyone hears
    /// "settled", so a listener can start the next operation at once.
    /// </summary>
    private Task RunAsync(
        WorkspaceOperation created,
        Func<WorkspaceOperation, CancellationToken, Task<OperationOutcomeReport?>> work,
        Action releaseLock)
        => Task.Run(async () =>
        {
            using var operationScope = GrayMoonOperationContext.Begin(created.Id.Value);
            using var operationProp = LogContext.PushProperty(GrayMoonLogProperties.OperationId, created.Id.Value);
            using var _ = TerminalSinkContext.Use(created.Terminal);
            using var ambient = OperationAmbient.Enter(created);
            OperationOutcomeReport report;
            Exception? fault = null;
            try
            {
                report = await work(created, created.CancellationToken)
                    ?? new OperationOutcomeReport(OperationOutcomeStatus.Succeeded, Unclassified: true);
            }
            catch (OperationCanceledException ex)
            {
                if (created.CancelRequest is not null)
                {
                    report = new OperationOutcomeReport(created.AnyTargetChanged() ? OperationOutcomeStatus.Partial : OperationOutcomeStatus.Cancelled);
                }
                else
                {
                    // Not a user abort: a timeout or an internal token.
                    fault = ex;
                    report = OperationOutcomeReport.Failed("The operation was cancelled internally.");
                }
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Workspace {WorkspaceId} operation {OperationKind} failed: {Message}",
                    created.WorkspaceId,
                    created.OperationKind,
                    ex.Message);
                fault = ex;
                report = OperationOutcomeReport.Failed(ex.Message);
            }

            // A failure after a Worker command was sent and its reply lost may have changed something: Unknown, and
            // the operation needs recovery (contract section 6). A user's cancel keeps its own classification. An intent that
            // is safe to repeat needs none: the next call settles what the lost command did.
            if (report.Status == OperationOutcomeStatus.Failed && created.ReplyLost && !created.Descriptor.IsSafeToRepeat)
                report = report with { Status = OperationOutcomeStatus.Unknown };

            try
            {
                created.RecordOutcome(report, fault);
                if (created.BeforeRelease is { } beforeRelease)
                {
                    try
                    {
                        await beforeRelease(created);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Settling operation {OperationId} could not be recorded: {Message}", created.Id, ex.Message);
                    }
                }

                releaseLock();
            }
            finally
            {
                created.PublishSettled();
            }
        });

    private bool HasAnyContextMutation(int workspaceId)
        => _contextIdsByWorkspace.TryGetValue(workspaceId, out var set) && !set.IsEmpty;

    private void RaiseChanged(WorkspaceOperation operation)
    {
        Listeners.Tell(OperationChanged, listener => listener(operation), logger);
        Listeners.Tell(Changed, listener => listener(), logger);
    }
}
