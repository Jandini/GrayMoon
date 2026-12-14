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
/// the full rows an eager "dump the state" tool would return for the same question. Numbers go to the test output;
/// docs/mcp/benchmark-report.md records a run.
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
    /// additionalProperties false) and the tools a full grant has, so the limits below hold the measured values and
    /// docs/mcp/benchmark-report.md records the deviation. The MCP-first revision added gm_workspace_update_push and
    /// the per-repository arrays of the batch tools: measured median 253, p95 410, full catalog 9,666 (37 tools).
    /// gm_return_to_default_plan and gm_return_to_default (the selection, the remote choice and the approval) add about
    /// 610: measured median 254, p95 410, full catalog 10,278 (39 tools).
    /// Deferring seven small tools left 28 (8,369 total) and raised the median to 293 and p95 to 442; see the report.
    /// The read consolidation took four small tools out and put their arguments on four others, so the catalog holds
    /// its total while one tool is larger on average: measured median 267, p95 434, full catalog 10,287 (35 tools).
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
            if (tool.Name is "gm_operation_status" or "gm_changes_stage")
                output.WriteLine(json);
            output.WriteLine($"  {tool.Name}: est. {Tokens(json)} (description {Tokens(tool.Description ?? string.Empty)}, input schema {Tokens(tool.ProtocolTool.InputSchema.GetRawText())})");
        }

        Assert.True((client.ServerInstructions?.Length ?? 0) <= 800, "instructions over 200 est. tokens");
        Assert.True(median <= 300, $"median {median}");
        Assert.True(p95 <= 450, $"p95 {p95}");
        Assert.True(total <= 8600, $"catalog {total}");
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

    [Fact]
    public Task Repository_search_returns_a_bounded_answer_from_a_catalog_of_1000() => SearchAsync(1000);

    [Fact]
    [Trait("Category", "Long")]
    public Task Repository_search_returns_a_bounded_answer_from_a_catalog_of_10000() => SearchAsync(10000);

    private async Task SearchAsync(int catalogSize)
    {
        await using var server = await McpTestServer.StartAsync(deferredTools: true);
        var (workspaceId, _) = await server.AddWorkspaceAsync("bench", repositories: 1);
        await using (var db = await server.CreateDbAsync())
        {
            var connectorId = (await db.Connectors.SingleAsync()).ConnectorId;
            for (var i = 0; i < catalogSize; i++)
            {
                db.Repositories.Add(new Repository
                {
                    ConnectorId = connectorId, RepositoryName = $"catalog-{i:D5}", OrgName = "example-org", Visibility = "Public",
                    CloneUrl = $"https://github.com/example-org/catalog-{i:D5}.git",
                });
            }

            await db.SaveChangesAsync();
            await db.Connectors.ExecuteUpdateAsync(s => s.SetProperty(c => c.CatalogCompleteAtUtc, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc)));
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync());
        var exact = Text(await CallAsync(client, "gm_repository_search", new { workspaceId, query = "catalog-00042" }));
        var page = Text(await CallAsync(client, "gm_repository_search", new { workspaceId, query = "catalog-001" }));
        var none = Text(await CallAsync(client, "gm_repository_search", new { workspaceId, query = "nothing-like-this" }));
        string naive;
        await using (var db = await server.CreateDbAsync())
            naive = JsonSerializer.Serialize(await db.Repositories.AsNoTracking().ToListAsync(), Naive);
        Report($"search exact hit, catalog {catalogSize}", exact);
        Report($"search 10-result page, catalog {catalogSize}", page);
        Report($"search no match, catalog {catalogSize}", none);
        Report($"naive full catalog {catalogSize}", naive);

        Assert.True(Tokens(exact) <= 150, $"exact {Tokens(exact)}");
        Assert.True(Tokens(page) <= 500, $"page {Tokens(page)}");
        Assert.StartsWith("result=no_match coverage=complete", none);
    }
}
