using System.Net;
using System.Text;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests;

/// <summary>
/// Issue 632: GitHub marks a list it shortened for SSO with <c>X-GitHub-SSO: partial-results</c> (organization IDs) and
/// a refused organization request with <c>required; url=...</c>. The saved connector's Test reported only "OK".
/// </summary>
public sealed class GitHubSsoHeaderTests
{
    private const string AuthorizeUrl = "https://github.com/orgs/Example/sso?authorization_request=SECRET123";

    [Fact]
    public void Partial_results_header_gives_the_organization_ids()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("X-GitHub-SSO", "partial-results; organizations=21955855,20582480");

        Assert.Equal([21955855L, 20582480L], GitHubSsoHeader.ReadPartialResultOrganizationIds(response.Headers));
    }

    [Fact]
    public void A_response_without_the_header_is_complete()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK);

        Assert.Empty(GitHubSsoHeader.ReadPartialResultOrganizationIds(response.Headers));
        Assert.Null(GitHubSsoHeader.ReadAuthorizationUrl(response.Headers));
    }

    [Fact]
    public void Required_header_gives_the_authorize_page_and_names_the_organization()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
        response.Headers.TryAddWithoutValidation("X-GitHub-SSO", "required; url=" + AuthorizeUrl);

        var organization = GitHubSsoHeader.FromLookup(42, response.Headers);

        Assert.Equal(new GitHubSsoOrganization(42, "Example", AuthorizeUrl), organization);
    }

    [Theory]
    [InlineData("required; url=https://evil.example/orgs/Example/sso?authorization_request=x")]
    [InlineData("required; url=http://github.com/orgs/Example/sso?authorization_request=x")]
    [InlineData("required; url=https://github.com/login?return_to=x")]
    public void An_authorize_url_that_is_not_a_github_sso_page_is_dropped(string header)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
        response.Headers.TryAddWithoutValidation("X-GitHub-SSO", header);

        Assert.Equal(new GitHubSsoOrganization(7, null, null), GitHubSsoHeader.FromLookup(7, response.Headers));
    }

    [Fact]
    public async Task Saved_connector_test_succeeds_with_a_warning_that_names_the_organization_and_holds_no_url()
    {
        var handler = new RouteHandler();
        handler.Routes["/user"] = () => Json(HttpStatusCode.OK, """{"login":"me"}""");
        handler.Routes["/user/repos?visibility=all&per_page=1"] = () => Json(HttpStatusCode.OK, "[]", "partial-results; organizations=111");
        handler.Routes["/organizations/111"] = () => Json(HttpStatusCode.Forbidden, """{"message":"SAML"}""", "required; url=" + AuthorizeUrl);

        var result = await CreateService(handler).TestConnectionAsync(CreateConnector());

        Assert.True(result.Success);
        Assert.NotNull(result.Warning);
        Assert.Contains("single sign-on of Example", result.Warning, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET123", result.Warning, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", result.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saved_connector_test_without_the_header_has_no_warning()
    {
        var handler = new RouteHandler();
        handler.Routes["/user"] = () => Json(HttpStatusCode.OK, """{"login":"me"}""");
        handler.Routes["/user/repos?visibility=all&per_page=1"] = () => Json(HttpStatusCode.OK, "[]");

        var result = await CreateService(handler).TestConnectionAsync(CreateConnector());

        Assert.True(result.Success);
        Assert.Null(result.Warning);
        Assert.DoesNotContain(handler.Paths, p => p.StartsWith("/organizations/", StringComparison.Ordinal));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string? ssoHeader = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (ssoHeader != null)
            response.Headers.TryAddWithoutValidation("X-GitHub-SSO", ssoHeader);
        return response;
    }

    private static GitHubService CreateService(HttpMessageHandler handler) => new(
        new HttpClient(handler),
        new ConfigurationBuilder().Build(),
        new GitHubRateLimitTracker(),
        new GitHubETagCache(),
        new FakeGitHubApiUsageRecorder(),
        NullLogger<GitHubService>.Instance);

    private static Connector CreateConnector() => new()
    {
        ConnectorId = 1,
        ConnectorName = "github",
        ConnectorType = ConnectorType.GitHub,
        ApiBaseUrl = "https://api.github.com/",
        UserToken = "test-token",
        IsActive = true
    };

    private sealed class RouteHandler : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpResponseMessage>> Routes { get; } = new(StringComparer.Ordinal);

        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            Paths.Add(path);
            return Task.FromResult(Routes.TryGetValue(path, out var route)
                ? route()
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }
    }
}
