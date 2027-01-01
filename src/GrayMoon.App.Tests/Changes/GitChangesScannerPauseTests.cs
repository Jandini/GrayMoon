using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Abstractions.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.Changes;

/// <summary>
/// The scanner answers what became of a scan, and a pause that begins while it runs keeps back every command that was
/// not sent yet. <see cref="GitChangesPausedContextScanTests"/> holds the contexts that are paused from the start.
/// </summary>
public sealed class GitChangesScannerPauseTests
{
    [Fact]
    public async Task A_pause_that_begins_during_a_scan_keeps_back_the_repositories_that_were_not_asked_yet()
    {
        await using var ctx = await CreateWithRepositoriesAsync(5);
        var contextId = await ctx.GetSpecialContextIdAsync();
        var pause = ctx.Resolve<IWorkspaceGitChangesMonitoringPause>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ctx.WorkerBridge.RespondAsync("GetGitChangeStatus", async (_, _) =>
        {
            await release.Task;
            return Status();
        });
        var logger = new CapturingLogger<GitChangesWorkspaceScanner>();
        var progress = 0;

        var scan = CreateScanner(ctx, logger, maxParallel: 2)
            .ScanWorkspaceAsync(ctx.WorkspaceId, contextId, CancellationToken.None, _ => Interlocked.Increment(ref progress));
        await Wait.UntilAsync(() => StatusCommands(ctx) == 2);
        using var lease = pause.Pause(ctx.WorkspaceId, contextId.Value);
        release.SetResult();
        var outcome = await scan;

        Assert.Equal(2, StatusCommands(ctx));
        Assert.Equal(GitChangesScanOutcome.Paused, outcome);
        // The two that were asked finish; the others are no failures.
        Assert.Equal(2, progress);
        var line = Assert.Single(logger.Entries, e => e.Message.Contains("paused", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_scan_of_a_paused_context_answers_paused_and_writes_one_line()
    {
        await using var ctx = await CreateWithRepositoriesAsync(3);
        var contextId = await ctx.GetSpecialContextIdAsync();
        ctx.WorkerBridge.Respond("GetGitChangeStatus", _ => Status());
        var logger = new CapturingLogger<GitChangesWorkspaceScanner>();
        var scanner = CreateScanner(ctx, logger);

        using (ctx.Resolve<IWorkspaceGitChangesMonitoringPause>().Pause(ctx.WorkspaceId, contextId.Value))
            Assert.Equal(GitChangesScanOutcome.Paused, await scanner.ScanWorkspaceAsync(ctx.WorkspaceId, contextId, CancellationToken.None));

        Assert.Equal(LogLevel.Information, Assert.Single(logger.Entries).Level);
        Assert.Equal(0, StatusCommands(ctx));

        Assert.Equal(GitChangesScanOutcome.Scanned, await scanner.ScanWorkspaceAsync(ctx.WorkspaceId, contextId, CancellationToken.None));
        Assert.Equal(3, StatusCommands(ctx));
    }

    [Fact]
    public async Task A_scan_without_a_connected_worker_answers_unavailable()
    {
        await using var ctx = await CreateWithRepositoriesAsync(1);
        var contextId = await ctx.GetSpecialContextIdAsync();
        ctx.WorkerBridge.IsWorkerConnected = false;

        Assert.Equal(
            GitChangesScanOutcome.WorkerUnavailable,
            await CreateScanner(ctx, new CapturingLogger<GitChangesWorkspaceScanner>())
                .ScanWorkspaceAsync(ctx.WorkspaceId, contextId, CancellationToken.None));
    }

    private static GitChangesWorkspaceScanner CreateScanner(
        SyncStateTestContext ctx, ILogger<GitChangesWorkspaceScanner> logger, int maxParallel = 8) =>
        new(
            ctx.Resolve<IServiceScopeFactory>(),
            ctx.Resolve<IWorkspaceGitChangesMonitoringPause>(),
            ctx.Resolve<WorkspaceGitChangesListening>(),
            Options.Create(new GitChangesOptions { MaxParallelRepositoryOperations = maxParallel }),
            logger);

    private static int StatusCommands(SyncStateTestContext ctx) => WorkerCommandCounts.Of(ctx.WorkerBridge).Count("GetGitChangeStatus");

    private static WorkerCommandResponse Status() => new(true, new
    {
        success = true,
        snapshot = new GitChangeSnapshot { Version = 1, BranchName = "main", Changes = [], ScannedAt = DateTimeOffset.UnixEpoch },
    }, null);

    private static async Task<SyncStateTestContext> CreateWithRepositoriesAsync(int count)
    {
        var ctx = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            services.AddScoped<IGitChangesWorkerClient, GitChangesWorkerClient>();
            services.AddSingleton<WorkspaceGitChangesWriteQueue>();
        });
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connectorId = db.Connectors.Select(c => c.ConnectorId).First();
        for (var i = 1; i < count; i++)
        {
            var repository = new Repository
            {
                ConnectorId = connectorId,
                RepositoryName = $"more-{i}",
                OrgName = "acme",
                Visibility = "Public",
                CloneUrl = $"https://github.com/acme/more-{i}.git",
            };
            db.Repositories.Add(repository);
            await db.SaveChangesAsync();
            db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { WorkspaceId = ctx.WorkspaceId, RepositoryId = repository.RepositoryId });
            await db.SaveChangesAsync();
        }

        return ctx;
    }
}
