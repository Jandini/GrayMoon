using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Database;

/// <summary>
/// Before strict step 41 a removal that stopped left the repositories it kept in state Removing, and nothing stored what they
/// were before. No operation takes such a repository any more, so the step makes them NeedsRepair.
/// </summary>
public sealed class FeatureRemovingRowMigrationTests
{
    [Theory]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removing, null, WorkspaceFeatureRepositoryState.NeedsRepair)]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removing, """{"steps":[{"step":"worktree","status":3}]}""", WorkspaceFeatureRepositoryState.NeedsRepair)]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removing, "not json", WorkspaceFeatureRepositoryState.NeedsRepair)]
    // The state before is known, so another Remove can put it back.
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removing, "with state", WorkspaceFeatureRepositoryState.Removing)]
    // A removal that runs, or that the App stop cut off.
    [InlineData(WorkspaceFeatureLifecycleState.Removing, WorkspaceFeatureRepositoryState.Removing, null, WorkspaceFeatureRepositoryState.Removing)]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Removed, null, WorkspaceFeatureRepositoryState.Removed)]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Pending, null, WorkspaceFeatureRepositoryState.Pending)]
    [InlineData(WorkspaceFeatureLifecycleState.NeedsRepair, WorkspaceFeatureRepositoryState.Ready, null, WorkspaceFeatureRepositoryState.Ready)]
    public async Task Only_a_row_a_stopped_removal_left_behind_becomes_NeedsRepair(
        WorkspaceFeatureLifecycleState lifecycle, WorkspaceFeatureRepositoryState state, string? record, WorkspaceFeatureRepositoryState expected)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var (feature, _, linkId) = await FeatureMembershipPathTests.SeedPartialFeatureAsync(ctx, scope);
        await FeatureMembershipPathTests.SetRowAsync(ctx, feature, linkId, state);
        if (record == "with state")
            record = new FeatureRepositoryRemovalRecord().Begin(WorkspaceFeatureRepositoryState.Ready).ToJson();
        await using var db = await ctx.Resolve<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.WorkspaceFeatures.ExecuteUpdateAsync(u => u.SetProperty(f => f.LifecycleState, lifecycle));
        await db.WorkspaceFeatureRepositories.Where(r => r.WorkspaceRepositoryId == linkId)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.RemovalOutcomeJson, record).SetProperty(r => r.LastError, "The folder is in use."));

        var step = Migrations.StrictSteps.Single(s => s.Version == 41);
        await Migrations.RunStrictStepAsync(db, step.Version, step.Name, step.Action, null, NullLogger.Instance);
        await step.Action(db);

        var rows = await db.WorkspaceFeatureRepositories.AsNoTracking().ToListAsync();
        var row = rows.Single(r => r.WorkspaceRepositoryId == linkId);
        Assert.Equal((expected, record, "The folder is in use."), (row.State, row.RemovalOutcomeJson, row.LastError));
        Assert.Equal(WorkspaceFeatureRepositoryState.Ready, rows.Single(r => r.WorkspaceRepositoryId != linkId).State);
    }
}
