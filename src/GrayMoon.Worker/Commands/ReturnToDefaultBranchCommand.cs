using GrayMoon.Abstractions.Notifications;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using Microsoft.Extensions.Logging;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

public sealed class ReturnToDefaultBranchCommand(IGitService git, IGitRepositoryReader reader, IRepositoryStateProbe stateProbe, ILogger<ReturnToDefaultBranchCommand> logger) : ICommandHandler<ReturnToDefaultBranchRequest, ReturnToDefaultBranchResponse>
{
    public async Task<ReturnToDefaultBranchResponse> ExecuteAsync(ReturnToDefaultBranchRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");
        var currentBranchName = request.CurrentBranchName ?? throw new ArgumentException("currentBranchName required");

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(request.WorkspaceRoot!, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        if (!Directory.Exists(repoPath))
        {
            return new ReturnToDefaultBranchResponse
            {
                Success = false,
                ErrorMessage = "Repository not found"
            };
        }

        // Resolve default branch name first (needed for safety check before remote delete)
        var defaultBranch = await reader.GetDefaultBranchNameAsync(repoPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(defaultBranch))
        {
            return new ReturnToDefaultBranchResponse
            {
                Success = false,
                ErrorMessage = "Could not determine default branch"
            };
        }

        // If the user confirmed remote branch deletion, delete it before fetch so --prune removes the tracking ref.
        // Skip hooks: a delete is still a push, so the pre-push hook would queue a PushHookSync for the branch
        // this flow is about to abandon. That job polls for a couple of seconds and then reports counts for the
        // deleted branch, landing after this command's own authoritative snapshot and overwriting it.
        // A failed delete does not stop the return, but it is reported in the response: the caller asked for the
        // branch to go, so it must learn that it is still there.
        string? remoteBranchDeleteError = null;
        string? localBranchDeleteError = null;
        if (request.DeleteRemoteBranch && !string.Equals(currentBranchName, defaultBranch, StringComparison.OrdinalIgnoreCase))
        {
            var (remoteDeleteOk, remoteDeleteErr) = await git.DeleteBranchAsync(repoPath, currentBranchName, isRemote: true, force: false, cancellationToken, skipHooks: true, bearerToken: request.BearerToken);
            if (!remoteDeleteOk)
            {
                remoteBranchDeleteError = string.IsNullOrWhiteSpace(remoteDeleteErr) ? "Failed to delete the remote branch" : remoteDeleteErr;
                logger.LogWarning("Remote branch delete failed for {Branch} in {RepoPath}: {Error}", currentBranchName, repoPath, remoteDeleteErr);
            }
        }

        // Fetch to update remote-tracking refs and prune deleted remote branches
        var (fetchSuccess, fetchError) = await git.FetchAsync(repoPath, includeTags: true, request.BearerToken, cancellationToken);
        if (!fetchSuccess)
        {
            return new ReturnToDefaultBranchResponse
            {
                Success = false,
                ErrorMessage = fetchError ?? "Failed to fetch from origin"
            };
        }

        // Checkout default branch without firing post-checkout hook (orchestrated fetch/pull follows).
        var (checkoutSuccess, checkoutError) = await git.CheckoutBranchAsync(repoPath, defaultBranch, cancellationToken, skipHooks: true);
        if (!checkoutSuccess)
        {
            return new ReturnToDefaultBranchResponse
            {
                Success = false,
                ErrorMessage = checkoutError ?? "Failed to checkout default branch"
            };
        }

        // Delete the old branch (only if it's not the same as default)
        if (currentBranchName != defaultBranch)
        {
            // Force delete (-D) only when PR is merged (set by App from current PR status). Otherwise use -d so we only delete if merged locally.
            var (localDeleteOk, localDeleteErr) = await git.DeleteBranchAsync(repoPath, currentBranchName, isRemote: false, force: request.ForceDeleteLocalBranch, cancellationToken);
            if (!localDeleteOk)
            {
                localBranchDeleteError = string.IsNullOrWhiteSpace(localDeleteErr) ? "Failed to delete the local branch" : localDeleteErr;
                logger.LogWarning("Local branch delete failed for {Branch} in {RepoPath}: {Error}", currentBranchName, repoPath, localDeleteErr);
            }
        }

        // Always pull after switching to default so local is up to date. Skip hooks: this orchestrated
        // flow recomputes and returns commit counts/version itself below, so a hook-triggered NotifyJob
        // racing (and, under multi-repo sync, queuing well behind) this authoritative write would just
        // clobber it later with a redundant recompute.
        var pull = await git.PullAsync(repoPath, defaultBranch, request.BearerToken, cancellationToken, skipHooks: true);
        if (pull.MergeAbortFailed)
            return MergeStillOpen(pull.ErrorMessage);

        if (!pull.Success)
        {
            // The checkout above already moved HEAD and ran with hooks off, so nothing else reports where the
            // repository is now. The failure carries that state; the App stores it and still reports the failure.
            RepositoryStateSnapshot failedPullState;
            try
            {
                (failedPullState, _) = await stateProbe.CaptureAsync(repoPath, new RepositoryStateProbeOptions
                {
                    IncludeGitVersion = true,
                    IncludeBranchLists = true,
                    Capabilities = request.Capabilities
                }, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException ex) when (pull.OpenMerge is not null && ex is not PathUnderRemovalException)
            {
                // A conflict that is reported stays open for the user. Cancelled, nothing reports it, so it is undone,
                // unless somebody has opened another merge since the pull returned.
                var (aborted, abortError) = await git.AbortMergeAsync(repoPath, pull.OpenMerge.Value, CancellationToken.None);
                if (!aborted)
                    return MergeStillOpen(abortError);
                throw;
            }

            return new ReturnToDefaultBranchResponse
            {
                Success = false,
                ErrorMessage = pull.ErrorMessage ?? (pull.MergeConflict ? "Merge conflict after pull." : "Failed to pull after switching to default branch"),
                State = failedPullState,
                CurrentBranch = defaultBranch,
                DefaultBranch = defaultBranch,
                RemoteBranchDeleteError = remoteBranchDeleteError,
                LocalBranchDeleteError = localBranchDeleteError
            };
        }

        var (state, rawProjects) = await stateProbe.CaptureAsync(repoPath, new RepositoryStateProbeOptions
        {
            IncludeGitVersion = true,
            IncludeBranchLists = true,
            IncludeProjects = true,
            BranchNameOverride = defaultBranch,
            Capabilities = request.Capabilities
        }, cancellationToken);

        return new ReturnToDefaultBranchResponse
        {
            Success = true,
            CurrentBranch = state.BranchName ?? defaultBranch,
            DefaultBranch = state.DefaultBranchName ?? defaultBranch,
            LocalBranches = state.LocalBranches,
            RemoteBranches = state.RemoteBranches,
            Tags = state.Tags,
            CurrentTag = state.CheckedOutTag,
            OutgoingCommits = state.OutgoingCommits,
            IncomingCommits = state.IncomingCommits,
            HasUpstream = state.HasUpstream,
            DefaultBranchBehind = state.DefaultBranchBehind,
            DefaultBranchAhead = state.DefaultBranchAhead,
            GitVersion = state.GitVersion,
            Projects = rawProjects,
            State = state,
            RemoteBranchDeleteError = remoteBranchDeleteError,
            LocalBranchDeleteError = localBranchDeleteError
        };

        // Only for a cancelled return: the state is not read any more.
        ReturnToDefaultBranchResponse MergeStillOpen(string? message) => new()
        {
            Success = false,
            ErrorMessage = message,
            CurrentBranch = defaultBranch,
            DefaultBranch = defaultBranch,
            RemoteBranchDeleteError = remoteBranchDeleteError,
            LocalBranchDeleteError = localBranchDeleteError,
            MergeAbortFailed = true,
            MergeLeftOpenIn = repoPath
        };
    }
}
