using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.Mcp;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Tests.Agents;

/// <summary>A CI system that is none of the real ones: what the tool needs is only <see cref="IWorkspaceCiProvider"/>.</summary>
internal sealed class FakeCi : IWorkspaceCiProvider, IWorkspaceCiProviderResolver
{
    /// <summary>The answers for one commit, in the order they are read; the last one stays.</summary>
    public Dictionary<string, Queue<CiCommitStatus>> Answers { get; } = [];

    public Dictionary<string, Func<IReadOnlyList<CiJobFailure>>> Failures { get; } = [];

    public List<CiCommitQuery> Queries { get; } = [];

    /// <summary>When each of <see cref="Queries"/> was asked, by <see cref="Clock"/>.</summary>
    public List<DateTimeOffset> ReadAt { get; } = [];

    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>Runs before an answer is given: a CI system that takes its time.</summary>
    public Func<CancellationToken, Task>? BeforeAnswer { get; set; }

    public WorkspaceCiProvider Kind => WorkspaceCiProvider.GitHubActions;

    public bool IsEnabled { get; init; } = true;

    public void Answer(string commit, params CiCommitStatus[] answers) => Answers[commit] = new Queue<CiCommitStatus>(answers);

    public async Task<CiCommitStatus> ReadCommitStatusAsync(CiCommitQuery query, CancellationToken cancellationToken = default)
    {
        if (BeforeAnswer is { } before)
            await before(cancellationToken);
        lock (Queries)
        {
            Queries.Add(query);
            ReadAt.Add(Clock.GetUtcNow());
            var answers = Answers[query.Commit];
            return answers.Count > 1 ? answers.Dequeue() : answers.Peek();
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

    private static Task<CallToolResult> StartWaitAsync(McpClient client, int workspaceId, IProgress<ProgressNotificationValue>? progress = null) =>
        client.CallToolAsync("gm_ci", new Dictionary<string, object?> { ["workspaceId"] = workspaceId, ["wait"] = true }, progress).AsTask();

    private static JsonElement Payload(CallToolResult result) => McpResultReader.Read(result).Payload;

    private static string? NextAction(JsonElement payload) => payload.TryGetProperty("nextAction", out var next) ? next.GetString() : null;

    /// <summary>Moves the server's clock from timer to timer while a gm_ci call waits. Created before the first call.</summary>
    private sealed class WaitClock(McpTestServer server)
    {
        /// <summary>The end of the wait, the next read and the next progress message.</summary>
        private const int TimersOfAWait = 3;

        private readonly int _idle = server.Clock.ArmedTimers;

        /// <summary>True once the call has done all it does at this moment and waits for the clock; false when it answered.</summary>
        public async Task<bool> IsWaitingAsync(Task call)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!call.IsCompleted)
            {
                if (server.Clock.ArmedTimers >= _idle + TimersOfAWait)
                    return true;
                await Task.Delay(1, deadline.Token);
            }

            return false;
        }

        public async Task<CallToolResult> AnswerAsync(Task<CallToolResult> call)
        {
            while (await IsWaitingAsync(call))
                server.Clock.Advance(server.Clock.NextTimerDelay!.Value);
            return await call;
        }
    }

    private static CiCommitStatus NotStarted { get; } = new(CiState.NotStarted, [], "No run for this commit yet; pushes to topic start workflows.");

    private const string NeverStarted = "No CI run started for this commit within 5 minutes.";

    /// <summary>Pushed and clean repositories on topic, one dependency level each, in both the main context and one Feature with other commits.</summary>
    private static async Task<(McpTestServer Server, int WorkspaceId, int ContextId, int[] Ids)> StartAsync(FakeCi ci, int repositories, Action<IServiceCollection>? configure = null)
    {
        var server = await McpTestServer.StartAsync(s =>
        {
            s.AddSingleton<IWorkspaceCiProviderResolver>(ci);
            configure?.Invoke(s);
        });
        ci.Clock = server.Clock;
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
        var clock = new WaitClock(server);

        Assert.Equal("passed", Payload(await clock.AnswerAsync(StartWaitAsync(client, workspaceId))).GetProperty("state").GetString());
        // Only what was still running is read again.
        Assert.Equal((3, 1), (ci.Queries.Count(q => q.Commit == Commit(0)), ci.Queries.Count(q => q.Commit == Commit(1))));

        ci.Answer(Commit(0), One(CiState.Running));
        ci.Answer(Commit(1), One(CiState.Running), One(CiState.Failed, "9"));
        ci.Failures["9"] = () => throw new HttpRequestException("503");
        var failed = Payload(await clock.AnswerAsync(StartWaitAsync(client, workspaceId)));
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
        var (server, workspaceId, contextId, _) = await StartAsync(ci, 2);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        var waits = server.Services.GetRequiredService<McpCiWaits>();
        var clock = new WaitClock(server);

        await CallAsync(client, new { workspaceId });
        Assert.Empty(waits.List());

        var call = StartWaitAsync(client, workspaceId);
        Assert.True(await clock.IsWaitingAsync(call));
        Assert.Single(waits.List());
        Assert.Equal("running", Payload(await clock.AnswerAsync(call)).GetProperty("state").GetString());
        var shown = Assert.Single(waits.List());
        Assert.Equal((workspaceId, contextId), (shown.WorkspaceId, shown.ContextId));
        // The repository without CI is not counted.
        Assert.Equal((0, 1), (shown.Progress.Wait!.Found, shown.Progress.Wait.Needed));

        ci.Answer(Commit(0), One(CiState.Running), One(CiState.Passed));
        await clock.AnswerAsync(StartWaitAsync(client, workspaceId));
        Assert.Empty(waits.List());
    }

    /// <summary>Codex keeps a call 280 seconds, so the wait ends there and not at the 45 seconds of a call without progress.</summary>
    [Theory]
    [InlineData(1, 30)]
    [InlineData(20, 40)]
    public async Task It_reads_often_in_the_first_minute_and_then_slower_the_more_repositories_are_open(int repositories, int later)
    {
        var ci = new FakeCi();
        for (var i = 0; i < repositories; i++)
            ci.Answer(Commit(i), One(CiState.Running));
        var (server, workspaceId, _, _) = await StartAsync(ci, repositories);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync("codex", McpCapabilities.Read));
        var start = server.Clock.GetUtcNow();

        var payload = Payload(await new WaitClock(server).AnswerAsync(StartWaitAsync(client, workspaceId, new Progress<ProgressNotificationValue>())));

        Assert.Equal($"{repositories} pending: call again with wait: true.", NextAction(payload));
        Assert.Equal(TimeSpan.FromSeconds(280), server.Clock.GetUtcNow() - start);
        List<int> expected = [0, 6, 12, 18, 24, 30, 36, 42, 48, 54, 60];
        for (var at = 60 + later; at < 280; at += later)
            expected.Add(at);
        Assert.Equal(expected, ci.ReadAt.Select(t => (int)(t - start).TotalSeconds).Distinct());
        Assert.Equal(expected.Count * repositories, ci.ReadAt.Count);
    }

    /// <summary>Regression: one read GitHub did not answer ended the wait for its repository, though the next read would have worked.</summary>
    [Fact]
    public async Task A_repository_without_an_answer_is_read_again_during_the_wait()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running), CiCommitStatus.WithoutAnswer("503"), CiCommitStatus.WithoutAnswer("503"), One(CiState.Passed));
        // Without an answer before the wait, and read again because the other one is waited for.
        ci.Answer(Commit(1), CiCommitStatus.WithoutAnswer("503"), One(CiState.Passed));
        var (server, workspaceId, _, _) = await StartAsync(ci, 2);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var payload = Payload(await new WaitClock(server).AnswerAsync(StartWaitAsync(client, workspaceId)));

        Assert.Equal("passed", payload.GetProperty("state").GetString());
        Assert.Null(NextAction(payload));
        Assert.Equal((4, 2), (ci.Queries.Count(q => q.Commit == Commit(0)), ci.Queries.Count(q => q.Commit == Commit(1))));
        Assert.Empty(server.Services.GetRequiredService<McpCiWaits>().List());
    }

    [Fact]
    public async Task No_answer_until_the_wait_limit_is_unknown_with_the_last_error_and_the_agent_calls_again()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running), CiCommitStatus.WithoutAnswer("first error"), CiCommitStatus.WithoutAnswer("last error"));
        var (server, workspaceId, _, _) = await StartAsync(ci, 1);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        var start = server.Clock.GetUtcNow();

        var payload = Payload(await new WaitClock(server).AnswerAsync(StartWaitAsync(client, workspaceId)));

        // No progress token: the call may stay silent for 45 seconds only.
        Assert.Equal(McpCallWait.SilentLimit, server.Clock.GetUtcNow() - start);
        Assert.Equal("unknown", payload.GetProperty("state").GetString());
        Assert.Equal("last error", payload.GetProperty("repositories")[0].GetProperty("detail").GetString());
        Assert.Equal("1 without an answer: call again with wait: true.", NextAction(payload));
        Assert.Single(server.Services.GetRequiredService<McpCiWaits>().List());
    }

    [Fact]
    public async Task No_answer_and_nothing_else_pending_is_reported_without_a_wait()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), CiCommitStatus.WithoutAnswer("503"));
        var (server, workspaceId, _, _) = await StartAsync(ci, 1);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var payload = Payload(await StartWaitAsync(client, workspaceId));

        Assert.Equal("unknown", payload.GetProperty("state").GetString());
        Assert.Null(NextAction(payload));
        Assert.Single(ci.Queries);
    }

    /// <summary>The provider did answer, so the same unknown state is a result here: reading again does not change it.</summary>
    [Fact]
    public async Task A_conclusion_nobody_knows_ends_the_wait_of_its_repository()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running), One(CiState.Unknown));
        ci.Answer(Commit(1), One(CiState.Running), One(CiState.Running), One(CiState.Running), One(CiState.Passed));
        var (server, workspaceId, _, _) = await StartAsync(ci, 2);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));

        var payload = Payload(await new WaitClock(server).AnswerAsync(StartWaitAsync(client, workspaceId)));

        Assert.Equal("unknown", payload.GetProperty("state").GetString());
        Assert.Null(NextAction(payload));
        Assert.Equal((2, 4), (ci.Queries.Count(q => q.Commit == Commit(0)), ci.Queries.Count(q => q.Commit == Commit(1))));
    }

    [Fact]
    public async Task A_run_that_never_starts_is_waited_for_five_minutes_and_is_never_green()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), NotStarted);
        var (server, workspaceId, _, _) = await StartAsync(ci, 1);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        var start = server.Clock.GetUtcNow();

        var payload = Payload(await new WaitClock(server).AnswerAsync(StartWaitAsync(client, workspaceId, new Progress<ProgressNotificationValue>())));

        Assert.Equal(TimeSpan.FromMinutes(5), server.Clock.GetUtcNow() - start);
        Assert.Equal("not_started", payload.GetProperty("state").GetString());
        Assert.Equal(1, payload.GetProperty("counts").GetProperty("not_started").GetInt32());
        Assert.Equal(NeverStarted, payload.GetProperty("repositories")[0].GetProperty("detail").GetString());
        Assert.Null(NextAction(payload));
        Assert.Empty(server.Services.GetRequiredService<McpCiWaits>().List());
    }

    [Fact]
    public async Task The_five_minutes_go_on_in_the_next_call_and_a_new_commit_gets_its_own()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), NotStarted);
        ci.Answer(Commit(5), NotStarted);
        var (server, workspaceId, contextId, _) = await StartAsync(ci, 1);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        var waits = server.Services.GetRequiredService<McpCiWaits>();
        var clock = new WaitClock(server);
        var start = server.Clock.GetUtcNow();

        Assert.Equal("1 pending: call again with wait: true.", NextAction(Payload(await clock.AnswerAsync(StartWaitAsync(client, workspaceId)))));

        // Far longer than the Agents page shows the wait of the first call.
        server.Clock.Advance(TimeSpan.FromSeconds(230));
        Assert.Empty(waits.List());
        var second = Payload(await clock.AnswerAsync(StartWaitAsync(client, workspaceId)));
        Assert.Equal(TimeSpan.FromMinutes(5), server.Clock.GetUtcNow() - start);
        Assert.Equal(NeverStarted, second.GetProperty("repositories")[0].GetProperty("detail").GetString());
        Assert.Null(NextAction(second));

        // Answered at once from now on, with and without wait.
        Assert.Null(NextAction(Payload(await StartWaitAsync(client, workspaceId))));
        Assert.Null(NextAction(await CallAsync(client, new { workspaceId })));

        await SetAsync(server, contextId, 0, s => s.HeadCommit = Commit(5));
        start = server.Clock.GetUtcNow();
        Assert.Equal("1 pending: call again with wait: true.", NextAction(Payload(await clock.AnswerAsync(StartWaitAsync(client, workspaceId)))));
        Assert.Equal(McpCallWait.SilentLimit, server.Clock.GetUtcNow() - start);
    }

    [Fact]
    public async Task A_run_that_never_started_is_not_read_again_while_others_are_waited_for()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), NotStarted);
        ci.Answer(Commit(1), One(CiState.Running));
        var (server, workspaceId, _, _) = await StartAsync(ci, 2);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        Assert.Equal("2 pending: call again with wait: true.", NextAction(await CallAsync(client, new { workspaceId })));
        server.Clock.Advance(McpCiWaits.RunStartLimit);
        ci.Queries.Clear();
        ci.Answer(Commit(1), One(CiState.Running), One(CiState.Running), One(CiState.Passed));

        var payload = Payload(await new WaitClock(server).AnswerAsync(StartWaitAsync(client, workspaceId)));

        Assert.Equal("not_started", payload.GetProperty("state").GetString());
        Assert.Equal(["alpha-repo1"], payload.GetProperty("passed").EnumerateArray().Select(p => p.GetString()!));
        Assert.Equal((1, 3), (ci.Queries.Count(q => q.Commit == Commit(0)), ci.Queries.Count(q => q.Commit == Commit(1))));
    }

    /// <summary>The end of the wait breaks off a read that takes too long; what was read before it is the answer.</summary>
    [Fact]
    public async Task A_read_that_does_not_end_does_not_hold_the_answer_back()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running));
        var (server, workspaceId, _, _) = await StartAsync(ci, 1);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        var call = StartWaitAsync(client, workspaceId);
        Assert.True(await new WaitClock(server).IsWaitingAsync(call));
        ci.BeforeAnswer = token => Task.Delay(Timeout.InfiniteTimeSpan, token);

        server.Clock.Advance(McpCallWait.SilentLimit);

        var payload = Payload(await call.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal("running", payload.GetProperty("state").GetString());
        Assert.Equal("1 pending: call again with wait: true.", NextAction(payload));
    }

    [Fact]
    public async Task When_GrayMoon_closes_the_wait_answers_with_what_it_read_last()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running));
        var (server, workspaceId, _, _) = await StartAsync(ci, 1);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        var call = StartWaitAsync(client, workspaceId);
        Assert.True(await new WaitClock(server).IsWaitingAsync(call));

        server.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

        var payload = Payload(await call.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal("running", payload.GetProperty("state").GetString());
        Assert.Equal("1 pending: call again with wait: true.", NextAction(payload));
        Assert.Single(ci.Queries);
    }

    [Fact]
    public async Task A_revoked_grant_ends_the_wait_and_the_Agents_page_shows_it_no_longer()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running));
        var (server, workspaceId, _, _) = await StartAsync(ci, 1);
        await using var owned = server;
        var (grant, token) = await server.Grants.CreateAsync("claude", McpCapabilities.Read);
        await using var client = await server.ConnectAsync(token);
        var call = StartWaitAsync(client, workspaceId);
        Assert.True(await new WaitClock(server).IsWaitingAsync(call));

        await server.Grants.RevokeAsync(grant.GrantId);

        var payload = Payload(await call.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal("CapabilityRequired", payload.GetProperty("reason").GetString());
        Assert.Empty(server.Services.GetRequiredService<McpCiWaits>().List());
    }

    /// <summary>A person closes the Workspace to agents while the call waits: nothing read for it is given out any more.</summary>
    [Fact]
    public async Task A_Workspace_closed_during_the_wait_is_refused_and_its_results_stay_in_GrayMoon()
    {
        var ci = new FakeCi();
        ci.Answer(Commit(0), One(CiState.Running));
        var (server, workspaceId, _, _) = await StartAsync(ci, 1);
        await using var owned = server;
        await using var client = await server.ConnectAsync(await server.GrantAsync(capabilities: McpCapabilities.Read));
        var call = StartWaitAsync(client, workspaceId);
        Assert.True(await new WaitClock(server).IsWaitingAsync(call));
        await using (var db = await server.CreateDbAsync())
            await db.Workspaces.Where(w => w.WorkspaceId == workspaceId).ExecuteUpdateAsync(s => s.SetProperty(w => w.McpEnabled, false));

        server.Clock.Advance(McpCallWait.SilentLimit);

        var payload = Payload(await call.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal("WorkspaceNotFoundOrInaccessible", payload.GetProperty("reason").GetString());
        Assert.False(payload.TryGetProperty("repositories", out _));
        Assert.Empty(server.Services.GetRequiredService<McpCiWaits>().List());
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
