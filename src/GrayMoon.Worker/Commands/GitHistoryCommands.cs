using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using GrayMoon.Worker.Services.GitChanges;

namespace GrayMoon.Worker.Commands;

/// <summary>The part the history commands share: which folder is meant, and how a read that failed is reported.</summary>
internal static class GitRevisionCommand
{
    public const string RepositoryNotFound = "Repository not found.";

    public static (string WorkspacePath, string RepositoryPath) ResolvePaths(GitRevisionRequest request)
    {
        var workspaceRoot = request.WorkspaceRoot ?? throw new ArgumentException("workspaceRoot required");
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");
        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(workspaceRoot, workspaceName);
        return (workspacePath, WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName));
    }

    /// <summary>Runs the read; an expected failure becomes its message and code, everything else stays an exception.</summary>
    public static async Task<(T? Value, string? Error, string? ErrorCode)> ReadAsync<T>(GitRevisionRequest request, Func<string, Task<T>> read) where T : class
    {
        var (_, repoPath) = ResolvePaths(request);
        try
        {
            return (await read(repoPath), null, null);
        }
        catch (Exception ex) when (ex is GitRevisionReadException or GitHistoryFormatException)
        {
            return (null, ex.Message, (ex as GitRevisionReadException)?.ErrorCode);
        }
    }
}

/// <summary>
/// A checkout that is not there is an answer (<see cref="GitHistoryCoverage.Unavailable"/>), not a failure: the App keeps
/// what it has and says so.
/// </summary>
public sealed class GetGitBranchHistoryCommand(IGitRevisionReader reader)
    : ICommandHandler<GetGitBranchHistoryRequest, GetGitBranchHistoryResponse>
{
    public async Task<GetGitBranchHistoryResponse> ExecuteAsync(GetGitBranchHistoryRequest request, CancellationToken cancellationToken = default)
    {
        var (history, error, _) = await GitRevisionCommand.ReadAsync(
            request, repo => reader.GetBranchHistoryAsync(repo, request.Range ?? new GitBranchHistoryRequest(), cancellationToken));
        return new GetGitBranchHistoryResponse { Success = error is null, ErrorMessage = error, History = history };
    }
}

public sealed class CompareGitRevisionsCommand(IGitRevisionReader reader)
    : ICommandHandler<CompareGitRevisionsRequest, CompareGitRevisionsResponse>
{
    public async Task<CompareGitRevisionsResponse> ExecuteAsync(CompareGitRevisionsRequest request, CancellationToken cancellationToken = default)
    {
        var toSha = request.ToSha ?? throw new ArgumentException("toSha required");
        var (comparison, error, errorCode) = await GitRevisionCommand.ReadAsync(
            request, repo => reader.CompareAsync(repo, request.FromSha, toSha, request.Offset, cancellationToken));
        return new CompareGitRevisionsResponse { Success = error is null, ErrorMessage = error, ErrorCode = errorCode, Comparison = comparison };
    }
}

public sealed class GetGitRevisionFileDiffCommand(IGitRevisionReader reader)
    : ICommandHandler<GetGitRevisionFileDiffRequest, GetGitRevisionFileDiffResponse>
{
    public async Task<GetGitRevisionFileDiffResponse> ExecuteAsync(GetGitRevisionFileDiffRequest request, CancellationToken cancellationToken = default)
    {
        var toSha = request.ToSha ?? throw new ArgumentException("toSha required");
        var path = request.Path ?? throw new ArgumentException("path required");
        var (diff, error, errorCode) = await GitRevisionCommand.ReadAsync(
            request, repo => reader.GetFileDiffAsync(repo, request.FromSha, toSha, path, request.OriginalPath, cancellationToken));
        return new GetGitRevisionFileDiffResponse { Success = error is null, ErrorMessage = error, ErrorCode = errorCode, Diff = diff };
    }
}

public sealed class GetGitRevisionTreeCommand(IGitRevisionReader reader)
    : ICommandHandler<GetGitRevisionTreeRequest, GetGitRevisionTreeResponse>
{
    public async Task<GetGitRevisionTreeResponse> ExecuteAsync(GetGitRevisionTreeRequest request, CancellationToken cancellationToken = default)
    {
        var sha = request.Sha ?? throw new ArgumentException("sha required");
        var (page, error, errorCode) = await GitRevisionCommand.ReadAsync(
            request, repo => reader.GetTreeAsync(repo, sha, request.FolderPath, request.Offset, cancellationToken));
        return new GetGitRevisionTreeResponse { Success = error is null, ErrorMessage = error, ErrorCode = errorCode, Page = page };
    }
}

/// <summary>
/// The bytes of a file as a commit has it, for the images and the linked documents of a historical preview. It has no
/// fallback to the file on disk: a file that is not in the commit is an error that says so.
/// </summary>
public sealed class GetGitRevisionFileCommand(IGitRevisionReader reader)
    : ICommandHandler<GetGitRevisionFileRequest, GetGitRevisionFileResponse>
{
    private const long MaxBytes = 2 * 1024 * 1024;

    public async Task<GetGitRevisionFileResponse> ExecuteAsync(GetGitRevisionFileRequest request, CancellationToken cancellationToken = default)
    {
        var sha = request.Sha ?? throw new ArgumentException("sha required");
        var path = request.Path ?? throw new ArgumentException("path required");
        var (bytes, error, errorCode) = await GitRevisionCommand.ReadAsync(
            request, repo => reader.GetFileBytesAsync(repo, sha, path, MaxBytes, cancellationToken));
        return new GetGitRevisionFileResponse
        {
            Success = error is null,
            ErrorMessage = error,
            ErrorCode = errorCode,
            ContentBase64 = bytes is null ? null : Convert.ToBase64String(bytes),
            ContentType = bytes is null ? null : GetFileContentsCommand.GuessContentType(path),
        };
    }
}
