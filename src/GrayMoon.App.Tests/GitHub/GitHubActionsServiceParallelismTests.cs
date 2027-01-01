using System.Net;
using System.Text;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.GitHub;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// GitHubActionsService fans its per-repository / per-workflow GitHub calls out in parallel, bounded by
/// WorkspaceOptions.MaxParallelOperations, while keeping result order and per-item failure isolation.
/// </summary>
public sealed class GitHubActionsServiceParallelismTests
{
    private const int ItemCount = 8;

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task GetLatestActions_processes_all_repositories_in_order_within_the_concurrency_limit(int limit)
    {
        await using var context = await ActionsTestContext.CreateAsync(limit, repositoryCount: ItemCount);

        var actions = await context.Service.GetLatestActionsAsync();

        var expectedOrder = (await context.RepositoryService.GetRepositoriesAsync()).Select(r => r.RepositoryName).ToList();
        Assert.Equal(ItemCount, actions.Count);
        Assert.Equal(expectedOrder, actions.Select(a => a.RepositoryName).ToList());
        AssertPeakBounded(context.Http.PeakConcurrency, limit);
    }

    [Fact]
    public async Task GetLatestActions_one_failing_repository_does_not_affect_the_others()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 3, repositoryCount: ItemCount);
        context.Http.FailRepository = "repo3";

        var actions = await context.Service.GetLatestActionsAsync();

        Assert.Equal(ItemCount - 1, actions.Count);
        Assert.DoesNotContain(actions, a => a.RepositoryName == "repo3");
        var expectedOrder = (await context.RepositoryService.GetRepositoriesAsync())
            .Select(r => r.RepositoryName)
            .Where(name => name != "repo3")
            .ToList();
        Assert.Equal(expectedOrder, actions.Select(a => a.RepositoryName).ToList());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task GetWorkflowStatusesForBranch_loads_workflow_metadata_in_order_within_the_concurrency_limit(int limit)
    {
        await using var context = await ActionsTestContext.CreateAsync(limit, repositoryCount: 1);
        context.Http.WorkflowCount = ItemCount;

        var statuses = await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main");

        Assert.NotNull(statuses);
        Assert.Equal(ItemCount, statuses!.Count);
        // Runs are ordered by workflow name, which is zero-padded so the expected order is the id order.
        Assert.Equal(Enumerable.Range(1, ItemCount).Select(i => (long?)i).ToList(), statuses.Select(s => s.WorkflowId).ToList());
        Assert.All(statuses, s => Assert.True(s.SupportsWorkflowDispatch));
        AssertPeakBounded(context.Http.PeakConcurrency, limit);
    }

    [Fact]
    public async Task GetWorkflowStatusesForBranch_rereads_a_transient_empty_runs_list_when_workflows_exist()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.WorkflowCount = 1;
        context.Http.EmptyRunsResponses = 1;

        var statuses = await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main");

        Assert.NotNull(statuses);
        Assert.Equal("success", Assert.Single(statuses!).Status);
        Assert.Equal(2, context.Http.RunsRequestCount);
    }

    [Fact]
    public async Task GetWorkflowStatusesForBranch_reports_none_when_the_runs_list_stays_empty()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.WorkflowCount = 1;
        context.Http.EmptyRunsResponses = int.MaxValue;

        var statuses = await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main");

        Assert.NotNull(statuses);
        Assert.Equal("none", Assert.Single(statuses!).Status);
        Assert.Equal(3, context.Http.RunsRequestCount);
    }

    /// <summary>
    /// Issue 560: GitHub rewrites <c>updated_at</c> on old runs months later (run_started_at is unchanged), so the
    /// newest run of a workflow must be chosen by when it was created, not by <c>updated_at</c>. The values are the
    /// MezzoRecovery.DockerBase runs that showed "23 hr ago / 211d 3h" on the Actions page.
    /// </summary>
    [Fact]
    public async Task GetWorkflowStatusesForBranch_picks_the_newest_run_not_an_old_run_whose_updated_at_was_rewritten()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.RunsJson = """
            {"total_count":2,"workflow_runs":[
            {"id":46716456406,"workflow_id":1,"name":"wf01","event":"push","head_branch":"main","status":"completed","conclusion":"success","created_at":"2026-12-01T18:35:05Z","run_started_at":"2026-12-01T18:35:05Z","updated_at":"2026-12-01T18:36:34Z","html_url":""},
            {"id":25325080277,"workflow_id":1,"name":"wf01","event":"push","head_branch":"main","status":"completed","conclusion":"success","created_at":"2026-05-04T14:34:29Z","run_started_at":"2026-05-04T16:37:04Z","updated_at":"2026-12-01T19:38:21Z","html_url":""}
            ]}
            """;

        var statuses = await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main");

        var status = Assert.Single(statuses!);
        Assert.Equal(46716456406, status.RunId);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T18:35:05Z"), status.RunStartedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T18:36:34Z"), status.UpdatedAt);
    }

    /// <summary>
    /// Issue 560: when GitHub rewrites <c>updated_at</c> on the run that is the newest, Last Run must still show when
    /// the run ended: its start plus the length GitHub's timing reports, read once per run attempt. The values are
    /// MezzoRecovery.DockerBase run 25325080277 (attempt 2, 158 s), which showed "23 hr ago / 211d 3h".
    /// </summary>
    [Fact]
    public async Task GetWorkflowStatusesForBranch_takes_a_finished_runs_end_from_its_length_not_from_a_rewritten_updated_at()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.RunDurationMs = 158000;
        context.Http.RunsJson = """
            {"total_count":1,"workflow_runs":[
            {"id":25325080277,"workflow_id":1,"name":"wf01","event":"push","head_branch":"main","status":"completed","conclusion":"success","run_attempt":2,"created_at":"2026-05-04T14:34:29Z","run_started_at":"2026-05-04T16:37:04Z","updated_at":"2026-12-01T19:38:21Z","html_url":""}
            ]}
            """;

        var first = Assert.Single((await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main"))!);
        var second = Assert.Single((await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main"))!);

        Assert.Equal(DateTimeOffset.Parse("2026-05-04T16:39:42Z"), first.UpdatedAt);
        Assert.Equal(first.UpdatedAt, second.UpdatedAt);
        Assert.Equal(1, context.Http.TimingRequestCount);
    }

    [Fact]
    public async Task GetWorkflowStatusesForBranch_shows_no_end_time_when_GitHub_reports_no_length()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.WorkflowCount = 1;
        context.Http.RunDurationMs = null;

        var status = Assert.Single((await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main"))!);

        Assert.Equal("success", status.Status);
        Assert.Null(status.UpdatedAt);
    }

    [Fact]
    public async Task GetWorkflowStatusesForBranch_does_not_ask_for_the_length_of_a_run_still_going()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.RunsJson = """
            {"total_count":1,"workflow_runs":[
            {"id":5,"workflow_id":1,"name":"wf01","event":"push","head_branch":"main","status":"in_progress","conclusion":null,"run_attempt":1,"created_at":"2026-12-02T19:18:06Z","run_started_at":"2026-12-02T19:18:06Z","updated_at":"2026-12-02T19:18:20Z","html_url":""}
            ]}
            """;

        var status = Assert.Single((await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main"))!);

        Assert.Equal("running", status.Status);
        Assert.Equal(DateTimeOffset.Parse("2026-12-02T19:18:20Z"), status.UpdatedAt);
        Assert.Equal(0, context.Http.TimingRequestCount);
    }

    /// <summary>
    /// Issue 560: GitHub's <c>?branch=</c> runs list gets a new run only minutes after it was created
    /// (observed 2026-12-02: a pull_request run created 19:04 was still missing at 19:19), while the unfiltered list
    /// has it at once. A run that is going on must show as running, not the older run the filtered list still returns.
    /// </summary>
    [Fact]
    public async Task GetWorkflowStatusesForBranch_shows_a_new_run_the_branch_filtered_list_does_not_have_yet()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.RunsJson = """
            {"total_count":1,"workflow_runs":[
            {"id":46946919603,"workflow_id":1,"name":"wf01","event":"pull_request","head_branch":"#506-gha-last-run","repository":{"id":7},"head_repository":{"id":7},"status":"completed","conclusion":"success","created_at":"2026-12-02T19:04:05Z","run_started_at":"2026-12-02T19:04:05Z","updated_at":"2026-12-02T19:14:31Z","html_url":""}
            ]}
            """;
        context.Http.RecentRunsJson = """
            {"total_count":3,"workflow_runs":[
            {"id":46950999999,"workflow_id":1,"name":"wf01","event":"push","head_branch":"main","repository":{"id":7},"head_repository":{"id":7},"status":"in_progress","conclusion":null,"created_at":"2026-12-02T19:20:00Z","run_started_at":"2026-12-02T19:20:00Z","updated_at":"2026-12-02T19:20:30Z","html_url":""},
            {"id":46950134061,"workflow_id":1,"name":"wf01","event":"workflow_dispatch","head_branch":"#506-gha-last-run","repository":{"id":7},"head_repository":{"id":7},"status":"in_progress","conclusion":null,"created_at":"2026-12-02T19:18:06Z","run_started_at":"2026-12-02T19:18:06Z","updated_at":"2026-12-02T19:18:20Z","html_url":""},
            {"id":46946919603,"workflow_id":1,"name":"wf01","event":"pull_request","head_branch":"#506-gha-last-run","repository":{"id":7},"head_repository":{"id":7},"status":"completed","conclusion":"success","created_at":"2026-12-02T19:04:05Z","run_started_at":"2026-12-02T19:04:05Z","updated_at":"2026-12-02T19:14:31Z","html_url":""}
            ]}
            """;

        var statuses = await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "#506-gha-last-run");

        var status = Assert.Single(statuses!);
        Assert.Equal(46950134061, status.RunId);
        Assert.Equal("running", status.Status);
    }

    /// <summary>A branch whose runs are older than the repository's recent runs still gets them from the branch-filtered list.</summary>
    [Fact]
    public async Task GetWorkflowStatusesForBranch_keeps_runs_only_the_branch_filtered_list_has()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.RunsJson = """
            {"total_count":1,"workflow_runs":[
            {"id":33153884742,"workflow_id":1,"name":"wf01","event":"workflow_dispatch","head_branch":"main","status":"completed","conclusion":"success","created_at":"2026-08-28T08:04:27Z","run_started_at":"2026-08-28T08:04:27Z","updated_at":"2026-08-28T08:04:55Z","html_url":""}
            ]}
            """;
        context.Http.RecentRunsJson = """
            {"total_count":1,"workflow_runs":[
            {"id":46950999999,"workflow_id":1,"name":"wf01","event":"push","head_branch":"feature","repository":{"id":7},"head_repository":{"id":7},"status":"in_progress","conclusion":null,"created_at":"2026-12-02T19:20:00Z","run_started_at":"2026-12-02T19:20:00Z","updated_at":"2026-12-02T19:20:30Z","html_url":""}
            ]}
            """;

        var statuses = await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main");

        var status = Assert.Single(statuses!);
        Assert.Equal(33153884742, status.RunId);
        Assert.Equal("success", status.Status);
    }

    /// <summary>
    /// One commit can get a push run and a pull request run of the same workflow. The row must not show only the one
    /// created last: a failed one has to stay visible, with its run id, so it can be re-run.
    /// </summary>
    [Theory]
    [InlineData("completed", "\"failure\"", "completed", "\"success\"", "failed", 1)]
    [InlineData("completed", "\"startup_failure\"", "completed", "\"success\"", "failed", 1)]
    [InlineData("in_progress", "null", "completed", "\"success\"", "running", 1)]
    [InlineData("completed", "\"success\"", "completed", "\"success\"", "success", 2)]
    public async Task GetWorkflowStatusesForBranch_shows_the_worst_run_of_the_newest_commit(
        string pushStatus, string pushConclusion, string pullStatus, string pullConclusion, string expected, long expectedRun)
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.RunsJson = RunsOfTwoTriggers("abc", pushStatus, pushConclusion, "abc", pullStatus, pullConclusion);

        var status = Assert.Single((await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main"))!);

        Assert.Equal(expected, status.Status);
        Assert.Equal(expectedRun, status.RunId);
    }

    [Fact]
    public async Task GetWorkflowStatusesForBranch_does_not_keep_the_failure_of_an_earlier_commit()
    {
        await using var context = await ActionsTestContext.CreateAsync(limit: 1, repositoryCount: 1);
        context.Http.HasActiveWorkflow = true;
        context.Http.RunsJson = RunsOfTwoTriggers("old", "completed", "\"failure\"", "new", "completed", "\"success\"");

        var status = Assert.Single((await context.Service.GetWorkflowStatusesForBranchAsync(context.Repository, "main"))!);

        Assert.Equal("success", status.Status);
        Assert.Equal(2, status.RunId);
    }

    /// <summary>Run 1 is a push run, run 2 a pull request run of the same workflow, created a few seconds later.</summary>
    private static string RunsOfTwoTriggers(
        string pushSha, string pushStatus, string pushConclusion, string pullSha, string pullStatus, string pullConclusion) => $$"""
        {"total_count":2,"workflow_runs":[
        {"id":2,"workflow_id":1,"name":"wf01","event":"pull_request","head_branch":"main","head_sha":"{{pullSha}}","status":"{{pullStatus}}","conclusion":{{pullConclusion}},"created_at":"2026-12-28T22:47:57Z","html_url":""},
        {"id":1,"workflow_id":1,"name":"wf01","event":"push","head_branch":"main","head_sha":"{{pushSha}}","status":"{{pushStatus}}","conclusion":{{pushConclusion}},"created_at":"2026-12-28T22:47:50Z","html_url":""}
        ]}
        """;

    private static void AssertPeakBounded(int peak, int limit)
    {
        Assert.True(peak <= limit, $"Peak concurrency {peak} exceeded limit {limit}.");
        Assert.True(peak >= limit, $"Peak concurrency {peak} never reached limit {limit}.");
    }

    private sealed class FakeActionsHandler : HttpMessageHandler
    {
        private int _current;
        private int _peak;

        public int PeakConcurrency => Volatile.Read(ref _peak);
        public string? FailRepository { get; set; }
        public int WorkflowCount { get; set; }
        public bool HasActiveWorkflow { get; set; }
        public int EmptyRunsResponses { get; set; }
        public string? RunsJson { get; set; }
        public string? RecentRunsJson { get; set; }

        /// <summary>What the run timing endpoint reports for every run; null for a response without a length.</summary>
        public long? RunDurationMs { get; set; } = 89000;
        public int TimingRequestCount => Volatile.Read(ref _timingRequests);
        private int _timingRequests;
        public int RunsRequestCount => Volatile.Read(ref _runsRequests);
        private int _runsRequests;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.PathAndQuery;

            if (uri.EndsWith("/actions/workflows", StringComparison.Ordinal))
                return Json(HasActiveWorkflow
                    ? """{"workflows":[{"id":1,"name":"wf01","path":".github/workflows/wf01.yml","html_url":"","state":"active"}]}"""
                    : """{"workflows":[]}""");
            if (uri.EndsWith("/timing", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _timingRequests);
                return Json(RunDurationMs is long ms ? $$"""{"billable":{},"run_duration_ms":{{ms}}}""" : """{"billable":{}}""");
            }

            if (uri.EndsWith("/actions/runs?per_page=100", StringComparison.Ordinal))
                return Json(RecentRunsJson ?? """{"total_count":0,"workflow_runs":[]}""");
            if (uri.Contains("/actions/runs?branch=", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _runsRequests) <= EmptyRunsResponses)
                    return Json("""{"total_count":0,"workflow_runs":[]}""");
                if (RunsJson != null)
                    return Json(RunsJson);

                var runs = string.Join(",", Enumerable.Range(1, WorkflowCount).Select(i =>
                    $$"""{"id":{{i}},"workflow_id":{{i}},"name":"wf{{i:D2}}","event":"push","head_branch":"main","status":"completed","conclusion":"success","updated_at":"2026-10-06T00:00:00Z","html_url":""}"""));
                return Json($$"""{"workflow_runs":[{{runs}}]}""");
            }

            var inFlight = Interlocked.Increment(ref _current);
            try
            {
                int seen;
                while (inFlight > (seen = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, inFlight, seen) != seen)
                {
                }

                // Varied latency so completion order differs from start order.
                var delay = 40 + (uri.GetHashCode(StringComparison.Ordinal) & 3) * 15;
                await Task.Delay(delay, cancellationToken);

                if (uri.Contains("/actions/runs?per_page=1", StringComparison.Ordinal))
                {
                    var repo = uri.Split('/')[3];
                    if (repo == FailRepository)
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
                    return Json($$"""{"workflow_runs":[{"id":1,"workflow_id":1,"name":"{{repo}}","event":"push","head_branch":"main","status":"completed","conclusion":"success","updated_at":"2026-10-06T00:00:00Z","html_url":""}]}""");
                }

                if (uri.Contains("/contents/", StringComparison.Ordinal))
                {
                    var yaml = Convert.ToBase64String(Encoding.UTF8.GetBytes("on:\n  workflow_dispatch:\n"));
                    return Json($$"""{"type":"file","encoding":"base64","content":"{{yaml}}"}""");
                }

                if (uri.Contains("/actions/workflows/", StringComparison.Ordinal))
                {
                    var id = uri[(uri.LastIndexOf('/') + 1)..];
                    return Json($$"""{"id":{{id}},"name":"wf{{id}}","path":".github/workflows/wf{{id}}.yml","html_url":"","state":"active"}""");
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class ActionsTestContext : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly AppDbContext _dbContext;
        private readonly MemoryCache _memoryCache = new(new MemoryCacheOptions());

        private ActionsTestContext(SqliteConnection connection, AppDbContext dbContext, int limit)
        {
            _connection = connection;
            _dbContext = dbContext;
            var gitHub = new GitHubService(
                new HttpClient(Http),
                new ConfigurationBuilder().Build(),
                new GitHubRateLimitTracker(),
                new GitHubETagCache(),
                new FakeGitHubApiUsageRecorder(),
                NullLogger<GitHubService>.Instance);
            var connectorRepository = new ConnectorRepository(dbContext, NullLogger<ConnectorRepository>.Instance);
            RepositoryService = new GitHubRepositoryService(
                connectorRepository,
                new GitHubRepositoryRepository(dbContext, NullLogger<GitHubRepositoryRepository>.Instance),
                gitHub,
                Options.Create(new WorkspaceOptions()),
                NullLogger<GitHubRepositoryService>.Instance);
            Service = new GitHubActionsService(
                connectorRepository,
                new GitChangesTestDbContext.TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options),
                RepositoryService,
                gitHub,
                _memoryCache,
                Options.Create(new WorkspaceOptions { MaxParallelOperations = limit }),
                NullLogger<GitHubActionsService>.Instance);
        }

        public FakeActionsHandler Http { get; } = new();
        public GitHubActionsService Service { get; }
        public GitHubRepositoryService RepositoryService { get; }
        public GitHubRepositoryEntry Repository { get; private set; } = new();

        public static async Task<ActionsTestContext> CreateAsync(int limit, int repositoryCount)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var dbContext = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
            await dbContext.Database.CreateSchemaAsync();

            var context = new ActionsTestContext(connection, dbContext, limit);
            await context.SeedAsync(repositoryCount);
            return context;
        }

        private async Task SeedAsync(int repositoryCount)
        {
            var connector = new Connector
            {
                ConnectorName = "GitHub",
                ConnectorType = ConnectorType.GitHub,
                ApiBaseUrl = "https://api.github.com/",
                UserToken = "test-token"
            };
            _dbContext.Connectors.Add(connector);
            await _dbContext.SaveChangesAsync();

            for (var i = 1; i <= repositoryCount; i++)
            {
                _dbContext.Repositories.Add(new Repository
                {
                    ConnectorId = connector.ConnectorId,
                    RepositoryName = $"repo{i}",
                    OrgName = "acme",
                    CloneUrl = $"https://github.com/acme/repo{i}.git"
                });
            }

            await _dbContext.SaveChangesAsync();
            Repository = (await RepositoryService.GetRepositoriesAsync()).First();
        }

        public async ValueTask DisposeAsync()
        {
            _memoryCache.Dispose();
            await _dbContext.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
