using GrayMoon.Abstractions.Worker;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Finds the parent branch and the base commit of a repository that joins an existing Feature. It creates no local branch
/// and changes no checkout. It changes two things at most: the remote-tracking ref of the one branch it fetches and, for a
/// parent branch that is only local, the name of that branch on <c>origin</c>.
/// </summary>
public sealed class ResolveFeatureBaseCommand(IGitService git, IGitRepositoryReader reader, IWorkerTokenProvider tokenProvider)
    : ICommandHandler<ResolveFeatureBaseRequest, ResolveFeatureBaseResponse>
{
    public async Task<ResolveFeatureBaseResponse> ExecuteAsync(ResolveFeatureBaseRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");
        var featureBranch = request.FeatureBranch?.Trim() ?? "";
        var candidate = string.IsNullOrWhiteSpace(request.CandidateParentBranch) ? null : request.CandidateParentBranch.Trim();

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(request.WorkspaceRoot!, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        if (!Directory.Exists(repoPath))
            return Refused(ResolveFeatureBaseRefusals.Failed, "Repository not found");
        foreach (var name in new[] { featureBranch, candidate })
        {
            if (name is not null && !GitRefArgument.IsSafe(name))
                return Refused(ResolveFeatureBaseRefusals.Failed, GitRefArgument.NotValidMessage(name));
        }

        var head = await reader.GetHeadStateAsync(repoPath, cancellationToken);
        if (head.Commit is null)
            return Refused(ResolveFeatureBaseRefusals.Failed, "The commit of the main checkout could not be read.");
        if (request.ReadOnly || head.Tag is not null)
            return new ResolveFeatureBaseResponse { Success = true, Detached = true, BaseCommit = head.Commit, SourceBranch = head.Branch, Tag = head.Tag };

        var collisions = (await reader.ReadFeatureStartRefsAsync(repoPath, featureBranch, currentBranch: null, cancellationToken)).Collisions;
        if (collisions.Count > 0)
            return Refused(ResolveFeatureBaseRefusals.Collision, $"The branch '{featureBranch}' cannot be created: {string.Join(", ", collisions)} exists.");
        // The listing above also answers "none" when git failed, and a branch that is there would be taken over.
        if ((await reader.ReadLocalBranchCommitAsync(repoPath, featureBranch, cancellationToken)).Kind != CommitReadKind.None)
            return Refused(ResolveFeatureBaseRefusals.Failed, $"Whether the branch '{featureBranch}' exists could not be read.");

        if (string.IsNullOrWhiteSpace(await reader.GetRemoteOriginUrlAsync(repoPath, cancellationToken)))
            return await FromLocalAsync(repoPath, candidate, head.Branch, cancellationToken);

        var token = request.RepositoryId > 0
            ? await tokenProvider.GetTokenForRepositoryAsync(request.RepositoryId, cancellationToken)
            : null;
        if (token is null)
            return Refused(ResolveFeatureBaseRefusals.NoToken, "No connector token is available for this repository. Check its connector in GrayMoon.");

        if (candidate is not null)
        {
            var fetched = await FromOriginAsync(repoPath, candidate, token, cancellationToken);
            if (fetched is not null)
                return fetched;

            var local = await reader.ReadLocalBranchCommitAsync(repoPath, candidate, cancellationToken);
            if (local.Kind == CommitReadKind.NotReadable)
                return BranchNotReadable(candidate, local);
            if (local.Kind == CommitReadKind.Commit && request.CannotBePushed)
                return new ResolveFeatureBaseResponse { Success = true, ParentBranch = candidate, BaseCommit = local.Sha, ParentNotPublished = true };
            if (local.Kind == CommitReadKind.Commit)
                return await PublishAsync(repoPath, candidate, local.Sha!, request.PublishParentBranch, token, cancellationToken);
        }

        return await FromDefaultBranchAsync(repoPath, token, cancellationToken);
    }

    /// <summary>Nothing to fetch from and nothing to publish to: the tip of the local parent branch.</summary>
    private async Task<ResolveFeatureBaseResponse> FromLocalAsync(string repoPath, string? candidate, string? currentBranch, CancellationToken ct)
    {
        // Without origin git records no default branch. The usual names come first, then what is checked out.
        string?[] branches = [candidate, "main", "master", currentBranch];
        for (var i = 0; i < branches.Length; i++)
        {
            var branch = branches[i];
            if (branch is null)
                continue;

            var local = await reader.ReadLocalBranchCommitAsync(repoPath, branch, ct);
            if (local.Kind == CommitReadKind.NotReadable)
                return BranchNotReadable(branch, local);
            if (local.Kind == CommitReadKind.Commit)
            {
                return new ResolveFeatureBaseResponse
                {
                    Success = true,
                    ParentBranch = branch,
                    BaseCommit = local.Sha,
                    UsedDefaultBranch = i is 1 or 2,
                    UsedCheckedOutBranch = i == 3,
                };
            }
        }

        return Refused(ResolveFeatureBaseRefusals.Failed, "The repository has no origin, and no parent branch was found in it.");
    }

    private async Task<ResolveFeatureBaseResponse> FromDefaultBranchAsync(string repoPath, string token, CancellationToken ct)
    {
        var known = await reader.GetDefaultBranchNameAsync(repoPath, ct);
        var response = known is null ? null : await FromOriginAsync(repoPath, known, token, ct);
        if (response is null)
        {
            // Not known here, or renamed on origin since.
            var asked = await git.GetRemoteDefaultBranchAsync(repoPath, token, ct);
            response = asked is null || asked == known ? null : await FromOriginAsync(repoPath, asked, token, ct);
        }

        if (response is null)
            return Refused(ResolveFeatureBaseRefusals.FetchFailed, "The default branch of origin could not be found.");

        response.UsedDefaultBranch = response.Success;
        return response;
    }

    /// <summary>The tip of <paramref name="branch"/> on origin after a fetch of that one branch, or null when origin does not have it.</summary>
    private async Task<ResolveFeatureBaseResponse?> FromOriginAsync(string repoPath, string branch, string token, CancellationToken ct)
    {
        var (onOrigin, error) = await git.FetchBranchAsync(repoPath, branch, token, ct);
        if (onOrigin is null)
            return Refused(ResolveFeatureBaseRefusals.FetchFailed, error ?? "Git fetch failed.");
        if (!onOrigin.Value)
            return null;

        var remoteRef = $"refs/remotes/origin/{branch}";
        var tip = await reader.RevParseAsync(repoPath, remoteRef, ct);
        if (!GitRefArgument.IsFullCommitId(tip))
            return Refused(ResolveFeatureBaseRefusals.Failed, $"The fetched branch '{branch}' could not be read.");

        var local = await reader.ReadLocalBranchCommitAsync(repoPath, branch, ct);
        if (local.Kind == CommitReadKind.NotReadable)
            return BranchNotReadable(branch, local);
        int? localOnly = 0;
        if (local.Kind == CommitReadKind.Commit)
            localOnly = await reader.CountCommitsNotOnRefAsync(repoPath, local.Sha!, remoteRef, ct);
        if (localOnly is null)
            return Refused(ResolveFeatureBaseRefusals.Failed, $"Could not tell which commits of '{branch}' are on origin.");

        return new ResolveFeatureBaseResponse
        {
            Success = true,
            ParentBranch = branch,
            BaseCommit = tip,
            ParentOnOrigin = true,
            LocalOnlyCommits = localOnly > 0 ? localOnly : null,
        };
    }

    /// <summary>The rules of <see cref="PublishBranchNameCommand"/>: only the name is published, never a commit.</summary>
    private async Task<ResolveFeatureBaseResponse> PublishAsync(string repoPath, string branch, string sha, bool consent, string token, CancellationToken ct)
    {
        // Origin just said that it does not have the branch, so a ref that is still here for it proves nothing.
        var unpushed = await reader.CountCommitsNotOnOriginAsync(repoPath, sha, ct, exceptBranch: branch);
        if (unpushed is null)
            return Refused(ResolveFeatureBaseRefusals.Failed, "Could not tell which commits are on origin.");
        if (unpushed > 0)
        {
            return Refused(
                ResolveFeatureBaseRefusals.UnpushedCommits,
                $"The branch '{branch}' is not on origin and has {unpushed} {(unpushed == 1 ? "commit" : "commits")} that no branch on origin has.");
        }

        if (!consent)
            return Refused(ResolveFeatureBaseRefusals.PublicationRequired, $"The branch '{branch}' is not on origin and has to be published first.");

        var (verdict, error) = await git.PublishBranchNameAsync(repoPath, branch, sha, token, ct);
        if (verdict is not (PublishBranchNameVerdicts.Published or PublishBranchNameVerdicts.AlreadyOnRemote))
            return Refused(ResolveFeatureBaseRefusals.Failed, error ?? "Git push failed.");

        return new ResolveFeatureBaseResponse
        {
            Success = true,
            ParentBranch = branch,
            BaseCommit = sha,
            ParentOnOrigin = true,
            Published = verdict == PublishBranchNameVerdicts.Published,
        };
    }

    private static ResolveFeatureBaseResponse BranchNotReadable(string branch, CommitRead read) =>
        Refused(ResolveFeatureBaseRefusals.Failed, $"The local branch '{branch}' could not be read.{(read.Error is null ? "" : $" {read.Error}")}");

    private static ResolveFeatureBaseResponse Refused(string refusal, string message) =>
        new() { Success = false, Refusal = refusal, ErrorMessage = message };
}
