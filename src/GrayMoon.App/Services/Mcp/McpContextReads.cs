using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Features;
using GrayMoon.App.Services.GitChanges;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

/// <summary>What GrayMoon has stored about one repository of a context. Read only from the database, never from Git.</summary>
public sealed record McpRepositoryRow(
    int RepositoryId,
    int WorkspaceRepositoryId,
    string Name,
    string? Owner,
    bool IsWorkspaceRepository,
    bool IsReadOnly,
    string? DefaultBranch,
    WorkspaceRepositoryContextState? State,
    WorkspaceGitContextRepositoryStatus? Changes,
    McpPullRequestRow? PullRequest)
{
    /// <summary>The clone URL of the repository; Create PR covers GitHub repositories only.</summary>
    public string? CloneUrl { get; init; }

    /// <summary>In a Feature, the commit its branch was created at (<see cref="WorkspaceFeatureRepository.BaseCommitSha"/>); null in the Workspace context.</summary>
    public string? BranchPointCommit { get; init; }
}

/// <summary>The stored pull request of a repository in a context.</summary>
public sealed record McpPullRequestRow(int? Number, string? State, bool? Mergeable, string? MergeableState, string? Url, DateTimeOffset? MergedAt, DateTime LastCheckedAt)
{
    /// <summary>The pull request in the upstream repository of a fork, when there is one.</summary>
    public int? ParentNumber { get; init; }

    public string? ParentState { get; init; }
}

/// <summary>
/// The stored facts of a context's repositories, for the read tools. The special Workspace context holds every linked
/// repository; a Feature holds its members, so not one that is still being added, needs repair or is being removed. A repository with no stored
/// state or no stored Git status gets null there, which every tool reports as unknown, never as clean or in sync.
/// </summary>
public sealed class McpContextReads(IDbContextFactory<AppDbContext> dbContextFactory)
{
    public async Task<IReadOnlyList<McpRepositoryRow>> LoadAsync(McpContextRef context, IReadOnlyCollection<int>? repositoryIds, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var workspaceId = context.Workspace.WorkspaceId;
        var links = db.WorkspaceRepositories.AsNoTracking().Where(l => l.WorkspaceId == workspaceId);
        if (repositoryIds is not null)
            links = links.Where(l => repositoryIds.Contains(l.RepositoryId));

        Dictionary<int, (bool IsReferenceSnapshot, string? BaseCommitSha)>? featureMembers = null;
        if (!context.IsWorkspace)
        {
            featureMembers = await FeatureMembership.MemberRows(db, new WorkspaceFeatureContextId(context.ContextId))
                .ToDictionaryAsync(r => r.WorkspaceRepositoryId, r => (r.IsReferenceSnapshot, (string?)r.BaseCommitSha), cancellationToken);
            var memberIds = featureMembers.Keys.ToList();
            links = links.Where(l => memberIds.Contains(l.WorkspaceRepositoryId));
        }

        var rows = await links
            .Select(l => new { Link = l, l.Repository!.RepositoryName, l.Repository.OrgName, l.Repository.CloneUrl })
            .ToListAsync(cancellationToken);
        var linkIds = rows.Select(r => r.Link.WorkspaceRepositoryId).ToList();

        var states = await db.WorkspaceRepositoryContextStates.AsNoTracking()
            .Where(s => s.WorkspaceFeatureContextId == context.ContextId && linkIds.Contains(s.WorkspaceRepositoryId))
            .ToDictionaryAsync(s => s.WorkspaceRepositoryId, cancellationToken);
        // A repository without a checkout has no status, also when a read was tried and found no folder. Here, so that each tool says the same.
        var changes = (await db.WorkspaceGitContextRepositoryStatuses.AsNoTracking()
                .Where(s => s.WorkspaceFeatureContextId == context.ContextId && linkIds.Contains(s.WorkspaceRepositoryId))
                .ToListAsync(cancellationToken))
            .Where(s => !RepositoryCheckout.IsMissing(
                states.GetValueOrDefault(s.WorkspaceRepositoryId)?.SyncStatus == RepoSyncStatus.NotCloned, hasStatusRow: true, s.LastErrorCode))
            .ToDictionary(s => s.WorkspaceRepositoryId);

        Dictionary<int, McpPullRequestRow> pullRequests;
        if (context.IsWorkspace)
        {
            pullRequests = await db.WorkspaceRepositoryPullRequests.AsNoTracking()
                .Where(p => linkIds.Contains(p.WorkspaceRepositoryId))
                .ToDictionaryAsync(p => p.WorkspaceRepositoryId,
                    p => new McpPullRequestRow(p.PullRequestNumber, p.State, p.Mergeable, p.MergeableState, p.HtmlUrl, p.MergedAt, p.LastCheckedAt)
                    {
                        ParentNumber = p.ParentPullRequestNumber,
                        ParentState = p.ParentState,
                    },
                    cancellationToken);
        }
        else
        {
            pullRequests = await db.WorkspaceRepositoryContextPullRequests.AsNoTracking()
                .Where(p => p.WorkspaceFeatureContextId == context.ContextId && linkIds.Contains(p.WorkspaceRepositoryId))
                .ToDictionaryAsync(p => p.WorkspaceRepositoryId,
                    p => new McpPullRequestRow(p.PullRequestNumber, p.State, p.Mergeable, p.MergeableState, p.HtmlUrl, p.MergedAt, p.LastCheckedAt)
                    {
                        ParentNumber = p.ParentPullRequestNumber,
                        ParentState = p.ParentState,
                    },
                    cancellationToken);
        }

        return rows
            .Select(r => new McpRepositoryRow(
                r.Link.RepositoryId,
                r.Link.WorkspaceRepositoryId,
                r.RepositoryName,
                r.OrgName,
                r.Link.Role == WorkspaceRepositoryRole.Workspace,
                featureMembers is null ? r.Link.IsReference : featureMembers.GetValueOrDefault(r.Link.WorkspaceRepositoryId).IsReferenceSnapshot,
                r.Link.DefaultBranchName,
                states.GetValueOrDefault(r.Link.WorkspaceRepositoryId),
                changes.GetValueOrDefault(r.Link.WorkspaceRepositoryId),
                pullRequests.GetValueOrDefault(r.Link.WorkspaceRepositoryId))
            {
                CloneUrl = r.CloneUrl,
                BranchPointCommit = featureMembers?.GetValueOrDefault(r.Link.WorkspaceRepositoryId).BaseCommitSha,
            })
            .OrderBy(r => r.State?.DependencyLevel ?? int.MaxValue)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The repositories of the Workspace that are not members of the Feature, or those among <paramref name="repositoryIds"/>.
    /// Empty for the main checkouts.
    /// </summary>
    public async Task<IReadOnlyList<McpNonMember>> LoadNonMembersAsync(McpContextRef context, IReadOnlyCollection<int>? repositoryIds, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return (await FeatureMembership.NonMembersAsync(db, context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), cancellationToken))
            .Where(r => repositoryIds?.Contains(r.RepositoryId) ?? true)
            .Select(r => McpNonMember.Of(r.RepositoryId, r.Reason, r.LastError))
            .ToList();
    }

    /// <summary>
    /// The refusal of a call that names repositories <see cref="LoadAsync"/> did not find. An id the Workspace does not have
    /// comes first; else it says what each one is to the Feature and what to do about it.
    /// </summary>
    public async Task<CallToolResult> RefuseMissingAsync(McpContextRef context, IReadOnlyCollection<int> missing, string nothingDone, CancellationToken cancellationToken)
    {
        var nonMembers = await LoadNonMembersAsync(context, missing, cancellationToken);
        var unknown = missing.Except(nonMembers.Select(n => n.Id)).ToList();
        return unknown.Count == 0
            ? McpNonMember.Refuse(nonMembers, nothingDone)
            : McpResult.Refused("RepositoryNotInContext", McpNextAction.FixArguments,
                $"Not in this context: {string.Join(", ", unknown)}.{nothingDone}", new { repositoryIds = unknown });
    }

    /// <summary>The compact state of a repository the status and details tools share. Unknown facts are null and omitted.</summary>
    public static McpRepositoryState Project(McpRepositoryRow row) => new(
        row.RepositoryId,
        row.Name,
        row.IsWorkspaceRepository ? true : null,
        row.IsReadOnly ? true : null,
        row.State?.BranchName,
        row.State?.CheckedOutTag,
        row.State?.HeadCommit is { Length: > 12 } head ? head[..12] : row.State?.HeadCommit,
        row.State is null ? "unknown" : SyncName(row.State.SyncStatus),
        row.State?.OutgoingCommits,
        row.State?.IncomingCommits,
        row.State?.DefaultBranchBehindCommits,
        row.State?.BranchHasUpstream,
        row.State?.EffectiveVersion ?? row.State?.GitVersion,
        row.State?.DependencyLevel,
        row.Changes is not { HasResult: true } ? null : new McpChangeCounts(row.Changes.StagedCount, row.Changes.ChangedCount, row.Changes.ConflictCount),
        row.Changes is null ? "unknown" : row.Changes.LastErrorCode is not null ? "error" : "scanned",
        row.PullRequest?.Number,
        row.PullRequest?.State);

    /// <summary>The further stored facts a targeted read adds to <see cref="Project"/>. Unknown facts are null and omitted.</summary>
    public static McpRepositoryDetails Details(McpRepositoryRow row) => new(
        row.Owner,
        row.DefaultBranch,
        row.State?.DefaultBranchAheadCommits,
        row.State?.GitVersion,
        row.State?.EffectiveVersion,
        row.State?.Dependencies,
        row.State?.UnmatchedDeps,
        row.State?.OutOfDateFileLines,
        row.Changes is { HasResult: true } ? row.Changes.WorkerScannedAt : null,
        row.Changes?.LastErrorMessage ?? row.Changes?.LastErrorCode,
        row.Changes is null ? null
            : row.Changes.IsMerging ? "merge" : row.Changes.IsRebasing ? "rebase" : row.Changes.IsCherryPicking ? "cherry_pick" : null,
        row.PullRequest is null ? null : new McpPullRequestDetails(
            row.PullRequest.Number, row.PullRequest.State, row.PullRequest.Mergeable, row.PullRequest.MergeableState,
            row.PullRequest.Url, row.PullRequest.LastCheckedAt));

    /// <summary>True when no read of the repository ever brought a result: there was none, or the first one failed.</summary>
    public static bool IsNeverScanned(McpRepositoryRow row) => row.Changes is not { HasResult: true };

    /// <summary>
    /// True when the uncommitted files of now are not known: no read ever brought a result, or the last one failed. What an agent is told as
    /// "unknown"; the counts of the last good read can be there beside it.
    /// </summary>
    public static bool IsUnknown(McpRepositoryRow row) => IsNeverScanned(row) || row.Changes!.LastErrorCode is not null;

    /// <summary>True when the repository needs the user's or the agent's attention: anything not settled or not known.</summary>
    public static bool NeedsAttention(McpRepositoryRow row) =>
        row.State is null
        || row.State.SyncStatus != RepoSyncStatus.InSync
        || row.State.OutgoingCommits > 0
        || row.State.IncomingCommits > 0
        || row.Changes is null
        || row.Changes.LastErrorCode is not null
        || row.Changes.StagedCount + row.Changes.ChangedCount + row.Changes.ConflictCount > 0
        || row.Changes.IsMerging || row.Changes.IsRebasing || row.Changes.IsCherryPicking;

    public static string SyncName(RepoSyncStatus status) => status switch
    {
        RepoSyncStatus.InSync => "in_sync",
        RepoSyncStatus.NotCloned => "not_cloned",
        RepoSyncStatus.VersionMismatch => "version_mismatch",
        RepoSyncStatus.Error => "error",
        _ => "needs_sync",
    };
}

public sealed record McpChangeCounts(int Staged, int Changed, int Conflicts);

public sealed record McpRepositoryState(
    int Id,
    string Name,
    bool? IsWorkspaceRepository,
    bool? ReadOnly,
    string? Branch,
    string? Tag,
    string? Head,
    string Sync,
    int? Outgoing,
    int? Incoming,
    int? BehindDefault,
    bool? HasUpstream,
    string? Version,
    int? Level,
    McpChangeCounts? Changes,
    string ChangesState,
    int? PullRequest,
    string? PullRequestState)
{
    /// <summary>Set only by a targeted read (<c>repositoryIds</c>).</summary>
    public McpRepositoryDetails? Details { get; init; }
}

public sealed record McpPullRequestDetails(int? Number, string? State, bool? Mergeable, string? MergeableState, string? Url, DateTime CheckedAt);

public sealed record McpRepositoryDetails(
    string? Owner,
    string? DefaultBranch,
    int? AheadOfDefault,
    string? GitVersion,
    string? EffectiveVersion,
    int? Dependencies,
    int? UnmatchedDependencies,
    int? OutOfDateFileLines,
    DateTimeOffset? ChangesScannedAt,
    string? ChangesError,
    string? InProgress,
    McpPullRequestDetails? PullRequest);
