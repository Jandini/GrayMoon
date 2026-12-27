using System.Text;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Reads one file of a repository. A path that leads out of the repository through a link is refused, and refused before anything
/// says whether the file is there. The read is under a lease that a removal of the folder can take back.
/// </summary>
public sealed class GetFileContentsCommand(IRepositoryAccess access) : ICommandHandler<GetFileContentsRequest, GetFileContentsResponse>
{
    private const long MaxBase64Bytes = 2 * 1024 * 1024;

    public async Task<GetFileContentsResponse> ExecuteAsync(GetFileContentsRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");
        var filePath = request.FilePath ?? throw new ArgumentException("filePath required");
        var workspaceRoot = request.WorkspaceRoot ?? throw new ArgumentException("workspaceRoot required");

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(workspaceRoot, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        var validation = GitRepositoryPathValidator.Validate(repoPath, filePath);
        if (!validation.IsValid || validation.FullPath is null)
        {
            return new GetFileContentsResponse { ErrorMessage = validation.ErrorMessage ?? $"Invalid path: {filePath}" };
        }

        var fullFilePath = validation.FullPath;
        using var lease = access.TryAcquireShared(repoPath, RepositoryAccessKind.ReadOnly) ?? throw new PathUnderRemovalException(repoPath);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Yield);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return RepositoryPathContainment.GetEscapeReason(repoPath, fullFilePath) is { } escape
                ? new GetFileContentsResponse { ErrorMessage = escape }
                : await ReadAsync(request, fullFilePath, linked.Token);
        }
        catch (OperationCanceledException) when (lease.Yield.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new PathUnderRemovalException(repoPath);
        }
    }

    private static async Task<GetFileContentsResponse> ReadAsync(GetFileContentsRequest request, string fullFilePath, CancellationToken cancellationToken)
    {
        if (!File.Exists(fullFilePath))
        {
            return new GetFileContentsResponse { ErrorMessage = $"File not found: {request.FilePath}" };
        }

        if (request.AsBase64)
        {
            var info = new FileInfo(fullFilePath);
            if (info.Length > MaxBase64Bytes)
            {
                return new GetFileContentsResponse { ErrorMessage = $"File too large to embed ({info.Length} bytes)." };
            }

            var bytes = await File.ReadAllBytesAsync(fullFilePath, cancellationToken);
            return new GetFileContentsResponse
            {
                ContentBase64 = Convert.ToBase64String(bytes),
                ContentType = GuessContentType(fullFilePath),
            };
        }

        if (TextFileGuard.GetRejectionReason(fullFilePath) is { } rejection)
        {
            return new GetFileContentsResponse { ErrorMessage = rejection };
        }

        var content = await File.ReadAllTextAsync(fullFilePath, Encoding.UTF8, cancellationToken);
        return new GetFileContentsResponse { Content = content };
    }

    internal static string GuessContentType(string fullPath)
    {
        var ext = Path.GetExtension(fullPath).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".bmp" => "image/bmp",
            ".ico" => "image/x-icon",
            _ => "application/octet-stream",
        };
    }
}
