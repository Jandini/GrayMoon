using System.Collections.Concurrent;
using GrayMoon.App.Services.Ui;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Jobs;

public interface IBackgroundJobService
{
    /// <summary>Returns the most recent job for this key, or null if none.</summary>
    BackgroundJobHandle? GetJob(string jobKey);

    /// <summary>True when a job for this key is in Running state.</summary>
    bool IsRunning(string jobKey);

    /// <summary>
    /// True while any job of this circuit (browser tab) is running, on whatever page it was started. A full page
    /// reload ends the circuit and with it every such job, so a caller asks this before it forces one.
    /// </summary>
    bool HasRunningJobs { get; }

    /// <summary>
    /// Starts a new background job for jobKey. If a Running job already exists for the key,
    /// or the Workspace or context lock is held by another operation, the work is dropped and the returned handle
    /// shows the running job with <see cref="BackgroundJobHandle.WasStarted"/> false, and this tab is told with a
    /// warning toast (<see cref="BackgroundJobService.StartRefusedMessage"/>), so a caller need not report it again.
    /// Otherwise creates a new handle, stores it, and launches the work.
    /// Workspace mutation keys share one process-wide run per workspace.
    /// </summary>
    /// <param name="workingContextId">
    /// The context the work is for, captured when it is queued. The start is refused while that Feature is being removed
    /// (<see cref="AdmissionRefusal.ContextRemoving"/>), also when the job locks the whole Workspace.
    /// </param>
    BackgroundJobHandle StartJob(string jobKey, string displayMessage,
        Func<BackgroundJobHandle, CancellationToken, Task> work, WorkspaceFeatureContextId? workingContextId = null);

    /// <summary>
    /// Starts a Workspace operation for one intent, as a human, with the lock <paramref name="scope"/> names. Refused
    /// like <see cref="StartJob"/> when the key or the lock is busy, or the Feature it is for is being removed.
    /// </summary>
    /// <param name="workingContextId">As in <see cref="StartJob"/>; a context <paramref name="scope"/> already names it.</param>
    /// <param name="isShownInPlace">The page of <paramref name="jobKey"/> shows the job itself: <see cref="BackgroundJobHandle.IsShownInPlace"/>.</param>
    BackgroundJobHandle StartWorkspaceJob(string jobKey, string displayMessage, OperationDescriptor descriptor,
        OperationScope scope, Func<BackgroundJobHandle, CancellationToken, Task> work, WorkspaceFeatureContextId? workingContextId = null,
        bool isShownInPlace = false);

    /// <summary>
    /// Shows <paramref name="work"/> in this tab's overlay under <paramref name="jobKey"/> without taking any Workspace
    /// or context lock, for a long step that changes nothing (the AI writing a commit message). The task ends when the
    /// work has ended and the key is free again, so a locked job can start under the same key right after it. False when
    /// the key's own job already runs: nothing ran, and this tab is told like <see cref="StartJob"/>. Abort cancels the
    /// work and throws <see cref="OperationCanceledException"/>; closing the tab only hides it.
    /// </summary>
    /// <param name="isShownInPlace">As in <see cref="StartWorkspaceJob"/>.</param>
    Task<bool> RunWithoutLockAsync(string jobKey, string displayMessage,
        Func<BackgroundJobHandle, CancellationToken, Task> work, CancellationToken cancellationToken, bool isShownInPlace = false);

    /// <summary>
    /// True when a start of <paramref name="scope"/> under <paramref name="jobKey"/> would be refused now: the key's own
    /// job runs, the Workspace is structurally busy, or (for a context) that context is busy, or (for structural) any
    /// context is. Unlike <see cref="IsRunning"/>, work in another context does not count.
    /// </summary>
    bool IsBusyFor(string jobKey, OperationScope scope);

    /// <summary>Fires on any job state change (start, progress, complete, fault, abort). Raised on a background thread.</summary>
    event Action? Changed;
}

/// <summary>
/// Scoped per Blazor circuit. Tracks overlay handles by URL-path key; jobs survive page navigation
/// within the same browser tab. Workspace mutations are hosted by
/// <see cref="IWorkspaceOperationRunner"/> so a second tab attaches instead of starting a second run.
/// Disposing the service (tab closed) cancels circuit-only jobs and detaches overlay handles
/// without aborting a process-wide workspace operation.
/// </summary>
public sealed class BackgroundJobService : IBackgroundJobService, IDisposable
{
    private readonly ConcurrentDictionary<string, BackgroundJobHandle> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _attachLock = new();
    private readonly OperationCoordinator _coordinator;
    private readonly IWorkspaceOperationRunner _runner;
    private readonly ILogger<BackgroundJobService> _logger;
    private readonly IToastService _toast;
    private readonly MessageCornerService? _corner;

    /// <summary>The warning shown in this tab when a start is refused because another operation is running.</summary>
    internal const string StartRefusedMessage = "Another operation is still running, so this one was not started. Try again when it finishes.";

    /// <summary>The key of the conflict card shown when an AI operation holds the lock this tab's action needs.</summary>
    internal const string AiConflictKey = "ai-conflict";

    public event Action? Changed;

    // This service, the toast service and the message corner are scoped to the circuit, so a message reaches the tab that asked.
    public BackgroundJobService(OperationCoordinator coordinator, IToastService toast, ILogger<BackgroundJobService> logger, MessageCornerService? corner = null)
    {
        _coordinator = coordinator;
        _runner = coordinator.Runner;
        _toast = toast;
        _corner = corner;
        _logger = logger;
        _runner.Changed += RaiseChanged;
    }

    public BackgroundJobHandle? GetJob(string jobKey)
    {
        if (_jobs.TryGetValue(jobKey, out var existing) && existing.State == BackgroundJobState.Running)
            return existing;

        if (TryGetMatchingOperation(jobKey, out var operation) && operation != null)
            return Attach(jobKey, operation);

        return _jobs.TryGetValue(jobKey, out existing) ? existing : null;
    }

    public bool IsRunning(string jobKey)
    {
        if (_jobs.TryGetValue(jobKey, out var handle) && handle.State == BackgroundJobState.Running)
            return true;

        return WorkspaceJobKeys.IsMutationKey(jobKey, out var workspaceId) && HasHumanWork(workspaceId, scope: null);
    }

    public bool IsBusyFor(string jobKey, OperationScope scope)
    {
        if (_jobs.TryGetValue(jobKey, out var handle) && handle.State == BackgroundJobState.Running)
            return true;

        return HasHumanWork(scope.WorkspaceId, scope);
    }

    /// <summary>
    /// True when work that is not an AI agent's runs in the Workspace (or, with a scope, would refuse that scope). AI
    /// work never disables a page (plan 5.1): a person's click is still refused atomically by the coordinator, and the
    /// refusal names the AI operation (<see cref="PostAiConflict"/>).
    /// </summary>
    private bool HasHumanWork(int workspaceId, OperationScope? scope) =>
        _runner.ListActive(workspaceId).Any(o =>
            o.Actor.Origin != OperationOrigin.Mcp
            && o.State == BackgroundJobState.Running
            && (scope is not { ContextId: { } contextId } || o.IsStructural || o.ContextId == contextId));

    public bool HasRunningJobs => _jobs.Values.Any(job => job.State == BackgroundJobState.Running);

    public BackgroundJobHandle StartJob(string jobKey, string displayMessage,
        Func<BackgroundJobHandle, CancellationToken, Task> work, WorkspaceFeatureContextId? workingContextId = null)
    {
        if (_jobs.TryGetValue(jobKey, out var existing) && existing.State == BackgroundJobState.Running)
        {
            _logger.LogInformation(
                "Background job {JobKey} was not started: '{Running}' is already running for this key.",
                jobKey, existing.DisplayMessage);
            _toast.ShowWarning(StartRefusedMessage);
            return existing.AsNotStarted();
        }

        if (WorkspaceJobKeys.IsMutationKey(jobKey, out var workspaceId))
            return StartWorkspaceJob(workspaceId, jobKey, displayMessage, work, workingContextId);

        var handle = new BackgroundJobHandle(jobKey, displayMessage);
        handle.Changed += RaiseChanged;
        _jobs[jobKey] = handle;

        _ = Task.Run(async () =>
        {
            using var _ = TerminalSinkContext.Use(handle.Terminal);
            try
            {
                await work(handle, handle.CancellationToken);
                handle.MarkCompleted();
            }
            catch (OperationCanceledException)
            {
                handle.MarkAborted();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background job {JobKey} failed: {Message}", jobKey, ex.Message);
                handle.MarkFaulted(ex);
            }
            finally
            {
                RaiseChanged();
            }
        });

        RaiseChanged();
        return handle;
    }

    public async Task<bool> RunWithoutLockAsync(
        string jobKey,
        string displayMessage,
        Func<BackgroundJobHandle, CancellationToken, Task> work,
        CancellationToken cancellationToken,
        bool isShownInPlace = false)
    {
        if (GetJob(jobKey) is { State: BackgroundJobState.Running } existing)
        {
            _logger.LogInformation(
                "Background job {JobKey} was not started: '{Running}' is already running for this key.",
                jobKey, existing.DisplayMessage);
            _toast.ShowWarning(StartRefusedMessage);
            return false;
        }

        var handle = new BackgroundJobHandle(jobKey, displayMessage, isShownInPlace);
        // Not the handle's own token: that one is also cancelled when the circuit ends, and a reload must not stop the work.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        void OnHandleChanged()
        {
            if (handle.State == BackgroundJobState.Aborted)
                cts.Cancel();
            RaiseChanged();
        }

        handle.Changed += OnHandleChanged;
        _jobs[jobKey] = handle;
        RaiseChanged();
        try
        {
            await Task.Run(async () =>
            {
                using var _ = TerminalSinkContext.Use(handle.Terminal);
                await work(handle, cts.Token);
            }, CancellationToken.None);
            // An Abort that arrives as the work ends still counts: the caller must not go on.
            cts.Token.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            handle.MarkFaulted(ex);
            throw;
        }
        finally
        {
            handle.Changed -= OnHandleChanged;
            if (handle.State == BackgroundJobState.Running)
                handle.MarkCompleted();
            RaiseChanged();
        }
    }

    private BackgroundJobHandle StartWorkspaceJob(
        int workspaceId,
        string jobKey,
        string displayMessage,
        Func<BackgroundJobHandle, CancellationToken, Task> work,
        WorkspaceFeatureContextId? workingContextId)
    {
        // Context-scoped overlay keys (/workspaces/{id}/ctx/{contextId}/...) use hierarchical context locks
        // so Feature A and Feature B mutations can run concurrently.
        var scope = WorkspaceJobKeys.TryGetContextId(jobKey, out _, out var contextIdValue)
            ? OperationScope.Context(workspaceId, new WorkspaceFeatureContextId(contextIdValue))
            : OperationScope.Structural(workspaceId);
        var descriptor = OperationDescriptors.PageJob(displayMessage) with { Structural = scope.IsStructural };
        return StartWorkspaceJob(jobKey, displayMessage, descriptor, scope, work, workingContextId);
    }

    /// <summary>
    /// Starts a page job for one intent through the coordinator, as a human. The lock follows
    /// <paramref name="scope"/>: a context scope lets other contexts of the Workspace run at the same time.
    /// </summary>
    public BackgroundJobHandle StartWorkspaceJob(
        string jobKey,
        string displayMessage,
        OperationDescriptor descriptor,
        OperationScope scope,
        Func<BackgroundJobHandle, CancellationToken, Task> work,
        WorkspaceFeatureContextId? workingContextId = null,
        bool isShownInPlace = false)
    {
        if (_jobs.TryGetValue(jobKey, out var existing) && existing.State == BackgroundJobState.Running)
        {
            _logger.LogInformation(
                "Background job {JobKey} was not started: '{Running}' is already running for this key.",
                jobKey, existing.DisplayMessage);
            _toast.ShowWarning(StartRefusedMessage);
            return existing.AsNotStarted();
        }

        var started = _coordinator.TryAdmit(
            new OperationRequest(descriptor, scope, OperationActor.Human, jobKey, displayMessage, WorkingContextId: workingContextId),
            async (operation, ct) =>
            {
                var bound = Attach(jobKey, operation);
                await work(bound, ct);
                return null;
            },
            out var operation,
            out var result,
            configure: started => started.IsShownInPlace = isShownInPlace);

        if (result.Refusal == AdmissionRefusal.ContextRemoving)
            return RefuseRemoving(jobKey, displayMessage);
        return AttachStartResult(jobKey, operation!, started);
    }

    /// <summary>
    /// The Feature the work is for is being removed: nothing runs that could be shown, so the handle is of an ended job, is
    /// not kept, and this tab is told why.
    /// </summary>
    private BackgroundJobHandle RefuseRemoving(string jobKey, string displayMessage)
    {
        _logger.LogInformation("Background job {JobKey} was not started: its Feature is being removed.", jobKey);
        _toast.ShowWarning(AdmissionRefusals.ContextRemovingText);
        var handle = new BackgroundJobHandle(jobKey, displayMessage);
        handle.MarkAborted();
        return handle.AsNotStarted();
    }

    /// <summary>
    /// Attaches the overlay handle for <paramref name="operation"/>. When the lock was refused, the operation is the
    /// one already holding it and the caller's work was dropped: the returned handle shows that operation with
    /// <see cref="BackgroundJobHandle.WasStarted"/> false, so the caller cannot mistake it for its own run.
    /// </summary>
    private BackgroundJobHandle AttachStartResult(string jobKey, WorkspaceOperation operation, bool started)
    {
        if (!started && operation.Actor.Origin == OperationOrigin.Mcp)
        {
            // Not attached: an AI operation is never shown in this tab's overlay. The person learns which one holds
            // the lock and chooses: view it, wait (close the card) or abort it. Nothing is queued or retried.
            _logger.LogInformation(
                "Background job {JobKey} was not started: AI operation {OperationId} ({Intent}) holds the lock.",
                jobKey, operation.Id, operation.OperationKind);
            PostAiConflict(operation);
            return new BackgroundJobHandle(jobKey, operation).AsNotStarted();
        }

        var handle = WorkspaceJobKeys.OverlayMatches(jobKey, operation)
            ? Attach(jobKey, operation)
            : Attach(operation.OverlayKey, operation);
        if (started)
            return handle;

        _logger.LogInformation(
            "Background job {JobKey} was not started: '{Running}' ({RunningKey}) holds the lock.",
            jobKey, operation.DisplayMessage, operation.OverlayKey);
        _toast.ShowWarning(StartRefusedMessage);
        return handle.AsNotStarted();
    }

    /// <summary>
    /// The conflict card (plan 5.2): which AI operation holds the lock, with View Agents and an Abort of that
    /// exact operation. Without a message corner (tests, a non-circuit scope) the generic warning toast is shown.
    /// </summary>
    private void PostAiConflict(WorkspaceOperation operation)
    {
        if (_corner is null)
        {
            _toast.ShowWarning(StartRefusedMessage);
            return;
        }

        var id = operation.Id;
        _corner.Post(new CornerResult(
            AiConflictKey,
            MessageSeverity.Warning,
            "An AI agent is working here, so this was not started",
            AiConflictText(operation),
            [],
            DateTime.UtcNow,
            Actions:
            [
                new CornerAction("View Agents", Href: "ai-operations"),
                new CornerAction("Abort AI operation", OnClick: () => _coordinator.RequestCancelAsync(id, OperationActor.Human, "Aborted by a person in GrayMoon."), Danger: true),
            ]));
    }

    /// <summary>
    /// The card's text: the agent, the operation it runs (its intent's label, which stays the same for the whole run)
    /// and, when the operation reported one, where it is now (its level, or what it waits for), so the person can
    /// judge whether to wait or abort. No quotation marks: each text is its own sentence, its trailing dots removed.
    /// </summary>
    internal static string AiConflictText(WorkspaceOperation operation)
    {
        var label = OperationLabel.Plain(operation.Descriptor.DisplayText);
        var progress = OperationLabel.Plain(operation.DisplayMessage);
        var now = progress.Length == 0 || string.Equals(progress, label, StringComparison.Ordinal)
            ? ""
            : $" Now {progress}.";
        return $"{operation.Actor.Label} is running {label}.{now} Wait for it to finish and try again, or abort it.";
    }

    private bool TryGetMatchingOperation(string jobKey, out WorkspaceOperation? operation)
    {
        operation = null;
        if (!WorkspaceJobKeys.TryGetWorkspaceId(jobKey, out var workspaceId))
            return false;

        // Every running operation of the Workspace, not only GetRunning's pick: two contexts can each run one, and
        // the key (with its ?context=) says which one this page shows.
        // AI work never shows the page overlay, on any page (plan 5.1); it is shown on Agents instead.
        operation = _runner.ListActive(workspaceId)
            .FirstOrDefault(o => o.State == BackgroundJobState.Running
                                 && o.Actor.Origin != OperationOrigin.Mcp
                                 && WorkspaceJobKeys.OverlayMatches(jobKey, o));
        return operation != null;
    }

    /// <summary>The start and its work ask for the handle on two threads; both get the same one.</summary>
    private BackgroundJobHandle Attach(string jobKey, WorkspaceOperation operation)
    {
        lock (_attachLock)
        {
            if (_jobs.TryGetValue(jobKey, out var existing) && existing.IsBoundTo(operation))
                return existing;

            var handle = new BackgroundJobHandle(jobKey, operation);
            handle.Changed += RaiseChanged;
            _jobs[jobKey] = handle;
            return handle;
        }
    }

    private void RaiseChanged()
    {
        Listeners.Tell(Changed, listener => listener(), _logger);
    }

    public void Dispose()
    {
        _runner.Changed -= RaiseChanged;
        foreach (var handle in _jobs.Values)
            handle.Dispose();
        _jobs.Clear();
    }
}
