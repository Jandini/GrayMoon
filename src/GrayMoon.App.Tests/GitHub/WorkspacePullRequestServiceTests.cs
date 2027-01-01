using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// Characterisation tests for PR refresh. GitHub answering that there is no pull request must persist a cleared
/// row rather than leaving a stale badge behind (no answer: <see cref="PullRequestLookupFailureTests"/>).
/// </summary>
public sealed class WorkspacePullRequestServiceTests
{
    [Fact]
    public async Task Refresh_persists_a_row_for_a_repository_with_no_pull_request()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        await using var scope = ctx.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();

        await service.RefreshPullRequestsAsync(ctx.WorkspaceId, [ctx.RepositoryId], force: true);

        var persisted = await ctx.ReadPullRequestAsync();
        Assert.NotNull(persisted);
        Assert.Null(persisted!.PullRequestNumber);
    }

    [Fact]
    public async Task Persisted_lookup_reports_no_pull_request_for_a_cleared_row()
    {
        await using var ctx = await SyncStateTestContext.CreateWithoutPullRequestsAsync();
        await using var scope = ctx.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();

        await service.RefreshPullRequestsAsync(ctx.WorkspaceId, [ctx.RepositoryId], force: true);

        var byRepo = await service.GetPersistedPullRequestsForWorkspaceAsync(ctx.WorkspaceId);
        Assert.True(byRepo.TryGetValue(ctx.RepositoryId, out var pr));
        Assert.Null(pr);
    }

    [Fact]
    public async Task Context_persisted_lookup_reads_feature_table_not_workspace_table()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedFeatureWithContextPrAsync(ctx, prNumber: 42, state: "open");

        await using var scope = ctx.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();

        var workspacePrs = await service.GetPersistedPullRequestsForWorkspaceAsync(ctx.WorkspaceId);
        Assert.False(workspacePrs.ContainsKey(ctx.RepositoryId));

        var contextPrs = await service.GetPersistedPullRequestsForWorkspaceContextAsync(ctx.WorkspaceId, featureContextId.Value);
        Assert.True(contextPrs.TryGetValue(ctx.RepositoryId, out var pr));
        Assert.NotNull(pr);
        Assert.Equal(42, pr!.Number);
        Assert.Equal("open", pr.State);
    }

    [Fact]
    public async Task Empty_repository_list_is_a_no_op()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>();

        await service.RefreshPullRequestsAsync(ctx.WorkspaceId, []);

        Assert.Null(await ctx.ReadPullRequestAsync());
    }

    [Fact]
    public async Task Local_git_state_reads_counts_from_the_workspace_context_status_when_no_legacy_row_exists()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedContextStatusAsync(ctx, staged: 2, changed: 3);

        var state = await GetLocalGitStateAsync(ctx);

        Assert.True(state.HasLocalWarning);
        Assert.Equal(5, state.UncommittedChangesCount);
    }

    [Fact]
    public async Task Local_git_state_prefers_the_context_status_over_a_stale_legacy_row()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SeedLegacyStatusAsync(ctx, staged: 9, changed: 9);
        await SeedContextStatusAsync(ctx, staged: 1, changed: 0);

        var state = await GetLocalGitStateAsync(ctx);

        Assert.Equal(1, state.UncommittedChangesCount);
    }

    [Fact]
    public async Task Local_git_state_ignores_a_stale_legacy_row_when_the_context_has_no_status()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SetCommitsAsync(ctx, null, outgoing: 0, incoming: 0, hasUpstream: true);
        await SeedLegacyStatusAsync(ctx, staged: 4, changed: 4);

        var state = await GetLocalGitStateAsync(ctx);

        Assert.False(state.HasLocalWarning);
        Assert.Equal(0, state.UncommittedChangesCount);
    }

    [Fact]
    public async Task Local_git_state_ignores_feature_context_status_rows()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var featureContextId = await SeedFeatureWithContextPrAsync(ctx, prNumber: 1, state: "open");
        await SeedContextStatusAsync(ctx, staged: 7, changed: 7, featureContextId);

        var state = await GetLocalGitStateAsync(ctx);

        Assert.Equal(0, state.UncommittedChangesCount);
    }

    /// <summary>The merge dialogs of a Feature described the main checkout: its changes were a false warning, and the Feature's own were not said.</summary>
    [Fact]
    public async Task Local_git_state_is_that_of_the_context()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SetCommitsAsync(ctx, null, outgoing: 2, incoming: 4, hasUpstream: true);
        await SeedContextStatusAsync(ctx, staged: 1, changed: 7);
        var feature = await SeedFeatureWithContextPrAsync(ctx, prNumber: 1, state: "open");
        await SetCommitsAsync(ctx, feature, outgoing: 0, incoming: 3, hasUpstream: true);

        Assert.Equal(new LocalGitState(true, 8, 2, 4), await GetLocalGitStateAsync(ctx));
        Assert.Equal(new LocalGitState(true, 0, 0, 3), await GetLocalGitStateAsync(ctx, feature));

        await SeedContextStatusAsync(ctx, staged: 0, changed: 5, feature);
        await SetCommitsAsync(ctx, feature, outgoing: 6, incoming: 3, hasUpstream: false);

        Assert.Equal(new LocalGitState(true, 5, 6, 0), await GetLocalGitStateAsync(ctx, feature));
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(0, 2)]
    public async Task Commits_that_only_one_side_has_are_a_local_warning(int outgoing, int incoming)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await SetCommitsAsync(ctx, null, outgoing, incoming, hasUpstream: true);

        Assert.True((await GetLocalGitStateAsync(ctx)).HasLocalWarning);
    }

    [Fact]
    public async Task Local_git_state_of_a_Feature_that_has_no_state_of_the_repository_is_not_known()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        var feature = await SeedFeatureWithContextPrAsync(ctx, prNumber: 1, state: "open");
        await using (var scope = ctx.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == feature).ExecuteDeleteAsync();

        Assert.False((await GetLocalGitStateAsync(ctx, feature)).IsKnown);
    }

    /// <summary>In the link for the main checkout, in its own row for a Feature.</summary>
    private static async Task SetCommitsAsync(SyncStateTestContext ctx, int? featureContextId, int outgoing, int incoming, bool hasUpstream)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (featureContextId is not { } contextId)
        {
            await db.WorkspaceRepositories.ExecuteUpdateAsync(s => s
                .SetProperty(r => r.OutgoingCommits, outgoing).SetProperty(r => r.IncomingCommits, incoming).SetProperty(r => r.BranchHasUpstream, hasUpstream));
            return;
        }

        var state = await db.WorkspaceRepositoryContextStates.SingleOrDefaultAsync(s => s.WorkspaceFeatureContextId == contextId);
        if (state is null)
            db.WorkspaceRepositoryContextStates.Add(state = new WorkspaceRepositoryContextState { WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = ctx.WorkspaceRepositoryId });
        (state.OutgoingCommits, state.IncomingCommits, state.BranchHasUpstream) = (outgoing, incoming, hasUpstream);
        await db.SaveChangesAsync();
    }

    private static async Task<LocalGitState> GetLocalGitStateAsync(SyncStateTestContext ctx, int? featureContextId = null)
    {
        var contextId = featureContextId is { } id ? new WorkspaceFeatureContextId(id) : await ctx.GetSpecialContextIdAsync();
        await using var scope = ctx.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>()
            .GetLocalGitStateAsync(ctx.WorkspaceId, contextId, ctx.RepositoryId);
    }

    private static async Task SeedLegacyStatusAsync(SyncStateTestContext ctx, int staged, int changed)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.WorkspaceGitRepositoryStatuses.Add(new WorkspaceGitRepositoryStatus
        {
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            StagedCount = staged,
            ChangedCount = changed,
        });
        await db.SaveChangesAsync();
    }

    private static async Task SeedContextStatusAsync(
        SyncStateTestContext ctx, int staged, int changed, WorkspaceFeatureContextId? contextId = null)
    {
        var id = contextId ?? await ctx.GetSpecialContextIdAsync();
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
        {
            WorkspaceFeatureContextId = id.Value,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            StagedCount = staged,
            ChangedCount = changed,
            WorkerScannedAt = DateTimeOffset.UtcNow,
            PersistedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<WorkspaceFeatureContextId> SeedFeatureWithContextPrAsync(
        SyncStateTestContext ctx, int prNumber, string state)
    {
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var feature = new WorkspaceFeature
        {
            WorkspaceId = ctx.WorkspaceId,
            Name = "feat-pr-lookup",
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

        db.WorkspaceRepositoryContextPullRequests.Add(new WorkspaceRepositoryContextPullRequest
        {
            WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
            WorkspaceRepositoryId = ctx.WorkspaceRepositoryId,
            PullRequestNumber = prNumber,
            State = state,
            LastCheckedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();

        return new WorkspaceFeatureContextId(context.WorkspaceFeatureContextId);
    }
}
