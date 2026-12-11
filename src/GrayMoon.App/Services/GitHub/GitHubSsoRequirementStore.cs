namespace GrayMoon.App.Services.GitHub;

/// <summary>A connector whose token must be authorized for an organization's single sign-on.</summary>
public sealed record GitHubSsoRequirement(
    int ConnectorId,
    string ConnectorName,
    string? Organization,
    string? AuthorizationUrl,
    string? OAuthApplication = null);

/// <summary>
/// The SSO refusals GitHub has answered with since the App started, so pages can say which connector needs its token
/// authorized, whichever operation ran into it. In memory only: the authorize URL is a credential and is never stored.
/// A refusal is dropped when a request it refused succeeds.
/// </summary>
public sealed class GitHubSsoRequirementStore
{
    private sealed record Entry(GitHubSsoRequirement Requirement, HashSet<string> RefusedRequests);

    private readonly Lock _lock = new();
    private readonly Dictionary<(int ConnectorId, string Organization), Entry> _entries = new();

    /// <summary>Raised on the thread that made the change.</summary>
    public event Action? Changed;

    public void Report(int connectorId, string connectorName, GitHubSsoRefusal refusal, string requestUri)
    {
        var organization = refusal.Organization ?? GitHubSsoRefusal.OwnerOfRequest(requestUri);
        var key = (connectorId, (organization ?? "").ToUpperInvariant());
        bool changed;
        lock (_lock)
        {
            _entries.TryGetValue(key, out var existing);
            var url = refusal.AuthorizationUrl ?? existing?.Requirement.AuthorizationUrl;
            var requirement = new GitHubSsoRequirement(connectorId, connectorName, organization, url);
            var requests = existing?.RefusedRequests ?? new HashSet<string>(StringComparer.Ordinal);
            requests.Add(requestUri);
            _entries[key] = new Entry(requirement, requests);
            // A new URL on every refusal is not news; a first refusal and a first link are.
            changed = existing == null || (existing.Requirement.AuthorizationUrl == null && url != null);
        }

        if (changed)
            Changed?.Invoke();
    }

    public void Succeeded(int connectorId, string requestUri)
        => Remove(entry => entry.Requirement.ConnectorId == connectorId && entry.RefusedRequests.Contains(requestUri));

    public void ClearConnector(int connectorId)
        => Remove(entry => entry.Requirement.ConnectorId == connectorId);

    public IReadOnlyList<GitHubSsoRequirement> GetAll()
    {
        lock (_lock)
            return _entries.Values.Select(e => e.Requirement).OrderBy(r => r.ConnectorName).ThenBy(r => r.Organization).ToList();
    }

    /// <summary>One refused request of each of the connector's refusals, to ask again after the user authorized.</summary>
    public IReadOnlyList<string> RequestsToRepeat(int connectorId)
    {
        lock (_lock)
            return _entries.Values.Where(e => e.Requirement.ConnectorId == connectorId).Select(e => e.RefusedRequests.First()).ToList();
    }

    private void Remove(Func<Entry, bool> matches)
    {
        bool removed;
        lock (_lock)
        {
            var keys = _entries.Where(e => matches(e.Value)).Select(e => e.Key).ToList();
            foreach (var key in keys)
                _entries.Remove(key);
            removed = keys.Count > 0;
        }

        if (removed)
            Changed?.Invoke();
    }
}
