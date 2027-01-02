using GrayMoon.App.Models.Api;
using GrayMoon.App.Services.BranchActivity;
using GrayMoon.App.Services.BranchHistory;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.Application;

public sealed class WorkspaceBranchActivityOperations(
    IBranchHistoryCache cache,
    BranchActivityProjectionStore store,
    IGitChangesWorkerClient changes,
    IWorkerBridge workerBridge,
    IWorkspaceContextPathResolver pathResolver,
    ILogger<WorkspaceBranchActivityOperations> logger) : IWorkspaceBranchActivityOperations
{
    public Task EnsureWatchedAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? firstRepositoryIds = null, CancellationToken cancellationToken = default) =>
        cache.EnsureWatchedAsync(contextId, firstRepositoryIds, cancellationToken);

    public Task RequestRefreshAsync(
        WorkspaceFeatureContextId contextId, IReadOnlyCollection<int>? repositoryIds = null, CancellationToken cancellationToken = default) =>
        cache.RequestRefreshAsync(contextId, repositoryIds, cancellationToken);

    public Task<HistoricalAnswer<GitRevisionFileDiff>> GetPendingDiffAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string path, string? originalPath, CancellationToken cancellationToken = default) =>
        ReadAsync<GitRevisionFileDiff>(workspaceId, contextId, repositoryId, async (w, repository) =>
        {
            var result = await changes.GetDiffAsync(
                w.WorkspaceRoot, w.WorkspaceFolderName, repository, w.WorkspaceRepositoryName, path, GitDiffComparison.WorkingTree, cancellationToken, originalPath);
            // A document that is only the reason why there is none is no document: it must not take the place of one that was read.
            return result is { Success: true, Diff: { State: not GitDiffContentState.Error } diff }
                ? (new GitRevisionFileDiff { Document = diff, Note = diff.Note }, null, null)
                : (null, result.Diff?.ErrorMessage ?? result.ErrorMessage, result.Diff?.ErrorCode);
        }, cancellationToken);

    public Task<HistoricalAnswer<HistoricalFileContent>> GetPendingFileAsync(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, string path, CancellationToken cancellationToken = default) =>
        ReadAsync<HistoricalFileContent>(workspaceId, contextId, repositoryId, async (w, repository) =>
        {
            var response = await workerBridge.SendCommandAsync(
                "GetFileContents",
                new
                {
                    workspaceRoot = w.WorkspaceRoot, workspaceName = w.WorkspaceFolderName, workspaceRepositoryName = w.WorkspaceRepositoryName,
                    repositoryName = repository, filePath = path, asBase64 = true,
                },
                cancellationToken);
            var result = response.Success ? WorkerResponseJson.DeserializeWorkerResponse<WorkerGetFileContentsResponse>(response.Data) : null;
            return (result is { ErrorMessage: null, ContentBase64: { } content } ? new HistoricalFileContent(Convert.FromBase64String(content), result.ContentType) : null,
                result?.ErrorMessage ?? response.Error, null);
        }, cancellationToken);

    /// <summary>The membership is asked at every read: a repository that left the context meanwhile is not read any more.</summary>
    private async Task<HistoricalAnswer<T>> ReadAsync<T>(
        int workspaceId, WorkspaceFeatureContextId contextId, int repositoryId, Func<WorkerWorkspaceArgs, string, Task<(T? Value, string? Error, string? ErrorCode)>> read, CancellationToken cancellationToken)
        where T : class
    {
        if (await store.FindRepositoryNameAsync(workspaceId, contextId.Value, repositoryId, cancellationToken) is not { } name)
            return new(HistoricalOutcome.NotFound, Error: "This context has no such repository.");
        if (workerBridge.GetUnavailableReason() is { } reason)
            return new(HistoricalOutcome.WorkerUnavailable, Error: reason);

        try
        {
            var workspace = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            // The content of files, not the log of a command: it never goes to the terminal of a job.
            using var quiet = TerminalSinkContext.Suppress();
            var (value, error, errorCode) = await read(workspace, name);
            if (value is not null)
                return new(HistoricalOutcome.Ok, value);
            if (errorCode == GitRevisionErrorCodes.FileMissing)
                return new(HistoricalOutcome.FileMissing, Error: error);
            // It left after the check above: the bridge says so in words only.
            return new(MessageText.IsWorkerUnavailable(error) ? HistoricalOutcome.WorkerUnavailable : HistoricalOutcome.Failed, Error: error ?? "The Worker could not read the file.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "An uncommitted file could not be read. ContextId={ContextId}, RepositoryId={RepositoryId}", contextId.Value, repositoryId);
            return workerBridge.GetUnavailableReason() is { } gone
                ? new(HistoricalOutcome.WorkerUnavailable, Error: gone)
                : new(HistoricalOutcome.Failed, Error: "The file could not be read. See the log for details.");
        }
    }
}
