using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>What a GitHub Actions workflow badge URL asks for.</summary>
internal sealed record GitHubWorkflowBadgeRequest(string Owner, string Repository, string WorkflowFile, string? Branch, string? Event);

/// <summary>The three states GitHub's own workflow badge shows.</summary>
internal enum GitHubWorkflowBadgeStatus
{
    NoStatus,
    Passing,
    Failing,
}

/// <summary>
/// The workflow badge of a private repository cannot be downloaded: github.com serves it to a browser session
/// only and answers 404 to a token. The same information is in the REST API, so the preview draws the badge
/// itself. This type reads the badge URL and draws the image; <see cref="MarkdownImageEmbedder"/> does the requests.
/// </summary>
internal static partial class GitHubWorkflowBadge
{
    /// <summary>The only API the connector token is sent to for a badge.</summary>
    public const string ApiBaseUrl = "https://api.github.com/";

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+$")]
    private static partial Regex SafeSegment();

    /// <summary>
    /// Reads <c>https://github.com/{owner}/{repo}/actions/workflows/{file}/badge.svg</c> with its optional
    /// <c>branch</c> and <c>event</c> query. Any other host or path is not a workflow badge.
    /// </summary>
    public static GitHubWorkflowBadgeRequest? TryParse(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 6
            || !segments[2].Equals("actions", StringComparison.OrdinalIgnoreCase)
            || !segments[3].Equals("workflows", StringComparison.OrdinalIgnoreCase)
            || !segments[5].Equals("badge.svg", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var owner = Uri.UnescapeDataString(segments[0]);
        var repository = Uri.UnescapeDataString(segments[1]);
        var file = Uri.UnescapeDataString(segments[4]);
        if (!SafeSegment().IsMatch(owner) || !SafeSegment().IsMatch(repository) || !SafeSegment().IsMatch(file))
        {
            return null;
        }

        string? branch = null;
        string? eventName = null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0)
            {
                continue;
            }

            var value = Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' '));
            if (value.Length == 0)
            {
                continue;
            }

            switch (pair[..equals])
            {
                case "branch":
                    branch = value;
                    break;
                case "event":
                    eventName = value;
                    break;
            }
        }

        return new GitHubWorkflowBadgeRequest(owner, repository, file, branch, eventName);
    }

    /// <summary>The badge state of a completed run's conclusion; no run is <see cref="GitHubWorkflowBadgeStatus.NoStatus"/>.</summary>
    public static GitHubWorkflowBadgeStatus StatusOf(string? conclusion) => conclusion switch
    {
        null or "" => GitHubWorkflowBadgeStatus.NoStatus,
        "success" => GitHubWorkflowBadgeStatus.Passing,
        "skipped" or "neutral" => GitHubWorkflowBadgeStatus.NoStatus,
        _ => GitHubWorkflowBadgeStatus.Failing,
    };

    /// <summary>Draws the badge: the workflow name on dark gray and the state on green, red or gray.</summary>
    public static string RenderSvg(string workflowName, GitHubWorkflowBadgeStatus status)
    {
        var name = string.IsNullOrWhiteSpace(workflowName) ? "workflow" : workflowName.Trim();
        var (text, color) = status switch
        {
            GitHubWorkflowBadgeStatus.Passing => ("passing", "#2da44e"),
            GitHubWorkflowBadgeStatus.Failing => ("failing", "#cf222e"),
            _ => ("no status", "#6e7781"),
        };

        var left = TextWidth(name) + 14;
        var right = TextWidth(text) + 14;
        var width = left + right;
        var label = Escape($"{name}: {text}");

        var svg = new StringBuilder();
        svg.Append(CultureInfo.InvariantCulture, $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"20\" role=\"img\" aria-label=\"{label}\">");
        svg.Append(CultureInfo.InvariantCulture, $"<title>{label}</title>");
        svg.Append(CultureInfo.InvariantCulture, $"<clipPath id=\"r\"><rect width=\"{width}\" height=\"20\" rx=\"3\"/></clipPath>");
        svg.Append("<g clip-path=\"url(#r)\">");
        svg.Append(CultureInfo.InvariantCulture, $"<rect width=\"{left}\" height=\"20\" fill=\"#24292f\"/>");
        svg.Append(CultureInfo.InvariantCulture, $"<rect x=\"{left}\" width=\"{right}\" height=\"20\" fill=\"{color}\"/>");
        svg.Append("</g>");
        svg.Append("<g fill=\"#ffffff\" text-anchor=\"middle\" font-family=\"DejaVu Sans,Verdana,Geneva,sans-serif\" font-size=\"11\">");
        svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{left / 2.0:0.#}\" y=\"14\">{Escape(name)}</text>");
        svg.Append(CultureInfo.InvariantCulture, $"<text x=\"{left + (right / 2.0):0.#}\" y=\"14\">{Escape(text)}</text>");
        svg.Append("</g></svg>");
        return svg.ToString();
    }

    // No font metrics on the server: an 11px sans-serif averages about 6.6px a character, narrow ones about half.
    private static int TextWidth(string text)
    {
        var width = 0.0;
        foreach (var c in text)
        {
            width += c is 'i' or 'l' or 'j' or 't' or 'f' or 'r' or 'I' or '.' or ',' or ':' or ' ' or '-' or '|' ? 4.0
                : char.IsUpper(c) || c is 'm' or 'w' ? 8.2
                : 6.6;
        }

        return (int)Math.Ceiling(width);
    }

    private static string Escape(string value) =>
        System.Net.WebUtility.HtmlEncode(value);
}
