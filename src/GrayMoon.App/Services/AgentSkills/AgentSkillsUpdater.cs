using System.Collections.Concurrent;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Worker;

using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.AgentSkills;

/// <summary>
/// Retires the legacy skill copies (<see cref="WorkspaceAgentSkillsService.MigrateAsync"/>) in every Workspace that
/// lets AI agents use GrayMoon. A pass runs when the Worker comes online and when GrayMoon Desktop reports a different
/// set of installed user-level folders (<see cref="AgentIntegrationStateStore.Changed"/>); never on a timer, a page
/// refresh, a sync or an agent's read. A Workspace whose stored copies (<c>McpEnabled</c>, <c>AgentSkillsEnabled</c>)
/// are off is not read at all. For the others it first reads <c>graymoon.json</c>, which refreshes both copies, so a
/// pulled <c>"agentSkills": false</c> or <c>"mcp": false</c> is respected; a Workspace whose file could not be read is
/// skipped. It never changes the switch. A Workspace is done once per process for each set of installed folders; one
/// that was busy or failed is tried again at the next trigger.
/// </summary>
public sealed class AgentSkillsUpdater(
    WorkerConnectionTracker tracker,
    AgentIntegrationStateStore integration,
    IServiceScopeFactory scopeFactory,
    ILogger<AgentSkillsUpdater> logger) : IHostedService
{
    private readonly ConcurrentDictionary<(int WorkspaceId, string Replaced), byte> _done = new();
    private int _running;
    private int _again;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        tracker.OnStateChanged(OnStateChanged);
        integration.Changed += OnIntegrationChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        tracker.RemoveStateChanged(OnStateChanged);
        integration.Changed -= OnIntegrationChanged;
        return Task.CompletedTask;
    }

    private void OnStateChanged(WorkerConnectionState state)
    {
        if (state == WorkerConnectionState.Online)
            StartPass();
    }

    private void OnIntegrationChanged(IReadOnlySet<string> replaced) => StartPass();

    /// <summary>Starts a pass, or asks the running one to run once more: a trigger during a pass is never lost.</summary>
    private void StartPass()
    {
        Volatile.Write(ref _again, 1);
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                while (Interlocked.Exchange(ref _again, 0) == 1)
                    await UpdateAllAsync(CancellationToken.None);
            }
            finally
            {
                Volatile.Write(ref _running, 0);
            }

            if (Volatile.Read(ref _again) == 1)
                StartPass();
        });
    }

    /// <summary>Runs the migration in every Workspace not yet done for the current set. Returns how many were done.</summary>
    internal async Task<int> UpdateAllAsync(CancellationToken cancellationToken)
    {
        var updated = 0;
        try
        {
            var replaced = await integration.GetReplacedTargetsAsync(cancellationToken);
            var key = string.Join(",", replaced.Order(StringComparer.Ordinal));
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            List<int> workspaceIds;
            await using (var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken))
                workspaceIds = await db.Workspaces.AsNoTracking().Where(w => w.McpEnabled && w.AgentSkillsEnabled).Select(w => w.WorkspaceId).ToListAsync(cancellationToken);

            var skills = services.GetRequiredService<WorkspaceAgentSkillsService>();
            var manifest = services.GetRequiredService<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>();
            var bridge = services.GetRequiredService<IWorkerBridge>();
            foreach (var workspaceId in workspaceIds.Where(id => !_done.ContainsKey((id, key))))
            {
                if (bridge.GetUnavailableReason() is { } unavailable)
                {
                    logger.LogInformation("GrayMoon skills of Workspace {WorkspaceId} were not updated: {Reason}", workspaceId, unavailable);
                    continue;
                }

                // The file decides: reading it refreshes both stored copies. Null is a failed read (or no file); try again later.
                if (await manifest.GetMcpSwitchAsync(workspaceId, cancellationToken) is not { } mcp)
                {
                    logger.LogInformation("GrayMoon skills of Workspace {WorkspaceId} were not updated: graymoon.json could not be read", workspaceId);
                    continue;
                }

                bool skillsOn;
                await using (var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken))
                    skillsOn = await db.Workspaces.AsNoTracking().Where(w => w.WorkspaceId == workspaceId).Select(w => w.AgentSkillsEnabled).SingleOrDefaultAsync(cancellationToken);
                // Off in the file: the copies are now off too, so the next pass does not read this Workspace either.
                if (!mcp || !skillsOn)
                    continue;

                var report = await skills.MigrateAsync(workspaceId, replaced, cancellationToken);
                if (report.Skipped is not null && report.Skipped != WorkspaceAgentSkillsService.NewerBundleMessage || report.Error is not null)
                {
                    logger.LogInformation("GrayMoon skills of Workspace {WorkspaceId} were not updated: {Reason}", workspaceId, report.Skipped ?? report.Error);
                    continue;
                }

                _done[(workspaceId, key)] = 0;
                foreach (var notice in report.Notices())
                    logger.LogInformation("GrayMoon skills of Workspace {WorkspaceId}: {Notice}", workspaceId, notice);
                updated++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Retiring the GrayMoon skills of the Workspace repositories failed; the next trigger tries again");
        }

        return updated;
    }
}
