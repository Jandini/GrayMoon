using GrayMoon.Abstractions.Worker;
using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Publishes the name of a local branch on <c>origin</c>, and nothing else: the branch is created there at a commit
/// <c>origin</c> already has, so no commit is uploaded, and only while <c>origin</c> has no branch of that name.
/// Create Feature inspects the parent branch of every repository first (<c>publish: false</c>, which fetches) and
/// publishes afterwards, with the commit it inspected.
/// </summary>
public sealed class PublishBranchNameCommand(IGitService git, IGitRepositoryReader reader, IWorkerTokenProvider tokenProvider)
    : ICommandHandler<PublishBranchNameRequest, PublishBranchNameResponse>
{
    public async Task<PublishBranchNameResponse> ExecuteAsync(PublishBranchNameRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var repositoryName = request.RepositoryName ?? throw new ArgumentException("repositoryName required");
        var branchName = request.BranchName?.Trim() ?? throw new ArgumentException("branchName required");
        var expectedSha = request.ExpectedSha?.Trim() ?? throw new ArgumentException("expectedSha required");

        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(request.WorkspaceRoot!, workspaceName);
        var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repositoryName, request.WorkspaceRepositoryName);

        if (!Directory.Exists(repoPath))
            return Refused(PublishBranchNameVerdicts.Failed, "Repository not found");
        if (!GitRefArgument.IsSafe(branchName))
            return Refused(PublishBranchNameVerdicts.Failed, GitRefArgument.NotValidMessage(branchName));
        if (!GitRefArgument.IsFullCommitId(expectedSha))
            return Refused(PublishBranchNameVerdicts.Failed, "The expected commit is not a full commit id.");

        if (string.IsNullOrWhiteSpace(await reader.GetRemoteOriginUrlAsync(repoPath, cancellationToken)))
            return Answered(PublishBranchNameVerdicts.NoRemote);

        var currentSha = await reader.RevParseAsync(repoPath, $"refs/heads/{branchName}", cancellationToken);
        if (!string.Equals(currentSha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            return Refused(PublishBranchNameVerdicts.Moved, currentSha is null
                ? $"The local branch '{branchName}' could not be read."
                : $"The local branch '{branchName}' is at another commit than the one that was checked.");
        }

        var token = request.RepositoryId > 0
            ? await tokenProvider.GetTokenForRepositoryAsync(request.RepositoryId, cancellationToken)
            : null;
        if (token == null)
            return Refused(PublishBranchNameVerdicts.Failed, "Connector token not available.");

        if (!request.Publish)
        {
            // The hooks stay on: other branches this fetch adds or prunes reach the App through them.
            var (fetched, fetchError) = await git.FetchAsync(repoPath, includeTags: false, token, cancellationToken);
            if (!fetched)
                return Refused(PublishBranchNameVerdicts.Failed, fetchError ?? "Git fetch failed.");

            if (await reader.RefExistsAsync(repoPath, $"refs/remotes/origin/{branchName}", cancellationToken))
                return Answered(PublishBranchNameVerdicts.AlreadyOnRemote);

            // A clone whose fetch refspec leaves the branch out never gets that ref, so origin itself is asked.
            var (onOrigin, askError) = await git.IsBranchOnOriginAsync(repoPath, branchName, token, cancellationToken);
            if (onOrigin is null)
                return Refused(PublishBranchNameVerdicts.Failed, askError ?? "Could not ask origin for the branch.");
            if (onOrigin.Value)
                return Answered(PublishBranchNameVerdicts.AlreadyOnRemote);
        }

        // Counted again before the push, against the refs/remotes/origin refs this clone has at that moment. Only the
        // inspection fetches, so a branch deleted on origin since then still counts as having its commits.
        var unpushed = await reader.CountCommitsNotOnOriginAsync(repoPath, expectedSha, cancellationToken);
        if (unpushed is null)
            return Refused(PublishBranchNameVerdicts.Failed, "Could not tell which commits are on origin.");
        if (unpushed > 0)
        {
            var response = Refused(
                PublishBranchNameVerdicts.UnpushedCommits,
                $"The branch '{branchName}' has {unpushed} {(unpushed == 1 ? "commit" : "commits")} that no branch on origin has.");
            response.UnpushedCommits = unpushed;
            return response;
        }

        if (!request.Publish)
            return Answered(PublishBranchNameVerdicts.NeedsPublication);

        var (verdict, pushError) = await git.PublishBranchNameAsync(repoPath, branchName, expectedSha, token, cancellationToken);
        return verdict is PublishBranchNameVerdicts.Published or PublishBranchNameVerdicts.AlreadyOnRemote
            ? Answered(verdict)
            : Refused(verdict, pushError ?? "Git push failed.");
    }

    private static PublishBranchNameResponse Answered(string verdict) => new() { Success = true, Verdict = verdict };

    private static PublishBranchNameResponse Refused(string verdict, string message) =>
        new() { Success = false, Verdict = verdict, ErrorMessage = message };
}
