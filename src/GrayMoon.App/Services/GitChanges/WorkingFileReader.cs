using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>What the last scan knows of one path.</summary>
/// <param name="HeadSha">The last commit, empty before the first one.</param>
/// <param name="IsKnown">False when the last scan failed or there was none: a path without a change can have one then.</param>
/// <param name="Change">Null when it has no uncommitted change.</param>
public sealed record WorkingFileState(string HeadSha, bool IsKnown, WorkingFileChange? Change);

/// <param name="Path">The new path of a file that was renamed.</param>
/// <param name="IsStaged">It has a staged side.</param>
/// <param name="IsChanged">It has changes that are not staged.</param>
/// <param name="Stamp">Of the file in the folder. Null when it is not known.</param>
public sealed record WorkingFileChange(string Path, string? OriginalPath, bool IsStaged, bool IsChanged, bool IsConflicted, GitFileStamp? Stamp);

/// <summary>
/// Reads one uncommitted file for the viewer. Which sides it has is the answer of the last scan, as in the list, also when the list is too long
/// to be given; the texts are read by the Worker. It changes nothing.
/// </summary>
public sealed class WorkingFileReader(
    IDbContextFactory<AppDbContext> dbContextFactory,
    IGitChangesWorkerClient changes,
    IWorkspaceBranchActivityOperations activity,
    IUncommittedChangesReadService uncommitted,
    IWorkspaceContextPathResolver pathResolver,
    IWorkerBridge workerBridge,
    MarkdownProseDiffService documents,
    MarkdownImageEmbedder images,
    ILogger<WorkingFileReader> logger)
{
    private readonly MarkdownBeforeLinks _beforeLinks = new();

    /// <param name="href">Of a document of <see cref="RenderAsync"/> that shows both sides of a renamed file.</param>
    public bool IsBeforeLink(string href) => _beforeLinks.IsBefore(href);

    /// <summary>Null when the context has no such repository.</summary>
    /// <param name="path">Also the path from before a rename that is staged.</param>
    public async Task<WorkingFileState?> FindAsync(int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string path, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // One statement, so that the commit and the file are of the same scan.
        var rows = await (
            from link in FeatureMembership.WithHistory(db, contextId)
            where link.RepositoryId == repositoryId && db.WorkspaceFeatureContexts.Any(c => c.WorkspaceFeatureContextId == contextId.Value && c.WorkspaceId == workspaceId)
            join status in db.WorkspaceGitContextRepositoryStatuses.AsNoTracking().Where(s => s.WorkspaceFeatureContextId == contextId.Value)
                on link.WorkspaceRepositoryId equals status.WorkspaceRepositoryId into scans
            from scan in scans.DefaultIfEmpty()
            join entry in db.WorkspaceGitContextChangeEntries.AsNoTracking().Where(e => e.WorkspaceFeatureContextId == contextId.Value
                    && (e.Path == path || (e.OriginalPath == path && (e.IndexChange == GitChangeKind.Renamed || e.WorktreeChange == GitChangeKind.Renamed))))
                on link.WorkspaceRepositoryId equals entry.WorkspaceRepositoryId into entries
            from file in entries.DefaultIfEmpty()
            select new { Scan = scan == null ? null : new { scan.HeadCommit, scan.LastErrorCode }, File = file })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
            return null;

        // Two rows when the file was deleted in the index and is still in the folder. A file can be there under this path again, next to the one that was renamed from it.
        var found = rows.Select(r => r.File).OfType<WorkspaceGitContextChangeEntry>().ToLookup(f => f.Path == path);
        var files = (found.Contains(true) ? found[true] : found[false]).ToList();
        return new(
            rows[0].Scan?.HeadCommit ?? string.Empty,
            rows[0].Scan is { LastErrorCode: null },
            files.Count == 0 ? null : new(
                files[0].Path, files.Select(f => f.OriginalPath).FirstOrDefault(p => p is not null),
                files.Any(f => f.IndexChange != GitChangeKind.None), files.Any(f => f.WorktreeChange != GitChangeKind.None), files.Any(f => f.IsConflicted),
                files.Select(f => f is { FileWriteTicks: { } ticks, FileLength: { } length } ? new GitFileStamp(ticks, length) : null).FirstOrDefault(s => s is not null)));
    }

    /// <summary>Why <see cref="FindAsync"/> found nothing, with what to do about it where there is something.</summary>
    public async Task<string> GetReasonMissingAsync(WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        // A context that was removed has no name to say.
        var refusal = await db.WorkspaceFeatureContexts.AnyAsync(c => c.WorkspaceFeatureContextId == contextId.Value, cancellationToken)
            ? await FeatureMembership.RefusalAsync(db, contextId, repositoryId, cancellationToken)
            : null;
        return refusal?.Message ?? "This context has no such repository.";
    }

    /// <summary>One side of an uncommitted change: the last commit and the index, or the index and the folder.</summary>
    public async Task<HistoricalAnswer<GitRevisionFileDiff>> GetSideAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, WorkingFileChange change, bool isStaged, CancellationToken cancellationToken)
    {
        if (await FindRepositoryAsync(workspaceId, contextId, repositoryId, cancellationToken) is not { } repository)
            return new(HistoricalOutcome.NotFound, Error: "This context has no such repository.");
        if (workerBridge.GetUnavailableReason() is { } reason)
            return new(HistoricalOutcome.WorkerUnavailable, Error: reason);

        try
        {
            var workspace = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            // The content of files, not the log of a command: it never goes to the terminal of a job.
            using var quiet = TerminalSinkContext.Suppress();
            var result = await changes.GetDiffAsync(
                workspace.WorkspaceRoot, workspace.WorkspaceFolderName, repository.Name, workspace.WorkspaceRepositoryName, change.Path,
                isStaged ? GitDiffComparison.Staged : GitDiffComparison.Unstaged, cancellationToken, isStaged ? change.OriginalPath : null);
            if (result is { Success: true, Diff: { State: not GitDiffContentState.Error } diff })
                return new(HistoricalOutcome.Ok, new GitRevisionFileDiff { Document = diff, Note = diff.Note });
            var error = result.Diff?.ErrorMessage ?? result.ErrorMessage;
            return new(MessageText.IsWorkerUnavailable(error) ? HistoricalOutcome.WorkerUnavailable : HistoricalOutcome.Failed, Error: error ?? "The Worker could not read the file.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested && workerBridge.GetUnavailableReason() is not null)
        {
            logger.LogDebug(ex, "The Worker left while an uncommitted file was read. ContextId={ContextId}, RepositoryId={RepositoryId}", contextId.Value, repositoryId);
            return new(HistoricalOutcome.WorkerUnavailable, Error: workerBridge.GetUnavailableReason());
        }
    }

    /// <summary>The last commit compared with the folder. It looks past the index, so it can answer for every file, with or without a change.</summary>
    public Task<HistoricalAnswer<GitRevisionFileDiff>> GetFolderAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string path, string? originalPath, CancellationToken cancellationToken) =>
        activity.GetPendingDiffAsync(workspaceId, contextId, repositoryId, path, originalPath, cancellationToken);

    /// <summary>The newest commit that took the changes of the file, when one did since <paramref name="readAt"/>.</summary>
    /// <param name="readAt">The last commit when the file was read, empty before the first one.</param>
    public async Task<UncommittedEndAnswer> FindEndAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string path, string readAt, string headSha, CancellationToken cancellationToken) =>
        (await uncommitted.OpenAsync(workspaceId, contextId, repositoryId, cancellationToken)).Value is { } moment
            ? await uncommitted.FindEndAsync(moment, path, CommitOrNone(readAt), CommitOrNone(headSha), cancellationToken)
            : new(null);

    private static string? CommitOrNone(string sha) => sha.Length == 0 ? null : sha;

    /// <summary>The preview. Its images are those of the folder, and those of the web with the token of the repository.</summary>
    /// <param name="path">Of the document that the images are named in.</param>
    /// <param name="originalPath">Of the side before, when it had another path: where both sides are shown its links are marked, and its images are read from there.</param>
    public async Task<MarkdownProseDiffResult> RenderAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string path, GitDiffDocument diff, MarkdownProsePreviewMode mode, string? originalPath, CancellationToken cancellationToken)
    {
        // The text can be large, and the circuit goes on meanwhile.
        var result = await Task.Run(() => Render(), cancellationToken);
        if (!result.Success || string.IsNullOrEmpty(result.Html))
            return result;
        if (await FindRepositoryAsync(workspaceId, contextId, repositoryId, cancellationToken) is not { } repository)
            return new() { Success = false, ErrorMessage = "This context has no such repository." };

        var workspace = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        using var quiet = TerminalSinkContext.Suppress();
        return new()
        {
            Success = true,
            Html = await images.EmbedAsync(
                result.Html, workspace.WorkspaceRoot, workspace.WorkspaceFolderName, repository.Name, workspace.WorkspaceRepositoryName, path, TokenOf(repository.Connector), cancellationToken),
        };

        MarkdownProseDiffResult Render()
        {
            var html = documents.Render(diff.OriginalContent, diff.ModifiedContent, mode);
            return originalPath is null || originalPath == path || mode != MarkdownProsePreviewMode.Changes || string.IsNullOrEmpty(html.Html)
                ? html
                : new() { Success = true, Html = MarkdownProseDiffService.CreateSanitizer().Sanitize(MarkdownBeforeLinks.PlaceImages(_beforeLinks.Mark(html.Html), originalPath, path)) };
        }
    }

    private string? TokenOf(Connector? connector)
    {
        try
        {
            return connector is { ConnectorType: ConnectorType.GitHub } ? ConnectorHelpers.UnprotectToken(connector.UserToken) : null;
        }
        catch (Exception ex)
        {
            // The document is shown all the same, without the images that need it.
            logger.LogWarning(ex, "The GitHub token for the images of a document could not be read");
            return null;
        }
    }

    /// <summary>The membership is asked at every read: a repository that left the context meanwhile is not read any more.</summary>
    private async Task<(string Name, Connector? Connector)?> FindRepositoryAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var found = await FeatureMembership.WithHistory(db, contextId)
            .Where(l => l.RepositoryId == repositoryId && db.WorkspaceFeatureContexts.Any(c => c.WorkspaceFeatureContextId == contextId.Value && c.WorkspaceId == workspaceId))
            .Select(l => new { Name = l.Repository!.RepositoryName, l.Repository.Connector })
            .FirstOrDefaultAsync(cancellationToken);
        return found is null ? null : (found.Name, found.Connector);
    }
}
