using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// B1: removing a Feature must delete its own WorkspaceProjects, ProjectDependencies and
/// WorkspaceFileLineStatuses in the same remove operation, and must never touch another
/// Feature context's rows or the special Workspace context row (feature-context-scoping.mdc).
/// </summary>
public sealed class RemoveFeatureProjectDataTests
{
    private static object CleanInspectWorktree() => new
    {
        exists = true,
        isDirty = false,
        hasUpstream = true,
        aheadOfUpstream = 0,
        aheadOfDefault = 0,
        // Both tests in this file remove only the "feat-remove" context (never "feat-keep", which is
        // never analysed or removed here), so the checked-out branch matches it, not drifted.
        branch = "feat-remove",
        featureBranchExists = true,
        featureBranchAheadOfDefault = 0,
        featureBranchHasUpstream = true,
        featureBranchAheadOfUpstream = 0,
    };

    private static object SyncResponse() => new
    {
        success = true,
        version = "2.0.0",
        branch = "main",
        defaultBranch = "main",
        outgoingCommits = 0,
        incomingCommits = 0,
        defaultBranchBehind = 0,
        defaultBranchAhead = 0,
        hasUpstream = true,
        upstreamProbed = true,
        localBranches = new[] { "main" },
        remoteBranches = new[] { "origin/main" },
        tags = Array.Empty<string>(),
        projects = Array.Empty<object>(),
    };

    /// <summary>
    /// Worker responses for removing a Feature. Removal no longer refreshes the Workspace, so the
    /// Sync and file-version responses are not part of this test.
    /// </summary>
    private static void RespondCleanRemoval(SyncStateTestContext ctx)
    {
        ctx.WorkerBridge.Respond(WorkerHubMethods.InspectWorktree, CleanInspectWorktree());
        ctx.WorkerBridge.Respond(WorkerHubMethods.RemoveGitWorktree, new { success = true });
        ctx.WorkerBridge.Respond("DeleteBranch", new { success = true });
        ctx.WorkerBridge.Respond("SyncRepository", SyncResponse());
        ctx.WorkerBridge.Respond("CheckFileVersions", new { success = true, files = Array.Empty<object>() });
    }

    [Fact]
    public async Task Remove_deletes_only_the_removed_contexts_project_data()
    {
        // Seed two Feature contexts, each with its own WorkspaceProjects, a ProjectDependency and a
        // WorkspaceFileLineStatus row. Removing one Feature must delete only its own rows and leave
        // the other Feature context's rows byte-for-byte untouched, and must never remove the special
        // Workspace context row itself.
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var keepFeatureContextId = await SeedFeatureContextAsync(ctx, "feat-keep");
        var removeFeatureContextId = await SeedFeatureContextAsync(ctx, "feat-remove");
        var specialContextId = await ctx.GetSpecialContextIdAsync();

        await using (var scope = ctx.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SeedProjectDataAsync(db, ctx.WorkspaceId, ctx.RepositoryId, keepFeatureContextId.Value, "keep");
            await SeedProjectDataAsync(db, ctx.WorkspaceId, ctx.RepositoryId, removeFeatureContextId.Value, "remove");
        }

        RespondCleanRemoval(ctx);

        await using var opScope = ctx.CreateScope();
        var ops = opScope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            removeFeatureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);

        await using var readScope = ctx.CreateScope();
        var readDb = readScope.ServiceProvider.GetRequiredService<AppDbContext>();

        await AssertContextDataGoneAsync(readDb, removeFeatureContextId.Value);
        await AssertContextDataIntactAsync(readDb, keepFeatureContextId.Value, "keep");
        // The Feature was paused until the end of the removal; the count of its pauses goes too.
        Assert.Equal(0, ((GrayMoon.App.Services.GitChanges.WorkspaceGitChangesMonitoringPause)ctx.Resolve<GrayMoon.App.Services.GitChanges.IWorkspaceGitChangesMonitoringPause>()).KeptContexts);

        var workspaceContext = await readDb.WorkspaceFeatureContexts
            .AsNoTracking()
            .SingleAsync(c => c.WorkspaceFeatureContextId == specialContextId.Value);
        Assert.Equal(WorkspaceFeatureContextKind.Workspace, workspaceContext.Kind);
    }

    [Fact]
    public async Task Remove_deletes_project_data_even_when_the_database_has_no_foreign_key_enforcement()
    {
        // Upgraded real databases may lack the physical foreign key / cascade that the current EF
        // model declares (older migrations added columns without recreating constraints). The
        // explicit delete must not depend on SQLite foreign-key cascade to do this work.
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var keepFeatureContextId = await SeedFeatureContextAsync(ctx, "feat-keep");
        var removeFeatureContextId = await SeedFeatureContextAsync(ctx, "feat-remove");

        await using (var scope = ctx.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            await SeedProjectDataAsync(db, ctx.WorkspaceId, ctx.RepositoryId, keepFeatureContextId.Value, "keep");
            await SeedProjectDataAsync(db, ctx.WorkspaceId, ctx.RepositoryId, removeFeatureContextId.Value, "remove");
        }

        RespondCleanRemoval(ctx);

        await using var opScope = ctx.CreateScope();
        var ops = opScope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>();
        var result = await ops.RemoveFeatureAsync(
            removeFeatureContextId,
            new RemoveFeatureOptions { AllowDiscardUncommitted = true, AllowForceDeleteLocalBranches = true });

        Assert.True(result.Success, result.Error);

        await using var readScope = ctx.CreateScope();
        var readDb = readScope.ServiceProvider.GetRequiredService<AppDbContext>();

        await AssertContextDataGoneAsync(readDb, removeFeatureContextId.Value);
        await AssertContextDataIntactAsync(readDb, keepFeatureContextId.Value, "keep");
    }

    /// <summary>
    /// Regression (2026-12-24): the approval to commit and push of a merged and removed Feature stayed on the Agents page
    /// until it expired, hours later. Everything open of the removed Feature ends with it; another Feature keeps its own.
    /// </summary>
    [Fact]
    public async Task Remove_ends_what_was_asked_or_approved_in_the_Feature_and_only_there()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var keptId = await SeedFeatureContextAsync(ctx, "feat-keep");
        var removedId = await SeedFeatureContextAsync(ctx, "feat-remove");
        var stores = AgentApprovalStores.Of(ctx.Resolve<IServiceProvider>());
        var kept = await stores.AskAsync(ctx.WorkspaceId, keptId.Value);
        var removed = await stores.AskAsync(ctx.WorkspaceId, removedId.Value);
        // A reader woken by the event already finds the end stored.
        WorkAuthorizationState? seen = null;
        stores.Work.Changed += () => seen = stores.Work.GetAsync(removed.ApprovedWork).GetAwaiter().GetResult()!.State;
        RespondCleanRemoval(ctx);

        await using var scope = ctx.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RemoveFeatureAsync(removedId, new RemoveFeatureOptions());

        Assert.True(result.Success, result.Error);
        Assert.Equal(AgentApprovalStores.Ended, await stores.StatesAsync(removed));
        Assert.Equal(AgentApprovalStores.AsAsked, await stores.StatesAsync(kept));
        Assert.Equal(["work", "merge", "one-time"], stores.Announced);
        Assert.Equal(WorkAuthorizationState.Closed, seen);
        Assert.Equal(kept.ApprovedWork, Assert.Single(await stores.Work.ListApprovedAsync()).AuthorizationId);
        Assert.Null(await stores.Work.FindOpenAsync(2, removedId.Value));
        Assert.False(await stores.Work.TryUseAsync(removed.ApprovedWork));

        // The run that removed its own Feature closes its authorization itself, as before.
        await stores.Merges.CloseAsync(removed.RunningMerge);
        Assert.Equal(MergeAuthorizationState.Closed, (await stores.Merges.GetAsync(removed.RunningMerge))!.State);
    }

    [Fact]
    public async Task A_removal_whose_rows_cannot_be_deleted_ends_nothing()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var contextId = await SeedFeatureContextAsync(ctx, "feat-remove");
        var stores = AgentApprovalStores.Of(ctx.Resolve<IServiceProvider>());
        var asked = await stores.AskAsync(ctx.WorkspaceId, contextId.Value);
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER keep_context BEFORE DELETE ON WorkspaceFeatureContexts BEGIN SELECT RAISE(ABORT, 'kept by the test'); END;");
        RespondCleanRemoval(ctx);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            scope.ServiceProvider.GetRequiredService<IWorkspaceFeatureOperations>().RemoveFeatureAsync(contextId, new RemoveFeatureOptions()));

        Assert.Equal(AgentApprovalStores.AsAsked, await stores.StatesAsync(asked));
        Assert.Empty(stores.Announced);
        Assert.True(await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == contextId.Value));
        // The rows of the Feature are deleted together or not at all.
        Assert.True(await db.WorkspaceFeatureRepositories.AnyAsync(r => r.WorkspaceFeatureContextId == contextId.Value));
    }

    private static async Task<WorkspaceFeatureContextId> SeedFeatureContextAsync(SyncStateTestContext ctx, string featureName)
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
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }

    private static async Task SeedProjectDataAsync(
        AppDbContext db,
        int workspaceId,
        int repositoryId,
        int contextId,
        string suffix)
    {
        var dependent = new WorkspaceProject
        {
            WorkspaceId = workspaceId,
            WorkspaceFeatureContextId = contextId,
            RepositoryId = repositoryId,
            ProjectName = $"ProjA-{suffix}",
            ProjectType = ProjectType.Library,
            ProjectFilePath = $@"src\ProjA-{suffix}\ProjA-{suffix}.csproj",
            TargetFramework = "net9.0",
        };
        var referenced = new WorkspaceProject
        {
            WorkspaceId = workspaceId,
            WorkspaceFeatureContextId = contextId,
            RepositoryId = repositoryId,
            ProjectName = $"ProjB-{suffix}",
            ProjectType = ProjectType.Library,
            ProjectFilePath = $@"src\ProjB-{suffix}\ProjB-{suffix}.csproj",
            TargetFramework = "net9.0",
        };
        db.WorkspaceProjects.Add(dependent);
        db.WorkspaceProjects.Add(referenced);
        await db.SaveChangesAsync();

        db.ProjectDependencies.Add(new ProjectDependency
        {
            DependentProjectId = dependent.ProjectId,
            ReferencedProjectId = referenced.ProjectId,
            Version = "1.0.0",
        });
        await db.SaveChangesAsync();

        db.WorkspaceFileLineStatuses.Add(new WorkspaceFileLineStatus
        {
            WorkspaceId = workspaceId,
            WorkspaceFeatureContextId = contextId,
            RepositoryId = repositoryId,
            FilePath = $"file-{suffix}.txt",
            FileName = $"file-{suffix}.txt",
            TokenName = $"token-{suffix}",
            CurrentValue = "1.0.0",
            ExpectedValue = "1.0.0",
        });
        await db.SaveChangesAsync();
    }

    private static async Task AssertContextDataGoneAsync(AppDbContext db, int contextId)
    {
        Assert.False(await db.WorkspaceProjects.AnyAsync(p => p.WorkspaceFeatureContextId == contextId));
        Assert.False(await db.WorkspaceFileLineStatuses.AnyAsync(s => s.WorkspaceFeatureContextId == contextId));
        Assert.False(await db.ProjectDependencies.AnyAsync(d =>
            d.DependentProject!.WorkspaceFeatureContextId == contextId
            || d.ReferencedProject!.WorkspaceFeatureContextId == contextId));
    }

    private static async Task AssertContextDataIntactAsync(AppDbContext db, int contextId, string suffix)
    {
        var projects = await db.WorkspaceProjects
            .AsNoTracking()
            .Where(p => p.WorkspaceFeatureContextId == contextId)
            .OrderBy(p => p.ProjectName)
            .ToListAsync();
        Assert.Equal(2, projects.Count);
        Assert.Equal($"ProjA-{suffix}", projects[0].ProjectName);
        Assert.Equal($"ProjB-{suffix}", projects[1].ProjectName);

        var projectIds = projects.Select(p => p.ProjectId).ToList();
        var dependencyCount = await db.ProjectDependencies
            .AsNoTracking()
            .CountAsync(d => projectIds.Contains(d.DependentProjectId) && projectIds.Contains(d.ReferencedProjectId));
        Assert.Equal(1, dependencyCount);

        var statuses = await db.WorkspaceFileLineStatuses
            .AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == contextId)
            .ToListAsync();
        var status = Assert.Single(statuses);
        Assert.Equal($"file-{suffix}.txt", status.FilePath);
        Assert.Equal($"token-{suffix}", status.TokenName);
    }
}
