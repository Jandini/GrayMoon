using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Operations;

namespace GrayMoon.App.Components.AiOperations;

/// <summary>
/// One request of an agent that waits for a person's decision, as a corner card (<c>AgentDecisionCards.razor</c>) and a
/// Windows notification (<c>AgentDecisionDesktopNotifier</c>) name it. Derived from <see cref="AiOperationsView"/>, never
/// stored: a request that is decided or lapsed has none. Exactly one of <see cref="Approval"/>, <see cref="Merge"/> and
/// <see cref="Work"/> is set. Holds and operations to review are no requests and have no card.
/// </summary>
/// <param name="Id">The id of the approval or authorization.</param>
/// <param name="Place">The Workspace and Feature: a card shows on the pages of every Workspace.</param>
public sealed record AgentDecisionCard(
    string Id, string Title, int WorkspaceId, string Place, string Client, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt)
{
    public OperationApproval? Approval { get; private init; }
    public MergeAuthorization? Merge { get; private init; }
    public WorkAuthorizationView? Work { get; private init; }

    /// <summary>The requests that can still be decided at <paramref name="now"/>, in every Workspace, oldest first.</summary>
    public static IReadOnlyList<AgentDecisionCard> Project(AiOperationsView view, DateTimeOffset now)
    {
        var approvals = view.Approvals
            .Where(a => a.State == ApprovalState.Pending)
            .Select(a => new AgentDecisionCard(a.ApprovalId, AgentRequestText.Title(a), a.Scope.WorkspaceId,
                AgentRequestText.PlaceLine(view, a.Scope.WorkspaceId, a.Scope.ContextId?.Value), AgentRequestText.OneLine(view.ClientName(a.GrantId)), a.RequestedAt, a.ExpiresAt) { Approval = a });
        var merges = view.Authorizations
            .Where(a => a.State == MergeAuthorizationState.Pending)
            .Select(a => new AgentDecisionCard(a.AuthorizationId, AgentRequestText.Title(a, view), a.WorkspaceId,
                AgentRequestText.PlaceLine(view, a.WorkspaceId, a.ContextId), AgentRequestText.OneLine(view.ClientName(a.GrantId)), a.RequestedAt, a.ExpiresAt) { Merge = a });
        var work = view.WorkAuthorizations
            .Where(w => w.IsPending)
            .Select(w => new AgentDecisionCard(w.Authorization.AuthorizationId, AgentRequestText.Title(w.Authorization), w.Authorization.WorkspaceId,
                AgentRequestText.PlaceLine(view, w.Authorization.WorkspaceId, w.Authorization.ContextId), AgentRequestText.OneLine(view.ClientName(w.Authorization.GrantId)),
                w.Authorization.RequestedAt, w.Authorization.ExpiresAt) { Work = w });
        return approvals.Concat(merges).Concat(work)
            .Where(card => card.ExpiresAt > now)
            .OrderBy(card => card.RequestedAt)
            .ToList();
    }

    /// <summary>"12 min left"; the last minute has its own words.</summary>
    public string TimeLeft(DateTimeOffset now)
    {
        var left = ExpiresAt - now;
        return left < TimeSpan.FromMinutes(1) ? "less than a minute left" : $"{(int)left.TotalMinutes} min left";
    }
}

/// <summary>
/// The corner cards a person closed in one browser tab. Scoped: one per circuit, so a reload of the tab shows them
/// again and another tab is not affected. Used on the circuit's dispatcher only.
/// </summary>
public sealed class ClosedAgentDecisionCards
{
    private readonly HashSet<string> _closed = new(StringComparer.Ordinal);

    public bool Contains(string id) => _closed.Contains(id);

    public void Close(string id) => _closed.Add(id);

    /// <summary>Forgets the ids that no longer wait: a request is never pending again once it was decided or lapsed.</summary>
    public void KeepOnly(IEnumerable<string> pending) => _closed.IntersectWith(pending);

    internal int Count => _closed.Count;
}
