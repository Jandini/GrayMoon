using Microsoft.JSInterop;

namespace GrayMoon.App.Components.BranchActivity;

/// <summary>
/// The mounted map: what <c>activity-host.js</c> returned. A call after the browser or the map is gone does nothing. A call that fails in the
/// script is a mistake there: it is logged, and the page goes on.
/// </summary>
public sealed class BranchActivityScript(IJSObjectReference map, ILogger logger) : IAsyncDisposable
{
    private bool _isDisposed;

    /// <summary>Runs a command of the map, by its name in <c>activity-host.js</c>.</summary>
    public async Task RunAsync(string command, params object?[] arguments)
    {
        if (_isDisposed)
            return;
        try
        {
            await map.InvokeVoidAsync(command, arguments);
        }
        catch (Exception ex) when (IsGone(ex))
        {
            logger.LogDebug(ex, "Branch Activity: the browser is gone, {Command} was not run", command);
        }
        catch (JSException ex)
        {
            logger.LogError(ex, "Branch Activity: {Command} failed in the browser", command);
        }
    }

    /// <summary>An answer of the map, or <paramref name="fallback"/> when there is none.</summary>
    private async Task<T> AskAsync<T>(T fallback, string question, params object?[] arguments)
    {
        if (_isDisposed)
            return fallback;
        try
        {
            // Null after the map ended in the browser.
            return await map.InvokeAsync<T?>(question, arguments) ?? fallback;
        }
        catch (Exception ex) when (IsGone(ex))
        {
            logger.LogDebug(ex, "Branch Activity: the browser is gone, {Question} was not answered", question);
        }
        catch (JSException ex)
        {
            logger.LogError(ex, "Branch Activity: {Question} failed in the browser", question);
        }

        return fallback;
    }

    public Task<BranchActivityPart<BranchActivityOutlineRow>> OutlineAsync(int offset, int count) =>
        AskAsync(BranchActivityPart<BranchActivityOutlineRow>.Empty, "outline", offset, count);

    /// <summary>All commits of the main lines, the newest first.</summary>
    public Task<BranchActivityPart<BranchActivityCommit>> CommitsAsync(int offset, int count) =>
        AskAsync(BranchActivityPart<BranchActivityCommit>.Empty, "commits", offset, count);

    /// <summary>The commits up to the shown moment that changed a path or something in it, the newest first.</summary>
    public Task<BranchActivityPart<BranchActivityCommit>> HistoryAsync(int repositoryId, string path, int offset, int count) =>
        AskAsync(BranchActivityPart<BranchActivityCommit>.Empty, "history", repositoryId, path, offset, count);

    public Task<BranchActivityPart<BranchActivityFile>> FilesAsync(int repositoryId, string sha, int offset, int count) =>
        AskAsync(BranchActivityPart<BranchActivityFile>.Empty, "files", repositoryId, sha, offset, count);

    /// <summary>The files that are not committed, by path: of a repository or of all with 0, and only those below <paramref name="folder"/> when it is not empty.</summary>
    public Task<BranchActivityPart<BranchActivityUncommittedFile>> UncommittedAsync(int repositoryId, string folder, int offset, int count) =>
        AskAsync(BranchActivityPart<BranchActivityUncommittedFile>.Empty, "uncommitted", repositoryId, offset, count, folder);

    public Task<BranchActivitySideCommits> SideCommitsAsync(int repositoryId, string sha, bool more) =>
        AskAsync(new BranchActivitySideCommits(null, false, []), "sideCommits", repositoryId, sha, more);

    /// <summary>Selects a file by its path below the folder of the context. False when the map does not have it.</summary>
    public Task<bool> SelectFileAsync(string path) => AskAsync(false, "selectFile", path);

    /// <summary>Selects a file by its repository and path. The camera goes on following when it does. False when it has no place on the map: then nothing is selected there.</summary>
    public Task<bool> VisitAsync(int repositoryId, string path) => AskAsync(false, "visit", repositoryId, path);

    public async ValueTask DisposeAsync()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        try
        {
            await map.InvokeVoidAsync("dispose");
            await map.DisposeAsync();
        }
        catch (Exception ex) when (IsGone(ex) || ex is JSException)
        {
            logger.LogDebug(ex, "Branch Activity: the browser could not end the map");
        }
    }

    /// <summary>The browser went away, or the page did while it was asked.</summary>
    internal static bool IsGone(Exception ex) => ex is JSDisconnectedException or OperationCanceledException or ObjectDisposedException or InvalidOperationException;
}
