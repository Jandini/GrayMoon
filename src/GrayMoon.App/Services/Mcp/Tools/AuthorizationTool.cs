using GrayMoon.App.Services.Operations;
using GrayMoon.Application.Features;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>
/// <c>gm_authorization</c>: how an agent asks a person to let it commit, or commit and push, in one Feature for a time.
/// Listed only for a client the person allowed that much (<see cref="McpCaller.IsOptedIn"/>); one that may no longer ask can
/// still <c>get</c> and <c>release</c> what it asked for. It only asks, reads and gives back: approving, denying and revoking
/// exist in GrayMoon's UI alone. <c>get</c> and <c>release</c> see only the calling
/// grant's rows; another grant's id looks like an unknown one.
/// </summary>
public sealed class AuthorizationTool(McpWorkspaceAccess access, WorkAuthorizationStore authorizations, McpCallWait callWait) : IMcpTool
{
    private const string Request = "request";
    private const string Get = "get";
    private const string Release = "release";

    private static readonly string[] OnlyForRequest = ["operations", "note", "hours"];

    public McpToolDefinition Definition { get; } = new(
        "gm_authorization",
        "Work authorization",
        "Only when the user wants commits or pushes you may not make: ask them to allow it in one Feature for a limited time. request, then tell the user to approve it in GrayMoon, on the Agents page; do other work, then get waits for the decision; release gives it back when the work is done.",
        McpSchema.Object(
            McpProperty.Enum("action", "What to do.", [Request, Get, Release], required: true),
            McpProperty.Integer("workspaceId", "Workspace id. get, release: or authorizationId."),
            McpProperty.Integer("contextId", "The Feature's context id."),
            McpProperty.StringArray("operations", "request: commit, push (includes commit).", maxItems: 2, maxLength: 10),
            McpProperty.String("note", "request: why, for the user.", maxLength: WorkAuthorizationStore.NoteLimit),
            McpProperty.Integer("hours", "request: fewer hours than the default 8.", minimum: 1, maximum: WorkAuthorizationStore.MaxRequestedHours),
            McpProperty.String("authorizationId", "get, release: the id from request.", maxLength: 64),
            McpProperty.Integer("waitMs", "Milliseconds to wait for the decision (default 0). No other work: the maximum.", minimum: 0, maximum: McpCallWait.MaxWaitMs)),
        McpCapabilities.Read,
        ReadOnly: false,
        OptedInOnly: true,
        ActionsWithoutOptIn: [Get, Release]);

    public async Task<CallToolResult> CallAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        var arguments = call.Arguments;
        var action = arguments.StringOrNull("action")!;
        var foreign = action == Request
            ? (arguments.Has("authorizationId") ? ["authorizationId"] : [])
            : OnlyForRequest.Concat(action == Release ? ["waitMs"] : Array.Empty<string>()).Where(arguments.Has).ToList();
        if (foreign.Count > 0)
            return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, $"{string.Join(", ", foreign)} does not go with action {action}. Leave it out.");
        if (action == Request)
            return await RequestAsync(call, cancellationToken);

        var (found, context, refusal) = await FindAsync(call, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (action == Release)
        {
            await authorizations.ReleaseAsync(found!.AuthorizationId, call.Caller.GrantId, cancellationToken);
            return ToResult(await authorizations.GetAsync(found.AuthorizationId, cancellationToken) ?? found, context);
        }

        return await DecidedAsync(call, found!, context, cancellationToken);
    }

    private async Task<CallToolResult> RequestAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        if (!call.Arguments.Has("workspaceId"))
            return McpResult.Refused("ScopeRequired", McpNextAction.FixArguments, "request needs workspaceId and the Feature's contextId, from gm_workspace_status.");
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return refusal;
        if (context!.IsWorkspace)
        {
            return McpResult.Refused("FeatureContextRequired", McpNextAction.AskUser,
                "This can be allowed only in a Feature, never in the main checkouts. Nothing was requested. Ask the user whether the work belongs in a Feature (gm_feature_create).");
        }

        var operations = call.Arguments.StringListOrNull("operations") ?? [];
        if (operations.Count == 0 || operations.Any(o => o is not ("commit" or "push")))
            return McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "operations names commit, push or both. Nothing was requested.");
        var wanted = operations.Contains("push") ? McpCapabilities.Commit | McpCapabilities.RemotePush : McpCapabilities.Commit;
        var extras = call.Caller.Extras;
        if ((wanted & ~call.Caller.Ceiling) != McpCapabilities.None || (wanted & extras) == McpCapabilities.None)
        {
            var alreadyAllowed = (wanted & ~call.Caller.InFeature) == McpCapabilities.None;
            return McpResult.Refused("NotElevatable", alreadyAllowed ? McpNextAction.None : McpNextAction.AskUser,
                alreadyAllowed
                    ? "This client may already do that without an authorization. Nothing was requested."
                    : $"The user allows this client to ask for {string.Join(", ", McpCapabilityPresets.NamesOf(extras))} only. Nothing was requested; they change it in {McpCapabilityPresets.SettingsPlace}.",
                new { elevatable = McpCapabilityPresets.NamesOf(extras) });
        }

        var request = await authorizations.RequestAsync(
            call.Caller.GrantId, context.Workspace.WorkspaceId, new WorkspaceFeatureContextId(context.ContextId), wanted,
            call.Arguments.StringOrNull("note"), call.Arguments.IntOrNull("hours"), cancellationToken);
        if (request.Conflict)
        {
            return McpResult.Refused("AlreadyActive", McpNextAction.AskUser,
                $"Authorization {request.Authorization.AuthorizationId} for other operations is already open in this Feature. Nothing was requested. If the user wants the new one instead, release that one first.",
                Payload(request.Authorization, context));
        }

        return await DecidedAsync(call, request.Authorization, context, cancellationToken);
    }

    /// <summary>The authorization once a person decided it, or as it is when <c>waitMs</c> or the call's own limit is over.</summary>
    private async Task<CallToolResult> DecidedAsync(McpToolCall call, WorkAuthorization authorization, McpContextRef? context, CancellationToken cancellationToken)
    {
        var waited = await callWait.RunAsync(
            call, WaitOf(call.Arguments), authorization.State == WorkAuthorizationState.Pending ? authorization.ExpiresAt : null,
            (wait, token) => authorizations.WaitForDecisionAsync(authorization.AuthorizationId, wait, token), cancellationToken);
        return waited.Refusal ?? ToResult(waited.Value ?? authorization, context);
    }

    /// <summary>The caller's authorization by its id, or its open one of the named context.</summary>
    private async Task<(WorkAuthorization? Found, McpContextRef? Context, CallToolResult? Refusal)> FindAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        if (call.Arguments.StringOrNull("authorizationId") is { } id)
        {
            if (call.Arguments.Has("workspaceId") || call.Arguments.Has("contextId"))
                return (null, null, McpResult.Refused("InvalidArgument", McpNextAction.FixArguments, "Pass authorizationId alone, or workspaceId and contextId."));
            var found = await authorizations.GetAsync(id, cancellationToken);
            if (found is null || found.GrantId != call.Caller.GrantId || await access.GetAsync(found.WorkspaceId, cancellationToken) is null)
            {
                return (null, null, McpResult.Refused("AuthorizationNotFound", McpNextAction.None,
                    $"Authorization {id} was not found or was not requested by this client."));
            }

            // Null once the Feature is removed: the row is still the caller's to read.
            return (found, await access.GetContextAsync(found.WorkspaceId, found.ContextId, cancellationToken), null);
        }

        if (!call.Arguments.Has("workspaceId"))
            return (null, null, McpResult.Refused("ScopeRequired", McpNextAction.FixArguments, "Pass authorizationId, or workspaceId and contextId."));
        var (context, refusal) = await McpToolArguments.ResolveMutationContextAsync(access, call.Arguments, cancellationToken);
        if (refusal is not null)
            return (null, null, refusal);
        return await authorizations.FindOpenAsync(call.Caller.GrantId, context!.ContextId, cancellationToken) is { } open
            ? (open, context, null)
            : (null, null, McpResult.Refused("AuthorizationNotFound", McpNextAction.None, "This client has no pending or approved authorization in this context."));
    }

    private static TimeSpan WaitOf(McpArguments arguments) => TimeSpan.FromMilliseconds(arguments.IntOrNull("waitMs") ?? 0);

    /// <summary>A pending request is no reason to stop: the person decides in GrayMoon while the agent goes on with other work.</summary>
    private static McpNextAction NextOf(WorkAuthorizationState state) => state switch
    {
        WorkAuthorizationState.Approved or WorkAuthorizationState.Closed => McpNextAction.None,
        WorkAuthorizationState.Pending => McpNextAction.Wait,
        _ => McpNextAction.AskUser,
    };

    private static CallToolResult ToResult(WorkAuthorization authorization, McpContextRef? context) =>
        McpResult.Authorization(authorization.AuthorizationId, McpAuthorizationInfo.StateName(authorization.State), NextOf(authorization.State), Payload(authorization, context));

    private static object Payload(WorkAuthorization authorization, McpContextRef? context) => new
    {
        authorizationId = authorization.AuthorizationId,
        state = McpAuthorizationInfo.StateName(authorization.State),
        context = new { contextId = authorization.ContextId, feature = context?.FeatureName },
        operations = McpCapabilityPresets.NamesOf(authorization.Capabilities),
        expiresAt = authorization.ExpiresAt,
        nextAction = McpResult.Name(NextOf(authorization.State)),
    };
}
