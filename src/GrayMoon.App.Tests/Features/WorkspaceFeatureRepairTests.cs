using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>C4: Repair (retry) and Roll back Feature service operations.</summary>
public sealed class WorkspaceFeatureRepairTests
{
    private const string FeatureName = "feat-refresh";
    private const string ApiWorktreePath = @"C:\gm-test-root\.graymoon\test-ws\features\feat-refresh\graymoon-api";
    private const string WebWorktreePath = @"C:\gm-test-root\.graymoon\test-ws\features\feat-refresh\graymoon-web";

    [Fact]
    public async Task Repair_two_repos_fail_then_succeed_sets_Feature_Ready_and_seeds_projections()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedBrokenFeatureWithTwoReposAsync(ctx);

        var firstRepairPass = true;
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args =>
        {
            if (firstRepairPass)
                return new WorkerCommandResponse(false, null, "simulated create failure");
            var path = GetWorktreePath(args);
            var wtPath = path.Contains("graymoon-web", StringComparison.OrdinalIgnoreCase)
                ? WebWorktreePath
                : ApiWorktreePath;
            return new WorkerCommandResponse(true, new { success = true, worktreePath = wtPath }, null);
        });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();

        var first = await ops.RepairFeatureAsync(featureContextId);
        Assert.False(first.Success);
        Assert.Equal(2, first.Repositories.Count(r => r.Outcome == FeatureRepositoryOperationOutcome.Failed));

        firstRepairPass = false;
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args =>
        {
            var path = GetWorktreePath(args);
            var wtPath = path.Contains("graymoon-web", StringComparison.OrdinalIgnoreCase)
                ? WebWorktreePath
                : ApiWorktreePath;
            return new WorkerCommandResponse(true, new { success = true, worktreePath = wtPath }, null);
        });

        var second = await ops.RepairFeatureAsync(featureContextId);
        Assert.True(second.Success, second.Error);
        Assert.All(second.Repositories, r => Assert.Equal(FeatureRepositoryOperationOutcome.Succeeded, r.Outcome));

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == FeatureName);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, feature.LifecycleState);
        Assert.True(await db.WorkspaceRepositoryContextStates.AnyAsync(
            s => s.WorkspaceFeatureContextId == featureContextId.Value));
        Assert.Equal(4, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.CreateGitWorktree));
    }

    /// <summary>
    /// The Worker kept a folder and says what a person has to do there. That text is what they read, and nothing is removed or
    /// tried again before they did it.
    /// </summary>
    [Theory]
    [InlineData("WorktreeUnfinished", "The worktree has no index, so it was kept with its files. Run 'git reset' in that folder, then try again.")]
    [InlineData("WorktreeMoved", "The worktree folder 'web' is now at 'web-old' and still uses the entry git has for the old place, so nothing was changed. Move it back, then try again.")]
    [InlineData("WorktreeUnreadable", "Git cannot read the worktree. To connect it, run 'git worktree repair' in 'C:\\ws\\web'.")]
    [InlineData("BranchOccupied", "Branch 'feat-refresh' is being rebased in 'C:\\other'. Finish or abort that, then try again.")]
    [InlineData("PathUnderRemoval", "Worktree path is being removed. Try again when the removal has finished.")]
    [InlineData("PendingDeleteMarkerInUse", "'feat-refresh.pending' is in use by another program.")]
    public async Task Repair_shows_why_the_Worker_kept_a_folder_and_leaves_it_alone(string errorCode, string text)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedBrokenFeatureWithTwoReposAsync(ctx);
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args => GetWorktreePath(args) == WebWorktreePath
            ? new WorkerCommandResponse(true, new { success = false, errorCode, errorMessage = text }, null)
            : new WorkerCommandResponse(true, new { success = true, worktreePath = ApiWorktreePath }, null));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RepairFeatureAsync(featureContextId);

        Assert.False(result.Success);
        Assert.Equal(text, result.Error);
        Assert.Equal(text, Assert.Single(result.Repositories, r => r.Outcome == FeatureRepositoryOperationOutcome.Failed).Message);
        var status = await ops.GetFeatureStatusAsync(featureContextId);
        Assert.Equal(text, Assert.Single(status!.Repositories, r => r.LastError is not null).LastError);
        Assert.Equal(2, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.CreateGitWorktree));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
    }

    [Fact]
    public async Task Repair_all_repos_Ready_but_Feature_NeedsRepair_seeds_once_with_zero_CreateGitWorktree()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);
        await SetFeatureLifecycleAsync(ctx, featureContextId, WorkspaceFeatureLifecycleState.NeedsRepair);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = true, exists = true, isFinished = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RepairFeatureAsync(featureContextId);

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain(
            ctx.WorkerBridge.Calls,
            c => c.Command == WorkerHubMethods.CreateGitWorktree);
        Assert.All(result.Repositories, r => Assert.Equal(FeatureRepositoryOperationOutcome.Skipped, r.Outcome));

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == FeatureName);
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, feature.LifecycleState);
        Assert.True(await db.WorkspaceRepositoryContextStates.AnyAsync(
            s => s.WorkspaceFeatureContextId == featureContextId.Value));
    }

    /// <summary>The Feature is usable without an index, so it is Ready and the reason is a warning.</summary>
    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair)]
    [InlineData(WorkspaceFeatureLifecycleState.Ready)]
    public async Task Repair_ends_Ready_with_a_warning_when_the_definition_of_the_Feature_cannot_be_read(WorkspaceFeatureLifecycleState before)
    {
        var manifest = new RecordingManifestService { CodeGraphEnabled = true, CodeGraphConfigResult = new("Not read.", "bad json") };
        await using var ctx = await SyncStateTestContext.CreateAsync(configureServices: services =>
        {
            services.AddScoped<FeatureCodeGraphService>();
            services.AddScoped<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>(_ => manifest);
        });
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);
        await SetFeatureLifecycleAsync(ctx, featureContextId, before);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new { isRegistered = true, exists = true, isFinished = true });

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RepairFeatureAsync(featureContextId);

        Assert.True(result.Success, result.Error);
        Assert.Equal("The CodeGraph index was not started: graymoon.json of this Feature could not be read (bad json).", result.Warning);
        Assert.Equal([featureContextId.Value], manifest.CodeGraphConfigContexts);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command is WorkerHubMethods.InitCodeGraph or WorkerHubMethods.WatchCodeGraphInit);
        var feature = await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatures.AsNoTracking().SingleAsync(f => f.Name == FeatureName);
        Assert.Equal((WorkspaceFeatureLifecycleState.Ready, null), (feature.LifecycleState, feature.LastError));
    }

    /// <summary>A recorded Ready is no proof: its folder can have been deleted since.</summary>
    [Fact]
    public async Task Repair_creates_the_deleted_folder_of_a_Ready_repository_again()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);
        await SetFeatureLifecycleAsync(ctx, featureContextId, WorkspaceFeatureLifecycleState.NeedsRepair);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args => new WorkerCommandResponse(
            true, new { isRegistered = true, exists = GetWorktreePath(args) == ApiWorktreePath, isFinished = GetWorktreePath(args) == ApiWorktreePath }, null));
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args => new WorkerCommandResponse(true, new { success = true, worktreePath = GetWorktreePath(args) }, null));

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RepairFeatureAsync(featureContextId);

        Assert.True(result.Success, result.Error);
        Assert.Equal(WebWorktreePath, GetWorktreePath(Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CreateGitWorktree).Args));
        Assert.Equal(
            [FeatureRepositoryOperationOutcome.Skipped, FeatureRepositoryOperationOutcome.Succeeded], result.Repositories.Select(r => r.Outcome));
    }

    [Fact]
    public async Task Repair_without_an_answer_says_so_and_changes_nothing()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, null, success: false, error: "Worker not connected");

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RepairFeatureAsync(featureContextId);

        Assert.False(result.Success);
        Assert.StartsWith("Whether its worktree is complete could not be checked.", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Repositories, r => r.Message == "Already ready.");
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CreateGitWorktree);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(WorkspaceFeatureLifecycleState.Ready, (await db.WorkspaceFeatures.AsNoTracking().SingleAsync(f => f.Name == FeatureName)).LifecycleState);
        Assert.All(await db.WorkspaceFeatureRepositories.AsNoTracking().ToListAsync(), r => Assert.Equal(WorkspaceFeatureRepositoryState.Ready, r.State));
    }

    [Fact]
    public async Task GetFeatureStatus_lists_every_repo_with_state_and_error()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedBrokenFeatureWithTwoReposAsync(ctx);

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var status = await ops.GetFeatureStatusAsync(featureContextId);

        Assert.NotNull(status);
        Assert.Equal(FeatureName, status.FeatureName);
        Assert.False(status.IsRemoveIncomplete);
        Assert.Equal(2, status.Repositories.Count);
        Assert.DoesNotContain(status.Repositories, r => string.IsNullOrWhiteSpace(r.RepositoryName));
    }

    [Fact]
    public async Task Repair_one_repo_still_failing_keeps_Feature_NeedsRepair_with_repo_message()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedBrokenFeatureWithTwoReposAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args =>
        {
            var path = GetWorktreePath(args);
            if (path.Contains("graymoon-web", StringComparison.OrdinalIgnoreCase))
                return new WorkerCommandResponse(false, null, "web worktree failed");
            return new WorkerCommandResponse(true, new { success = true, worktreePath = ApiWorktreePath }, null);
        });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RepairFeatureAsync(featureContextId);

        Assert.False(result.Success);
        var failed = Assert.Single(result.Repositories, r => r.Outcome == FeatureRepositoryOperationOutcome.Failed);
        Assert.Contains("web worktree failed", failed.Message);

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == FeatureName);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
    }

    [Fact]
    public async Task Rollback_removes_registered_worktrees_and_deletes_Feature_rows()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, args =>
        {
            var main = GetMainRepositoryPath(args);
            return new WorkerCommandResponse(true, new
            {
                worktrees = new object[]
                {
                    new { worktreePath = main, branchName = "feature/x", isBare = false },
                    new { worktreePath = ApiWorktreePath, branchName = FeatureName, isBare = false },
                    new { worktreePath = WebWorktreePath, branchName = FeatureName, isBare = false },
                },
            }, null);
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        var stores = AgentApprovalStores.Of(ctx.Resolve<IServiceProvider>());
        var asked = await stores.AskAsync(ctx.WorkspaceId, featureContextId.Value);

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RollbackFeatureAsync(featureContextId);

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.RemoveGitWorktree));
        Assert.Equal(2, ctx.WorkerBridge.Calls.Count(c => c.Command == "DeleteBranch"));
        // What an agent was allowed in the Feature ends with it.
        Assert.Equal(AgentApprovalStores.Ended, await stores.StatesAsync(asked));
        Assert.Equal(["work", "merge", "one-time"], stores.Announced);
        Assert.Equal(0, ((GrayMoon.App.Services.GitChanges.WorkspaceGitChangesMonitoringPause)ctx.Resolve<GrayMoon.App.Services.GitChanges.IWorkspaceGitChangesMonitoringPause>()).KeptContexts);

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == featureContextId.Value));
        Assert.False(await db.WorkspaceFeatureRepositories.AnyAsync(r => r.WorkspaceFeatureContextId == featureContextId.Value));
        Assert.False(await db.WorkspaceFeatures.AnyAsync(f => f.Name == FeatureName));
    }

    /// <summary>
    /// Review 2026-11-10, finding 19. Removing the worktrees leaves the Feature folder behind when it still holds
    /// non-worktree files (codegraph.json, .codegraph). Rollback must ask the Worker to delete or mark that folder,
    /// or the next Create with the same name fails with "folder exists".
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rollback_asks_the_Worker_to_clean_the_Feature_folder_and_succeeds_either_way(bool cleanupAnswers)
    {
        const string storageRoot = @"C:\gm-test-root\.graymoon\test-ws\features";
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);
        await using (var seed = ctx.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var workspace = await seedDb.Workspaces.SingleAsync(w => w.WorkspaceId == ctx.WorkspaceId);
            workspace.ManagedFeatureStorageRoot = storageRoot;
            await seedDb.SaveChangesAsync();
        }

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, args => new WorkerCommandResponse(true, new
        {
            worktrees = new object[]
            {
                new { worktreePath = GetMainRepositoryPath(args), branchName = "feature/x", isBare = false },
                new { worktreePath = ApiWorktreePath, branchName = FeatureName, isBare = false },
                new { worktreePath = WebWorktreePath, branchName = FeatureName, isBare = false },
            },
        }, null));
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        if (cleanupAnswers)
            ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, new { outcome = "Removed" });
        else
            ctx.WorkerBridge.Respond(WorkerHubMethods.CleanupFeatureFolder, null, success: false, error: "disk problem");

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RollbackFeatureAsync(featureContextId);

        Assert.True(result.Success, result.Error);
        if (cleanupAnswers)
            Assert.Null(result.KeptFolder);
        else
            Assert.Contains("disk problem", result.KeptFolder?.Message, StringComparison.Ordinal);
        var cleanup = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CleanupFeatureFolder);
        Assert.Equal(storageRoot + @"\" + FeatureName, GetArg(cleanup.Args, "featureRootPath"));
        Assert.Equal(storageRoot, GetArg(cleanup.Args, "featureStorageRoot"));
        Assert.Equal(false, GetArg(cleanup.Args, "onlyIfMarked"));
        Assert.Equal(false, GetArg(cleanup.Args, "checkOnly"));
        // Only what this roll back removed may be deleted when it is no longer connected to its repository.
        Assert.Equal(
            [ApiWorktreePath, WebWorktreePath],
            Assert.IsAssignableFrom<IEnumerable<string>>(GetArg(cleanup.Args, "removedWorktreePaths")).Order());

        // The folder is cleaned only after every worktree is gone.
        var calls = ctx.WorkerBridge.Calls.Select(c => c.Command).ToList();
        Assert.True(calls.LastIndexOf(WorkerHubMethods.RemoveGitWorktree) < calls.IndexOf(WorkerHubMethods.CleanupFeatureFolder));

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.WorkspaceFeatures.AnyAsync(f => f.Name == FeatureName));
    }

    private static object? GetArg(object args, string name) => args.GetType().GetProperty(name)?.GetValue(args);

    [Fact]
    public async Task Rollback_refuses_when_a_repo_is_dirty()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, new
        {
            exists = true,
            isDirty = true,
            branch = FeatureName,
        });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var stores = AgentApprovalStores.Of(ctx.Resolve<IServiceProvider>());
        var asked = await stores.AskAsync(ctx.WorkspaceId, featureContextId.Value);
        var result = await ops.RollbackFeatureAsync(featureContextId);

        Assert.Equal(AgentApprovalStores.AsAsked, await stores.StatesAsync(asked));
        Assert.False(result.Success);
        Assert.Contains("uncommitted", result.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.WorkspaceFeatures.AnyAsync(f => f.Name == FeatureName));
    }

    /// <summary>
    /// The Worker was ended during a create: git reports every file of that folder as a change, and nobody can commit or discard it.
    /// Repair writes it again, and then the roll back goes on. A real change next to it is still called one.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_of_a_folder_that_was_not_finished_leads_through_Repair_to_the_end(bool isOtherDirty)
    {
        const string changes = "One or more repositories have uncommitted changes. Commit or discard them before roll back.";
        const string notFinished = "One or more folders were not finished. Use Repair, then roll back. If Repair fails, copy files you changed there to another place and use Remove.";
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);
        var isDirty = isOtherDirty;
        bool Called(string command, object? args) => ctx.WorkerBridge.Calls.Any(c => c.Command == command && GetWorktreePath(c.Args) == GetWorktreePath(args));
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args => new WorkerCommandResponse(true,
            Called(WorkerHubMethods.RemoveGitWorktree, args) ? new { exists = false, isRegistered = false }
            : GetWorktreePath(args) == WebWorktreePath && !Called(WorkerHubMethods.CreateGitWorktree, args)
                ? new { exists = true, isRegistered = true, isFinished = false, isDirty = true, branch = FeatureName }
            : (object)new { exists = true, isRegistered = true, isFinished = true, isDirty, branch = FeatureName }, null));
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args =>
            new WorkerCommandResponse(true, new { success = true, worktreePath = GetWorktreePath(args) }, null));
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, args => new WorkerCommandResponse(true, new
        {
            worktrees = new object[]
            {
                new { worktreePath = GetMainRepositoryPath(args), branchName = "main", isBare = false },
                new { worktreePath = ApiWorktreePath, branchName = FeatureName, isBare = false },
                new { worktreePath = WebWorktreePath, branchName = FeatureName, isBare = false },
            },
        }, null));
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();

        var refused = await ops.RollbackFeatureAsync(featureContextId);

        Assert.False(refused.Success);
        Assert.Equal(isOtherDirty ? $"{changes} {notFinished}" : notFinished, refused.Error);
        Assert.Equal("Its folder was not finished. It can also hold changes of yours.", refused.Repositories.Single(r => r.RepositoryName == "graymoon-web").Message);
        Assert.Equal(isOtherDirty ? ["Has uncommitted changes."] : [], refused.Repositories.Where(r => r.RepositoryName != "graymoon-web").Select(r => r.Message!));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);

        var repaired = await ops.RepairFeatureAsync(featureContextId);
        Assert.True(repaired.Success, repaired.Error);
        isDirty = false;
        var rolledBack = await ops.RollbackFeatureAsync(featureContextId);

        Assert.True(rolledBack.Success, rolledBack.Error);
    }

    [Fact]
    public async Task Remove_incomplete_refuses_repair_and_rollback_with_zero_CreateGitWorktree()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);

        await using (var seedScope = ctx.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rows = await db.WorkspaceFeatureRepositories
                .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
                .OrderBy(r => r.WorkspaceFeatureRepositoryId)
                .ToListAsync();
            rows[0].State = WorkspaceFeatureRepositoryState.Removed;
            rows[1].State = WorkspaceFeatureRepositoryState.Removing;
            rows[1].LastError = "Permission denied";
            await db.SaveChangesAsync();
        }

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        Assert.True(await ops.IsRemoveIncompleteAsync(featureContextId));

        var repair = await ops.RepairFeatureAsync(featureContextId);
        Assert.False(repair.Success);
        Assert.Contains("Continue removal", repair.Error);

        var rollback = await ops.RollbackFeatureAsync(featureContextId);
        Assert.False(rollback.Success);
        Assert.Contains("Continue removal", rollback.Error);

        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CreateGitWorktree);
    }

    [Fact]
    public async Task Rollback_never_deletes_default_branch_or_primary_checkout_branch()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRemovableFeatureAsync(ctx, featureName: "main");
        const string mainFeatureWorktree = @"C:\gm-test-root\.graymoon\test-ws\features\main\graymoon-api";

        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, args =>
        {
            var main = GetMainRepositoryPath(args);
            return new WorkerCommandResponse(true, new
            {
                worktrees = new object[]
                {
                    new { worktreePath = main, branchName = "main", isBare = false },
                    new { worktreePath = mainFeatureWorktree, branchName = "main", isBare = false },
                },
            }, null);
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RollbackFeatureAsync(featureContextId);

        Assert.True(result.Success, result.Error);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == "DeleteBranch");
        var repoResult = Assert.Single(result.Repositories);
        Assert.Equal(FeatureRepositoryOperationOutcome.Skipped, repoResult.Outcome);
    }

    private static object CleanInspectWorktree() => new
    {
        exists = true,
        isDirty = false,
        hasUpstream = true,
        aheadOfUpstream = 0,
        aheadOfDefault = 0,
        branch = FeatureName,
    };

    private static string GetWorktreePath(object args)
    {
        var prop = args.GetType().GetProperty("worktreePath");
        return (prop?.GetValue(args) as string) ?? "";
    }

    private static string GetMainRepositoryPath(object args)
    {
        var prop = args.GetType().GetProperty("mainRepositoryPath");
        return (prop?.GetValue(args) as string) ?? @"C:\gm-test-root\test-ws\graymoon-api";
    }

    private static async Task SetFeatureLifecycleAsync(
        SyncStateTestContext ctx,
        WorkspaceFeatureContextId featureContextId,
        WorkspaceFeatureLifecycleState state)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f =>
            f.WorkspaceId == ctx.WorkspaceId && f.Name == FeatureName);
        feature.LifecycleState = state;
        feature.LastError = "needs attention";
        await db.SaveChangesAsync();
    }

    private static async Task<WorkspaceFeatureContextId> SeedBrokenFeatureWithTwoReposAsync(SyncStateTestContext ctx)
    {
        var featureContextId = await SeedRemovableFeatureWithTwoReposAsync(ctx);
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == FeatureName);
        feature.LifecycleState = WorkspaceFeatureLifecycleState.NeedsRepair;
        feature.LastError = "One or more worktrees failed to create.";
        var rows = await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == featureContextId.Value)
            .ToListAsync();
        foreach (var row in rows)
        {
            row.State = WorkspaceFeatureRepositoryState.NeedsRepair;
            row.LastError = "CreateGitWorktree failed.";
        }
        await db.SaveChangesAsync();
        return featureContextId;
    }

    private static async Task<WorkspaceFeatureContextId> SeedRemovableFeatureAsync(
        SyncStateTestContext ctx,
        string featureName = FeatureName)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
            Name = featureName,
            LifecycleState = WorkspaceFeatureLifecycleState.Ready,
            BaseKind = WorkspaceFeatureBaseKind.CurrentWorkspace,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();

        var context = new WorkspaceFeatureContext
        {
            WorkspaceId = ctx.WorkspaceId,
            Kind = WorkspaceFeatureContextKind.Feature,
            WorkspaceFeatureId = feature.WorkspaceFeatureId,
            CreatedAt = DateTime.UtcNow,
            IsInSync = true,
        };
        db.WorkspaceFeatureContexts.Add(context);
        await db.SaveChangesAsync();

        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            WorktreePath = $@"C:\gm-test-root\.graymoon\test-ws\features\{featureName}\graymoon-api",
            State = WorkspaceFeatureRepositoryState.Ready,
            BaseCommitSha = "abc123",
            ParentBranchName = "feature/x",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    private static async Task<WorkspaceFeatureContextId> SeedRemovableFeatureWithTwoReposAsync(SyncStateTestContext ctx)
    {
        var featureContextId = await SeedRemovableFeatureAsync(ctx);
        await AddExtraRepositoryAsync(ctx, featureContextId, "graymoon-web");
        return featureContextId;
    }

    private static async Task AddExtraRepositoryAsync(
        SyncStateTestContext ctx,
        WorkspaceFeatureContextId featureContextId,
        string repositoryName)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connectorId = await db.Repositories
            .Where(r => r.RepositoryId == ctx.RepositoryId)
            .Select(r => r.ConnectorId)
            .SingleAsync();

        var repo = new Repository
        {
            ConnectorId = connectorId,
            RepositoryName = repositoryName,
            OrgName = "acme",
            Visibility = "Public",
            CloneUrl = $"https://github.com/acme/{repositoryName}.git",
        };
        db.Repositories.Add(repo);
        await db.SaveChangesAsync();

        var link = new WorkspaceRepositoryLink
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = repo.RepositoryId,
            GitVersion = "1.0.0",
            BranchName = "main",
            DefaultBranchName = "main",
            OutgoingCommits = 0,
            IncomingCommits = 0,
            BranchHasUpstream = true,
            SyncStatus = RepoSyncStatus.InSync,
            RepositoryType = ProjectType.Library,
        };
        db.WorkspaceRepositories.Add(link);
        await db.SaveChangesAsync();

        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = featureContextId.Value,
            WorkspaceRepositoryId = link.WorkspaceRepositoryId,
            WorktreePath = $@"C:\gm-test-root\.graymoon\test-ws\features\{FeatureName}\{repositoryName}",
            State = WorkspaceFeatureRepositoryState.Ready,
            BaseCommitSha = "def456",
            ParentBranchName = "main",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }
}
