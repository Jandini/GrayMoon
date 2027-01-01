using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Commands;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Models;
using GrayMoon.Worker.Services;
using GrayMoon.Common.Git;

namespace GrayMoon.Worker.Tests.Git;

public sealed class DeleteBranchCommandTests
{
    [Fact]
    public async Task ExecuteAsync_PassesBearerToken_ToRemoteBranchDelete()
    {
        using var workspace = new TempWorkspaceRoot("ws", "repo");
        var git = new RecordingGitService();
        var command = new DeleteBranchCommand(git);

        var response = await command.ExecuteAsync(new DeleteBranchRequest
        {
            WorkspaceRoot = workspace.Path,
            WorkspaceName = "ws",
            RepositoryName = "repo",
            BranchName = "feature/matt",
            IsRemote = true,
            Force = false,
            BearerToken = "connector-token",
        });

        Assert.True(response.Success);
        Assert.Null(response.ErrorMessage);

        var remoteDelete = Assert.Single(git.DeleteCalls);
        Assert.True(remoteDelete.IsRemote);
        Assert.Equal("connector-token", remoteDelete.BearerToken);
        Assert.Equal("feature/matt", remoteDelete.BranchName);
        Assert.False(remoteDelete.Force);
        Assert.False(remoteDelete.SkipHooks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_PassesSkipHooks_ToTheDelete(bool isRemote)
    {
        using var workspace = new TempWorkspaceRoot("ws", "repo");
        var git = new RecordingGitService();
        var command = new DeleteBranchCommand(git);

        var response = await command.ExecuteAsync(new DeleteBranchRequest
        {
            WorkspaceRoot = workspace.Path,
            WorkspaceName = "ws",
            RepositoryName = "repo",
            BranchName = "feature/matt",
            IsRemote = isRemote,
            SkipHooks = true,
        });

        Assert.True(response.Success);
        Assert.True(Assert.Single(git.DeleteCalls).SkipHooks);
    }

    /// <summary>Minimal IGitService stub that records DeleteBranchAsync calls.</summary>
    private sealed class RecordingGitService : IGitService
    {
        public List<DeleteCall> DeleteCalls { get; } = [];

        public sealed record DeleteCall(string BranchName, bool IsRemote, bool Force, bool SkipHooks, string? BearerToken);


        public Task<(bool Success, string? ErrorMessage)> DeleteBranchAsync(
            string repoPath, string branchName, bool isRemote, bool force, CancellationToken ct, bool skipHooks = false, string? bearerToken = null, string? expectedSha = null)
        {
            DeleteCalls.Add(new DeleteCall(branchName, isRemote, force, skipHooks, bearerToken));
            return Task.FromResult<(bool, string?)>((true, null));
        }

        public Task<GitCloneResult> CloneAsync(string workingDir, string cloneUrl, string? bearerToken, CancellationToken ct) => throw new NotImplementedException();
        public Task AddSafeDirectoryAsync(string repoPath, CancellationToken ct) => throw new NotImplementedException();
        public Task<(GitVersionResult? Result, string? Error)> GetVersionAsync(string repoPath, CancellationToken ct) => throw new NotImplementedException();
        public Task<(GitVersionResult? Result, string? Error)> GetVersionAsync(string repoPath, bool nonNormalize, CancellationToken ct) => throw new NotImplementedException();
        public Task<(GitVersionResult? Result, string? Error)> GetVersionAsync(string repoPath, bool nonNormalize, string? commitSha, CancellationToken ct) => throw new NotImplementedException();
        public Task<(GitVersionResult? Result, string? Error)> GetVersionAsync(string repoPath, bool nonNormalize, string? commitSha, string? branchName, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> FetchAsync(string repoPath, bool includeTags, string? bearerToken, CancellationToken ct, bool skipHooks = false) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> FetchMinimalAsync(string repoPath, string branchName, string? defaultBranchOriginRef, string? bearerToken, CancellationToken ct, bool skipUpstreamCheck = false) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> CheckoutBranchAsync(string repoPath, string branchName, CancellationToken ct, bool skipHooks = false) => throw new NotImplementedException();
        public Task<GitPullResult> PullAsync(string repoPath, string branchName, string? bearerToken, CancellationToken ct, bool skipHooks = false) => throw new NotImplementedException();
        public Task<GitPullResult> PullFastForwardOnlyAsync(string repoPath, string branchName, string? bearerToken, CancellationToken ct, bool skipHooks = false) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> PushAsync(string repoPath, string branchName, string? bearerToken, bool setTracking = false, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<(bool? OnOrigin, string? ErrorMessage)> IsBranchOnOriginAsync(string repoPath, string branchName, string? bearerToken, CancellationToken ct) => throw new NotImplementedException();
        public Task<(string Verdict, string? ErrorMessage)> PublishBranchNameAsync(string repoPath, string branchName, string sha, string? bearerToken, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> AbortMergeAsync(string repoPath, DateTime openMerge, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Known, string? Operation)> GetOperationInProgressAsync(string repoPath, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Success, bool HasConflicts, IReadOnlyList<string> ConflictFiles, string? ErrorMessage)> MergeFromRemoteAsync(string repoPath, string remoteBranch, CancellationToken ct) => throw new NotImplementedException();
        public Task<IReadOnlyList<string>> GetRemoteBranchesAsync(string repoPath, string? bearerToken, CancellationToken ct) => throw new NotImplementedException();
        public Task<CreateBranchResult> CreateBranchAsync(string repoPath, string newBranchName, string baseBranchName, CancellationToken ct, bool skipHooks = false) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> FetchTagsAsync(string repoPath, string? bearerToken, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool? OnOrigin, string? ErrorMessage)> FetchBranchAsync(string repoPath, string branchName, string? bearerToken, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> CheckoutTagAsync(string repoPath, string tagName, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> CheckoutCommitAsync(string repoPath, string commit, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Success, string? ErrorMessage)> CheckoutBranchAtCommitAsync(string repoPath, string branchName, string commit, CancellationToken ct) => throw new NotImplementedException();
        public Task SetDivergenceBaseBranchAsync(string repoPath, string? divergenceBaseBranch, CancellationToken ct) => throw new NotImplementedException();
        public Task<(bool Success, bool Committed, string? ErrorMessage)> StageAndCommitAsync(string repoPath, IReadOnlyList<string> pathsToStage, string commitMessage, CancellationToken ct, bool skipHooks = false) => throw new NotImplementedException();
        public Task<GitCloneResult> CloneIntoAsync(string targetDir, string cloneUrl, string? bearerToken, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> InitAsync(string repoPath, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> AddRemoteAsync(string repoPath, string name, string url, CancellationToken ct) => throw new NotSupportedException();
        public Task<string?> GetRemoteDefaultBranchAsync(string repoPath, string? bearerToken, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RepairOriginHeadAsync(string repoPath, string? bearerToken, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Success, bool RefusedByGit, string? Error)> CheckoutTrackingAsync(string repoPath, string branch, CancellationToken ct) => throw new NotSupportedException();
        public Task<KeepFilesCheckoutResult> CheckoutTrackingKeepingFilesAsync(string repoPath, string branch, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Success, string? Error)> SetUnbornHeadAsync(string repoPath, string branch, CancellationToken ct) => throw new NotSupportedException();
        public Task<(bool Success, string? ErrorMessage)> ResetToRemoteAsync(string repoPath, string branchName, bool keepChanges, CancellationToken ct) => throw new NotImplementedException();
        public Task WriteSyncHooksAsync(string repoPath, int workspaceId, int repositoryId, CancellationToken ct) => throw new NotImplementedException();
        public Task<GrayMoon.Worker.Models.SyncHookRemovalTarget> ResolveSyncHookRemovalAsync(string repoPath, CancellationToken ct) => throw new NotImplementedException();
        public GrayMoon.Worker.Models.SyncHookRemovalResult RemoveSyncHooks(GrayMoon.Worker.Models.SyncHookRemovalTarget target) => throw new NotImplementedException();
    }
}
