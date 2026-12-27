using System.Text;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;
using Microsoft.Extensions.Logging;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Writes one text file into a repository working tree (UTF-8, no BOM) through a unique temp file in the same
/// directory so a crash never leaves a half-written file. Performs no git operation. Writes of one path never
/// overlap; with <see cref="WriteRepositoryFileRequest.ExpectedSha256"/> or
/// <see cref="WriteRepositoryFileRequest.MustNotExist"/> the write happens only when the file is still as expected
/// (compare and swap, for GrayMoon's managed skill files: a file a person changed is never overwritten). With
/// <see cref="WriteRepositoryFileRequest.Delete"/> the file is deleted instead, under the same expected hash. The App
/// sends no content with a delete, so a Worker that predates it refuses the request instead of writing an empty file.
/// </summary>
public sealed class WriteRepositoryFileCommand(IRepositoryAccess access, ILogger<WriteRepositoryFileCommand>? logger = null)
    : ICommandHandler<WriteRepositoryFileRequest, WriteRepositoryFileResponse>
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> PathGates =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<WriteRepositoryFileResponse> ExecuteAsync(WriteRepositoryFileRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");
        var filePath = request.FilePath ?? throw new ArgumentException("filePath required");
        var workspaceRoot = request.WorkspaceRoot ?? throw new ArgumentException("workspaceRoot required");
        if (request.Delete && string.IsNullOrEmpty(request.ExpectedSha256))
            throw new ArgumentException("expectedSha256 required to delete");
        var content = request.Delete ? string.Empty : request.Content ?? throw new ArgumentException("content required");

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(workspaceRoot, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        var validation = GitRepositoryPathValidator.Validate(repoPath, filePath);
        if (!validation.IsValid || validation.FullPath is null || validation.NormalizedRelativePath is null)
        {
            return new WriteRepositoryFileResponse { ErrorMessage = validation.ErrorMessage ?? $"Invalid path: {filePath}" };
        }

        var firstSegment = validation.NormalizedRelativePath.Split('/')[0];
        if (string.Equals(firstSegment, ".git", StringComparison.OrdinalIgnoreCase))
        {
            return new WriteRepositoryFileResponse { ErrorMessage = "Writing under .git is not allowed." };
        }

        // The validator compares text; a junction or symlink inside the repository could still carry the write out.
        if (RepositoryPathContainment.GetEscapeReason(repoPath, validation.FullPath) is { } escape)
        {
            return new WriteRepositoryFileResponse { ErrorMessage = $"{escape} Skipped: {filePath}" };
        }

        var target = validation.FullPath;
        var bytes = Encoding.UTF8.GetBytes(content);
        var gate = PathGates.GetOrAdd(Path.GetFullPath(target), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // A removal of this repository waits for the write, or refuses it. Without the lease the file could still
            // appear after the removal compared the uncommitted changes with the reviewed ones.
            return await RepositoryAccessGuard.RunAsync(
                access, repoPath, RepositoryAccessKind.Mutating, cancellationToken,
                ct => request.Delete
                    ? DeleteAsync(request, repoPath, target, ct)
                    : WriteAsync(request, target, bytes, ct));
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<WriteRepositoryFileResponse> DeleteAsync(
        WriteRepositoryFileRequest request, string repoPath, string target, CancellationToken cancellationToken)
    {
        try
        {
            if (Directory.Exists(target))
                return new WriteRepositoryFileResponse { ErrorMessage = $"{request.FilePath} is a folder." };
            if (!File.Exists(target))
                return new WriteRepositoryFileResponse { Success = true, Written = false };

            var current = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(target, cancellationToken)));
            if (!string.Equals(current, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                return new WriteRepositoryFileResponse { Conflict = true, CurrentSha256 = current, Written = false };

            File.Delete(target);
            RemoveEmptyFolders(repoPath, Path.GetDirectoryName(target));
            return new WriteRepositoryFileResponse { Success = true, Written = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new WriteRepositoryFileResponse { ErrorMessage = ex.Message };
        }
    }

    /// <summary>Removes <paramref name="folder"/> and its parents while they are empty, never the repository root itself.</summary>
    private static void RemoveEmptyFolders(string repoPath, string? folder)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (!string.IsNullOrEmpty(folder))
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, comparison)
                || !Directory.Exists(full)
                || Directory.EnumerateFileSystemEntries(full).Any())
            {
                return;
            }

            try
            {
                Directory.Delete(full);
            }
            catch (IOException)
            {
                return; // Something appeared in it meanwhile, or it is in use: it stays.
            }

            folder = Path.GetDirectoryName(full);
        }
    }

    private async Task<WriteRepositoryFileResponse> WriteAsync(
        WriteRepositoryFileRequest request, string target, byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            if (request.MustNotExist || request.ExpectedSha256 is not null)
            {
                string? current = null;
                if (File.Exists(target))
                    current = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(target, cancellationToken)));
                else if (Directory.Exists(target))
                    return new WriteRepositoryFileResponse { ErrorMessage = $"{request.FilePath} is a folder." };

                var holds = request.MustNotExist
                    ? current is null
                    : current is not null && string.Equals(current, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase);
                if (!holds)
                {
                    var same = current is not null
                        && string.Equals(current, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), StringComparison.Ordinal);
                    return new WriteRepositoryFileResponse { Success = same, Conflict = !same, CurrentSha256 = current, Written = false };
                }
            }

            if (request.OnlyIfChanged && File.Exists(target))
            {
                var existing = await File.ReadAllBytesAsync(target, cancellationToken);
                if (existing.AsSpan().SequenceEqual(bytes))
                {
                    return new WriteRepositoryFileResponse { Success = true, Written = false };
                }
            }

            var directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await TextFileRewrite.ReplaceAsync(target, bytes, logger, cancellationToken);
            return new WriteRepositoryFileResponse { Success = true, Written = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new WriteRepositoryFileResponse { ErrorMessage = ex.Message };
        }
    }
}
