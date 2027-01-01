using System.Net;
using System.Text;
using GrayMoon.App.Models;
using GrayMoon.App.Services.GitChanges;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Tests.GitHub;

/// <summary>
/// Issue 597: the workflow badge of a private repository answers 404 to every request without a browser session,
/// so the preview showed a text chip for it. The badge is now drawn from the REST API, and the chip is left for
/// an image that really cannot be loaded.
/// </summary>
public sealed class GitHubWorkflowBadgeTests
{
    private const string BadgeUrl = "https://github.com/org/private-repo/actions/workflows/build.yml/badge.svg";
    private const string Api = "https://api.github.com/repos/org/private-repo";

    [Fact]
    public async Task A_private_workflow_badge_is_drawn_from_the_api_instead_of_the_text_chip()
    {
        var http = new FakeHttp();
        http.Json($"{Api}/actions/workflows/build.yml", """{"name":"Build"}""");
        http.Json(Api, """{"default_branch":"main"}""");
        http.Json($"{Api}/actions/workflows/build.yml/runs?per_page=1&status=completed&branch=main", """{"workflow_runs":[{"conclusion":"success"}]}""");

        var result = await EmbedAsync(http, $"""<p><a href="https://github.com/org/private-repo/actions"><img src="{BadgeUrl}" alt="Build"></a></p>""", token: "secret");

        Assert.DoesNotContain("markdown-img-fallback", result);
        var svg = EmbeddedSvg(result);
        Assert.Contains(">Build</text>", svg);
        Assert.Contains(">passing</text>", svg);
        Assert.Contains("href=\"https://github.com/org/private-repo/actions\"", result);
    }

    [Fact]
    public async Task The_branch_and_event_of_the_badge_url_are_asked_for_and_a_failed_run_is_failing()
    {
        var http = new FakeHttp();
        http.Json($"{Api}/actions/workflows/build.yml", """{"name":"Build & Test"}""");
        http.Json($"{Api}/actions/workflows/build.yml/runs?per_page=1&status=completed&branch=release%2F1.0&event=push", """{"workflow_runs":[{"conclusion":"failure"}]}""");

        var result = await EmbedAsync(http, $"""<img src="{BadgeUrl}?branch=release%2F1.0&amp;event=push" alt="Build">""", token: "secret");

        var svg = EmbeddedSvg(result);
        Assert.Contains(">Build &amp; Test</text>", svg);
        Assert.Contains(">failing</text>", svg);
        Assert.DoesNotContain(http.Requests, r => r.Url == Api);
    }

    [Fact]
    public async Task A_workflow_without_a_completed_run_shows_no_status()
    {
        var http = new FakeHttp();
        http.Json($"{Api}/actions/workflows/build.yml", """{"name":"Build"}""");
        http.Json(Api, """{"default_branch":"main"}""");
        http.Json($"{Api}/actions/workflows/build.yml/runs?per_page=1&status=completed&branch=main", """{"workflow_runs":[]}""");

        var result = await EmbedAsync(http, $"""<img src="{BadgeUrl}" alt="Build">""", token: "secret");

        Assert.Contains(">no status</text>", EmbeddedSvg(result));
    }

    [Fact]
    public async Task A_badge_the_token_cannot_read_keeps_the_text_chip()
    {
        var http = new FakeHttp();

        var result = await EmbedAsync(http, $"""<img src="{BadgeUrl}" alt="Build">""", token: "secret");

        Assert.Contains("markdown-img-fallback", result);
        Assert.Contains(">Build</span>", result);
    }

    [Fact]
    public async Task Without_a_token_the_api_is_not_asked()
    {
        var http = new FakeHttp();

        var result = await EmbedAsync(http, $"""<img src="{BadgeUrl}" alt="Build">""", token: null);

        Assert.Contains("markdown-img-fallback", result);
        Assert.DoesNotContain(http.Requests, r => r.Url.StartsWith("https://api.github.com/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_token_is_sent_to_the_github_api_only()
    {
        var http = new FakeHttp();
        const string elsewhere = "https://example.com/org/private-repo/actions/workflows/build.yml/badge.svg";

        var result = await EmbedAsync(http, $"""<img src="{elsewhere}" alt="Build">""", token: "secret");

        Assert.Contains("markdown-img-fallback", result);
        Assert.All(http.Requests, r => Assert.Null(r.Authorization));
        Assert.All(http.Requests, r => Assert.Equal(elsewhere, r.Url));
    }

    [Fact]
    public async Task A_badge_that_downloads_is_embedded_as_it_is()
    {
        var http = new FakeHttp();
        http.Svg(BadgeUrl, """<svg xmlns="http://www.w3.org/2000/svg"><text>original</text></svg>""");

        var result = await EmbedAsync(http, $"""<img src="{BadgeUrl}" alt="Build">""", token: "secret");

        Assert.Contains(">original</text>", EmbeddedSvg(result));
        Assert.Single(http.Requests);
    }

    [Theory]
    [InlineData("https://github.com/o/r/actions/workflows/build.yml/badge.svg", "o", "r", "build.yml", null, null)]
    [InlineData("https://github.com/o/r/actions/workflows/ci.yaml/badge.svg?branch=dev&event=push", "o", "r", "ci.yaml", "dev", "push")]
    public void A_workflow_badge_url_is_read(string url, string owner, string repository, string file, string? branch, string? eventName)
    {
        Assert.Equal(new GitHubWorkflowBadgeRequest(owner, repository, file, branch, eventName), GitHubWorkflowBadge.TryParse(url));
    }

    [Theory]
    [InlineData("http://github.com/o/r/actions/workflows/build.yml/badge.svg")]
    [InlineData("https://github.com.evil.example/o/r/actions/workflows/build.yml/badge.svg")]
    [InlineData("https://github.com/o/r/workflows/Build/badge.svg")]
    [InlineData("https://github.com/o/r/actions/workflows/build.yml")]
    [InlineData("https://github.com/o/r/actions/workflows/a%2Fb.yml/badge.svg")]
    [InlineData("https://img.shields.io/badge/docs-wiki-blue")]
    public void Anything_else_is_not_a_workflow_badge(string url)
    {
        Assert.Null(GitHubWorkflowBadge.TryParse(url));
    }

    [Fact]
    public void The_drawn_badge_escapes_the_workflow_name()
    {
        var svg = GitHubWorkflowBadge.RenderSvg("<script>alert(1)</script>", GitHubWorkflowBadgeStatus.Passing);

        Assert.DoesNotContain("<script", svg);
        Assert.Contains("&lt;script&gt;", svg);
    }

    private static Task<string> EmbedAsync(FakeHttp http, string html, string? token)
    {
        var embedder = new MarkdownImageEmbedder(
            new FakeWorkerBridge(),
            http,
            NullLogger<MarkdownImageEmbedder>.Instance,
            Options.Create(new WorkspaceOptions { MaxParallelOperations = 2 }));
        return embedder.EmbedAsync(html, "README.md", (_, _) => Task.FromResult<MarkdownLocalImage?>(null), token);
    }

    private static string EmbeddedSvg(string html)
    {
        const string marker = "src=\"data:image/svg+xml;base64,";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "No embedded SVG in: " + html);
        start += marker.Length;
        return Encoding.UTF8.GetString(Convert.FromBase64String(html[start..html.IndexOf('"', start)]));
    }

    private sealed record SeenRequest(string Url, string? Authorization);

    /// <summary>Answers the URLs it was given and 404 for every other one, as github.com does for a private badge.</summary>
    private sealed class FakeHttp : HttpMessageHandler, IHttpClientFactory
    {
        private readonly Dictionary<string, (string Body, string ContentType)> _responses = new(StringComparer.Ordinal);
        private readonly List<SeenRequest> _requests = [];

        public IReadOnlyList<SeenRequest> Requests
        {
            get
            {
                lock (_requests)
                {
                    return _requests.ToList();
                }
            }
        }

        public void Json(string url, string body) => _responses[url] = (body, "application/json");

        public void Svg(string url, string body) => _responses[url] = (body, "image/svg+xml");

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (_requests)
            {
                _requests.Add(new SeenRequest(url, request.Headers.Authorization?.ToString()));
            }

            if (!_responses.TryGetValue(url, out var response))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not Found") });
            }

            // The API answers only a request that carries the token.
            if (url.StartsWith("https://api.github.com/", StringComparison.Ordinal) && request.Headers.Authorization?.ToString() != "Bearer secret")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response.Body, Encoding.UTF8, response.ContentType),
            });
        }
    }
}
