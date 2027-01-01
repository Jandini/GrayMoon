using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>D10: Feature create, repair retry and remove are two-phase when the Workspace has a Workspace-role repository.</summary>
public sealed class WorkspaceFeatureWorkspaceRepositoryTests
{
    private const string FeatureName = "feat-two-phase";
    private const string RootRepoName = "graymoon-api";
    private const string SourceRepoName = "graymoon-web";
    private const string FeatureRoot = @"C:\Users\test\.graymoon\test-ws\features\feat-two-phase";
    private static readonly string SourceWorktree = FeatureRoot + @"\" + SourceRepoName;

    [Fact]
    public async Task Create_sends_root_worktree_before_any_source_worktree()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName, "graymoon-ui");
        Assert.Equal(2, sourceIds.Count);
        await RespondToCreate(ctx, "graymoon-api", "graymoon-web", "graymoon-ui");

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.CreateFeatureAsync(ctx.WorkspaceId, FeatureName, WorkspaceFeatureBaseKindApplication.CurrentWorkspace);
        Assert.True(result.Success, result.Error);

        var createCalls = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.CreateGitWorktree).ToList();
        Assert.Equal(3, createCalls.Count);

        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
        var featureRoot = await resolver.GetContextRootAsync(result.ContextId!.Value);
        Assert.Equal(featureRoot, WorktreePath(createCalls[0].Args));
        Assert.All(createCalls.Skip(1), c => Assert.NotEqual(featureRoot, WorktreePath(c.Args)));
    }

    [Fact]
    public async Task Create_root_worktree_path_equals_feature_root()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        await RespondToCreate(ctx, "graymoon-api", "graymoon-web");

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.CreateFeatureAsync(ctx.WorkspaceId, FeatureName, WorkspaceFeatureBaseKindApplication.CurrentWorkspace);
        Assert.True(result.Success, result.Error);

        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
        var featureRoot = await resolver.GetContextRootAsync(result.ContextId!.Value);

        var createCalls = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.CreateGitWorktree).ToList();
        Assert.Equal(featureRoot, WorktreePath(createCalls[0].Args));
        Assert.Equal(featureRoot + @"\" + SourceRepoName, WorktreePath(createCalls[1].Args));

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var rootRow = await db.WorkspaceFeatureRepositories.SingleAsync(r =>
            r.WorkspaceFeatureContextId == result.ContextId!.Value.Value
            && r.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
        Assert.Equal(featureRoot, rootRow.WorktreePath);
    }

    [Theory]
    [InlineData("WorktreeUnfinished")]
    [InlineData("BranchOccupied")]
    [InlineData("PathUnderRemoval")]
    [InlineData("WorktreeUnreadable")]
    [InlineData("DriveNotConnected")]
    [InlineData("PendingDeleteMarkerInUse")]
    public async Task Create_stores_why_the_Worker_kept_a_folder_and_leaves_it_alone(string errorCode)
    {
        const string text = "The folder was kept. Run 'git reset' in that folder, then try again.";
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        await RespondToCreate(ctx, "graymoon-api", "graymoon-web");
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, _ =>
            new WorkerCommandResponse(true, new { success = false, errorCode, errorMessage = text }, null));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.CreateFeatureAsync(ctx.WorkspaceId, FeatureName, WorkspaceFeatureBaseKindApplication.CurrentWorkspace);

        Assert.False(result.Success);
        var status = await ops.GetFeatureStatusAsync(result.ContextId!.Value);
        Assert.Equal(text, Assert.Single(status!.Repositories, r => r.LastError is not null).LastError);
        Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CreateGitWorktree);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
    }

    [Fact]
    public async Task Create_root_failure_makes_the_source_rows_and_the_feature_need_repair()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        await RespondToCreate(ctx, "graymoon-api", "graymoon-web");
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, _ =>
            new WorkerCommandResponse(false, null, "root worktree failed"));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.CreateFeatureAsync(ctx.WorkspaceId, FeatureName, WorkspaceFeatureBaseKindApplication.CurrentWorkspace);

        Assert.False(result.Success);
        Assert.Equal("NeedsRepair", result.Condition);
        Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CreateGitWorktree);

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == FeatureName);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);

        var rows = await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == result.ContextId!.Value.Value)
            .ToListAsync();
        var rootRow = Assert.Single(rows, r => r.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, rootRow.State);
        Assert.Contains("root worktree failed", rootRow.LastError);
        var sourceRow = Assert.Single(rows, r => r.WorkspaceRepositoryId != ctx.WorkspaceRepositoryId);
        Assert.Equal(WorkspaceFeatureRepositoryState.NeedsRepair, sourceRow.State);
    }

    /// <summary>
    /// The rows an aborted creation did not reach are not "being added": Repair would then call the Feature Ready without them.
    /// </summary>
    [Fact]
    public async Task An_aborted_creation_whose_sources_fail_in_Repair_too_still_needs_repair()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        await AddSourceRepositoriesAsync(ctx, SourceRepoName, "graymoon-ui");
        await RespondToCreate(ctx, "graymoon-api", "graymoon-web", "graymoon-ui");
        using var abort = new CancellationTokenSource();
        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.CreateGitWorktree, (args, ct) =>
        {
            if (WorktreePath(args) != FeatureRoot)
                abort.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new WorkerCommandResponse(true, new { success = true, worktreePath = WorktreePath(args) }, null));
        });

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ops.CreateFeatureAsync(
            ctx.WorkspaceId, FeatureName, WorkspaceFeatureBaseKindApplication.CurrentWorkspace, cancellationToken: abort.Token));
        await WaitForTheOperationAsync(ctx);

        var contextId = await ReadFeatureContextIdAsync(ctx);
        Assert.Equal(
            [WorkspaceFeatureRepositoryState.Ready, WorkspaceFeatureRepositoryState.NeedsRepair, WorkspaceFeatureRepositoryState.NeedsRepair],
            await ReadRowStatesAsync(ctx, contextId));

        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.InspectWorktree, (_, _) =>
            Task.FromResult(new WorkerCommandResponse(true, new { isRegistered = true, exists = true, isFinished = true }, null)));
        ctx.WorkerBridge.RespondAsync(WorkerHubMethods.CreateGitWorktree, (_, _) =>
            Task.FromResult(new WorkerCommandResponse(false, null, "disk full")));
        var repaired = await ops.RepairFeatureAsync(contextId);

        Assert.False(repaired.Success);
        Assert.Equal(
            [WorkspaceFeatureRepositoryState.Ready, WorkspaceFeatureRepositoryState.NeedsRepair, WorkspaceFeatureRepositoryState.NeedsRepair],
            await ReadRowStatesAsync(ctx, contextId));
        await using var read = ctx.CreateScope();
        Assert.Equal(
            WorkspaceFeatureLifecycleState.NeedsRepair,
            (await read.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatures.SingleAsync(f => f.Name == FeatureName)).LifecycleState);
    }

    /// <summary>The caller stops waiting at once; the operation then writes what it leaves behind and ends.</summary>
    private static async Task WaitForTheOperationAsync(SyncStateTestContext ctx)
    {
        if (ctx.Resolve<GrayMoon.App.Services.Jobs.WorkspaceOperationRunner>().GetRunning(ctx.WorkspaceId) is { } running)
            await running.WhenCompleted.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task<WorkspaceFeatureContextId> ReadFeatureContextIdAsync(SyncStateTestContext ctx)
    {
        await using var scope = ctx.CreateScope();
        return new(await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatureContexts
            .Where(c => c.WorkspaceFeatureId != null).Select(c => c.WorkspaceFeatureContextId).SingleAsync());
    }

    private static async Task<List<WorkspaceFeatureRepositoryState>> ReadRowStatesAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId contextId)
    {
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value)
            .OrderBy(r => r.WorkspaceRepositoryId).Select(r => r.State).ToListAsync();
    }

    [Fact]
    public async Task Remove_sends_root_worktree_after_all_source_worktrees()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName, "graymoon-ui");
        var featureContextId = await SeedFeatureAsync(
            ctx,
            WorkspaceFeatureLifecycleState.Ready,
            (ctx.WorkspaceRepositoryId, FeatureRoot, WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[0], SourceWorktree, WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[1], FeatureRoot + @"\graymoon-ui", WorkspaceFeatureRepositoryState.Ready));
        RespondToRemove(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(featureContextId, new RemoveFeatureOptions { AllowDiscardUncommitted = true });
        Assert.True(result.Success, result.Error);

        var removeCalls = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.RemoveGitWorktree).ToList();
        Assert.Equal(3, removeCalls.Count);
        Assert.Equal(FeatureRoot, WorktreePath(removeCalls[2].Args));
        Assert.DoesNotContain(removeCalls.Take(2), c => WorktreePath(c.Args) == FeatureRoot);

        // The Worker records what is left of the root too, so the folder cleanup may finish it.
        var rootArgs = JsonSerializer.SerializeToElement(removeCalls[2].Args);
        Assert.Equal(FeatureRoot, rootArgs.GetProperty("featureRootPath").GetString());
        Assert.Equal(
            JsonSerializer.SerializeToElement(removeCalls[0].Args).GetProperty("featureStorageRoot").GetString(),
            rootArgs.GetProperty("featureStorageRoot").GetString());
        Assert.NotEqual(JsonValueKind.Null, rootArgs.GetProperty("featureStorageRoot").ValueKind);
    }

    [Fact]
    public async Task Remove_skips_root_when_a_source_removal_failed()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        var featureContextId = await SeedFeatureAsync(
            ctx,
            WorkspaceFeatureLifecycleState.Ready,
            (ctx.WorkspaceRepositoryId, FeatureRoot, WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[0], SourceWorktree, WorkspaceFeatureRepositoryState.Ready));
        RespondToRemove(ctx, args => WorktreePath(args) == SourceWorktree
            ? new WorkerCommandResponse(false, null, "Permission denied on graymoon-web")
            : new WorkerCommandResponse(true, new { success = true }, null));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(featureContextId, new RemoveFeatureOptions { AllowDiscardUncommitted = true });

        Assert.False(result.Success);
        Assert.Contains("Permission denied", result.Error);
        Assert.Contains("Workspace repository worktree kept until all repository worktrees are removed.", result.Error);

        var removeCall = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
        Assert.Equal(SourceWorktree, WorktreePath(removeCall.Args));

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await db.WorkspaceFeatures.SingleAsync(f => f.Name == FeatureName);
        Assert.Equal(WorkspaceFeatureLifecycleState.NeedsRepair, feature.LifecycleState);
        var rootRow = await db.WorkspaceFeatureRepositories.SingleAsync(r =>
            r.WorkspaceFeatureContextId == featureContextId.Value && r.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId);
        Assert.NotEqual(WorkspaceFeatureRepositoryState.Removed, rootRow.State);
    }

    /// <summary>A source worktree created in a root folder that may be gone would make that folder unknown content.</summary>
    [Fact]
    public async Task Repair_leaves_the_sources_alone_while_the_root_could_not_be_checked()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRootAndSourceAsync(ctx);
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.WorkspaceFeatureRepositories.SingleAsync(r => r.WorktreePath == SourceWorktree)).State = WorkspaceFeatureRepositoryState.NeedsRepair;
        await db.SaveChangesAsync();
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, null, success: false, error: "Worker not connected");

        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RepairFeatureAsync(featureContextId);

        Assert.False(result.Success);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CreateGitWorktree);
    }

    [Fact]
    public async Task Retry_retries_root_before_sources()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName, "graymoon-ui");
        var featureContextId = await SeedFeatureAsync(
            ctx,
            WorkspaceFeatureLifecycleState.NeedsRepair,
            (sourceIds[0], SourceWorktree, WorkspaceFeatureRepositoryState.Pending),
            (sourceIds[1], FeatureRoot + @"\graymoon-ui", WorkspaceFeatureRepositoryState.Pending),
            (ctx.WorkspaceRepositoryId, FeatureRoot, WorkspaceFeatureRepositoryState.NeedsRepair));
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args =>
            new WorkerCommandResponse(true, new { success = true, worktreePath = WorktreePath(args) }, null));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RepairFeatureAsync(featureContextId);
        Assert.True(result.Success, result.Error);

        var createCalls = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.CreateGitWorktree).ToList();
        Assert.Equal(3, createCalls.Count);
        Assert.Equal(FeatureRoot, WorktreePath(createCalls[0].Args));
    }

    [Fact]
    public async Task Workspace_without_workspace_repository_behaves_exactly_as_before()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        await RespondToCreate(ctx, "graymoon-api", "graymoon-web");

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var created = await ops.CreateFeatureAsync(ctx.WorkspaceId, FeatureName, WorkspaceFeatureBaseKindApplication.CurrentWorkspace);
        Assert.True(created.Success, created.Error);

        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
        var featureRoot = await resolver.GetContextRootAsync(created.ContextId!.Value);

        // Create first finishes any folder a removed Feature of the same name left pending deletion.
        var commands = ctx.WorkerBridge.Calls.Select(c => c.Command).Where(c => c != WorkerHubMethods.CleanupFeatureFolder).ToList();
        Assert.Equal(WorkerHubMethods.GetHeadCommits, commands[0]);
        var createCalls = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.CreateGitWorktree).ToList();
        Assert.Equal(2, createCalls.Count);
        Assert.Equal(
            new[] { featureRoot + @"\graymoon-api", featureRoot + @"\graymoon-web" },
            createCalls.Select(c => WorktreePath(c.Args)).OrderBy(p => p, StringComparer.Ordinal).ToArray());
        var headArgs = JsonSerializer.SerializeToElement(ctx.WorkerBridge.Calls.First(c => c.Command == WorkerHubMethods.GetHeadCommits).Args);
        Assert.Equal(JsonValueKind.Null, headArgs.GetProperty("workspaceRepositoryName").ValueKind);

        ctx.WorkerBridge.Calls.Clear();
        RespondToRemove(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));
        var removed = await ops.RemoveFeatureAsync(created.ContextId!.Value, new RemoveFeatureOptions { AllowDiscardUncommitted = true });
        Assert.True(removed.Success, removed.Error);

        var removeCalls = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.RemoveGitWorktree).ToList();
        Assert.Equal(2, removeCalls.Count);
        Assert.All(removeCalls, c =>
        {
            var args = JsonSerializer.SerializeToElement(c.Args);
            Assert.Equal(featureRoot, args.GetProperty("featureRootPath").GetString());
        });
    }

    [Fact]
    public async Task Rollback_removes_root_worktree_after_all_source_worktrees()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName, "graymoon-ui");
        var featureContextId = await SeedFeatureAsync(
            ctx,
            WorkspaceFeatureLifecycleState.NeedsRepair,
            (ctx.WorkspaceRepositoryId, FeatureRoot, WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[0], SourceWorktree, WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[1], FeatureRoot + @"\graymoon-ui", WorkspaceFeatureRepositoryState.Ready));
        RespondToRollback(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RollbackFeatureAsync(featureContextId);
        Assert.True(result.Success, result.Error);

        var removeCalls = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.RemoveGitWorktree).ToList();
        Assert.Equal(3, removeCalls.Count);
        Assert.Equal(FeatureRoot, WorktreePath(removeCalls[2].Args));
        Assert.DoesNotContain(removeCalls.Take(2), c => WorktreePath(c.Args) == FeatureRoot);

        var rootArgs = JsonSerializer.SerializeToElement(removeCalls[2].Args);
        Assert.Equal(FeatureRoot, rootArgs.GetProperty("featureRootPath").GetString());
        Assert.Equal(
            JsonSerializer.SerializeToElement(removeCalls[0].Args).GetProperty("featureStorageRoot").GetString(),
            rootArgs.GetProperty("featureStorageRoot").GetString());
        Assert.NotEqual(JsonValueKind.Null, rootArgs.GetProperty("featureStorageRoot").ValueKind);
    }

    private static IEnumerable<string?> FolderPaths(object args) =>
        JsonSerializer.SerializeToElement(args).TryGetProperty("repositoryFolderPaths", out var paths) && paths.ValueKind == JsonValueKind.Array
            ? paths.EnumerateArray().Select(p => p.GetString())
            : [];

    /// <summary>
    /// Regression (measured 2026-12-26): a repository folder that no .gitignore covers made the root "uncommitted", so Roll back
    /// refused for good. The Worker leaves out the folders that the App names.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rollback_is_refused_for_a_new_file_in_the_root_and_not_for_a_folder_of_the_Feature(bool hasNote)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        var featureContextId = await SeedFeatureAsync(
            ctx,
            WorkspaceFeatureLifecycleState.NeedsRepair,
            (ctx.WorkspaceRepositoryId, FeatureRoot, WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[0], SourceWorktree, WorkspaceFeatureRepositoryState.Ready));
        RespondToRollback(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args => new WorkerCommandResponse(true,
            ctx.WorkerBridge.Calls.Any(c => c.Command == WorkerHubMethods.RemoveGitWorktree && WorktreePath(c.Args) == WorktreePath(args)) ? new { exists = false, isRegistered = false }
            : WorktreePath(args) == FeatureRoot ? (object)new { exists = true, isDirty = hasNote || !FolderPaths(args).SequenceEqual([SourceWorktree]) }
            : new { exists = true, isDirty = false }, null));

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RollbackFeatureAsync(featureContextId);

        Assert.Equal(hasNote ? "One or more repositories have uncommitted changes" : null, result.Error?.Split('.', ';', ':')[0]);
        Assert.Equal(hasNote ? 0 : 2, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.RemoveGitWorktree));
    }

    [Fact]
    public async Task Rollback_keeps_root_when_a_source_removal_failed()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        var featureContextId = await SeedFeatureAsync(
            ctx,
            WorkspaceFeatureLifecycleState.NeedsRepair,
            (ctx.WorkspaceRepositoryId, FeatureRoot, WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[0], SourceWorktree, WorkspaceFeatureRepositoryState.Ready));
        RespondToRollback(ctx, args => WorktreePath(args) == SourceWorktree
            ? new WorkerCommandResponse(false, null, "Permission denied on graymoon-web")
            : new WorkerCommandResponse(true, new { success = true }, null));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RollbackFeatureAsync(featureContextId);

        Assert.False(result.Success);
        Assert.Contains("Permission denied", result.Error);
        Assert.Contains("Workspace repository worktree kept until all repository worktrees are removed.", result.Error);
        var removeCall = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
        Assert.Equal(SourceWorktree, WorktreePath(removeCall.Args));

        await using var read = ctx.CreateScope();
        var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.WorkspaceFeatureRepositories.AnyAsync(r =>
            r.WorkspaceFeatureContextId == featureContextId.Value && r.WorkspaceRepositoryId == ctx.WorkspaceRepositoryId));
    }

    /// <summary>git deletes ignored folders with the root, and the repository folders are ignored there.</summary>
    [Fact]
    public async Task Rollback_keeps_the_root_while_a_removed_folder_holds_files_nobody_knows()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRootAndSourceAsync(ctx);
        RespondToRollback(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args => new WorkerCommandResponse(
            true,
            WorktreePath(args) == SourceWorktree && ctx.WorkerBridge.Calls.Any(c => c.Command == WorkerHubMethods.RemoveGitWorktree)
                ? new { exists = true, isRegistered = false, isRemovalLeftover = false }
                : new { exists = true, isDirty = false, hasUpstream = true, aheadOfUpstream = 0, aheadOfDefault = 0, branch = FeatureName },
            null));

        var result = await RollbackAsync(ctx, featureContextId);

        Assert.False(result.Success);
        Assert.Contains($"{SourceRepoName}: Its folder is no longer connected to its repository", result.Error, StringComparison.Ordinal);
        Assert.EndsWith("delete it yourself, and roll back again.", result.Error, StringComparison.Ordinal);
        var removeCall = Assert.Single(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
        Assert.Equal(SourceWorktree, WorktreePath(removeCall.Args));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CleanupFeatureFolder);
        Assert.Equal(2, await CountFeatureRowsAsync(ctx, featureContextId));
    }

    /// <summary>Only a list that was read says that a worktree is not registered. Without one it may be there, with its branch.</summary>
    [Theory]
    [InlineData(true, "timed out")]
    [InlineData(true, null)]
    [InlineData(false, "timed out")]
    [InlineData(false, null)]
    public async Task Rollback_keeps_the_Feature_when_the_worktrees_could_not_be_listed(bool isTheRoot, string? error)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        WorkspaceFeatureContextId featureContextId;
        if (isTheRoot)
        {
            featureContextId = await SeedRootAndSourceAsync(ctx);
        }
        else
        {
            featureContextId = await SeedFeatureAsync(
                ctx, WorkspaceFeatureLifecycleState.NeedsRepair, (ctx.WorkspaceRepositoryId, FeatureRoot + @"\graymoon-api", WorkspaceFeatureRepositoryState.Ready));
        }

        RespondToRollback(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));
        var lists = 0;
        var good = new object[]
        {
            new { worktreePath = FeatureRoot, branchName = FeatureName, isBare = false },
            new { worktreePath = SourceWorktree, branchName = FeatureName, isBare = false },
        };
        // The root is asked about last.
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, _ =>
            ++lists == 1 && isTheRoot ? new WorkerCommandResponse(true, new { worktrees = good }, null)
            : error is null ? new WorkerCommandResponse(true, new { success = true }, null)
            : new WorkerCommandResponse(false, null, error));

        var result = await RollbackAsync(ctx, featureContextId);

        Assert.False(result.Success);
        Assert.Equal(FeatureRepositoryOperationOutcome.Failed, result.Repositories[^1].Outcome);
        Assert.Contains("could not be checked", result.Error, StringComparison.Ordinal);
        Assert.Contains(error ?? "The Worker did not answer", result.Error, StringComparison.Ordinal);
        Assert.Equal(isTheRoot ? 1 : 0, ctx.WorkerBridge.Calls.Count(c => c.Command == WorkerHubMethods.RemoveGitWorktree));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.CleanupFeatureFolder);
        Assert.Equal(isTheRoot ? 2 : 1, await CountFeatureRowsAsync(ctx, featureContextId));
    }

    /// <summary>The Worker looks at the folders once more directly before git deletes the root with them.</summary>
    [Fact]
    public async Task Rollback_of_the_root_names_the_repository_folders_that_have_to_be_gone()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRootAndSourceAsync(ctx);
        RespondToRollback(ctx, args => WorktreePath(args) == SourceWorktree
            ? new WorkerCommandResponse(true, new { success = true }, null)
            : new WorkerCommandResponse(false, new { success = false, errorCode = "DisconnectedFolder", errorMessage = SourceRepoName + ": This folder is no longer connected. Check it and delete it yourself." }, "refused"));

        var result = await RollbackAsync(ctx, featureContextId);

        Assert.False(result.Success);
        Assert.Equal(SourceRepoName + ": This folder is no longer connected. Check it and delete it yourself. Then roll back again.", result.Error);
        var removals = ctx.WorkerBridge.Calls.Where(c => c.Command == WorkerHubMethods.RemoveGitWorktree).Select(c => JsonSerializer.SerializeToElement(c.Args)).ToList();
        Assert.Equal(JsonValueKind.Null, removals[0].GetProperty("repositoryFolderPaths").ValueKind);
        Assert.Equal([SourceWorktree], removals[1].GetProperty("repositoryFolderPaths").EnumerateArray().Select(p => p.GetString()!));
        Assert.Equal(2, await CountFeatureRowsAsync(ctx, featureContextId));
    }

    [Theory]
    [InlineData("NestedRepository")]
    [InlineData("OperationInProgress")]
    [InlineData("UnpreservedCommits")]
    [InlineData("ChangedSinceReview")]
    [InlineData("DisconnectedFolder")]
    [InlineData("WorktreeMoved")]
    [InlineData("DriveNotConnected")]
    [InlineData("WorktreeUnreadable")]
    [InlineData("AKindThisAppDoesNotKnow", false)]
    public async Task Rollback_says_that_Roll_back_comes_next(string kind, bool isKnown = true)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedRootAndSourceAsync(ctx);
        RespondToRollback(ctx, _ => new WorkerCommandResponse(false, new { success = false, errorCode = kind, failureKind = kind }, "Look at the folder."));

        var result = await RollbackAsync(ctx, featureContextId);

        Assert.False(result.Success);
        Assert.StartsWith(isKnown ? "Look at the folder. Then roll back again." : "Look at the folder. Workspace", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == "DeleteBranch");
    }

    [Fact]
    public async Task Create_shows_the_place_a_worktree_was_moved_to_as_the_Worker_says_it()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedWorkspaceRepositoryAsync(ctx);
        await RespondToCreate(ctx, "graymoon-api");
        const string moved = "The worktree folder 'web' is now at 'web-old' and still uses the entry git has for the old place, so nothing was changed. Move it back, then try again.";
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, _ => new WorkerCommandResponse(false, new { success = false, errorCode = "WorktreeMoved", errorMessage = moved }, moved));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.CreateFeatureAsync(ctx.WorkspaceId, FeatureName, WorkspaceFeatureBaseKindApplication.CurrentWorkspace);

        Assert.False(result.Success);
        Assert.Equal(moved, Assert.Single((await ops.GetFeatureStatusAsync(result.ContextId!.Value))!.Repositories).LastError);
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == WorkerHubMethods.RemoveGitWorktree);
    }

    /// <summary>The Feature is gone after it, so this is the last time anyone hears about the branch.</summary>
    [Theory]
    [InlineData("kept", "Its local branch 'feat-two-phase' was kept. not fully merged")]
    [InlineData("no answer", "Whether its local branch 'feat-two-phase' was deleted could not be checked. The Worker did not answer.")]
    [InlineData("already gone", null)]
    [InlineData("removed by a roll back whose answer was lost", "The worktree was already gone. Its local branch 'feat-two-phase' was not deleted. Delete it yourself if you no longer need it.")]
    [InlineData("never made", null)]
    public async Task Rollback_names_the_local_branch_it_did_not_delete(string what, string? said)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var path = FeatureRoot + @"\graymoon-api";
        var featureContextId = await SeedFeatureAsync(
            ctx, WorkspaceFeatureLifecycleState.NeedsRepair, (ctx.WorkspaceRepositoryId, path, WorkspaceFeatureRepositoryState.Ready));
        RespondToRollback(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));
        ctx.WorkerBridge.Respond("DeleteBranch", _ => what switch
        {
            "kept" => new WorkerCommandResponse(false, new { success = false, failureKind = "NotFullyMerged", errorMessage = "not fully merged" }, "not fully merged"),
            "already gone" => new WorkerCommandResponse(false, new { success = false, failureKind = "NotFound", errorMessage = "not found" }, "not found"),
            _ => new WorkerCommandResponse(false, null, "Worker not connected"),
        });
        if (said is null || what.StartsWith("removed", StringComparison.Ordinal))
        {
            if (what != "already gone")
                ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, new { worktrees = Array.Empty<object>() });
        }

        if (what.StartsWith("removed", StringComparison.Ordinal))
        {
            await using var seed = ctx.CreateScope();
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            db.RepositoryBranches.Add(new RepositoryBranch { WorkspaceRepositoryId = ctx.WorkspaceRepositoryId, BranchName = FeatureName });
            await db.SaveChangesAsync();
        }

        var result = await RollbackAsync(ctx, featureContextId);

        Assert.True(result.Success, result.Error);
        var row = Assert.Single(result.Repositories);
        Assert.Equal(said is null ? null : FeatureName, row.KeptBranch);
        if (said is not null)
            Assert.Equal(said, row.Message);
    }

    /// <summary>The branch is deleted by the path of the Workspace. Without that path nobody deletes it, and nobody asks again.</summary>
    [Fact]
    public async Task Rollback_names_the_local_branch_when_the_Workspace_paths_could_not_be_read()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync(configureServices: services => services.AddScoped<IWorkspaceContextPathResolver>(
            sp => new NoWorkerArgs(ActivatorUtilities.CreateInstance<WorkspaceContextPathResolver>(sp))));
        var featureContextId = await SeedFeatureAsync(
            ctx, WorkspaceFeatureLifecycleState.NeedsRepair, (ctx.WorkspaceRepositoryId, FeatureRoot + @"\graymoon-api", WorkspaceFeatureRepositoryState.Ready));
        RespondToRollback(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));

        var result = await RollbackAsync(ctx, featureContextId);

        Assert.True(result.Success, result.Error);
        var row = Assert.Single(result.Repositories);
        Assert.Equal(
            (FeatureName, "Its local branch 'feat-two-phase' was not deleted, because the folder of the Workspace could not be determined. Delete it yourself if you no longer need it."),
            (row.KeptBranch, row.Message));
        Assert.DoesNotContain(ctx.WorkerBridge.Calls, c => c.Command == "DeleteBranch");
    }

    private sealed class NoWorkerArgs(IWorkspaceContextPathResolver inner) : IWorkspaceContextPathResolver
    {
        public Task<string> GetContextRootAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
            => inner.GetContextRootAsync(contextId, cancellationToken);

        public Task<string> GetRepositoryPathAsync(WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default)
            => inner.GetRepositoryPathAsync(contextId, workspaceRepositoryId, cancellationToken);

        public Task<WorkerWorkspaceArgs> GetWorkerArgsAsync(WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("No root path.");
    }

    private static async Task<WorkspaceFeatureContextId> SeedRootAndSourceAsync(SyncStateTestContext ctx)
    {
        await SeedWorkspaceRepositoryAsync(ctx);
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        return await SeedFeatureAsync(
            ctx,
            WorkspaceFeatureLifecycleState.NeedsRepair,
            (ctx.WorkspaceRepositoryId, FeatureRoot, WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[0], SourceWorktree, WorkspaceFeatureRepositoryState.Ready));
    }

    private static async Task<RollbackFeatureResult> RollbackAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId featureContextId)
    {
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RollbackFeatureAsync(featureContextId);
    }

    private static async Task<int> CountFeatureRowsAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId featureContextId)
    {
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceFeatureRepositories
            .CountAsync(r => r.WorkspaceFeatureContextId == featureContextId.Value);
    }

    [Fact]
    public async Task Rollback_without_workspace_repository_behaves_exactly_as_before()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var sourceIds = await AddSourceRepositoriesAsync(ctx, SourceRepoName);
        var featureContextId = await SeedFeatureAsync(
            ctx,
            WorkspaceFeatureLifecycleState.NeedsRepair,
            (ctx.WorkspaceRepositoryId, FeatureRoot + @"\graymoon-api", WorkspaceFeatureRepositoryState.Ready),
            (sourceIds[0], SourceWorktree, WorkspaceFeatureRepositoryState.Ready));
        RespondToRollback(ctx, _ => new WorkerCommandResponse(true, new { success = true }, null));

        await using var scope = ctx.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
        var featureRoot = await resolver.GetContextRootAsync(featureContextId);
        var result = await ops.RollbackFeatureAsync(featureContextId);
        Assert.True(result.Success, result.Error);

        var mutating = ctx.WorkerBridge.Calls
            .Where(c => c.Command is WorkerHubMethods.RemoveGitWorktree or "DeleteBranch")
            .ToList();
        Assert.Equal(
            new[]
            {
                WorkerHubMethods.RemoveGitWorktree, "DeleteBranch",
                WorkerHubMethods.RemoveGitWorktree, "DeleteBranch",
            },
            mutating.Select(c => c.Command).ToArray());
        Assert.Equal(FeatureRoot + @"\graymoon-api", WorktreePath(mutating[0].Args));
        Assert.Equal(SourceWorktree, WorktreePath(mutating[2].Args));
        Assert.All(
            mutating.Where(c => c.Command == WorkerHubMethods.RemoveGitWorktree),
            c => Assert.Equal(featureRoot, JsonSerializer.SerializeToElement(c.Args).GetProperty("featureRootPath").GetString()));
    }

    private static void RespondToRollback(SyncStateTestContext ctx, Func<object, WorkerCommandResponse> removeHandler)
    {
        RespondToInspect(ctx, removeHandler, new
        {
            exists = true,
            isDirty = false,
            hasUpstream = true,
            aheadOfUpstream = 0,
            aheadOfDefault = 0,
            branch = FeatureName,
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.ListGitWorktrees, args =>
        {
            var main = JsonSerializer.SerializeToElement(args).GetProperty("mainRepositoryPath").GetString() ?? "";
            return new WorkerCommandResponse(true, new
            {
                worktrees = new object[]
                {
                    new { worktreePath = main, branchName = "main", isBare = false },
                    new { worktreePath = FeatureRoot, branchName = FeatureName, isBare = false },
                    new { worktreePath = FeatureRoot + @"\graymoon-api", branchName = FeatureName, isBare = false },
                    new { worktreePath = SourceWorktree, branchName = FeatureName, isBare = false },
                    new { worktreePath = FeatureRoot + @"\graymoon-ui", branchName = FeatureName, isBare = false },
                },
            }, null);
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, removeHandler);
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
    }

    /// <summary>What there is until <paramref name="removeHandler"/> removed the worktree; afterwards the folder is gone.</summary>
    private static void RespondToInspect(SyncStateTestContext ctx, Func<object?, WorkerCommandResponse> removeHandler, object before) =>
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, args => new WorkerCommandResponse(
            true,
            ctx.WorkerBridge.Calls.Any(c => c.Command == WorkerHubMethods.RemoveGitWorktree && WorktreePath(c.Args) == WorktreePath(args) && removeHandler(c.Args).Success)
                ? new { exists = false, isRegistered = false }
                : before,
            null));

    private static string WorktreePath(object args) =>
        JsonSerializer.SerializeToElement(args).GetProperty("worktreePath").GetString() ?? "";

    private static async Task RespondToCreate(SyncStateTestContext ctx, params string[] repositoryNames)
    {
        var commits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var branches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in repositoryNames)
        {
            commits[name] = "abc123def456abc123def456abc123def456abc1";
            branches[name] = "develop";
        }

        ctx.WorkerBridge.Respond(WorkerHubMethods.GetHeadCommits, new { commits, branches });
        await ctx.StoreHeadSnapshotAsCurrentStateAsync();
        ctx.WorkerBridge.Respond(WorkerHubMethods.CreateGitWorktree, args =>
            new WorkerCommandResponse(true, new { success = true, worktreePath = WorktreePath(args) }, null));
    }

    private static void RespondToRemove(SyncStateTestContext ctx, Func<object, WorkerCommandResponse> removeHandler)
    {
        RespondToInspect(ctx, removeHandler, new
        {
            exists = true,
            isDirty = false,
            hasUpstream = true,
            aheadOfUpstream = 0,
            aheadOfDefault = 0,
            branch = FeatureName,
            featureBranchExists = true,
            featureBranchAheadOfDefault = 0,
            featureBranchHasUpstream = true,
            featureBranchAheadOfUpstream = 0,
        });
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, removeHandler);
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
    }

    private static async Task SeedWorkspaceRepositoryAsync(SyncStateTestContext ctx) =>
        await ctx.MutateLinkAsync(link => link.Role = WorkspaceRepositoryRole.Workspace);

    private static async Task<List<int>> AddSourceRepositoriesAsync(SyncStateTestContext ctx, params string[] repositoryNames)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connectorId = await db.Repositories
            .Where(r => r.RepositoryId == ctx.RepositoryId)
            .Select(r => r.ConnectorId)
            .SingleAsync();

        var ids = new List<int>();
        foreach (var repositoryName in repositoryNames)
        {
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
                Role = WorkspaceRepositoryRole.Source,
            };
            db.WorkspaceRepositories.Add(link);
            await db.SaveChangesAsync();
            ids.Add(link.WorkspaceRepositoryId);
        }

        return ids;
    }

    private static async Task<WorkspaceFeatureContextId> SeedFeatureAsync(
        SyncStateTestContext ctx,
        WorkspaceFeatureLifecycleState lifecycle,
        params (int WorkspaceRepositoryId, string WorktreePath, WorkspaceFeatureRepositoryState State)[] rows)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
            Name = FeatureName,
            LifecycleState = lifecycle,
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

        foreach (var row in rows)
        {
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
                WorkspaceRepositoryId = row.WorkspaceRepositoryId,
                WorktreePath = row.WorktreePath,
                State = row.State,
                BaseCommitSha = "abc123",
                ParentBranchName = "main",
                CreatedAt = DateTime.UtcNow,
            });
        }

        await db.SaveChangesAsync();
        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }
}
