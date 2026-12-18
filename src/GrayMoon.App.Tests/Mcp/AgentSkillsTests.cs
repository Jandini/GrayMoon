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
    private static readonly HashSet<string> NotArguments = ["nextAction", "coverage", "state", "readOnly", "workspaceRepository"];

    [Fact]
    public async Task Every_template_has_standard_frontmatter_and_names_only_real_tools_and_arguments()
    {
        await using var server = await McpTestServer.StartAsync();
        await using var scope = server.Services.CreateAsyncScope();
        var tools = McpToolCatalog.Tools(scope.ServiceProvider).Select(t => t.Definition).ToList();
        var toolNames = tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        var arguments = tools.SelectMany(t => t.Input.Properties.Select(p => p.Name)).ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            ["graymoon-changes", "graymoon-dependencies", "graymoon-feature", "graymoon-merge", "graymoon-operation-recovery", "graymoon-publish", "graymoon-workspace"],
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
    public void Workspace_and_feature_wording_triggers_the_skills_and_commits_use_GrayMoon_evidence()
    {
        string Content(string name) => AgentSkillBundle.Templates.Single(t => t.Name == name).Content;
        string Description(string name) => Frontmatter().Match(Content(name)).Groups["description"].Value;

        Assert.Contains("\"workspace\", \"feature\" and \"workspace feature\"", Description("graymoon-workspace"));
        Assert.Contains("\"feature\"", Description("graymoon-feature"));
        Assert.Contains("\"commit workspace\"", Description("graymoon-changes"));
        Assert.Contains("\"push workspace\"", Description("graymoon-publish"));
        // One evidence call for every changed repository, summary first, instead of git diff per repository.
        Assert.Contains("one `gm_git_evidence` call with `purpose: commit`", Content("graymoon-changes"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never loop over them with git status or git diff", Content("graymoon-changes"));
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
        Assert.Contains("never wrap part of it with `gm_pull_request_merge`", content);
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
    public async Task An_update_removes_a_renamed_skill_GrayMoon_installed_and_keeps_one_a_person_changed()
    {
        // Regression (2026-12-15): graymoon-integration became graymoon-merge, and the update left the old skill behind,
        // so agents kept reading its stale tool names.
        await using var h = await CreateAsync();
        const string agentsOld = ".agents/skills/graymoon-integration/SKILL.md";
        const string claudeOld = ".claude/skills/graymoon-integration/SKILL.md";
        const string old = "the integration skill GrayMoon shipped\n";
        h.Files[agentsOld] = old;
        h.Files[claudeOld] = "a person's edit\n";
        var entries = new[] { (agentsOld, "agents"), (claudeOld, "claude") }
            .Select(e => new AgentSkillsManifestEntry(e.Item1, "graymoon-integration", e.Item2, AgentSkillBundle.Hash(old)));
        h.Files[AgentSkillsManifest.FilePath] = AgentSkillsManifest.Empty().Serialize(6, entries);

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Error);
        Assert.Equal(AgentSkillFileOutcome.Removed, report.Files.Single(f => f.Path == agentsOld).Outcome);
        Assert.False(h.Files.ContainsKey(agentsOld));
        Assert.Equal(AgentSkillFileOutcome.KeptChanged, report.Files.Single(f => f.Path == claudeOld).Outcome);
        Assert.Equal("a person's edit\n", h.Files[claudeOld]);
        Assert.DoesNotContain("graymoon-integration", h.Files[AgentSkillsManifest.FilePath]);
        Assert.Equal(File(".agents/skills/graymoon-merge/SKILL.md").Content, h.Files[".agents/skills/graymoon-merge/SKILL.md"]);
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
    // A schema version this release does not know (a newer GrayMoon, or a hand edit) is never rewritten.
    [InlineData("{ \"version\": 2, \"bundle\": 1, \"files\": [] }")]
    [InlineData("{ \"version\": \"1\", \"files\": [] }")]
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
            .AddSingleton<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>(h.Fixture.CreateService())
            .AddSingleton<GrayMoon.App.Services.Worker.IWorkerBridge>(h.Fixture.Bridge)
            .BuildServiceProvider();
        var updater = new AgentSkillsUpdater(new GrayMoon.App.Services.Worker.WorkerConnectionTracker(appSemVer: null),
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentSkillsUpdater>.Instance);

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
        Assert.Equal(File(WorkspaceSkill).Content, h.Files[WorkspaceSkill]);
        var sent = h.Fixture.Bridge.Sent.Count;

        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Equal(sent, h.Fixture.Bridge.Sent.Count);
    }

    [Fact]
    public async Task Removing_deletes_untouched_files_and_the_manifest_and_keeps_what_a_person_changed_or_owns()
    {
        await using var h = await CreateAsync();
        await h.Service.InstallAsync(h.Workspace.WorkspaceId);
        h.Files[ClaudeChanges] = "a person's edit\n";
        h.Files.Remove(ClaudeFeature);
        h.Files[".claude/skills/someone-else/SKILL.md"] = "not GrayMoon's\n";

        var report = await h.Service.RemoveAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Skipped);
        Assert.Null(report.Error);
        Assert.Equal(AgentSkillFileOutcome.KeptChanged, report.Files.Single(f => f.Path == ClaudeChanges).Outcome);
        Assert.All(report.Files.Where(f => f.Path != ClaudeChanges), f => Assert.Equal(AgentSkillFileOutcome.Removed, f.Outcome));
        Assert.Equal("a person's edit\n", h.Files[ClaudeChanges]);
        Assert.Equal("not GrayMoon's\n", h.Files[".claude/skills/someone-else/SKILL.md"]);
        Assert.All(AgentSkillBundle.Files().Where(f => f.Path != ClaudeChanges), f => Assert.False(h.Files.ContainsKey(f.Path), f.Path));
        // The changed file is the person's now, so nothing is left in the manifest and it goes too.
        Assert.False(h.Files.ContainsKey(AgentSkillsManifest.FilePath));
        Assert.Single(report.Notices());

        // Turning them on again does not take the person's file back.
        var again = await h.Service.InstallAsync(h.Workspace.WorkspaceId);
        Assert.Equal(AgentSkillFileOutcome.KeptUnowned, again.Files.Single(f => f.Path == ClaudeChanges).Outcome);
        Assert.Equal("a person's edit\n", h.Files[ClaudeChanges]);
    }

    [Fact]
    public async Task Removing_deletes_files_that_a_checkout_only_gave_Windows_line_endings()
    {
        await using var h = await CreateAsync();
        await h.Service.InstallAsync(h.Workspace.WorkspaceId);
        foreach (var path in h.Files.Keys.ToList())
            h.Files[path] = h.Files[path].ReplaceLineEndings("\r\n");

        var report = await h.Service.RemoveAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Error);
        Assert.All(report.Files, f => Assert.Equal(AgentSkillFileOutcome.Removed, f.Outcome));
        Assert.Empty(h.Files);
    }

    [Fact]
    public async Task A_new_bundle_updates_a_file_that_a_checkout_only_gave_Windows_line_endings()
    {
        await using var h = await CreateAsync();
        const string old = "older GrayMoon skill\n";
        h.Files[WorkspaceSkill] = old.ReplaceLineEndings("\r\n");
        h.Files[AgentSkillsManifest.FilePath] = AgentSkillsManifest.Empty().Serialize(0,
            [new AgentSkillsManifestEntry(WorkspaceSkill, File(WorkspaceSkill).Template, File(WorkspaceSkill).Projection, AgentSkillBundle.Hash(old))]);

        var report = await h.Service.InstallAsync(h.Workspace.WorkspaceId);

        Assert.Equal(AgentSkillFileOutcome.Updated, report.Files.Single(f => f.Path == WorkspaceSkill).Outcome);
        Assert.Equal(File(WorkspaceSkill).Content, h.Files[WorkspaceSkill]);
    }

    [Fact]
    public async Task Removing_keeps_a_manifest_that_still_lists_entries_this_release_does_not_know()
    {
        await using var h = await CreateAsync();
        var foreignSha = new string('a', 64);
        var file = File(WorkspaceSkill);
        h.Files[WorkspaceSkill] = file.Content;
        h.Files[AgentSkillsManifest.FilePath] =
            "{ \"bundle\": 1, \"files\": [ { \"path\": \"" + WorkspaceSkill + "\", \"template\": \"graymoon-workspace\", \"projection\": \"agents\", \"sha256\": \"" + file.Sha256 + "\" }, " +
            "{ \"path\": \".agents/skills/someone-else/SKILL.md\", \"sha256\": \"" + foreignSha + "\" } ] }";

        var report = await h.Service.RemoveAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Error);
        Assert.False(h.Files.ContainsKey(WorkspaceSkill));
        var manifest = h.Files[AgentSkillsManifest.FilePath];
        Assert.Contains("someone-else", manifest);
        Assert.DoesNotContain(WorkspaceSkill, manifest);
        Assert.DoesNotContain(".agents/skills/someone-else/SKILL.md", h.Deletes);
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
    public async Task The_release_update_skips_a_Workspace_whose_skills_are_off()
    {
        await using var h = await CreateAsync();
        await using var provider = new ServiceCollection()
            .AddSingleton(h.Fixture.Factory)
            .AddSingleton(h.Service)
            .AddSingleton<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>(h.Fixture.CreateService())
            .AddSingleton<GrayMoon.App.Services.Worker.IWorkerBridge>(h.Fixture.Bridge)
            .BuildServiceProvider();
        var updater = new AgentSkillsUpdater(new GrayMoon.App.Services.Worker.WorkerConnectionTracker(appSemVer: null),
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentSkillsUpdater>.Instance);
        await using (var db = new AppDbContext(h.Fixture.Options))
        {
            await db.Workspaces.Where(w => w.WorkspaceId == h.Workspace.WorkspaceId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true).SetProperty(w => w.AgentSkillsEnabled, false));
        }

        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Fixture.Bridge.Sent);
        Assert.False(h.Files.ContainsKey(WorkspaceSkill));
    }

    [Theory]
    [InlineData(true, false)]  // a pulled "agentSkills": false, or a copy the migration set to 1 before the file was read
    [InlineData(false, null)]  // a pulled "mcp": false
    public async Task The_release_update_reads_graymoon_json_first_and_never_brings_back_skills_the_file_turned_off(bool mcp, bool? agentSkills)
    {
        await using var h = await CreateAsync();
        var updater = CreateUpdater(h, out var provider);
        await using var _ = provider;
        await using (var db = new AppDbContext(h.Fixture.Options))
        {
            // The stored copies still say on: nobody opened the AI agents tab since the change was pulled.
            await db.Workspaces.Where(w => w.WorkspaceId == h.Workspace.WorkspaceId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true).SetProperty(w => w.AgentSkillsEnabled, true));
        }

        await WriteDefinitionAsync(h, mcp, agentSkills);

        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Writes);
        Assert.False(h.Files.ContainsKey(WorkspaceSkill));
        await using (var db = new AppDbContext(h.Fixture.Options))
        {
            var stored = await db.Workspaces.SingleAsync(w => w.WorkspaceId == h.Workspace.WorkspaceId);
            Assert.Equal(mcp, stored.McpEnabled);
            Assert.Equal(agentSkills != false, stored.AgentSkillsEnabled);
        }
    }

    [Fact]
    public async Task The_release_update_skips_a_Workspace_whose_graymoon_json_cannot_be_read_and_tries_again()
    {
        await using var h = await CreateAsync();
        var updater = CreateUpdater(h, out var provider);
        await using var _ = provider;
        await using (var db = new AppDbContext(h.Fixture.Options))
            await db.Workspaces.Where(w => w.WorkspaceId == h.Workspace.WorkspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, true));
        h.Files["graymoon.json"] = "not json";

        Assert.Equal(0, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Empty(h.Writes);

        await WriteDefinitionAsync(h, mcp: true, agentSkills: true);
        Assert.Equal(1, await updater.UpdateAllAsync(CancellationToken.None));
        Assert.Equal(File(WorkspaceSkill).Content, h.Files[WorkspaceSkill]);
    }

    [Fact]
    public async Task Removing_deletes_a_skill_whose_only_change_is_CRLF_line_endings_and_keeps_one_changed_meanwhile()
    {
        await using var h = await CreateAsync();
        await h.Service.InstallAsync(h.Workspace.WorkspaceId);
        // A checkout with core.autocrlf=true: every file GrayMoon wrote now has CRLF, the manifest too.
        foreach (var path in h.Files.Keys.ToList())
            h.Files[path] = h.Files[path].Replace("\n", "\r\n", StringComparison.Ordinal);
        h.Files[ClaudeChanges] = "a person's edit\r\n";

        var report = await h.Service.RemoveAsync(h.Workspace.WorkspaceId);

        Assert.Null(report.Error);
        Assert.Equal(AgentSkillFileOutcome.KeptChanged, report.Files.Single(f => f.Path == ClaudeChanges).Outcome);
        Assert.All(report.Files.Where(f => f.Path != ClaudeChanges), f => Assert.Equal(AgentSkillFileOutcome.Removed, f.Outcome));
        Assert.All(AgentSkillBundle.Files().Where(f => f.Path != ClaudeChanges), f => Assert.False(h.Files.ContainsKey(f.Path), f.Path));
        Assert.Equal("a person's edit\r\n", h.Files[ClaudeChanges]);
        Assert.False(h.Files.ContainsKey(AgentSkillsManifest.FilePath));
    }

    private static AgentSkillsUpdater CreateUpdater(Harness h, out ServiceProvider provider)
    {
        provider = new ServiceCollection()
            .AddSingleton(h.Fixture.Factory)
            .AddSingleton(h.Service)
            .AddSingleton<GrayMoon.Application.WorkspaceManifest.IWorkspaceManifestService>(h.Fixture.CreateService())
            .AddSingleton<GrayMoon.App.Services.Worker.IWorkerBridge>(h.Fixture.Bridge)
            .BuildServiceProvider();
        return new AgentSkillsUpdater(new GrayMoon.App.Services.Worker.WorkerConnectionTracker(appSemVer: null),
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentSkillsUpdater>.Instance);
    }

    /// <summary>Puts a graymoon.json with these switches into the Workspace repository the scripted Worker serves.</summary>
    private static async Task WriteDefinitionAsync(Harness h, bool mcp, bool? agentSkills)
    {
        var built = await h.Fixture.CreateService().BuildFromDatabaseAsync(h.Workspace.WorkspaceId);
        h.Files["graymoon.json"] = new GrayMoon.Common.Manifest.WorkspaceManifestFile().Serialize(built with { Mcp = mcp, AgentSkills = agentSkills });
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
