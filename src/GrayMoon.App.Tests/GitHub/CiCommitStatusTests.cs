using System.Net;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Ci;
using GrayMoon.App.Services.GitHub;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>How GitHub Actions' answers become the neutral CI states, and which lines of a log say why a job failed.</summary>
public sealed class CiCommitStatusTests
{
    private static GitHubWorkflowRunDto Run(long id, string sha, string @event = "push", string status = "completed", string? conclusion = "success", long workflow = 1) =>
        new() { Id = id, WorkflowId = workflow, Name = "build", Event = @event, HeadSha = sha, Status = status, Conclusion = conclusion, CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(id) };

    [Fact]
    public void Only_the_newest_run_of_each_workflow_for_exactly_this_commit_counts()
    {
        var runs = GitHubActionsCommitCi.RunsOfCommit([Run(1, "a", conclusion: "failure"), Run(2, "a"), Run(3, "b", conclusion: "failure"), Run(4, "A", workflow: 2, conclusion: "failure")], "a");

        Assert.Equal([("2", CiState.Passed), ("4", CiState.Failed)], runs.Select(r => (r.Id, r.State)).Order());
    }

    [Fact]
    public void A_commit_without_a_run_waits_for_one_only_when_commits_start_runs_on_the_branch()
    {
        Assert.Equal(CiState.NotStarted, GitHubActionsCommitCi.WithoutRun([], "topic").State);
        Assert.Equal(CiState.NotStarted, GitHubActionsCommitCi.WithoutRun([Run(1, "a", "pull_request")], "topic").State);
        Assert.Equal(CiState.None, GitHubActionsCommitCi.WithoutRun([Run(1, "a", "workflow_dispatch"), Run(2, "a", "schedule")], "topic").State);
    }

    [Theory]
    [InlineData("completed", "success", CiState.Passed)]
    [InlineData("completed", "timed_out", CiState.Failed)]
    [InlineData("completed", "action_required", CiState.WaitingForPerson)]
    [InlineData("completed", "something_new", CiState.Unknown)]
    [InlineData("in_progress", null, CiState.Running)]
    [InlineData("waiting", null, CiState.WaitingForPerson)]
    [InlineData("something_new", null, CiState.Unknown)]
    public void An_unfamiliar_answer_is_unknown_and_never_green(string status, string? conclusion, CiState expected) =>
        Assert.Equal(expected, GitHubActionsCommitCi.StateOf(status, conclusion));

    private sealed class FailingScopes : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new HttpRequestException("503");
    }

    /// <summary>All of these are unknown, but only a read nobody answered can go better the next time.</summary>
    [Fact]
    public async Task Only_a_read_that_failed_is_without_an_answer()
    {
        var query = new CiCommitQuery(1, "topic", "a");
        var failed = await new GitHubActionsCommitCi(new FailingScopes(), NullLogger.Instance).ReadStatusAsync(query, CancellationToken.None);
        Assert.Equal((CiState.Unknown, true), (failed.State, failed.NoAnswer));
        Assert.Contains("503", failed.Detail);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        TestDatabaseSchema.CopyInto(connection);
        await using var services = new ServiceCollection().AddDbContextFactory<AppDbContext>(o => o.UseSqlite(connection)).BuildServiceProvider();
        var withoutConnector = await new GitHubActionsCommitCi(services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance).ReadStatusAsync(query, CancellationToken.None);
        Assert.Equal((CiState.Unknown, false), (withoutConnector.State, withoutConnector.NoAnswer));

        var strange = CiCommitStatus.Of(GitHubActionsCommitCi.RunsOfCommit([Run(1, "a", conclusion: "something_new")], "a"));
        Assert.Equal((CiState.Unknown, false), (strange.State, strange.NoAnswer));
    }

    /// <summary>A refusal is an answer: waiting for a better one would hold a call open for nothing.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Bad credentials", true)]
    [InlineData(HttpStatusCode.Forbidden, "Resource not accessible by personal access token", true)]
    [InlineData(HttpStatusCode.NotFound, "Not Found", true)]
    [InlineData(HttpStatusCode.Forbidden, "API rate limit exceeded for user ID 1.", false)]
    [InlineData(HttpStatusCode.TooManyRequests, "Too many requests", false)]
    [InlineData(HttpStatusCode.RequestTimeout, "Timeout", false)]
    [InlineData(HttpStatusCode.BadGateway, "Bad gateway", false)]
    public void Only_a_refusal_of_GitHub_counts_as_its_answer(HttpStatusCode status, string message, bool refusal) =>
        Assert.Equal(refusal, GitHubActionsCommitCi.IsRefusal(new GitHubHttpRequestException("GitHub API failed. If this is a rate limit, wait.", status, rateLimit: null, message)));

    [Fact]
    public void The_worst_state_decides_for_several_runs()
    {
        Assert.Equal(CiState.Failed, CiStates.Combine([CiState.Running, CiState.Failed, CiState.Passed]));
        Assert.Equal(CiState.Running, CiStates.Combine([CiState.Passed, CiState.Running]));
        Assert.Equal(CiState.Unknown, CiStates.Combine([CiState.Passed, CiState.Unknown]));
        Assert.Equal(CiState.Passed, CiStates.Combine([CiState.Passed, CiState.Skipped]));
        Assert.Equal(CiState.None, CiStates.Combine([]));
    }

    [Fact]
    public void An_excerpt_keeps_each_error_once_with_its_context_and_a_log_without_one_gives_its_end()
    {
        var log = Enumerable.Range(0, 500).Select(i => $"2026-12-20T10:15:30.1234567Z line {i}").ToList();
        log[250] = "2026-12-20T10:15:30.1234567Z ##[error]Program.cs(1,2): error CS1002: ; expected";
        log[400] = log[250];
        log[480] = "2026-12-20T10:15:30.1234567Z     0 Error(s)";
        var clean = GitHubActionsCommitCi.CleanLog(string.Join('\n', log));

        var excerpt = CiLogExcerpt.Of(clean);

        Assert.Equal(["line 249", "error: Program.cs(1,2): error CS1002: ; expected", "line 251", "line 252", "line 253", "line 254"], excerpt);
        Assert.Equal("line 99", CiLogExcerpt.Of([.. clean.Take(100)])[^1]);
        Assert.Equal(CiLogExcerpt.MaxLines, CiLogExcerpt.Of([.. clean.Take(100)]).Count);
    }
}
