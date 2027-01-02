using GrayMoon.Abstractions.Workspaces;
using GrayMoon.App.Models.Api;
using GrayMoon.Application.Workspaces;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.GitChanges;

public sealed class GitChangesStatusResult
{
    public bool Success { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public GitChangeSnapshot? Snapshot { get; set; }

    /// <summary>The Worker did not answer the read: a time limit, a lost connection or an error on the way. Made by the App, never sent.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsWithoutAnswer { get; init; }
}

public sealed class GitChangesDiffResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public GitDiffDocument? Diff { get; set; }
}

/// <summary>The text of one repository file as it is on disk, or why it could not be read.</summary>
public sealed class GitChangesFileTextResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public string? Content { get; set; }
}

/// <summary>
/// Thin wrapper over <see cref="IWorkerBridge.SendCommandAsync"/> for the five Git Changes worker commands.
/// Callers resolve <paramref name="workspaceRoot"/>/<paramref name="workspaceName"/>/<paramref name="repositoryName"/>
/// themselves (same convention as every other Worker-bridged handler in the App) - this client only knows
/// the wire shape, not how to look up a workspace/repository.
/// </summary>
public sealed record GitChangesEnsureRepository(int RepositoryId, string RepositoryName);

public sealed class GitChangesEnsureResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public string WorkerInstanceId { get; set; } = string.Empty;
    public int EffectiveGraceSeconds { get; set; }
    public List<GitChangesEnsureRepositoryResult> Results { get; set; } = [];
}

public sealed class GitChangesEnsureRepositoryResult
{
    public int RepositoryId { get; set; }
    public string Status { get; set; } = string.Empty;
}

public interface IGitChangesWorkerClient
{
    /// <summary>Renews the Worker file watchers of a batch of repositories without running git. The default (an old client) reports failure.</summary>
    Task<GitChangesEnsureResult> EnsureWatchersAsync(
        string workspaceRoot, string workspaceName, string? workspaceRepositoryName,
        int workspaceId, IReadOnlyList<GitChangesEnsureRepository> repositories, CancellationToken cancellationToken)
        => Task.FromResult(new GitChangesEnsureResult { Success = false, ErrorMessage = "Not supported by this client." });

    Task<GitChangesStatusResult> GetStatusAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        int workspaceId, int repositoryId, CancellationToken cancellationToken,
        bool includeLineStats = false);

    Task<GitChangesDiffResult> GetDiffAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        string path, GitDiffComparison comparison, CancellationToken cancellationToken, string? originalPath = null);

    /// <summary>
    /// Reads a text file of the repository from disk (Worker <c>GetFileContents</c>). The Worker rejects a path
    /// that leaves the repository; a file that is not there, is binary or is too large is an error with its reason.
    /// </summary>
    Task<GitChangesFileTextResult> GetFileTextAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        string path, CancellationToken cancellationToken);

    Task<GitChangesMutationResult> StageAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken);

    Task<GitChangesMutationResult> UnstageAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken);

    /// <summary>Discards unstaged changes only: restores tracked working-tree edits from the index and
    /// deletes untracked files - never touches staged/index content.</summary>
    /// <param name="confirmedPaths">The only files that may be discarded, for every scope.</param>
    Task<GitChangesMutationResult> DiscardAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        GitChangeOperationScope scope, IReadOnlyList<string> paths, IReadOnlyList<string> confirmedPaths, CancellationToken cancellationToken);

    Task<GitChangesCommitResult> CommitAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        string commitMessage, bool stageAllFirst, CancellationToken cancellationToken);
}

public sealed class GitChangesWorkerClient(
    IWorkerBridge workerBridge,
    IWorkspaceCapabilitiesResolver capabilitiesResolver) : IGitChangesWorkerClient
{
    public async Task<GitChangesStatusResult> GetStatusAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        int workspaceId, int repositoryId, CancellationToken cancellationToken,
        bool includeLineStats = false)
    {
        var capabilities = await ResolveCapabilitiesAsync(workspaceId, cancellationToken);
        var args = new { workspaceRoot, workspaceRepositoryName, workspaceName, repositoryName, workspaceId, repositoryId, includeLineStats, capabilities };
        var response = await workerBridge.SendCommandAsync("GetGitChangeStatus", args, cancellationToken);
        return WorkerResponseJson.DeserializeWorkerResponse<GitChangesStatusResult>(response.Data)
            ?? new GitChangesStatusResult { Success = false, IsWithoutAnswer = true, ErrorMessage = response.Error ?? "No response from worker." };
    }

    public async Task<GitChangesEnsureResult> EnsureWatchersAsync(
        string workspaceRoot, string workspaceName, string? workspaceRepositoryName,
        int workspaceId, IReadOnlyList<GitChangesEnsureRepository> repositories, CancellationToken cancellationToken)
    {
        var capabilities = await ResolveCapabilitiesAsync(workspaceId, cancellationToken);
        var args = new
        {
            workspaceRoot, workspaceRepositoryName, workspaceName, workspaceId, capabilities,
            repositories = repositories.Select(r => new { repositoryId = r.RepositoryId, repositoryName = r.RepositoryName }).ToList(),
        };
        var response = await workerBridge.SendCommandAsync("EnsureGitChangesWatchers", args, cancellationToken);
        var result = WorkerResponseJson.DeserializeWorkerResponse<GitChangesEnsureResult>(response.Data);
        if (result is null)
        {
            return new GitChangesEnsureResult { Success = false, ErrorMessage = response.Error ?? "No response from worker." };
        }

        result.Success = true;
        return result;
    }

    public async Task<GitChangesDiffResult> GetDiffAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        string path, GitDiffComparison comparison, CancellationToken cancellationToken, string? originalPath = null)
    {
        var args = new { workspaceRoot, workspaceRepositoryName, workspaceName, repositoryName, path, originalPath, comparison = (int)comparison };
        var response = await workerBridge.SendCommandAsync("GetGitFileDiff", args, cancellationToken);
        return WorkerResponseJson.DeserializeWorkerResponse<GitChangesDiffResult>(response.Data)
            ?? new GitChangesDiffResult { Success = false, ErrorMessage = response.Error ?? "No response from worker." };
    }

    public async Task<GitChangesFileTextResult> GetFileTextAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        string path, CancellationToken cancellationToken)
    {
        var args = new { workspaceRoot, workspaceRepositoryName, workspaceName, repositoryName, filePath = path };
        var response = await workerBridge.SendCommandAsync("GetFileContents", args, cancellationToken);
        if (!response.Success)
        {
            return new GitChangesFileTextResult { ErrorMessage = response.Error ?? "No response from worker." };
        }

        var data = WorkerResponseJson.DeserializeWorkerResponse<WorkerGetFileContentsResponse>(response.Data);
        if (data is null)
        {
            return new GitChangesFileTextResult { ErrorMessage = $"The Worker returned an unreadable response for {path}." };
        }

        return string.IsNullOrWhiteSpace(data.ErrorMessage)
            ? new GitChangesFileTextResult { Success = true, Content = data.Content ?? string.Empty }
            : new GitChangesFileTextResult { ErrorMessage = data.ErrorMessage };
    }

    public async Task<GitChangesMutationResult> StageAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var args = new { workspaceRoot, workspaceRepositoryName, workspaceName, repositoryName, scope = (int)scope, paths };
        var response = await workerBridge.SendCommandAsync("StageGitChanges", args, cancellationToken);
        return WorkerResponseJson.DeserializeWorkerResponse<GitChangesMutationResult>(response.Data)
            ?? new GitChangesMutationResult { Success = false, ErrorMessage = response.Error ?? "No response from worker." };
    }

    public async Task<GitChangesMutationResult> UnstageAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        GitChangeOperationScope scope, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        var args = new { workspaceRoot, workspaceRepositoryName, workspaceName, repositoryName, scope = (int)scope, paths };
        var response = await workerBridge.SendCommandAsync("UnstageGitChanges", args, cancellationToken);
        return WorkerResponseJson.DeserializeWorkerResponse<GitChangesMutationResult>(response.Data)
            ?? new GitChangesMutationResult { Success = false, ErrorMessage = response.Error ?? "No response from worker." };
    }

    public async Task<GitChangesMutationResult> DiscardAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        GitChangeOperationScope scope, IReadOnlyList<string> paths, IReadOnlyList<string> confirmedPaths, CancellationToken cancellationToken)
    {
        var args = new { workspaceRoot, workspaceRepositoryName, workspaceName, repositoryName, scope = (int)scope, paths, confirmedPaths };
        var response = await workerBridge.SendCommandAsync("DiscardGitChanges", args, cancellationToken);
        return WorkerResponseJson.DeserializeWorkerResponse<GitChangesMutationResult>(response.Data)
            ?? new GitChangesMutationResult { Success = false, ErrorMessage = response.Error ?? "No response from worker." };
    }

    public async Task<GitChangesCommitResult> CommitAsync(
        string workspaceRoot, string workspaceName, string repositoryName, string? workspaceRepositoryName,
        string commitMessage, bool stageAllFirst, CancellationToken cancellationToken)
    {
        var args = new { workspaceRoot, workspaceRepositoryName, workspaceName, repositoryName, commitMessage, stageAllFirst };
        var response = await workerBridge.SendCommandAsync("CommitGitChanges", args, cancellationToken);
        return WorkerResponseJson.DeserializeWorkerResponse<GitChangesCommitResult>(response.Data)
            ?? new GitChangesCommitResult { Success = false, ErrorMessage = response.Error ?? "No response from worker." };
    }

    /// <summary>Null when the workspace is gone, which the worker reads as "not stated".</summary>
    private async Task<RepositoryOperationCapabilities?> ResolveCapabilitiesAsync(int workspaceId, CancellationToken cancellationToken)
    {
        try
        {
            return (await capabilitiesResolver.GetAsync(workspaceId, cancellationToken)).ToRepositoryOperationCapabilities();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
