using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Answers whether a personal file in the root of a repository is tracked or ignored by Git, and on request ignores it
/// through the local exclude of the common Git folder (<c>git rev-parse --git-path info/exclude</c>, right in a linked
/// worktree). Never stages, untracks or deletes anything, and never uses <c>assume-unchanged</c> or <c>skip-worktree</c>.
/// </summary>
public sealed class PrepareLocalSettingsFileCommand(ICommandLineService commandLine)
    : ICommandHandler<PrepareLocalSettingsFileRequest, PrepareLocalSettingsFileResponse>
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> ExcludeGates =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<PrepareLocalSettingsFileResponse> ExecuteAsync(PrepareLocalSettingsFileRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");
        var filePath = request.FilePath ?? throw new ArgumentException("filePath required");
        var workspaceRoot = request.WorkspaceRoot ?? throw new ArgumentException("workspaceRoot required");

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(workspaceRoot, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        var validation = GitRepositoryPathValidator.Validate(repoPath, filePath);
        if (!validation.IsValid || validation.NormalizedRelativePath is not { } relative)
            return Fail(validation.ErrorMessage ?? $"Invalid path: {filePath}");
        if (relative.Contains('/'))
            return Fail($"{filePath} must be a file in the repository root.");

        var gitEntry = Path.Combine(repoPath, ".git");
        if (!File.Exists(gitEntry) && !Directory.Exists(gitEntry))
            return Fail($"{repoPath} is not a Git repository.");

        var tracked = await RunGitAsync(repoPath, ["ls-files", "--", relative], cancellationToken);
        if (tracked.ExitCode != 0)
            return Fail($"git ls-files failed: {CodeGraphCli.FirstLine(tracked.Stderr) ?? $"exit code {tracked.ExitCode}"}");
        var isTracked = !string.IsNullOrWhiteSpace(tracked.Stdout);

        var ignored = await IsIgnoredAsync(repoPath, relative, cancellationToken);
        if (ignored.Error is not null)
            return Fail(ignored.Error);

        var response = new PrepareLocalSettingsFileResponse { Success = true, Tracked = isTracked, Ignored = ignored.Ignored };
        if (isTracked || ignored.Ignored || !request.AddExclude)
            return response;

        var excludePath = await RunGitAsync(repoPath, ["rev-parse", "--git-path", "info/exclude"], cancellationToken);
        var excludeRelative = (excludePath.Stdout ?? string.Empty).Trim();
        if (excludePath.ExitCode != 0 || excludeRelative.Length == 0)
            return Fail($"git rev-parse --git-path info/exclude failed: {CodeGraphCli.FirstLine(excludePath.Stderr) ?? $"exit code {excludePath.ExitCode}"}");

        // Git prints the path relative to the folder it ran in, or absolute for a linked worktree.
        var exclude = Path.GetFullPath(Path.Combine(repoPath, excludeRelative));
        var gate = ExcludeGates.GetOrAdd(exclude, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var entry = "/" + relative;
            var existing = File.Exists(exclude) ? await File.ReadAllTextAsync(exclude, cancellationToken) : string.Empty;
            var lines = existing.Split('\n').Select(line => line.TrimEnd('\r').Trim());
            if (!lines.Contains(entry, StringComparer.Ordinal))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(exclude)!);
                var newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
                var prefix = existing.Length > 0 && !existing.EndsWith('\n') ? newline : string.Empty;
                await File.AppendAllTextAsync(exclude, $"{prefix}# GrayMoon personal settings{newline}{entry}{newline}", cancellationToken);
                response.ExcludeAdded = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail($"Could not add {relative} to the local Git exclude: {ex.Message}");
        }
        finally
        {
            gate.Release();
        }

        var after = await IsIgnoredAsync(repoPath, relative, cancellationToken);
        if (after.Error is not null)
            return Fail(after.Error);
        if (!after.Ignored)
            return Fail($"{relative} is still not ignored by Git after adding it to the local exclude.");
        response.Ignored = true;
        return response;
    }

    private async Task<(bool Ignored, string? Error)> IsIgnoredAsync(string repoPath, string relative, CancellationToken cancellationToken)
    {
        // --no-index: the rules decide, also for a tracked file. Exit code 0 is ignored, 1 is not ignored.
        var result = await RunGitAsync(repoPath, ["check-ignore", "-q", "--no-index", "--", relative], cancellationToken);
        return result.ExitCode switch
        {
            0 => (true, null),
            1 => (false, null),
            _ => (false, $"git check-ignore failed: {CodeGraphCli.FirstLine(result.Stderr) ?? $"exit code {result.ExitCode}"}"),
        };
    }

    private Task<CommandLineResult> RunGitAsync(string repoPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        commandLine.RunAsync("git", arguments, repoPath, null, cancellationToken, timeout: GitTimeout);

    private static PrepareLocalSettingsFileResponse Fail(string message) => new() { Success = false, ErrorMessage = message };
}
