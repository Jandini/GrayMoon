using System.Text.Json;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Components.Modals;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Common.Manifest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// "Let AI agents use GrayMoon" per Workspace: the <c>mcp</c> switch of graymoon.local.json and graymoon.json, this
/// computer's stored copy of it, and the context files. Connecting the clients: <see cref="McpClientConnectorTests"/>.
/// </summary>
public sealed class McpClientSetupTests
{
    [Fact]
    public void The_mcp_switch_round_trips_through_graymoon_json_and_rejects_a_value_that_is_not_a_boolean()
    {
        var file = new WorkspaceManifestFile();
        var manifest = new WorkspaceManifest(2, new WorkspaceManifestWorkspace(new WorkspaceManifestProfile("basic", "none", "none")), [], [], Mcp: true);

        var json = file.Serialize(manifest);
        Assert.Contains("\"mcp\": true", json);
        Assert.True(file.TryParse(json, out var parsed, out _));
        Assert.True(parsed!.Mcp);
        Assert.DoesNotContain("\"mcp\"", file.Serialize(manifest with { Mcp = null }));
        Assert.False(file.TryParse(json.Replace("\"mcp\": true", "\"mcp\": \"yes\""), out _, out var error));
        Assert.Contains("mcp", error);
    }

    private sealed class Harness : IAsyncDisposable
    {
        public required ManifestTestFixture Fixture { get; init; }
        public required Workspace Workspace { get; init; }
        public required McpAccessState Access { get; init; }
        public required McpWorkspaceSetup Setup { get; init; }
        public required ServiceProvider Provider { get; init; }
        public required GrayMoon.App.Services.WorkspaceManifest.WorkspaceManifestService Manifest { get; init; }
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public IEnumerable<string> WrittenPaths => Fixture.Bridge.Sent
            .Where(s => s.Command == WorkerHubMethods.WriteRepositoryFile)
            .Select(s => ManifestTestFixture.ToJson(s.Args).GetProperty("filePath").GetString()!);

        public async Task<bool> StoredSwitchAsync()
        {
            await using var db = new AppDbContext(Fixture.Options);
            return (await db.Workspaces.SingleAsync(w => w.WorkspaceId == Workspace.WorkspaceId)).McpEnabled;
        }

        public async ValueTask DisposeAsync()
        {
            await Provider.DisposeAsync();
            await Fixture.DisposeAsync();
        }
    }

    private static async Task<Harness> CreateAsync()
    {
        var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        await using (var db = new AppDbContext(fixture.Options))
        {
            db.WorkspaceFeatureContexts.Add(new WorkspaceFeatureContext { WorkspaceId = workspace.WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(fixture.Options));
        services.AddScoped<AppSettingRepository>();
        var provider = services.BuildServiceProvider();
        var access = new McpAccessState(provider.GetRequiredService<IServiceScopeFactory>());
        var manifest = fixture.CreateService();
        var harness = new Harness
        {
            Fixture = fixture,
            Workspace = workspace,
            Access = access,
            Provider = provider,
            Setup = new McpWorkspaceSetup(manifest, new FakeWorkspacePathResolver(fixture.Factory), new FakeFeatureContextResolver(),
                fixture.Bridge, access, fixture.Factory, NullLogger<McpWorkspaceSetup>.Instance),
            Manifest = manifest,
        };
        harness.Files["graymoon.json"] = new WorkspaceManifestFile().Serialize(await manifest.BuildFromDatabaseAsync(workspace.WorkspaceId));
        fixture.Bridge.Handler = (command, args) =>
        {
            var json = ManifestTestFixture.ToJson(args);
            var path = json.GetProperty("filePath").GetString()!;
            if (command == "GetFileContents")
            {
                return harness.Files.TryGetValue(path, out var content)
                    ? new WorkerCommandResponse(true, new { content }, null)
                    : new WorkerCommandResponse(true, new { errorMessage = $"File not found: {path}" }, null);
            }

            if (json.TryGetProperty("delete", out var delete) && delete.GetBoolean())
            {
                if (!harness.Files.TryGetValue(path, out var current))
                    return new WorkerCommandResponse(true, new { success = true, written = false }, null);
                var currentSha = GrayMoon.App.Services.AgentSkills.AgentSkillBundle.Hash(current);
                if (currentSha != json.GetProperty("expectedSha256").GetString())
                    return new WorkerCommandResponse(false, new { success = false, conflict = true, written = false, currentSha256 = currentSha }, "Command failed.");
                harness.Files.Remove(path);
                return new WorkerCommandResponse(true, new { success = true, written = true }, null);
            }

            // Compare and swap, as the Worker does for the skill files.
            var newContent = json.GetProperty("content").GetString()!;
            harness.Files.TryGetValue(path, out var existing);
            var existingSha = existing is null ? null : GrayMoon.App.Services.AgentSkills.AgentSkillBundle.Hash(existing);
            var mustNotExist = json.TryGetProperty("mustNotExist", out var m) && m.GetBoolean();
            var expected = json.TryGetProperty("expectedSha256", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if ((mustNotExist && existing is not null) || (expected is not null && existingSha != expected))
            {
                var same = existing == newContent;
                return new WorkerCommandResponse(same, new { success = same, conflict = !same, written = false, currentSha256 = existingSha }, same ? null : "Command failed.");
            }

            harness.Files[path] = newContent;
            return new WorkerCommandResponse(true, new { success = true, written = true }, null);
        };
        return harness;
    }

    [Fact]
    public async Task An_agentSkills_property_left_by_a_development_build_is_ignored_and_dropped_on_rewrite()
    {
        await using var h = await CreateAsync();
        h.Files["graymoon.json"] = h.Files["graymoon.json"].TrimEnd().TrimEnd('}').TrimEnd() + ",\n  \"agentSkills\": false\n}\n";
        Assert.True(new WorkspaceManifestFile().TryParse(h.Files["graymoon.json"], out _, out var error), error);

        Assert.True((await h.Manifest.WriteAuthoritativeManifestAsync(h.Workspace.WorkspaceId)).Success);

        Assert.DoesNotContain("agentSkills", h.Files["graymoon.json"]);
    }

    /// <summary>The harness with this computer's graymoon.local.json, which the plain one does not wire.</summary>
    private static McpWorkspaceSetup WithLocalSettings(Harness h, LocalSettingsDisk? disk = null)
    {
        h.Fixture.Bridge.Handler = (disk ?? new LocalSettingsDisk()).Wrap(h.Fixture.Bridge.Handler!);
        return new McpWorkspaceSetup(h.Fixture.CreateService(LocalSettingsDisk.CreateService(h.Fixture)), new FakeWorkspacePathResolver(h.Fixture.Factory),
            new FakeFeatureContextResolver(), h.Fixture.Bridge, h.Access, h.Fixture.Factory, NullLogger<McpWorkspaceSetup>.Instance);
    }

    [Fact]
    public async Task On_and_off_are_this_computers_choice_and_change_no_file_Git_tracks()
    {
        await using var h = await CreateAsync();
        var file = new WorkspaceManifestFile();
        file.TryParse(h.Files["graymoon.json"], out var manifest, out _);
        h.Files["graymoon.json"] = file.Serialize(manifest! with { Mcp = false });
        var shared = h.Files["graymoon.json"];
        var disk = new LocalSettingsDisk();
        var setup = WithLocalSettings(h, disk);

        Assert.Empty(await setup.SetLocalAsync(h.Workspace.WorkspaceId, true));

        Assert.True(WorkspaceAiAgentsSection.IsOpen(await setup.GetStatusAsync(h.Workspace.WorkspaceId)));
        Assert.True(disk.Manifest!.Mcp);
        Assert.True(await h.StoredSwitchAsync());
        Assert.True(h.Access.Enabled);
        Assert.Equal("*\n", h.Files[".graymoon/.gitignore"]);
        using (var context = JsonDocument.Parse(h.Files[McpWorkspaceSetup.ContextFilePath]))
            Assert.Equal(h.Workspace.WorkspaceId, context.RootElement.GetProperty("workspaceId").GetInt32());

        // Off is written too, although graymoon.json says the same: a later change of that file must not turn it on.
        Assert.Empty(await setup.SetLocalAsync(h.Workspace.WorkspaceId, false));
        Assert.False(disk.Manifest!.Mcp);
        Assert.False(await h.StoredSwitchAsync());

        Assert.Equal(shared, h.Files["graymoon.json"]);
        Assert.Equal([".graymoon/.gitignore", ".graymoon/context.json", "graymoon.json"], h.Files.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_setting_that_cannot_be_read_is_never_shown_as_off_or_reported_as_done()
    {
        await using var h = await CreateAsync();
        h.Files["graymoon.json"] = "{ broken";
        var setup = WithLocalSettings(h);

        var status = await setup.GetStatusAsync(h.Workspace.WorkspaceId);
        Assert.True(status.ReadFailed);
        Assert.False(WorkspaceAiAgentsSection.IsOpen(status));

        Assert.Equal([McpWorkspaceSetup.SettingUnreadableMessage], await setup.SetLocalAsync(h.Workspace.WorkspaceId, true));
    }

    [Fact]
    public async Task Without_a_worker_nothing_changes()
    {
        await using var h = await CreateAsync();
        h.Fixture.Bridge.IsWorkerConnected = false;

        var problems = await h.Setup.SetLocalAsync(h.Workspace.WorkspaceId, true);

        Assert.Single(problems);
        Assert.Empty(h.Fixture.Bridge.Sent);
        Assert.False(await h.StoredSwitchAsync());
        Assert.False(h.Access.Enabled);
    }

    [Fact]
    public async Task Reading_the_switch_brings_this_computers_copy_in_step_with_the_file_and_a_failed_read_leaves_it()
    {
        await using var h = await CreateAsync();
        var file = new WorkspaceManifestFile();
        file.TryParse(h.Files["graymoon.json"], out var manifest, out _);

        h.Files["graymoon.json"] = file.Serialize(manifest! with { Mcp = true });
        Assert.True(await h.Fixture.CreateService().GetMcpSwitchAsync(h.Workspace.WorkspaceId));
        Assert.True(await h.StoredSwitchAsync());

        var handler = h.Fixture.Bridge.Handler;
        h.Fixture.Bridge.Handler = (_, _) => new WorkerCommandResponse(false, null, "Worker busy");
        Assert.Null(await h.Fixture.CreateService().GetMcpSwitchAsync(h.Workspace.WorkspaceId));
        Assert.True(await h.StoredSwitchAsync());

        h.Fixture.Bridge.Handler = handler;
        h.Files["graymoon.json"] = file.Serialize(manifest!);
        Assert.Null(await h.Fixture.CreateService().GetMcpSwitchAsync(h.Workspace.WorkspaceId));
        Assert.False(await h.StoredSwitchAsync());
    }

    /// <summary>Gives each context its own root folder, as the real resolver does for Feature worktrees.</summary>
    private sealed class PerContextPathResolver(IDbContextFactory<AppDbContext> factory) : GrayMoon.Application.Features.IWorkspaceContextPathResolver
    {
        private readonly FakeWorkspacePathResolver _inner = new(factory);

        public Task<string> GetContextRootAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> GetRepositoryPathAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task<GrayMoon.Application.Features.WorkerWorkspaceArgs> GetWorkerArgsAsync(GrayMoon.Application.Features.WorkspaceFeatureContextId contextId, CancellationToken cancellationToken = default) =>
            (await _inner.GetWorkerArgsAsync(contextId, cancellationToken)) with { WorkspaceFolderName = $"root-{contextId.Value}" };
    }

    [Fact]
    public async Task Each_context_root_gets_its_own_context_file_and_a_feature_being_removed_gets_none()
    {
        await using var h = await CreateAsync();
        int readyId, removingId;
        await using (var db = new AppDbContext(h.Fixture.Options))
        {
            var now = DateTime.UtcNow;
            var ready = new WorkspaceFeature { WorkspaceId = h.Workspace.WorkspaceId, Name = "feature-one", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
            var removing = new WorkspaceFeature { WorkspaceId = h.Workspace.WorkspaceId, Name = "feature-two", LifecycleState = WorkspaceFeatureLifecycleState.Removing, CreatedAt = now, UpdatedAt = now };
            db.WorkspaceFeatures.AddRange(ready, removing);
            await db.SaveChangesAsync();
            var readyContext = new WorkspaceFeatureContext { WorkspaceId = h.Workspace.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = ready.WorkspaceFeatureId, CreatedAt = now };
            var removingContext = new WorkspaceFeatureContext { WorkspaceId = h.Workspace.WorkspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = removing.WorkspaceFeatureId, CreatedAt = now };
            db.WorkspaceFeatureContexts.AddRange(readyContext, removingContext);
            await db.SaveChangesAsync();
            (readyId, removingId) = (readyContext.WorkspaceFeatureContextId, removingContext.WorkspaceFeatureContextId);
        }

        var setup = new McpWorkspaceSetup(h.Fixture.CreateService(), new PerContextPathResolver(h.Fixture.Factory), new FakeFeatureContextResolver(),
            h.Fixture.Bridge, h.Access, h.Fixture.Factory, NullLogger<McpWorkspaceSetup>.Instance);

        Assert.Empty(await setup.WriteContextFilesAsync(h.Workspace.WorkspaceId));

        var written = h.Fixture.Bridge.Sent
            .Where(s => s.Command == WorkerHubMethods.WriteRepositoryFile)
            .Select(s => ManifestTestFixture.ToJson(s.Args))
            .Where(a => a.GetProperty("filePath").GetString() == McpWorkspaceSetup.ContextFilePath)
            .ToDictionary(a => a.GetProperty("workspaceName").GetString()!, a => JsonDocument.Parse(a.GetProperty("content").GetString()!).RootElement);
        Assert.Equal(2, written.Count);
        Assert.Equal("feature-one", written[$"root-{readyId}"].GetProperty("featureName").GetString());
        Assert.Equal(readyId, written[$"root-{readyId}"].GetProperty("contextId").GetInt32());
        Assert.False(written.ContainsKey($"root-{removingId}"));
    }

    [Fact]
    public async Task Rewriting_the_definition_from_the_database_keeps_the_mcp_switch()
    {
        await using var h = await CreateAsync();
        var file = new WorkspaceManifestFile();
        file.TryParse(h.Files["graymoon.json"], out var manifest, out _);
        h.Files["graymoon.json"] = file.Serialize(manifest! with { Mcp = true });

        var result = await h.Fixture.CreateService().WriteAuthoritativeManifestAsync(h.Workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"mcp\": true", h.Files["graymoon.json"]);
    }

    [Fact]
    public void Settings_says_in_full_what_each_permission_allows_and_names_a_set_no_choice_has()
    {
        // The list showed only "Local changes" and the like, and people could not tell what it was for.
        var texts = McpCapabilityPresets.All.Select(p => GrayMoon.App.Components.Pages.Settings.McpPermissionText(Granted(p.Capabilities, p.MaxCapabilities))).ToList();

        Assert.Equal(texts.Count, texts.Distinct().Count());
        Assert.All(texts, t => Assert.DoesNotContain("Also", t, StringComparison.Ordinal));
        Assert.Contains("Never commits in the main checkouts", GrayMoon.App.Components.Pages.Settings.McpPermissionText(
            Granted(McpCapabilityPresets.Recommended.Capabilities, McpCapabilityPresets.Recommended.MaxCapabilities)));
        Assert.Equal(3, McpClients.All.Count);
    }

    /// <summary>Permissions no choice has any more stay as they are, and Settings says all they allow.</summary>
    [Theory]
    [InlineData(McpCapabilities.Default, null, "pulls and creates Features", "commit")]
    [InlineData(McpCapabilities.Default | McpCapabilities.Commit, null, "commits everywhere without asking", "asks you")]
    [InlineData(McpCapabilities.Default | McpCapabilities.Destructive, McpCaller.Elevatable, "asks you once per Feature before it may commit, push and open pull requests", "without asking")]
    [InlineData(McpCapabilities.Read, McpCapabilities.Commit, "asks you once per Feature before it may commit there", "push")]
    public void Settings_names_every_part_of_permissions_from_an_earlier_version(McpCapabilities capabilities, McpCapabilities? max, string says, string neverSays)
    {
        var grant = Granted(capabilities, max);

        Assert.Null(GrayMoon.App.Components.Pages.Settings.McpPreset(grant));
        var text = GrayMoon.App.Components.Pages.Settings.McpPermissionText(grant);
        Assert.StartsWith("Set in an earlier version and kept until you choose another.", text);
        Assert.Contains(says, text);
        Assert.DoesNotContain(neverSays, text);
    }

    private static McpGrantSummary Granted(McpCapabilities capabilities, McpCapabilities? max) =>
        new(1, "claude", "Claude Code", capabilities, default, null, null, null, null, max);
}
