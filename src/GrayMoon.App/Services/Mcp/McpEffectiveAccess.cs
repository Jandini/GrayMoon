using GrayMoon.App.Data;
using GrayMoon.App.Models;
using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Operations;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

/// <summary>What a grant may do in one place at one moment.</summary>
/// <param name="Grant">The grant as it is now; null when it was revoked.</param>
/// <param name="Capabilities">The base and what an approved work authorization adds here.</param>
/// <param name="Open">The grant's pending or approved work authorization of the context.</param>
/// <param name="Standing">What the grant may do here without any authorization.</param>
public sealed record McpEffective(McpCaller? Grant, McpCapabilities Capabilities, WorkAuthorization? Open, McpCapabilities Standing)
{
    public bool Covers(McpCapabilities needed) => (Capabilities & needed) == needed;

    /// <summary>The authorization a start of <paramref name="needed"/> relies on; null when the client may do it here anyway.</summary>
    public WorkAuthorization? ReliesOn(McpCapabilities needed) =>
        Open is { State: WorkAuthorizationState.Approved } && Grant is not null && (needed & ~Standing) != McpCapabilities.None ? Open : null;
}

/// <summary>What an opted-in client may ask for where it is, as <c>gm_workspace_status</c> reports it.</summary>
public sealed record McpElevation(IReadOnlyList<string> Elevatable, McpAuthorizationInfo? Authorization);

public sealed record McpAuthorizationInfo(string AuthorizationId, string State, IReadOnlyList<string> Operations, DateTimeOffset ExpiresAt)
{
    public static McpAuthorizationInfo Of(WorkAuthorization a) => new(a.AuthorizationId, StateName(a.State), McpCapabilityPresets.NamesOf(a.Capabilities), a.ExpiresAt);

    /// <summary>The wire name of a state: a pending request is "awaiting_approval", as the other approvals say it.</summary>
    public static string StateName(WorkAuthorizationState state) =>
        state == WorkAuthorizationState.Pending ? "awaiting_approval" : McpResult.Name(state);
}

/// <summary>
/// The one answer to "may this client commit or push here": the grant's base, and in a Feature also what an approved,
/// unexpired work authorization of the same grant and context adds, never above the ceiling a person set. Read from the
/// database for every question, so a revoked grant, a lowered ceiling or an ended authorization counts at once. A grant
/// that is not opted in is answered from its base alone, as before work authorizations existed. A merge and a reviewed
/// return to default have a person's approval of their own: they take commit and push from the ceiling
/// (<see cref="CoversWithOwnApproval"/>) and always need Destructive in the base.
/// </summary>
public sealed class McpEffectiveAccess(IDbContextFactory<AppDbContext> dbContextFactory, McpGrantStore grants, WorkAuthorizationStore authorizations)
{
    /// <summary>
    /// The rule for work that waits for its own approval by a person. The ceiling never adds Destructive, so that one has
    /// to be in the base.
    /// </summary>
    public static bool CoversWithOwnApproval(McpCaller grant, McpCapabilities needed) => (grant.Ceiling & needed) == needed;

    /// <param name="contextId">Null when the work names no context: nothing can be added to the base then.</param>
    /// <param name="ownApproval">The work waits for its own approval by a person, see <see cref="CoversWithOwnApproval"/>.</param>
    public async Task<McpEffective> ResolveAsync(McpCaller caller, int workspaceId, int? contextId, CancellationToken cancellationToken, bool ownApproval = false)
    {
        if (!caller.DependsOnContext)
            return new McpEffective(caller, caller.Capabilities, null, caller.Capabilities);
        if (await grants.GetActiveAsync(caller.GrantId, cancellationToken) is not { } grant)
            return new McpEffective(null, McpCapabilities.None, null, McpCapabilities.None);
        if (contextId is not { } id)
            return new McpEffective(grant, grant.Capabilities, null, grant.Capabilities);
        if (ownApproval)
            return new McpEffective(grant, grant.Ceiling, null, grant.Ceiling);

        var open = await authorizations.FindOpenAsync(grant.GrantId, id, cancellationToken) is { } found && found.WorkspaceId == workspaceId ? found : null;
        var added = open is { State: WorkAuthorizationState.Approved } ? open.Capabilities & grant.Ceiling : McpCapabilities.None;
        var standing = grant.InFeature != grant.Capabilities && await IsFeatureAsync(workspaceId, id, cancellationToken) ? grant.InFeature : grant.Capabilities;
        return new McpEffective(grant, standing | added, open, standing);
    }

    /// <summary>
    /// The refusal of a call that needs more than <paramref name="access"/>. For a client a person allowed more, it says
    /// whether <c>gm_authorization</c> can ask for what is missing here.
    /// </summary>
    /// <param name="stopped">
    /// The admitted operation that did no work because its authorization ended. It keeps its idempotency key, so the refusal
    /// names it and says that a retry needs a new one. Nothing may be missing then: the client's own permissions can have grown,
    /// and the answer is to run it again, not to ask the user.
    /// </param>
    /// <param name="without">How the same call is made without what is missing, when the tool can do that.</param>
    public async Task<CallToolResult> RefuseAsync(
        McpEffective access, McpCapabilities needed, int workspaceId, int? contextId, string what, CancellationToken cancellationToken,
        OperationId? stopped = null, string? without = null)
    {
        var lacking = needed & ~access.Capabilities;
        var missing = McpCapabilityPresets.NamesOf(lacking);
        // In a Feature the client may do it, or may ask for it; the main checkouts have neither.
        var inFeatureOnly = lacking != McpCapabilities.None && access.Grant is { } grant && (lacking & ~(grant.Ceiling & ~grant.Capabilities)) == McpCapabilities.None;
        var elevatable = inFeatureOnly && contextId is { } id && await IsFeatureAsync(workspaceId, id, cancellationToken);
        var hint = elevatable ? ElevatableHint(access.Open, missing)
            : lacking == McpCapabilities.None ? "This client's own permissions include it now, so it needs no authorization."
            : inFeatureOnly ? "It can be allowed only inside a Feature, not in the main checkouts. Ask the user whether the work belongs in a Feature, or to change this client's permissions in " + McpCapabilityPresets.SettingsPlace + "."
            : "It cannot be asked for with gm_authorization. Ask the user to change this client's permissions in " + McpCapabilityPresets.SettingsPlace + ".";
        if (without is not null)
            hint += " " + without;
        // A new key is a changed argument, as for a key that was reused.
        var runAgain = stopped is not null && lacking == McpCapabilities.None;
        // The user was already asked for exactly this: the agent goes on with other work until they decided.
        var asked = elevatable && access.Open is { State: WorkAuthorizationState.Pending } pending && (lacking & ~pending.Capabilities) == McpCapabilities.None;
        return McpResult.Refused("AuthorizationRequired", runAgain ? McpNextAction.FixArguments : asked ? McpNextAction.Wait : McpNextAction.AskUser,
            runAgain
                ? $"{what} did no work: {stopped!.Value.Value} was stopped because its work authorization ended before the work started. Nothing was changed. This client's own permissions include it now. Run it again with a new idempotencyKey."
            : stopped is { } operation
                ? $"{what} did no work: {operation.Value} was stopped because its work authorization ended before the work started. Nothing was changed. A retry needs a new idempotencyKey. Do not do this work another way."
                : $"{what} needs {string.Join(", ", missing)}, which this client may not do here now. Nothing was changed. Do not do this work another way.",
            new { missing, elevatable, hint, operationId = stopped?.Value });
    }

    /// <summary>What the caller may ask for in <paramref name="context"/> and what it has there. Null for a client that is not opted in.</summary>
    public async Task<McpElevation?> DescribeAsync(McpCaller caller, McpContextRef? context, CancellationToken cancellationToken)
    {
        if (!caller.IsOptedIn)
            return null;
        if (context is null || context.IsWorkspace)
            return new McpElevation([], null);
        var open = await authorizations.FindOpenAsync(caller.GrantId, context.ContextId, cancellationToken);
        return new McpElevation(McpCapabilityPresets.NamesOf(caller.Extras), open is null ? null : McpAuthorizationInfo.Of(open));
    }

    private static string ElevatableHint(WorkAuthorization? open, IReadOnlyList<string> missing) => open?.State switch
    {
        WorkAuthorizationState.Pending =>
            $"Authorization {open.AuthorizationId} waits for the user on the Agents page in GrayMoon. Tell them once, go on with other work, and follow it with gm_authorization, action get.",
        WorkAuthorizationState.Approved =>
            $"Authorization {open.AuthorizationId} does not include {string.Join(", ", missing)}. If the user wants it, release it with gm_authorization and request a new one.",
        _ => "If the user wants this, request it for this Feature with gm_authorization; they approve it on the Agents page in GrayMoon.",
    };

    private async Task<bool> IsFeatureAsync(int workspaceId, int contextId, CancellationToken cancellationToken)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await db.WorkspaceFeatureContexts.AsNoTracking().AnyAsync(
            c => c.WorkspaceFeatureContextId == contextId && c.WorkspaceId == workspaceId && c.Kind == WorkspaceFeatureContextKind.Feature, cancellationToken);
    }
}
