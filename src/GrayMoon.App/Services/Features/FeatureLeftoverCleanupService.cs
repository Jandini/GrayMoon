using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// Removes what a creation of chosen repositories left when it could not take itself back (a file in use, an App that stopped):
/// the Features in <see cref="WorkspaceFeatureLifecycleState.CreatingScoped"/> of a Workspace in which nothing structural runs.
/// It looks after the reconciler's pass when the Worker comes online, and at the end of each structural operation. Only a
/// leftover without work goes; each outcome is in the log. Silent: it shows no overlay, no toast and no question.
/// </summary>
public sealed class FeatureLeftoverCleanupService(
    IServiceScopeFactory scopeFactory,
    IWorkspaceFeatureReconciler reconciler,
    WorkspaceOperationRunner runner,
    ILogger<FeatureLeftoverCleanupService> logger) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();

    /// <summary>The passes that were asked for so far, one after the other.</summary>
    internal Task Passes { get; private set; } = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        reconciler.PassEnded += OnReconciled;
        runner.OperationChanged += OnOperationChanged;
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        reconciler.PassEnded -= OnReconciled;
        runner.OperationChanged -= OnOperationChanged;
        await _stopping.CancelAsync();
        Task passes;
        lock (_gate)
            passes = Passes;
        await passes.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private void OnReconciled() => RequestPass(workspaceId: null);

    private void OnOperationChanged(WorkspaceOperation operation)
    {
        // Its own operation says nothing new: a leftover that has to stay would be looked at without end.
        if (operation.IsStructural
            && operation.ExecutionState.IsFinished()
            && operation.OperationKind != WorkspaceFeatureOperations.RemoveLeftoverOperationKind)
        {
            RequestPass(operation.WorkspaceId);
        }
    }

    private void RequestPass(int? workspaceId)
    {
        lock (_gate)
        {
            if (_stopping.IsCancellationRequested)
                return;
            var before = Passes;
            Passes = Task.Run(async () =>
            {
                await before;
                await RunPassAsync(workspaceId);
            });
        }
    }

    private async Task RunPassAsync(int? workspaceId)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
            List<(int WorkspaceId, int ContextId)> leftovers;
            await using (var db = await dbFactory.CreateDbContextAsync(_stopping.Token))
            {
                leftovers = [.. (await db.WorkspaceFeatureContexts.AsNoTracking()
                    .Where(c => c.WorkspaceFeature!.LifecycleState == WorkspaceFeatureLifecycleState.CreatingScoped
                        && (workspaceId == null || c.WorkspaceId == workspaceId))
                    .Select(c => new { c.WorkspaceId, c.WorkspaceFeatureContextId })
                    .ToListAsync(_stopping.Token)).Select(c => (c.WorkspaceId, c.WorkspaceFeatureContextId))];
            }

            foreach (var leftover in leftovers)
                await RemoveAsync(scope.ServiceProvider, leftover.WorkspaceId, leftover.ContextId);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // The App stops. What is left keeps its state and is found at the next start.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Looking for what failed creations of Features left has failed. WorkspaceId={WorkspaceId}", workspaceId);
        }
    }

    private async Task RemoveAsync(IServiceProvider services, int workspaceId, int contextId)
    {
        try
        {
            var operations = (WorkspaceFeatureOperations)services.GetRequiredService<IWorkspaceFeatureOperations>();
            await operations.RemoveLeftoverAsync(workspaceId, new WorkspaceFeatureContextId(contextId), _stopping.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_stopping.IsCancellationRequested)
        {
            // The next leftover does not depend on this one.
            logger.LogError(
                ex, "What a failed creation of a Feature left could not be removed. WorkspaceId={WorkspaceId} ContextId={ContextId}", workspaceId, contextId);
        }
    }
}
