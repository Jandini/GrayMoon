using System.Threading.Channels;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Git;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Features;

namespace GrayMoon.App.Services.Workspaces;

/// <summary>
/// Asked to read a repository again when what is stored for it cannot be trusted: two reports whose order is not
/// known, or evidence that was lost. A request never changes stored state by itself; it schedules one authoritative
/// read of that one repository in that one context.
/// </summary>
public interface IRepositoryStateReconciler
{
    /// <summary>
    /// Queues a read of one repository of one context. A repository that already waits for its read is not queued again.
    /// Returns false when it already waited or the queue is full (the periodic audit then covers it). Never throws.
    /// </summary>
    bool Request(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string reason);
}

/// <summary>
/// Runs the requested reads one at a time, each in a scope of its own, through the existing single-repository
/// refresh (<see cref="WorkspaceGitService.SyncSingleRepositoryAsync"/>): the same read a user's Sync of one
/// repository makes, so its result is ordered against later reports like any operation's. The queue is bounded and
/// keyed, so a burst of ambiguous reports for one repository costs one read. A failed read is logged and not
/// retried here: the stored state is no worse than before, and the periodic audit and the next event still apply.
/// </summary>
/// <remarks>
/// The refresh takes no lock, so a read whose turn comes while an operation, a removal or a finalization changes the
/// context is set aside: an addition would store the same rows at the same time. It is made when that has ended, because
/// the periodic audit compares the commit and the branch only and would not find a stale version or commit count. Nothing
/// polls: <see cref="IWorkspaceOperationRunner.Changed"/> tells the end of an operation and of a removal's reservation,
/// <see cref="FeatureFinalizationCoordinator.Finalized"/> the end of a finalization.
/// </remarks>
public sealed class RepositoryStateReconciler(
    IServiceScopeFactory scopeFactory,
    IWorkspaceOperationLock operationLock,
    FeatureFinalizationCoordinator finalizationCoordinator,
    IWorkspaceOperationRunner operations,
    ILogger<RepositoryStateReconciler> logger) : BackgroundService, IRepositoryStateReconciler
{
    /// <summary>More than this many repositories waiting means something broader is wrong; the audit covers the rest.</summary>
    internal const int Capacity = 256;

    // Bounded by _pending, so a read that was set aside always gets back into the queue.
    private readonly Channel<ReadRequest> _channel = Channel.CreateUnbounded<ReadRequest>(new UnboundedChannelOptions { SingleReader = true });

    private readonly object _gate = new();
    // Queued or set aside, and not started yet, so a repository waits at most once.
    private readonly HashSet<(int ContextId, int RepositoryId)> _pending = [];
    // The part of _pending whose context is being changed.
    private readonly Dictionary<(int ContextId, int RepositoryId), ReadRequest> _setAside = [];

    public bool Request(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string reason)
    {
        var request = new ReadRequest(workspaceId, contextId, repositoryId, reason);
        bool isFull;
        lock (_gate)
        {
            if (_pending.Contains(request.Key))
                return false;

            isFull = _pending.Count >= Capacity;
            if (!isFull)
                _pending.Add(request.Key);
        }

        if (isFull)
        {
            logger.LogWarning(
                "Repository state read not queued (queue full): workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, reason={Reason}",
                workspaceId, contextId.Value, repositoryId, reason);
            return false;
        }

        _channel.Writer.TryWrite(request);
        logger.LogInformation(
            "Repository state will be read again: workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, reason={Reason}",
            workspaceId, contextId.Value, repositoryId, reason);
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        operations.Changed += QueueWhatIsFree;
        finalizationCoordinator.Finalized += QueueWhatIsFree;
        // An end that was told before this listened.
        QueueWhatIsFree();
        try
        {
            await foreach (var request in _channel.Reader.ReadAllAsync(stoppingToken))
                await RunAsync(request, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        finally
        {
            operations.Changed -= QueueWhatIsFree;
            finalizationCoordinator.Finalized -= QueueWhatIsFree;
        }
    }

    /// <summary>An operation or a removal is changing the checkouts of the context.</summary>
    internal static bool IsBeingChanged(IWorkspaceOperationLock operationLock, int workspaceId, WorkspaceFeatureContextId contextId) =>
        operationLock.IsWorkspaceStructurallyBusy(workspaceId) || operationLock.IsContextBusy(contextId) || operationLock.IsContextClosing(contextId);

    private bool HasToWait(ReadRequest request) =>
        IsBeingChanged(operationLock, request.WorkspaceId, request.ContextId) || finalizationCoordinator.IsFinalizing(request.ContextId.Value);

    private void SetAside(ReadRequest request)
    {
        lock (_gate)
        {
            _pending.Add(request.Key);
            _setAside[request.Key] = request;
        }

        logger.LogInformation(
            "Repository state is read again later, its context is being changed: workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, reason={Reason}",
            request.WorkspaceId, request.ContextId.Value, request.RepositoryId, request.Reason);
        // The change can have ended after it was seen and before the request was in the list: that end found nothing here.
        QueueWhatIsFree();
    }

    /// <summary>Puts each read back into the queue whose context nothing changes any more. Raised for every step of an operation, so it is cheap.</summary>
    private void QueueWhatIsFree()
    {
        ReadRequest[] waiting;
        lock (_gate)
        {
            if (_setAside.Count == 0)
                return;
            waiting = [.. _setAside.Values];
        }

        foreach (var request in waiting)
        {
            if (HasToWait(request))
                continue;

            bool isTaken;
            lock (_gate)
                isTaken = _setAside.Remove(request.Key);
            if (isTaken)
                _channel.Writer.TryWrite(request);
        }
    }

    /// <summary>
    /// One read, or none yet when the context is being changed. Any failure, also a cancellation that is not the shutdown,
    /// fails this request only.
    /// </summary>
    internal async Task RunAsync(ReadRequest request, CancellationToken stoppingToken)
    {
        if (HasToWait(request))
        {
            SetAside(request);
            return;
        }

        // From here a new report may queue the repository again: it would be newer than this read.
        lock (_gate)
            _pending.Remove(request.Key);

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var git = scope.ServiceProvider.GetRequiredService<WorkspaceGitService>();
            var (success, error) = await git.SyncSingleRepositoryAsync(
                request.RepositoryId, request.WorkspaceId, request.ContextId, stoppingToken);
            if (!success)
            {
                logger.LogWarning(
                    "Repository state could not be read again: workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, reason={Reason}, error={Error}",
                    request.WorkspaceId, request.ContextId.Value, request.RepositoryId, request.Reason, error);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Repository state read failed: workspace={WorkspaceId}, context={ContextId}, repo={RepositoryId}, reason={Reason}",
                request.WorkspaceId, request.ContextId.Value, request.RepositoryId, request.Reason);
        }
    }

    internal sealed record ReadRequest(int WorkspaceId, WorkspaceFeatureContextId ContextId, int RepositoryId, string Reason)
    {
        public (int ContextId, int RepositoryId) Key => (ContextId.Value, RepositoryId);
    }
}
