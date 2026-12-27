using GrayMoon.Worker.Abstractions;
using GrayMoon.Worker.Jobs.Requests;
using GrayMoon.Worker.Jobs.Response;
using Microsoft.Extensions.Logging;
using GrayMoon.Worker.Services;

namespace GrayMoon.Worker.Commands;

/// <summary>
/// Batch read of HEAD (commit, branch, checked-out tag) for the requested repository names under a workspace: one
/// git process per repository, two when it is detached.
/// When <see cref="GetHeadCommitsRequest.CollisionBranchName"/> is set, also reports existing local/remote-tracking refs with that name
/// for repositories that are not on a tag, and for those on a branch whether the repository has an origin and origin has that branch.
/// The refs come from one listing, and origin is read from the configuration in-process.
/// </summary>
public sealed class GetHeadCommitsCommand(IGitRepositoryReader reader, ILogger<GetHeadCommitsCommand> logger)
    : ICommandHandler<GetHeadCommitsRequest, GetHeadCommitsResponse>
{
    private const int DefaultMaxConcurrent = 8;

    public async Task<GetHeadCommitsResponse> ExecuteAsync(GetHeadCommitsRequest request, CancellationToken cancellationToken = default)
    {
        var workspaceName = request.WorkspaceName ?? throw new ArgumentException("workspaceName required");
        var names = request.RepositoryNames?
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
        if (names.Count == 0)
        {
            return new GetHeadCommitsResponse
            {
                Commits = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Branches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                BranchCollisions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase),
            };
        }

        var collisionBranch = string.IsNullOrWhiteSpace(request.CollisionBranchName) ? null : request.CollisionBranchName.Trim();
        var workspacePath = WorkerRepositoryPaths.GetWorkspacePath(request.WorkspaceRoot!, workspaceName);
        var commits = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var branches = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var tags = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var collisions = new System.Collections.Concurrent.ConcurrentDictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var hasOrigin = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var trackedOnOrigin = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        using var semaphore = new SemaphoreSlim(DefaultMaxConcurrent);
        var totalStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var slowestMs = 0L;
        string? slowestRepo = null;
        // Summed over all repositories, per step, so the log shows what one git call costs on this machine
        // (2026-11-25: 1.4 s per git process with nothing else running; four processes per repository made this
        // command 51 s for 40 repositories, which is why HEAD is one read now).
        long headMs = 0, collisionMs = 0;
        await Task.WhenAll(names.Select(async repoName =>
        {
            await semaphore.WaitAsync(cancellationToken);
            var repoStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                var repoPath = WorkerRepositoryPaths.Resolve(workspacePath, repoName, request.WorkspaceRepositoryName);
                var stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                var head = await reader.GetHeadStateAsync(repoPath, cancellationToken);
                Interlocked.Add(ref headMs, ElapsedMs(ref stepStartedAt));
                if (head.Commit != null)
                    commits[repoName] = head.Commit;
                else
                    logger.LogWarning(
                        "GetHeadCommits: could not resolve HEAD for repository {RepositoryName} under {WorkspacePath} (missing, unborn, or git failed).",
                        repoName, workspacePath);

                if (head.Branch != null)
                    branches[repoName] = head.Branch;

                var tag = head.Tag;
                if (tag != null)
                    tags[repoName] = tag;

                if (collisionBranch != null && tag == null)
                {
                    var refs = await reader.ReadFeatureStartRefsAsync(repoPath, collisionBranch, head.Branch, cancellationToken);
                    if (refs.Collisions.Count > 0)
                        collisions[repoName] = refs.Collisions.ToList();
                    if (head.Branch != null)
                    {
                        trackedOnOrigin[repoName] = refs.CurrentBranchTrackedOnOrigin;
                        hasOrigin[repoName] = refs.CurrentBranchTrackedOnOrigin
                            || !string.IsNullOrWhiteSpace(await reader.GetRemoteOriginUrlAsync(repoPath, cancellationToken));
                    }
                    Interlocked.Add(ref collisionMs, ElapsedMs(ref stepStartedAt));
                }
            }
            finally
            {
                var repoMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(repoStartedAt).TotalMilliseconds;
                lock (semaphore)
                {
                    if (repoMs > slowestMs)
                    {
                        slowestMs = repoMs;
                        slowestRepo = repoName;
                    }
                }

                semaphore.Release();
            }
        }));

        logger.LogInformation(
            "GetHeadCommits timing. Repositories={Count} MaxConcurrent={MaxConcurrent} TotalMs={TotalMs} SlowestRepository={SlowestRepository} SlowestMs={SlowestMs} "
            + "SumHeadMs={SumHeadMs} SumCollisionMs={SumCollisionMs}",
            names.Count, DefaultMaxConcurrent, (long)System.Diagnostics.Stopwatch.GetElapsedTime(totalStartedAt).TotalMilliseconds, slowestRepo, slowestMs,
            headMs, collisionMs);

        return new GetHeadCommitsResponse
        {
            Commits = new Dictionary<string, string>(commits, StringComparer.OrdinalIgnoreCase),
            Branches = new Dictionary<string, string>(branches, StringComparer.OrdinalIgnoreCase),
            Tags = new Dictionary<string, string>(tags, StringComparer.OrdinalIgnoreCase),
            BranchCollisions = new Dictionary<string, List<string>>(collisions, StringComparer.OrdinalIgnoreCase),
            HasOrigin = new Dictionary<string, bool>(hasOrigin, StringComparer.OrdinalIgnoreCase),
            BranchTrackedOnOrigin = new Dictionary<string, bool>(trackedOnOrigin, StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>Milliseconds since <paramref name="startedAt"/>, which is then moved to now for the next step.</summary>
    private static long ElapsedMs(ref long startedAt)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var elapsed = (long)System.Diagnostics.Stopwatch.GetElapsedTime(startedAt, now).TotalMilliseconds;
        startedAt = now;
        return elapsed;
    }
}
