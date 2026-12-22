using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Mcp.Tools;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Mcp;

/// <summary>A CI system that is none of the real ones: what the tool needs is only <see cref="IWorkspaceCiProvider"/>.</summary>
internal sealed class FakeCi : IWorkspaceCiProvider, IWorkspaceCiProviderResolver
{
    /// <summary>The answers for one commit, in the order they are read; the last one stays.</summary>
    public Dictionary<string, Queue<CiCommitStatus>> Answers { get; } = [];

    public Dictionary<string, Func<IReadOnlyList<CiJobFailure>>> Failures { get; } = [];

    public List<CiCommitQuery> Queries { get; } = [];

    public WorkspaceCiProvider Kind => WorkspaceCiProvider.GitHubActions;

    public bool IsEnabled { get; init; } = true;

    public void Answer(string commit, params CiCommitStatus[] answers) => Answers[commit] = new Queue<CiCommitStatus>(answers);

    public Task<CiCommitStatus> ReadCommitStatusAsync(CiCommitQuery query, CancellationToken cancellationToken = default)
    {
        lock (Queries)
        {
            Queries.Add(query);
            var answers = Answers[query.Commit];
            return Task.FromResult(answers.Count > 1 ? answers.Dequeue() : answers.Peek());
        }
    }

    public Task<IReadOnlyList<CiJobFailure>> ReadFailuresAsync(int repositoryId, string runId, int maxLogs, CancellationToken cancellationToken = default) =>
        Task.FromResult(Failures[runId]());

    public IWorkspaceCiProvider Get(WorkspaceCiProvider provider) => this;

    public Task<IWorkspaceCiProvider> GetForWorkspaceAsync(int workspaceId, CancellationToken cancellationToken = default) => Task.FromResult<IWorkspaceCiProvider>(this);

    public Task<IReadOnlyDictionary<int, RepositoryActionsPersistedState>> GetPersistedStatusesAsync(int workspaceId, WorkspaceFeatureContextId? featureContextId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<ActionStatusInfo>?> RefreshStatusesAsync(WorkspaceFeatureContextId? featureContextId, int workspaceRepositoryId, GitHubRepositoryEntry repository, string branch, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public IPushCiRunWatch CreatePushRunWatch(OverlayCommandTerminalService? overlayTerminal) => throw new NotSupportedException();
}

/// <summary>Records that the caller waited for the Git events on their way, and applies them when it does.</summary>
internal sealed class FakeSyncBarrier(Func<Task>? apply = null) : IWorkerSyncNotificationBarrier
{
    public Func<Task>? Apply { get; set; } = apply;

    public int Waits { get; private set; }

    public async Task WaitForPendingAsync(int workspaceId, CancellationToken cancellationToken)
    {
        Waits++;
        if (Apply is { } work)
            await work();
    }
}

/// <summary>
/// gm_ci: one call for the CI of a whole context, whatever CI system answers. A commit CI never saw and an answer
/// nobody gave are never green, and a failure comes with the lines that say why.
/// </summary>
public sealed class McpCiToolTests
{
    private static string Commit(int i) => new((char)('a' + i), 40);

    private static CiCommitStatus One(CiState state, string id = "1") => CiCommitStatus.Of([new CiRun(id, "build", state, $"https://ci.example.com/{id}")]);

    private static async Task<JsonElement> CallAsync(McpClient client, object arguments) =>
        McpResultReader.Read(await client.CallToolAsync("gm_ci", JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(arguments)))).Payload;

    /// <summary>Pushed and clean repositories on topic, one dependency level each, in both the main context and one Feature with other commits.</summary>
    private static async Task<(McpTestServer Server, int WorkspaceId, int ContextId, int[] Ids)> StartAsync(FakeCi ci, int repositories, Action<IServiceCollection>? configure = null)
    {
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton<IWorkspaceCiProviderResolver>(ci);
            s.AddSingleton(new McpCiWait(TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(20)));
            configure?.Invoke(s);
        });
        var (workspaceId, contextId) = await server.AddWorkspaceAsync("alpha", repositories: repositories);
        await using var db = await server.CreateDbAsync();
        var links = await db.WorkspaceRepositories.Where(l => l.WorkspaceId == workspaceId).OrderBy(l => l.WorkspaceRepositoryId).ToListAsync();
        for (var i = 0; i < links.Count; i++)
        {
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = contextId, WorkspaceRepositoryId = links[i].WorkspaceRepositoryId,
                BranchName = "topic", HeadCommit = Commit(i), BranchHasUpstream = true, DefaultBranchAheadCommits = 1, DependencyLevel = i + 1,
            });
        }

        await db.SaveChangesAsync();
        return (server, workspaceId, contextId, links.Select(l => l.RepositoryId).ToArray());
    }

    private static async Task SetAsync(McpTestServer server, int contextId, int index, Action<WorkspaceRepositoryContextState> change)
    {
        await using var db = await server.CreateDbAsync();
        var state = (await db.WorkspaceRepositoryContextStates.Where(s => s.WorkspaceFeatureContextId == contextId).OrderBy(s => s.WorkspaceRepositoryId).ToListAsync())[index];
        change(state);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task One_call_names_the_green_repositories_and_says_why_a_red_one_failed()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Passed));
        ci.Answer(Commit(1), One(CiState.Failed, "77"));
        ci.Failures["77"] = () => [new CiJobFailure("5", "test", "Run tests", ["restoring", "Program.cs(3,1): error CS1002: ; expected", "token=ghp_abcdefghijklmnopqrstuvwxyz0123456789", "done"])];
        var (server, workspaceId, _, ids) = await StartAsync(ci, 2);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var payload = await CallAsync(client, new { workspaceId });

        Assert.Equal("failed", payload.GetProperty("state").GetString());
        Assert.Equal(["alpha-repo0"], payload.GetProperty("passed").EnumerateArray().Select(p => p.GetString()!));
        var red = Assert.Single(payload.GetProperty("repositories").EnumerateArray());
        Assert.Equal(ids[1], red.GetProperty("id").GetInt32());
        var job = Assert.Single(red.GetProperty("failedJobs").EnumerateArray());
        Assert.Equal("Run tests", job.GetProperty("step").GetString());
        Assert.Contains("error CS1002", job.GetProperty("log").GetRawText());
        Assert.DoesNotContain("ghp_abcdef", payload.GetRawText());
    }

    [Fact]
    public async Task A_commit_that_is_not_pushed_is_never_reported_with_the_result_of_the_one_before()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Passed));
        ci.Answer(Commit(1), One(CiState.Passed));
        var (server, workspaceId, contextId, _) = await StartAsync(ci, 2);
        await using var owned = server;
        await SetAsync(server, contextId, 1, s => s.OutgoingCommits = 1);
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var payload = await CallAsync(client, new { workspaceId });

        Assert.Equal("not_pushed", payload.GetProperty("state").GetString());
        Assert.Equal("not_pushed", Assert.Single(payload.GetProperty("repositories").EnumerateArray()).GetProperty("state").GetString());
        Assert.Equal([Commit(0)], ci.Queries.Select(q => q.Commit));
    }

    [Fact]
    public async Task An_answer_nobody_gave_is_unknown_and_not_green()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Passed));
        ci.Answer(Commit(1), CiCommitStatus.Unknown("The CI system did not answer."));
        var (server, workspaceId, _, _) = await StartAsync(ci, 2);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var (status, payload) = McpResultReader.Read(await client.CallToolAsync("gm_ci", new Dictionary<string, object?> { ["workspaceId"] = workspaceId }));

        Assert.Equal("result=matches coverage=partial", status);
        Assert.Equal("unknown", payload.GetProperty("state").GetString());
        Assert.Contains("did not answer", payload.GetProperty("repositories")[0].GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Waiting_follows_running_CI_to_green_and_stops_at_the_first_failure()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Queued), One(CiState.Running), One(CiState.Passed));
        ci.Answer(Commit(1), One(CiState.Passed));
        var (server, workspaceId, _, _) = await StartAsync(ci, 2);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        Assert.Equal("passed", (await CallAsync(client, new { workspaceId, wait = true })).GetProperty("state").GetString());
        // Only what was still running is read again.
        Assert.Equal((3, 1), (ci.Queries.Count(q => q.Commit == Commit(0)), ci.Queries.Count(q => q.Commit == Commit(1))));

        ci.Answer(Commit(0), One(CiState.Running));
        ci.Answer(Commit(1), One(CiState.Running), One(CiState.Failed, "9"));
        ci.Failures["9"] = () => throw new HttpRequestException("503");
        var failed = await CallAsync(client, new { workspaceId, wait = true });
        Assert.Equal("failed", failed.GetProperty("state").GetString());
        Assert.Contains("1 pending", failed.GetProperty("nextAction").GetString());
        // The failure is reported though its log could not be read, and the answer says so.
        Assert.Contains("could not be read", failed.GetProperty("repositories")[1].GetProperty("error").GetString());
    }

    /// <summary>
    /// Regression (2026-12-22): GrayMoon looked idle while an agent waited for CI. The wait is shown while it goes on,
    /// stays for the next call when CI still runs, and goes at once when CI finished or nothing was waited for.
    /// </summary>
    [Fact]
    public async Task A_wait_is_shown_while_it_goes_on_and_until_the_agent_can_call_again()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running));
        ci.Answer(Commit(1), CiCommitStatus.Of([]) with { State = CiState.None });
        var (server, workspaceId, contextId, _) = await StartAsync(ci, 2, s => s.AddSingleton(new McpCiWait(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20))));
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        var waits = server.Services.GetRequiredService<McpCiWaits>();

        await CallAsync(client, new { workspaceId });
        Assert.Empty(waits.List());

        Assert.Equal("running", (await CallAsync(client, new { workspaceId, wait = true })).GetProperty("state").GetString());
        var shown = Assert.Single(waits.List());
        Assert.Equal((workspaceId, contextId), (shown.WorkspaceId, shown.ContextId));
        // The repository without CI is not counted.
        Assert.Equal((0, 1), (shown.Progress.Wait!.Found, shown.Progress.Wait.Needed));

        ci.Answer(Commit(0), One(CiState.Running), One(CiState.Passed));
        await CallAsync(client, new { workspaceId, wait = true });
        Assert.Empty(waits.List());
    }

    [Fact]
    public async Task Without_wait_it_answers_at_once_and_a_push_still_on_its_way_is_applied_first()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running));
        var barrier = new FakeSyncBarrier();
        var (server, workspaceId, contextId, _) = await StartAsync(ci, 1, s => s.AddSingleton<IWorkerSyncNotificationBarrier>(barrier));
        await using var owned = server;
        await SetAsync(server, contextId, 0, s => s.OutgoingCommits = 1);
        barrier.Apply = () => SetAsync(server, contextId, 0, s => s.OutgoingCommits = 0);
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var payload = await CallAsync(client, new { workspaceId });

        Assert.Equal("running", payload.GetProperty("state").GetString());
        Assert.Single(ci.Queries);
        Assert.Equal(1, barrier.Waits);
    }

    /// <summary>The same repository is on another commit in a Feature; the shared link knows only one of them.</summary>
    [Fact]
    public async Task A_Feature_asks_about_its_own_commit()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(9), One(CiState.Passed));
        var (server, workspaceId, _, _) = await StartAsync(ci, 1);
        await using var owned = server;
        int featureContextId;
        await using (var db = await server.CreateDbAsync())
        {
            var now = DateTime.UtcNow;
            var feature = new WorkspaceFeature { WorkspaceId = workspaceId, Name = "login", LifecycleState = WorkspaceFeatureLifecycleState.Ready, CreatedAt = now, UpdatedAt = now };
            db.WorkspaceFeatures.Add(feature);
            await db.SaveChangesAsync();
            var context = new WorkspaceFeatureContext { WorkspaceId = workspaceId, Kind = WorkspaceFeatureContextKind.Feature, WorkspaceFeatureId = feature.WorkspaceFeatureId, CreatedAt = now };
            db.WorkspaceFeatureContexts.Add(context);
            await db.SaveChangesAsync();
            featureContextId = context.WorkspaceFeatureContextId;
            var link = await db.WorkspaceRepositories.SingleAsync(l => l.WorkspaceId == workspaceId);
            db.WorkspaceFeatureRepositories.Add(new WorkspaceFeatureRepository
            {
                WorkspaceFeatureContextId = featureContextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, WorktreePath = @"C:\example\login\alpha-repo0", State = WorkspaceFeatureRepositoryState.Ready, CreatedAt = now,
            });
            db.WorkspaceRepositoryContextStates.Add(new WorkspaceRepositoryContextState
            {
                WorkspaceFeatureContextId = featureContextId, WorkspaceRepositoryId = link.WorkspaceRepositoryId, BranchName = "login", HeadCommit = Commit(9), BranchHasUpstream = true, DefaultBranchAheadCommits = 1,
            });
            await db.SaveChangesAsync();
        }

        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        Assert.Equal("passed", (await CallAsync(client, new { workspaceId, contextId = featureContextId })).GetProperty("state").GetString());
        Assert.Equal(("login", Commit(9)), (Assert.Single(ci.Queries).Branch, ci.Queries[0].Commit));
    }

    [Fact]
    public async Task A_workspace_without_CI_is_refused_rather_than_called_green()
    {
        var (server, workspaceId, _, _) = await StartAsync(new FakeCi { IsEnabled = false }, 1);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        Assert.Equal("NotSupportedByProfile", (await CallAsync(client, new { workspaceId })).GetProperty("reason").GetString());
    }
}
