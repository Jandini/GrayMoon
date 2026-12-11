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
    /// The warning for a token that works but is not authorized for some organizations' SSO, or null when there is
    /// none (<see cref="GitHubSsoDetector"/>). Holds no URL, so it may be stored.
    /// </summary>
    private async Task<string?> GetSsoWarningAsync(Connector connector, CancellationToken cancellationToken = default)
    {
        var detection = await GitHubSsoDetector.DetectAsync(async (request, token) =>
        {
            using var response = await GetResponseAsync(connector, request, token);
            return new GitHubSsoProbeResponse(response.StatusCode, response.Headers, await response.Content.ReadAsStringAsync(token));
        }, cancellationToken);

        if (detection.ListFailure is { Status: { } status } failure)
            throw GitHubApiErrorHelper.CreateHttpRequestException(status, failure.Body);

        if (detection.TotalCount == 0)
        {
            _ssoRequirements?.ClearConnector(connector.ConnectorId);
            return null;
        }

        return SsoWarning(detection.Organizations, detection.TotalCount);
    }

    /// <summary>Asks again for what GitHub refused for SSO; a request that now succeeds removes its refusal.</summary>
    public async Task RepeatSsoRefusedRequestsAsync(Connector connector, CancellationToken cancellationToken = default)
    {
        EnsureConnectorConfigured(connector);
        foreach (var request in _ssoRequirements?.RequestsToRepeat(connector.ConnectorId) ?? [])
        {
            using var response = await GetResponseAsync(connector, request, cancellationToken);
        }
    }

    /// <summary>The stored text for the Connectors page. The authorize link itself is shown only by the connector dialog's Test.</summary>
    public static string SsoWarning(IReadOnlyList<GitHubSsoOrganization> organizations, int totalCount)
        => $"The token works, but it must be authorized for the single sign-on of {GitHubSsoHeader.DescribeOrganizations(organizations, totalCount)} "
            + "before their repositories can be fetched or cloned. Open Edit and click Test for the Authorize button, "
            + "or use Configure SSO next to the token in GitHub's token settings.";
}
