using System.Collections.Concurrent;
using GrayMoon.App.Services.Application;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// Brings the main checkouts of a Workspace up to date before a Feature is removed: a fetch of every repository, then a
/// pull of each one that is behind (<see cref="IWorkspaceSyncOperations.PullBehindAsync"/>), never a push. Used by the
/// removal queue when the person ticked it, and by the merge run before it removes the Feature.
/// </summary>
public interface IMainCheckoutsPull
{
    /// <summary>
    /// Fetches and pulls. Throws only for a cancellation that arrives before the pull has begun; every other problem is in
    /// the result, so the caller's removal goes on.
    /// </summary>
    Task<PullBehindResult> RunAsync(int workspaceId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken);
}

/// <remarks>
/// The pull changes checked-out files, so it takes the lock of the main checkouts' context: as an operation of its own, or as
/// a step of the operation it runs in when that one holds the lock already (a wrap). When something else runs there, nothing
/// is pulled and the result names it; it never waits for that work, which could wait for a person. Two removals of one
/// Workspace take turns, because the second one must not find the first one's pull and report it as a reason.
/// </remarks>
public sealed class MainCheckoutsPull(
    IServiceScopeFactory scopeFactory,
    IWorkspaceRemoteRefresh remoteRefresh,
    OperationCoordinator coordinator,
    ILogger<MainCheckoutsPull> logger) : IMainCheckoutsPull
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _turns = new();

    public async Task<PullBehindResult> RunAsync(int workspaceId, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        PullBehindRequest request;
        try
        {
            WorkspaceFeatureContextId contextId;
            await using (var scope = scopeFactory.CreateAsyncScope())
            {
                contextId = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureContextResolver>()
                    .GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId, cancellationToken);
            }

            progress.Report("Fetching the main checkouts...");
            // A fetch that is running now may have begun before the last merge.
            var fetchErrors = await remoteRefresh.RunAsync(workspaceId, contextId, cancellationToken, startedAfterThisCall: true);
            request = new PullBehindRequest(workspaceId, contextId) { FetchErrors = fetchErrors };
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The main checkouts could not be fetched, so none is pulled. WorkspaceId={WorkspaceId}", workspaceId);
            return PullBehindResult.Nothing with { NotRunReason = $"the fetch failed. {ex.Message}" };
        }

        var turn = _turns.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(cancellationToken);
        try
        {
            return await PullAsync(request, progress, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The pull of the main checkouts failed. WorkspaceId={WorkspaceId}", workspaceId);
            return PullBehindResult.Nothing with { NotRunReason = $"it failed. {ex.Message}" };
        }
        finally
        {
            turn.Release();
        }
    }

    private async Task<PullBehindResult> PullAsync(PullBehindRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        var lockScope = OperationScope.Context(request.WorkspaceId, request.ContextId);
        var ambient = OperationAmbient.Current;
        if (ambient?.Scope.Covers(lockScope) == true)
            return await PullBehindAsync(request, progress, cancellationToken);

        PullBehindResult? pulled = null;
        var started = coordinator.TryAdmit(
            // The one that asked: a person's hold stops an agent's pull here as everywhere else.
            new OperationRequest(OperationDescriptors.PullMainCheckouts, lockScope, ambient?.Actor ?? OperationActor.Human),
            async (operation, operationToken) =>
            {
                using var either = CancellationTokenSource.CreateLinkedTokenSource(operationToken, cancellationToken);
                pulled = await PullBehindAsync(request, new Both(operation, progress), either.Token);
                return PullBehindReport.ToOutcome(pulled);
            },
            out var operation,
            out var admission);
        if (!started)
        {
            logger.LogInformation("The main checkouts were not pulled: {Refusal}. WorkspaceId={WorkspaceId}", admission.Refusal, request.WorkspaceId);
            return PullBehindResult.Nothing with
            {
                NotRunReason = operation is not null
                    ? $"{OperationLabel.Plain(operation.DisplayMessage)} is running there. Pull it when that has ended."
                    : admission.Refusal == AdmissionRefusal.Held
                        ? "a person put the work of AI agents there on hold."
                        : "GrayMoon could not start the pull there.",
            };
        }

        await operation!.WhenCompleted;
        return pulled ?? PullBehindResult.Nothing with { NotRunReason = operation.ToSnapshot().OutcomeMessage ?? "the pull ended without a result." };
    }

    private async Task<PullBehindResult> PullBehindAsync(PullBehindRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspaceSyncOperations>().PullBehindAsync(request, progress, cancellationToken);
    }

    /// <summary>The pull is seen where it runs and in the operation that waits for it.</summary>
    private sealed class Both(WorkspaceOperation operation, IProgress<OperationProgress>? caller) : IProgress<OperationProgress>
    {
        public void Report(OperationProgress value)
        {
            operation.ReportProgress(value);
            caller?.Report(value);
        }
    }
}
