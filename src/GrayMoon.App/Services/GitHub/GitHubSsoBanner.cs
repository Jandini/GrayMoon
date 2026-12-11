using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitHub;

/// <summary>One red banner: a connector whose token must be authorized, with the authorize page when GitHub gave one.</summary>
public sealed record GitHubSsoBanner(
    int ConnectorId,
    string ConnectorName,
    IReadOnlyList<string> Organizations,
    string? AuthorizationUrl,
    string? OAuthApplication)
{
    public string Title => BuildTitle(ConnectorName);

    public string Detail
    {
        get
        {
            var names = Organizations.Count == 0 ? null : string.Join(", ", Organizations);
            return AuthorizationUrl == null || OAuthApplication != null
                ? GitHubSsoAuthorization.BuildSsoExplanation(OAuthApplication, names)
                : $"GitHub SSO authorization is required for {names ?? "an organization"}. Click Authorize, then retry.";
        }
    }

    public static string BuildTitle(string connectorName) => $"Connector \"{connectorName}\" uses a token that needs to be authorized.";

    /// <summary>
    /// One banner per connector and authorize page: organizations of one enterprise share the page and are listed
    /// together. A refusal without a link joins the connector's banner when there is exactly one.
    /// </summary>
    public static IReadOnlyList<GitHubSsoBanner> Build(IEnumerable<GitHubSsoRequirement> requirements)
    {
        var banners = new List<GitHubSsoBanner>();
        foreach (var connector in requirements.GroupBy(r => r.ConnectorId).OrderBy(g => g.First().ConnectorName, StringComparer.OrdinalIgnoreCase))
        {
            var pages = connector.GroupBy(r => Page(r.AuthorizationUrl)).Select(g => g.ToList()).ToList();
            var unlinked = pages.FirstOrDefault(p => p[0].AuthorizationUrl == null);
            if (unlinked != null && pages.Count == 2)
            {
                pages.Remove(unlinked);
                pages[0].AddRange(unlinked);
            }

            banners.AddRange(pages.Select(page => new GitHubSsoBanner(
                connector.Key,
                page[0].ConnectorName,
                page.Select(r => r.Organization).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(o => o, StringComparer.OrdinalIgnoreCase).ToList(),
                page.Select(r => r.AuthorizationUrl).FirstOrDefault(u => u != null),
                page.Select(r => r.OAuthApplication).FirstOrDefault(a => a != null))));
        }

        return banners;
    }

    /// <summary>The authorize page without its one-time query, which differs on every refusal.</summary>
    private static string? Page(string? authorizationUrl)
        => authorizationUrl?.Split('?', 2)[0].ToUpperInvariant();
}
