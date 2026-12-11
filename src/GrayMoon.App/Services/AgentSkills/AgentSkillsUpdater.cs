using System.Collections.Concurrent;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Worker;

using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>
/// Brings GrayMoon's skills up to this release's bundle in every Workspace that lets AI agents use GrayMoon
/// (its stored <c>McpEnabled</c> copy of <c>"mcp": true</c>), once per App process when the Worker comes online: the
/// first access after an upgrade. It never reads <c>graymoon.json</c> and never changes the switch; a Workspace that is
/// off is not read at all. An unchanged bundle reads one manifest and writes nothing. A Workspace that was busy or
/// failed is tried again at the next Worker connection. Never on a page refresh, a sync or an agent's read.
/// </summary>
public sealed class AgentSkillsUpdater(
    WorkerConnectionTracker tracker,
    IServiceScopeFactory scopeFactory,
    ILogger<AgentSkillsUpdater> logger) : IHostedService
{
    private readonly ConcurrentDictionary<int, byte> _done = new();
    private int _running;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        tracker.OnStateChanged(OnStateChanged);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        tracker.RemoveStateChanged(OnStateChanged);
        return Task.CompletedTask;
    }

    private void OnStateChanged(WorkerConnectionState state)
    {
        if (state != WorkerConnectionState.Online || Interlocked.Exchange(ref _running, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await UpdateAllAsync(CancellationToken.None);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }
        });
    }

    /// <summary>Updates every Workspace not yet brought to this bundle by this process. Returns how many were updated.</summary>
    internal async Task<int> UpdateAllAsync(CancellationToken cancellationToken)
    {
        var updated = 0;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            List<int> workspaceIds;
            await using (var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken))
                workspaceIds = await db.Workspaces.AsNoTracking().Where(w => w.McpEnabled).Select(w => w.WorkspaceId).ToListAsync(cancellationToken);

            var skills = services.GetRequiredService<WorkspaceAgentSkillsService>();
            foreach (var workspaceId in workspaceIds.Where(id => !_done.ContainsKey(id)))
            {
                var report = await skills.InstallAsync(workspaceId, cancellationToken);
                if (report.Skipped is not null && report.Skipped != WorkspaceAgentSkillsService.NewerBundleMessage || report.Error is not null)
                {
                    logger.LogInformation("GrayMoon skills of Workspace {WorkspaceId} were not updated: {Reason}", workspaceId, report.Skipped ?? report.Error);
                    continue;
                }

                _done[workspaceId] = 0;
                foreach (var notice in report.Notices())
                    logger.LogInformation("GrayMoon skills of Workspace {WorkspaceId}: {Notice}", workspaceId, notice);
                updated++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Updating the GrayMoon skills failed; the next Worker connection tries again");
        }

        return updated;
    }
}
