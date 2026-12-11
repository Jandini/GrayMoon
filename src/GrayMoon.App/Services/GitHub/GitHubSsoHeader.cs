using System.Net.Http.Headers;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitHub;

/// <summary>
/// One organization GitHub left out of a list because the token is not authorized for its SAML single sign-on.
/// <see cref="AuthorizationUrl"/> is the validated authorize page; it holds a one-hour credential, so it is shown as a
/// link only and never logged or stored. <see cref="Login"/> is null when GitHub did not name the organization.
/// </summary>
public sealed record GitHubSsoOrganization(long Id, string? Login, string? AuthorizationUrl)
{
    public string DisplayName => Login ?? $"organization {Id}";
}

/// <summary>
/// Reads GitHub's <c>X-GitHub-SSO</c> response header. A list answered for a token that still needs SSO authorization
/// carries <c>partial-results; organizations=21955855,20582480</c> (organization IDs). A request for one of those
/// organizations' own resources answers 403 with <c>required; url=https://github.com/orgs/{login}/sso?...</c>.
/// The header is the only signal: a 200 or a short list is never read as SSO.
/// </summary>
public static class GitHubSsoHeader
{
    public const string HeaderName = "X-GitHub-SSO";

    /// <summary>At most this many organizations are looked up by ID, one request each.</summary>
    public const int MaxOrganizationLookups = 10;

    /// <summary>The organization IDs of a <c>partial-results</c> header; empty when the list was complete.</summary>
    public static IReadOnlyList<long> ReadPartialResultOrganizationIds(HttpResponseHeaders headers)
    {
        var ids = new List<long>();
        foreach (var value in Values(headers))
        {
            var parts = value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || !parts[0].Equals("partial-results", StringComparison.OrdinalIgnoreCase))
                continue;

            foreach (var part in parts.Skip(1))
            {
                const string prefix = "organizations=";
                if (!part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                foreach (var item in part[prefix.Length..].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (long.TryParse(item, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
                        && id > 0 && !ids.Contains(id))
                        ids.Add(id);
                }
            }
        }

        return ids;
    }

    /// <summary>True for a <c>required</c> header: the request was refused until the token is authorized.</summary>
    public static bool IsRequired(HttpResponseHeaders headers)
        => Values(headers).Any(value => value.Split(';', 2, StringSplitOptions.TrimEntries)[0].Equals("required", StringComparison.OrdinalIgnoreCase));

    /// <summary>The validated authorize URL of a <c>required; url=...</c> header, or null.</summary>
    public static string? ReadAuthorizationUrl(HttpResponseHeaders headers)
    {
        foreach (var value in Values(headers))
        {
            var parts = value.Split(';', 2, StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || !parts[0].Equals("required", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!parts[1].StartsWith("url=", StringComparison.OrdinalIgnoreCase))
                continue;

            var url = GitHubSsoAuthorization.TryValidateAuthorizationUrl(parts[1]["url=".Length..]);
            if (url != null)
                return url;
        }

        return null;
    }

    /// <summary>The organization login of a validated <c>https://github.com/orgs/{login}/sso</c> URL, or null.</summary>
    public static string? OrganizationLogin(string? authorizationUrl)
    {
        var url = GitHubSsoAuthorization.TryValidateAuthorizationUrl(authorizationUrl);
        if (url == null)
            return null;

        var segments = new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 3 && segments[0].Equals("orgs", StringComparison.OrdinalIgnoreCase) ? segments[1] : null;
    }

    /// <summary>The organization that answered a by-ID lookup: named and linked from its 403 header when GitHub gave one.</summary>
    public static GitHubSsoOrganization FromLookup(long id, HttpResponseHeaders? headers)
    {
        var url = headers == null ? null : ReadAuthorizationUrl(headers);
        return new GitHubSsoOrganization(id, OrganizationLogin(url), url);
    }

    /// <summary>
    /// One sentence for the Connectors page and the fetch: which organizations need the token authorized. Holds no URL,
    /// so it is safe to store and show as text.
    /// </summary>
    public static string DescribeOrganizations(IReadOnlyList<GitHubSsoOrganization> organizations, int totalCount)
    {
        var names = string.Join(", ", organizations.Select(o => o.DisplayName));
        var more = totalCount > organizations.Count ? $" and {totalCount - organizations.Count} more" : "";
        return names + more;
    }

    private static IEnumerable<string> Values(HttpResponseHeaders headers)
        => headers.TryGetValues(HeaderName, out var values) ? values : [];
}
