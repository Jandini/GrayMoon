using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;

namespace GrayMoon.App.Services.Mcp;

/// <summary>
/// Builds every MCP tool result by hand (design section 4): one text block whose first line is a short status line
/// (<c>result</c> and <c>coverage</c> for a query, <c>operationId</c>, <c>outcome</c> and <c>nextAction</c> for an
/// operation, a reason code and <c>nextAction</c> for a refusal), then the compact JSON payload on the next line. No
/// structured content is sent, so the payload is never duplicated. JSON uses camelCase, omits nulls, writes enums as
/// strings and uses the relaxed encoder so names and paths stay readable.
/// </summary>
public static class McpResult
{
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>A query or read result: understood and answered.</summary>
    public static CallToolResult Query(McpQueryState result, McpCoverage coverage, object payload) =>
        Build($"result={Name(result)} coverage={Name(coverage)}", payload, isError: false);

    /// <summary>
    /// The call was understood but nothing was accepted or nothing could be read (three-way rule). Carries a stable
    /// reason code and what the agent should do next.
    /// </summary>
    public static CallToolResult Refused(string reason, McpNextAction nextAction, string message, object? details = null) =>
        Build($"refused reason={reason} nextAction={Name(nextAction)}",
            new McpRefusal(reason, Name(nextAction), message, details), isError: true);

    /// <summary>
    /// A destructive action was reviewed and a person's approval was requested: something was accepted (the request),
    /// nothing was run. The next action is wait, not ask_user: the agent calls again with the approval id, and that open call is
    /// what the person's decision ends.
    /// </summary>
    public static CallToolResult ApprovalRequested(string approvalId, object payload) =>
        Build($"approvalId={approvalId} state=awaiting_approval nextAction={Name(McpNextAction.Wait)}", payload, isError: false);

    /// <summary>The state of a work authorization: an answer, never a refusal, whatever the person decided.</summary>
    public static CallToolResult Authorization(string authorizationId, string state, McpNextAction nextAction, object payload) =>
        Build($"authorizationId={authorizationId} state={state} nextAction={Name(nextAction)}", payload, isError: false);

    /// <summary>The standard refusal for a Workspace that does not exist or is not open to agents. Never says which.</summary>
    public static CallToolResult WorkspaceNotFound(int workspaceId) =>
        Refused("WorkspaceNotFoundOrInaccessible", McpNextAction.ListWorkspaces,
            $"Workspace {workspaceId} was not found or is not open to AI agents.");

    public static string Serialize(object payload) => JsonSerializer.Serialize(payload, payload.GetType(), JsonOptions);

    private static CallToolResult Build(string statusLine, object payload, bool isError) => new()
    {
        Content = [new TextContentBlock { Text = statusLine + "\n" + Serialize(payload) }],
        IsError = isError,
    };

    internal static string Name<TEnum>(TEnum value) where TEnum : struct, Enum =>
        JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());

    private sealed record McpRefusal(string Reason, string NextAction, string Message, object? Details);
}

/// <summary>The query result state of design section 4.</summary>
public enum McpQueryState
{
    Matches,
    EmptyScope,
    NoMatch,
    Incomplete,
    NotReady,
    Unavailable,
    EndOfResults,
}

/// <summary>Whether the authorized base scope was completely evaluated.</summary>
public enum McpCoverage
{
    Complete,
    Partial,
    Unknown,
}

/// <summary>The next step a result suggests to the agent.</summary>
public enum McpNextAction
{
    None,
    ListWorkspaces,
    ListContexts,
    FixArguments,
    RefineQuery,
    RefreshWorkspace,
    BuildCatalog,
    StartWorker,
    AskUser,
    Wait,
    CheckOperation,

    /// <summary>The same arguments again, with a new idempotency key.</summary>
    RetrySameCall,

    /// <summary>The commits of the parent branch have to be on the remote first.</summary>
    PushParentBranch,

    /// <summary>The Feature has to be repaired first, with <c>gm_feature_repair</c>.</summary>
    Repair,

    /// <summary>The Feature was not created, and its name is taken by what is left of it.</summary>
    CreateWithDifferentName,

    /// <summary>The Feature is there without some of the repositories: <c>gm_feature_add_repositories</c> adds them.</summary>
    AddRepositories,
}
