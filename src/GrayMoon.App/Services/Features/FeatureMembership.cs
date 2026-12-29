using System.Linq.Expressions;
using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.Application.Features;
using Microsoft.EntityFrameworkCore;

namespace GrayMoon.App.Services.Features;

/// <summary>
/// Which repositories a context has. The one place that turns the state of a Feature row into an answer about membership:
/// a bulk operation takes its repositories from <see cref="Members"/>, an operation on one named repository asks
/// <see cref="ClassifyAsync"/> or a refusal before anything is sent to the Worker. The special Workspace context has every
/// repository of its Workspace. A context that does not exist has none.
/// </summary>
internal static class FeatureMembership
{
    /// <summary>The repositories a normal operation works on. Not tracked.</summary>
    public static IQueryable<WorkspaceRepositoryLink> Members(AppDbContext db, WorkspaceFeatureContextId contextId) =>
        LinksOf(db, contextId, [WorkspaceFeatureRepositoryState.Ready]);

    /// <summary>
    /// The repositories whose history is shown. One that is being removed still belongs to it, because a removal can stop
    /// halfway. One that is still being added has no checkout to read. Not tracked.
    /// </summary>
    public static IQueryable<WorkspaceRepositoryLink> WithHistory(AppDbContext db, WorkspaceFeatureContextId contextId) =>
        LinksOf(db, contextId, _withHistory);

    /// <summary>The Feature rows behind <see cref="WithHistory"/>, of every Feature, for a query about many contexts at once.</summary>
    public static IQueryable<WorkspaceFeatureRepository> RowsWithHistory(AppDbContext db) =>
        db.WorkspaceFeatureRepositories.AsNoTracking().Where(r => _withHistory.Contains(r.State));

    /// <summary>The Feature rows behind <see cref="Members"/>, for a read that needs the row itself (its path, base or parent). The special Workspace context has none.</summary>
    public static IQueryable<WorkspaceFeatureRepository> MemberRows(AppDbContext db, WorkspaceFeatureContextId contextId) =>
        db.WorkspaceFeatureRepositories.AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.State == WorkspaceFeatureRepositoryState.Ready);

    private static readonly WorkspaceFeatureRepositoryState[] _withHistory =
        [WorkspaceFeatureRepositoryState.Ready, WorkspaceFeatureRepositoryState.NeedsRepair, WorkspaceFeatureRepositoryState.Removing];

    /// <summary>
    /// The repositories the context may store a checkout state for. More than the members: what a worktree reports is kept
    /// while its repository is being added, repaired or removed. Only <see cref="Members"/> are counted. Not tracked.
    /// </summary>
    public static IQueryable<WorkspaceRepositoryLink> WithState(AppDbContext db, WorkspaceFeatureContextId contextId) =>
        LinksOf(db, contextId,
        [
            WorkspaceFeatureRepositoryState.Pending, WorkspaceFeatureRepositoryState.Ready,
            WorkspaceFeatureRepositoryState.NeedsRepair, WorkspaceFeatureRepositoryState.Removing,
        ]);

    /// <summary>
    /// The repositories that can have a branch of the Feature, and so a pull request. Also one whose worktree is already
    /// removed: the removal asks whether the pull request is merged before it deletes the branch. Not tracked.
    /// </summary>
    public static IQueryable<WorkspaceRepositoryLink> WithBranch(AppDbContext db, WorkspaceFeatureContextId contextId) =>
        LinksOf(db, contextId, [.. _withHistory, WorkspaceFeatureRepositoryState.Removed]);

    /// <summary>
    /// The repositories that stop a merge, a publish and an Update of the whole Feature until Repair has run. A detached one
    /// (on a tag, or a read only snapshot) has nothing to publish. Not tracked.
    /// </summary>
    public static IQueryable<WorkspaceRepositoryLink> BlocksPublishing(AppDbContext db, WorkspaceFeatureContextId contextId) =>
        db.WorkspaceRepositories.AsNoTracking().Where(l => db.WorkspaceFeatureRepositories.Any(r =>
            r.WorkspaceFeatureContextId == contextId.Value
            && r.WorkspaceRepositoryId == l.WorkspaceRepositoryId
            && r.State == WorkspaceFeatureRepositoryState.NeedsRepair
            && r.PinnedTag == null
            && !r.IsReferenceSnapshot));

    /// <summary>
    /// Why the whole Feature cannot be merged, published or updated now, or null: it names every repository of
    /// <see cref="BlocksPublishing"/>. Such a repository can hold work, so it is not left out in silence.
    /// </summary>
    public static async Task<string?> PublishingRefusalAsync(AppDbContext db, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken)
    {
        var names = await BlocksPublishing(db, contextId)
            .Select(l => l.Repository == null ? null : l.Repository.RepositoryName)
            .ToListAsync(cancellationToken);
        if (names.Count == 0)
            return null;

        var featureName = await FeatureNameAsync(db, contextId, cancellationToken);
        names.Sort(StringComparer.OrdinalIgnoreCase);
        var first = new RepositoryNotInFeatureException(
            contextId, featureName, names[0] ?? "", FeatureRepositoryMembership.NeedsRepair, await IsRemovalIncompleteAsync(db, contextId, cancellationToken));
        return names.Count == 1
            ? first.Message
            : $"Repositories {string.Join(", ", names.Select(n => $"'{n}'"))} of Feature '{featureName}' need repair. {first.Hint}";
    }

    /// <summary>
    /// Why Update and Push does not run in a Feature that needs repair, or null. The Feature can need it when each of its
    /// repositories is fine.
    /// </summary>
    public static string? FeatureRefusal(WorkspaceFeatureContextInfo info) =>
        info.LifecycleState == nameof(WorkspaceFeatureLifecycleState.NeedsRepair)
            ? $"The selected Feature needs repair. {RepositoryNotInFeatureException.RepairHint(info.IsRemoveIncomplete)}"
            : null;

    /// <summary>
    /// Every repository of the Workspace that is not a member of this Feature, with the reason; <c>HasRow</c> is false for one
    /// the Feature does not have at all, and <c>LastError</c> is what stopped its last addition or Repair. Empty for the
    /// special Workspace context.
    /// </summary>
    public static async Task<List<(int RepositoryId, bool HasRow, RepositoryNotInFeatureException Reason, string? LastError)>> NonMembersAsync(
        AppDbContext db, int workspaceId, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken, int? repositoryId = null)
    {
        var links = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == workspaceId && (repositoryId == null || l.RepositoryId == repositoryId))
            .Where(l => db.WorkspaceFeatureContexts.Any(c =>
                c.WorkspaceFeatureContextId == contextId.Value && c.WorkspaceId == workspaceId && c.Kind == WorkspaceFeatureContextKind.Feature))
            .Where(l => !db.WorkspaceFeatureRepositories.Any(r =>
                r.WorkspaceFeatureContextId == contextId.Value
                && r.WorkspaceRepositoryId == l.WorkspaceRepositoryId
                && r.State == WorkspaceFeatureRepositoryState.Ready))
            .OrderBy(l => l.RepositoryId)
            .Select(l => new
            {
                l.RepositoryId,
                Name = l.Repository == null ? "" : l.Repository.RepositoryName,
                State = db.WorkspaceFeatureRepositories
                    .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.WorkspaceRepositoryId == l.WorkspaceRepositoryId)
                    .Select(r => (WorkspaceFeatureRepositoryState?)r.State)
                    .FirstOrDefault(),
                LastError = db.WorkspaceFeatureRepositories
                    .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.WorkspaceRepositoryId == l.WorkspaceRepositoryId)
                    .Select(r => r.LastError)
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);
        if (links.Count == 0)
            return [];

        var featureName = await FeatureNameAsync(db, contextId, cancellationToken);
        var isRemovalIncomplete = await IsRemovalIncompleteAsync(db, contextId, cancellationToken);
        return links.ConvertAll(l => (l.RepositoryId, l.State != null,
            new RepositoryNotInFeatureException(contextId, featureName, l.Name, Classify(l.State), isRemovalIncomplete), l.LastError));
    }

    private static async Task<string> FeatureNameAsync(AppDbContext db, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == contextId.Value)
            .Select(c => c.WorkspaceFeature == null ? null : c.WorkspaceFeature.Name)
            .FirstOrDefaultAsync(cancellationToken)
        ?? $"#{contextId.Value}";

    /// <summary>What the state of a Feature row means. Null is a repository without a row.</summary>
    public static FeatureRepositoryMembership Classify(WorkspaceFeatureRepositoryState? state) => state switch
    {
        null => FeatureRepositoryMembership.Absent,
        WorkspaceFeatureRepositoryState.Pending => FeatureRepositoryMembership.Admitting,
        WorkspaceFeatureRepositoryState.Ready => FeatureRepositoryMembership.Member,
        WorkspaceFeatureRepositoryState.NeedsRepair => FeatureRepositoryMembership.NeedsRepair,
        WorkspaceFeatureRepositoryState.Removing or WorkspaceFeatureRepositoryState.Removed => FeatureRepositoryMembership.Leaving,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown state of a Feature repository."),
    };

    /// <summary>What one repository, by the id of its Workspace link, is to the context.</summary>
    public static async Task<FeatureRepositoryMembership> ClassifyAsync(
        AppDbContext db, WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken)
    {
        if (await Members(db, contextId).AnyAsync(l => l.WorkspaceRepositoryId == workspaceRepositoryId, cancellationToken))
            return FeatureRepositoryMembership.Member;
        return Classify(await db.WorkspaceFeatureRepositories.AsNoTracking()
            .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.WorkspaceRepositoryId == workspaceRepositoryId)
            .Select(r => (WorkspaceFeatureRepositoryState?)r.State)
            .FirstOrDefaultAsync(cancellationToken));
    }

    /// <summary>The <c>RepositoryId</c> of every member, for a bulk operation that already holds its links or payloads.</summary>
    public static async Task<HashSet<int>> MemberRepositoryIdsAsync(AppDbContext db, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        await Members(db, contextId).Select(l => l.RepositoryId).ToHashSetAsync(cancellationToken);

    /// <summary>The names of the members, for a bulk operation that knows its repositories by name only.</summary>
    public static async Task<HashSet<string>> MemberNamesAsync(AppDbContext db, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        await Members(db, contextId).Where(l => l.Repository != null).Select(l => l.Repository!.RepositoryName)
            .ToHashSetAsync(StringComparer.OrdinalIgnoreCase, cancellationToken);

    /// <summary>Why an operation on this one repository is refused, or null for a member.</summary>
    public static Task<RepositoryNotInFeatureException?> RefusalAsync(
        AppDbContext db, WorkspaceFeatureContextId contextId, int repositoryId, CancellationToken cancellationToken) =>
        RefusalAsync(db, contextId, l => l.RepositoryId == repositoryId, () => RepositoryNameAsync(db, repositoryId, cancellationToken), cancellationToken);

    /// <summary>As <see cref="RefusalAsync(AppDbContext, WorkspaceFeatureContextId, int, CancellationToken)"/>, by the id of the Workspace link.</summary>
    public static Task<RepositoryNotInFeatureException?> RefusalByLinkAsync(
        AppDbContext db, WorkspaceFeatureContextId contextId, int workspaceRepositoryId, CancellationToken cancellationToken) =>
        RefusalAsync(db, contextId, l => l.WorkspaceRepositoryId == workspaceRepositoryId, () => Task.FromResult($"#{workspaceRepositoryId}"), cancellationToken);

    /// <summary>As <see cref="RefusalAsync(AppDbContext, WorkspaceFeatureContextId, int, CancellationToken)"/>, by the name the Worker gets.</summary>
    public static Task<RepositoryNotInFeatureException?> RefusalByNameAsync(
        AppDbContext db, WorkspaceFeatureContextId contextId, string repositoryName, CancellationToken cancellationToken)
    {
        var name = repositoryName.Trim();
        // The Worker finds the folder without regard to case, so the question is asked the same way.
        return RefusalAsync(db, contextId, l => l.Repository != null && EF.Functions.Collate(l.Repository.RepositoryName, "NOCASE") == name, () => Task.FromResult(name), cancellationToken);
    }

    private static async Task<RepositoryNotInFeatureException?> RefusalAsync(
        AppDbContext db,
        WorkspaceFeatureContextId contextId,
        Expression<Func<WorkspaceRepositoryLink, bool>> isAsked,
        Func<Task<string>> nameWithoutLink,
        CancellationToken cancellationToken)
    {
        var context = await db.WorkspaceFeatureContexts.AsNoTracking()
            .Where(c => c.WorkspaceFeatureContextId == contextId.Value)
            .Select(c => new { c.WorkspaceId, c.Kind, FeatureName = c.WorkspaceFeature == null ? null : c.WorkspaceFeature.Name })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException($"Feature context {contextId.Value} was not found.");
        if (context.Kind == WorkspaceFeatureContextKind.Workspace)
            return null;

        var asked = await db.WorkspaceRepositories.AsNoTracking()
            .Where(l => l.WorkspaceId == context.WorkspaceId)
            .Where(isAsked)
            .Select(l => new
            {
                Name = l.Repository == null ? null : l.Repository.RepositoryName,
                State = db.WorkspaceFeatureRepositories
                    .Where(r => r.WorkspaceFeatureContextId == contextId.Value && r.WorkspaceRepositoryId == l.WorkspaceRepositoryId)
                    .Select(r => (WorkspaceFeatureRepositoryState?)r.State)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(cancellationToken);
        var membership = Classify(asked?.State);
        return membership == FeatureRepositoryMembership.Member
            ? null
            : new RepositoryNotInFeatureException(contextId, context.FeatureName ?? $"#{contextId.Value}", asked?.Name ?? await nameWithoutLink(), membership,
                await IsRemovalIncompleteAsync(db, contextId, cancellationToken));
    }

    /// <summary>A removal of the Feature began and did not finish. It is about the Feature: one repository is enough, and Repair is refused.</summary>
    public static Task<bool> IsRemovalIncompleteAsync(AppDbContext db, WorkspaceFeatureContextId contextId, CancellationToken cancellationToken) =>
        db.WorkspaceFeatureRepositories.AnyAsync(
            r => r.WorkspaceFeatureContextId == contextId.Value
                && (r.RemovalOutcomeJson != null
                    || r.State == WorkspaceFeatureRepositoryState.Removing
                    || r.State == WorkspaceFeatureRepositoryState.Removed),
            cancellationToken);

    private static async Task<string> RepositoryNameAsync(AppDbContext db, int repositoryId, CancellationToken cancellationToken) =>
        await db.Repositories.AsNoTracking().Where(r => r.RepositoryId == repositoryId).Select(r => r.RepositoryName).FirstOrDefaultAsync(cancellationToken)
        ?? $"#{repositoryId}";

    private static IQueryable<WorkspaceRepositoryLink> LinksOf(
        AppDbContext db, WorkspaceFeatureContextId contextId, WorkspaceFeatureRepositoryState[] states) =>
        db.WorkspaceRepositories.AsNoTracking().Where(l => db.WorkspaceFeatureContexts.Any(c =>
            c.WorkspaceFeatureContextId == contextId.Value
            && c.WorkspaceId == l.WorkspaceId
            && (c.Kind == WorkspaceFeatureContextKind.Workspace
                || db.WorkspaceFeatureRepositories.Any(r =>
                    r.WorkspaceFeatureContextId == contextId.Value
                    && r.WorkspaceRepositoryId == l.WorkspaceRepositoryId
                    && states.Contains(r.State)))));
}
