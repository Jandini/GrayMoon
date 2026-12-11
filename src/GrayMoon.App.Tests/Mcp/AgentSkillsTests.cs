using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.AgentSkills;
using GrayMoon.App.Services.Jobs;
using GrayMoon.App.Services.Mcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// GrayMoon's own agent skills (plan 6): the templates match the tool catalog, and the install never overwrites a
/// file a person changed, created or deleted, is a no-op when nothing changed, and trusts nothing in the manifest.
/// </summary>
public sealed partial class AgentSkillsTests
{
    [GeneratedRegex(@"\bgm_[a-z_]+\b")]
    private static partial Regex ToolName();

    [GeneratedRegex(@"`([a-z][A-Za-z0-9]*)`")]
    private static partial Regex ArgumentName();

    [GeneratedRegex(@"^---\nname: (?<name>[a-z0-9-]+)\ndescription: (?<description>[^\n]+)\nmetadata:\n  graymoon-bundle: ""(?<bundle>\d+)""\n---\n")]
    private static partial Regex Frontmatter();

    /// <summary>Output fields and words a skill may quote that are not tool arguments.</summary>
    private static readonly HashSet<string> NotArguments = ["nextAction", "coverage", "state"];

    [Fact]
    public async Task Every_template_has_standard_frontmatter_and_names_only_real_tools_and_arguments()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var scope = server.Services.CreateAsyncScope();
        var tools = McpToolCatalog.Tools(scope.ServiceProvider).Select(t => t.Definition).ToList();
        var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var arguments = tools.SelectMany(t => t.Input.Properties.Select(p => p.Name)).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            ["graymoon-changes", "graymoon-dependencies", "graymoon-feature", "graymoon-integration", "graymoon-operation-recovery", "graymoon-publish", "graymoon-workspace"],
            AgentSkillBundle.Templates.Select(t => t.Name));
        foreach (var template in AgentSkillBundle.Templates)
        {
            var front = Frontmatter().Match(template.Content);
            Assert.True(front.Success, $"{template.Name}: frontmatter");
            Assert.Equal(template.Name, front.Groups["name"].Value);
            Assert.InRange(front.Groups["description"].Value.Length, 40, 400);
            Assert.Equal(AgentSkillBundle.Version.ToString(), front.Groups["bundle"].Value);
            Assert.DoesNotContain('\r', template.Content);
            Assert.All(template.Content, c => Assert.True(c < 128, $"{template.Name}: non-ASCII character"));
            // A size budget (an estimate: about 4 characters a token), so a skill stays a short guide.
            Assert.True(template.Content.Length <= 3600, $"{template.Name}: {template.Content.Length} characters");
            Assert.DoesNotMatch(@"gmcp_|Bearer [A-Za-z0-9]|[A-Za-z0-9+/]{40,}", template.Content);

            foreach (Match tool in ToolName().Matches(template.Content))
                Assert.True(toolNames.Contains(tool.Value), $"{template.Name}: unknown tool {tool.Value}");
            foreach (Match argument in ArgumentName().Matches(template.Content))
            {
                var name = argument.Groups[1].Value;
                Assert.True(arguments.Contains(name) || NotArguments.Contains(name), $"{template.Name}: `{name}` is not an argument of any tool");
            }
        }
    }

    [Fact]
    public void The_bundle_installs_one_copy_per_verified_client_folder()
    {
        var files = AgentSkillBundle.Files();

        Assert.Equal(14, files.Count);
        Assert.Equal([".agents/skills", ".claude/skills"], AgentSkillBundle.Projections.Select(p => p.Folder));
        Assert.Equal(files.Select(f => f.Path).Order(StringComparer.Ordinal), files.Select(f => f.Path));
        Assert.All(files, f => Assert.Equal(AgentSkillBundle.Hash(f.Content), f.Sha256));
    }

    // ---- install service over a scripted Worker with compare-and-swap semantics

    private sealed class Harness : IAsyncDisposable
    {
        public required ManifestTestFixture Fixture { get; init; }
        public required Workspace Workspace { get; init; }
        public required WorkspaceAgentSkillsService Service { get; init; }
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);

        public List<string> Writes => Fixture.Bridge.Sent
            .Where(s => s.Command == WorkerHubMethods.WriteRepositoryFile)
            .Select(s => ManifestTestFixture.ToJson(s.Args).GetProperty("filePath").GetString()!)
            .ToList();

        public ValueTask DisposeAsync() => Fixture.DisposeAsync();
    }

    private static async Task<Harness> CreateAsync()
    {
        var fixture = await ManifestTestFixture.CreateAsync();
        var workspace = await fixture.SeedWorkspaceWithRootRepositoryAsync();
        var runner = new WorkspaceOperationRunner(NullLogger<WorkspaceOperationRunner>.Instance);
        var coordinator = new OperationCoordinator(runner, TimeProvider.System, NullLogger<OperationCoordinator>.Instance);
        var harness = new Harness
        {
            Fixture = fixture,
            Workspace = workspace,
            Service = new WorkspaceAgentSkillsService(fixture.Factory, new FakeWorkspacePathResolver(fixture.Factory), new FakeFeatureContextResolver(),
                fixture.Bridge, coordinator, NullLogger<WorkspaceAgentSkillsService>.Instance),
        };
        fixture.Bridge.Handler = (command, args) =>
        {
            var json = ManifestTestFixture.ToJson(args);
            var path = json.GetProperty("filePath").GetString()!;
            harness.Files.TryGetValue(path, out var current);
            if (command == "GetFileContents")
            {
                return current is not null
                    ? new WorkerCommandResponse(true, new { content = current }, null)
                    : new WorkerCommandResponse(true, new { errorMessage = $"File not found: {path}" }, null);
            }

            var content = json.GetProperty("content").GetString()!;
            var expected = json.TryGetProperty("expectedSha256", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var mustNotExist = json.TryGetProperty("mustNotExist", out var m) && m.GetBoolean();
            var currentSha = current is null ? null : AgentSkillBundle.Hash(current);
            if ((mustNotExist && current is not null) || (expected is not null && currentSha != expected))
            {
                var same = currentSha == AgentSkillBundle.Hash(content);
                return new WorkerCommandResponse(true, new { success = same, conflict = !same, written = false, currentSha256 = currentSha }, null);
            }

            harness.Files[path] = content;
            return new WorkerCommandResponse(true, new { success = true, written = current != content }, null);
        };
        return harness;
    }

    private static AgentSkillFile File(string path) => AgentSkillBundle.Files().Single(f => f.Path == path);

    private const string WorkspaceSkill = ".agents/skills/graymoon-workspace/SKILL.md";
    private const string ClaudeChanges = ".claude/skills/graymoon-changes/SKILL.md";
    private const string ClaudeFeature = ".claude/skills/graymoon-feature/SKILL.md";

    [Fact]
    public async Task A_first_install_writes_every_file_and_the_manifest_and_a_repeat_writes_nothing()
    {
        await using var h = await CreateAsync();

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Skipped);
        Assert.Null(report.Error);
        Assert.All(report.Files, f => Assert.Equal(AgentSkillFileOutcome.Installed, f.Outcome));
        foreach (var file in AgentSkillBundle.Files())
            Assert.Equal(file.Content, h.Files[file.Path]);
        var manifest = h.Files[AgentSkillsManifest.FilePath];
        Assert.DoesNotContain('\r', manifest);
        using (var json = JsonDocument.Parse(manifest))
        {
            Assert.Equal(AgentSkillBundle.Version, json.RootElement.GetProperty("bundle").GetInt32());
            Assert.Equal(14, json.RootElement.GetProperty("files").GetArrayLength());
        }

        var writes = h.Writes.Count;
        var again = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Equal(writes, h.Writes.Count);
        Assert.All(again.Files, f => Assert.Equal(AgentSkillFileOutcome.Unchanged, f.Outcome));
        Assert.Equal(manifest, h.Files[AgentSkillsManifest.FilePath]);
    }

    [Fact]
    public async Task A_new_bundle_updates_untouched_files_and_keeps_what_a_person_changed_or_deleted()
    {
        await using var h = await CreateAsync();
        const string old = "older GrayMoon skill\n";
        var oldSha = AgentSkillBundle.Hash(old);
        h.Files[WorkspaceSkill] = old;
        h.Files[ClaudeChanges] = "a person's edit\n";
        var entries = new[] { WorkspaceSkill, ClaudeChanges, ClaudeFeature }
            .Select(p => new AgentSkillsManifestEntry(p, File(p).Template, File(p).Projection, oldSha));
        h.Files[AgentSkillsManifest.FilePath] = AgentSkillsManifest.Empty().Serialize(0, entries);

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Equal(AgentSkillFileOutcome.Updated, report.Files.Single(f => f.Path == WorkspaceSkill).Outcome);
        Assert.Equal(File(WorkspaceSkill).Content, h.Files[WorkspaceSkill]);
        Assert.Equal(AgentSkillFileOutcome.KeptChanged, report.Files.Single(f => f.Path == ClaudeChanges).Outcome);
        Assert.Equal("a person's edit\n", h.Files[ClaudeChanges]);
        Assert.Equal(AgentSkillFileOutcome.Deleted, report.Files.Single(f => f.Path == ClaudeFeature).Outcome);
        Assert.False(h.Files.ContainsKey(ClaudeFeature));
        Assert.Equal(2, report.Notices().Count);

        using var json = JsonDocument.Parse(h.Files[AgentSkillsManifest.FilePath]);
        var recorded = json.RootElement.GetProperty("files").EnumerateArray()
            .ToDictionary(e => e.GetProperty("path").GetString()!, e => e.GetProperty("sha256").GetString());
        Assert.Equal(File(WorkspaceSkill).Sha256, recorded[WorkspaceSkill]);
        Assert.Equal(oldSha, recorded[ClaudeChanges]);
        Assert.Equal(oldSha, recorded[ClaudeFeature]);
    }

    [Fact]
    public async Task A_file_GrayMoon_did_not_install_is_kept_and_never_recorded_as_GrayMoons()
    {
        await using var h = await CreateAsync();
        h.Files[WorkspaceSkill] = "the owner's own graymoon-workspace skill\n";

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Equal(AgentSkillFileOutcome.KeptUnowned, report.Files.Single(f => f.Path == WorkspaceSkill).Outcome);
        Assert.Equal("the owner's own graymoon-workspace skill\n", h.Files[WorkspaceSkill]);
        Assert.DoesNotContain(WorkspaceSkill, h.Files[AgentSkillsManifest.FilePath]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    public async Task An_unreadable_manifest_writes_nothing(string manifest)
    {
        await using var h = await CreateAsync();
        h.Files[AgentSkillsManifest.FilePath] = manifest;

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.NotNull(report.Error);
        Assert.Empty(h.Writes);
    }

    [Fact]
    public async Task A_newer_bundle_is_never_downgraded()
    {
        await using var h = await CreateAsync();
        h.Files[AgentSkillsManifest.FilePath] = "{ \"version\": 1, \"bundle\": 99, \"files\": [] }";

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Equal(WorkspaceAgentSkillsService.NewerBundleMessage, report.Skipped);
        Assert.Empty(h.Writes);
    }

    [Fact]
    public async Task Manifest_entries_for_unknown_or_escaping_paths_are_kept_but_never_written_or_trusted()
    {
        await using var h = await CreateAsync();
        var sha = new string('a', 64);
        h.Files[AgentSkillsManifest.FilePath] =
            "{ \"bundle\": 1, \"owner\": \"kept\", \"files\": [ { \"path\": \"../../outside.md\", \"sha256\": \"" + sha + "\" }, { \"path\": \".agents/skills/someone-else/SKILL.md\", \"sha256\": \"" + sha + "\" } ] }";

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Error);
        Assert.DoesNotContain(h.Writes, p => p.Contains("outside") || p.Contains("someone-else"));
        var manifest = h.Files[AgentSkillsManifest.FilePath];
        Assert.Contains("../../outside.md", manifest);
        Assert.Contains("\"owner\": \"kept\"", manifest);
    }

    [Fact]
    public async Task The_release_update_installs_once_per_process_retries_a_skipped_Workspace_and_never_reads_one_that_is_off()
    {
        await using var h = await CreateAsync();
        await using var provider = new ServiceCollection()
            .AddSingleton(h.Fixture.Factory)
            .AddSingleton(h.Service)
            .BuildServiceProvider();
        var updater = new AgentSkillsUpdater(new GrayMoon.App.Services.Worker.WorkerConnectionTracker(appSemVer: null),
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentSkillsUpdater>.Instance);

        // Off: the updater reads nothing, not even graymoon.json (the switch is the stored copy).
        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Fixture.Bridge.Sent);

        await using (var db = new AppDbContext(h.Fixture.Options))
            await db.Workspaces.Where(w => w.WorkspaceId == h.Workspace.WorkspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true));
        h.Fixture.Bridge.UnavailableReason = "The Worker is updating.";
        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Fixture.Bridge.Sent);

        h.Fixture.Bridge.UnavailableReason = null;
        Assert.Equal(1, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Equal(File(WorkspaceSkill).Content, h.Files[WorkspaceSkill]);
        var sent = h.Fixture.Bridge.Sent.Count;

        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Equal(sent, h.Fixture.Bridge.Sent.Count);
    }

    [Fact]
    public async Task A_Workspace_repository_on_a_tag_gets_no_skill_file()
    {
        await using var h = await CreateAsync();
        await using (var db = new AppDbContext(h.Fixture.Options))
        {
            var context = new WorkspaceFeatureContext { WorkspaceId = h.Workspace.WorkspaceId, Kind = WorkspaceFeatureContextKind.Workspace, CreatedAt = DateTime.UtcNow };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            Assert.Equal(1, context.WorkspaceFeatureContextId);
            var link = db.WorkspaceRepositories.Single(l => l.WorkspaceId == h.Workspace.WorkspaceId && l.Role == WorkspaceRepositoryRole.Workspace);
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = context.WorkspaceFeatureContextId,
                WorkspaceRepositoryId = link.WorkspaceRepositoryId,
                CheckedOutTag = "v1.0.0",
            });
            await db.SaveChangesAsync();
        }

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Equal(WorkspaceAgentSkillsService.TagMessage, report.Skipped);
        Assert.Empty(h.Writes);
    }
}
