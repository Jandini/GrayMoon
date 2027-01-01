using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Git;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>
/// A repository that is not a member of a Feature has no path there (R15, R16, R16a): neither a path lookup nor the
/// name route (Worker root plus repository name) may point a command at a folder the Feature does not have.
/// </summary>
[Trait("Category", "Slow")]
public sealed class FeatureMembershipPathTests
{
    [Fact]
    public async Task A_path_lookup_refuses_a_repository_the_Feature_does_not_have()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, absentLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();

        AssertAbsent(await Assert.ThrowsAsync<RepositoryNotInFeatureException>(() => resolver.GetRepositoryPathAsync(feature, absentLinkId)));
    }

    [Fact]
    public async Task A_batch_path_lookup_refuses_a_repository_the_Feature_does_not_have()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, absentLinkId) = await SeedPartialFeatureAsync(ctx, scope);
        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();

        AssertAbsent(await Assert.ThrowsAsync<RepositoryNotInFeatureException>(
            () => resolver.GetRepositoryPathsAsync(feature, [ctx.WorkspaceRepositoryId, absentLinkId])));
    }

    [Fact]
    public async Task A_sync_of_the_whole_Feature_sends_no_command_for_a_repository_it_does_not_have()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, _) = await SeedPartialFeatureAsync(ctx, scope);

        await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>().SyncAsync(ctx.WorkspaceId, feature);

        // SyncRepository clones a missing folder: for an absent repository it would make one inside the Feature.
        Assert.Equal(["graymoon-api"], CommandRepositories(ctx, "SyncRepository"));
    }

    [Fact]
    public async Task A_sync_that_names_a_repository_the_Feature_does_not_have_is_refused_before_any_command()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, absentRepositoryId, _) = await SeedPartialFeatureAsync(ctx, scope);
        ctx.WorkerBridge.Calls.Clear();

        AssertAbsent(await Assert.ThrowsAsync<RepositoryNotInFeatureException>(
            () => scope.ServiceProvider.GetRequiredService<WorkspaceGitService>().SyncAsync(ctx.WorkspaceId, feature, repositoryIds: [absentRepositoryId])));

        Assert.Empty(ctx.WorkerBridge.Calls);
    }

    [Fact]
    public async Task A_sync_of_several_repositories_takes_the_members_and_says_why_it_skipped_the_others()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, absentRepositoryId, _) = await SeedPartialFeatureAsync(ctx, scope);
        ctx.WorkerBridge.Calls.Clear();

        var results = await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>()
            .SyncAsync(ctx.WorkspaceId, feature, repositoryIds: [absentRepositoryId, ctx.RepositoryId]);

        Assert.Equal(["graymoon-api"], CommandRepositories(ctx, "SyncRepository"));
        Assert.Equal(new[] { absentRepositoryId, ctx.RepositoryId }.Order(), results.Keys.Order());
        Assert.False(results[ctx.RepositoryId].Skipped);
        Assert.True(results[absentRepositoryId].Skipped);
        Assert.Equal(AbsentMessage, results[absentRepositoryId].ErrorMessage);
        Assert.False(results[absentRepositoryId].FatalSyncFailure);
    }

    [Fact]
    public async Task A_sync_of_several_repositories_that_are_all_not_members_sends_nothing_and_says_why_for_each()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, absentRepositoryId, _) = await SeedPartialFeatureAsync(ctx, scope);
        await SetRowAsync(ctx, feature, ctx.WorkspaceRepositoryId, WorkspaceFeatureRepositoryState.Removing);
        ctx.WorkerBridge.Calls.Clear();

        var results = await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>()
            .SyncAsync(ctx.WorkspaceId, feature, repositoryIds: [absentRepositoryId, ctx.RepositoryId]);

        Assert.Empty(ctx.WorkerBridge.Calls);
        Assert.All(results.Values, r => Assert.True(r.Skipped));
        Assert.Contains("is being removed", results[ctx.RepositoryId].ErrorMessage);
    }

    /// <summary>R16a: the stored destination of a repository that is not a member goes to admission, repair and removal only.</summary>
    [Theory]
    [InlineData(WorkspaceFeatureRepositoryState.Pending, FeatureRepositoryMembership.Admitting, "FeatureRepositoryAdmitting", "is still being added to Feature 'partial'")]
    [InlineData(WorkspaceFeatureRepositoryState.NeedsRepair, FeatureRepositoryMembership.NeedsRepair, "FeatureRepositoryNeedsRepair", "of Feature 'partial' needs repair")]
    [InlineData(WorkspaceFeatureRepositoryState.Removing, FeatureRepositoryMembership.Leaving, "FeatureRepositoryLeaving", "is being removed from Feature 'partial'")]
    [InlineData(WorkspaceFeatureRepositoryState.Removed, FeatureRepositoryMembership.Leaving, "FeatureRepositoryLeaving", "is being removed from Feature 'partial'")]
    public async Task A_repository_that_is_not_ready_gives_its_state_and_no_path(
        WorkspaceFeatureRepositoryState state, FeatureRepositoryMembership membership, string code, string fact)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, repositoryId, linkId) = await SeedPartialFeatureAsync(ctx, scope);
        await SetRowAsync(ctx, feature, linkId, state);
        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
        ctx.WorkerBridge.Calls.Clear();

        var single = await Assert.ThrowsAsync<RepositoryNotInFeatureException>(() => resolver.GetRepositoryPathAsync(feature, linkId));
        var batch = await Assert.ThrowsAsync<RepositoryNotInFeatureException>(() => resolver.GetRepositoryPathsAsync(feature, [linkId]));
        var (success, error) = await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>().SyncSingleRepositoryAsync(repositoryId, ctx.WorkspaceId, feature);

        Assert.Equal((membership, code), (single.Membership, single.Code));
        Assert.Contains($"'{AbsentName}' {fact}", single.Message);
        Assert.DoesNotContain(@"C:\", single.Message);
        if (membership == FeatureRepositoryMembership.Leaving)
            Assert.Contains("remove the Feature again", single.Hint);
        Assert.Equal(single.Message, batch.Message);
        Assert.False(success);
        Assert.Equal(single.Message, error);
        Assert.Empty(ctx.WorkerBridge.Calls);
    }

    /// <summary>Repair refuses the whole Feature while any of its repositories has a removal record, so the hint names what works.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_repository_that_needs_repair_after_a_stopped_removal_says_to_remove_the_Feature_again(bool recordIsOnAnotherRepository)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, repositoryId, linkId) = await SeedPartialFeatureAsync(ctx, scope);
        await SetRowAsync(ctx, feature, linkId, WorkspaceFeatureRepositoryState.NeedsRepair);
        var recordLinkId = recordIsOnAnotherRepository ? ctx.WorkspaceRepositoryId : linkId;
        await using (var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceRepositoryId == recordLinkId)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.RemovalOutcomeJson, "{}"));
        }

        var resolver = scope.ServiceProvider.GetRequiredService<IWorkspaceContextPathResolver>();
        var single = await Assert.ThrowsAsync<RepositoryNotInFeatureException>(() => resolver.GetRepositoryPathAsync(feature, linkId));
        var batch = await Assert.ThrowsAsync<RepositoryNotInFeatureException>(() => resolver.GetRepositoryPathsAsync(feature, [linkId]));
        var (_, error) = await scope.ServiceProvider.GetRequiredService<WorkspaceGitService>().SyncSingleRepositoryAsync(repositoryId, ctx.WorkspaceId, feature);

        Assert.Equal("FeatureRepositoryNeedsRepair", single.Code);
        Assert.Contains("remove the Feature again", single.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Run Repair", single.Hint);
        Assert.Equal((single.Message, single.Message), (batch.Message, error));
    }

    /// <summary>R15: the code and the hint are data, and a text shown as it is says the same.</summary>
    private static void AssertAbsent(RepositoryNotInFeatureException refusal)
    {
        Assert.Equal(("RepositoryNotInFeature", FeatureRepositoryMembership.Absent), (refusal.Code, refusal.Membership));
        Assert.Equal(("partial", AbsentName), (refusal.FeatureName, refusal.RepositoryName));
        Assert.Contains("gm_feature_add_repositories", refusal.Hint);
        Assert.Equal(AbsentMessage, refusal.Message);
    }

    internal const string AbsentName = "absent-lib";
    internal const string AbsentMessage = "Repository 'absent-lib' is not in Feature 'partial'. Call gm_feature_add_repositories to add it.";

    /// <summary>The row of a repository in this state, with a destination stored.</summary>
    internal static async Task SetRowAsync(SyncStateTestContext ctx, WorkspaceFeatureContextId feature, int linkId, WorkspaceFeatureRepositoryState state)
    {
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.WorkspaceFeatureRepositories
            .Where(r => r.WorkspaceFeatureContextId == feature.Value && r.WorkspaceRepositoryId == linkId).ExecuteDeleteAsync();
        db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
        {
            WorkspaceFeatureContextId = feature.Value,
            WorkspaceRepositoryId = linkId,
            WorktreePath = @"C:\wt\stored",
            BaseCommitSha = "abc123",
            State = state,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>A Feature that holds the seeded repository only. A second repository of the Workspace has no row in it.</summary>
    internal static async Task<(WorkspaceFeatureContextId Feature, int AbsentRepositoryId, int AbsentLinkId)> SeedPartialFeatureAsync(SyncStateTestContext ctx, AsyncServiceScope scope)
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connector = await db.Connectors.FirstAsync();
        var absent = new Repository
        {
            ConnectorId = connector.ConnectorId,
            RepositoryName = AbsentName,
            OrgName = "acme",
            Visibility = "Public",
            CloneUrl = "https://github.com/acme/absent-lib.git",
        };
        db.Repositories.Add(absent);
        await db.SaveChangesAsync();
        var link = new WorkspaceRepositoryLink
        {
            WorkspaceId = ctx.WorkspaceId,
            RepositoryId = absent.RepositoryId,
            BranchName = "main",
            DefaultBranchName = "main",
            OutgoingCommits = 1,
            IncomingCommits = 1,
        };
        db.WorkspaceRepositories.Add(link);
        await db.SaveChangesAsync();
        var feature = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, "partial");
        await WorkspaceRoleTestHelpers.AddFeatureRowAsync(db, feature, ctx.WorkspaceRepositoryId, @"C:\Users\test\.graymoon\test-ws\features\partial\graymoon-api");
        db.ChangeTracker.Clear();
        return (feature, absent.RepositoryId, link.WorkspaceRepositoryId);
    }

    internal static List<string?> CommandRepositories(SyncStateTestContext ctx, string command) =>
        [.. ctx.WorkerBridge.Calls.Where(c => c.Command == command).Select(c => (string?)c.Args.GetType().GetProperty("repositoryName")!.GetValue(c.Args))];
}
