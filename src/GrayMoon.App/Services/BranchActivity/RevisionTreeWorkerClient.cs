using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.BranchActivity;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.BranchActivity;

/// <summary>Lists a folder in the tree of a commit, through the Worker. Never a folder on disk.</summary>
public sealed class RevisionTreeWorkerClient(IWorkerBridge workerBridge, IWorkspaceContextPathResolver pathResolver, ILogger<RevisionTreeWorkerClient> logger)
{
    /// <param name="repositoryName">From the database, for a repository of the context.</param>
    public async Task<ActivityAnswer<ActivityTreePage>> ReadAsync(
        WorkspaceFeatureContextId contextId, int repositoryId, string repositoryName, string sha, string folder, int offset, CancellationToken cancellationToken)
    {
        if (workerBridge.GetUnavailableReason() is { } reason)
            return new(ActivityOutcome.WorkerUnavailable, Error: reason);

        WorkerWorkspaceArgs workspace;
        try
        {
            workspace = await pathResolver.GetWorkerArgsAsync(contextId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            // Its messages are for a person: the root is not configured, or the context was removed meanwhile.
            return new(ActivityOutcome.ReadFailed, Error: ex.Message);
        }

        try
        {
            var response = await workerBridge.SendCommandAsync(
                WorkerHubMethods.GetGitRevisionTree,
                new
                {
                    workspaceRoot = workspace.WorkspaceRoot,
                    workspaceName = workspace.WorkspaceFolderName,
                    workspaceRepositoryName = workspace.WorkspaceRepositoryName,
                    repositoryName,
                    sha,
                    folderPath = folder,
                    offset,
                },
                cancellationToken);
            var answer = WorkerResponseJson.DeserializeWorkerResponse<TreeResult>(response.Data);
            if (answer is { Success: true, Page: { } page })
            {
                return new(ActivityOutcome.Ok, new ActivityTreePage
                {
                    RepositoryId = repositoryId,
                    Sha = sha,
                    Folder = folder,
                    Entries = page.Entries.Select(e => new ActivityTreeEntry(e.Name, e.Kind.ToString())).ToList(),
                    NextOffset = page.NextOffset,
                });
            }

            return Failed(answer?.ErrorMessage ?? response.Error ?? "The Worker could not read the folder.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "A folder of a commit was not read. ContextId={ContextId}, RepositoryId={RepositoryId}", contextId.Value, repositoryId);
            return Failed("The folder could not be read. See the log for details.");
        }

        // A connection that was lost during the read arrives as an answer like any other error.
        ActivityAnswer<ActivityTreePage> Failed(string error) => workerBridge.GetUnavailableReason() is { } gone
            ? new(ActivityOutcome.WorkerUnavailable, Error: gone)
            : new(ActivityOutcome.ReadFailed, Error: error);
    }

    private sealed class TreeResult
    {
        public bool Success { get; set; }
        public string? ErrorMessage { get; set; }
        public GitRevisionTreePage? Page { get; set; }
    }
}
