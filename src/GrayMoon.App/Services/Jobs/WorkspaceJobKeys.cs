namespace GrayMoon.App.Services.Jobs;

/// <summary>
/// Parses circuit job keys that belong to a workspace so the process-wide runner
/// can lock one mutation per workspace and attach overlays to the originating page path.
/// </summary>
public static class WorkspaceJobKeys
{
    public static bool IsScanKey(string jobKey)
        => jobKey.Contains(":scan", StringComparison.OrdinalIgnoreCase);

    public static bool TryGetWorkspaceId(string jobKey, out int workspaceId)
    {
        workspaceId = 0;
        if (string.IsNullOrWhiteSpace(jobKey) || IsScanKey(jobKey))
            return false;

        // A per-context page key carries the URL's ?context= (ContextPageKey); on the Repositories page it follows
        // the Workspace id directly (/workspaces/4?context=11), so the path is read without it.
        var path = jobKey.Split('?', 2)[0];
        var parts = path.Trim().Trim('/').ToLowerInvariant().Split('/');
        if (parts.Length < 2 || parts[0] != "workspaces")
            return false;

        return int.TryParse(parts[1], out workspaceId) && workspaceId > 0;
    }

    /// <summary>
    /// Parses <c>/workspaces/{id}/ctx/{contextId}...</c> overlay keys.
    /// </summary>
    public static bool TryGetContextId(string jobKey, out int workspaceId, out int contextId)
    {
        workspaceId = 0;
        contextId = 0;
        if (string.IsNullOrWhiteSpace(jobKey) || IsScanKey(jobKey))
            return false;

        var parts = jobKey.Trim().Trim('/').ToLowerInvariant().Split('/');
        if (parts.Length < 4 || parts[0] != "workspaces" || parts[2] != "ctx")
            return false;

        return int.TryParse(parts[1], out workspaceId)
               && workspaceId > 0
               && int.TryParse(parts[3], out contextId)
               && contextId > 0;
    }

    public static bool IsMutationKey(string jobKey, out int workspaceId)
        => TryGetWorkspaceId(jobKey, out workspaceId);

    public static string NormalizeOverlayKey(string jobKey)
        => jobKey.Trim().ToLowerInvariant().TrimEnd('/');

    public static string RepositoriesOverlayKey(int workspaceId)
        => NormalizeOverlayKey($"/workspaces/{workspaceId}");

    /// <summary>
    /// The key of a per-context job on the Repositories page: what <see cref="ContextPageKey"/> builds from the page's
    /// URL once it names the context (<c>/workspaces/{id}?context={contextId}</c> for a Feature, the bare path for the
    /// special Workspace). Built from the selection rather than the URL, because the selector changes the context a
    /// moment before the URL follows.
    /// </summary>
    public static string RepositoriesContextKey(int workspaceId, int contextId, bool isFeatureContext)
        => isFeatureContext
            ? RepositoriesOverlayKey(workspaceId) + "?context=" + contextId
            : RepositoriesOverlayKey(workspaceId);

    /// <summary>
    /// True when an operation's overlay key is the Repositories page of the Workspace, in any context: the bare path
    /// (structural work and the special Workspace) or the path plus <c>?context=</c> (a Feature's per-context work).
    /// </summary>
    public static bool IsRepositoriesOverlay(string overlayKey, int workspaceId)
        => string.Equals(
            NormalizeOverlayKey(overlayKey.Split('?', 2)[0]),
            RepositoriesOverlayKey(workspaceId),
            StringComparison.Ordinal);

    /// <summary>
    /// Lock for the "new repositories are locked as read only" switch. Not a page path, so the
    /// page loading overlay does not flash for a save that only writes that flag.
    /// </summary>
    public static string ReferenceDefaultOverlayKey(int workspaceId)
        => NormalizeOverlayKey($"/workspaces/{workspaceId}/reference-default");

    public static string ContextOverlayKey(int workspaceId, int contextId)
        => NormalizeOverlayKey($"/workspaces/{workspaceId}/ctx/{contextId}");

    public static string GitChangesPageKey(int workspaceId)
        => NormalizeOverlayKey($"/workspaces/{workspaceId}/changes");

    public static string ContextGitChangesPageKey(int workspaceId, int contextId)
        => NormalizeOverlayKey($"/workspaces/{workspaceId}/ctx/{contextId}/changes");

    /// <summary>
    /// Non-overlay status-scan key shared by Repositories and Changes so an on-open warm-up
    /// and a later Changes Refresh coalesce instead of running two scans.
    /// </summary>
    public static string GitChangesScanKey(int workspaceId)
        => GitChangesPageKey(workspaceId) + ":scan";

    public static string ContextGitChangesScanKey(int workspaceId, int contextId)
        => ContextGitChangesPageKey(workspaceId, contextId) + ":scan";

    /// <summary>
    /// The job key of a page that runs per-context work: the URL path, plus <c>?context={id}</c> when the URL names a
    /// Feature context. Work of two contexts on the same page then has two keys, so a tab never shows, and never
    /// aborts, the job of a context it is not looking at. The special Workspace's URL has no <c>?context=</c>.
    /// </summary>
    public static string ContextPageKey(Uri pageUri)
    {
        var path = NormalizeOverlayKey(pageUri.AbsolutePath);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(pageUri.Query);
        return query.TryGetValue("context", out var values)
               && int.TryParse(values.ToString(), out var contextId)
               && contextId > 0
            ? path + "?context=" + contextId
            : path;
    }

    public static bool OverlayMatches(string overlayKey, WorkspaceOperation operation)
        => TryGetWorkspaceId(overlayKey, out var workspaceId)
           && workspaceId == operation.WorkspaceId
           && string.Equals(
               NormalizeOverlayKey(overlayKey),
               NormalizeOverlayKey(operation.OverlayKey),
               StringComparison.Ordinal);
}
