using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Versions;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.PullRequests;

/// <summary>Why <see cref="PullRequestBaseResolver.Choose"/> could not choose a base.</summary>
public enum PullRequestBaseProblem
{
    /// <summary>The branch has a recorded parent branch that is not on the remote (never pushed).</summary>
    ParentBranchNotPublished,

    /// <summary>The branch has a recorded parent branch, and no remote branches of the repository are known yet.</summary>
    RemoteBranchesUnknown,
}

/// <summary>The base a pull request targets, or the problem that stops it. <see cref="ParentBranch"/> is the recorded parent, if any.</summary>
public sealed record PullRequestBaseChoice(string? BaseBranch, string? ParentBranch, PullRequestBaseProblem? Problem)
{
    /// <summary>What to tell the user when <see cref="Problem"/> is set; null otherwise.</summary>
    public string? Message => Problem switch
    {
        PullRequestBaseProblem.ParentBranchNotPublished =>
            $"The parent branch {ParentBranch} is not on the remote. Push {ParentBranch} first; the pull request is not opened to the default branch instead.",
        PullRequestBaseProblem.RemoteBranchesUnknown =>
            $"The remote branches of this repository are not known yet, so it is not known whether the parent branch {ParentBranch} is on the remote. Fetch first.",
        _ => null,
    };
}

/// <summary>
/// The one rule for the base (target) branch of a pull request, used by the New Pull Request dialog and by
/// <c>gm_pull_request_create</c> and <c>gm_git_evidence</c>. The base is the branch the head was created from: in a
/// Feature its parent branch (<see cref="WorkspaceFeatureRepository.ParentBranchName"/>), in the Workspace context the
/// <see cref="WorkspaceRepositoryBranchBaseline"/> of the checked-out branch. When that parent is on the remote it is the
/// base; when it is not (never pushed) there is no base, never the default branch in its place: the user pushes the
/// parent first. A branch with no recorded parent (GrayMoon did not create it) targets the default branch.
/// </summary>
public static class PullRequestBaseResolver
{
    /// <summary>The remote short branch names a pull request may target, plus the default branch.</summary>
    public static IReadOnlyList<string> Candidates(IEnumerable<string> remoteBranches, string? defaultBranch)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var remote in remoteBranches)
        {
            var shortName = StripOrigin(remote);
            if (!string.IsNullOrWhiteSpace(shortName))
                set.Add(shortName);
        }

        if (!string.IsNullOrWhiteSpace(defaultBranch))
            set.Add(defaultBranch);

        return set.OrderBy(b => b, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The base for one repository. <paramref name="candidates"/> come from <see cref="Candidates"/>;
    /// <paramref name="remoteBranchesKnown"/> is false when no remote branch of the repository is persisted yet.
    /// </summary>
    public static PullRequestBaseChoice Choose(
        string? parentBranch,
        string? defaultBranch,
        string headBranch,
        IReadOnlyList<string> candidates,
        bool remoteBranchesKnown)
    {
        var parent = string.IsNullOrWhiteSpace(parentBranch) ? null : StripOrigin(parentBranch);
        if (parent is not null && !string.Equals(parent, headBranch, StringComparison.OrdinalIgnoreCase))
        {
            var match = candidates.FirstOrDefault(c => string.Equals(c, parent, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return new PullRequestBaseChoice(match, parent, null);
            return new PullRequestBaseChoice(null, parent,
                remoteBranchesKnown ? PullRequestBaseProblem.ParentBranchNotPublished : PullRequestBaseProblem.RemoteBranchesUnknown);
        }

        if (!string.IsNullOrWhiteSpace(defaultBranch)
            && candidates.Any(c => string.Equals(c, defaultBranch, StringComparison.OrdinalIgnoreCase))
            && !string.Equals(defaultBranch, headBranch, StringComparison.OrdinalIgnoreCase))
        {
            return new PullRequestBaseChoice(defaultBranch, parent, null);
        }

        var other = candidates.FirstOrDefault(c => !string.Equals(c, headBranch, StringComparison.OrdinalIgnoreCase));
        return new PullRequestBaseChoice(other ?? defaultBranch, parent, null);
    }

    /// <summary>
    /// The recorded parent branch (without <c>origin/</c>) of each repository's checked-out branch in a context, keyed by
    /// RepositoryId. A Feature reads its <see cref="WorkspaceFeatureRepository"/> rows (none for a tag pin or a read only
    /// snapshot); the Workspace context reads the <see cref="WorkspaceRepositoryBranchBaseline"/> of the branch in
    /// <paramref name="headBranchByRepositoryId"/>. A repository without a recorded parent is absent.
    /// </summary>
    public static async Task<Dictionary<int, string>> LoadParentBranchesAsync(
        AppDbContext db,
        int contextId,
        IReadOnlyDictionary<int, string?> headBranchByRepositoryId,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<int, string>();
        if (headBranchByRepositoryId.Count == 0)
            return result;

        var context = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == contextId)
            .Select(c => new { c.WorkspaceId, c.Kind })
            .FirstOrDefaultAsync(cancellationToken);
        if (context is null)
            return result;

        var repositoryIds = headBranchByRepositoryId.Keys.ToList();
        var links = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == context.WorkspaceId && repositoryIds.Contains(l.RepositoryId))
            .Select(l => new { l.WorkspaceRepositoryId, l.RepositoryId })
            .ToListAsync(cancellationToken);
        var repositoryIdByLinkId = links.ToDictionary(l => l.WorkspaceRepositoryId, l => l.RepositoryId);
        var linkIds = repositoryIdByLinkId.Keys.ToList();

        if (context.Kind == WorkspaceFeatureContextKind.Feature)
        {
            var rows = await db.WorkspaceFeatureRepositories.AsNoTracking()
                .Where(r => r.WorkspaceFeatureContextId == contextId && linkIds.Contains(r.WorkspaceRepositoryId))
                .Select(r => new { r.WorkspaceRepositoryId, r.ParentBranchName, r.PinnedTag, r.IsReferenceSnapshot })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                if (row.PinnedTag != null || row.IsReferenceSnapshot || string.IsNullOrWhiteSpace(row.ParentBranchName))
                    continue;
                result[repositoryIdByLinkId[row.WorkspaceRepositoryId]] = StripOrigin(row.ParentBranchName);
            }

            return result;
        }

        var branchByLinkId = links.ToDictionary(
            l => l.WorkspaceRepositoryId,
            l => headBranchByRepositoryId.GetValueOrDefault(l.RepositoryId));
        var baselines = await RepositoryBranchBaselineReader.LoadAsync(db, contextId, isSpecialWorkspace: true, branchByLinkId, cancellationToken);
        foreach (var (linkId, baseline) in baselines)
        {
            if (!string.IsNullOrWhiteSpace(baseline.ParentBranchName))
                result[repositoryIdByLinkId[linkId]] = baseline.ParentBranchName;
        }

        return result;
    }

    /// <summary>The persisted remote branches (as stored, with or without <c>origin/</c>) of each repository of a Workspace, keyed by RepositoryId.</summary>
    public static async Task<Dictionary<int, List<string>>> LoadRemoteBranchesAsync(
        AppDbContext db,
        int workspaceId,
        IReadOnlyCollection<int> repositoryIds,
        CancellationToken cancellationToken)
    {
        var ids = repositoryIds.Distinct().ToList();
        var rows = await db.RepositoryBranches.AsNoTracking()
            .Where(b => b.IsRemote && !b.IsTag
                        && b.WorkspaceRepository!.WorkspaceId == workspaceId
                        && ids.Contains(b.WorkspaceRepository.RepositoryId))
            .Select(b => new { b.WorkspaceRepository!.RepositoryId, b.BranchName })
            .ToListAsync(cancellationToken);
        return ids.ToDictionary(id => id, id => rows.Where(r => r.RepositoryId == id).Select(r => r.BranchName).ToList());
    }

    internal static string StripOrigin(string branch)
    {
        var trimmed = branch.Trim();
        return trimmed.StartsWith("origin/", StringComparison.OrdinalIgnoreCase) ? trimmed["origin/".Length..] : trimmed;
    }
}
