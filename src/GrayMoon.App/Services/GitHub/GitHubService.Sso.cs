using System.Globalization;
using GrayMoon.App.Models;

namespace GrayMoon.App.Services.GitHub;

/// <summary>Organization SAML SSO: which organizations GitHub leaves out of the token's lists (<see cref="GitHubSsoHeader"/>).</summary>
public sealed partial class GitHubService
{
    /// <summary>
    /// Names the organizations in <paramref name="organizationIds"/> (at most <see cref="GitHubSsoHeader.MaxOrganizationLookups"/>,
    /// one <c>GET organizations/{id}</c> each). For an organization the token is not authorized for, GitHub answers 403
    /// with the authorize page, which also names it. Any other answer leaves the organization known by its ID only.
    /// </summary>
    public async Task<IReadOnlyList<GitHubSsoOrganization>> GetSsoOrganizationsAsync(
        Connector connector, IReadOnlyList<long> organizationIds, CancellationToken cancellationToken = default)
    {
        EnsureConnectorConfigured(connector);
        var organizations = new List<GitHubSsoOrganization>();
        foreach (var id in organizationIds.Take(GitHubSsoHeader.MaxOrganizationLookups))
        {
            using var response = await GetResponseAsync(connector, "organizations/" + id.ToString(CultureInfo.InvariantCulture), cancellationToken);
            organizations.Add(GitHubSsoHeader.FromLookup(id, response.Headers));
        }

        return organizations;
    }

    /// <summary>
    /// The warning for a token that works but is left out of organizations for SSO, or null when GitHub marks no
    /// organization. Reads the first page of the list the repository fetch reads. Holds no URL, so it may be stored.
    /// </summary>
    private async Task<string?> GetSsoWarningAsync(Connector connector, CancellationToken cancellationToken = default)
    {
        using var response = await GetResponseAsync(connector, "user/repos?visibility=all&per_page=1", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync(cancellationToken);
            ThrowGitHubApiFailure(response, errorContent);
        }

        var ids = GitHubSsoHeader.ReadPartialResultOrganizationIds(response.Headers);
        if (ids.Count == 0)
            return null;

        var organizations = await GetSsoOrganizationsAsync(connector, ids, cancellationToken);
        return SsoWarning(organizations, ids.Count);
    }

    /// <summary>The stored text for the Connectors page. The authorize link itself is shown only by the connector dialog's Test.</summary>
    public static string SsoWarning(IReadOnlyList<GitHubSsoOrganization> organizations, int totalCount)
        => $"The token works, but it must be authorized for the single sign-on of {GitHubSsoHeader.DescribeOrganizations(organizations, totalCount)} "
            + "before their repositories can be fetched or cloned. Open Edit and click Test for the Authorize SSO link, "
            + "or use Configure SSO next to the token in GitHub's token settings.";
}
