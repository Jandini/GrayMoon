using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp.Tools;

/// <summary>The arguments most tools share and the one way they are resolved.</summary>
internal static class McpToolArguments
{
    public static McpProperty WorkspaceId { get; } =
        McpProperty.Integer("workspaceId", "Workspace id from gm_workspace_status.", required: true);

    public static McpProperty ContextId { get; } =
        McpProperty.Integer("contextId", "Context id from gm_workspace_status. Omit only for the main checkouts.");

    public static McpProperty AllowDefaultBranch { get; } =
        McpProperty.Boolean("allowDefaultBranch", "True only after the user agreed to the default-branch commits a refusal listed.");

    /// <summary>
    /// The context a mutation names. Like <see cref="ResolveContextAsync"/>, but a call without <c>contextId</c> is
    /// refused while the Workspace has Features: work meant for a Feature must never land in the main checkouts
    /// because an id was left out. A Workspace without Features has one context, so nothing is ambiguous there.
    /// </summary>
    public static async Task<(McpContextRef? Context, CallToolResult? Refusal)> ResolveMutationContextAsync(
        McpWorkspaceAccess access, McpArguments arguments, CancellationToken cancellationToken)
    {
        var (context, refusal) = await ResolveContextAsync(access, arguments, cancellationToken);
        if (refusal is not null || arguments.Has("contextId") || !await access.HasFeaturesAsync(context!.Workspace.WorkspaceId, cancellationToken))
            return (context, refusal);

        return (null, McpResult.Refused("ContextRequired", McpNextAction.ListContexts,
            $"This workspace has Features, so a change needs contextId. Pass {context.ContextId} for the main checkouts, or the Feature's id from gm_workspace_status with path, or its view contexts.",
            new { workspaceContextId = context.ContextId }));
    }

    public static McpProperty Limit(int defaultValue, int max) =>
        McpProperty.Integer("limit", $"Most items to return (default {defaultValue}, at most {max}).", minimum: 1, maximum: max);

    public static McpProperty Cursor { get; } =
        McpProperty.String("cursor", "Cursor from the previous page of the same query.", maxLength: 200);

    /// <summary>The context the call names, or the refusal to return when the caller may not see it.</summary>
    public static async Task<(McpContextRef? Context, CallToolResult? Refusal)> ResolveContextAsync(
        McpWorkspaceAccess access, McpArguments arguments, CancellationToken cancellationToken)
    {
        var workspaceId = arguments.Int("workspaceId");
        var contextId = arguments.IntOrNull("contextId");
        var context = await access.GetContextAsync(workspaceId, contextId, cancellationToken);
        if (context is not null)
            return (context, null);
        if (contextId is not null && await access.GetAsync(workspaceId, cancellationToken) is not null)
        {
            return (null, McpResult.Refused("ContextNotFound", McpNextAction.ListContexts,
                $"Context {contextId} is not a context of workspace {workspaceId}. gm_workspace_status with view contexts lists them."));
        }

        return (null, McpResult.WorkspaceNotFound(workspaceId));
    }

    /// <summary>An offset cursor bound to the query it came from, so a cursor of another query is refused.</summary>
    public static string EncodeCursor(string scope, int offset) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{scope}|{offset}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static int? DecodeCursor(string? cursor, string scope)
    {
        if (string.IsNullOrEmpty(cursor))
            return 0;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var text = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            var bar = text.LastIndexOf('|');
            return bar > 0 && text[..bar] == scope && int.TryParse(text[(bar + 1)..], out var offset) && offset >= 0 ? offset : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static CallToolResult StaleCursor() =>
        McpResult.Refused("CursorStale", McpNextAction.RefineQuery, "The cursor does not belong to this query or the data changed. Start again without a cursor.");
}
