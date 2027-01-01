using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GrayMoon.App.Tests.Features;

/// <summary>What the state of a Feature row says about membership, for one repository and for the lists.</summary>
public sealed class FeatureMembershipTests
{
    /// <summary>Row state (null: no row), the answer, in Members, in WithHistory, in BlocksPublishing.</summary>
    public static readonly TheoryData<WorkspaceFeatureRepositoryState?, FeatureRepositoryMembership, bool, bool, bool> States = new()
    {
        { null, FeatureRepositoryMembership.Absent, false, false, false },
        { WorkspaceFeatureRepositoryState.Pending, FeatureRepositoryMembership.Admitting, false, false, false },
        { WorkspaceFeatureRepositoryState.Ready, FeatureRepositoryMembership.Member, true, true, false },
        { WorkspaceFeatureRepositoryState.NeedsRepair, FeatureRepositoryMembership.NeedsRepair, false, true, true },
        { WorkspaceFeatureRepositoryState.Removing, FeatureRepositoryMembership.Leaving, false, true, false },
        { WorkspaceFeatureRepositoryState.Removed, FeatureRepositoryMembership.Leaving, false, false, false },
    };

    [Theory]
    [MemberData(nameof(States))]
    public async Task The_row_state_decides(WorkspaceFeatureRepositoryState? state, FeatureRepositoryMembership membership, bool isMember, bool hasHistory, bool blocks)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, "asked");
        // Another Feature that has the repository says nothing about this one.
        var other = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, "other");
        await WorkspaceRoleTestHelpers.AddFeatureRowAsync(db, other, ctx.WorkspaceRepositoryId, @"C:\wt\other");
        if (state is { } stored)
            await FeatureMembershipPathTests.SetRowAsync(ctx, feature, ctx.WorkspaceRepositoryId, stored);

        Assert.Equal(membership, await FeatureMembership.ClassifyAsync(db, feature, ctx.WorkspaceRepositoryId, default));
        Assert.Equal(isMember, await FeatureMembership.Members(db, feature).AnyAsync());
        Assert.Equal(hasHistory, await FeatureMembership.WithHistory(db, feature).AnyAsync());
        Assert.Equal(blocks, await FeatureMembership.BlocksPublishing(db, feature).AnyAsync());

        var refusal = await FeatureMembership.RefusalAsync(db, feature, ctx.RepositoryId, default);
        Assert.Equal(isMember ? null : membership, refusal?.Membership);
        Assert.Equal(refusal?.Message, (await FeatureMembership.RefusalByLinkAsync(db, feature, ctx.WorkspaceRepositoryId, default))?.Message);
        Assert.Equal(refusal?.Message, (await FeatureMembership.RefusalByNameAsync(db, feature, "GrayMoon-API", default))?.Message, ignoreCase: true);
    }

    [Theory]
    [InlineData("v1.0.0", false)]
    [InlineData(null, true)]
    public async Task A_detached_repository_that_needs_repair_stops_no_publish(string? pinnedTag, bool isSnapshot)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var feature = await WorkspaceRoleTestHelpers.CreateFeatureContextAsync(db, ctx.WorkspaceId, "detached");
        await FeatureMembershipPathTests.SetRowAsync(ctx, feature, ctx.WorkspaceRepositoryId, WorkspaceFeatureRepositoryState.NeedsRepair);
        await db.WorkspaceFeatureRepositories.ExecuteUpdateAsync(s => s.SetProperty(r => r.PinnedTag, pinnedTag).SetProperty(r => r.IsReferenceSnapshot, isSnapshot));

        Assert.Empty(await FeatureMembership.BlocksPublishing(db, feature).ToListAsync());
    }

    [Fact]
    public async Task The_special_Workspace_context_has_every_repository_and_a_missing_context_has_none()
    {
        await using var ctx = await SyncStateTestContext.CreateAsync();
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var special = await ctx.GetSpecialContextIdAsync();

        Assert.Equal(FeatureRepositoryMembership.Member, await FeatureMembership.ClassifyAsync(db, special, ctx.WorkspaceRepositoryId, default));
        Assert.Equal([ctx.RepositoryId], await FeatureMembership.MemberRepositoryIdsAsync(db, special, default));
        Assert.Single(await FeatureMembership.WithHistory(db, special).ToListAsync());
        Assert.Empty(await FeatureMembership.BlocksPublishing(db, special).ToListAsync());
        Assert.Null(await FeatureMembership.RefusalAsync(db, special, ctx.RepositoryId, default));

        var gone = new WorkspaceFeatureContextId(987654);
        Assert.Empty(await FeatureMembership.Members(db, gone).ToListAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => FeatureMembership.RefusalAsync(db, gone, ctx.RepositoryId, default));
    }
}
