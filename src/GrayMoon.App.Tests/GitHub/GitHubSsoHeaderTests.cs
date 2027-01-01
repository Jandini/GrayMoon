using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitHub;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrayMoon.App.Tests.GitHub;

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
        handler.Routes["/user/repos?visibility=all&per_page=100"] = () => Json(HttpStatusCode.OK, "[]", "partial-results; organizations=111");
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
        handler.Routes["/user/repos?visibility=all&per_page=100"] = () => Json(HttpStatusCode.OK, "[]");

        var result = await CreateService(handler).TestConnectionAsync(CreateConnector());

        Assert.True(result.Success);
        Assert.Null(result.Warning);
        Assert.DoesNotContain(handler.Paths, p => p.StartsWith("/organizations/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_request_gives_a_short_error_without_the_url_and_is_remembered_until_it_succeeds()
    {
        // Issue 632, reopened: the error shown in Restore From Repository was GitHub's whole text with the authorize
        // URL, followed by advice about rate limits.
        const string url = "https://github.com/enterprises/acme-inc/sso?authorization_request=SECRET123";
        const string body = "{\"message\":\"Resource protected by organization SAML enforcement. The 'Acme-Org' organization has enabled or enforced SAML SSO.\\nTo access this repository, visit " + url + " and try your request again.\"}";
        var authorized = false;
        var handler = new RouteHandler();
        handler.Routes["/repos/Acme-Org/api/branches?per_page=1"] = () => authorized
            ? Json(HttpStatusCode.OK, "[]")
            : Json(HttpStatusCode.Forbidden, body, "required; url=" + url);
        var store = new GitHubSsoRequirementStore();
        var service = CreateService(handler, store);
        var connector = CreateConnector();
        store.Report(connector.ConnectorId, connector.ConnectorName, new GitHubSsoRefusal("Acme-Org", null), "repos/Acme-Org/api/branches?per_page=1");

        await service.RepeatSsoRefusedRequestsAsync(connector);

        var refused = Assert.Single(store.GetAll());
        Assert.Equal(new GitHubSsoRequirement(1, "github", "Acme-Org", url), refused);

        var error = GitHubApiErrorHelper.CreateHttpRequestException(HttpStatusCode.Forbidden, body);
        var shown = GitHubApiErrorHelper.FormatFriendlyGitHubHttpError(error);
        Assert.StartsWith("GitHub SSO authorization required.", shown, StringComparison.Ordinal);
        Assert.Contains("Acme-Org", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET123", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("rate limit", shown, StringComparison.OrdinalIgnoreCase);
        var typed = Assert.IsType<GitHubHttpRequestException>(error);
        Assert.Equal(url, typed.Sso!.AuthorizationUrl);
        Assert.DoesNotContain("SECRET123", typed.RawErrorContent, StringComparison.Ordinal);

        authorized = true;
        await service.RepeatSsoRefusedRequestsAsync(connector);

        Assert.Empty(store.GetAll());
    }

    [Fact]
    public async Task A_clean_connector_test_keeps_a_refusal_it_did_not_ask_about()
    {
        const string farUrl = "https://github.com/orgs/Far-Org/sso?authorization_request=SECRET123";
        var handler = new RouteHandler();
        handler.Routes["/user"] = () => Json(HttpStatusCode.OK, """{"login":"me"}""");
        handler.Routes["/user/repos?visibility=all&per_page=100"] = () => Json(HttpStatusCode.OK, "[]");
        handler.Routes["/repos/Far-Org/x/branches?per_page=1"] = () => Json(HttpStatusCode.Forbidden, """{"message":"SAML"}""", "required; url=" + farUrl);
        var store = new GitHubSsoRequirementStore();
        store.Report(1, "github", new GitHubSsoRefusal("Far-Org", farUrl), "repos/Far-Org/x/branches?per_page=1");

        var result = await CreateService(handler, store).TestConnectionAsync(CreateConnector());

        Assert.True(result.Success);
        Assert.Equal("Far-Org", Assert.Single(store.GetAll()).Organization);
    }

    [Fact]
    public async Task The_authorize_url_of_a_refused_request_is_not_logged()
    {
        const string body = """{"message":"The 'Acme-Org' organization has enabled or enforced SAML SSO. Visit https://github.com/orgs/Acme-Org/sso?authorization_request=SECRET123 and try again."}""";
        var handler = new RouteHandler();
        handler.Routes["/user"] = () => Json(HttpStatusCode.Forbidden, body, "required; url=" + AuthorizeUrl);
        var logger = new CapturingLogger();
        var service = new GitHubService(
            new HttpClient(handler), new ConfigurationBuilder().Build(), new GitHubRateLimitTracker(),
            new GitHubETagCache(), new FakeGitHubApiUsageRecorder(), logger);

        await service.TestConnectionAsync(CreateConnector());

        Assert.NotEmpty(logger.Lines);
        Assert.DoesNotContain(logger.Lines, line => line.Contains("SECRET123", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_registered_GitHub_service_reports_refusals_to_the_store_the_pages_read()
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        var database = Path.Combine(Path.GetTempPath(), "graymoon-container-validation", "graymoon.db");
        builder.Services.AddGrayMoonServices(builder.Configuration, $"Data Source={database};Cache=Shared;Default Timeout=5;Foreign Keys=True;");
        await using var app = builder.Build();
        await using var scope = app.Services.CreateAsyncScope();

        var service = scope.ServiceProvider.GetRequiredService<GitHubService>();

        var field = typeof(GitHubService).GetField("_ssoRequirements", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.Same(app.Services.GetRequiredService<GitHubSsoRequirementStore>(), field.GetValue(service));
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<GitHubService>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception) + " " + exception);
    }

    [Fact]
    public void A_403_that_is_not_about_sso_stays_an_ordinary_error()
    {
        var error = GitHubApiErrorHelper.CreateHttpRequestException(HttpStatusCode.Forbidden, """{"message":"Resource not accessible by personal access token"}""");

        Assert.Null(Assert.IsType<GitHubHttpRequestException>(error).Sso);
    }

    [Fact]
    public void One_banner_per_connector_and_authorize_page()
    {
        const string enterprise = "https://github.com/enterprises/acme-inc/sso?authorization_request=";
        var banners = GitHubSsoBanner.Build(
        [
            new GitHubSsoRequirement(1, "work", "Acme-Org", enterprise + "ONE"),
            new GitHubSsoRequirement(1, "work", "Acme-Labs", enterprise + "TWO"),
            new GitHubSsoRequirement(1, "work", "acme-org", null),
            new GitHubSsoRequirement(2, "other", "Else", null),
        ]);

        Assert.Collection(banners,
            other =>
            {
                Assert.Equal("Connector \"other\" uses a token that needs to be authorized.", other.Title);
                Assert.Null(other.AuthorizationUrl);
                Assert.Contains("Configure SSO", other.Detail, StringComparison.Ordinal);
            },
            work =>
            {
                Assert.Equal(["Acme-Labs", "Acme-Org"], work.Organizations);
                Assert.Equal(enterprise + "ONE", work.AuthorizationUrl);
                Assert.DoesNotContain("authorization_request", work.Title + work.Detail, StringComparison.Ordinal);
            });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string? ssoHeader = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (ssoHeader != null)
            response.Headers.TryAddWithoutValidation("X-GitHub-SSO", ssoHeader);
        return response;
    }

    private static GitHubService CreateService(HttpMessageHandler handler, GitHubSsoRequirementStore? store = null) => new(
        new HttpClient(handler),
        new ConfigurationBuilder().Build(),
        new GitHubRateLimitTracker(),
        new GitHubETagCache(),
        new FakeGitHubApiUsageRecorder(),
        NullLogger<GitHubService>.Instance,
        store);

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
