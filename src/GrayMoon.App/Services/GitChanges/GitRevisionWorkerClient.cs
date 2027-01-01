using GrayMoon.App.Services.Features;
using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Data;
using GrayMoon.App.Services.Ui;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Application.GitChanges;
using GrayMoon.Common.Git;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.GitChanges;

/// <summary>
/// The three reads of commits the historical Changes view needs from the Worker. The commands take full commit ids and
/// repository paths and read Git objects only; there is none here that reads or changes a checkout.
/// </summary>
public sealed class GitRevisionWorkerClient(
    IWorkerBridge workerBridge, IWorkspaceContextPathResolver pathResolver, IDbContextFactory<AppDbContext> dbContextFactory, ILogger<GitRevisionWorkerClient> logger)
{
    /// <summary>All files that differ, whatever the number of pages.</summary>
    public async Task<HistoricalAnswer<List<GitRevisionFileChange>>> CompareAsync(
        WorkspaceFeatureContextId contextId, HistoricalRange range, CancellationToken cancellationToken)
    {
        var files = new List<GitRevisionFileChange>();
        for (var offset = 0; ;)
        {
            var at = offset;
            var answer = await SendAsync<CompareResult, GitRevisionComparison>(
                contextId, range.RepositoryName, WorkerHubMethods.CompareGitRevisions,
                w => new
                {
                    workspaceRoot = w.WorkspaceRoot, workspaceName = w.WorkspaceFolderName, workspaceRepositoryName = w.WorkspaceRepositoryName,
                    repositoryName = range.RepositoryName, fromSha = range.FromSha, toSha = range.ToSha, offset = at,
                },
                r => r.Comparison, cancellationToken);
            if (answer.Value is not { } page)
                return new(answer.Outcome, Error: answer.Error);

            files.AddRange(page.Files);
            if (page.NextOffset is not { } next)
                return new(HistoricalOutcome.Ok, files);
            if (next != files.Count)
                return new(HistoricalOutcome.Failed, Error: "The Worker returned an incomplete list of files.");
            offset = next;
        }
    }

    public Task<HistoricalAnswer<GitRevisionFileDiff>> GetFileDiffAsync(
        WorkspaceFeatureContextId contextId, HistoricalFile file, CancellationToken cancellationToken) =>
        SendAsync<DiffResult, GitRevisionFileDiff>(
            contextId, file.Range.RepositoryName, WorkerHubMethods.GetGitRevisionFileDiff,
            w => new
            {
                workspaceRoot = w.WorkspaceRoot, workspaceName = w.WorkspaceFolderName, workspaceRepositoryName = w.WorkspaceRepositoryName,
                repositoryName = file.Range.RepositoryName, fromSha = file.Range.FromSha, toSha = file.Range.ToSha,
                path = file.Change.Path, originalPath = file.Change.OriginalPath,
            },
            r => r.Diff, cancellationToken);

    public Task<HistoricalAnswer<HistoricalFileContent>> GetFileAsync(
        WorkspaceFeatureContextId contextId, string repositoryName, HistoricalSide side, CancellationToken cancellationToken) =>
        SendAsync<FileResult, HistoricalFileContent>(
            contextId, repositoryName, WorkerHubMethods.GetGitRevisionFile,
            w => new
            {
                workspaceRoot = w.WorkspaceRoot, workspaceName = w.WorkspaceFolderName, workspaceRepositoryName = w.WorkspaceRepositoryName,
                repositoryName, sha = side.Sha, path = side.Path,
            },
            r => r.ContentBase64 is { } content ? new HistoricalFileContent(Convert.FromBase64String(content), r.ContentType) : null,
            cancellationToken);

    private async Task<HistoricalAnswer<TValue>> SendAsync<TResult, TValue>(
        WorkspaceFeatureContextId contextId, string repositoryName, string command, Func<WorkerWorkspaceArgs, object> arguments, Func<TResult, TValue?> valueOf, CancellationToken cancellationToken)
        where TResult : RevisionResult
        where TValue : class
    {
        if (workerBridge.GetUnavailableReason() is { } reason)
            return new(HistoricalOutcome.WorkerUnavailable, Error: reason);

        try
        {
            await using (var db = await dbContextFactory.CreateDbContextAsync(cancellationToken))
            {
                if (await FeatureMembership.RefusalByNameAsync(db, contextId, repositoryName, cancellationToken) is { } refusal)
                    return new(HistoricalOutcome.Failed, Error: refusal.Message);
            }

            var workspace = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
            // The content of files, not the log of a command: it never goes to the terminal of a job.
            using var quiet = TerminalSinkContext.Suppress();
            var response = await workerBridge.SendCommandAsync(command, arguments(workspace), cancellationToken);
            var result = WorkerResponseJson.DeserializeWorkerResponse<TResult>(response.Data);
            if (result is { Success: true } && valueOf(result) is { } value)
                return new(HistoricalOutcome.Ok, value);

            var error = result?.ErrorMessage ?? response.Error ?? "The Worker could not read the commit.";
            return new(result?.ErrorCode switch
            {
                GitRevisionErrorCodes.CommitMissing => HistoricalOutcome.CommitGone,
                GitRevisionErrorCodes.FileMissing => HistoricalOutcome.FileMissing,
                // It left after the check above: the bridge says so in words only.
                _ => MessageText.IsWorkerUnavailable(error) ? HistoricalOutcome.WorkerUnavailable : HistoricalOutcome.Failed,
            }, Error: error);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A read of a commit failed. Command={Command}, ContextId={ContextId}", command, contextId.Value);
            return workerBridge.GetUnavailableReason() is { } gone
                ? new(HistoricalOutcome.WorkerUnavailable, Error: gone)
                : new(HistoricalOutcome.Failed, Error: "The commit could not be read. See the log for details.");
        }
    }

    private abstract class RevisionResult
    {
        public bool Success { get; set; }
        public string? ErrorMessage { get; set; }

        /// <summary>One of <see cref="GitRevisionErrorCodes"/>, or null.</summary>
        public string? ErrorCode { get; set; }
    }

    private sealed class CompareResult : RevisionResult
    {
        public GitRevisionComparison? Comparison { get; set; }
    }

    private sealed class DiffResult : RevisionResult
    {
        public GitRevisionFileDiff? Diff { get; set; }
    }

    private sealed class FileResult : RevisionResult
    {
        public string? ContentBase64 { get; set; }
        public string? ContentType { get; set; }
    }
}
