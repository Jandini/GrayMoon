using System.Text.Json;
using System.Text.Json.Serialization;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Mcp;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit.Abstractions;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>
/// Plan phase 7 payload budgets, measured on synthetic fixtures. Sizes are the exact text bytes the model receives;
/// "est. tokens" is characters / 4, a labelled estimate, not a tokenizer or a client's count. The naive baseline is
/// the full rows an eager "dump the state" tool would return for the same question. Numbers go to the test output.
/// </summary>
public sealed class McpPayloadBenchmarkTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions Naive = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static int Tokens(string text) => (text.Length + 3) / 4;

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static Task<CallToolResult> CallAsync(McpClient client, string tool, object arguments) =>
        client.CallToolAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments))).AsTask();

    private void Report(string what, string text) => output.WriteLine($"{what}: {text.Length} bytes, est. {Tokens(text)} tokens");

    /// <summary>
    /// Design budget: median 200, p95 400 est. tokens a tool, schema included, eager catalog about 8k. Measured after
    /// trimming (implicit id maximum, annotations.title, escaped apostrophes, shared argument text): median 234, p95
    /// 410, full catalog 8,865. The rest is the strict input schema the safety rules require (maxLength, maxItems,
/// additionalProperties false) and the tools a full grant has, so the limits below hold the measured values.
/// The MCP-first revision added gm_workspace_update_push and
    /// the per-repository arrays of the batch tools: measured median 253, p95 410, full catalog 9,666 (37 tools).
    /// gm_return_to_default (the selection, the remote choice and the approval) add about
    /// 610: measured median 254, p95 410, full catalog 10,278 (39 tools).
    /// Removing seven small tools left 28 (8,369 total) and raised the median to 293 and p95 to 442.
    /// The read consolidation took four small tools out and put their arguments on four others, so the catalog holds
    /// its total while one tool is larger on average: measured median 267, p95 434, full catalog 10,287 (35 tools).
    /// Collapsing the plan and execute pairs (2026-12-18) took out four tools that were small by themselves: total 7,867
    /// (24 tools), and the median rose to 363 because only the larger tools are left. The total is what a session pays.
    /// Reducing the set to the work GrayMoon does across repositories (2026-12-20) left 11 tools and 4,435 in
    /// total, 44% less. The median is 410 and p95 515, because each tool that is left has the arguments of several that are
    /// gone: the limit for one tool went up, and the limit for the total, which is what a session pays, came down to 4,500.
    /// gm_feature_add_repositories (2026-12-29) is a capability of its own and adds 318: measured 4,677 in total, and 5,031
    /// for a client that may ask for an authorization. repositoryIds of gm_feature_create adds 38: measured 4,715 and 5,069.
    /// gm_feature_repair (2026-12-29) adds 233: measured 4,948 and 5,302. The limits for the total are 4,975 and 5,325.
    /// McpCatalogExperimentTests compares the same catalogs in bytes against the stored earlier variants.
    /// </summary>
    [Theory]
    [InlineData(McpCapabilities.Default)]
    [InlineData(McpCapabilities.Read | McpCapabilities.LocalMutation | McpCapabilities.Commit | McpCapabilities.RemotePush | McpCapabilities.Destructive)]
    public async Task The_tool_catalog_stays_within_the_metadata_budgets(McpCapabilities capabilities)
    {
        await using var server = await McpTestServer.StartAsync();
        await using var client = await server.ConnectAsync(await server.GrantAsync("claude", capabilities));
        output.WriteLine($"grant: {capabilities}");

        var tools = await client.ListToolsAsync();
        var sizes = tools.Select(t => JsonSerializer.Serialize(t.ProtocolTool, McpJsonUtilities.DefaultOptions)).Select(Tokens).Order().ToList();
        var total = sizes.Sum();
        var median = sizes[sizes.Count / 2];
        var p95 = sizes[(int)Math.Ceiling(sizes.Count * 0.95) - 1];
        output.WriteLine($"tools: {tools.Count}; catalog est. {total} tokens; per tool median {median}, p95 {p95}, max {sizes[^1]}");
        output.WriteLine($"server instructions: {client.ServerInstructions?.Length ?? 0} characters");
        foreach (var tool in tools.OrderByDescending(t => JsonSerializer.Serialize(t.ProtocolTool, McpJsonUtilities.DefaultOptions).Length))
        {
            var json = JsonSerializer.Serialize(tool.ProtocolTool, McpJsonUtilities.DefaultOptions);
            if (tool.Name is "gm_operation" or "gm_changes_commit")
                output.WriteLine(json);
            output.WriteLine($"  {tool.Name}: est. {Tokens(json)} (description {Tokens(tool.Description ?? string.Empty)}, input schema {Tokens(tool.ProtocolTool.InputSchema.GetRawText())})");
        }

        Assert.True((client.ServerInstructions?.Length ?? 0) <= 800, "instructions over 200 est. tokens");
        Assert.True(median <= 420, $"median {median}");
        Assert.True(p95 <= 520, $"p95 {p95}");
        Assert.True(total <= 4975, $"catalog {total}");
    }

    /// <summary>
    /// A client that may ask for more in one Feature at a time is listed gm_authorization on top of the tools it may ask
    /// for. The other clients pay nothing for it.
    /// </summary>
    [Fact]
    public async Task The_tool_that_asks_for_an_authorization_stays_within_the_budget_of_one_tool()
    {
        await using var server = await McpTestServer.StartAsync();
        var token = (await server.Grants.CreateAsync("claude", McpCapabilities.Default | McpCapabilities.Destructive,
            maxCapabilities: McpCapabilities.Commit | McpCapabilities.RemotePush)).Token;
        await using var client = await server.ConnectAsync(token);

        var sizes = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => Tokens(JsonSerializer.Serialize(t.ProtocolTool, McpJsonUtilities.DefaultOptions)));
        output.WriteLine($"tools: {sizes.Count}; catalog est. {sizes.Values.Sum()} tokens; gm_authorization {sizes["gm_authorization"]}");

        Assert.True(sizes["gm_authorization"] <= 520, $"gm_authorization {sizes["gm_authorization"]}");
        Assert.True(sizes.Where(s => s.Key != "gm_authorization").Sum(s => s.Value) <= 4975);
        // What a session of such a client pays: every tool, gm_merge included. Measured 5,302.
        Assert.Contains("gm_merge", sizes.Keys);
        var total = sizes.Values.Sum();
        Assert.True(total <= 5325, $"The catalog of an opted-in client that may ask to merge is est. {total} tokens; the limit is 5325.");
    }

    [Fact]
    public void An_id_bound_that_is_not_advertised_is_still_enforced()
    {
        var id = McpProperty.Integer("repositoryId", "Repository id.");

        Assert.False(id.ToJson().ContainsKey("maximum"));
        Assert.NotNull(id.Validate(JsonDocument.Parse("2147483648").RootElement));
        Assert.NotNull(id.Validate(JsonDocument.Parse("0").RootElement));
        Assert.Null(id.Validate(JsonDocument.Parse("2147483647").RootElement));
        Assert.True(McpProperty.Integer("waitMs", "d", minimum: 0, maximum: 15000).ToJson().ContainsKey("maximum"));
    }

    private static async Task<(int WorkspaceId, int ContextId)> SeedStatusAsync(McpTestServer server, int repositories, int needingAttention)
    {
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("bench", repositories: repositories);
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < links.Count; i++)
        {
            var attention = i < needingAttention;
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                BranchName = attention ? "topic" : "main", SyncStatus = RepoSyncStatus.InSync, OutgoingCommits = attention ? 2 : 0, IncomingCommits = 0,
                DependencyLevel = 1 + i % 5, HeadCommit = $"{i:x4}456789abcdef0123456789abcdef01234567", GitVersion = $"1.{i}.0",
            });
            db.WorkspaceGitContextRepositoryStatuses.Add(new WorkspaceGitContextRepositoryStatus
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId, WorkerScannedAt = now, PersistedAt = now,
            });
        }

        await db.SaveChangesAsync();
        return (workspaceId, contextId);
    }

    private static async Task<string> NaiveStatusAsync(McpTestServer server, int workspaceId, int contextId)
    {
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.AsNoTracking().Where(l => l.WorkspaceId == workspaceId).ToListAsync();
        var repositories = await db.Repositories.AsNoTracking().ToListAsync();
        var states = await db.WorkspaceRepositoryContextStates.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == contextId).ToListAsync();
        var git = await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == contextId).ToListAsync();
        return JsonSerializer.Serialize(new { links, repositories, states, git }, Naive);
    }

    [Fact]
    public Task Workspace_status_of_28_repositories_is_a_fraction_of_the_full_state_and_within_budget() => StatusAsync(28, 3);

    [Fact]
    [Trait("Category", "Long")]
    public Task Workspace_status_of_100_repositories_is_a_fraction_of_the_full_state_and_within_budget() => StatusAsync(100, 5);

    private async Task StatusAsync(int repositories, int needingAttention)
    {
        await using var server = await McpTestServer.StartAsync();
        var (workspaceId, contextId) = await SeedStatusAsync(server, repositories, needingAttention);
        await using var client = await server.ConnectAsync(await server.GrantAsync());

        var attention = Text(await CallAsync(client, "gm_workspace_status", new { workspaceId }));
        var all = Text(await CallAsync(client, "gm_workspace_status", new { workspaceId, select = "all" }));
        var naive = await NaiveStatusAsync(server, workspaceId, contextId);
        Report($"status {repositories} repos, default (attention)", attention);
        Report($"status {repositories} repos, select=all", all);
        Report($"naive full state {repositories} repos", naive);
        output.WriteLine($"reduction default vs naive: {100 - 100 * attention.Length / naive.Length}%; select=all vs naive: {100 - 100 * all.Length / naive.Length}%");

        Assert.True(Tokens(attention) <= 800, $"default {Tokens(attention)}");
        Assert.True(attention.Length * 2 <= naive.Length, "default not at least 50% smaller than the naive state");
        if (repositories <= 28)
            Assert.True(Tokens(all) <= 1500, $"select=all {Tokens(all)}");
    }
}
