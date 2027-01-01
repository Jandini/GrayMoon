using GrayMoon.App.Data;
using GrayMoon.App.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Database;

/// <summary>
/// Before strict step 42 a Feature creation that stopped left the repositories it did not try in state Pending. Pending now
/// means "being added, not a member", and Repair would call such a Feature Ready without them.
/// </summary>
public sealed class FeatureUntriedRowMigrationTests
{
    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Pending, WorkspaceFeatureRepositoryState.NeedsRepair)]
    // The reconciler sets these when it finds that the creation was cut off.
    [InlineData(WorkspaceFeatureLifecycleState.Creating, WorkspaceFeatureRepositoryState.Pending, WorkspaceFeatureRepositoryState.Pending)]
    [InlineData(WorkspaceFeatureLifecycleState.Ready, WorkspaceFeatureRepositoryState.Pending, WorkspaceFeatureRepositoryState.Pending)]
    [InlineData(WorkspaceFeatureLifecycleState.Removing, WorkspaceFeatureRepositoryState.Pending, WorkspaceFeatureRepositoryState.Pending)]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removing, WorkspaceFeatureRepositoryState.Removing)]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removed, WorkspaceFeatureRepositoryState.Removed)]
    public async Task Only_an_untried_row_of_a_Feature_that_needs_repair_becomes_NeedsRepair(
        WorkspaceFeatureLifecycleState lifecycle, WorkspaceFeatureRepositoryState state, WorkspaceFeatureRepositoryState expected)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, linkId) = await FeatureMembershipPathTests.SeedPartialFeatureAsync(ctx, scope);
        await FeatureMembershipPathTests.SetRowAsync(ctx, feature, linkId, state);
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.WorkspaceFeatures.ExecuteUpdateAsync(u => u.SetProperty(f => f.LifecycleState, lifecycle));

        var step = Migrations.StrictSteps.Single(s => s.Version == 42);
        await Migrations.RunStrictStepAsync(db, step.Version, step.Name, step.Action, null, NullLogger.Instance);
        await step.Action(db);

        var rows = await db.WorkspaceFeatureRepositories.AsNoTracking().ToListAsync();
        Assert.Equal(expected, rows.Single(r => r.WorkspaceRepositoryId == linkId).State);
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, rows.Single(r => r.WorkspaceRepositoryId != linkId).State);
    }
}
