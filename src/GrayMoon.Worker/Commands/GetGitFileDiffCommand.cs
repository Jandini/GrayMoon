using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

public sealed class GetGitFileDiffCommand(IRepositoryGitChangesService gitChangesService)
    : ICommandHandler<GetGitFileDiffRequest, GetGitFileDiffResponse>
{
    public async Task<GetGitFileDiffResponse> ExecuteAsync(GetGitFileDiffRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(request.WorkspaceRoot!, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        if (!Directory.Exists(repoPath))
        {
            return new GetGitFileDiffResponse { Success = false, ErrorMessage = "Repository not found." };
        }

        var comparison = (GitDiffComparison)request.Comparison;
        var diff = await gitChangesService.GetDiffAsync(repoPath, new GitDiffRequest(request.Path, comparison, request.OriginalPath), cancellationToken);

        return new GetGitFileDiffResponse
        {
            Success = diff.State != GitDiffContentState.Error,
            ErrorMessage = diff.ErrorMessage,
            Diff = diff,
        };
    }
}
