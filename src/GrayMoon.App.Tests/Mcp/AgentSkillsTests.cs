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
    private static readonly HashSet<string> NotArguments = ["nextAction", "coverage", "state", "readOnly", "workspaceRepository", "passed", "unknown", "none"];

    [Fact]
    public async Task Every_template_has_standard_frontmatter_and_names_only_real_tools_and_arguments()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var scope = server.Services.CreateAsyncScope();
        var tools = McpToolCatalog.Tools(scope.ServiceProvider).Select(t => t.Definition).ToList();
        var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var arguments = tools.SelectMany(t => t.Input.Properties.Select(p => p.Name)).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            ["graymoon-changes", "graymoon-ci", "graymoon-feature", "graymoon-merge", "graymoon-operation-recovery", "graymoon-publish", "graymoon-workspace"],
            AgentSkillBundle.Templates.Select(t => t.Name));
        foreach (var template in AgentSkillBundle.Templates)
        {
            var front = Frontmatter().Match(template.Content);
            Assert.True(front.Success, $"{template.Name}: frontmatter");
            Assert.Equal(template.Name, front.Groups["name"].Value);
            Assert.InRange(front.Groups["description"].Value.Length, 40, 400);
            Assert.True(int.Parse(front.Groups["bundle"].Value) <= AgentSkillBundle.Version, $"{template.Name}: bundle");
            Assert.DoesNotContain('\r', template.Content);
            Assert.All(template.Content, c => Assert.True(c < 128, $"{template.Name}: non-ASCII character"));
            // A size budget (an estimate: about 4 characters a token), so a skill stays a short guide.
            Assert.True(template.Content.Length <= 1600, $"{template.Name}: {template.Content.Length} characters");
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
    public void Workspace_and_feature_wording_triggers_the_skills_and_one_call_commits_and_pushes()
    {
        string Content(string name) => AgentSkillBundle.Templates.Single(t => t.Name == name).Content;
        string Description(string name) => Frontmatter().Match(Content(name)).Groups["description"].Value;

        Assert.Contains("\"workspace\", \"feature\" and \"workspace feature\"", Description("graymoon-workspace"));
        Assert.Contains("\"feature\"", Description("graymoon-feature"));
        Assert.Contains("\"commit workspace\"", Description("graymoon-changes"));
        Assert.Contains("\"push workspace\"", Description("graymoon-publish"));
        Assert.Contains("never loop over them with git status", Content("graymoon-changes"));
        // From the logs: agents refreshed and pushed again after every commit.
        Assert.Contains("no refresh, no second push", Content("graymoon-changes"));
        Assert.Contains("why a build failed", Description("graymoon-ci"));
    }

    /// <summary>"Wrap the workspace up" is one gm_merge call with wrap: the agent hands the whole job to GrayMoon.</summary>
    [Fact]
    public void Wrap_wording_triggers_the_merge_skill_and_the_agent_passes_only_wrap()
    {
        var content = AgentSkillBundle.Templates.Single(t => t.Name == "graymoon-merge").Content;
        var description = Frontmatter().Match(content).Groups["description"].Value;

        Assert.Contains("\"wrap the workspace (up)\"", description);
        Assert.Contains("\"wrap the feature\"", description);
        Assert.Contains("`gm_merge` with `wrap` true", content);
        Assert.Contains("Pass nothing else.", content);
        // Session report 2026-12-18, section 3: after a refused wrap the agent merged the Workspace repository alone.
        Assert.Contains("never only the Workspace repository", content);
        Assert.Contains("never wrap part of it with single merges", content);
    }

    [Fact]
    public void The_shipped_package_is_whole_and_written_for_this_MCP_tool_contract()
    {
        // The package Desktop installs is the embedded one's twin: Resources/AgentPlugin, pinned by dev/Sync-AgentPlugin.ps1.
        var folder = Path.Combine(RepositoryRoot(), "src", "GrayMoon.App", "Resources", "AgentPlugin");
        using var manifest = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(folder, "graymoon-package.json")));
        var root = manifest.RootElement;

        Assert.Equal(1, root.GetProperty("schema").GetInt32());
        Assert.Equal("graymoon", root.GetProperty("name").GetString());
        Assert.Equal(McpToolContract.Version, root.GetProperty("mcpContract").GetInt32());
        Assert.Equal(McpToolContract.Version, AgentPluginPackageInfo.McpContract);
        Assert.Matches(@"^\d+\.\d+\.\d+$", AgentPluginPackageInfo.Version);
        Assert.Equal(root.GetProperty("version").GetString(), AgentPluginPackageInfo.Version);

        var listed = root.GetProperty("files").EnumerateArray().ToDictionary(f => f.GetProperty("path").GetString()!, f => f.GetProperty("sha256").GetString()!);
        var onDisk = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
            .Where(p => p is not "graymoon-package.json" and not "source.json")
            .Order(StringComparer.Ordinal);
        Assert.Equal(listed.Keys.Order(StringComparer.Ordinal), onDisk);
        foreach (var (path, sha) in listed)
        {
            // Byte for byte: a checkout that turned LF into CRLF would fail Desktop's verification (.gitattributes).
            var bytes = System.IO.File.ReadAllBytes(Path.Combine(folder, path));
            Assert.Equal(sha, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
            Assert.DoesNotContain((byte)'\r', bytes);
        }

        Assert.All(listed.Keys.Where(p => p.StartsWith("skills/", StringComparison.Ordinal)), p => Assert.EndsWith(".md", p));
        Assert.Equal(AgentSkillBundle.Templates.Select(t => $"skills/{t.Name}/SKILL.md"),
            listed.Keys.Where(p => p.StartsWith("skills/", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.All(AgentSkillBundle.Templates, t => Assert.Equal(listed[$"skills/{t.Name}/SKILL.md"], t.Sha256));

        using var source = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(folder, "source.json")));
        Assert.Matches("^[0-9a-f]{40}$", source.RootElement.GetProperty("commit").GetString()!);
        Assert.Equal(AgentPluginPackageInfo.Version, source.RootElement.GetProperty("version").GetString());
    }

    [Fact]
    public void The_build_copies_the_package_next_to_the_App_for_GrayMoon_Desktop()
    {
        var copied = Path.Combine(AppContext.BaseDirectory, "agent-plugin");
        Assert.True(System.IO.File.Exists(Path.Combine(copied, "graymoon-package.json")), copied);
        Assert.True(System.IO.File.Exists(Path.Combine(copied, ".claude-plugin", "plugin.json")));
        Assert.False(System.IO.File.Exists(Path.Combine(copied, "source.json")));
        foreach (var template in AgentSkillBundle.Templates)
            Assert.Equal(template.Content, System.IO.File.ReadAllText(Path.Combine(copied, "skills", template.Name, "SKILL.md")));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !System.IO.File.Exists(Path.Combine(directory.FullName, "GrayMoon.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("GrayMoon.slnx not found above the test output.");
    }

    [Fact]
    public void Every_legacy_folder_has_a_user_level_replacement()
    {
        Assert.Equal([".agents/skills", ".claude/skills"], AgentSkillBundle.Projections.Select(p => p.Folder));
        Assert.Equal(["agents", "claude"], AgentSkillBundle.Projections.Select(p => p.ReplacedBy));
        Assert.Equal(14, AgentSkillBundle.Files().Count);
        Assert.All(AgentSkillBundle.Files(), f => Assert.Equal(AgentSkillBundle.Hash(f.Content), f.Sha256));
    }

    // ---- the migration over a scripted Worker with compare-and-swap semantics

    // ---- install service over a scripted Worker with compare-and-swap semantics

    private sealed class Harness : IAsyncDisposable
    {
        public required ManifestTestFixture Fixture { get; init; }
        public required Workspace Workspace { get; init; }
        public required WorkspaceAgentSkillsService Service { get; init; }
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
        public List<string> Deletes { get; } = [];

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

            var expected = json.TryGetProperty("expectedSha256", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            var currentSha = current is null ? null : AgentSkillBundle.Hash(current);
            if (json.TryGetProperty("delete", out var d) && d.GetBoolean())
            {
                // A delete carries no content, so an older Worker refuses it instead of writing an empty file.
                Assert.False(json.TryGetProperty("content", out _));
                Assert.NotNull(expected);
                if (current is null)
                    return new WorkerCommandResponse(true, new { success = true, written = false }, null);
                if (currentSha != expected)
                    // As the real Worker answers a conflict: a failed command that still carries the result.
                    return new WorkerCommandResponse(false, new { success = false, conflict = true, written = false, currentSha256 = currentSha }, "Command failed.");
                harness.Files.Remove(path);
                harness.Deletes.Add(path);
                return new WorkerCommandResponse(true, new { success = true, written = true }, null);
            }

            var content = json.GetProperty("content").GetString()!;
            var mustNotExist = json.TryGetProperty("mustNotExist", out var m) && m.GetBoolean();
            if ((mustNotExist && current is not null) || (expected is not null && currentSha != expected))
            {
                var same = currentSha == AgentSkillBundle.Hash(content);
                return new WorkerCommandResponse(same, new { success = same, conflict = !same, written = false, currentSha256 = currentSha }, same ? null : "Command failed.");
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
    private static readonly IReadOnlySet<string> Nothing = new HashSet<string>(StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> Both = new HashSet<string>(["agents", "claude"], StringComparer.Ordinal);
    private static readonly IReadOnlySet<string> ClaudeOnly = new HashSet<string>(["claude"], StringComparer.Ordinal);

    /// <summary>The Workspace as bundle 17 left it: every skill in both folders, recorded in the manifest.</summary>
    private static string SeedLegacy(Harness h, int bundle = 17)
    {
        foreach (var file in AgentSkillBundle.Files())
            h.Files[file.Path] = file.Content;
        var manifest = AgentSkillsManifest.Empty().Serialize(bundle,
            AgentSkillBundle.Files().Select(f => new AgentSkillsManifestEntry(f.Path, f.Template, f.Projection, f.Sha256)));
        h.Files[AgentSkillsManifest.FilePath] = manifest;
        return manifest;
    }

    [Fact]
    public async Task Without_a_user_level_replacement_the_migration_reads_the_manifest_and_writes_nothing()
    {
        await using var h = await CreateAsync();
        var manifest = SeedLegacy(h);

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Nothing);

        Assert.Null(report.Error);
        Assert.Empty(report.Files);
        Assert.Empty(h.Writes);
        Assert.Equal(manifest, h.Files[AgentSkillsManifest.FilePath]);
        Assert.All(AgentSkillBundle.Files(), f => Assert.Equal(f.Content, h.Files[f.Path]));
    }

    [Fact]
    public async Task A_Workspace_without_legacy_skills_gets_no_file_at_all()
    {
        await using var h = await CreateAsync();

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Both);

        Assert.Null(report.Error);
        Assert.Empty(h.Writes);
        Assert.Empty(h.Files);
    }

    [Fact]
    public async Task Only_the_folder_whose_replacement_is_installed_is_retired_and_the_manifest_turns_newer()
    {
        await using var h = await CreateAsync();
        SeedLegacy(h);

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, ClaudeOnly);

        Assert.Null(report.Error);
        Assert.All(report.Files, f => Assert.Equal(AgentSkillFileOutcome.Removed, f.Outcome));
        Assert.All(AgentSkillBundle.Files().Where(f => f.Projection == "claude"), f => Assert.False(h.Files.ContainsKey(f.Path), f.Path));
        Assert.All(AgentSkillBundle.Files().Where(f => f.Projection == "agents"), f => Assert.Equal(f.Content, h.Files[f.Path]));
        using var json = JsonDocument.Parse(h.Files[AgentSkillsManifest.FilePath]);
        // Bundle 18: an older GrayMoon finds a newer bundle and never puts the retired copies back.
        Assert.Equal(AgentSkillBundle.Version, json.RootElement.GetProperty("bundle").GetInt32());
        Assert.All(json.RootElement.GetProperty("files").EnumerateArray(), e => Assert.StartsWith(".agents/", e.GetProperty("path").GetString()));

        // A second pass with the same replacement has nothing to do and writes nothing.
        var writes = h.Writes.Count;
        var again = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, ClaudeOnly);
        Assert.Empty(again.Files);
        Assert.Equal(writes, h.Writes.Count);
    }

    [Fact]
    public async Task With_both_replacements_every_unchanged_copy_and_the_manifest_go_and_a_changed_one_stays()
    {
        await using var h = await CreateAsync();
        SeedLegacy(h);
        h.Files[ClaudeChanges] = "a person's edit\n";
        h.Files.Remove(ClaudeFeature);
        h.Files[".claude/skills/someone-else/SKILL.md"] = "not GrayMoon's\n";

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Both);

        Assert.Null(report.Error);
        Assert.Equal(AgentSkillFileOutcome.KeptChanged, report.Files.Single(f => f.Path == ClaudeChanges).Outcome);
        Assert.Equal("a person's edit\n", h.Files[ClaudeChanges]);
        Assert.Equal("not GrayMoon's\n", h.Files[".claude/skills/someone-else/SKILL.md"]);
        Assert.All(AgentSkillBundle.Files().Where(f => f.Path != ClaudeChanges), f => Assert.False(h.Files.ContainsKey(f.Path), f.Path));
        Assert.False(h.Files.ContainsKey(AgentSkillsManifest.FilePath));
        Assert.Single(report.Notices());
        // Only files GrayMoon recorded were deleted.
        Assert.DoesNotContain(".claude/skills/someone-else/SKILL.md", h.Deletes);
    }

    [Fact]
    public async Task A_copy_whose_only_change_is_CRLF_line_endings_is_retired()
    {
        await using var h = await CreateAsync();
        SeedLegacy(h);
        foreach (var path in h.Files.Keys.ToList())
            h.Files[path] = h.Files[path].Replace("\n", "\r\n", StringComparison.Ordinal);

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Both);

        Assert.All(report.Files, f => Assert.Equal(AgentSkillFileOutcome.Removed, f.Outcome));
        Assert.Empty(h.Files);
    }

    [Fact]
    public async Task A_retired_template_is_removed_even_before_a_replacement_is_installed()
    {
        // Regression (2026-12-15): graymoon-integration became graymoon-merge, and the update left the old skill behind,
        // so agents kept reading its stale tool names.
        await using var h = await CreateAsync();
        const string agentsOld = ".agents/skills/graymoon-integration/SKILL.md";
        const string claudeOld = ".claude/skills/graymoon-integration/SKILL.md";
        const string old = "the integration skill GrayMoon shipped\n";
        h.Files[agentsOld] = old;
        h.Files[claudeOld] = "a person's edit\n";
        h.Files[WorkspaceSkill] = File(WorkspaceSkill).Content;
        var entries = new[] { (agentsOld, "agents"), (claudeOld, "claude") }
            .Select(e => new AgentSkillsManifestEntry(e.Item1, "graymoon-integration", e.Item2, AgentSkillBundle.Hash(old)))
            .Append(new AgentSkillsManifestEntry(WorkspaceSkill, "graymoon-workspace", "agents", File(WorkspaceSkill).Sha256));
        h.Files[AgentSkillsManifest.FilePath] = AgentSkillsManifest.Empty().Serialize(6, entries);

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Nothing);

        Assert.Null(report.Error);
        Assert.False(h.Files.ContainsKey(agentsOld));
        Assert.Equal("a person's edit\n", h.Files[claudeOld]);
        Assert.Equal(File(WorkspaceSkill).Content, h.Files[WorkspaceSkill]);
        Assert.DoesNotContain("graymoon-integration", h.Files[AgentSkillsManifest.FilePath]);
        Assert.Contains(WorkspaceSkill, h.Files[AgentSkillsManifest.FilePath]);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    // A schema version this release does not know (a newer GrayMoon, or a hand edit) is never rewritten.
    [InlineData("{ \"version\": 2, \"bundle\": 1, \"files\": [] }")]
    [InlineData("{ \"version\": \"1\", \"files\": [] }")]
    public async Task An_unreadable_manifest_writes_nothing(string manifest)
    {
        await using var h = await CreateAsync();
        h.Files[AgentSkillsManifest.FilePath] = manifest;
        h.Files[WorkspaceSkill] = File(WorkspaceSkill).Content;

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Both);

        Assert.NotNull(report.Error);
        Assert.Empty(h.Writes);
        Assert.True(h.Files.ContainsKey(WorkspaceSkill));
    }

    [Fact]
    public async Task A_manifest_of_a_newer_bundle_is_left_alone()
    {
        await using var h = await CreateAsync();
        SeedLegacy(h, bundle: 99);

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Both);

        Assert.Equal(WorkspaceAgentSkillsService.NewerBundleMessage, report.Skipped);
        Assert.Empty(h.Writes);
    }

    [Fact]
    public async Task Manifest_entries_for_unknown_or_escaping_paths_are_kept_and_never_touched()
    {
        await using var h = await CreateAsync();
        SeedLegacy(h);
        var sha = new string('a', 64);
        var manifest = h.Files[AgentSkillsManifest.FilePath];
        h.Files[AgentSkillsManifest.FilePath] = manifest.Replace("\"files\": [",
            "\"owner\": \"kept\", \"files\": [ { \"path\": \"../../outside.md\", \"sha256\": \"" + sha + "\" }, ", StringComparison.Ordinal);

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Both);

        Assert.Null(report.Error);
        Assert.DoesNotContain(h.Writes.Concat(h.Deletes), p => p.Contains("outside", StringComparison.Ordinal));
        var rewritten = h.Files[AgentSkillsManifest.FilePath];
        Assert.Contains("../../outside.md", rewritten);
        Assert.Contains("\"owner\": \"kept\"", rewritten);
    }

    [Fact]
    public async Task Removing_deletes_every_unchanged_copy_whatever_is_installed_and_keeps_what_a_person_changed()
    {
        await using var h = await CreateAsync();
        SeedLegacy(h);
        h.Files[ClaudeChanges] = "a person's edit\r\n";

        var report = await h.Service.RemoveAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Error);
        Assert.Equal(AgentSkillFileOutcome.KeptChanged, report.Files.Single(f => f.Path == ClaudeChanges).Outcome);
        Assert.Equal("a person's edit\r\n", h.Files[ClaudeChanges]);
        Assert.All(AgentSkillBundle.Files().Where(f => f.Path != ClaudeChanges), f => Assert.False(h.Files.ContainsKey(f.Path), f.Path));
        Assert.False(h.Files.ContainsKey(AgentSkillsManifest.FilePath));
    }

    [Fact]
    public async Task Removing_with_no_manifest_touches_nothing()
    {
        await using var h = await CreateAsync();
        h.Files[WorkspaceSkill] = File(WorkspaceSkill).Content;

        var report = await h.Service.RemoveAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Error);
        Assert.Empty(report.Files);
        Assert.Empty(h.Writes);
        Assert.True(h.Files.ContainsKey(WorkspaceSkill));
    }

    [Fact]
    public async Task A_Workspace_repository_on_a_tag_is_not_touched()
    {
        await using var h = await CreateAsync();
        SeedLegacy(h);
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

        var report = await h.Service.MigrateAsync(h.Workspace.WorkspaceId, Both);

        Assert.Equal(WorkspaceAgentSkillsService.TagMessage, report.Skipped);
        Assert.Empty(h.Writes);
        Assert.Empty(h.Deletes);
    }

    // ---- the state Desktop reports and the passes it starts

    private static AgentIntegrationWireState Report(params (string Id, string Status)[] targets) => new()
    {
        PackageVersion = "0.2.0",
        McpContract = McpToolContract.Version,
        Targets = targets.Select(t => new AgentIntegrationWireTarget { Id = t.Id, Status = t.Status }).ToList(),
    };

    private static (AgentSkillsUpdater Updater, AgentIntegrationStateStore Store) CreateUpdater(Harness h, out ServiceProvider provider)
    {
        provider = new ServiceCollection()
            .AddSingleton(h.Fixture.Factory)
            .AddSingleton(h.Service)
            .AddScoped(_ => new AppDbContext(h.Fixture.Options))
            .AddScoped<GrayMoon.App.Repositories.AppSettingRepository>()
            .AddSingleton<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>(h.Fixture.CreateService())
            .AddSingleton<GrayMoon.App.Services.Worker.IWorkerBridge>(h.Fixture.Bridge)
            .BuildServiceProvider();
        var store = new AgentIntegrationStateStore(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentIntegrationStateStore>.Instance);
        var updater = new AgentSkillsUpdater(new GrayMoon.App.Services.Worker.WorkerConnectionTracker(appSemVer: null), store,
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentSkillsUpdater>.Instance);
        return (updater, store);
    }

    [Fact]
    public async Task Only_a_current_known_folder_counts_as_a_replacement_and_the_set_survives_a_restart()
    {
        await using var h = await CreateAsync();
        var (_, store) = CreateUpdater(h, out var provider);
        await using var _ = provider;
        var raised = new List<IReadOnlySet<string>>();
        store.Changed += raised.Add;

        await store.ReportAsync(Report(("claude", AgentIntegrationStatus.Modified), ("agents", AgentIntegrationStatus.UpdateAvailable), ("../x", AgentIntegrationStatus.Current)));
        Assert.Empty(await store.GetReplacedTargetsAsync());
        Assert.Empty(raised);

        await store.ReportAsync(Report(("claude", AgentIntegrationStatus.Current), ("agents", AgentIntegrationStatus.NotInstalled)));
        await store.ReportAsync(Report(("claude", AgentIntegrationStatus.Current)));
        Assert.Equal(["claude"], await store.GetReplacedTargetsAsync());
        Assert.Single(raised);

        // A report without a usable package (a damaged install of GrayMoon) changes nothing.
        await store.ReportAsync(new AgentIntegrationWireState { PackageError = "damaged" });
        Assert.Single(raised);

        var restarted = new AgentIntegrationStateStore(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentIntegrationStateStore>.Instance);
        Assert.Equal(["claude"], await restarted.GetReplacedTargetsAsync());
    }

    [Fact]
    public async Task The_pass_runs_once_per_set_of_replacements_retries_a_skipped_Workspace_and_never_reads_one_that_is_off()
    {
        await using var h = await CreateAsync();
        var (updater, store) = CreateUpdater(h, out var provider);
        await using var _ = provider;
        SeedLegacy(h);

        // Off: the updater reads nothing, not even graymoon.json (the switch is the stored copy).
        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Fixture.Bridge.Sent);

        await using (var db = new AppDbContext(h.Fixture.Options))
            await db.Workspaces.Where(w => w.WorkspaceId == h.Workspace.WorkspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true));
        await WriteDefinitionAsync(h, mcp: true, agentSkills: null);
        h.Fixture.Bridge.UnavailableReason = "The Worker is updating.";
        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Fixture.Bridge.Sent);

        h.Fixture.Bridge.UnavailableReason = null;
        Assert.Equal(1, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Writes);
        var sent = h.Fixture.Bridge.Sent.Count;
        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Equal(sent, h.Fixture.Bridge.Sent.Count);

        // Desktop installed ~/.claude/skills: the same Workspace is looked at again for the new set.
        await store.ReportAsync(Report(("claude", AgentIntegrationStatus.Current)));
        Assert.Equal(1, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.False(h.Files.ContainsKey(ClaudeChanges));
        Assert.Equal(File(WorkspaceSkill).Content, h.Files[WorkspaceSkill]);
    }

    [Theory]
    [InlineData(true, false)]  // a pulled "agentSkills": false, or a copy the migration set to 1 before the file was read
    [InlineData(false, null)]  // a pulled "mcp": false
    public async Task The_pass_reads_graymoon_json_first_and_touches_nothing_the_file_turned_off(bool mcp, bool? agentSkills)
    {
        await using var h = await CreateAsync();
        var (updater, store) = CreateUpdater(h, out var provider);
        await using var _ = provider;
        SeedLegacy(h);
        await store.ReportAsync(Report(("claude", AgentIntegrationStatus.Current), ("agents", AgentIntegrationStatus.Current)));
        await using (var db = new AppDbContext(h.Fixture.Options))
        {
            // The stored copies still say on: nobody opened the AI agents tab since the change was pulled.
            await db.Workspaces.Where(w => w.WorkspaceId == h.Workspace.WorkspaceId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true).SetProperty(w => w.AgentSkillsEnabled, true));
        }

        await WriteDefinitionAsync(h, mcp, agentSkills);

        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Writes);
        Assert.Empty(h.Deletes);
        await using (var db = new AppDbContext(h.Fixture.Options))
        {
            var stored = await db.Workspaces.SingleAsync(w => w.WorkspaceId == h.Workspace.WorkspaceId);
            Assert.Equal(mcp, stored.McpEnabled);
            Assert.Equal(agentSkills != false, stored.AgentSkillsEnabled);
        }
    }

    [Fact]
    public async Task The_pass_skips_a_Workspace_whose_graymoon_json_cannot_be_read_and_tries_again()
    {
        await using var h = await CreateAsync();
        var (updater, store) = CreateUpdater(h, out var provider);
        await using var _ = provider;
        SeedLegacy(h);
        await store.ReportAsync(Report(("agents", AgentIntegrationStatus.Current)));
        await using (var db = new AppDbContext(h.Fixture.Options))
            await db.Workspaces.Where(w => w.WorkspaceId == h.Workspace.WorkspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true));
        h.Files["graymoon.json"] = "not json";

        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Deletes);

        await WriteDefinitionAsync(h, mcp: true, agentSkills: true);
        Assert.Equal(1, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.False(h.Files.ContainsKey(WorkspaceSkill));
    }

    /// <summary>Puts a graymoon.json with these switches into the Workspace repository the scripted Worker serves.</summary>
    private static async Task WriteDefinitionAsync(Harness h, bool mcp, bool? agentSkills)
    {
        var built = await h.Fixture.CreateService().BuildFromDatabaseAsync(h.Workspace.WorkspaceId);
        h.Files["graymoon.json"] = new GrayMoon.Common.Manifest.WorkspaceManifestFile().Serialize(built with { Mcp = mcp, AgentSkills = agentSkills });
    }
}
