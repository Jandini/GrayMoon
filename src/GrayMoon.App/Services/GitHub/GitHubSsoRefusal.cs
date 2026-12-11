using System.Net;
using System.Net.Http.Headers;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitHub;

/// <summary>
/// A request GitHub refused because the token is not authorized for an organization's SAML single sign-on.
/// <see cref="AuthorizationUrl"/> is the validated authorize page; it holds a one-hour credential, so it is shown as a
/// link only and never logged or stored. Either value can be null when GitHub did not give it.
/// </summary>
public sealed record GitHubSsoRefusal(string? Organization, string? AuthorizationUrl)
{
    /// <summary>
    /// Reads a response as an SSO refusal: a 403 with <c>X-GitHub-SSO: required</c>, or whose message names SAML
    /// enforcement. Null for every other response.
    /// </summary>
    public static GitHubSsoRefusal? Read(HttpStatusCode status, HttpResponseHeaders? headers, string? body)
    {
        if (status != HttpStatusCode.Forbidden)
            return null;

        var message = GitHubApiErrorHelper.TryParseGitHubApiUserMessage(body) ?? body;
        var requiredByHeader = headers != null && GitHubSsoHeader.IsRequired(headers);
        var requiredByMessage = GitHubSsoAuthorization.IsSsoRequired(message)
            || message?.Contains("organization SAML enforcement", StringComparison.OrdinalIgnoreCase) == true;
        if (!requiredByHeader && !requiredByMessage)
            return null;

        var url = (headers == null ? null : GitHubSsoHeader.ReadAuthorizationUrl(headers))
            ?? GitHubSsoAuthorization.TryExtractAuthorizationUrl(message, null);
        var organization = GitHubSsoAuthorization.Describe(0, message, null).Organization
            ?? GitHubSsoHeader.OrganizationLogin(url);
        return new GitHubSsoRefusal(organization, url);
    }

    /// <summary>The owner a REST path asks about (<c>repos/{owner}/...</c>, <c>orgs/{owner}/...</c>), or null.</summary>
    public static string? OwnerOfRequest(string requestUri)
    {
        var segments = requestUri.Split('?', 2)[0].Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 && segments[0] is "repos" or "orgs" ? Uri.UnescapeDataString(segments[1]) : null;
    }
}
