using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using GrayMoon.Abstractions.Notifications;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Orchestration;
using GrayMoon.App.Services.Worker;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Activity;

/// <summary>Where the rest of the App touches the histories: the writers that store what Git did, and the code that deletes a context or a repository.</summary>
[Trait("Category", "Slow")]
public sealed class BranchHistoryIntegrationTests
{
    private sealed class RecordingSignal : IBranchHistoryRefreshSignal
    {
        public List<int> Raised { get; } = [];

        public void RefsMayHaveMoved(params IEnumerable<int> workspaceRepositoryIds) => Raised.AddRange(workspaceRepositoryIds);

        public int[] Take()
        {
            var raised = Raised.ToArray();
            Raised.Clear();
            return raised;
        }
    }

    [Fact]
    public async Task Every_write_after_which_a_branch_can_be_elsewhere_raises_the_signal_and_no_other_does()
    {
        var signal = new RecordingSignal();
        await using var ctx = await SyncStateTestContext.CreateAsync(configureServices: s => s.AddSingleton<IBranchHistoryRefreshSignal>(signal));
        var context = await ctx.GetSpecialContextIdAsync();
        var link = ctx.WorkspaceRepositoryId;
        await using var scope = ctx.CreateScope();
        var state = scope.ServiceProvider.GetRequiredService<WorkspaceRepositoryStateWriter>();
        var branches = scope.ServiceProvider.GetRequiredService<RepositoryBranchWriter>();

        Task ApplyAsync(RepositoryStateSnapshot snapshot) => state.ApplyAsync(context, ctx.WorkspaceId, ctx.RepositoryId, snapshot);

        // Only the version was read: no Git command that moves a branch reports just that.
        await ApplyAsync(new RepositoryStateSnapshot { GitVersion = "1.2.3", GitVersionProbed = true });
        Assert.Empty(signal.Take());

        foreach (var snapshot in new[]
        {
            new RepositoryStateSnapshot { BranchName = "feature/x", HeadCommit = Rig.Sha("a"), IdentityProbed = true },
            // The same again: a fetch that only moved the parent changes nothing that is stored here.
            new RepositoryStateSnapshot { BranchName = "feature/x", HeadCommit = Rig.Sha("a"), IdentityProbed = true },
            new RepositoryStateSnapshot { OutgoingCommits = 0, IncomingCommits = 0, CommitCountsProbed = true },
            new RepositoryStateSnapshot { HasUpstream = true, UpstreamProbed = true },
            new RepositoryStateSnapshot { LocalBranches = ["feature/x"], RemoteBranches = ["main"], BranchesProbed = true },
        })
        {
            await ApplyAsync(snapshot);
            Assert.Contains(link, signal.Take());
        }

        await state.ApplyBatchAsync(context, ctx.WorkspaceId, [(ctx.RepositoryId, new RepositoryStateSnapshot { BranchName = "feature/x", IdentityProbed = true })]);
        Assert.Contains(link, signal.Take());
        await state.RecordBranchBaselineAsync(context, link, "feature/x", "main", Rig.Sha("base"), null, DateTime.UtcNow);
        Assert.Equal([link], signal.Take());
        await state.DeleteBranchBaselineAsync(context, link, "feature/x");
        Assert.Equal([link], signal.Take());

        // Refresh branches fetches and stores the lists without the state writer.
        await branches.PersistAsync(link, ["feature/x"], ["main"], "main", null);
        Assert.Equal([link], signal.Take());
        await branches.PersistAsync(link, ["feature/x"], ["main"], "main", null);
        Assert.Equal([link], signal.Take());
        await branches.AddRemoteBranchAsync(link, "feature/x");
        Assert.Equal([link], signal.Take());
        // Pushed again: the row is there already, the branch on the remote moved.
        await branches.AddRemoteBranchAsync(link, "feature/x");
        Assert.Equal([link], signal.Take());
        await branches.AddLocalBranchesAsync([(link, "next")]);
        Assert.Equal([link], signal.Take());
        await branches.RemoveBranchAsync(link, "next", isRemote: false);
        Assert.Equal([link], signal.Take());
        await branches.PruneRemoteBranchesAsync(link, ["main"]);
        Assert.Equal([link], signal.Take());
    }

    public enum UpdateEnd { Conflict, FailedMerge, NoAnswer, Exception, Canceled, MergedWithoutCounts }

    [Theory]
    [InlineData(UpdateEnd.Conflict)]
    [InlineData(UpdateEnd.FailedMerge)]
    [InlineData(UpdateEnd.NoAnswer)]
    [InlineData(UpdateEnd.Exception)]
    [InlineData(UpdateEnd.Canceled)]
    [InlineData(UpdateEnd.MergedWithoutCounts)]
    public async Task An_update_from_default_raises_the_signal_however_it_ends_because_the_Worker_fetched_first(UpdateEnd end)
    {
        var signal = new RecordingSignal();
        await using var ctx = await SyncStateTestContext.CreateAsync(configureServices: s => s.AddSingleton<IBranchHistoryRefreshSignal>(signal));
        var context = await ctx.GetSpecialContextIdAsync();
        using var user = new CancellationTokenSource();
        ctx.WorkerBridge.RespondAsync("UpdateBranchFromDefault", (_, cancellationToken) =>
        {
            Assert.Empty(signal.Raised);
            switch (end)
            {
                case UpdateEnd.Conflict:
                    return Answer(new { success = false, hasConflicts = true, conflictFiles = new[] { "a.cs" } });
                case UpdateEnd.FailedMerge:
                    return Answer(new { success = false, errorMessage = "Merge failed" });
                case UpdateEnd.NoAnswer:
                    return Task.FromResult(new WorkerCommandResponse(false, null, "The Worker did not answer."));
                case UpdateEnd.Exception:
                    throw new InvalidOperationException("The connection was lost.");
                case UpdateEnd.Canceled:
                    user.Cancel();
                    return Task.FromCanceled<WorkerCommandResponse>(cancellationToken);
                default:
                    return Answer(new { success = true });
            }

            static Task<WorkerCommandResponse> Answer(object data) => Task.FromResult(new WorkerCommandResponse(true, JsonSerializer.SerializeToElement(data), null));
        });
        await using var scope = ctx.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<WorkspaceBranchUpdateHandler>();

        Task<UpdateBranchFromDefaultResult> UpdateAsync() => handler.UpdateBranchFromDefaultAsync(ctx.WorkspaceId, context, ctx.RepositoryId, user.Token);
        if (end == UpdateEnd.Canceled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(UpdateAsync);
        }
        else
        {
            var result = await UpdateAsync();
            Assert.Equal((end == UpdateEnd.MergedWithoutCounts, end == UpdateEnd.Conflict), (result.Success, result.HasConflicts));
        }

        Assert.Equal([ctx.WorkspaceRepositoryId], signal.Raised.Distinct());
    }

    [Fact]
    public async Task An_update_from_default_that_was_never_sent_does_not_raise_the_signal()
    {
        var signal = new RecordingSignal();
        await using var ctx = await SyncStateTestContext.CreateAsync(configureServices: s => s.AddSingleton<IBranchHistoryRefreshSignal>(signal));
        ctx.WorkerBridge.IsWorkerConnected = false;
        await using var scope = ctx.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<WorkspaceBranchUpdateHandler>()
            .UpdateBranchFromDefaultAsync(ctx.WorkspaceId, await ctx.GetSpecialContextIdAsync(), ctx.RepositoryId, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(signal.Raised);
    }

    [Fact]
    public async Task The_App_gives_the_signal_to_everyone_who_raises_it()
    {
        // It is an optional argument of theirs, for tests that do not need it. Without it nothing would fail.
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddGrayMoonServices(builder.Configuration, "Data Source=unused.db");
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();

        foreach (var writer in new[] { typeof(WorkspaceRepositoryStateWriter), typeof(RepositoryBranchWriter), typeof(WorkspaceBranchUpdateHandler) })
        {
            var field = Assert.Single(writer.GetFields(BindingFlags.Instance | BindingFlags.NonPublic), f => f.FieldType == typeof(IBranchHistoryRefreshSignal));
            Assert.Same(app.Services.GetRequiredService<BranchHistoryHydrator>(), field.GetValue(scope.ServiceProvider.GetRequiredService(writer)));
        }
    }

    /// <summary>Every connection of the App gets it, so nothing here can be the work of a cascade.</summary>
    private sealed class NoForeignKeys : DbConnectionInterceptor
    {
        public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA foreign_keys = OFF;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task The_App_resolves_the_code_symbol_client_in_a_scope()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddGrayMoonServices(builder.Configuration, "Data Source=unused.db");
        await using var app = builder.Build();
        await using var tabA = app.Services.CreateAsyncScope();
        await using var tabB = app.Services.CreateAsyncScope();

        var client = tabA.ServiceProvider.GetRequiredService<ICodeSymbolWorkerClient>();
        Assert.IsType<CodeSymbolWorkerClient>(client);
        Assert.NotSame(client, tabB.ServiceProvider.GetRequiredService<ICodeSymbolWorkerClient>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_a_Feature_or_a_repository_deletes_its_histories_and_no_others(bool removeFeature)
    {
        await using var rig = await Rig.CreateAsync(start: false, o => o.AddInterceptors(new NoForeignKeys()));
        var removed = await rig.AddFeatureAsync("feat-remove");
        var kept = await rig.AddFeatureAsync("feat-keep");
        int otherLink;
        await using (var db = await rig.OpenDbAsync())
        {
            var connectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync();
            var other = new WorkspaceRepositoryLink { WorkspaceId = rig.Ctx.WorkspaceId, Repository = new Repository { ConnectorId = connectorId, RepositoryName = "other", OrgName = "acme", CloneUrl = "https://example/other.git" } };
            db.WorkspaceRepositories.Add(other);
            await db.SaveChangesAsync();
            otherLink = other.WorkspaceRepositoryId;
            foreach (var context in new[] { removed, kept })
            {
                foreach (var link in new[] { rig.Ctx.WorkspaceRepositoryId, otherLink })
                {
                    db.WorkspaceGitContextCommits.Add(new WorkspaceGitContextCommit
                    {
                        Sha = Rig.Sha("a"),
                        Subject = $"{context.Value}/{link}",
                        History = new WorkspaceGitContextBranchHistory { WorkspaceFeatureContextId = context.Value, WorkspaceRepositoryId = link },
                        Files = [new WorkspaceGitContextCommitFile { Path = $"{context.Value}/{link}" }],
                    });
                }
            }

            await db.SaveChangesAsync();
        }

        await using (var scope = rig.Ctx.CreateScope())
        {
            if (removeFeature)
            {
                rig.Ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { exists = true, hasUpstream = true, branch = "feat-remove", featureBranchHasUpstream = true });
                rig.Ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
                rig.Ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
                var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RemoveFeatureAsync(
                    removed, new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });
                Assert.True(result.Success, result.Error);
            }
            else
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await WorkspaceRepositoryLinkCleanup.DeleteDependentsAsync(db, [rig.Ctx.WorkspaceRepositoryId], [rig.Ctx.RepositoryId], rig.Ctx.WorkspaceId);
            }
        }

        string[] expected = removeFeature
            ? [$"{kept.Value}/{rig.Ctx.WorkspaceRepositoryId}", $"{kept.Value}/{otherLink}"]
            : [$"{removed.Value}/{otherLink}", $"{kept.Value}/{otherLink}"];
        await using var read = await rig.OpenDbAsync();
        Assert.Equal(expected.Order(), (await read.WorkspaceGitContextCommitFiles.Select(f => f.Path).ToListAsync()).Order());
        Assert.Equal(expected.Order(), (await read.WorkspaceGitContextCommits.Select(c => c.Subject).ToListAsync()).Order());
        Assert.Equal(expected.Order(), (await read.WorkspaceGitContextBranchHistories.Select(h => new { h.WorkspaceFeatureContextId, h.WorkspaceRepositoryId }).ToListAsync()).Select(h => $"{h.WorkspaceFeatureContextId}/{h.WorkspaceRepositoryId}").Order());
    }
}
