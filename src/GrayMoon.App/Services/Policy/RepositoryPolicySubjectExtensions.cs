using GrayMoon.App.Models;
using GrayMoon.App.Services.Queries;
using GrayMoon.Application.Repositories.Policy;

namespace GrayMoon.App.Services.Policy;

/// <summary>
/// Turns the rows GrayMoon already holds into policy subjects, so a caller asks
/// <see cref="RepositoryOperationPolicy"/> instead of reading the tag itself.
/// </summary>
public static class RepositoryPolicySubjectExtensions
{
    /// <summary>
    /// The subject of a link as it stands. The caller decides which context the link's branch and tag describe:
    /// a page overlays the selected context onto it, the update path reads the Workspace's.
    /// </summary>
    public static RepositoryPolicySubject ToPolicySubject(this WorkspaceRepositoryLink link, bool isFeatureContext) =>
        RepositoryPolicySubject.ForCheckout(
            link.BranchName,
            link.CheckedOutTag,
            isWorkspaceRepository: link.Role == WorkspaceRepositoryRole.Workspace,
            isFeatureContext: isFeatureContext,
            isReference: link.IsReference,
            isReferenceSnapshot: link.IsReferenceSnapshot,
            // A link loaded without its repository says nothing about it; the service decides when the operation runs.
            isArchived: link.Repository?.Archived ?? false);

    /// <summary>The subject of a list row, which already carries the selected context's branch and tag.</summary>
    public static RepositoryPolicySubject ToPolicySubject(this WorkspaceRepositoryLinkListItemDto row, bool isFeatureContext) =>
        RepositoryPolicySubject.ForCheckout(
            row.BranchName,
            row.CheckedOutTag,
            isWorkspaceRepository: row.Role == WorkspaceRepositoryRole.Workspace,
            isFeatureContext: isFeatureContext,
            isReference: row.IsReference,
            isReferenceSnapshot: row.IsReferenceSnapshot,
            isArchived: row.Archived);

    /// <summary>
    /// The subject of a row the MCP tools read (<see cref="Mcp.McpContextReads"/>): the context's stored branch and tag.
    /// Its read-only flag is the link's in the Workspace context and the snapshot's in a Feature. Archived is not stored
    /// on the row; the service decides that when the operation runs.
    /// </summary>
    public static RepositoryPolicySubject ToPolicySubject(this Mcp.McpRepositoryRow row, bool isFeatureContext) =>
        RepositoryPolicySubject.ForCheckout(
            row.State?.BranchName,
            row.State?.CheckedOutTag,
            isWorkspaceRepository: row.IsWorkspaceRepository,
            isFeatureContext: isFeatureContext,
            isReference: !isFeatureContext && row.IsReadOnly,
            isReferenceSnapshot: isFeatureContext && row.IsReadOnly);

    /// <summary>True when <paramref name="operation"/> may run on the repository this link describes.</summary>
    public static bool Allows(
        this WorkspaceRepositoryLink link,
        RepositoryOperation operation,
        bool isFeatureContext,
        RepositoryOperationScope scope = RepositoryOperationScope.Bulk) =>
        RepositoryOperationPolicy.IsAllowed(operation, link.ToPolicySubject(isFeatureContext), scope);

    /// <summary>True when <paramref name="operation"/> may run on the repository this list row describes.</summary>
    public static bool Allows(
        this WorkspaceRepositoryLinkListItemDto row,
        RepositoryOperation operation,
        bool isFeatureContext,
        RepositoryOperationScope scope = RepositoryOperationScope.Bulk) =>
        RepositoryOperationPolicy.IsAllowed(operation, row.ToPolicySubject(isFeatureContext), scope);

    /// <summary>
    /// The policy's message when <paramref name="operation"/> may not run on the repository this link describes,
    /// null when it may. For a control that stays visible and shows why it is not available.
    /// </summary>
    public static string? BlockedReason(
        this WorkspaceRepositoryLink link,
        RepositoryOperation operation,
        bool isFeatureContext = false,
        RepositoryOperationScope scope = RepositoryOperationScope.Individual)
    {
        var decision = RepositoryOperationPolicy.Evaluate(operation, scope, link.ToPolicySubject(isFeatureContext));
        return decision.IsAllowed ? null : decision.Message ?? "The operation is not possible for this repository.";
    }

    /// <summary>
    /// True when a bulk <paramref name="operation"/> includes the repository of this link only when it can take part
    /// and must not depend on it (<see cref="RepositoryOperationPolicy.IsOptional"/>).
    /// </summary>
    public static bool IsOptionalFor(this WorkspaceRepositoryLink link, RepositoryOperation operation) =>
        RepositoryOperationPolicy.IsOptional(operation, link.ToPolicySubject(isFeatureContext: false));

    /// <summary>
    /// For a caller that was handed rows without the kind of context they came from. No rule reads the context kind:
    /// the row itself says whether it is a reference repository or a reference snapshot.
    /// </summary>
    public static bool Allows(
        this WorkspaceRepositoryLink link,
        RepositoryOperation operation,
        RepositoryOperationScope scope = RepositoryOperationScope.Bulk) =>
        link.Allows(operation, isFeatureContext: false, scope);

    /// <inheritdoc cref="Allows(WorkspaceRepositoryLink, RepositoryOperation, RepositoryOperationScope)"/>
    public static bool Allows(
        this WorkspaceRepositoryLinkListItemDto row,
        RepositoryOperation operation,
        RepositoryOperationScope scope = RepositoryOperationScope.Bulk) =>
        row.Allows(operation, isFeatureContext: false, scope);
}
