namespace GrayMoon.App.Services.Jobs;

/// <summary>Which job the page overlay of a URL shows (<c>BackgroundJobOverlay</c>).</summary>
public static class BackgroundJobOverlayLookup
{
    /// <summary>
    /// A per-context page job (Git Changes) is keyed with the URL's <c>?context=</c>; every other page job by the
    /// path. The bare path also names the special Workspace's job of the same page, so a tab whose URL carries
    /// <c>?context=</c> falls back to it only when it locks the whole Workspace: another context's job is not this
    /// tab's to show or abort.
    /// </summary>
    public static BackgroundJobHandle? FindOverlayJob(this IBackgroundJobService jobs, Uri uri)
    {
        var pathKey = uri.AbsolutePath.ToLowerInvariant();
        var contextKey = WorkspaceJobKeys.ContextPageKey(uri);
        var job = jobs.GetJob(contextKey);
        if (job is { State: BackgroundJobState.Running } || contextKey == WorkspaceJobKeys.NormalizeOverlayKey(pathKey))
            return job;

        var pathJob = jobs.GetJob(pathKey);
        return pathJob is { IsStructural: true } ? pathJob : job;
    }

    /// <summary>
    /// The job that the page of this URL shows itself (<see cref="BackgroundJobHandle.IsShownInPlace"/>): the one that runs,
    /// else the last one started under the page's own key while it is a failure that the person has not closed.
    /// </summary>
    public static BackgroundJobHandle? FindJobShownInPlace(this IBackgroundJobService jobs, Uri uri)
    {
        if (jobs.FindOverlayJob(uri) is { State: BackgroundJobState.Running } running)
            return running.IsShownInPlace ? running : null;

        return jobs.GetJob(WorkspaceJobKeys.ContextPageKey(uri)) is { HasFailed: true, IsShownInPlace: true, IsFailureClosed: false } failed
            ? failed
            : null;
    }
}
