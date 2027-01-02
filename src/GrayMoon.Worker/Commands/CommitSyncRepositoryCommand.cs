using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

public sealed class CommitSyncRepositoryCommand(
    IGitService git,
    GitRemoteIntegrateService remoteIntegrate,
    IRepositoryStateProbe stateProbe,
    IRepositoryVersionProviderFactory versionProviderFactory) : ICommandHandler<CommitSyncRepositoryRequest, CommitSyncRepositoryResponse>
{
    public async Task<CommitSyncRepositoryResponse> ExecuteAsync(CommitSyncRepositoryRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ExecuteCoreAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new CommitSyncRepositoryResponse
            {
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private async Task<CommitSyncRepositoryResponse> ExecuteCoreAsync(CommitSyncRepositoryRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");
        var bearerToken = request.BearerToken;

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(request.WorkspaceRoot!, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        if (!Directory.Exists(repoPath))
        {
            return new CommitSyncRepositoryResponse
            {
                Success = false,
                ErrorMessage = "Repository not found"
            };
        }

        await git.SetDivergenceBaseBranchAsync(repoPath, request.DivergenceBaseBranch, cancellationToken);

        var integrate = request.PullOnly
            ? await remoteIntegrate.IntegratePullOnlyAsync(repoPath, bearerToken, cancellationToken)
            : await remoteIntegrate.IntegrateAsync(repoPath, bearerToken, cancellationToken);
        if (!integrate.Success)
        {
            if (string.IsNullOrWhiteSpace(integrate.Branch))
            {
                return new CommitSyncRepositoryResponse
                {
                    Success = false,
                    MergeConflict = integrate.MergeConflict,
                    OperationInProgress = integrate.OperationInProgress,
                    NotOnBranch = integrate.NotOnBranch,
                    FetchFailed = integrate.FetchFailed,
                    Version = await ResolveVersionAsync(repoPath, request, cancellationToken),
                    ErrorMessage = integrate.ErrorMessage
                };
            }

            CommitSyncRepositoryResponse refused;
            try
            {
                refused = await BuildStateResponseAsync(repoPath, request, integrate.Branch, success: false, integrate.MergeConflict, integrate.ErrorMessage, cancellationToken);
            }
            catch (OperationCanceledException) when (integrate.MergeAbortFailed)
            {
                // The merge is still open, and only this response says so. It goes out without the state, which was not read.
                refused = new CommitSyncRepositoryResponse
                {
                    Success = false,
                    MergeConflict = integrate.MergeConflict,
                    Branch = integrate.Branch,
                    ErrorMessage = integrate.ErrorMessage
                };
            }

            refused.ConflictedPaths = integrate.ConflictedPaths.Count > 0 ? [.. integrate.ConflictedPaths] : null;
            refused.LocalChangesBlockPull = integrate.LocalChangesBlockPull;
            refused.HasLocalCommits = integrate.HasLocalCommits;
            refused.OperationInProgress = integrate.OperationInProgress;
            refused.MergeAbortFailed = integrate.MergeAbortFailed;
            refused.MergeLeftOpenIn = integrate.MergeAbortFailed ? repoPath : null;
            return refused;
        }

        var branch = integrate.Branch!;
        var outgoing = integrate.Outgoing;

        // A read-only repository is never pushed, whatever its counts say; neither is a pull that asked not to push.
        if (request.PullOnly || request.SkipPush)
            return await BuildStateResponseAsync(repoPath, request, branch, success: true, mergeConflict: false, errorMessage: null, cancellationToken);

        if (!outgoing.HasValue || outgoing.Value <= 0)
            return await BuildStateResponseAsync(repoPath, request, branch, success: true, mergeConflict: false, errorMessage: null, cancellationToken);

        var (pushSuccess, pushError) = await git.PushAsync(repoPath, branch, bearerToken, setTracking: false, ct: cancellationToken);
        if (!pushSuccess)
            return await BuildStateResponseAsync(repoPath, request, branch, success: false, mergeConflict: false, pushError ?? "Push failed", cancellationToken, filesChanged: integrate.Pulled);

        return await BuildStateResponseAsync(repoPath, request, branch, success: true, mergeConflict: false, errorMessage: null, cancellationToken);
    }

    /// <summary>
    /// Reports the state the repository is left in. A pull moves the branch, so it changes the comparison
    /// against the default branch just as much as the one against the upstream; reporting only outgoing and
    /// incoming left the ahead/behind badge showing pre-pull numbers until something else refreshed it.
    /// A successful pull also changes the project files, and it runs with hooks off, so no merge hook reports
    /// them: the projects are scanned here (when the Workspace discovers projects) for the App's dependency state.
    /// So they are after a push that failed when the pull before it took commits (<paramref name="filesChanged"/>).
    /// </summary>
    private async Task<CommitSyncRepositoryResponse> BuildStateResponseAsync(
        string repoPath,
        CommitSyncRepositoryRequest request,
        string branch,
        bool success,
        bool mergeConflict,
        string? errorMessage,
        CancellationToken cancellationToken,
        bool filesChanged = false)
    {
        var (state, _) = await stateProbe.CaptureAsync(repoPath, new RepositoryStateProbeOptions
        {
            IncludeGitVersion = true,
            IncludeProjects = success || filesChanged,
            BranchNameOverride = branch,
            ErrorMessage = errorMessage,
            Capabilities = request.Capabilities
        }, cancellationToken);

        return new CommitSyncRepositoryResponse
        {
            Success = success,
            MergeConflict = mergeConflict,
            Version = state.GitVersion ?? "-",
            Branch = state.BranchName ?? branch,
            OutgoingCommits = state.OutgoingCommits,
            IncomingCommits = state.IncomingCommits,
            DefaultBranchBehind = state.DefaultBranchBehind,
            DefaultBranchAhead = state.DefaultBranchAhead,
            HasUpstream = state.HasUpstream,
            ErrorMessage = errorMessage,
            Commit = state.HeadCommit,
            State = state
        };
    }

    private async Task<string> ResolveVersionAsync(string repoPath, CommitSyncRepositoryRequest request, CancellationToken cancellationToken)
    {
        var versionResult = await versionProviderFactory
            .Create(request.EffectiveCapabilities)
            .GetVersionAsync(repoPath, RepositoryVersionOptions.Default, cancellationToken);
        return versionResult.VersionOrPlaceholder;
    }
}

