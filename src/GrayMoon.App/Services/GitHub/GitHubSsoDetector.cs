using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GrayMoon.App.Services.GitHub;

/// <summary>One answer to a request of the detector. <see cref="Status"/> is null when GitHub did not answer.</summary>
public sealed record GitHubSsoProbeResponse(HttpStatusCode? Status, HttpResponseHeaders? Headers, string? Body);

/// <summary>
/// What the token test found. <see cref="ListFailure"/> is set when the repository list itself could not be read.
/// <see cref="TotalCount"/> can exceed the named organizations when GitHub left out more than are looked up.
/// </summary>
public sealed record GitHubSsoDetection(IReadOnlyList<GitHubSsoOrganization> Organizations, int TotalCount, GitHubSsoProbeResponse? ListFailure = null);

/// <summary>
/// Finds the organizations a token that signs in is still not authorized for, so the connector test says it before a
/// clone fails. Two signals: the <c>X-GitHub-SSO: partial-results</c> header of the lists, and, because GitHub can list
/// an organization's repositories and still refuse them (SAML enforced by an enterprise), one small request to each
/// organization the token sees. That request is the kind clone and branch listing make.
/// </summary>
public static class GitHubSsoDetector
{
    /// <summary>At most this many organizations are asked, one request each.</summary>
    public const int MaxOrganizationProbes = 20;

    public const string RepositoryListRequest = "user/repos?visibility=all&per_page=100";
    public const string OrganizationListRequest = "user/orgs?per_page=100";

    public static async Task<GitHubSsoDetection> DetectAsync(
        Func<string, CancellationToken, Task<GitHubSsoProbeResponse>> get, CancellationToken cancellationToken = default)
    {
        var repositories = await get(RepositoryListRequest, cancellationToken);
        if (repositories.Status != HttpStatusCode.OK)
            return new GitHubSsoDetection([], 0, repositories);

        // A token without read:org may not list organizations; the repository list still names them.
        var organizationList = await get(OrganizationListRequest, cancellationToken);

        var omitted = PartialResultIds(repositories).Concat(PartialResultIds(organizationList)).Distinct().ToList();
        var found = new List<GitHubSsoOrganization>();
        foreach (var id in omitted.Take(GitHubSsoHeader.MaxOrganizationLookups))
        {
            var lookup = await get("organizations/" + id.ToString(CultureInfo.InvariantCulture), cancellationToken);
            found.Add(GitHubSsoHeader.FromLookup(id, lookup.Headers));
        }

        // A private repository is asked for where one is listed: a public one answers without any authorization.
        var probes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (owner, name) in PrivateOrganizationRepositories(repositories.Body))
            probes.TryAdd(owner, $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(name)}/branches?per_page=1");
        if (organizationList.Status == HttpStatusCode.OK)
        {
            foreach (var login in OrganizationLogins(organizationList.Body))
                probes.TryAdd(login, $"orgs/{Uri.EscapeDataString(login)}/repos?per_page=1");
        }

        var named = found.Select(o => o.Login).Where(l => l != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var refused = 0;
        foreach (var (login, request) in probes.Where(p => !named.Contains(p.Key)).Take(MaxOrganizationProbes))
        {
            var answer = await get(request, cancellationToken);
            if (answer.Status is not { } status || GitHubSsoRefusal.Read(status, answer.Headers, answer.Body) is not { } refusal)
                continue;

            found.Add(new GitHubSsoOrganization(0, login, refusal.AuthorizationUrl));
            refused++;
        }

        return new GitHubSsoDetection(found, omitted.Count + refused);
    }

    private static IReadOnlyList<long> PartialResultIds(GitHubSsoProbeResponse response)
        => response.Headers == null ? [] : GitHubSsoHeader.ReadPartialResultOrganizationIds(response.Headers);

    private static IEnumerable<(string Owner, string Name)> PrivateOrganizationRepositories(string? body)
    {
        foreach (var repository in ArrayItems(body))
        {
            if (!repository.TryGetProperty("private", out var isPrivate) || isPrivate.ValueKind != JsonValueKind.True)
                continue;
            if (!repository.TryGetProperty("owner", out var owner) || owner.ValueKind != JsonValueKind.Object)
                continue;
            if (Text(owner, "type") != "Organization" || Text(owner, "login") is not { } login || Text(repository, "name") is not { } name)
                continue;

            yield return (login, name);
        }
    }

    private static IEnumerable<string> OrganizationLogins(string? body)
        => ArrayItems(body).Select(o => Text(o, "login")).OfType<string>();

    private static IReadOnlyList<JsonElement> ArrayItems(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return [];
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind != JsonValueKind.Array
                ? []
                : document.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone()).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Text(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
