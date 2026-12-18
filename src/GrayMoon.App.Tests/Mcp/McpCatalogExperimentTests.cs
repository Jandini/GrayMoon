using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrayMoon.App.Models;
using GrayMoon.App.Services.AgentSkills;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Mcp;
using GrayMoon.Application;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit.Abstractions;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// The catalogue experiment: the same five tasks on the same synthetic fixtures (1, 5 and 41 repositories) and the
/// same grants, measured as serialised UTF-8 bytes. Bytes are bytes: nothing here is a token count. The transcripts are
/// scripted (the calls a correct agent makes), so they measure the cost of the right route, not whether an agent
/// finds it. Variants A (catalogue before the change) and B (same tools, new routing text) are stored snapshots under
/// Fixtures/Mcp, written by this same code at those revisions; variant C is measured live.
/// </summary>
public sealed class McpCatalogExperimentTests(ITestOutputHelper output)
{
    private const string Variant = "C";

    private static readonly int[] Sizes = [1, 5, 41];

    private sealed class ScriptedGitChanges : IWorkspaceGitChangesOperations
    {
        public HashSet<int> Failing { get; } = [];

        public Task<WorkspaceGitChangesView?> GetAsync(int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
            Task.FromResult<WorkspaceGitChangesView?>(null);

        public Task<GitChangesCommitResult> CommitAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string commitMessage, bool stageAllFirst, CancellationToken cancellationToken) =>
            Task.FromResult(Failing.Contains(repositoryId)
                ? new GitChangesCommitResult { Success = false, ErrorMessage = "Nothing is staged." }
                : new GitChangesCommitResult { Success = true, CommitSha = $"{repositoryId:x8}89abcdef0123456789abcdef01234567" });

        public Task<GitChangesMutationResult> StageAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
            Task.FromResult(new GitChangesMutationResult { Success = true });

        public Task<GitChangesMutationResult> UnstageAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
            Task.FromResult(new GitChangesMutationResult { Success = true });
    }

    private sealed record Seed(int WorkspaceId, int ContextId, int[] RepositoryIds, int[] Changed);

    private sealed class Transcript
    {
        public List<string> Calls { get; } = [];
        public int RequestBytes { get; private set; }
        public int ResponseBytes { get; private set; }

        public async Task<JsonElement> CallAsync(McpClient client, string tool, object arguments)
        {
            var json = JsonSerializer.Serialize(new { name = tool, arguments });
            RequestBytes += Encoding.UTF8.GetByteCount(json);
            var result = await client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)));
            var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
            ResponseBytes += Encoding.UTF8.GetByteCount(text);
            Calls.Add(tool);
            Assert.NotEqual(true, result.IsError);
            return McpResultReader.Read(result).Payload;
        }
    }

    /// <summary>
    /// A Workspace of <paramref name="count"/> repositories with one Feature. The first min(11, count) repositories
    /// each have one staged and one unstaged file; the rest are clean and in sync.
    /// </summary>
    private static async Task<Seed> SeedAsync(McpTestServer server, int count)
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("bench", repositories: count);
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var changed = Math.Min(11, count);
        for (var i = 0; i < links.Count; i++)
        {
            var dirty = i < changed;
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                BranchName = "topic", BranchHasUpstream = true, SyncStatus = RepoSyncStatus.InSync, OutgoingCommits = 0, IncomingCommits = 0,
                DependencyLevel = 1 + i % 8, HeadCommit = $"{i:x4}456789abcdef0123456789abcdef01234567", GitVersion = $"1.{i}.0",
            });
            db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now,
                StagedCount = dirty ? 1 : 0, ChangedCount = dirty ? 1 : 0,
            });
            if (!dirty)
                continue;
            db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, Path = $"src/Component{i}/Service.cs",
                IndexChange = GitChangeKind.Modified, IsTracked = true,
            });
            db.WorkspaceGitContextChangeEntries.Add(new WorkspaceGitContextChangeEntry
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, Path = $"src/Component{i}/Notes.md",
                WorktreeChange = GitChangeKind.Modified, IsTracked = true,
            });
        }

        var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "feature-one", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
        db.WorkspaceFeatures.Add(feature);
        await db.SaveChangesAsync();
        db.WorkspaceFeatureContexts.Add(new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now });
        await db.SaveChangesAsync();
        var ids = links.Select(l => l.RepositoryId).ToArray();
        return new Seed(workspaceId, contextId, ids, ids[..changed]);
    }

    // ---- the five tasks, as a correct agent runs them in this variant

    private static async Task FindContextsAsync(Transcript t, McpClient client, Seed seed)
    {
        await t.CallAsync(client, "gm_workspace_list", new { });
        await t.CallAsync(client, "gm_workspace_get", new { workspaceId = seed.WorkspaceId, includeContexts = true });
    }

    private static async Task AttentionThenRecheckAsync(Transcript t, McpClient client, Seed seed)
    {
        var first = await t.CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, contextId = seed.ContextId });
        await t.CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, contextId = seed.ContextId, sinceRevision = first.GetProperty("stateRevision").GetInt64() });
    }

    private static Task OneRepositoryAsync(Transcript t, McpClient client, Seed seed) =>
        t.CallAsync(client, "gm_workspace_status", new { workspaceId = seed.WorkspaceId, contextId = seed.ContextId, repositoryIds = new[] { seed.RepositoryIds[^1] } });

    private static async Task EditedFilesAsync(Transcript t, McpClient client, Seed seed)
    {
        await t.CallAsync(client, "gm_changes_summary", new { workspaceId = seed.WorkspaceId, contextId = seed.ContextId, refresh = true, detail = "files" });
    }

    private static async Task CommitAndFindFailuresAsync(Transcript t, McpClient client, Seed seed)
    {
        var receipt = await t.CallAsync(client, "gm_changes_commit", new
        {
            workspaceId = seed.WorkspaceId, contextId = seed.ContextId, message = "Update the service",
            repositories = seed.Changed.Select(id => new { repositoryId = id }), waitMs = 15000,
        });
        var operationId = receipt.GetProperty("operationId").GetString();
        await t.CallAsync(client, "gm_operation_status", new { operationId, targets = "problems" });
    }

    private static readonly (string Name, Func<Transcript, McpClient, Seed, Task> Run)[] Tasks =
    [
        ("find_contexts", FindContextsAsync),
        ("attention_then_recheck", AttentionThenRecheckAsync),
        ("one_repository", OneRepositoryAsync),
        ("edited_files_after_refresh", EditedFilesAsync),
        ("commit_batch_then_find_failures", CommitAndFindFailuresAsync),
    ];

    private static async Task<JsonObject> MeasureAsync()
    {
        var root = new JsonObject { ["variant"] = Variant, ["unit"] = "UTF-8 bytes" };

        var catalog = new JsonObject();
        await using (var server = await McpTestServer.StartAsync())
        {
            foreach (var preset in McpCapabilityPresets.All)
            {
                await using var client = await server.ConnectAsync(await server.GrantAsync("claude", preset.Capabilities));
                var tools = await client.ListToolsAsync();
                var json = JsonSerializer.Serialize(tools.Select(t => t.ProtocolTool).ToList(), McpJsonUtilities.DefaultOptions);
                catalog[preset.Label] = new JsonObject
                {
                    ["tools"] = tools.Count,
                    ["toolsListBytes"] = Encoding.UTF8.GetByteCount(json),
                    ["names"] = new JsonArray(tools.Select(t => (JsonNode)t.Name).ToArray()),
                };
            }
        }

        root["catalog"] = catalog;
        root["instructionsBytes"] = Encoding.UTF8.GetByteCount(McpServerInstructions.Text);
        root["skillsBytes"] = AgentSkillBundle.Templates.Sum(t => Encoding.UTF8.GetByteCount(t.Content));
        root["skillsDisabledBytes"] = 0;

        var transcripts = new JsonObject();
        foreach (var size in Sizes)
        {
            var bySize = new JsonObject();
            foreach (var (name, run) in Tasks)
            {
                var changes = new ScriptedGitChanges();
                await using var server = await McpTestServer.StartAsync(services => services.AddSingleton<IWorkspaceGitChangesOperations>(changes));
                var seed = await SeedAsync(server, size);
                if (seed.Changed.Length > 1)
                    changes.Failing.UnionWith(seed.Changed.Take(2));
                await using var client = await server.ConnectAsync(await server.GrantAsync("claude", McpCapabilities.Default | McpCapabilities.Commit));
                var transcript = new Transcript();
                await run(transcript, client, seed);
                bySize[name] = new JsonObject
                {
                    ["calls"] = transcript.Calls.Count,
                    ["requestBytes"] = transcript.RequestBytes,
                    ["responseBytes"] = transcript.ResponseBytes,
                    ["tools"] = string.Join(" > ", transcript.Calls),
                };
            }

            transcripts[size.ToString()] = bySize;
        }

        root["transcripts"] = transcripts;
        return root;
    }

    private static readonly string[] Absorbed = ["gm_feature_list", "gm_repository_details", "gm_changes_details", "gm_operation_details"];

    /// <summary>Tools taken out afterwards: not batch work, or done as well by the agent itself.</summary>
    private static readonly string[] Removed =
        ["gm_changes_stage", "gm_changes_unstage", "gm_documents_read", "gm_documents_search", "gm_pull_request_list", "gm_repository_add", "gm_repository_search"];

    /// <summary>Plan and execute pairs that became one tool (2026-12-18): the plan is left out, the execute has the new name.</summary>
    private static readonly Dictionary<string, string?> Merged = new()
    {
        ["gm_push_plan"] = null, ["gm_push_execute"] = "gm_push",
        ["gm_merge_plan"] = null, ["gm_merge_execute"] = "gm_merge",
        ["gm_feature_remove_plan"] = null, ["gm_return_to_default_plan"] = null,
    };

    /// <summary>Tools by grant: before (variants A and B) and after the read consolidations and removals (variant C).</summary>
    private static readonly (string Label, int Before, int After)[] ExpectedCounts =
    [
        ("Read only", 17, 9),
        ("Change local files", 28, 16),
        ("Change and commit", 30, 18),
        ("Commit and push", 34, 21),
        ("Commit, push and ask to merge", 39, 24),
    ];

    private static JsonNode Snapshot(string variant) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Mcp", $"variant-{variant}.json")))!;

    [Fact]
    public async Task The_consolidated_catalogue_is_smaller_for_every_grant_and_no_task_takes_more_calls()
    {
        var measured = await MeasureAsync();
        var text = measured.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        output.WriteLine(text);
        if (Environment.GetEnvironmentVariable("GRAYMOON_MCP_MEASURE_OUT") is { Length: > 0 } path)
            await File.WriteAllTextAsync(path, text.Replace("\r\n", "\n") + "\n");

        var a = Snapshot("a");
        var b = Snapshot("b");
        Assert.Equal(McpCapabilityPresets.All.Select(p => p.Label), ExpectedCounts.Select(e => e.Label));
        foreach (var (label, before, after) in ExpectedCounts)
        {
            var now = measured["catalog"]![label]!;
            Assert.Equal(before, a["catalog"]![label]!["tools"]!.GetValue<int>());
            Assert.Equal(before, b["catalog"]![label]!["tools"]!.GetValue<int>());
            Assert.Equal(after, now["tools"]!.GetValue<int>());
            Assert.DoesNotContain(now["names"]!.AsArray().Select(n => n!.GetValue<string>()), Absorbed.Contains);
            // Every other tool of the grant is still there: nothing but the four absorbed names left the list.
            Assert.Equal(
                a["catalog"]![label]!["names"]!.AsArray().Select(n => n!.GetValue<string>()).Except(Absorbed).Except(Removed)
                    .Select(n => Merged.TryGetValue(n, out var now) ? now : n).OfType<string>(),
                now["names"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.True(now["toolsListBytes"]!.GetValue<int>() < a["catalog"]![label]!["toolsListBytes"]!.GetValue<int>(), $"{label}: tools/list grew");
            output.WriteLine($"{label}: tools {before} -> {after}; tools/list bytes A {a["catalog"]![label]!["toolsListBytes"]} B {b["catalog"]![label]!["toolsListBytes"]} C {now["toolsListBytes"]}");
        }

        foreach (var size in Sizes)
        {
            foreach (var (name, _) in Tasks)
            {
                var before = a["transcripts"]![size.ToString()]![name]!;
                var now = measured["transcripts"]![size.ToString()]![name]!;
                Assert.True(now["calls"]!.GetValue<int>() <= before["calls"]!.GetValue<int>(), $"{name} at {size}: more calls");
                output.WriteLine($"{size} repositories, {name}: calls {before["calls"]} -> {now["calls"]}; request bytes {before["requestBytes"]} -> {now["requestBytes"]}; response bytes {before["responseBytes"]} -> {now["responseBytes"]}");
            }
        }
    }
}
