using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Services.WorkspaceManifest;
using GrayMoon.Common.Manifest;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Tests.Repos;

/// <summary>
/// The shared definition and this computer's settings stay apart: graymoon.json is built from the shared projection
/// only, a switch reads local then shared, and a local file GrayMoon cannot trust turns agent access off.
/// </summary>
public sealed class WorkspaceManifestLocalSettingsTests
{
    private const string SharedMcpOn = """
        {
          "version": 2,
          "workspace": { "profile": { "type": "Basic", "versioning": "None", "ci": "None" } },
          "connectors": [],
          "repositories": [],
          "mcp": true,
          "codegraph": true
        }
        """;

    private sealed record Setup(ManifestTestFixture Fixture, LocalSettingsDisk Disk, WorkspaceManifestService Service, int WorkspaceId) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }

    private static async Task<Setup> CreateAsync(string sharedContent = SharedMcpOn)
    {
        var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var disk = new LocalSettingsDisk();
        fixture.Bridge.Handler = disk.Wrap((command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { content = sharedContent }, null)
            : new WorkerCommandResponse(true, new { success = true, written = true }, null));
        return new Setup(fixture, disk, fixture.CreateService(LocalSettingsDisk.CreateService(fixture)), workspace.WorkspaceId);
    }

    private static async Task<bool> StoredMcpAsync(Setup s)
    {
        await using var db = await s.Fixture.Factory.CreateDbContextAsync();
        return await db.Workspaces.Where(w => w.WorkspaceId == s.WorkspaceId).Select(w => w.McpEnabled).SingleAsync();
    }

    [Fact]
    public async Task The_shared_definition_is_built_from_the_shared_state_and_never_carries_this_computers_lock()
    {
        await using var s = await CreateAsync();
        await using (var db = await s.Fixture.Factory.CreateDbContextAsync())
        {
            var api = await db.WorkspaceRepositories.Include(l => l.Repository).SingleAsync(l => l.Repository!.RepositoryName == "Api");
            var web = await db.WorkspaceRepositories.Include(l => l.Repository).SingleAsync(l => l.Repository!.RepositoryName == "Web");
            WorkspaceReferenceProjection.SetShared(api, false);
            WorkspaceReferenceProjection.SetLocal(api, true);
            WorkspaceReferenceProjection.SetShared(web, true);
            WorkspaceReferenceProjection.SetLocal(web, false);
            var workspace = await db.Workspaces.SingleAsync(w => w.WorkspaceId == s.WorkspaceId);
            WorkspaceReferenceProjection.SetSharedDefault(workspace, false);
            WorkspaceReferenceProjection.SetLocalDefault(workspace, true);
            await db.SaveChangesAsync();
        }

        var built = await s.Service.BuildFromDatabaseAsync(s.WorkspaceId);

        Assert.False(built.Repositories.Single(r => r.Name == "Api").Reference);
        Assert.True(built.Repositories.Single(r => r.Name == "Web").Reference);
        Assert.NotEqual(true, built.Workspace.Reference);
    }

    [Fact]
    public async Task A_shared_definition_that_cannot_be_read_is_not_replaced()
    {
        await using var s = await CreateAsync("{ \"version\": 2, \"workspace\": ");

        var result = await s.Service.WriteAuthoritativeManifestAsync(s.WorkspaceId);

        Assert.False(result.Success);
        Assert.Contains("Nothing was written", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(s.Fixture.Bridge.Sent, sent => sent.Command == WorkerHubMethods.WriteRepositoryFile);
    }

    /// <summary>
    /// The files of the Workspace root can be links to somewhere else. The Worker refuses to read them, and a file that was not read is
    /// not a missing one: nothing is written over it or through the link.
    /// </summary>
    [Fact]
    public async Task A_file_that_is_a_link_out_of_the_Workspace_is_not_taken_for_a_missing_one()
    {
        const string refusal = "The path leaves the repository through a link.";
        await using var s = await CreateAsync();
        s.Fixture.Bridge.Handler = (command, _) => command == "GetFileContents"
            ? new WorkerCommandResponse(true, new { errorMessage = refusal }, null)
            : new WorkerCommandResponse(true, new { success = true, written = true, ignored = true }, null);

        foreach (var write in new Func<Task<OperationResult>>[]
        {
            () => s.Service.WriteAuthoritativeManifestAsync(s.WorkspaceId),
            () => s.Service.WriteManagedGitIgnoreAsync(s.WorkspaceId),
            async () =>
            {
                var written = await s.Service.WriteCodeGraphConfigAsync(s.WorkspaceId);
                return new OperationResult(written.Success, written.Error);
            },
            () => s.Service.WriteVersionFilesAsync(s.WorkspaceId, expectedSha256: null),
            () => s.Service.SetCodeGraphEnabledAsync(s.WorkspaceId, true),
            () => s.Service.SetMcpLocalAsync(s.WorkspaceId, false),
        })
        {
            var result = await write();

            Assert.False(result.Success);
            Assert.Contains(refusal, result.Error, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(s.Fixture.Bridge.Sent, sent => sent.Command == WorkerHubMethods.WriteRepositoryFile);
        Assert.Equal(GrayMoon.Application.WorkspaceManifest.WorkspaceVersionFilesStatus.Unreadable, (await s.Service.CheckVersionFilesAsync(s.WorkspaceId)).Status);
    }

    [Fact]
    public async Task This_computers_off_wins_over_the_teams_on_and_reset_follows_the_team_again()
    {
        await using var s = await CreateAsync();

        Assert.True(await s.Service.GetMcpSwitchAsync(s.WorkspaceId));
        Assert.True(await StoredMcpAsync(s));

        var off = await s.Service.SetMcpLocalAsync(s.WorkspaceId, false);
        Assert.True(off.Success, off.Error);
        var setting = await s.Service.GetMcpSettingAsync(s.WorkspaceId);
        Assert.Equal(new WorkspaceEffectiveSwitch(false, WorkspaceSettingSource.Local), setting!.Effective);
        Assert.True(setting.Shared);
        Assert.False(await StoredMcpAsync(s));

        var reset = await s.Service.SetMcpLocalAsync(s.WorkspaceId, null);
        Assert.True(reset.Success, reset.Error);
        Assert.True(await s.Service.GetMcpSwitchAsync(s.WorkspaceId));
        Assert.True(await StoredMcpAsync(s));
        // Only the local file was written, never graymoon.json.
        Assert.DoesNotContain(s.Fixture.Bridge.Sent, sent => sent.Command == WorkerHubMethods.WriteRepositoryFile
            && ManifestTestFixture.ToJson(sent.Args).GetProperty("filePath").GetString() == "graymoon.json");
    }

    [Fact]
    public async Task A_local_file_that_cannot_be_trusted_turns_agent_access_off_here()
    {
        await using var s = await CreateAsync();
        Assert.True(await s.Service.GetMcpSwitchAsync(s.WorkspaceId));
        s.Disk.Content = "{ \"version\": 1, \"mcp\": tru";

        var setting = await s.Service.GetMcpSettingAsync(s.WorkspaceId);

        Assert.NotNull(setting!.LocalProblem);
        Assert.False(await StoredMcpAsync(s));
    }

    /// <summary>The team may have turned CodeGraph off in the file that nobody could read.</summary>
    [Theory]
    [InlineData(null, "{ \"version\": 2, \"codegraph\": fal")]
    [InlineData("The path leaves the repository through a link.", null)]
    public async Task A_definition_that_cannot_be_read_is_not_one_without_a_CodeGraph_switch(string? errorMessage, string? content)
    {
        await using var s = await CreateAsync();
        s.Fixture.Bridge.Handler = s.Disk.Wrap((command, _) => command switch
        {
            "GetFileContents" => new WorkerCommandResponse(true, new { content, errorMessage }, null),
            WorkerHubMethods.GetHostInfo => new WorkerCommandResponse(true, new { codeGraphVersion = "0.9.1" }, null),
            _ => new WorkerCommandResponse(true, new { success = true, written = true }, null),
        });
        var codeGraph = new GrayMoon.App.Services.Features.FeatureCodeGraphService(
            s.Service, s.Fixture.Bridge, null!, null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GrayMoon.App.Services.Features.FeatureCodeGraphService>.Instance,
            new GrayMoon.App.Services.Worker.HostInfoCache(Microsoft.Extensions.Logging.Abstractions.NullLogger<GrayMoon.App.Services.Worker.HostInfoCache>.Instance, TestCursorCli.NoChoice));

        Assert.False(await codeGraph.ShouldIndexByDefaultAsync(s.WorkspaceId));
        Assert.Contains("graymoon.json could not be read", (await s.Service.GetCodeGraphSettingAsync(s.WorkspaceId)).SharedProblem);

        // This computer's own choice needs no shared one.
        Assert.True((await s.Service.SetCodeGraphLocalAsync(s.WorkspaceId, true)).Success);
        Assert.True(await codeGraph.ShouldIndexByDefaultAsync(s.WorkspaceId));
    }

    [Fact]
    public async Task CodeGraph_turned_on_here_does_not_change_the_teams_switch()
    {
        await using var s = await CreateAsync(SharedMcpOn.Replace("\"codegraph\": true", "\"codegraph\": false", StringComparison.Ordinal));

        var result = await s.Service.SetCodeGraphLocalAsync(s.WorkspaceId, true);

        Assert.True(result.Success, result.Error);
        Assert.True(await s.Service.GetCodeGraphSwitchAsync(s.WorkspaceId));
        Assert.False(await s.Service.GetSharedCodeGraphSwitchAsync(s.WorkspaceId));
        Assert.True(s.Disk.Manifest!.CodeGraph);
    }
}
