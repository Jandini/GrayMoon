using System.Text.Json;
using GrayMoon.Abstractions.Worker;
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
/// "Let AI agents use GrayMoon" per Workspace: the client project files (only the graymoon entry is GrayMoon's, no
/// token ever), the <c>mcp</c> switch of graymoon.json and this computer's copy of it, and the context files.
/// </summary>
public sealed class McpClientSetupTests
{
    private static McpClientConfigFile File(string clientId) => McpClientConfigFiles.All.Single(f => f.ClientId == clientId);

    [Theory]
    [InlineData("claude", "\"type\": \"http\"", "Bearer ${GRAYMOON_MCP_TOKEN_CLAUDE}")]
    [InlineData("cursor", "\"url\": \"http://127.0.0.1:8384/mcp\"", "Bearer ${env:GRAYMOON_MCP_TOKEN_CURSOR}")]

    public void A_new_json_file_holds_only_the_graymoon_entry_with_the_variable_name_and_a_repeat_changes_nothing(string clientId, string expectedUrl, string expectedHeader)
    {
        var created = McpClientConfigFiles.Apply(File(clientId), null, enabled: true);

        Assert.Null(created.Error);
        Assert.Contains(expectedUrl, created.Content);
        Assert.Contains(expectedHeader, created.Content);
        Assert.DoesNotContain("gmcp_", created.Content);
        Assert.Same(McpClientConfigFiles.Merge.Unchanged, McpClientConfigFiles.Apply(File(clientId), created.Content, enabled: true));
        Assert.True(McpClientConfigFiles.IsCurrent(File(clientId), created.Content));
    }

    [Fact]
    public void A_json_file_keeps_everything_else_and_turning_off_removes_only_the_graymoon_entry()
    {
        const string existing = "{\r\n  \"mcpServers\": {\r\n    \"other\": { \"command\": \"other-server\" }\r\n  },\r\n  \"theme\": \"dark\"\r\n}\r\n";

        var on = McpClientConfigFiles.Apply(File("claude"), existing, enabled: true).Content!;
        var off = McpClientConfigFiles.Apply(File("claude"), on, enabled: false).Content!;

        using var onJson = JsonDocument.Parse(on);
        Assert.Equal("other-server", onJson.RootElement.GetProperty("mcpServers").GetProperty("other").GetProperty("command").GetString());
        Assert.True(onJson.RootElement.GetProperty("mcpServers").TryGetProperty("graymoon", out _));
        Assert.Equal("dark", onJson.RootElement.GetProperty("theme").GetString());
        Assert.Contains("\r\n", on);

        using var offJson = JsonDocument.Parse(off);
        Assert.False(offJson.RootElement.GetProperty("mcpServers").TryGetProperty("graymoon", out _));
        Assert.True(offJson.RootElement.GetProperty("mcpServers").TryGetProperty("other", out _));
        Assert.Same(McpClientConfigFiles.Merge.Unchanged, McpClientConfigFiles.Apply(File("claude"), null, enabled: false));
    }

    [Theory]
    [InlineData("{ // a comment\n \"mcpServers\": {} }")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{ \"mcpServers\": [] }")]
    public void A_json_file_graymoon_cannot_read_safely_is_never_rewritten(string existing)
    {
        var merge = McpClientConfigFiles.Apply(File("cursor"), existing, enabled: true);

        Assert.Null(merge.Content);
        Assert.NotNull(merge.Error);
    }

    [Fact]
    public void The_codex_table_is_appended_replaced_in_place_and_removed_without_touching_other_tables()
    {
        const string existing = "model = \"example\"\n\n[mcp_servers.other]\ncommand = \"other-server\"\n";

        var on = McpClientConfigFiles.Apply(File("codex"), existing, enabled: true).Content!;
        Assert.Equal(existing + "\n[mcp_servers.graymoon]\nurl = \"http://127.0.0.1:8384/mcp\"\nbearer_token_env_var = \"GRAYMOON_MCP_TOKEN_CODEX\"\n", on);
        Assert.Same(McpClientConfigFiles.Merge.Unchanged, McpClientConfigFiles.Apply(File("codex"), on, enabled: true));

        const string outdated = "[mcp_servers.graymoon]\nurl = \"http://127.0.0.1:9999/mcp\"\n\n[profile]\nname = \"x\"\n";
        var replaced = McpClientConfigFiles.Apply(File("codex"), outdated, enabled: true).Content!;
        Assert.Equal("[mcp_servers.graymoon]\nurl = \"http://127.0.0.1:8384/mcp\"\nbearer_token_env_var = \"GRAYMOON_MCP_TOKEN_CODEX\"\n\n[profile]\nname = \"x\"\n", replaced);

        var off = McpClientConfigFiles.Apply(File("codex"), on, enabled: false).Content!;
        Assert.Equal(existing, off);
    }

    [Theory]
    [InlineData("mcp_servers.graymoon.url = \"x\"\n")]
    [InlineData("[mcp_servers]\ngraymoon = { url = \"x\" }\n")]
    [InlineData("[mcp_servers.graymoon.tools.x]\napproval = \"y\"\n")]
    [InlineData("[mcp_servers.graymoon]\nurl = \"a\"\n[mcp_servers.graymoon]\nurl = \"b\"\n")]
    public void A_codex_file_that_names_graymoon_another_way_is_left_alone(string existing)
    {
        var merge = McpClientConfigFiles.Apply(File("codex"), existing, enabled: true);

        Assert.Null(merge.Content);
        Assert.NotNull(merge.Error);
    }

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

        public async Task<bool> StoredAgentSkillsAsync()
        {
            await using var db = new AppDbContext(Fixture.Options);
            return (await db.Workspaces.SingleAsync(w => w.WorkspaceId == Workspace.WorkspaceId)).AgentSkillsEnabled;
        }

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

    private static async Task<Harness> CreateAsync(bool withSkills = false)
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
                fixture.Bridge, access, fixture.Factory, NullLogger<McpWorkspaceSetup>.Instance,
                withSkills ? CreateSkills(fixture) : null),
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

    private static GrayMoon.App.Services.AgentSkills.WorkspaceAgentSkillsService CreateSkills(ManifestTestFixture fixture)
    {
        var runner = new GrayMoon.App.Services.Jobs.WorkspaceOperationRunner(NullLogger<GrayMoon.App.Services.Jobs.WorkspaceOperationRunner>.Instance);
        var coordinator = new GrayMoon.App.Services.Jobs.OperationCoordinator(runner, TimeProvider.System, NullLogger<GrayMoon.App.Services.Jobs.OperationCoordinator>.Instance);
        return new GrayMoon.App.Services.AgentSkills.WorkspaceAgentSkillsService(fixture.Factory, new FakeWorkspacePathResolver(fixture.Factory),
            new FakeFeatureContextResolver(), fixture.Bridge, coordinator, NullLogger<GrayMoon.App.Services.AgentSkills.WorkspaceAgentSkillsService>.Instance);
    }

    private const string WorkspaceSkill = ".agents/skills/graymoon-workspace/SKILL.md";

    [Fact]
    public async Task Turning_it_on_with_agent_skills_off_sets_up_only_the_mcp_server()
    {
        await using var h = await CreateAsync(withSkills: true);

        Assert.Empty(await h.Setup.SetAgentSkillsEnabledAsync(h.Workspace.WorkspaceId, enabled: false));
        Assert.Contains("\"agentSkills\": false", h.Files["graymoon.json"]);
        Assert.False(await h.StoredAgentSkillsAsync());
        Assert.DoesNotContain(h.WrittenPaths, p => p.Contains("/skills/", StringComparison.Ordinal));

        var problems = await h.Setup.SetEnabledAsync(h.Workspace.WorkspaceId, enabled: true);

        Assert.Empty(problems);
        foreach (var file in McpClientConfigFiles.All)
            Assert.True(McpClientConfigFiles.IsCurrent(file, h.Files[file.Path]), file.Path);
        Assert.DoesNotContain(h.Files.Keys, p => p.Contains("/skills/", StringComparison.Ordinal));
        Assert.False(h.Files.ContainsKey(GrayMoon.App.Services.AgentSkills.AgentSkillsManifest.FilePath));
        Assert.Contains("\"agentSkills\": false", h.Files["graymoon.json"]);
        Assert.False((await h.Setup.GetStatusAsync(h.Workspace.WorkspaceId)).AgentSkills);
    }

    [Fact]
    public async Task Turning_it_on_writes_no_skill_and_turning_agent_skills_off_removes_the_untouched_legacy_copies()
    {
        await using var h = await CreateAsync(withSkills: true);
        Assert.Empty(await h.Setup.SetEnabledAsync(h.Workspace.WorkspaceId, enabled: true));
        // GrayMoon Desktop installs the skills per user: the Workspace repository gets none.
        Assert.DoesNotContain(h.WrittenPaths, p => p.Contains("/skills/", StringComparison.Ordinal));
        Assert.True((await h.Setup.GetStatusAsync(h.Workspace.WorkspaceId)).AgentSkills);

        // The copies an older GrayMoon left, one of them changed by a person since.
        var legacy = GrayMoon.App.Services.AgentSkills.AgentSkillBundle.Files();
        foreach (var file in legacy)
            h.Files[file.Path] = file.Content;
        h.Files[GrayMoon.App.Services.AgentSkills.AgentSkillsManifest.FilePath] = GrayMoon.App.Services.AgentSkills.AgentSkillsManifest.Empty().Serialize(17,
            legacy.Select(f => new GrayMoon.App.Services.AgentSkills.AgentSkillsManifestEntry(f.Path, f.Template, f.Projection, f.Sha256)));
        const string changed = ".claude/skills/graymoon-changes/SKILL.md";
        h.Files[changed] = "a person's edit\n";

        // On with no user-level replacement installed: nothing is touched.
        Assert.Empty(await h.Setup.SetAgentSkillsEnabledAsync(h.Workspace.WorkspaceId, enabled: true));
        Assert.True(h.Files.ContainsKey(WorkspaceSkill));

        var off = await h.Setup.SetAgentSkillsEnabledAsync(h.Workspace.WorkspaceId, enabled: false);

        Assert.Single(off, p => p.Contains(changed, StringComparison.Ordinal));
        Assert.False(h.Files.ContainsKey(WorkspaceSkill));
        Assert.False(h.Files.ContainsKey(GrayMoon.App.Services.AgentSkills.AgentSkillsManifest.FilePath));
        Assert.Equal("a person's edit\n", h.Files[changed]);
        Assert.True(McpClientConfigFiles.IsCurrent(File("claude"), h.Files[".mcp.json"]));
        Assert.Contains("\"mcp\": true", h.Files["graymoon.json"]);
        Assert.False(await h.StoredAgentSkillsAsync());

        Assert.Empty(await h.Setup.SetAgentSkillsEnabledAsync(h.Workspace.WorkspaceId, enabled: true));
        Assert.False(h.Files.ContainsKey(WorkspaceSkill));
        Assert.Equal("a person's edit\n", h.Files[changed]);
        Assert.True(await h.StoredAgentSkillsAsync());
    }

    [Fact]
    public async Task The_agent_skills_switch_survives_a_rewrite_of_graymoon_json_and_reads_as_on_when_absent()
    {
        await using var h = await CreateAsync();
        Assert.True((await h.Setup.GetStatusAsync(h.Workspace.WorkspaceId)).AgentSkills);
        Assert.DoesNotContain("agentSkills", h.Files["graymoon.json"]);

        await h.Setup.SetAgentSkillsEnabledAsync(h.Workspace.WorkspaceId, enabled: false);
        Assert.True((await h.Manifest.WriteAuthoritativeManifestAsync(h.Workspace.WorkspaceId)).Success);

        Assert.Contains("\"agentSkills\": false", h.Files["graymoon.json"]);
        // A value pulled with graymoon.json reaches this computer's copy when the switch is read.
        h.Files["graymoon.json"] = h.Files["graymoon.json"].Replace("\"agentSkills\": false", "\"agentSkills\": true");
        await h.Setup.GetStatusAsync(h.Workspace.WorkspaceId);
        Assert.True(await h.StoredAgentSkillsAsync());
    }

    [Fact]
    public async Task Turning_it_on_writes_the_switch_every_client_file_and_the_context_file_and_enables_the_endpoint()
    {
        await using var h = await CreateAsync();
        h.Files[".mcp.json"] = "{\n  \"mcpServers\": {\n    \"other\": { \"command\": \"x\" }\n  }\n}\n";

        var problems = await h.Setup.SetEnabledAsync(h.Workspace.WorkspaceId, enabled: true);

        Assert.Empty(problems);
        Assert.Contains("\"mcp\": true", h.Files["graymoon.json"]);
        foreach (var file in McpClientConfigFiles.All)
            Assert.True(McpClientConfigFiles.IsCurrent(file, h.Files[file.Path]), file.Path);
        Assert.Contains("\"other\"", h.Files[".mcp.json"]);
        Assert.Equal("*\n", h.Files[".graymoon/.gitignore"]);
        using (var context = JsonDocument.Parse(h.Files[McpWorkspaceSetup.ContextFilePath]))
        {
            Assert.Equal(h.Workspace.WorkspaceId, context.RootElement.GetProperty("workspaceId").GetInt32());
            Assert.Equal("workspace", context.RootElement.GetProperty("kind").GetString());
        }

        Assert.DoesNotContain(h.Files.Values, v => v.Contains("gmcp_", StringComparison.Ordinal));
        Assert.True(await h.StoredSwitchAsync());
        Assert.True(h.Access.Enabled);

        var writesBefore = h.WrittenPaths.Count();
        Assert.Empty(await h.Setup.ApplyClientFilesAsync(h.Workspace.WorkspaceId, enabled: true));
        Assert.Equal(writesBefore, h.WrittenPaths.Count());
    }

    [Fact]
    public async Task Turning_it_off_removes_only_the_graymoon_entries_and_leaves_the_endpoint_alone()
    {
        await using var h = await CreateAsync();
        await h.Setup.SetEnabledAsync(h.Workspace.WorkspaceId, enabled: true);
        h.Files[".cursor/mcp.json"] = h.Files[".cursor/mcp.json"].Replace("\"mcpServers\": {", "\"mcpServers\": {\n    \"mine\": { \"url\": \"http://example.invalid\" },");

        var problems = await h.Setup.SetEnabledAsync(h.Workspace.WorkspaceId, enabled: false);

        Assert.Empty(problems);
        Assert.Contains("\"mcp\": false", h.Files["graymoon.json"]);
        Assert.DoesNotContain("graymoon", h.Files[".mcp.json"]);
        Assert.Contains("\"mine\"", h.Files[".cursor/mcp.json"]);
        Assert.DoesNotContain("mcp_servers.graymoon", h.Files[".codex/config.toml"]);
        Assert.False(await h.StoredSwitchAsync());
        Assert.True(h.Access.Enabled);
    }

    [Fact]
    public async Task A_file_left_alone_is_reported_and_the_other_clients_are_still_set_up()
    {
        await using var h = await CreateAsync();
        const string commented = "{ // mine\n \"mcpServers\": {} }";
        h.Files[".cursor/mcp.json"] = commented;

        var problems = await h.Setup.SetEnabledAsync(h.Workspace.WorkspaceId, enabled: true);

        Assert.Contains(problems, p => p.Contains(".cursor/mcp.json", StringComparison.Ordinal));
        Assert.Equal(commented, h.Files[".cursor/mcp.json"]);
        Assert.True(McpClientConfigFiles.IsCurrent(File("claude"), h.Files[".mcp.json"]));
        Assert.True(await h.StoredSwitchAsync());
    }

    [Fact]
    public async Task Without_a_worker_nothing_changes()
    {
        await using var h = await CreateAsync();
        h.Fixture.Bridge.IsWorkerConnected = false;

        var problems = await h.Setup.SetEnabledAsync(h.Workspace.WorkspaceId, enabled: true);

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
        await h.Setup.SetEnabledAsync(h.Workspace.WorkspaceId, enabled: true);

        var result = await h.Fixture.CreateService().WriteAuthoritativeManifestAsync(h.Workspace.WorkspaceId);

        Assert.True(result.Success, result.Error);
        Assert.Contains("\"mcp\": true", h.Files["graymoon.json"]);
    }

    [Fact]
    public void Settings_says_in_full_what_each_permission_allows_and_names_a_set_no_choice_has()
    {
        // The list showed only "Local changes" and the like, and people could not tell what it was for.
        var texts = McpCapabilityPresets.All.Select(p => GrayMoon.App.Components.Pages.Settings.McpPermissionText(p.Capabilities)).ToList();

        Assert.Equal(texts.Count, texts.Distinct().Count());
        Assert.All(texts, t => Assert.DoesNotContain("Also", t, StringComparison.Ordinal));
        Assert.Contains("Never commits", GrayMoon.App.Components.Pages.Settings.McpPermissionText(McpCapabilities.Default));
        Assert.StartsWith("Custom", GrayMoon.App.Components.Pages.Settings.McpPermissionText(McpCapabilities.Read | McpCapabilities.Commit));
        Assert.Equal(3, McpClients.All.Count);
        Assert.Equal(3, McpClientConfigFiles.All.Count);
    }

    [Fact]
    public void Settings_tells_a_Cursor_user_the_approval_it_needs_until_Cursor_has_connected()
    {
        // A real Cursor CLI run (step H) rejected every GrayMoon tool until the server was approved and
        // Mcp(graymoon:*) allowed; Settings showed only "Not connected yet".
        static McpGrantSummary Grant(string clientId, DateTime? lastSeen) =>
            new(1, clientId, clientId, McpCapabilities.Read, DateTime.UtcNow, null, lastSeen, null, null);

        var cursorWaiting = GrayMoon.App.Components.Pages.Settings.McpClientHelp(McpClients.Cursor, Grant("cursor", null));
        Assert.Contains("agent mcp enable graymoon", cursorWaiting);
        Assert.Contains("Mcp(graymoon:*)", cursorWaiting);

        var cursorConnected = GrayMoon.App.Components.Pages.Settings.McpClientHelp(McpClients.Cursor, Grant("cursor", DateTime.UtcNow));
        Assert.DoesNotContain("agent mcp enable", cursorConnected);

        var claudeWaiting = GrayMoon.App.Components.Pages.Settings.McpClientHelp(McpClients.Claude, Grant("claude", null));
        Assert.DoesNotContain("agent mcp enable", claudeWaiting);
        Assert.EndsWith("before the token was created.", claudeWaiting);
    }
}