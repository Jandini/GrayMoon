using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Ai;
using GrayMoon.Application.Features;
using GrayMoon.Common.Ai;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// The evidence view of <c>gm_workspace_status</c>: what a commit of the context would contain, small enough to write the
/// commit messages from. For each repository it gives the totals and the most telling files with their line counts, ranked
/// by the collector GrayMoon's own commit messages use; it never gives code. The repositories and the mode are the ones
/// <c>gm_changes_commit</c> would take (<see cref="ChangesCommitTool.MayCommit"/>, <see cref="ChangesCommitTool.ModeOf"/>,
/// <see cref="ChangesCommitTool.IsTarget"/>). It always reads local Git first, so it never describes an older state.
/// </summary>
public sealed class McpEvidenceView(
    McpWorkspaceAccess access, McpContextReads reads, McpLocalScan scan, IServiceScopeFactory scopeFactory)
{
    public const int MaxFilesPerRepository = 30;

    /// <summary>Files listed in all repositories together.</summary>
    public const int MaxFiles = 600;

    /// <summary>Files listed per repository: 30 up to 20 repositories, then fewer, never under 3. The rest is counted.</summary>
    public static int FilesFor(int repositories) => Math.Clamp(MaxFiles / Math.Max(1, repositories), 3, MaxFilesPerRepository);

    private sealed record Named(int Id, string Name);

    private sealed record LeftOut(int Id, string Name, string Reason);

    public async Task<CallToolResult> ReadAsync(McpContextRef context, List<int>? repositoryIds, CancellationToken cancellationToken)
    {
        if (repositoryIds is not null)
        {
            var known = (await reads.LoadAsync(context, repositoryIds, cancellationToken)).Select(r => r.RepositoryId).ToHashSet();
            var notFound = repositoryIds.Where(id => !known.Contains(id)).ToList();
            if (notFound.Count > 0)
            {
                return McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments,
                    $"Not in this context: {string.Join(", ", notFound)}.", new { repositoryIds = notFound });
            }
        }

        if (!await scan.ScanAsync(context, repositoryIds, cancellationToken))
        {
            return McpResult.Query(McpQueryState.NotReady, McpCoverage.Unknown,
                new { contextId = context.ContextId, reason = "NotScanned", nextAction = scan.UnavailableHint });
        }

        // The scan moved the context's revision.
        context = await access.GetContextAsync(context.Workspace.WorkspaceId, context.ContextId, cancellationToken) ?? context;
        var rows = await reads.LoadAsync(context, repositoryIds, cancellationToken);
        var isFeature = !context.IsWorkspace;
        var mode = ChangesCommitTool.ModeOf(null, rows.Where(r => ChangesCommitTool.MayCommit(r, isFeature)));

        var unknown = rows.Where(r => r.Changes is null || r.Changes.LastErrorCode is not null).ToList();
        var leftOut = new List<LeftOut>();
        var chosen = new List<McpRepositoryRow>();
        foreach (var row in rows.Except(unknown))
        {
            // Git commits nothing in a repository with conflicts, and the collector would refuse all of them for it.
            if (row.Changes!.ConflictCount > 0)
                leftOut.Add(new LeftOut(row.RepositoryId, row.Name, "merge conflicts"));
            else if (!ChangesCommitTool.IsTarget(mode, row))
                continue;
            else if (!ChangesCommitTool.MayCommit(row, isFeature))
                leftOut.Add(new LeftOut(row.RepositoryId, row.Name, "read only or on a tag"));
            else
                chosen.Add(row);
        }

        var coverage = unknown.Count == 0 ? McpCoverage.Complete : McpCoverage.Partial;
        var unknownNames = unknown.Count == 0 ? null : unknown.Select(r => new Named(r.RepositoryId, r.Name)).ToList();
        var left = leftOut.Count == 0 ? null : leftOut;
        if (chosen.Count == 0)
        {
            return McpResult.Query(unknown.Count == 0 ? McpQueryState.NoMatch : McpQueryState.Incomplete, coverage,
                new { contextId = context.ContextId, message = "Nothing to commit was found.", leftOut = left, unknown = unknownNames });
        }

        var maxFiles = FilesFor(chosen.Count);
        // Code is never shown, so the collector keeps only what it needs to rank the files.
        var limits = new GitEvidenceLimits { MaxInventoryFiles = maxFiles, MaxPatchBytesPerFile = 200, MaxPatchBytesPerRepository = 1_200 };
        var all = mode == WorkspaceCommitMode.All;
        await using var services = scopeFactory.CreateAsyncScope();
        var collection = await services.ServiceProvider.GetRequiredService<IWorkspaceAiGenerationOperations>().CollectEvidenceAsync(
            GitEvidenceKind.Commit, context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId),
            all ? GitCommitEvidenceMode.All : GitCommitEvidenceMode.Staged,
            chosen.Select(r => new GitEvidenceRepositoryScope { RepositoryId = r.RepositoryId }).ToList(), limits, cancellationToken);
        if (collection.Failure is { } failure)
        {
            return failure.Kind == AiGenerationErrorKind.WorkerUnavailable
                ? McpResult.Refused("WorkerUnavailable", McpNextAction.StartWorker, failure.Message)
                : McpResult.Refused("EvidenceUnavailable", McpNextAction.None, failure.Message);
        }

        return McpResult.Query(McpQueryState.Matches, coverage, new
        {
            contextId = context.ContextId,
            stateRevision = context.StateRevision,
            mode = all ? "all" : "staged",
            repositories = collection.Repositories.Select(r =>
            {
                var files = r.Files.Take(maxFiles).ToList();
                var more = r.TotalFiles - files.Count;
                return new
                {
                    repositoryId = r.RepositoryId,
                    name = r.RepositoryName,
                    totalFiles = r.TotalFiles,
                    added = r.TotalAdded,
                    deleted = r.TotalDeleted,
                    files = files.Select(f => new
                    {
                        path = EvidenceRedactor.Redact(f.Path, out _),
                        from = f.OldPath is null ? null : EvidenceRedactor.Redact(f.OldPath, out _),
                        change = f.Change,
                        added = f.Added,
                        deleted = f.Deleted,
                        binary = f.IsBinary ? true : (bool?)null,
                    }),
                    filesNotListed = more > 0 ? more : (int?)null,
                };
            }),
            leftOut = left,
            unknown = unknownNames,
        });
    }
}
