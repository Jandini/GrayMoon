using System.Net;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using GrayMoon.App.Services.GitHub;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// The merge methods GitHub permits are the repository's switches narrowed by the base branch's rulesets. Regression
/// (session report 2026-12-18, section 2): only the switches were read, so squash was offered where a ruleset forbids it.
/// </summary>
public sealed class GitHubMergeMethodTests
{
    private sealed class FakeGitHub(string settings, HttpStatusCode rulesStatus, string rules) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var (status, body) = path.Contains("/rules/branches/", StringComparison.Ordinal) ? (rulesStatus, rules) : (HttpStatusCode.OK, settings);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body), RequestMessage = request });
        }
    }

    private const string EveryMethod = """{"allow_merge_commit":true,"allow_squash_merge":true,"allow_rebase_merge":true}""";

    private static readonly Repository Repository = new() { RepositoryName = "widgets", OrgName = "acme", CloneUrl = "https://github.com/acme/widgets.git" };

    private static async Task<(MergeMethodOptions? Options, FakeGitHub GitHub)> ReadAsync(HttpStatusCode rulesStatus, string rules, string settings = EveryMethod)
    {
        var github = new FakeGitHub(settings, rulesStatus, rules);
        var limits = new GitHubRateLimitTracker();
        var service = new GitHubService(new HttpClient(github), new ConfigurationBuilder().Build(), limits, new GitHubETagCache(), new FakeGitHubApiUsageRecorder(), NullLogger<GitHubService>.Instance);
        var connector = new Connector { ConnectorId = 1, ConnectorName = "GitHub", ConnectorType = ConnectorType.GitHub, ApiBaseUrl = "https://api.github.com/", UserToken = "test-token" };
        var options = await new GitHubPullRequestMergeService(service, limits, NullLogger<GitHubPullRequestMergeService>.Instance)
            .GetMergeMethodsAsync(Repository, connector, prNumber: null, baseBranch: "release/2.0");
        return (options, github);
    }

    [Theory]
    [InlineData("[]", "Squash", "Merge,Squash,Rebase")]
    [InlineData("""[{"type":"pull_request","parameters":{"allowed_merge_methods":["merge"]}}]""", "Merge", "Merge")]
    [InlineData("""[{"type":"required_linear_history"}]""", "Squash", "Squash,Rebase")]
    [InlineData("""[{"type":"pull_request","parameters":{"allowed_merge_methods":["merge","rebase"]}},{"type":"required_linear_history"}]""", "Rebase", "Rebase")]
    [InlineData("""[{"type":"pull_request","parameters":{"required_approving_review_count":1}},{"type":"deletion"}]""", "Squash", "Merge,Squash,Rebase")]
    [InlineData("""[{"type":"pull_request","parameters":{"allowed_merge_methods":["merge"]}},{"type":"required_linear_history"}]""", null, "")]
    public async Task Rulesets_narrow_the_switches_and_the_default_is_the_first_method_left(string rules, string? expectedDefault, string expectedAllowed)
    {
        var (options, github) = await ReadAsync(HttpStatusCode.OK, rules);

        Assert.Equal(expectedDefault, options!.Default?.ToString());
        Assert.Equal(expectedAllowed.Split(',', StringSplitOptions.RemoveEmptyEntries).Order(), options.Allowed.Select(m => m.ToString()).Order());
        Assert.True(options.RulesRead);
        Assert.Contains(github.Paths, p => p.EndsWith("/rules/branches/release%2F2.0", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, true)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task No_rulesets_is_an_answer_and_unreadable_ones_are_reported(HttpStatusCode status, bool read)
    {
        var (options, _) = await ReadAsync(status, """{"message":"Upgrade to GitHub Pro or make this repository public to enable this feature."}""");

        Assert.Equal(read, options!.RulesRead);
        Assert.Equal(MergeMethod.Squash, options.Default);
    }

    [Theory]
    [InlineData(HttpStatusCode.MethodNotAllowed, "Squash merges are not allowed on this repository.", true)]
    [InlineData(HttpStatusCode.MethodNotAllowed, "Pull Request is not mergeable", false)]
    [InlineData(HttpStatusCode.Conflict, "Head branch was modified; not allowed.", false)]
    public void Only_a_refused_method_is_reported_as_one(HttpStatusCode status, string message, bool refused) =>
        Assert.Equal(refused, GitHubPullRequestMergeService.IsMethodRefusal(new HttpRequestException(message, null, status)));
}
