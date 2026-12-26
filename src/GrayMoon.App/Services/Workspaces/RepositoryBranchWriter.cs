using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.BranchHistory;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Workspaces;

/// <summary>
/// Owns the <c>RepositoryBranches</c> rows for a workspace repository. Split out of
/// <see cref="WorkspaceGitService"/> so <see cref="WorkspaceRepositoryStateWriter"/> can persist
/// branches without taking a dependency on the service that calls it.
/// </summary>
/// <remarks>
/// Every method raises <see cref="IBranchHistoryRefreshSignal"/> also when no row changed: it is called because a fetch, a
/// push or a branch command ran, and those move branches that are already listed.
/// </remarks>
public sealed class RepositoryBranchWriter(
    AppDbContext dbContext, ILogger<RepositoryBranchWriter> logger, IBranchHistoryRefreshSignal? historySignal = null)
{
    /// <summary>True when a ref name is one of git's synthetic placeholders that appear in detached HEAD state (e.g. <c>(HEAD detached at v1.0)</c>, <c>(no branch)</c>, <c>origin/(no branch)</c>). These are not real branches and must never be persisted.</summary>
    private static bool IsSyntheticGitRef(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            return true;
        if (trimmed.StartsWith("(", StringComparison.Ordinal) && trimmed.EndsWith(")", StringComparison.Ordinal))
            return true;
        if (trimmed.EndsWith("/(no branch)", StringComparison.Ordinal))
            return true;
        return false;
    }

    /// <summary>
    /// Persists branches and tags for a workspace repository. Remote branches are stored as <c>origin/&lt;name&gt;</c> whether the
    /// caller holds the bare name (the Worker lists them bare) or the prefixed ref, so every writer agrees on one row per branch.
    /// Removes branches/tags not in the fetched list, adds new ones, updates LastSeenAt for existing ones. Optionally marks the default branch (e.g. main or master).
    /// The branch and tag lists belong to the repository and are shared by every context. Which tag a context has checked out is
    /// per-context state and is written by <see cref="WorkspaceRepositoryStateWriter.ApplyTagRefreshAsync"/>, never here.
    /// Returns true when a row was added or removed or a default flag or tag rank changed; a list that only confirmed the stored rows returns false.</summary>
    public async Task<bool> PersistAsync(
        int workspaceRepositoryId,
        IReadOnlyList<string>? localBranches,
        IReadOnlyList<string>? remoteBranches,
        string? defaultBranchName,
        IReadOnlyList<string>? tags,
        CancellationToken cancellationToken = default,
        bool save = true)
    {
        var now = DateTime.UtcNow;
        var existingBranches = await dbContext.RepositoryBranches
            .Where(rb => rb.WorkspaceRepositoryId == workspaceRepositoryId)
            .ToListAsync(cancellationToken);

        var fetchedRefs = new HashSet<(string Name, bool IsRemote, bool IsTag)>();
        // Tracks the worker-provided rank for tags so we can persist "newest first" order; branches default to 0.
        var sortIndexByRef = new Dictionary<(string Name, bool IsRemote, bool IsTag), int>();
        if (localBranches != null)
        {
            foreach (var branch in localBranches)
            {
                if (!string.IsNullOrWhiteSpace(branch) && !IsSyntheticGitRef(branch))
                    fetchedRefs.Add((branch, false, false));
            }
        }
        if (remoteBranches != null)
        {
            foreach (var branch in remoteBranches)
            {
                if (!string.IsNullOrWhiteSpace(branch) && !IsSyntheticGitRef(branch))
                    fetchedRefs.Add((ToRemoteBranchName(branch), true, false));
            }
        }
        if (tags != null)
        {
            var rank = 0;
            foreach (var tag in tags)
            {
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    var key = (tag, false, true);
                    if (fetchedRefs.Add(key))
                        sortIndexByRef[key] = rank++;
                }
            }
        }

        // What the rows say before this write, to tell a list that changed nothing from one that did.
        var before = existingBranches
            .Select(b => (b.BranchName, b.IsRemote, b.IsTag, b.IsDefault, b.SortIndex))
            .ToHashSet();

        // Clear IsDefault for all existing; we will set it for the default branch below
        foreach (var b in existingBranches)
            b.IsDefault = false;

        // Update existing rows or add new ones
        foreach (var (name, isRemote, isTag) in fetchedRefs)
        {
            var isDefault = !isTag && !string.IsNullOrWhiteSpace(defaultBranchName) && string.Equals(name, defaultBranchName, StringComparison.OrdinalIgnoreCase);
            var sortIndex = sortIndexByRef.TryGetValue((name, isRemote, isTag), out var rank) ? rank : 0;
            var existing = existingBranches.FirstOrDefault(b => b.BranchName == name && b.IsRemote == isRemote && b.IsTag == isTag);
            if (existing != null)
            {
                existing.LastSeenAt = now;
                existing.IsDefault = isDefault;
                if (isTag)
                    existing.SortIndex = sortIndex;
            }
            else
            {
                dbContext.RepositoryBranches.Add(new RepositoryBranch
                {
                    WorkspaceRepositoryId = workspaceRepositoryId,
                    BranchName = name,
                    IsRemote = isRemote,
                    IsTag = isTag,
                    LastSeenAt = now,
                    IsDefault = isDefault,
                    SortIndex = isTag ? sortIndex : 0
                });
            }
        }

        // Remove rows that were not fetched (no longer exist). Tags are removed only when a tag list was
        // provided so callers that pass only branches (e.g. legacy paths) do not wipe persisted tags.
        var toRemove = existingBranches
            .Where(b => !fetchedRefs.Contains((b.BranchName, b.IsRemote, b.IsTag)))
            .Where(b => !b.IsTag || tags != null)
            .Where(b => b.IsTag || (localBranches != null || remoteBranches != null))
            .ToList();
        if (toRemove.Count > 0)
        {
            dbContext.RepositoryBranches.RemoveRange(toRemove);
        }

        // Changed: a row was added or removed, or the default flag or a tag's rank moved. LastSeenAt alone is not a change.
        var after = existingBranches
            .Except(toRemove)
            .Select(b => (b.BranchName, b.IsRemote, b.IsTag, b.IsDefault, b.SortIndex))
            .ToHashSet();
        var changed = toRemove.Count > 0 || fetchedRefs.Count != after.Count(r => fetchedRefs.Contains((r.BranchName, r.IsRemote, r.IsTag))) || !before.SetEquals(after);

        if (save)
        {
            await SaveBranchChangesAsync(cancellationToken);
            historySignal?.RefsMayHaveMoved(workspaceRepositoryId);
        }

        logger.LogTrace("Persisted {Count} ref(s) for workspace repository {WorkspaceRepositoryId}", fetchedRefs.Count, workspaceRepositoryId);
        return changed;
    }

    /// <summary>Prunes remote branch rows that are no longer present in git after a fetch --prune. Returns the number of rows removed.</summary>
    public async Task<int> PruneRemoteBranchesAsync(int workspaceRepositoryId, IReadOnlyList<string> freshRemoteBranches, CancellationToken cancellationToken = default)
    {
        var freshRemotes = freshRemoteBranches
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Select(b => b.StartsWith("origin/", StringComparison.OrdinalIgnoreCase) ? b : "origin/" + b)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var dbRemotes = await dbContext.RepositoryBranches
            .Where(rb => rb.WorkspaceRepositoryId == workspaceRepositoryId && rb.IsRemote)
            .ToListAsync(cancellationToken);

        var stale = dbRemotes.Where(rb => !freshRemotes.Contains(rb.BranchName ?? "")).ToList();
        if (stale.Count > 0)
        {
            dbContext.RepositoryBranches.RemoveRange(stale);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        historySignal?.RefsMayHaveMoved(workspaceRepositoryId);
        return stale.Count;
    }

    /// <summary>The persisted name of a remote branch: always prefixed with <c>origin/</c>, whether the caller holds the bare branch name or the remote ref.</summary>
    public static string ToRemoteBranchName(string branchName)
    {
        var trimmed = branchName.Trim();
        return trimmed.StartsWith("origin/", StringComparison.OrdinalIgnoreCase) ? trimmed : "origin/" + trimmed;
    }

    /// <summary>Adds every missing local branch in one query and one save. Never removes or touches other rows. Returns the number of rows this call inserted. A row inserted by a parallel writer counts as already stored.</summary>
    public async Task<int> AddLocalBranchesAsync(
        IReadOnlyList<(int WorkspaceRepositoryId, string BranchName)> branches,
        CancellationToken cancellationToken = default)
    {
        var wanted = branches
            .Where(b => !string.IsNullOrWhiteSpace(b.BranchName) && !IsSyntheticGitRef(b.BranchName))
            .Select(b => (b.WorkspaceRepositoryId, BranchName: b.BranchName.Trim()))
            .Distinct()
            .ToList();
        if (wanted.Count == 0)
            return 0;

        var linkIds = wanted.Select(b => b.WorkspaceRepositoryId).Distinct().ToList();
        var existing = await dbContext.RepositoryBranches
            .Where(rb => linkIds.Contains(rb.WorkspaceRepositoryId) && !rb.IsRemote && !rb.IsTag)
            .Select(rb => new { rb.WorkspaceRepositoryId, rb.BranchName })
            .ToListAsync(cancellationToken);
        var existingSet = existing.Select(rb => (rb.WorkspaceRepositoryId, rb.BranchName)).ToHashSet();

        var now = DateTime.UtcNow;
        var toAdd = wanted
            .Where(b => !existingSet.Contains((b.WorkspaceRepositoryId, b.BranchName)))
            .Select(b => new RepositoryBranch
            {
                WorkspaceRepositoryId = b.WorkspaceRepositoryId,
                BranchName = b.BranchName,
                IsRemote = false,
                LastSeenAt = now,
                IsDefault = false
            })
            .ToList();
        var alreadyStored = 0;
        if (toAdd.Count > 0)
        {
            dbContext.RepositoryBranches.AddRange(toAdd);
            alreadyStored = await SaveBranchChangesAsync(cancellationToken);
        }

        historySignal?.RefsMayHaveMoved(linkIds);
        return toAdd.Count - alreadyStored;
    }

    /// <summary>Adds a remote branch row (<c>origin/&lt;name&gt;</c>) when it is not persisted yet. Returns true when a row was added.</summary>
    public async Task<bool> AddRemoteBranchAsync(int workspaceRepositoryId, string branchName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branchName) || IsSyntheticGitRef(branchName))
            return false;

        var remoteBranchName = ToRemoteBranchName(branchName);
        var exists = await dbContext.RepositoryBranches
            .AnyAsync(rb => rb.WorkspaceRepositoryId == workspaceRepositoryId && rb.IsRemote && !rb.IsTag && rb.BranchName == remoteBranchName, cancellationToken);
        if (exists)
        {
            historySignal?.RefsMayHaveMoved(workspaceRepositoryId);
            return false;
        }

        dbContext.RepositoryBranches.Add(new RepositoryBranch
        {
            WorkspaceRepositoryId = workspaceRepositoryId,
            BranchName = remoteBranchName,
            IsRemote = true,
            LastSeenAt = DateTime.UtcNow,
            IsDefault = false
        });
        var added = await SaveBranchChangesAsync(cancellationToken) == 0;
        historySignal?.RefsMayHaveMoved(workspaceRepositoryId);
        return added;
    }

    /// <summary>
    /// Removes the row of a branch that git no longer has. A remote branch is matched by its <c>origin/</c>-prefixed name, so the
    /// bare branch name works for both kinds. Tags are never touched. Returns the number of rows removed.
    /// </summary>
    public async Task<int> RemoveBranchAsync(int workspaceRepositoryId, string branchName, bool isRemote, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            return 0;

        var persistedName = isRemote ? ToRemoteBranchName(branchName) : branchName.Trim();
        var rows = await dbContext.RepositoryBranches
            .Where(rb => rb.WorkspaceRepositoryId == workspaceRepositoryId && rb.IsRemote == isRemote && !rb.IsTag && rb.BranchName == persistedName)
            .ToListAsync(cancellationToken);
        if (rows.Count > 0)
        {
            dbContext.RepositoryBranches.RemoveRange(rows);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        historySignal?.RefsMayHaveMoved(workspaceRepositoryId);
        return rows.Count;
    }

    /// <summary>
    /// Saves pending branch changes. Returns how many added branch rows were already stored by another writer.
    /// A workspace checkout runs every repository at once, and each checkout's hook sync inserts the same local
    /// branch this writer just decided to add. <see cref="AppDbContext"/> checks under the database write lock
    /// which added rows are stored, drops those and writes the rest, so the checkouts stay parallel.
    /// </summary>
    private async Task<int> SaveBranchChangesAsync(CancellationToken cancellationToken)
    {
        var alreadyStored = await dbContext.SaveChangesCountingStoredBranchRowsAsync(cancellationToken);
        if (alreadyStored > 0)
            logger.LogDebug("Branch row was already stored by a parallel writer; kept the existing row.");
        return alreadyStored;
    }
}
