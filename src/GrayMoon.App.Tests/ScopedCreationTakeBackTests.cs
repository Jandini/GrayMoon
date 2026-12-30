using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Jobs;
using GrayMoon.Application.Features;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests;

/// <summary>A creation of chosen repositories that does not finish takes itself back, and what it cannot take back blocks nothing.</summary>
public sealed class ScopedCreationTakeBackTests
{
    private const string Root = "graymoon-api";
    private const string Source = "graymoon-ui";
    private const string StorageRoot = @"C:\Users\test\.graymoon\test-ws\features";
    private const string Base = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Later = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    public enum Stop { RootFails, Exception, Abort }

    [Theory]
    [InlineData(Stop.RootFails)]
    [InlineData(Stop.Exception)]
    [InlineData(Stop.Abort)]
    public async Task A_creation_that_stops_leaves_no_Feature_no_row_and_no_branch(Stop stop)
    {
        await using var fx = await Fixture.StartAsync();
        using var abort = new CancellationTokenSource();
        fx.OnCreate = path =>
        {
            if (stop == Stop.RootFails)
                return "The disk is full.";
            if (!path.EndsWith(Source, StringComparison.Ordinal))
                return null;
            if (stop == Stop.Exception)
                throw new IOException("The connection was lost.");
            abort.Cancel();
            throw new OperationCanceledException(abort.Token);
        };

        var result = await fx.CreateAsync("scoped", abort.Token);

        Assert.Equal(
            (false, CreateFeatureResult.FeatureNotCreatedCondition, (WorkspaceFeatureContextId?)null, (int?)null),
            (result.Success, result.Condition, result.ContextId, result.WorkspaceFeatureId));
        Assert.Contains("under a different name", result.Error, StringComparison.Ordinal);
        Assert.Contains(
            stop switch { Stop.RootFails => "The disk is full.", Stop.Exception => "The connection was lost.", _ => "cancelled" },
            result.Error, StringComparison.Ordinal);
        await using var db = await fx.DbAsync();
        Assert.Empty(await db.WorkspaceFeatures.ToListAsync());
        Assert.Empty(await db.WorkspaceFeatureRepositories.ToListAsync());
        Assert.False(await db.WorkspaceFeatureContexts.AnyAsync(c => c.Kind == WorkspaceFeatureContextKind.Feature));
        Assert.Empty(fx.Branches);
        Assert.Empty(fx.Worktrees);
        Assert.All(fx.Sent(WorkerHubMethods.RemoveGitWorktree), a => Assert.False(a.GetProperty("force").GetBoolean()));
        Assert.All(fx.Sent("DeleteBranch"), a => Assert.False(a.GetProperty("force").GetBoolean()));
    }

    [Fact]
    public async Task A_take_back_that_cannot_finish_blocks_no_creation_under_another_name()
    {
        await using var fx = await Fixture.StartAsync();
        fx.OnCreate = path => path.EndsWith(Source, StringComparison.Ordinal) ? throw new IOException("The connection was lost.") : null;
        fx.OnRemove = _ => "A file is in use.";

        var failed = await fx.CreateAsync("scoped");

        Assert.Equal((CreateFeatureResult.FeatureNotCreatedCondition, (WorkspaceFeatureContextId?)null), (failed.Condition, failed.ContextId));
        var leftover = (await fx.FeatureAsync("scoped"))!;
        Assert.Equal(WorkspaceFeatureLifecycleState.CreatingScoped, leftover.LifecycleState);
        Assert.Contains("The connection was lost.", leftover.LastError, StringComparison.Ordinal);
        Assert.Contains("A file is in use.", leftover.LastError, StringComparison.Ordinal);

        fx.OnCreate = _ => null;
        var other = await fx.CreateAsync("scoped-2");

        Assert.True(other.Success, other.Error);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync("scoped-2"))!.LifecycleState);
        Assert.Equal(WorkspaceFeatureLifecycleState.CreatingScoped, (await fx.FeatureAsync("scoped"))!.LifecycleState);
    }

    /// <summary>The lifecycle Ready is the last step: what comes after it does not take a Feature away that is there.</summary>
    [Fact]
    public async Task An_abort_after_the_Feature_is_ready_keeps_it()
    {
        await using var fx = await Fixture.StartAsync();
        using var abort = new CancellationTokenSource();
        fx.Ctx.WorkerBridge.Respond(WorkerHubMethods.HoldWorktreeHookSyncs, args =>
        {
            if (!JsonSerializer.SerializeToElement(args).GetProperty("hold").GetBoolean())
                abort.Cancel();
            return new WorkerCommandResponse(true, new { }, null);
        });

        var result = await fx.CreateAsync("scoped", abort.Token);

        Assert.True(abort.IsCancellationRequested);
        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.ContextId);
        Assert.Contains("cancelled", result.Warning, StringComparison.Ordinal);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync("scoped"))!.LifecycleState);
        Assert.Equal(2, fx.Worktrees.Count);
    }

    [Fact]
    public async Task A_failure_after_the_Feature_is_ready_is_a_warning_and_a_whole_creation_has_none()
    {
        await using var fx = await Fixture.StartAsync();
        var plain = await fx.CreateAsync("whole");
        Assert.Equal((true, (string?)null), (plain.Success, plain.Warning));
        await using (var db = await fx.DbAsync())
        {
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER NoSelection BEFORE UPDATE ON WorkspaceSelectedFeatureContexts BEGIN SELECT RAISE(ABORT, 'The selection was not stored.'); END");
        }

        var result = await fx.CreateAsync("scoped");

        Assert.True(result.Success, result.Error);
        Assert.NotNull(result.ContextId);
        Assert.Contains("The selection was not stored.", result.Warning, StringComparison.Ordinal);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync("scoped"))!.LifecycleState);
    }

    /// <summary>Both are for the person: which step did not finish, and why there is no index.</summary>
    [Fact]
    public async Task A_failure_after_the_index_step_keeps_the_warning_of_the_index()
    {
        await using var fx = await Fixture.StartAsync(services =>
        {
            services.AddScoped<FeatureCodeGraphService>();
            services.AddScoped<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>(_ => new RecordingManifestService { CodeGraphConfigResult = new("Not read.", "bad json") });
        });
        var progress = new SynchronousProgress(report =>
        {
            if (report.Message == "Feature 'scoped' is ready.")
                throw new IOException("The page is gone.");
        });

        var result = await fx.CreateAsync("scoped", createCodeGraphIndex: true, progress: progress);

        Assert.True(result.Success, result.Error);
        Assert.Contains("did not finish: The page is gone. The CodeGraph index was not started: graymoon.json of this Feature could not be read (bad json).", result.Warning, StringComparison.Ordinal);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await fx.FeatureAsync("scoped"))!.LifecycleState);
    }

    private sealed class SynchronousProgress(Action<GrayMoon.Application.OperationProgress> report) : IProgress<GrayMoon.Application.OperationProgress>
    {
        public void Report(GrayMoon.Application.OperationProgress value) => report(value);
    }

    /// <summary>The removal that a person asked for is the one that decides about it, also while it still waits.</summary>
    [Fact]
    public async Task A_leftover_with_a_pending_removal_is_not_looked_at()
    {
        await using var fx = await Fixture.StartAsync();
        var paths = await fx.LeaveAsync("cut-off");
        fx.Put(paths.Source, fx.Worktrees[paths.Source] with { IsDirty = true });
        await using var cleanup = await fx.StartCleanupAsync();
        var overlays = fx.RecordCleanups();
        Assert.True(fx.Ctx.Resolve<IWorkspaceOperationLock>().TryBeginClosing(await fx.ContextIdAsync("cut-off"), fx.Ctx.WorkspaceId, out var closing));
        using (closing)
        {
            await fx.RunStructuralAsync();
            await cleanup.SettledAsync();

            Assert.Empty(overlays);
            Assert.Empty(fx.Sent(WorkerHubMethods.InspectWorktree));
            Assert.Null((await fx.FeatureAsync("cut-off"))!.LastError);
        }

        await fx.RunStructuralAsync();
        await cleanup.SettledAsync();
        Assert.Contains("uncommitted changes", (await fx.FeatureAsync("cut-off"))!.LastError, StringComparison.Ordinal);
    }

    /// <summary>The reads can take long in a large Feature, and nobody waits for them.</summary>
    [Fact]
    public async Task The_Workspace_is_not_locked_while_a_leftover_is_read()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.LeaveAsync("cut-off");
        var busy = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        fx.OnInspect = _ => busy.Enqueue(fx.Ctx.Resolve<IWorkspaceOperationLock>().IsWorkspaceStructurallyBusy(fx.Ctx.WorkspaceId));

        await fx.CleanUpAsync();

        await fx.AssertNothingLeftAsync();
        Assert.False(busy.First());
        Assert.True(busy.Last(), "what is deleted is checked again under the lock");
    }

    /// <summary>A change that is made after the read and before the lock.</summary>
    [Fact]
    public async Task Work_that_appears_between_the_read_and_the_lock_is_kept()
    {
        await using var fx = await Fixture.StartAsync();
        var paths = await fx.LeaveAsync("cut-off");
        await using var cleanup = await fx.StartCleanupAsync();
        fx.OnInspect = _ =>
        {
            if (fx.Ctx.Resolve<IWorkspaceOperationLock>().IsWorkspaceStructurallyBusy(fx.Ctx.WorkspaceId))
                fx.Put(paths.Source, new Fixture.Worktree(Source, "cut-off", Base, IsDirty: true));
        };

        await fx.RunStructuralAsync();
        await cleanup.SettledAsync();

        Assert.Equal(2, fx.Worktrees.Count);
        Assert.Empty(fx.Sent(WorkerHubMethods.RemoveGitWorktree));
        Assert.Contains("uncommitted changes", (await fx.FeatureAsync("cut-off"))!.LastError, StringComparison.Ordinal);
    }

    /// <summary>A repository on a tag has no Feature branch whose commit could protect it.</summary>
    [Fact]
    public async Task A_detached_worktree_that_moves_after_the_check_is_kept()
    {
        await using var fx = await Fixture.StartAsync();
        var paths = await fx.LeaveAsync("cut-off", pinnedTag: "1.0.0");
        fx.OnRemove = path =>
        {
            if (path == paths.Source)
                fx.Put(path, fx.Worktrees[path] with { Head = Later });
            return null;
        };

        await fx.CleanUpAsync();

        Assert.Equal(Later, fx.Worktrees[paths.Source].Head);
        Assert.Equal(WorkspaceFeatureLifecycleState.CreatingScoped, (await fx.FeatureAsync("cut-off"))!.LifecycleState);
    }

    [Fact]
    public async Task A_later_pass_keeps_why_the_creation_failed()
    {
        await using var fx = await Fixture.StartAsync();
        await using var cleanup = await fx.StartCleanupAsync();
        fx.OnCreate = path => path.EndsWith(Source, StringComparison.Ordinal) ? throw new IOException("The connection was lost.") : null;
        fx.OnRemove = _ => "A file is in use.";
        await fx.CreateAsync("scoped");
        await cleanup.SettledAsync();
        var overlays = fx.RecordCleanups();

        fx.OnRemove = _ => "The drive is gone.";
        await fx.RunStructuralAsync();
        await cleanup.SettledAsync();

        // The end of its own operation starts no other one.
        Assert.Single(overlays);
        var error = (await fx.FeatureAsync("scoped"))!.LastError!;
        Assert.StartsWith("The connection was lost. ", error, StringComparison.Ordinal);
        Assert.Contains("The drive is gone.", error, StringComparison.Ordinal);
        Assert.DoesNotContain("A file is in use.", error, StringComparison.Ordinal);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(error, "was not created"));
    }

    /// <summary>The Worker comes online (the end of the reconciler's pass) after the App stopped in the middle of a creation.</summary>
    [Fact]
    public async Task A_leftover_is_removed_when_the_Worker_comes_online()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.LeaveAsync("cut-off");
        await using var cleanup = await fx.StartCleanupAsync();
        var overlays = fx.RecordCleanups();

        await fx.Ctx.Resolve<IWorkspaceFeatureReconciler>().ReconcileAsync();
        await cleanup.SettledAsync();

        await fx.AssertNothingLeftAsync();
        // No page shows it: it has no page's key.
        Assert.Equal([""], overlays);
        Assert.False(WorkspaceJobKeys.IsRepositoriesOverlay("", fx.Ctx.WorkspaceId));
        Assert.All(fx.Sent(WorkerHubMethods.RemoveGitWorktree), a => Assert.False(a.GetProperty("force").GetBoolean()));
    }

    [Fact]
    public async Task What_a_take_back_could_not_remove_goes_at_the_end_of_the_next_structural_operation()
    {
        await using var fx = await Fixture.StartAsync();
        await using var cleanup = await fx.StartCleanupAsync();
        fx.OnCreate = path => path.EndsWith(Source, StringComparison.Ordinal) ? throw new IOException("The connection was lost.") : null;
        fx.OnRemove = _ => "A file is in use.";
        await fx.CreateAsync("scoped");
        await cleanup.SettledAsync();
        Assert.Equal(WorkspaceFeatureLifecycleState.CreatingScoped, (await fx.FeatureAsync("scoped"))!.LifecycleState);

        fx.OnRemove = _ => null;
        await fx.RunStructuralAsync();
        await cleanup.SettledAsync();

        await fx.AssertNothingLeftAsync();
    }

    /// <summary>The worktree went in an earlier try, and the branch did not.</summary>
    [Fact]
    public async Task A_branch_whose_worktree_is_already_gone_is_removed_too()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.LeaveAsync("cut-off");
        fx.Worktrees.Clear();

        await fx.CleanUpAsync();

        await fx.AssertNothingLeftAsync();
    }

    public enum Work { Change, Commit, CommitWithoutAWorktree, Unfinished, Unreadable }

    [Theory]
    [InlineData(Work.Change, "uncommitted changes")]
    [InlineData(Work.Commit, "commits")]
    [InlineData(Work.CommitWithoutAWorktree, "commits")]
    [InlineData(Work.Unfinished, "not finished")]
    [InlineData(Work.Unreadable, "Could not check")]
    public async Task A_leftover_that_holds_work_or_cannot_be_read_is_kept_whole_and_says_why(Work work, string reason)
    {
        await using var fx = await Fixture.StartAsync();
        var paths = await fx.LeaveAsync("cut-off");
        var source = fx.Worktrees[paths.Source];
        switch (work)
        {
            case Work.Change:
                fx.Put(paths.Source, source with { IsDirty = true });
                break;
            case Work.Commit:
                fx.Put(paths.Source, source with { Head = Later });
                break;
            case Work.CommitWithoutAWorktree:
                fx.Put(paths.Source, source with { Head = Later });
                fx.Worktrees.Remove(paths.Source);
                break;
            case Work.Unfinished:
                fx.Put(paths.Source, source with { IsFinished = false, IsDirty = true });
                break;
            case Work.Unreadable:
                fx.IsStatusUnreadable = true;
                break;
        }

        var worktrees = fx.Worktrees.ToList();
        var branches = fx.Branches.ToList();
        await using var cleanup = await fx.StartCleanupAsync();
        var overlays = fx.RecordCleanups();
        await fx.RunStructuralAsync();
        await cleanup.SettledAsync();

        // Nothing will be removed, so the Workspace is never locked for it.
        Assert.Empty(overlays);
        Assert.Equal(worktrees, fx.Worktrees);
        Assert.Equal(branches, fx.Branches);
        Assert.Empty(fx.Sent(WorkerHubMethods.RemoveGitWorktree));
        Assert.Empty(fx.Sent("DeleteBranch"));
        Assert.Empty(fx.Sent(WorkerHubMethods.CleanupFeatureFolder));
        var kept = (await fx.FeatureAsync("cut-off"))!;
        Assert.Equal(WorkspaceFeatureLifecycleState.CreatingScoped, kept.LifecycleState);
        Assert.Contains(reason, kept.LastError, StringComparison.Ordinal);
        await using var db = await fx.DbAsync();
        Assert.Equal(2, await db.WorkspaceFeatureRepositories.CountAsync());
    }

    /// <summary>A commit that is made between the check and the deletion of the branch.</summary>
    [Fact]
    public async Task A_branch_that_moves_after_the_check_stays_and_keeps_the_record()
    {
        await using var fx = await Fixture.StartAsync();
        var paths = await fx.LeaveAsync("cut-off");
        fx.OnRemove = path =>
        {
            if (path == paths.Source)
                fx.Branches[(Source, "cut-off")] = Later;
            return null;
        };

        await fx.CleanUpAsync();

        Assert.Equal(Later, fx.Branches[(Source, "cut-off")]);
        Assert.Equal(WorkspaceFeatureLifecycleState.CreatingScoped, (await fx.FeatureAsync("cut-off"))!.LifecycleState);
    }

    [Fact]
    public async Task Only_a_leftover_of_a_failed_creation_is_removed()
    {
        await using var fx = await Fixture.StartAsync();
        var states = Enum.GetValues<WorkspaceFeatureLifecycleState>().Where(s => s != WorkspaceFeatureLifecycleState.CreatingScoped).ToList();
        foreach (var state in states)
            await fx.LeaveAsync(state.ToString(), state);

        await fx.CleanUpAsync();

        Assert.Equal(states.Count * 2, fx.Worktrees.Count);
        Assert.Empty(fx.Sent(WorkerHubMethods.InspectWorktree));
    }

    /// <summary>While the creation runs nobody else looks at it.</summary>
    [Fact]
    public async Task A_creation_that_runs_is_left_alone()
    {
        await using var fx = await Fixture.StartAsync();
        await fx.LeaveAsync("running");
        await using var cleanup = await fx.StartCleanupAsync();
        await fx.RunStructuralAsync(async () =>
        {
            await fx.Ctx.Resolve<IWorkspaceFeatureReconciler>().ReconcileAsync();
            await cleanup.SettledAsync();
            Assert.Equal(2, fx.Worktrees.Count);
            Assert.Equal(WorkspaceFeatureLifecycleState.CreatingScoped, (await fx.FeatureAsync("running"))!.LifecycleState);
        });
        await cleanup.SettledAsync();

        await fx.AssertNothingLeftAsync();
    }

    /// <summary>A lost worktree and one without a record make another Feature need repair, never a leftover.</summary>
    [Fact]
    public async Task The_reconciler_does_not_write_a_leftover()
    {
        await using var fx = await Fixture.StartAsync();
        var paths = await fx.LeaveAsync("cut-off");
        fx.Worktrees.Remove(paths.Source);
        fx.Put(paths.Root + @"\unknown", new Fixture.Worktree(Root, "other", Base));
        var before = (await fx.FeatureAsync("cut-off"))!;

        await fx.Ctx.Resolve<IWorkspaceFeatureReconciler>().ReconcileAsync();

        var after = (await fx.FeatureAsync("cut-off"))!;
        Assert.Equal((before.LifecycleState, before.LastError, before.UpdatedAt), (after.LifecycleState, after.LastError, after.UpdatedAt));
        await using var db = await fx.DbAsync();
        Assert.All(await db.WorkspaceFeatureRepositories.ToListAsync(), r => Assert.Equal(WorkspaceFeatureRepositoryState.Pending, r.State));
    }

    /// <summary>A Workspace whose Worker keeps worktrees and branches as git does. graymoon-api is the Workspace repository.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        public sealed record Worktree(string Repository, string? Branch, string Head, bool IsDirty = false, bool IsFinished = true);

        public required SyncStateTestContext Ctx { get; init; }

        public Dictionary<string, Worktree> Worktrees { get; } = [];

        public Dictionary<(string Repository, string Branch), string> Branches { get; } = [];

        /// <summary>The error of a create per folder, or null for a worktree. It can throw.</summary>
        public Func<string, string?> OnCreate { get; set; } = _ => null;

        public Func<string, string?> OnRemove { get; set; } = _ => null;

        public Action<string> OnInspect { get; set; } = _ => { };

        /// <summary>The Worker cannot say what is in the worktrees.</summary>
        public bool IsStatusUnreadable { get; set; }

        public static async Task<Fixture> StartAsync(Action<IServiceCollection>? configureServices = null)
        {
            var ctx = await SyncStateTestContext.CreateAsync(configureServices: configureServices);
            var fx = new Fixture { Ctx = ctx };
            await using (var db = await fx.DbAsync())
            {
                var source = new Repository
                {
                    ConnectorId = await db.Connectors.Select(c => c.ConnectorId).FirstAsync(),
                    RepositoryName = Source,
                    OrgName = "acme",
                    Visibility = "Public",
                    CloneUrl = "https://github.com/acme/graymoon-ui.git",
                };
                db.Repositories.Add(source);
                await db.SaveChangesAsync();
                db.WorkspaceRepositories.Add(new WorkspaceRepositoryLink { WorkspaceId = ctx.WorkspaceId, RepositoryId = source.RepositoryId, BranchName = "main", DefaultBranchName = "main" });
                await db.SaveChangesAsync();
                await db.Workspaces.ExecuteUpdateAsync(s => s.SetProperty(w => w.ManagedFeatureStorageRoot, StorageRoot));
            }

            await ctx.MutateLinkAsync(l => l.Role = WorkspaceRepositoryRole.Workspace);
            string[] names = [Root, Source];
            ctx.WorkerBridge.Respond(WorkerHubMethods.GetHeadCommits, new
            {
                commits = names.ToDictionary(r => r, _ => Base),
                branches = names.ToDictionary(r => r, _ => "main"),
                hasOrigin = names.ToDictionary(r => r, _ => true),
                branchTrackedOnOrigin = names.ToDictionary(r => r, _ => true),
            });
            await ctx.StoreHeadSnapshotAsCurrentStateAsync();
            ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, fx.Create);
            ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, fx.Inspect);
            ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, fx.List);
            ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, fx.Remove);
            ctx.WorkerBridge.Respond("DeleteBranch", fx.DeleteBranch);
            ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, new { outcome = "Removed" });
            return fx;
        }

        private static string? Text(JsonElement args, string name) =>
            args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static string RepositoryOf(string mainPath) => mainPath.EndsWith(Source, StringComparison.Ordinal) ? Source : Root;

        private WorkerCommandResponse Create(object request)
        {
            var args = JsonSerializer.SerializeToElement(request);
            var path = Text(args, "worktreePath")!;
            if (OnCreate(path) is { } error)
                return new WorkerCommandResponse(true, new { success = false, errorMessage = error }, null);
            var repository = RepositoryOf(Text(args, "mainRepositoryPath")!);
            Put(path, new Worktree(repository, Text(args, "branchName"), Text(args, "baseCommitSha")!));
            return new WorkerCommandResponse(true, new { success = true, worktreePath = path }, null);
        }

        public void Put(string path, Worktree worktree)
        {
            lock (Worktrees)
            {
                Worktrees[path] = worktree;
                if (worktree.Branch is not null)
                    Branches[(worktree.Repository, worktree.Branch)] = worktree.Head;
            }
        }

        private WorkerCommandResponse Inspect(object request)
        {
            var args = JsonSerializer.SerializeToElement(request);
            var path = Text(args, "worktreePath")!;
            var main = Text(args, "mainRepositoryPath")!;
            OnInspect(path);
            if (IsStatusUnreadable)
                return new WorkerCommandResponse(false, null, "git failed");
            lock (Worktrees)
            {
                var worktree = path == main ? new Worktree(RepositoryOf(main), "main", Later) : Worktrees.GetValueOrDefault(path);
                if (worktree is null)
                    return new WorkerCommandResponse(true, new { isRegistered = false, exists = false }, null);
                var branch = Text(args, "featureBranch");
                var tip = branch is null ? null : Branches.GetValueOrDefault((worktree.Repository, branch));
                return new WorkerCommandResponse(true, new
                {
                    isRegistered = true, exists = true, isFinished = worktree.IsFinished, isDirty = worktree.IsDirty, headSha = worktree.Head, branch = worktree.Branch,
                    featureBranchExists = branch is null ? (bool?)null : tip is not null, featureBranchSha = tip,
                }, null);
            }
        }

        private WorkerCommandResponse List(object request)
        {
            var main = Text(JsonSerializer.SerializeToElement(request), "mainRepositoryPath")!;
            lock (Worktrees)
            {
                return new WorkerCommandResponse(true, new
                {
                    worktrees = Worktrees.Where(w => w.Value.Repository == RepositoryOf(main))
                        .Select(w => new { worktreePath = w.Key, branchName = w.Value.Branch, headSha = w.Value.Head })
                        .Prepend(new { worktreePath = main, branchName = (string?)"main", headSha = Later }),
                }, null);
            }
        }

        private WorkerCommandResponse Remove(object request)
        {
            var args = JsonSerializer.SerializeToElement(request);
            var path = Text(args, "worktreePath")!;
            if (OnRemove(path) is { } error)
                return new WorkerCommandResponse(false, new { success = false, errorMessage = error }, error);
            lock (Worktrees)
            {
                if (Text(args, "expectedHeadSha") is { } expected && expected != Worktrees[path].Head)
                    return new WorkerCommandResponse(false, new { success = false, errorCode = "ChangedSinceReview", errorMessage = "It is on another commit." }, "It is on another commit.");
                Worktrees.Remove(path);
            }

            return new WorkerCommandResponse(true, new { success = true }, null);
        }

        private WorkerCommandResponse DeleteBranch(object request)
        {
            var args = JsonSerializer.SerializeToElement(request);
            var key = (Text(args, "repositoryName")!, Text(args, "branchName")!);
            lock (Worktrees)
            {
                if (!Branches.TryGetValue(key, out var tip))
                    return new WorkerCommandResponse(false, new { success = false, failureKind = "NotFound", errorMessage = "Branch does not exist." }, "Branch does not exist.");
                if (Text(args, "expectedSha") is { } expected && expected != tip)
                    return new WorkerCommandResponse(false, new { success = false, failureKind = "TipChanged", errorMessage = "The branch has new commits." }, "The branch has new commits.");
                Branches.Remove(key);
                return new WorkerCommandResponse(true, new { success = true }, null);
            }
        }

        public Task<AppDbContext> DbAsync() => Ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

        public IReadOnlyList<JsonElement> Sent(string command) =>
            [.. Ctx.WorkerBridge.Calls.Where(c => c.Command == command).Select(c => JsonSerializer.SerializeToElement(c.Args))];

        public async Task<WorkspaceFeature?> FeatureAsync(string name)
        {
            await using var db = await DbAsync();
            return await db.WorkspaceFeatures.AsNoTracking().SingleOrDefaultAsync(f => f.Name == name);
        }

        public async Task<WorkspaceFeatureContextId> ContextIdAsync(string name)
        {
            await using var db = await DbAsync();
            return new WorkspaceFeatureContextId(await db.WorkspaceFeatureContexts.Where(c => c.WorkspaceFeature!.Name == name)
                .Select(c => c.WorkspaceFeatureContextId).SingleAsync());
        }

        public async Task<CreateFeatureResult> CreateAsync(
            string name, CancellationToken cancellationToken = default, bool? createCodeGraphIndex = false, IProgress<GrayMoon.Application.OperationProgress>? progress = null)
        {
            await using var db = await DbAsync();
            var source = await db.Repositories.Where(r => r.RepositoryName == Source).Select(r => r.RepositoryId).SingleAsync(CancellationToken.None);
            await using var scope = Ctx.CreateScope();
            return await ((WorkspaceFeatureOperations)scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>())
                .CreateFeatureWithRepositoriesAsync(Ctx.WorkspaceId, name, [source], progress: progress, cancellationToken: cancellationToken, createCodeGraphIndex: createCodeGraphIndex);
        }

        /// <summary>What an App that stopped during a creation leaves: the rows, and what the Worker had made by then.</summary>
        public async Task<(string Root, string Source)> LeaveAsync(
            string name, WorkspaceFeatureLifecycleState state = WorkspaceFeatureLifecycleState.CreatingScoped, string? pinnedTag = null)
        {
            await using var db = await DbAsync();
            var feature = new WorkspaceFeature { WorkspaceId = Ctx.WorkspaceId, Name = name, LifecycleState = state, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            var context = new WorkspaceFeatureContext
            {
                WorkspaceId = Ctx.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeature = feature, CreatedAt = DateTime.UtcNow,
            };
            db.WorkspaceFeatureContexts.Add(context);
            var root = StorageRoot + @"\" + name;
            var paths = (Root: root, Source: root + @"\" + Source);
            foreach (var link in await db.WorkspaceRepositories.Include(l => l.Repository).ToListAsync())
            {
                var repository = link.Repository!.RepositoryName;
                var path = repository == Source ? paths.Source : paths.Root;
                db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
                {
                    WorkspaceFeatureContext = context, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorktreePath = path, BaseCommitSha = Base,
                    CreatedAt = DateTime.UtcNow, State = WorkspaceFeatureRepositoryState.Pending, PinnedTag = repository == Source ? pinnedTag : null,
                });
                Put(path, new Worktree(repository, repository == Source && pinnedTag is not null ? null : name, Base));
            }

            await db.SaveChangesAsync();
            return paths;
        }

        public async Task AssertNothingLeftAsync()
        {
            await using var db = await DbAsync();
            Assert.Empty(await db.WorkspaceFeatures.ToListAsync());
            Assert.Empty(await db.WorkspaceFeatureRepositories.ToListAsync());
            Assert.Empty(Worktrees);
            Assert.Empty(Branches);
        }

        public async Task<Cleanup> StartCleanupAsync()
        {
            var service = new FeatureLeftoverCleanupService(
                Ctx.Resolve<IServiceScopeFactory>(), Ctx.Resolve<IWorkspaceFeatureReconciler>(), Ctx.Resolve<WorkspaceOperationRunner>(),
                NullLogger<FeatureLeftoverCleanupService>.Instance);
            await service.StartAsync(CancellationToken.None);
            return new Cleanup(service);
        }

        public async Task CleanUpAsync()
        {
            await using var cleanup = await StartCleanupAsync();
            await RunStructuralAsync();
            await cleanup.SettledAsync();
        }

        /// <summary>The overlay key of each clean-up operation, once per operation.</summary>
        public IReadOnlyCollection<string> RecordCleanups()
        {
            var keys = new System.Collections.Concurrent.ConcurrentQueue<string>();
            Ctx.Resolve<WorkspaceOperationRunner>().OperationChanged += operation =>
            {
                if (operation.OperationKind == WorkspaceFeatureOperations.RemoveLeftoverOperationKind && operation.ExecutionState.IsFinished())
                    keys.Enqueue(operation.OverlayKey);
            };
            return keys;
        }

        public async Task RunStructuralAsync(Func<Task>? work = null)
        {
            Exception? failure = null;
            Assert.True(Ctx.Resolve<IWorkspaceOperationLock>().TryStartStructural(
                Ctx.WorkspaceId, "sync", "test", "Synchronizing...", async (_, _) =>
                {
                    // What starts on this flow would be a part of this operation, and the App's services do not start on it.
                    using (ExecutionContext.SuppressFlow())
                        failure = await Record.ExceptionAsync(() => Task.Run(work ?? (() => Task.CompletedTask)));
                },
                out var operation));
            await operation.WhenCompleted;
            Assert.Null(failure);
        }

        public sealed class Cleanup(FeatureLeftoverCleanupService service) : IAsyncDisposable
        {
            /// <summary>Until no pass is left, also one that the end of an earlier pass asked for.</summary>
            public async Task SettledAsync()
            {
                for (Task? seen = null; seen != service.Passes;)
                    await (seen = service.Passes);
            }

            public async ValueTask DisposeAsync() => await service.StopAsync(CancellationToken.None);
        }

        public ValueTask DisposeAsync() => Ctx.DisposeAsync();
    }
}
