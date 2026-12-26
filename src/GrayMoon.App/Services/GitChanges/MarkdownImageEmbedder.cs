using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GrayMoon.App.Models;
using GrayMoon.App.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>The bytes of an image next to a markdown file, and its content type when the source knows it.</summary>
public sealed record MarkdownLocalImage(byte[] Bytes, string? ContentType);

/// <summary>
/// Rewrites relative (and remote) markdown image <c>src</c> values to data URIs so Preview can render
/// them inside the App (no repository filesystem access; WebView2 also has no GitHub session cookies).
/// </summary>
public sealed class MarkdownImageEmbedder(
    IWorkerBridge workerBridge,
    IHttpClientFactory httpClientFactory,
    ILogger<MarkdownImageEmbedder> logger,
    IOptions<WorkspaceOptions> workspaceOptions)
{
    private const int MaxImages = 24;
    private const long MaxRemoteBytes = 2 * 1024 * 1024;

    private static readonly Regex ImgSrc = new(
        @"<img\b[^>]*?\bsrc\s*=\s*(?:""([^""]+)""|'([^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public Task<string> EmbedAsync(
        string html,
        string workspaceRoot,
        string workspaceName,
        string repositoryName,
        string? workspaceRepositoryName,
        string markdownRelativePath,
        string? githubBearerToken = null,
        CancellationToken cancellationToken = default) =>
        EmbedAsync(
            html,
            markdownRelativePath,
            async (path, ct) => (await new WorkingTreeAssetSource(workerBridge, workspaceRoot, workspaceName, repositoryName, workspaceRepositoryName, logger)
                .LoadAsync(path, ct)).Image,
            githubBearerToken,
            cancellationToken);

    /// <summary>
    /// The same embedding with the caller's own file source: <paramref name="loadLocalImage"/> gets the path of an
    /// image relative to the root <paramref name="markdownRelativePath"/> is relative to (the repository, or the
    /// context root for a document outside every repository) and returns its bytes, or null when it cannot be read.
    /// The Documents page reads through the Worker's context-root read, which also refuses a path that leaves the root.
    /// </summary>
    public Task<string> EmbedAsync(
        string html,
        string markdownRelativePath,
        Func<string, CancellationToken, Task<MarkdownLocalImage?>> loadLocalImage,
        string? githubBearerToken = null,
        CancellationToken cancellationToken = default) =>
        EmbedCoreAsync(
            html,
            markdownRelativePath,
            async (path, ct) =>
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return null;
                }

                try
                {
                    var image = await loadLocalImage(path, ct);
                    return image is null
                        ? null
                        : MarkdownImageData.TryBuildDataUri(
                            path,
                            string.IsNullOrWhiteSpace(image.ContentType) ? MarkdownImageData.GuessContentTypeFromPath(path) : image.ContentType,
                            image.Bytes);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogDebug(ex, "Failed to embed markdown image {Path}", path);
                    return null;
                }
            },
            githubBearerToken,
            cancellationToken);

    private async Task<string> EmbedCoreAsync(
        string html,
        string markdownRelativePath,
        Func<string?, CancellationToken, Task<string?>> loadLocalDataUri,
        string? githubBearerToken,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(html))
        {
            return html;
        }

        var matches = ImgSrc.Matches(html);
        if (matches.Count == 0)
        {
            return html;
        }

        var markdownDir = Path.GetDirectoryName(markdownRelativePath.Replace('\\', '/'))?.Replace('\\', '/') ?? string.Empty;
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);

        // Distinct embeddable sources in document order (deduped by src).
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in matches)
        {
            var src = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
            if (string.IsNullOrWhiteSpace(src) || src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || !seen.Add(src))
            {
                continue;
            }

            if (MarkdownImageData.IsHttpUrl(src) || (!src.StartsWith('#') && !LooksLikeScheme(src)))
            {
                candidates.Add(src);
            }
        }

        // The src comes out of rendered HTML, so it is HTML-escaped ("a.svg?x=1&amp;y=2"). The escaped text stays the
        // key for the replacement in the output; the request and the repository path use the decoded value.
        async Task<string?> LoadAsync(string src)
        {
            var raw = System.Net.WebUtility.HtmlDecode(src);
            return MarkdownImageData.IsHttpUrl(raw)
                ? await TryDownloadRemoteAsync(raw, githubBearerToken, cancellationToken)
                : await loadLocalDataUri(ResolveRepoRelativePath(markdownDir, raw), cancellationToken);
        }

        // Load in document-order batches of at most MaxParallelOperations. A batch never holds more sources
        // than there are embeds left under MaxImages, so the cap holds exactly and the result is the same
        // as the sequential pass: the first MaxImages sources that embed successfully, in document order.
        var maxParallel = Math.Max(1, workspaceOptions.Value.MaxParallelOperations);
        var next = 0;
        while (next < candidates.Count && replacements.Count < MaxImages)
        {
            var batchSize = Math.Min(Math.Min(maxParallel, MaxImages - replacements.Count), candidates.Count - next);
            var batch = candidates.GetRange(next, batchSize);
            next += batchSize;

            var loaded = await Task.WhenAll(batch.Select(LoadAsync));
            for (var i = 0; i < batch.Count; i++)
            {
                if (loaded[i] != null)
                {
                    replacements[batch[i]] = loaded[i]!;
                }
            }
        }

        var result = html;
        foreach (var (from, to) in replacements)
        {
            result = result.Replace($"src=\"{from}\"", $"src=\"{to}\"", StringComparison.Ordinal);
            result = result.Replace($"src='{from}'", $"src='{to}'", StringComparison.Ordinal);
        }

        // Private badges / failed downloads leave a broken <img> (oversized browser placeholder).
        // Swap those for a compact alt-text chip; outer <a> (if any) stays clickable.
        return RewriteUnembeddedRemoteImages(result);
    }

    private static readonly Regex RemoteImgTag = new(
        @"<img\b(?<attrs>[^>]*?)\bsrc\s*=\s*(?:""(?<src>https?://[^""]+)""|'(?<src>https?://[^']+)')(?<attrs2>[^>]*)>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AltAttr = new(
        @"\balt\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Replaces remote <c>img</c> tags that were not embedded as data URIs with a small text chip
    /// (uses <c>alt</c>, e.g. Build for Actions badges) so Preview never shows a broken-image icon.
    /// </summary>
    internal static string RewriteUnembeddedRemoteImages(string html)
    {
        if (string.IsNullOrEmpty(html) || html.IndexOf("<img", StringComparison.OrdinalIgnoreCase) < 0)
        {
            return html;
        }

        return RemoteImgTag.Replace(html, static match =>
        {
            // Already HTML-escaped (it was read out of an attribute); decoded below so the title is escaped once.
            var src = match.Groups["src"].Value;
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return match.Value;
            }

            var attrs = match.Groups["attrs"].Value + match.Groups["attrs2"].Value;
            var altMatch = AltAttr.Match(attrs);
            var label = altMatch.Success && !string.IsNullOrWhiteSpace(altMatch.Groups["v"].Value)
                ? altMatch.Groups["v"].Value.Trim()
                : "image";

            return $"<span class=\"markdown-img-fallback\" title=\"{HtmlAttributeEncode(System.Net.WebUtility.HtmlDecode(src))}\">{HtmlEncode(label)}</span>";
        });
    }

    private static string HtmlEncode(string value) =>
        System.Net.WebUtility.HtmlEncode(value);

    private static string HtmlAttributeEncode(string value) =>
        System.Net.WebUtility.HtmlEncode(value).Replace("\"", "&quot;", StringComparison.Ordinal);

    private async Task<string?> TryDownloadRemoteAsync(string url, string? githubBearerToken, CancellationToken cancellationToken)
    {
        try
        {
            var client = httpClientFactory.CreateClient(nameof(MarkdownImageEmbedder));
            var bytes = await DownloadBytesAsync(client, url, bearerToken: null, cancellationToken);
            if (bytes is null && !string.IsNullOrWhiteSpace(githubBearerToken) && IsGitHubWebUrl(url))
            {
                // Files of a private repository (raw.githubusercontent.com) 404 anonymously; retry with the connector token.
                bytes = await DownloadBytesAsync(client, url, githubBearerToken, cancellationToken);
            }

            if (bytes is null || bytes.Length == 0)
            {
                // A private repository's workflow badge is served to a browser session only, never to a token.
                // The REST API holds the same state, so the badge is drawn from it.
                return !string.IsNullOrWhiteSpace(githubBearerToken) && GitHubWorkflowBadge.TryParse(url) is { } badge
                    ? await TryBuildWorkflowBadgeAsync(client, badge, githubBearerToken, cancellationToken)
                    : null;
            }

            var contentType = MarkdownImageData.GuessContentTypeFromPath(url);
            return MarkdownImageData.TryBuildDataUri(url, contentType, bytes);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to download markdown image {Url}", url);
            return null;
        }
    }

    /// <summary>
    /// The workflow badge as GitHub would show it, from the REST API: the workflow's name and the conclusion of
    /// its latest completed run on the badge's branch (the default branch when the URL names none). Null when the
    /// token cannot read the workflow, and then the caller's text chip stays.
    /// </summary>
    private static async Task<string?> TryBuildWorkflowBadgeAsync(
        HttpClient client,
        GitHubWorkflowBadgeRequest badge,
        string bearerToken,
        CancellationToken cancellationToken)
    {
        var repositoryUrl = $"{GitHubWorkflowBadge.ApiBaseUrl}repos/{badge.Owner}/{badge.Repository}";
        var workflowUrl = $"{repositoryUrl}/actions/workflows/{badge.WorkflowFile}";

        using var workflow = await GetApiJsonAsync(client, workflowUrl, bearerToken, cancellationToken);
        if (workflow is null || !workflow.RootElement.TryGetProperty("name", out var nameElement))
        {
            return null;
        }

        var branch = badge.Branch;
        if (branch is null)
        {
            using var repository = await GetApiJsonAsync(client, repositoryUrl, bearerToken, cancellationToken);
            if (repository is null || !repository.RootElement.TryGetProperty("default_branch", out var branchElement))
            {
                return null;
            }

            branch = branchElement.GetString();
        }

        var runsUrl = $"{workflowUrl}/runs?per_page=1&status=completed&branch={Uri.EscapeDataString(branch ?? string.Empty)}";
        if (badge.Event is { } eventName)
        {
            runsUrl += $"&event={Uri.EscapeDataString(eventName)}";
        }

        using var runs = await GetApiJsonAsync(client, runsUrl, bearerToken, cancellationToken);
        if (runs is null || !runs.RootElement.TryGetProperty("workflow_runs", out var runList) || runList.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? conclusion = null;
        if (runList.GetArrayLength() > 0 && runList[0].TryGetProperty("conclusion", out var conclusionElement))
        {
            conclusion = conclusionElement.GetString();
        }

        var svg = GitHubWorkflowBadge.RenderSvg(nameElement.GetString() ?? string.Empty, GitHubWorkflowBadge.StatusOf(conclusion));
        return $"data:image/svg+xml;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(svg))}";
    }

    private static async Task<JsonDocument?> GetApiJsonAsync(HttpClient client, string url, string bearerToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength is > MaxRemoteBytes)
        {
            return null;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }

    private static async Task<byte[]?> DownloadBytesAsync(
        HttpClient client,
        string url,
        string? bearerToken,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("image/svg+xml,image/*,*/*;q=0.8");
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var length = response.Content.Headers.ContentLength;
        if (length is > MaxRemoteBytes)
        {
            return null;
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (bytes.Length == 0 || bytes.Length > MaxRemoteBytes)
        {
            return null;
        }

        // Prefer server content-type when present; caller still validates via MarkdownImageData.TryBuildDataUri.
        _ = mediaType;
        return bytes;
    }

    private static string? ResolveRepoRelativePath(string markdownDir, string src)
    {
        var cleaned = src.Trim();
        var hash = cleaned.IndexOf('#');
        if (hash >= 0)
        {
            cleaned = cleaned[..hash];
        }

        var query = cleaned.IndexOf('?');
        if (query >= 0)
        {
            cleaned = cleaned[..query];
        }

        cleaned = cleaned.Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(cleaned) || cleaned.StartsWith('/'))
        {
            return null;
        }

        return MarkdownLinkResolver.CombinePath(markdownDir, cleaned);
    }

    private static bool IsGitHubWebUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("camo.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeScheme(string src)
    {
        var colon = src.IndexOf(':');
        return colon > 0 && src.AsSpan(0, colon).ToString().All(static c => char.IsLetter(c));
    }
}
