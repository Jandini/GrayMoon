using GrayMoon.Abstractions.Worker;
using GrayMoon.App.Services.Worker;
using GrayMoon.Application.Features;
using GrayMoon.Common.Git;

namespace GrayMoon.App.Services.BranchHistory;

/// <summary>One whole answer of the Worker: the first page as the description, and the commits of all pages.</summary>
/// <param name="Request">The request the answer belongs to.</param>
/// <param name="Commits">Newest first; empty for <see cref="GitBranchHistory.NotModified"/>.</param>
public sealed record BranchHistoryAnswer(GitBranchHistoryRequest Request, GitBranchHistory History, IReadOnlyList<GitHistoryCommit> Commits);

/// <summary>
/// The history could not be read, or the answer cannot be right. The message is shown to a person; it holds no path of
/// this computer.
/// </summary>
public sealed class BranchHistoryReadException(string message) : Exception(message);

/// <summary>Reads the whole history of one checkout from the Worker, page by page, and refuses an answer that is not complete.</summary>
public sealed class BranchHistoryWorkerClient(IWorkerBridge workerBridge)
{
    private const int MaxBranchAttempts = 3;

    public bool IsAvailable => workerBridge.GetUnavailableReason() is null;

    /// <param name="branch">The branch that is probably checked out.</param>
    /// <param name="requestFor">
    /// The request for a checked-out branch (null: detached). What was recorded about a branch may only be used for that
    /// branch, and only the answer says which one is checked out: when it is another one, the question is asked again.
    /// </param>
    /// <exception cref="BranchHistoryReadException">The read failed.</exception>
    public async Task<BranchHistoryAnswer> ReadAsync(
        WorkerWorkspaceArgs workspace, string repositoryName, string? branch, Func<string?, GitBranchHistoryRequest> requestFor, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxBranchAttempts; attempt++)
        {
            var request = requestFor(branch);
            var history = await SendAsync(workspace, repositoryName, request, cancellationToken);
            if (history.Coverage is GitHistoryCoverage.Deferred or GitHistoryCoverage.Unavailable)
                return new BranchHistoryAnswer(request, history, []);

            if (history.BranchName != branch && requestFor(history.BranchName) != request)
            {
                branch = history.BranchName;
                continue;
            }

            if (history.RangeKey.Length == 0)
                throw Incomplete();
            if (history.NotModified)
            {
                return history.RangeKey == request.KnownRangeKey
                    ? new BranchHistoryAnswer(request, history, [])
                    : throw Incomplete();
            }

            var commits = await ReadCommitsAsync(workspace, repositoryName, history, cancellationToken);
            RequireComplete(history, commits);
            return new BranchHistoryAnswer(request, history, commits);
        }

        throw new BranchHistoryReadException("Another branch was checked out while the history was read.");
    }

    private async Task<List<GitHistoryCommit>> ReadCommitsAsync(
        WorkerWorkspaceArgs workspace, string repositoryName, GitBranchHistory first, CancellationToken cancellationToken)
    {
        var commits = new List<GitHistoryCommit>();
        var openFiles = new List<GitRevisionFileChange>();
        var page = first;
        while (true)
        {
            foreach (var commit in page.Commits)
            {
                // The rest of the files of the commit the page before ended with, or the next commit.
                var continues = commits.Count > 0 && commits[^1].FilesContinue;
                if (continues != (commits.Count > 0 && commits[^1].Sha == commit.Sha))
                    throw Incomplete();
                if (!continues)
                {
                    commits.Add(commit);
                    if (!commit.FilesContinue)
                        continue;
                    openFiles = [.. commit.Files];
                }
                else
                {
                    openFiles.AddRange(commit.Files);
                    commits[^1] = commits[^1] with { Files = openFiles, FilesContinue = commit.FilesContinue };
                }
            }

            if (page.Next is not { } next)
                return commits;

            var previous = page;
            page = await SendAsync(workspace, repositoryName, new GitBranchHistoryRequest { Continuation = next }, cancellationToken);
            if (page.RangeKey != first.RangeKey || page.Commits.Count == 0)
                throw Incomplete();
            if (page.Next is { } following
                && (following.SkipCommits, following.SkipFiles).CompareTo((previous.Next!.SkipCommits, previous.Next.SkipFiles)) <= 0)
                throw Incomplete();
        }
    }

    /// <summary>
    /// No commits is a valid answer only when it says so itself. Anything else would delete a stored history because
    /// something went wrong.
    /// </summary>
    private static void RequireComplete(GitBranchHistory history, List<GitHistoryCommit> commits)
    {
        var expectsCommits = history.RangePolicy != GitHistoryRangePolicy.None
            && (history.HeadSha is null || !history.ExcludedShas.Contains(history.HeadSha));
        var isExplainedNone = history.RangePolicy != GitHistoryRangePolicy.None
            || history.Coverage is GitHistoryCoverage.InParent or GitHistoryCoverage.ParentMissing or GitHistoryCoverage.Detached or GitHistoryCoverage.Unborn;
        if (!isExplainedNone
            || expectsCommits != commits.Any(c => c.Sha == history.HeadSha)
            || (!expectsCommits && commits.Count > 0)
            || (commits.Count > 0 && commits[^1].FilesContinue)
            || commits.DistinctBy(c => c.Sha).Count() != commits.Count)
            throw Incomplete();
    }

    private async Task<GitBranchHistory> SendAsync(
        WorkerWorkspaceArgs workspace, string repositoryName, GitBranchHistoryRequest range, CancellationToken cancellationToken)
    {
        var response = await workerBridge.SendCommandAsync(
            WorkerHubMethods.GetGitBranchHistory,
            new
            {
                workspaceRoot = workspace.WorkspaceRoot,
                workspaceName = workspace.WorkspaceFolderName,
                workspaceRepositoryName = workspace.WorkspaceRepositoryName,
                repositoryName,
                range,
            },
            cancellationToken);
        if (!response.Success)
            throw new BranchHistoryReadException(response.Error ?? "The Worker could not read the history.");

        var result = WorkerResponseJson.DeserializeWorkerResponse<HistoryResult>(response.Data);
        return result switch
        {
            { Success: false } => throw new BranchHistoryReadException(result.ErrorMessage ?? "The Worker could not read the history."),
            { History: { } history } => history,
            _ => throw Incomplete(),
        };
    }

    private static BranchHistoryReadException Incomplete() => new("The Worker returned an incomplete history.");

    private sealed class HistoryResult
    {
        public bool Success { get; set; }
        public string? ErrorMessage { get; set; }
        public GitBranchHistory? History { get; set; }
    }
}
