using GrayMoon.App.Services.Policy;
using GrayMoon.Application.Repositories.Policy;
using GrayMoon.App.Repositories;
using GrayMoon.App.Services.Queries;
using GrayMoon.Application.Features;
namespace GrayMoon.App.Services.Ui;
public sealed record NotificationRepo(
    int RepositoryId,
    string RepositoryName,
    int UnmatchedDeps,
    int TotalDeps,
    int OutgoingCommits,
    int IncomingCommits,
    IReadOnlyList<(string PackageId, string CurrentVersion, string NewVersion)> MismatchedDeps,
    string? BranchName,
    string? DefaultBranchName);
public sealed record WorkspaceNotification(
    int WorkspaceId,
    string WorkspaceName,
    bool HasUnmatchedDependencies,
    bool IsPushRecommended,
    bool HasIncomingCommits,
    IReadOnlyList<NotificationRepo> Repos,
    int? LowestLevelNeedingWork,
    int TotalActionRepoCount,
    int? ContextId = null,
    string? FeatureName = null,
    string Fingerprint = "");

/// <summary>What made the card's state be recomputed.</summary>
public enum NotificationRefreshTrigger
{
    /// <summary>A sync, a finished operation or a membership change: may add, update or remove the card.</summary>
    StateChange,

    /// <summary>A page change: may update or remove a card that is shown, never add one.</summary>
    Navigation,

    /// <summary>The panel's first load in a circuit (the tab opened or reloaded): may add the card, like a state change.</summary>
    Initial,
}
public sealed class WorkspacePendingActionsService(
    IWorkspaceSelectedFeatureContextService selectedContextService,
    IWorkspaceFeatureContextResolver contextResolver,
    IWorkspaceRepositoryLinkListQueryService linkListQuery)
{
    public const int MaxListedActionRepos = 100;
    private readonly List<WorkspaceNotification> _notifications = new();
    public IReadOnlyList<WorkspaceNotification> Notifications => _notifications;
    public event Action? Changed;
    // Dismissed cards per (Workspace, context; null for the Workspace context) with the fingerprint they had. Per circuit only.
    private readonly Dictionary<(int WorkspaceId, int? ContextId), string> _dismissed = new();

    /// <summary>
    /// Applies a recomputed notification for one Workspace and the context it was computed for. A dismissed card stays
    /// hidden while its fingerprint is unchanged; the dismissal ends when the notification goes away or the state
    /// changes. A <see cref="NotificationRefreshTrigger.Navigation"/> refresh never adds a card that is not already shown.
    /// </summary>
    public void Apply(int workspaceId, int? contextId, WorkspaceNotification? notification, NotificationRefreshTrigger trigger)
    {
        var key = (workspaceId, contextId);
        if (notification == null)
        {
            _dismissed.Remove(key);
            SetCard(workspaceId, null);
            return;
        }

        if (_dismissed.TryGetValue(key, out var dismissedFingerprint))
        {
            if (dismissedFingerprint == notification.Fingerprint)
            {
                SetCard(workspaceId, null);
                return;
            }
            _dismissed.Remove(key);
        }

        // A shown card of another context is stale too: the person now works in the newly selected one.
        var shown = _notifications.FirstOrDefault(n => n.WorkspaceId == workspaceId);
        if (trigger == NotificationRefreshTrigger.Navigation && (shown == null || shown.ContextId != contextId))
        {
            SetCard(workspaceId, null);
            return;
        }

        SetCard(workspaceId, notification);
    }

    /// <summary>Hides the Workspace's card until its state changes (see <see cref="Apply"/>).</summary>
    public void Dismiss(int workspaceId)
    {
        if (_notifications.FirstOrDefault(n => n.WorkspaceId == workspaceId) is { } shown)
            _dismissed[(workspaceId, shown.ContextId)] = shown.Fingerprint;
        SetCard(workspaceId, null);
    }

    /// <summary><see cref="Dismiss"/> for the card of one context; the card of another one, shown since, stays.</summary>
    public void DismissContext(int workspaceId, int? contextId)
    {
        if (_notifications.Any(n => n.WorkspaceId == workspaceId && n.ContextId == contextId))
            Dismiss(workspaceId);
    }

    private void SetCard(int workspaceId, WorkspaceNotification? notification)
    {
        _notifications.RemoveAll(n => n.WorkspaceId == workspaceId);
        if (notification != null)
        {
            if (_notifications.Count >= 2)
                _notifications.RemoveAt(0);
            _notifications.Add(notification);
        }
        Changed?.Invoke();
    }

    /// <summary>Reloads the workspace's repository state for the selected context (the special Workspace or a Feature) and recomputes the notification for it immediately, so callers that just changed repository membership (e.g. removing a repository from a workspace) don't have to wait for the next Worker-driven WorkspaceSynced hub event.</summary>
    public async Task RefreshAsync(
        int workspaceId,
        WorkspaceRepository workspaceRepository,
        WorkspaceProjectRepository workspaceProjectRepository,
        NotificationRefreshTrigger trigger = NotificationRefreshTrigger.StateChange)
    {
        var workspace = await workspaceRepository.GetByIdAsync(workspaceId);
        if (workspace == null)
        {
            foreach (var key in _dismissed.Keys.Where(k => k.WorkspaceId == workspaceId).ToList())
                _dismissed.Remove(key);
            SetCard(workspaceId, null);
            return;
        }
        var contextId = await selectedContextService.GetSelectedAsync(workspaceId)
            ?? await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId);
        WorkspaceFeatureContextInfo contextInfo;
        try
        {
            contextInfo = await contextResolver.GetRequiredAsync(contextId, workspaceId);
        }
        catch (InvalidOperationException)
        {
            // The persisted selection points at a context that no longer exists (e.g. a removed Feature).
            contextId = await contextResolver.GetOrCreateSpecialWorkspaceContextIdAsync(workspaceId);
            contextInfo = await contextResolver.GetRequiredAsync(contextId, workspaceId);
        }
        var links = await linkListQuery.GetAllSnapshotsAsync(workspaceId, contextId, contextInfo.IsSpecialWorkspace);
        var mismatchPayloads = await workspaceProjectRepository.GetSyncDependenciesPayloadAsync(workspaceId, contextId.Value);
        var mismatchedDeps = mismatchPayloads.ToDictionary(
            p => p.RepoId,
            p => (IReadOnlyList<(string PackageId, string CurrentVersion, string NewVersion)>)p.ProjectUpdates
                .SelectMany(u => u.PackageUpdates)
                .GroupBy(x => x.PackageId)
                .Select(g => g.First())
                .ToList());
        int? cardContextId = contextInfo.IsSpecialWorkspace ? null : contextId.Value;
        var featureName = contextInfo.IsSpecialWorkspace ? null : contextInfo.FeatureName;
        var notification = ComputeNotification(workspaceId, workspace.Name, links, mismatchedDeps, cardContextId, featureName);
        Apply(workspaceId, cardContextId, notification, trigger);
    }
    public static WorkspaceNotification? ComputeNotification(
        int workspaceId,
        string workspaceName,
        IReadOnlyList<WorkspaceRepositoryLinkListItemDto> links,
        IReadOnlyDictionary<int, IReadOnlyList<(string PackageId, string CurrentVersion, string NewVersion)>>? mismatchedDeps = null,
        int? contextId = null,
        string? featureName = null)
    {
        bool hasUnmatched = links.Any(NeedsUpdate);
        bool isPushRecommended = links.Any(NeedsPush);
        bool hasIncoming = links.Any(NeedsPull);
        if (!hasUnmatched && !isPushRecommended && !hasIncoming)
            return null;
        // An agent pushes its own commits; alone they are no reason to ask the person.
        if (!hasUnmatched && !hasIncoming && links.Where(NeedsPush).All(AgentCommitMark.Covers))
            return null;
        var actionLinks = links
            .Where(wr => NeedsUpdate(wr) || NeedsPush(wr) || NeedsPull(wr))
            .OrderBy(wr => wr.DependencyLevel ?? 0)
            .ThenBy(wr => wr.RepositoryName)
            .ToList();
        var totalActionRepoCount = actionLinks.Count;
        var repos = actionLinks
            .Take(MaxListedActionRepos)
            .Select(wr =>
            {
                var depLines = mismatchedDeps != null && mismatchedDeps.TryGetValue(wr.RepositoryId, out var lines)
                    ? lines
                    : (IReadOnlyList<(string, string, string)>)Array.Empty<(string, string, string)>();
                return new NotificationRepo(
                    wr.RepositoryId,
                    wr.RepositoryName,
                    wr.UnmatchedDeps ?? 0,
                    wr.Dependencies ?? 0,
                    wr.OutgoingCommits ?? 0,
                    wr.IncomingCommits ?? 0,
                    depLines,
                    wr.BranchName,
                    wr.DefaultBranchName);
            })
            .ToList();
        var lowestLevel = links
            .Where(NeedsUpdate)
            .Min(wr => wr.DependencyLevel);
        return new WorkspaceNotification(
            workspaceId,
            workspaceName,
            hasUnmatched,
            isPushRecommended,
            hasIncoming,
            repos,
            lowestLevel,
            totalActionRepoCount,
            contextId,
            featureName,
            Fingerprint(actionLinks));
    }

    /// <summary>
    /// What a dismissal is held against: every repository with work (not capped by the list), with its unmatched
    /// dependency count, out-of-date files, and whether it has commits to push and to pull.
    /// </summary>
    private static string Fingerprint(IEnumerable<WorkspaceRepositoryLinkListItemDto> actionLinks) =>
        string.Join('|', actionLinks
            .OrderBy(wr => wr.RepositoryId)
            .Select(wr => $"{wr.RepositoryId}:{wr.UnmatchedDeps ?? 0}:{wr.OutOfDateFileRepos ?? 0}:{((wr.OutgoingCommits ?? 0) > 0 ? 1 : 0)}:{((wr.IncomingCommits ?? 0) > 0 ? 1 : 0)}"));
    private static bool NeedsUpdate(WorkspaceRepositoryLinkListItemDto link) =>
        link.Allows(RepositoryOperation.UpdateDependencies) && ((link.UnmatchedDeps ?? 0) > 0 || (link.OutOfDateFileRepos ?? 0) > 0);

    private static bool NeedsPush(WorkspaceRepositoryLinkListItemDto link) =>
        link.Allows(RepositoryOperation.Push) && GrayMoon.App.Services.Policy.RepositoryOperationPolicyExpressions.HasCommitsToPush(link.OutgoingCommits);

    private static bool NeedsPull(WorkspaceRepositoryLinkListItemDto link) =>
        link.Allows(RepositoryOperation.Pull) && (link.IncomingCommits ?? 0) > 0;
}
