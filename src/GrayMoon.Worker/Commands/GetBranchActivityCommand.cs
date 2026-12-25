using GrayMoon.Common;
using GrayMoon.Common.Git;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>Only immutable object reads. No fetch, checkout, index refresh or history mutation.</summary>
public sealed class GetBranchActivityCommand(GitProcessRunner runner)
    : ICommandHandler<GetBranchActivityRequest, GetBranchActivityResponse>
{
    public async Task<GetBranchActivityResponse> ExecuteAsync(GetBranchActivityRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var repo = BranchActivityGit.Resolve(request.WorkspaceRoot, request.WorkspaceName, request.RepositoryName, request.WorkspaceRepositoryName);
            using var scope = BranchActivityGit.Offline();
            var tip = await ResolveAsync(repo, "HEAD", cancellationToken);
            if (tip is null)
            {
                var unborn = await RunAsync(repo, ["symbolic-ref", "-q", "HEAD"], cancellationToken);
                if (unborn.ExitCode != 0 || request.ExpectedTip is not null)
                    return Failure("The repository HEAD is unavailable.");
                return new() { Success = true, History = new(request.Id!, request.RepositoryName!, null, null, "complete", [], []) };
            }
            if (request.ExpectedTip is not null && !string.Equals(tip, request.ExpectedTip, StringComparison.Ordinal))
                return Failure("HEAD changed while collecting history. Refresh Changes.");
            var parent = request.ParentBranch is { Length: > 0 } branch
                ? await ResolveAsync(repo, "refs/heads/" + branch, cancellationToken) : null;
            if (request.Neutral)
                return new() { Success = true, History = new(request.Id!, request.RepositoryName!, tip, tip, "complete", [], []) { ParentTip = parent, Origin = request.Origin } };
            // The Feature origin is provenance. Prefer the first-parent origin if it is still reachable;
            // otherwise use a verified first-parent intersection with its named parent.
            var origin = BranchActivityHistoryParser.IsObjectId(request.Origin)
                ? await ResolveAsync(repo, request.Origin!, cancellationToken) : null;
            if (origin is null && parent is null)
                return Failure("No verified branch baseline is available.");
            var anchor = origin ?? parent!;
            var first = await RunAsync(repo, ["rev-list", "--first-parent", $"--max-count={BranchActivityHistoryParser.MaxCommits + 2}", tip, "--"], cancellationToken);
            if (first.ExitCode != 0) return Failure("Could not resolve first-parent history.");
            var spine = (first.Stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!spine.Contains(anchor, StringComparer.Ordinal))
            {
                if (parent is null) return Failure("The recorded origin is no longer on the first-parent history.");
                // Intersect against all commits reachable from the parent, not the current tracking ref.
                var ancestors = await RunAsync(repo, ["rev-list", parent, "--"], cancellationToken);
                if (ancestors.ExitCode != 0) return Failure("Parent history is unavailable.");
                var known = (ancestors.Stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
                anchor = spine.FirstOrDefault(known.Contains);
                if (anchor is null) return Failure("No shared first-parent ancestor is available.");
            }
            var result = await RunAsync(repo,
                ["-c", "core.quotepath=false", "log", "--first-parent", "--reverse", "--diff-merges=first-parent",
                 "--format=tformat:%x00%H%x00%P%x00%ct%x00%an%x00%s", "--no-color", "--no-ext-diff", "--no-textconv", "--no-notes", "--no-show-signature",
                 "--raw", "-z", "--no-abbrev", "--find-renames", "--find-copies", "--root",
                 $"--max-count={BranchActivityHistoryParser.MaxCommits + 1}", $"{anchor}..{tip}", "--"], cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.ExitCode != 0) return Failure("Git could not read the immutable history range.");
            var history = BranchActivityHistoryParser.Parse(request.Id!, request.RepositoryName!, anchor, tip, result.Stdout);
            // A history result belongs to the exact observed tip and parent.
            if (await ResolveAsync(repo, "HEAD", cancellationToken) != tip
                || (request.ParentBranch is { Length: > 0 } p && await ResolveAsync(repo, "refs/heads/" + p, cancellationToken) != parent))
                return Failure("The branch moved during history collection. Refresh Changes.");
            return new() { Success = true, History = history with { ParentTip = parent, Origin = request.Origin } };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or DirectoryNotFoundException)
        {
            return Failure(ex.Message);
        }
    }

    private static GetBranchActivityResponse Failure(string message) => new() { ErrorMessage = message };

    private async Task<string?> ResolveAsync(string repo, string reference, CancellationToken ct)
    {
        var result = await RunAsync(repo, ["rev-parse", "--verify", "--end-of-options", reference + "^{commit}"], ct);
        var value = result.Stdout?.Trim();
        return result.ExitCode == 0 && BranchActivityHistoryParser.IsObjectId(value) ? value : null;
    }

    private Task<(int ExitCode, string? Stdout, string? Stderr)> RunAsync(string repo, IReadOnlyList<string> args, CancellationToken ct)
        => BranchActivityGit.ReadAsync(runner, repo, args, ct);
}

public sealed class GetBranchActivityDiffCommand(GitProcessRunner runner)
    : ICommandHandler<GetBranchActivityDiffRequest, GetBranchActivityDiffResponse>
{
    private const long MaxBytes = 1024 * 1024;

    public async Task<GetBranchActivityDiffResponse> ExecuteAsync(GetBranchActivityDiffRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            var repo = BranchActivityGit.Resolve(request.WorkspaceRoot, request.WorkspaceName, request.RepositoryName, request.WorkspaceRepositoryName);
            if (string.IsNullOrEmpty(request.Path) || (request.BeforeOid is null && request.AfterOid is null))
                return new() { ErrorMessage = "No historical file selected." };
            using var scope = BranchActivityGit.Offline();
            var before = await ReadBlobAsync(repo, request.BeforeOid, request.BeforeMode, cancellationToken);
            var after = await ReadBlobAsync(repo, request.AfterOid, request.AfterMode, cancellationToken);
            var state = before.State != GitDiffContentState.Normal ? before.State : after.State != GitDiffContentState.Normal ? after.State :
                request.BeforeOid is null ? GitDiffContentState.NewFile : request.AfterOid is null ? GitDiffContentState.DeletedFile : GitDiffContentState.Normal;
            return new() { Success = state != GitDiffContentState.Error, Diff = new GitDiffDocument
            {
                Path = request.Path, OriginalPath = request.OldPath, Comparison = GitDiffComparison.Staged, State = state,
                OriginalContent = before.Content, ModifiedContent = after.Content, OriginalSizeBytes = before.Size, ModifiedSizeBytes = after.Size,
                LanguageId = MonacoLanguageMapper.GetLanguageId(request.Path),
                ErrorMessage = before.Error ?? after.Error
            }, ErrorMessage = before.Error ?? after.Error };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or DirectoryNotFoundException)
        { return new() { ErrorMessage = ex.Message }; }
    }

    private async Task<(GitDiffContentState State, string? Content, long? Size, string? Error)> ReadBlobAsync(string repo, string? oid, string? mode, CancellationToken ct)
    {
        if (oid is null) return (GitDiffContentState.Normal, "", 0, null);
        if (!BranchActivityHistoryParser.IsObjectId(oid)) return (GitDiffContentState.Error, null, null, "Invalid immutable object ID.");
        if (mode is not ("100644" or "100755" or "120000"))
            return (GitDiffContentState.Binary, null, null, "This historical object is not a regular file or symlink.");
        var type = await BranchActivityGit.ReadAsync(runner, repo, ["cat-file", "-t", oid], ct);
        if (type.ExitCode != 0 || type.Stdout?.Trim() != "blob") return (GitDiffContentState.Error, null, null, "Historical blob unavailable.");
        var size = await BranchActivityGit.ReadAsync(runner, repo, ["cat-file", "-s", oid], ct);
        if (size.ExitCode != 0 || !long.TryParse(size.Stdout?.Trim(), out var bytes) || bytes < 0)
            return (GitDiffContentState.Error, null, null, "Could not read historical blob size.");
        if (bytes > MaxBytes) return (GitDiffContentState.TooLarge, null, bytes, "Historical file exceeds the text preview limit.");
        var result = await BranchActivityGit.ReadAsync(runner, repo, ["cat-file", "blob", oid], ct);
        if (result.ExitCode != 0) return (GitDiffContentState.Error, null, bytes, "Historical blob unavailable.");
        var content = result.Stdout ?? "";
        if (content.Contains('\0')) return (GitDiffContentState.Binary, null, bytes, "Binary historical file.");
        if (content.Contains('\uFFFD')) return (GitDiffContentState.UnsupportedEncoding, null, bytes, "Unsupported historical text encoding.");
        return (GitDiffContentState.Normal, content, bytes, null);
    }
}

internal static class BranchActivityGit
{
    public static string Resolve(string? root, string? workspace, string? repository, string? workspaceRepository)
    {
        var path = WorkerRepositoryPaths.Resolve(WorkerRepositoryPaths.GetWorkspacePath(root!, workspace!), repository!, workspaceRepository);
        if (!Directory.Exists(path) || !WorkerRepositoryPaths.HasGitMetadata(path))
            throw new DirectoryNotFoundException("Repository unavailable.");
        return path;
    }

    public static GitProcessEnvironmentScope Offline()
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (GitProcessEnvironmentAmbient.Current.Value is { } ambient)
            foreach (var pair in ambient) environment[pair.Key] = pair.Value;
        environment["GIT_NO_LAZY_FETCH"] = "1";
        environment["GIT_ALLOW_PROTOCOL"] = string.Empty;
        return new GitProcessEnvironmentScope(environment);
    }

    public static Task<(int ExitCode, string? Stdout, string? Stderr)> ReadAsync(GitProcessRunner runner, string repo, IReadOnlyList<string> args, CancellationToken ct)
        => runner.RunAsync("git", ["--no-optional-locks", "--no-replace-objects", .. args], repo, null, ct, GitLockIntent.Read,
            streamStderrAsStdout: false, mirrorFailureOutputAsStderr: false);
}
