using System.Net;
using System.Text;
using GrayMoon.App.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// Issue 560: GitHub's <c>?branch=</c> runs list gets a new run only minutes after it was created (observed
/// 2026-12-02: a run created 19:04 was still missing at 19:19), while the repository's unfiltered runs list has it at
/// once. <see cref="GitHubService.GetWorkflowRunsForBranchAsync"/> reads both, for the Actions page and the package wait.
/// </summary>
public sealed class GitHubWorkflowRunsForBranchTests
{
    private const string Branch = "#506-gha-last-run";

    [Fact]
    public async Task A_run_only_the_unfiltered_list_has_yet_is_returned()
    {
        var runs = await ReadAsync(
            recent: [Run(2, Branch, "in_progress")],
            filtered: [Run(1, Branch, "completed")]);

        Assert.Equal([1L, 2L], runs.Select(r => r.Id).Order().ToList());
    }

    [Fact]
    public async Task A_run_in_both_lists_is_taken_from_the_unfiltered_list()
    {
        var runs = await ReadAsync(
            recent: [Run(2, Branch, "in_progress")],
            filtered: [Run(2, Branch, "queued")]);

        Assert.Equal("in_progress", Assert.Single(runs).Status);
    }

    [Fact]
    public async Task Unfiltered_runs_of_another_branch_or_a_fork_are_left_out()
    {
        var runs = await ReadAsync(
            recent:
            [
                Run(3, "main", "in_progress"),
                Run(4, Branch, "in_progress", headRepositoryId: ForkId),
                Run(5, Branch, "in_progress", headRepositoryId: null)
            ],
            filtered: [Run(1, Branch, "completed")]);

        Assert.Equal(1, Assert.Single(runs).Id);
    }

    /// <summary>
    /// The run's own repository is compared with the repository of its branch by id. The names in the payload are
    /// the current ones (here the repository was renamed), not the <c>acme/repo1</c> the request was made with.
    /// </summary>
    [Fact]
    public async Task A_new_run_of_a_renamed_repository_is_returned()
    {
        var runs = await ReadAsync(
            recent: [Run(2, Branch, "in_progress")],
            filtered: []);

        Assert.Equal(2, Assert.Single(runs).Id);
    }

    private const long RepositoryId = 7;
    private const long ForkId = 8;

    private static string Run(long id, string branch, string status, long? headRepositoryId = RepositoryId)
    {
        var head = headRepositoryId == null ? "null" : $$"""{"id":{{headRepositoryId}},"full_name":"someone/renamed"}""";
        return $$"""{"id":{{id}},"workflow_id":1,"name":"build","event":"push","head_branch":"{{branch}}","repository":{"id":{{RepositoryId}},"full_name":"acme/renamed"},"head_repository":{{head}},"status":"{{status}}","conclusion":null,"created_at":"2026-12-02T19:0{{id}}:00Z","html_url":""}""";
    }

    private static async Task<List<GitHubWorkflowRunDto>> ReadAsync(string[] recent, string[] filtered)
    {
        var handler = new FakeRunsHandler(
            $$"""{"workflow_runs":[{{string.Join(",", recent)}}]}""",
            $$"""{"workflow_runs":[{{string.Join(",", filtered)}}]}""");
        var gitHub = new GitHubService(
            new HttpClient(handler),
            new ConfigurationBuilder().Build(),
            new GitHubRateLimitTracker(),
            new GitHubETagCache(),
            new FakeGitHubApiUsageRecorder(),
            NullLogger<GitHubService>.Instance);
        var connector = new Connector
        {
            ConnectorName = "GitHub",
            ConnectorType = ConnectorType.GitHub,
            ApiBaseUrl = "https://api.github.com/",
            UserToken = "test-token"
        };

        var runs = await gitHub.GetWorkflowRunsForBranchAsync(connector, "acme", "repo1", Branch);

        Assert.Contains("/repos/acme/repo1/actions/runs?per_page=100", handler.Requests);
        Assert.Contains("/repos/acme/repo1/actions/runs?branch=%23506-gha-last-run&per_page=100", handler.Requests);
        return runs;
    }

    private sealed class FakeRunsHandler(string recentJson, string filteredJson) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.PathAndQuery;
            lock (Requests)
                Requests.Add(uri);

            var body = uri.Contains("?branch=", StringComparison.Ordinal) ? filteredJson
                : uri.EndsWith("/actions/runs?per_page=100", StringComparison.Ordinal) ? recentJson
                : null;
            return Task.FromResult(body == null
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
