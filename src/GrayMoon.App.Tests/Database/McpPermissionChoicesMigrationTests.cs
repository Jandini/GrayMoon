using GrayMoon.App.Models.Mcp;
using GrayMoon.App.Models.Operations;
using GrayMoon.App.Services.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Database;

/// <summary>Strict step 40: every AI client set up before the three choices of Settings gets one of them.</summary>
public sealed class McpPermissionChoicesMigrationTests
{
    /// <summary>
    /// Settings has no entry for a set outside the choices and would show another one. When this fails because a choice got
    /// other values, add a migration step that moves the stored grants to them, then change the numbers here.
    /// </summary>
    [Fact]
    public void The_stored_values_of_a_choice_change_only_together_with_a_migration_step() =>
        Assert.Equal(
            [("Look only", 1, (int?)null), ("Work in Features", 51, 12), ("Work everywhere on its own", 31, null)],
            McpCapabilityPresets.All.Select(p => (p.Label, (int)p.Capabilities, (int?)p.MaxCapabilities)));

    /// <summary>An open approval for a commit alone allows nothing any more and refused the request for a push.</summary>
    [Fact]
    public async Task Open_authorizations_for_a_commit_alone_end_and_the_others_stay()
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        var grant = new McpGrant { ClientId = "claude", TokenHash = "hash", Capabilities = 3, MaxCapabilities = 12, CreatedAt = DateTime.UtcNow };
        db.Set<McpGrant>().Add(grant);
        await db.SaveChangesAsync();
        var now = DateTime.UtcNow;
        void Add(string id, int context, int capabilities, int state, DateTime expires) => db.WorkAuthorizations.Add(new WorkAuthorizationRecord
        {
            AuthorizationId = id, McpGrantId = grant.McpGrantId, WorkspaceId = 1, ContextId = context, Capabilities = capabilities, State = state,
            RequestedAt = now.AddHours(-2), ExpiresAt = expires,
        });
        Add("commit pending", 11, 4, 0, now.AddDays(1));
        Add("commit approved", 12, 4, 1, now.AddDays(1));
        Add("push approved", 13, 12, 1, now.AddDays(1));
        Add("commit expired", 14, 4, 1, now.AddDays(-1));
        Add("commit denied", 15, 4, 2, now.AddDays(1));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await Migrations.MigrateMcpPermissionChoicesAsync(db);

        var rows = await db.WorkAuthorizations.AsNoTracking().ToDictionaryAsync(a => a.AuthorizationId);
        Assert.Equal((4, 4, 1, 1, 2), (rows["commit pending"].State, rows["commit approved"].State, rows["push approved"].State, rows["commit expired"].State, rows["commit denied"].State));
        Assert.InRange(rows["commit approved"].DecidedAt!.Value, now.AddMinutes(-1), now.AddMinutes(5));
        Assert.Null(rows["push approved"].DecidedAt);
    }

    /// <summary>The six earlier permissions, with and without what a client could ask for, and the three choices themselves.</summary>
    [Theory]
    [InlineData(1, null, "Look only")]
    [InlineData(1, 0, "Look only")]
    [InlineData(1, 12, "Work in Features")]
    [InlineData(3, null, "Work in Features")]
    [InlineData(3, 12, "Work in Features")]
    [InlineData(19, null, "Work in Features")]
    [InlineData(19, 12, "Work in Features")]
    [InlineData(7, null, "Work in Features")]
    [InlineData(7, 12, "Work in Features")]
    [InlineData(15, null, "Work everywhere on its own")]
    [InlineData(31, null, "Work everywhere on its own")]
    [InlineData(31, 12, "Work everywhere on its own")]
    [InlineData(51, 12, "Work in Features")]
    public async Task Every_earlier_permission_becomes_a_choice_that_settings_can_show(int capabilities, int? max, string choice)
    {
        await using var ctx = await GitChangesTestDbContext.CreateAsync();
        var db = ctx.DbContext;
        db.Set<McpGrant>().Add(new McpGrant
        {
            ClientId = "claude", TokenHash = "hash", Capabilities = capabilities, MaxCapabilities = max, CreatedAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA user_version = 39;");
        db.ChangeTracker.Clear();

        await Migrations.RunAllAsync(db, NullLogger.Instance, null, _ => Task.FromResult(true));

        await AssertChoiceAsync();
        await Migrations.MigrateMcpPermissionChoicesAsync(db);
        await AssertChoiceAsync();

        async Task AssertChoiceAsync()
        {
            var grant = await db.Set<McpGrant>().AsNoTracking().SingleAsync();
            var expected = McpCapabilityPresets.All.Single(p => p.Label == choice);
            Assert.Equal(((int)expected.Capabilities, (int?)expected.MaxCapabilities), (grant.Capabilities, grant.MaxCapabilities));
            Assert.Equal("hash", grant.TokenHash);
        }
    }
}
