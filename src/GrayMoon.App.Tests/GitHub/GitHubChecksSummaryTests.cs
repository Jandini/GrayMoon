using System.Net;
using System.Text.Json;
using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using GrayMoon.App.Services.Merging;
using GrayMoon.App.Services.Workspaces;
using GrayMoon.Application.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// What the check runs of a head commit say before its merge. Regression (2026-12-23, pull requests 659 and 660): a
/// workflow that runs for the push and for the pull request reports every job twice under one name, in two check suites.
/// The finished run of the push replaced the one of the pull request that was still going, and the pull request was merged.
/// </summary>
public sealed class GitHubChecksSummaryTests
{
    private const long PushSuite = 138593738496;
    private const long PullRequestSuite = 138593916841;

    private static readonly Repository Repository = new() { RepositoryName = "widgets", OrgName = "acme", CloneUrl = "https://github.com/acme/widgets.git" };

    [Fact]
    public async Task A_finished_run_of_the_push_does_not_answer_for_the_running_one_of_the_pull_request()
    {
        // The times of pull request 659: the push run finished after the pull request run had started.
        var checks = await ReadAsync(new FakeGitHub([
            Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success"),
            Run(2, "test", PullRequestSuite, "09:16:25"),
        ])
        {
            WorkflowRuns = [WorkflowRun(12, PullRequestSuite, "pull_request", 1643, "in_progress"), WorkflowRun(11, PushSuite, "push", 1642)],
        });

        Assert.Equal((ChecksState.Pending, 1, 0, 1), (checks.State, checks.Passed, checks.Failed, checks.Pending));
        Assert.Equal(2, checks.JobUrls.Count);
    }

    [Fact]
    public async Task A_newer_attempt_in_the_same_suite_replaces_the_failed_one()
    {
        var checks = await ReadAsync(
            Run(2, "test", PushSuite, "09:30:00", "09:33:00", "success"),
            Run(1, "test", PushSuite, "09:16:04", "09:19:03", "failure"));

        Assert.Equal((ChecksState.Passed, 1, 0, 0), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    [Fact]
    public async Task A_failed_run_in_one_suite_is_not_hidden_by_a_later_success_in_another()
    {
        var checks = await ReadAsync(
            Run(1, "test", PullRequestSuite, "09:16:04", "09:19:03", "failure"),
            Run(2, "test", PushSuite, "09:16:25", "09:20:39", "success"));

        Assert.Equal((ChecksState.Failed, 1, 1, 0), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    [Fact]
    public async Task Runs_without_a_suite_are_never_taken_for_attempts_of_each_other()
    {
        var checks = await ReadAsync(
            Run(1, "test", null, "09:16:04", "09:19:03", "success"),
            Run(2, "test", null, "09:16:25"));

        Assert.Equal((ChecksState.Pending, 1, 0, 1), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    [Fact]
    public async Task A_running_check_on_the_second_page_is_counted()
    {
        var checks = await ReadAsync([.. Finished(100), Run(101, "last", PushSuite, "09:16:25")]);

        Assert.Equal((ChecksState.Pending, 100, 0, 1), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    [Theory]
    [InlineData("the page fails")]
    [InlineData("the total changed")]
    [InlineData("a run is repeated")]
    [InlineData("the page is empty")]
    [InlineData("a run is missing")]
    public async Task A_list_that_was_not_read_whole_is_unknown(string secondPage)
    {
        var last = Run(101, "last", PushSuite, "09:16:04", "09:19:03", "success");
        var github = new FakeGitHub([])
        {
            CheckRunPages = page => page == 1 ? (102, Finished(100)) : secondPage switch
            {
                "the page fails" => null,
                // A run that is gone moved the others up, so one was never seen.
                "the total changed" => (101, [last]),
                "the page is empty" => (102, []),
                "a run is missing" => (102, [last]),
                // A new run moved the last one of page 1 to page 2.
                _ => (102, [Finished(100)[99], last]),
            },
        };

        Assert.Equal(ChecksState.Unknown, (await ReadAsync(github)).State);
    }

    [Theory]
    // Closed and reopened, or cancelled by a concurrency group: the older run of the same commit no longer says anything.
    [InlineData("cancelled", "success", ChecksState.Passed, 2, 0)]
    [InlineData("success", "failure", ChecksState.Failed, 1, 1)]
    public async Task Only_the_newest_run_of_a_workflow_and_event_counts(string older, string newer, ChecksState expected, int passed, int failed)
    {
        const long newerSuite = PullRequestSuite + 1;
        var checks = await ReadAsync(new FakeGitHub([
            Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success"),
            // The older run finished last, so only the order of the workflow runs tells which one counts.
            Run(2, "test", PullRequestSuite, "09:16:25", "09:30:00", older),
            Run(3, "test", newerSuite, "09:17:00", "09:20:00", newer),
        ])
        {
            WorkflowRuns = [WorkflowRun(11, PushSuite, "push", 1), WorkflowRun(13, newerSuite, "pull_request", 3), WorkflowRun(12, PullRequestSuite, "pull_request", 2)],
        });

        Assert.Equal((expected, passed, failed, 0), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    /// <summary>GitHub lists a new workflow run before its jobs: leaving only the older run out would read as passed.</summary>
    [Theory]
    [InlineData("queued", null, ChecksState.Pending)]
    [InlineData("completed", "startup_failure", ChecksState.Failed)]
    public async Task A_newest_run_without_jobs_yet_counts_by_its_own_status_in_place_of_the_run_it_replaces(string status, string? conclusion, ChecksState expected)
    {
        var checks = await ReadAsync(new FakeGitHub([
            Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success"),
            Run(2, "test", PullRequestSuite, "09:16:25", "09:18:00", "success"),
        ])
        {
            WorkflowRuns = [WorkflowRun(12, PullRequestSuite, "pull_request", 2), WorkflowRun(13, PullRequestSuite + 1, "pull_request", 3, status, conclusion)],
        });

        Assert.Equal((expected, 1), (checks.State, checks.Passed));
    }

    [Theory]
    [InlineData(3, ChecksState.Unknown, 0)]
    [InlineData(2, ChecksState.Passed, 1)]
    public async Task A_workflow_run_list_shorter_than_its_total_is_unknown(int total, ChecksState expected, int passed)
    {
        var checks = await ReadAsync(new FakeGitHub([Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success")])
        {
            WorkflowRuns = [WorkflowRun(11, PushSuite, "push", 1), WorkflowRun(12, PushSuite + 1, "push", 2)],
            WorkflowRunTotal = total,
        });

        Assert.Equal((expected, passed), (checks.State, checks.Passed));
    }

    [Fact]
    public async Task A_list_of_exactly_one_full_page_is_whole()
    {
        var checks = await ReadAsync(Finished(100));

        Assert.Equal((ChecksState.Passed, 100), (checks.State, checks.Passed));
    }

    /// <summary>The failure of pull request 659 one step earlier: the run of the pull request is listed, its jobs are not.</summary>
    [Fact]
    public async Task The_first_run_of_a_pull_request_counts_before_its_jobs_are_listed()
    {
        var checks = await ReadAsync(new FakeGitHub([Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success")])
        {
            WorkflowRuns = [WorkflowRun(11, PushSuite, "push", 1), WorkflowRun(12, PullRequestSuite, "pull_request", 2, "queued", null)],
        });

        Assert.Equal((ChecksState.Pending, 1, 0, 1), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    /// <summary>
    /// GitHub creates the check of a job that needs another one only when that one is done (GrayMoon.Desktop's build.yml, run
    /// 40701812680: done 14:01:11, next job created 14:01:12). In between every listed check is complete, the run is not.
    /// </summary>
    [Theory]
    [InlineData("in_progress", null, ChecksState.Pending, 1)]
    [InlineData("completed", "success", ChecksState.Passed, 0)]
    public async Task A_run_between_two_of_its_jobs_is_still_running(string status, string? conclusion, ChecksState expected, int pending)
    {
        var checks = await ReadAsync(new FakeGitHub([
            Run(1, "Resolve GrayMoon source", PullRequestSuite, "14:01:05", "14:01:11", "success"),
            Run(2, "docs", PullRequestSuite, "14:01:05", "14:01:09", "success"),
        ])
        {
            WorkflowRuns = [WorkflowRun(12, PullRequestSuite, "pull_request", 7, status, conclusion)],
        });

        Assert.Equal((expected, 2, 0, pending), (checks.State, checks.Passed, checks.Failed, checks.Pending));
        // The run itself is one of the links of "Open GitHub Actions jobs".
        Assert.Equal(pending, checks.JobUrls.Count(u => u.StartsWith("https://github.com/acme/widgets/actions/runs/12", StringComparison.Ordinal) && !u.Contains("/job/")));
    }

    /// <summary>GitHub can leave a run in progress for good. The reason at the deadline is this text, so it names the run and its link.</summary>
    [Fact]
    public async Task What_a_merge_run_waits_for_names_a_run_without_an_open_job()
    {
        var checks = await ReadChecksAsync(new FakeGitHub([Run(1, "docs", PullRequestSuite, "14:01:05", "14:01:09", "success")])
        {
            WorkflowRuns = [WorkflowRun(12, PullRequestSuite, "pull_request", 7, "in_progress", null)],
        });

        Assert.Equal(MergeChecksState.Pending, checks!.State);
        Assert.Contains("1 passed, 0 failed, 1 running", checks.Detail);
        Assert.Contains("Test #7", checks.Detail);
        Assert.Contains("https://github.com/acme/widgets/actions/runs/12", checks.Detail);
    }

    [Fact]
    public async Task A_queued_run_counts_when_the_commit_has_no_check_run_at_all()
    {
        var checks = await ReadAsync(new FakeGitHub([]) { WorkflowRuns = [WorkflowRun(11, PushSuite, "push", 1, "queued", null)] });

        Assert.Equal((ChecksState.Pending, 1), (checks.State, checks.Pending));
    }

    /// <summary>A filtered runs list gets a new run minutes late (issue 560); the repository's newest runs have it at once.</summary>
    [Fact]
    public async Task A_new_run_only_the_newest_runs_of_the_repository_have_replaces_the_cancelled_one()
    {
        var old = WorkflowRun(12, PullRequestSuite, "pull_request", 2, conclusion: "cancelled");
        var checks = await ReadAsync(new FakeGitHub([
            Run(1, "test", PullRequestSuite, "09:16:04", "09:17:00", "cancelled"),
            Run(2, "test", PullRequestSuite + 1, "09:18:00", "09:20:00", "success"),
        ])
        {
            WorkflowRuns = [old],
            RecentRuns =
            [
                WorkflowRun(14, 99, "pull_request", 4, "queued", null, sha: "another commit"),
                WorkflowRun(13, PullRequestSuite + 1, "pull_request", 3),
                old,
            ],
        });

        Assert.Equal((ChecksState.Passed, 1, 0, 0), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    [Fact]
    public async Task Without_the_newest_runs_of_the_repository_the_checks_are_unknown()
    {
        var checks = await ReadAsync(new FakeGitHub([Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success")]) { RecentRuns = null });

        Assert.Equal(ChecksState.Unknown, checks.State);
    }

    [Fact]
    public async Task A_suite_two_runs_share_counts_with_the_newest_of_them()
    {
        var checks = await ReadAsync(new FakeGitHub([Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success")])
        {
            WorkflowRuns = [WorkflowRun(11, PushSuite, "push", 1), WorkflowRun(12, PushSuite, "push", 2)],
        });

        Assert.Equal((ChecksState.Passed, 1, 0, 0), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    /// <summary>Which check runs belong to it is not known, so it counts by its own status and still replaces the older run.</summary>
    [Fact]
    public async Task A_newest_run_without_a_check_suite_id_counts_by_its_own_status()
    {
        var checks = await ReadAsync(new FakeGitHub([Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success")])
        {
            WorkflowRuns = [WorkflowRun(11, PushSuite, "push", 1), WorkflowRun(12, null, "push", 2, "queued", null)],
        });

        Assert.Equal((ChecksState.Pending, 0, 0, 1), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    [Fact]
    public async Task Of_two_runs_with_one_number_the_one_created_later_is_the_newest()
    {
        var checks = await ReadAsync(new FakeGitHub([
            Run(1, "test", PushSuite, "09:16:04", "09:19:03", "failure"),
            Run(2, "test", PushSuite + 1, "09:26:04", "09:29:03", "success"),
        ])
        {
            // The older one has the higher id, so only the time decides.
            WorkflowRuns = [WorkflowRun(12, PushSuite, "push", 1, created: "09:16:00"), WorkflowRun(11, PushSuite + 1, "push", 1, created: "09:26:00")],
        });

        Assert.Equal((ChecksState.Passed, 1, 0, 0), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    /// <summary>The shape of commit 88b37708 (2026-12-18): three branches were pushed at one commit and the middle run failed.</summary>
    [Fact]
    public async Task A_run_of_another_branch_on_the_same_commit_replaces_nothing()
    {
        var checks = await ReadAsync(new FakeGitHub([
            Run(1, "test", 21, "09:16:04", "09:19:03", "success"),
            Run(2, "test", 22, "09:26:04", "09:29:03", "failure"),
            Run(3, "test", 23, "09:36:04", "09:39:03", "success"),
        ])
        {
            WorkflowRuns =
            [
                WorkflowRun(33, 23, "push", 1566, branch: "architecture-explorer"),
                WorkflowRun(32, 22, "push", 1564, conclusion: "failure", branch: "graph-visualization"),
                WorkflowRun(31, 21, "push", 1562, branch: "mcp"),
            ],
        });

        Assert.Equal((ChecksState.Failed, 2, 1, 0), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    [Fact]
    public async Task A_suite_without_a_workflow_run_counts_by_itself()
    {
        var checks = await ReadAsync(new FakeGitHub([
            Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success"),
            Run(2, "license", 7, "09:16:04", "09:19:03", "failure"),
        ])
        {
            WorkflowRuns = [WorkflowRun(11, PushSuite, "push", 1)],
        });

        Assert.Equal((ChecksState.Failed, 1, 1, 0), (checks.State, checks.Passed, checks.Failed, checks.Pending));
    }

    [Fact]
    public async Task Without_the_workflow_runs_the_checks_are_unknown()
    {
        var checks = await ReadAsync(new FakeGitHub([Run(1, "test", PushSuite, "09:16:04", "09:19:03", "success")]) { WorkflowRuns = null });

        Assert.Equal(ChecksState.Unknown, checks.State);
    }

    [Fact]
    public async Task A_cancelled_read_is_cancelled_and_not_unknown()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ServiceFor(new FakeGitHub([]), new GitHubRateLimitTracker())
            .GetCheckRunsForRefAsync(Connector, "acme", "widgets", "69cead5f", cts.Token));
    }

    /// <summary>
    /// The merge run on a branch no push or pull request ever started a workflow on. A list that could not be read says
    /// nothing about its CI, so the run asks again (null); only a list GitHub answered without a run means there is none.
    /// </summary>
    [Theory]
    [InlineData(false, true, null)]
    [InlineData(true, false, null)]
    [InlineData(true, true, MergeChecksState.NoChecks)]
    public async Task A_merge_run_takes_a_commit_for_one_without_CI_only_when_GitHub_answered(bool checkRuns, bool workflowRuns, MergeChecksState? expected)
    {
        var checks = await ReadChecksAsync(new FakeGitHub([]) { CheckRunPages = checkRuns ? null : _ => null, WorkflowRuns = workflowRuns ? [] : null });

        Assert.Equal(expected, checks?.State);
    }

    /// <summary>What a merge run reads for the commit, through the real step.</summary>
    private static async Task<MergeChecks?> ReadChecksAsync(FakeGitHub github)
    {
        await using var ctx = await SyncStateTestContext.CreateAsync(userToken: "test-token", configureServices: services =>
        {
            services.AddSingleton(new HttpClient(github));
            services.AddMemoryCache();
            services.AddScoped<GitHubRepositoryService>();
            services.AddScoped<GitHubActionsService>();
        });
        await using var scope = ctx.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Workspaces.SingleAsync()).CiProvider = WorkspaceCiProvider.GitHubActions;
        await db.SaveChangesAsync();
        var steps = new MergeSteps(
            scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            scope.ServiceProvider.GetRequiredService<WorkspacePullRequestService>(), null!, null!, null!,
            scope.ServiceProvider.GetRequiredService<IWorkspaceCapabilitiesResolver>(),
            scope.ServiceProvider.GetRequiredService<GitHubActionsService>());

        return await steps.ReadChecksAsync(ctx.WorkspaceId, ctx.RepositoryId, 659, "69cead5f", "feature/x", CancellationToken.None);
    }

    private static object[] Finished(int count) =>
        [.. Enumerable.Range(1, count).Select(i => Run(i, $"check {i}", PushSuite, "09:16:04", "09:19:03", "success"))];

    private static object Run(long id, string name, long? suite, string started, string? completed = null, string? conclusion = null) => new
    {
        id,
        name,
        status = completed is null ? "in_progress" : "completed",
        conclusion,
        started_at = $"2026-12-23T{started}Z",
        completed_at = completed is null ? null : $"2026-12-23T{completed}Z",
        html_url = $"https://github.com/acme/widgets/actions/runs/{suite}/job/{id}",
        check_suite = suite is null ? null : new { id = suite },
    };

    private static object WorkflowRun(long id, long? suite, string trigger, int number, string status = "completed", string? conclusion = "success", string branch = "feature/x",
        string sha = "69cead5f", string created = "09:16:00") => new
    {
        id,
        name = "Test",
        workflow_id = 345242653,
        check_suite_id = suite,
        @event = trigger,
        run_number = number,
        head_branch = branch,
        head_sha = sha,
        status,
        conclusion,
        created_at = $"2026-12-23T{created}Z",
        html_url = $"https://github.com/acme/widgets/actions/runs/{id}",
    };

    private static readonly Connector Connector = new() { ConnectorId = 1, ConnectorName = "GitHub", ConnectorType = ConnectorType.GitHub, ApiBaseUrl = "https://api.github.com/", UserToken = "test-token" };

    private static GitHubService ServiceFor(FakeGitHub github, GitHubRateLimitTracker limits) =>
        new(new HttpClient(github), new ConfigurationBuilder().Build(), limits, new GitHubETagCache(), new FakeGitHubApiUsageRecorder(), NullLogger<GitHubService>.Instance);

    private static Task<ChecksSummary> ReadAsync(params object[] runs) => ReadAsync(new FakeGitHub(runs));

    private static async Task<ChecksSummary> ReadAsync(FakeGitHub github)
    {
        var limits = new GitHubRateLimitTracker();
        var review = await new GitHubPullRequestMergeService(ServiceFor(github, limits), limits, NullLogger<GitHubPullRequestMergeService>.Instance)
            .GetMergeReviewDetailsAsync(Repository, Connector, prNumber: 659, headSha: "69cead5f");
        return review!.Checks;
    }

    /// <summary>GitHub with the check runs and the workflow runs of one commit, in pages as the request asks for them; nothing else is found.</summary>
    private sealed class FakeGitHub(object[] runs) : HttpMessageHandler
    {
        /// <summary>When set: the total and the check runs GitHub answers per page, or null for an error.</summary>
        public Func<int, (int Total, object[] Runs)?>? CheckRunPages { get; init; }

        /// <summary>The workflow runs of the commit; null: that request fails.</summary>
        public object[]? WorkflowRuns { get; init; } = [];

        /// <summary>The newest runs of the repository, of any commit; null: that request fails.</summary>
        public object[]? RecentRuns { get; init; } = [];

        /// <summary>The total GitHub names for the workflow runs, when it is not their number.</summary>
        public int? WorkflowRunTotal { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var size = int.Parse(query["per_page"] ?? "30");
            var page = int.Parse(query["page"] ?? "1");
            if (path.EndsWith("/actions/workflows", StringComparison.Ordinal))
                return Answer(HttpStatusCode.OK, new { total_count = 0, workflows = Array.Empty<object>() });
            if (path.EndsWith("/actions/runs", StringComparison.Ordinal) && query["head_sha"] is null && query["branch"] is null)
                return RecentRuns is null ? Failure() : Answer(HttpStatusCode.OK, new { total_count = 5000, workflow_runs = RecentRuns });
            // The list of the branch, which says whether it has CI at all.
            if (path.EndsWith("/actions/runs", StringComparison.Ordinal) && query["head_sha"] is null)
                return Answer(HttpStatusCode.OK, new { total_count = 0, workflow_runs = Array.Empty<object>() });
            if (path.EndsWith("/actions/runs", StringComparison.Ordinal))
                return WorkflowRuns is null ? Failure() : Answer(HttpStatusCode.OK, new { total_count = WorkflowRunTotal ?? WorkflowRuns.Length, workflow_runs = WorkflowRuns.Skip((page - 1) * size).Take(size) });
            if (!path.EndsWith("/check-runs", StringComparison.Ordinal))
                return Answer(HttpStatusCode.NotFound, new { message = "Not Found" });

            var answer = CheckRunPages is null ? (runs.Length, [.. runs.Skip((page - 1) * size).Take(size)]) : CheckRunPages(page);
            return answer is { } a ? Answer(HttpStatusCode.OK, new { total_count = a.Total, check_runs = a.Runs }) : Failure();
        }

        private static Task<HttpResponseMessage> Failure() => Answer(HttpStatusCode.InternalServerError, new { message = "no" });

        private static Task<HttpResponseMessage> Answer(HttpStatusCode status, object body) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(JsonSerializer.Serialize(body)) });
    }
}
